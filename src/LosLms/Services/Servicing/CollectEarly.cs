using System.Globalization;
using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>
/// Collect one EMI early, or only part of it this once: officer or Admin asks, a DIFFERENT Admin approves, and the approval makes one
/// one-time debit for that amount and date. Loan terms and the schedule never change, and what is not collected stays due (it is not
/// debited on its own: ask again, or record cash / cheque).
/// </summary>
public sealed partial class DigioCollect
{
    /// <summary>The request rides in AdminRequest.SubjectKey: "instalmentId|amount|yyyy-MM-dd".</summary>
    public static string EarlyKey(int instalmentId, decimal amount, DateOnly on) =>
        string.Create(CultureInfo.InvariantCulture, $"{instalmentId}|{amount:0.00}|{on:yyyy-MM-dd}");

    public static (int InstalmentId, decimal Amount, DateOnly On) ParseEarlyKey(string key)
    {
        var parts = key.Split('|');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), decimal.Parse(parts[1], CultureInfo.InvariantCulture),
            DateOnly.ParseExact(parts[2], "yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    /// <summary>Null when this amount on this date may be debited for the instalment, else why not.</summary>
    private async Task<string?> CheckEarlyAsync(LosDbContext db, Instalment? i, decimal amount, DateOnly on, DateOnly today)
    {
        if (i?.LoanAccount is not { Status: "Active" } account)
        {
            return "This loan is not active.";
        }

        if (i.Status is not ("Due" or "PartPaid"))
        {
            return $"EMI {i.No} is {i.Status.ToLowerInvariant()}: nothing can be requested for it.";
        }

        var left = i.Emi - i.PaidAmount;
        if (amount <= 0 || decimal.Round(amount, 2) != amount || amount > left)
        {
            return $"Enter an amount up to {Fmt.Money(left)}, what is still due on EMI {i.No}.";
        }

        var mandate = account.MandateId is { } mid ? await db.EnachMandates.AsNoTracking().FirstOrDefaultAsync(m => m.Id == mid) : null;
        if (mandate is not { DigioState: NachLifecycle.Registered, Umrn.Length: > 0 })
        {
            return "This loan has no registered e-NACH mandate. Record cash or cheque instead.";
        }

        if (mandate.MaximumAmount is { } max && amount > max)
        {
            return $"The mandate allows at most {Fmt.Money(max)} in one debit.";
        }

        var settings = await db.DigioSettings.AsNoTracking().FirstOrDefaultAsync(s => s.CompanyId == i.CompanyId);
        if (settings is not { Enach: true, Debits: true } || digio.Credentials(i.CompanyId) is null)
        {
            return "e-NACH debits are not switched on for this company.";
        }

        // Digio needs the request by the night before. An EMI not yet due can be collected up to its due date (moving it later is not
        // this feature); one already past due, within the next 30 days.
        var latest = i.DueDate > today ? i.DueDate : today.AddDays(30);
        if (on <= today || on > latest)
        {
            return $"Pick a date from {today.AddDays(1).ToDmy()} to {latest.ToDmy()}.";
        }

        if (on == i.DueDate && i.PaidAmount == 0 && amount == i.Emi)
        {
            return "That is the debit already scheduled for this EMI.";
        }

        if (await db.Presentations.AnyAsync(p => p.InstalmentId == i.Id && (p.Status == "Created" || p.Status == "Sent" || p.Status == "InProgress")))
        {
            return "A debit for this EMI is already on its way.";
        }

        return null;
    }

    /// <summary>Null when the request was raised, else why not.</summary>
    public async Task<string?> RequestEarlyAsync(
        int instalmentId, decimal amount, DateOnly on, string? reason, bool customerAgreed, string userId, DateTime? nowUtc = null)
    {
        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return "Give the reason (up to 500 characters).";
        }

        if (!customerAgreed)
        {
            return "Tick that the customer has agreed.";
        }

        await using var db = await dbFactory.CreateDbContextAsync();
        var i = await db.Instalments.AsNoTracking().Include(x => x.LoanAccount).FirstOrDefaultAsync(x => x.Id == instalmentId);
        if (await CheckEarlyAsync(db, i, amount, on, TodayIst(nowUtc)) is { } why)
        {
            return why;
        }

        var app = i!.LoanAccount!.ApplicationId;
        var prefix = instalmentId.ToString(CultureInfo.InvariantCulture) + "|";
        if (await db.AdminRequests.AnyAsync(r => r.ApplicationId == app && r.RequestType == AdminRequest.EarlyCollection
                && r.Status == AdminRequest.Pending && r.SubjectKey!.StartsWith(prefix)))
        {
            return "A request for this EMI is already waiting for an Admin.";
        }

        db.AdminRequests.Add(new AdminRequest
        {
            ApplicationId = app, RequestType = AdminRequest.EarlyCollection, RequestedByUserId = userId,
            RequestedAt = nowUtc ?? DateTime.UtcNow, RequestReason = reason, SubjectKey = EarlyKey(instalmentId, amount, on),
        });
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>
    /// Approve or deny. Approval re-checks everything (money may have arrived meanwhile), makes the one presentation, and sends it now if
    /// it is inside the company's lead window; otherwise the scheduler sends it when it gets there.
    /// </summary>
    public async Task<(bool Ok, string Message)> DecideEarlyAsync(int requestId, bool approve, string? note, string adminUserId, DateTime? nowUtc = null)
    {
        note = note?.Trim();
        await using var db = await dbFactory.CreateDbContextAsync();
        if (!db.IsElevatedUser)
        {
            return (false, "Only an Admin can decide this.");
        }

        // joined through Applications so an Admin only reaches their own company's requests
        var r = await db.AdminRequests.FirstOrDefaultAsync(x => x.Id == requestId && x.RequestType == AdminRequest.EarlyCollection
            && db.Applications.Any(a => a.Id == x.ApplicationId));
        if (r is not { Status: AdminRequest.Pending, SubjectKey: { } key })
        {
            return (false, "That request is not waiting any more.");
        }

        if (string.Equals(r.RequestedByUserId, adminUserId, StringComparison.Ordinal))
        {
            return (false, "Whoever raised a request cannot decide it.");
        }

        if (!approve && string.IsNullOrEmpty(note))
        {
            return (false, "Give the reason for denying.");
        }

        r.Status = approve ? AdminRequest.Approved : AdminRequest.Denied;
        r.ReviewedByUserId = adminUserId;
        r.ReviewedAt = nowUtc ?? DateTime.UtcNow;
        r.ReviewNote = note is { Length: > 1000 } ? note[..1000] : note;
        if (!approve)
        {
            await db.SaveChangesAsync();
            return (true, "Denied.");
        }

        var (instalmentId, amount, on) = ParseEarlyKey(key);
        var today = TodayIst(nowUtc);
        var i = await db.Instalments.Include(x => x.LoanAccount).FirstOrDefaultAsync(x => x.Id == instalmentId);
        if (await CheckEarlyAsync(db, i, amount, on, today) is { } why)
        {
            return (false, why + " Deny the request, then raise a new one if still needed.");
        }

        var creds = digio.Credentials(i!.CompanyId)!;
        var last = await db.Presentations.Where(p => p.InstalmentId == i.Id).MaxAsync(p => (int?)p.Attempt) ?? 0;
        var mandate = await db.EnachMandates.AsNoTracking().FirstAsync(m => m.Id == i.LoanAccount!.MandateId);
        var presentation = new Presentation
        {
            Id = Guid.NewGuid().ToString("N"), CompanyId = i.CompanyId, InstalmentId = i.Id, Attempt = last + 1, Umrn = mandate.Umrn,
            Amount = amount, SettlementDate = on, Status = CollectLifecycle.Created, Environment = DigioEndpoints.Environment(creds.Production),
            RequestId = r.Id, CreatedAt = nowUtc ?? DateTime.UtcNow, UpdatedAt = nowUtc ?? DateTime.UtcNow,
        };
        db.Presentations.Add(presentation);
        try
        {
            await db.SaveChangesAsync(); // unique RequestId and (instalment, attempt): a double approval or a parallel scheduler run loses here
        }
        catch (DbUpdateException)
        {
            return (false, "Something changed on this EMI at the same moment. Reload and try again.");
        }

        var lead = await db.DigioSettings.Where(s => s.CompanyId == i.CompanyId).Select(s => s.DebitLeadDays).FirstAsync();
        if (on > today.AddDays(Math.Max(1, lead)))
        {
            return (true, $"Approved. The debit will be sent to the bank {Math.Max(1, lead)} days before {on.ToDmy()}.");
        }

        var (sent, error) = await RegisterAsync(i.CompanyId, presentation.Id);
        return (true, sent ? "Approved and sent for debit." : "Approved, but not sent yet: " + error + " It will be tried again.");
    }
}
