using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace LosLms.Services;

/// <summary>
/// The ONLY way an instalment becomes Paid or PartPaid (docs/digio/03 section 1: "the only thing that marks an instalment paid").
/// A NACH success (from the confirmed Digio state) and an Admin-approved manual cash/cheque receipt both end in
/// <see cref="ApplyToInstalment"/>. Nothing else in the code base assigns those statuses (a test scans for it).
/// </summary>
public static class ReceiptService
{
    /// <summary>
    /// Adds the receipt for a successful debit and marks the instalment. One receipt per presentation: a replayed success finds the
    /// existing one (and the unique index on PresentationId backs that up). The caller saves.
    /// </summary>
    public static async Task<Receipt?> RecordNachAsync(LosDbContext db, Presentation presentation, string? utr, decimal amount, DateOnly paidOn, DateTime? nowUtc = null)
    {
        if (await db.Receipts.IgnoreQueryFilters().AnyAsync(r => r.PresentationId == presentation.Id))
        {
            return null;
        }

        var instalment = await db.Instalments.IgnoreQueryFilters().Include(i => i.LoanAccount).FirstOrDefaultAsync(i => i.Id == presentation.InstalmentId);
        if (instalment is null)
        {
            return null;
        }

        var receipt = new Receipt
        {
            CompanyId = presentation.CompanyId, LoanAccountId = instalment.LoanAccountId, InstalmentId = instalment.Id,
            ReceiptNo = await NextNumberAsync(db, presentation.CompanyId, paidOn), Source = "NACH", Amount = amount, ReceivedOn = paidOn,
            Reference = utr, PresentationId = presentation.Id, Status = "Approved", CreatedAt = nowUtc ?? DateTime.UtcNow,
        };
        db.Receipts.Add(receipt);
        ApplyToInstalment(instalment, amount, paidOn);
        return receipt;
    }

    /// <summary>
    /// A manual cash / cheque receipt. From staff it counts for nothing until an Admin approves it; an Admin's own receipt
    /// (decided here from the signed-in user, never by the page) is approved and applied at once, exactly as approval would,
    /// and refused the same way (<see cref="ReceiptRefusedException"/>, nothing saved).
    /// </summary>
    public static async Task<Receipt> RecordManualAsync(
        LosDbContext db, LoanAccount account, int? instalmentId, string source, decimal amount, DateOnly receivedOn, string? reference, string? userId, DateTime? nowUtc = null)
    {
        if (source is not ("Cash" or "Cheque" or "Manual") || amount <= 0)
        {
            throw new ArgumentException("A manual receipt needs a source (Cash, Cheque or Manual) and a positive amount.");
        }

        var receipt = new Receipt
        {
            CompanyId = account.CompanyId, LoanAccountId = account.Id, InstalmentId = instalmentId, Source = source, Amount = amount,
            ReceivedOn = receivedOn, Reference = reference?.Trim(), Status = "Pending", RecordedByUserId = userId,
            ReceiptNo = await NextNumberAsync(db, account.CompanyId, receivedOn), CreatedAt = nowUtc ?? DateTime.UtcNow,
        };
        if (db.IsElevatedUser && await RefusalAsync(db, receipt) is { } refused)
        {
            throw new ReceiptRefusedException(refused);
        }

        db.Receipts.Add(receipt);
        if (db.IsElevatedUser)
        {
            await ApproveAsync(db, receipt, userId ?? "");
        }

        return receipt;
    }

    /// <summary>
    /// Admin approval of a manual receipt. Refused unless the caller is an Admin. An Admin may approve one they recorded
    /// themselves (their own receipts count at once anyway). Returns null when approved, else the reason.
    /// </summary>
    public static async Task<string?> ApproveManualAsync(LosDbContext db, int receiptId, string adminUserId, bool isElevated)
    {
        var receipt = await db.Receipts.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == receiptId);
        if (receipt is null || receipt.Status != "Pending")
        {
            return "That receipt is not waiting for approval.";
        }

        if (!isElevated)
        {
            return "Only an Admin can approve a manual receipt.";
        }

        if (await RefusalAsync(db, receipt) is { } refused)
        {
            return refused;
        }

        await ApproveAsync(db, receipt, adminUserId);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return "That receipt was already approved or cancelled. Reload to see it.";
        }

        return null;
    }

    /// <summary>
    /// Why a manual receipt cannot count against its EMI right now, or null. "On account" receipts (no EMI) always can.
    /// The EMI's own concurrency check catches a debit starting between this read and the save.
    /// </summary>
    private static async Task<string?> RefusalAsync(LosDbContext db, Receipt receipt)
    {
        if (receipt.InstalmentId is not { } id || await db.Instalments.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id) is not { } instalment)
        {
            return null;
        }

        var debits = await db.Presentations.IgnoreQueryFilters().Where(p => p.InstalmentId == id).Select(p => p.Status).ToListAsync();
        if (instalment.Status == "Presented" || debits.Any(status => !CollectLifecycle.IsFinal(status)))
        {
            return $"An auto-debit is in progress for instalment {instalment.No}. Wait for it to finish.";
        }

        var due = instalment.Status == "Waived" ? 0 : Math.Max(0, instalment.Emi - instalment.PaidAmount);
        if (receipt.Amount > due)
        {
            return due == 0
                ? $"Nothing is still due on instalment {instalment.No}."
                : $"The amount is more than the Rs {due:0.00} still due on instalment {instalment.No}.";
        }

        return null;
    }

    /// <summary>Marks a manual receipt approved and applies it to its instalment, if it has one. The caller saves.</summary>
    private static async Task ApproveAsync(LosDbContext db, Receipt receipt, string adminUserId)
    {
        receipt.Status = "Approved";
        receipt.ApprovedByUserId = adminUserId;
        if (receipt.InstalmentId is { } id && await db.Instalments.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id) is { } instalment)
        {
            ApplyToInstalment(instalment, receipt.Amount, receipt.ReceivedOn);
        }
    }

    /// <summary>
    /// A payment a partner (Paavan) already took: spread over the unpaid instalments oldest first, one receipt row each, approved
    /// as it arrives. Anything that cannot be applied cleanly is refused with a reason for a person to look at. The caller saves.
    /// </summary>
    public static async Task<(List<(int InstalmentNo, Receipt Receipt)> Rows, string? Refused)> RecordPartnerAsync(
        LosDbContext db, LoanAccount account, string externalId, string clientId, decimal amount, DateOnly receivedOn, string mode,
        string? reference, DateTime? nowUtc = null)
    {
        static (List<(int, Receipt)>, string?) Refuse(string why) => (new(), why);
        if (account.Status != "Active")
        {
            return Refuse($"The loan is {account.Status.ToLowerInvariant()}.");
        }

        if (await db.Receipts.IgnoreQueryFilters().AnyAsync(r => r.LoanAccountId == account.Id && r.Status == "Pending"))
        {
            return Refuse("A receipt for this loan is waiting for Admin approval in LMS.");
        }

        var open = (await db.Instalments.IgnoreQueryFilters().Where(i => i.LoanAccountId == account.Id).OrderBy(i => i.No).ToListAsync())
            .Where(i => i.Status is not ("Paid" or "Waived") && i.Emi > i.PaidAmount).ToList();
        var outstanding = open.Sum(i => i.Emi - i.PaidAmount);
        if (amount > outstanding)
        {
            return Refuse(outstanding == 0 ? "Nothing is outstanding on this loan." : $"The amount is more than the Rs {outstanding:0.00} outstanding.");
        }

        var rows = new List<(int, Receipt)>();
        var number = await NextNumberAsync(db, account.CompanyId, receivedOn);
        var left = amount;
        foreach (var instalment in open)
        {
            if (left <= 0)
            {
                break;
            }

            if (instalment.Status == "Presented")
            {
                return Refuse($"An auto-debit is in progress for instalment {instalment.No}.");
            }

            var part = Math.Min(left, instalment.Emi - instalment.PaidAmount);
            var receipt = new Receipt
            {
                CompanyId = account.CompanyId, LoanAccountId = account.Id, InstalmentId = instalment.Id, ReceiptNo = number,
                Source = "Partner", PaymentMode = mode, Amount = part, ReceivedOn = receivedOn, Reference = reference, Status = "Approved",
                ExternalReceiptId = externalId, PartnerClientId = clientId, CreatedAt = nowUtc ?? DateTime.UtcNow,
            };
            rows.Add((instalment.No, receipt));
            left -= part;
            number = number[..^5] + (int.Parse(number[^5..]) + 1).ToString("00000");
        }

        // applied only once nothing refused, so a refusal leaves no half-marked instalment behind
        foreach (var (no, receipt) in rows)
        {
            ApplyToInstalment(open.First(i => i.No == no), receipt.Amount, receivedOn);
        }

        db.Receipts.AddRange(rows.Select(x => x.Item2));
        return (rows, null);
    }

    /// <summary>
    /// The advance EMI taken with the loan, booked when funds are released: oldest instalment first, approved at once.
    /// The account must already be saved; the caller saves the receipts.
    /// </summary>
    public static async Task RecordAdvanceAsync(
        LosDbContext db, LoanAccount account, decimal amount, DateOnly paidOn, string? userId, DateTime? nowUtc = null)
    {
        var number = await NextNumberAsync(db, account.CompanyId, paidOn);
        var left = Math.Min(amount, account.Instalments.Sum(i => i.Emi - i.PaidAmount));
        foreach (var instalment in account.Instalments.OrderBy(i => i.No))
        {
            if (left <= 0)
            {
                break;
            }

            var part = Math.Min(left, instalment.Emi - instalment.PaidAmount);
            db.Receipts.Add(new Receipt
            {
                CompanyId = account.CompanyId, LoanAccountId = account.Id, InstalmentId = instalment.Id, ReceiptNo = number,
                Source = "Advance", Amount = part, ReceivedOn = paidOn, Reference = "Advance EMI at release", Status = "Approved",
                RecordedByUserId = userId, ApprovedByUserId = userId, CreatedAt = nowUtc ?? DateTime.UtcNow,
            });
            ApplyToInstalment(instalment, part, paidOn);
            left -= part;
            number = number[..^5] + (int.Parse(number[^5..]) + 1).ToString("00000");
        }
    }

    /// <summary>
    /// An Admin cancels a receipt (or rejects one still waiting). It stays on file with who and why, and its instalment re-opens.
    /// One partner payment split over several instalments is cancelled whole. Returns null when done, else the reason.
    /// </summary>
    public static async Task<string?> CancelAsync(
        LosDbContext db, int receiptId, string adminUserId, bool isElevated, string? reason, DateTime? nowUtc = null)
    {
        if (!isElevated)
        {
            return "Only an Admin can cancel a receipt.";
        }

        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 200)
        {
            return "Give the reason for cancelling (up to 200 characters).";
        }

        var receipt = await db.Receipts.FirstOrDefaultAsync(r => r.Id == receiptId);
        if (receipt is null || receipt.Status is not ("Approved" or "Pending"))
        {
            return "That receipt cannot be cancelled.";
        }

        if (!await db.LoanAccounts.AnyAsync(a => a.Id == receipt.LoanAccountId && a.Status == "Active"))
        {
            return "The loan is closed, so its receipts can no longer change.";
        }

        var all = receipt.ExternalReceiptId is null
            ? new List<Receipt> { receipt }
            : await db.Receipts.Where(r => r.CompanyId == receipt.CompanyId && r.ExternalReceiptId == receipt.ExternalReceiptId).ToListAsync();
        foreach (var r in all.Where(r => r.Status is "Approved" or "Pending"))
        {
            r.CancelledByUserId = adminUserId;
            r.CancelReason = reason;
            r.CancelledAt = nowUtc ?? DateTime.UtcNow;
            if (r.Status == "Pending")
            {
                r.Status = "Rejected"; // never counted: nothing to undo and nothing to report
            }
        }

        await ReverseAsync(db, all);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return "A payment on this loan was saved at the same moment. Reload and try again.";
        }

        return null;
    }

    /// <summary>Undoes receipts (they stay on file as Reversed) and re-opens their instalments. The caller saves.</summary>
    public static async Task ReverseAsync(LosDbContext db, IEnumerable<Receipt> receipts)
    {
        foreach (var receipt in receipts.Where(r => r.Status == "Approved"))
        {
            receipt.Status = "Reversed";
            if (receipt.InstalmentId is { } id && await db.Instalments.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id) is { } instalment)
            {
                ApplyToInstalment(instalment, -receipt.Amount, receipt.ReceivedOn);
            }
        }
    }

    /// <summary>The single writer of Paid / PartPaid.</summary>
    internal static void ApplyToInstalment(Instalment instalment, decimal amount, DateOnly paidOn)
    {
        instalment.PaidAmount += amount;
        instalment.PaidOn = instalment.PaidAmount > 0 ? paidOn : null;
        instalment.Status = instalment.PaidAmount >= instalment.Emi ? "Paid" : instalment.PaidAmount > 0 ? "PartPaid" : "Due";
    }

    /// <summary>{CompanyCode}-RCPT-{yyyy}-{00001}. The unique index on (CompanyId, ReceiptNo) turns a race into a retry, never a duplicate.</summary>
    public static async Task<string> NextNumberAsync(LosDbContext db, int companyId, DateOnly on)
    {
        var code = await db.Companies.IgnoreQueryFilters().Where(c => c.Id == companyId).Select(c => c.Code).FirstOrDefaultAsync();
        var prefix = $"{(string.IsNullOrWhiteSpace(code) ? "LMS" : code)}-RCPT-{on.Year}-";
        var last = await db.Receipts.IgnoreQueryFilters().Where(r => r.CompanyId == companyId && r.ReceiptNo.StartsWith(prefix))
            .OrderByDescending(r => r.ReceiptNo).Select(r => r.ReceiptNo).FirstOrDefaultAsync();
        var next = last is not null && int.TryParse(last[prefix.Length..], out var n) ? n + 1 : 1;
        return prefix + next.ToString("00000");
    }

    /// <summary>Renders the receipt PDF (once) and returns its file key under the application's uploads.</summary>
    public static async Task<string?> EnsurePdfAsync(LosDbContext db, IFileStore files, int receiptId)
    {
        var receipt = await db.Receipts.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == receiptId);
        if (receipt is null || receipt.Status != "Approved")
        {
            return null;
        }

        if (receipt.PdfPath is not null)
        {
            return receipt.PdfPath;
        }

        var account = await db.LoanAccounts.IgnoreQueryFilters().FirstAsync(a => a.Id == receipt.LoanAccountId);
        var company = await db.Companies.IgnoreQueryFilters().Where(c => c.Id == receipt.CompanyId).Select(c => c.Name).FirstOrDefaultAsync();
        var customer = await db.Parties.IgnoreQueryFilters().Where(p => p.ApplicationId == account.ApplicationId && p.PartyType == "Applicant").Select(p => p.FullName).FirstOrDefaultAsync();
        var no = receipt.InstalmentId is { } id ? await db.Instalments.IgnoreQueryFilters().Where(i => i.Id == id).Select(i => (int?)i.No).FirstOrDefaultAsync() : null;

        var bytes = Pdf(company, customer, account.LoanAccountNo, receipt, no);
        receipt.PdfPath = FileKey.Normalize(await files.SaveUploadAsync(account.ApplicationId, "receipts", receipt.ReceiptNo + ".pdf", bytes));
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return null; // cancelled while the PDF was being written: there is no receipt to hand out
        }

        return receipt.PdfPath;
    }

    public static byte[] Pdf(string? company, string? customer, string loanAccountNo, Receipt r, int? instalmentNo) =>
        Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A5.Landscape());
            page.Margin(32);
            page.DefaultTextStyle(t => t.FontSize(11));
            page.Header().Column(h =>
            {
                h.Item().Text(string.IsNullOrWhiteSpace(company) ? "Payment receipt" : company.Trim()).FontSize(15).Bold();
                h.Item().Text("Payment receipt").FontSize(9).FontColor("#5b6472");
                h.Item().PaddingTop(6).LineHorizontal(1);
            });
            page.Content().PaddingTop(12).Column(c =>
            {
                c.Spacing(6);
                c.Item().Text($"Receipt no.: {r.ReceiptNo}");
                c.Item().Text($"Date: {r.ReceivedOn.ToDmy()}");
                c.Item().Text($"Received from: {customer ?? "the borrower"}");
                c.Item().Text($"Loan account: {loanAccountNo}" + (instalmentNo is { } n ? $"   ·   EMI no. {n}" : ""));
                c.Item().Text($"Amount: {Fmt.Money(r.Amount)}").Bold();
                c.Item().Text($"Mode: {r.Source}" + (string.IsNullOrWhiteSpace(r.Reference) ? "" : $"   ·   Ref: {r.Reference}"));
            });
            page.Footer().AlignCenter().Text("System-generated receipt.").FontSize(8).FontColor("#93999a");
        })).GeneratePdf();
}

/// <summary>A manual receipt that cannot count against its EMI now; the message says why, for the person who entered it.</summary>
public sealed class ReceiptRefusedException(string message) : Exception(message);
