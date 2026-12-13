using System.Globalization;
using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>
/// The two-way loan sync (docs/PARTNER-SYNC-CONTRACT.md): disbursed loans with everything a partner needs to open them, receipts the
/// partner took, and a cursor feed of what happened in LMS. A partner sees only loans released after its company first connected it.
/// </summary>
public static partial class PartnerLoanApi
{
    private static readonly string[] PaymentModes = { "Cash", "Cheque", "UPI", "BankTransfer" };

    /// <summary>
    /// Events younger than this are held back. ponytail: ids are handed out before commit, so a slower transaction could otherwise land
    /// behind a cursor the partner already passed; a real commit-ordered sequence if saves ever take longer than this.
    /// </summary>
    public static TimeSpan EventSettle { get; set; } = TimeSpan.FromSeconds(5);

    public sealed record ReceiptIn(
        string? ExternalReceiptId, string? AccountNumber, decimal? Amount, string? ReceivedOn, string? Mode, string? Reference);

    private static void MapSync(RouteGroupBuilder api)
    {
        api.MapPost("/receipts", PostReceiptAsync).RequireAuthorization(WritePolicy);
        api.MapDelete("/receipts/{**externalReceiptId}", ReverseReceiptAsync).RequireAuthorization(WritePolicy);
        api.MapGet("/loan-events", LoanEventsAsync).RequireAuthorization(ReadPolicy);
        MapDateChanges(api);
    }

    /// <summary>The calling app and when this company first connected it. A reconnect keeps the original date.</summary>
    private static async Task<(string ClientId, DateTime? Since)> CallerAsync(LosDbContext db, HttpContext http, int companyId)
    {
        var connectionId = http.User.FindFirst(PartnerAuth.ConnectionIdClaim)?.Value;
        var clientId = await db.PartnerConnections.Where(c => c.Id == connectionId && c.CompanyId == companyId)
            .Select(c => c.ClientId).FirstOrDefaultAsync();
        if (clientId is null)
        {
            return (string.Empty, null);
        }

        var since = await db.PartnerConnections.Where(c => c.CompanyId == companyId && c.ClientId == clientId).MinAsync(c => c.CreatedAt);
        return (clientId, since);
    }

    /// <summary>
    /// Loans whose money was released after <paramref name="since"/>. The release time, not the account's opening, so back-filling
    /// accounts for old loans never sends them to a partner. No known connection shows nothing.
    /// </summary>
    private static IQueryable<LoanAccount> Visible(LosDbContext db, int companyId, DateTime? since)
    {
        var s = since ?? DateTime.MaxValue;
        var released = db.Disbursements.IgnoreQueryFilters().Where(d => d.ReleasedAt != null);
        return db.LoanAccounts.IgnoreQueryFilters().Where(a => a.CompanyId == companyId
            && released.Any(d => d.ApplicationId == a.ApplicationId && d.ReleasedAt >= s)
            && !released.Any(d => d.ApplicationId == a.ApplicationId && d.ReleasedAt < s));
    }

    // ---- GET /disbursals --------------------------------------------------------------------------

    private static async Task<IResult> DisbursalsAsync(
        HttpContext http, IDbContextFactory<LosDbContext> dbFactory, string? since, int? page, int? pageSize)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        DateOnly? from = null;
        if (!string.IsNullOrWhiteSpace(since))
        {
            if (!DateOnly.TryParseExact(since, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                return Err(422, "validation_failed", "since must be a date like 2026-09-30.",
                    new[] { new RowError(0, "since", "must be a date like 2026-09-30") });
            }

            from = d;
        }

        var (p, size) = Paging(page, pageSize);
        await using var db = await dbFactory.CreateDbContextAsync();
        var (_, connected) = await CallerAsync(db, http, companyId);
        var q = db.Applications.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.CompanyId == companyId && a.Disbursed && a.DisbursalDate != null);
        if (from is { } f) q = q.Where(a => a.DisbursalDate >= f);
        var visible = Visible(db, companyId, connected).Select(l => l.ApplicationId);
        q = q.Where(a => visible.Contains(a.Id));

        var total = await q.CountAsync();
        var apps = await q.OrderBy(a => a.DisbursalDate).ThenBy(a => a.Id).Skip((p - 1) * size).Take(size).ToListAsync();
        var ids = apps.Select(a => a.Id).ToList();

        var accounts = await db.LoanAccounts.IgnoreQueryFilters().AsNoTracking().Include(l => l.Instalments)
            .Where(l => l.CompanyId == companyId && ids.Contains(l.ApplicationId)).ToListAsync();
        var parties = await db.Parties.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.ApplicationId)).ToListAsync();
        var securities = await db.SecurityDetails.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.ApplicationId)).ToListAsync();
        var charges = await db.Charges.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.ApplicationId)).ToListAsync();
        var downs = await db.DownPaymentRecords.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.ApplicationId)).ToListAsync();
        var payouts = await db.Disbursements.IgnoreQueryFilters().AsNoTracking().Where(x => ids.Contains(x.ApplicationId)).ToListAsync();

        return Results.Ok(new
        {
            page = p, pageSize = size, total,
            items = apps.Select(a =>
            {
                var account = accounts.FirstOrDefault(l => l.ApplicationId == a.Id);
                var schedule = account?.Instalments.OrderBy(i => i.No).ToList() ?? new List<Instalment>();
                var applicant = parties.FirstOrDefault(x => x.ApplicationId == a.Id && x.PartyType == "Applicant");
                var vehicle = securities.FirstOrDefault(x => x.ApplicationId == a.Id && x.AssetType == "Vehicle");
                var down = downs.FirstOrDefault(x => x.ApplicationId == a.Id);
                var payout = payouts.Where(x => x.ApplicationId == a.Id).OrderBy(x => x.ReleasedAt == null).ThenBy(x => x.CreatedAt).FirstOrDefault();
                return new
                {
                    applicationId = a.Id,
                    customerName = a.CustomerName,
                    loanAmount = a.LoanAmount,
                    roi = a.Roi,
                    tenure = a.Tenure,
                    disbursalDate = Day(a.DisbursalDate),
                    firstEmiDate = Day(a.FirstEmiDate),
                    emiDayOfMonth = a.EmiDayOfMonth,
                    accountNumber = account?.LoanAccountNo,
                    branch = a.Branch,
                    product = a.LoanProduct,
                    customer = applicant is null ? null : Person(applicant),
                    guarantors = parties.Where(x => x.ApplicationId == a.Id && x.PartyType != "Applicant").OrderBy(x => x.Id).Select(Person),
                    vehicle = vehicle is null ? null : new
                    {
                        assetType = vehicle.AssetType, makeModel = vehicle.MakeModel, mfgYear = vehicle.MfgYear, regNo = vehicle.RegNo,
                        chassisNo = vehicle.ChassisNo, engineNo = vehicle.EngineNo, invoiceNo = vehicle.InvoiceNo,
                        invoiceDate = Day(vehicle.InvoiceDate), invoiceValue = vehicle.InvoiceValue,
                        insurance = new { provider = vehicle.InsuranceProvider, policyNo = vehicle.PolicyNo, expiry = Day(vehicle.PolicyExpiry) },
                    },
                    loan = account is null ? null : new
                    {
                        principal = account.Principal, roi = account.Roi, interestMethod = "reducing", tenure = account.Tenure,
                        // the first instalment may carry an override; the second is the regular EMI
                        emi = (schedule.ElementAtOrDefault(1) ?? schedule.FirstOrDefault())?.Emi,
                        firstEmiDate = Day(account.FirstEmiDate), emiDayOfMonth = account.EmiDay, repaymentMode = a.RepaymentMode,
                        processingFee = a.ProcessingFee, advanceEmi = a.AdvanceEmi, status = account.Status,
                    },
                    schedule = schedule.Select(i => new
                    {
                        no = i.No, dueDate = Day(i.DueDate), emi = i.Emi, principal = i.Principal, interest = i.Interest,
                        status = i.Status, paidAmount = i.PaidAmount,
                    }),
                    charges = charges.Where(x => x.ApplicationId == a.Id).OrderBy(x => x.Id)
                        .Select(x => new { head = x.Head, amount = x.Amount, gst = x.Gst, deductedFrom = x.DeductedFrom, waived = x.Waived }),
                    downPayment = down is null ? null : new { amount = down.AmountReceived, receiptNo = down.ReceiptNo, date = Day(down.ReceivedDate) },
                    disbursal = payout is null ? null : new
                    {
                        date = Day(a.DisbursalDate), mode = payout.PaymentMode, utr = payout.Utr, beneficiaryName = payout.BeneficiaryName,
                        beneficiaryBank = payout.BeneficiaryBank, fromAccount = payout.DisburseFromAccount,
                    },
                };
            }),
        });
    }

    private static object Person(Party x)
    {
        var aadhaar = new string((x.Aadhaar ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        return new
        {
            type = x.PartyType, name = x.FullName, fatherSpouseName = x.FatherSpouseName, dateOfBirth = Day(x.DateOfBirth), gender = x.Gender,
            mobile = x.Mobile, altMobile = x.AltMobile, email = x.Email, pan = x.Pan,
            aadhaarLast4 = aadhaar.Length >= 4 ? aadhaar[^4..] : null,
            address = new { line1 = x.Address1, line2 = x.Address2, city = x.City, state = x.State, pinCode = x.PinCode },
        };
    }

    private static string? Day(DateOnly? d) => d?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // ---- POST / DELETE /receipts ------------------------------------------------------------------

    private static async Task<IResult> PostReceiptAsync(
        ReceiptIn? body, HttpContext http, IDbContextFactory<LosDbContext> dbFactory, ILogger<LosDbContext> log)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        var errors = new List<RowError>();
        var externalId = body?.ExternalReceiptId?.Trim() ?? string.Empty;
        var accountNo = body?.AccountNumber?.Trim() ?? string.Empty;
        var reference = string.IsNullOrWhiteSpace(body?.Reference) ? null : body.Reference.Trim();
        var amount = body?.Amount ?? 0;
        var mode = PaymentModes.FirstOrDefault(m => string.Equals(m, body?.Mode?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (externalId.Length is 0 or > 60) errors.Add(new(0, "externalReceiptId", "is required, at most 60 characters"));
        if (accountNo.Length is 0 or > 30) errors.Add(new(0, "accountNumber", "is required, at most 30 characters"));
        if (amount <= 0 || amount > MaxAmount || decimal.Round(amount, 2) != amount) errors.Add(new(0, "amount", "must be more than 0, with at most 2 decimals"));
        if (!DateOnly.TryParseExact(body?.ReceivedOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var on)
            || on > DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5)))
        {
            errors.Add(new(0, "receivedOn", "must be a date like 2026-09-30, not in the future"));
        }

        if (mode is null) errors.Add(new(0, "mode", "must be one of " + string.Join(", ", PaymentModes)));
        if (reference?.Length > 60) errors.Add(new(0, "reference", "at most 60 characters"));
        if (errors.Count > 0) return Err(422, "validation_failed", "The receipt is not valid. Nothing was saved.", errors);

        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var (clientId, connected) = await CallerAsync(db, http, companyId);
            var account = await Visible(db, companyId, connected).FirstOrDefaultAsync(a => a.LoanAccountNo == accountNo);
            if (account is null) return Err(404, "not_found", $"No loan with account number {accountNo}.");

            var earlier = await db.Receipts.IgnoreQueryFilters().AsNoTracking()
                .Where(r => r.CompanyId == companyId && r.ExternalReceiptId == externalId).OrderBy(r => r.ReceiptNo).ToListAsync();
            if (earlier.Count > 0)
            {
                var same = earlier.All(r => r.Status == "Approved" && r.PartnerClientId == clientId && r.LoanAccountId == account.Id
                        && r.ReceivedOn == on && r.PaymentMode == mode)
                    && earlier.Sum(r => r.Amount) == amount;
                return same
                    ? Results.Ok(new { externalReceiptId = externalId, accountNumber = account.LoanAccountNo, results = await ResultsAsync(db, earlier) })
                    : Err(409, "conflict", "This externalReceiptId was already used with different values, or was reversed. Send a new id.");
            }

            var (rows, refused) = await ReceiptService.RecordPartnerAsync(db, account, externalId, clientId, amount, on, mode!, reference);
            if (refused is not null) return Err(409, "needs_attention", refused);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                continue; // a parallel post took the receipt number or this id: look again
            }

            log.LogInformation("AUDIT receipt {ExternalId} of {Amount} on {Account} Via {Partner} company {CompanyId}",
                externalId, amount, account.LoanAccountNo, Partner(http), companyId);
            return Results.Json(new
            {
                externalReceiptId = externalId, accountNumber = account.LoanAccountNo,
                results = rows.Select(r => new { instalmentNo = r.InstalmentNo, amount = r.Receipt.Amount, receiptNo = r.Receipt.ReceiptNo }),
            }, statusCode: 201);
        }
    }

    private static async Task<object> ResultsAsync(LosDbContext db, List<Receipt> receipts)
    {
        var ids = receipts.Select(r => r.InstalmentId).ToList();
        var numbers = await db.Instalments.IgnoreQueryFilters().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.No);
        return receipts.Select(r => new
        {
            instalmentNo = r.InstalmentId is { } id ? numbers.GetValueOrDefault(id) : 0, amount = r.Amount, receiptNo = r.ReceiptNo,
        });
    }

    private static async Task<IResult> ReverseReceiptAsync(
        string externalReceiptId, HttpContext http, IDbContextFactory<LosDbContext> dbFactory, ILogger<LosDbContext> log)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        await using var db = await dbFactory.CreateDbContextAsync();
        var (clientId, _) = await CallerAsync(db, http, companyId);
        var id = externalReceiptId.Trim();
        var receipts = await db.Receipts.IgnoreQueryFilters()
            .Where(r => r.CompanyId == companyId && r.ExternalReceiptId == id && r.PartnerClientId == clientId).ToListAsync();
        if (receipts.Count == 0) return Err(404, "not_found", $"No receipt with id {id}.");

        var accountId = receipts[0].LoanAccountId;
        var account = await db.LoanAccounts.IgnoreQueryFilters().AsNoTracking().FirstAsync(a => a.Id == accountId);
        if (receipts.Any(r => r.Status == "Approved"))
        {
            if (account.Status != "Active") return Err(409, "needs_attention", $"The loan is {account.Status.ToLowerInvariant()}.");
            await ReceiptService.ReverseAsync(db, receipts);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                return Err(409, "busy", "Another payment on this loan was saved at the same moment. Send the delete again.");
            }
            log.LogInformation("AUDIT receipt {ExternalId} reversed on {Account} Via {Partner} company {CompanyId}",
                id, account.LoanAccountNo, Partner(http), companyId);
        }

        return Results.Ok(new { reversed = true, externalReceiptId = id, accountNumber = account.LoanAccountNo });
    }

    // ---- GET /loan-events -------------------------------------------------------------------------

    private static async Task<IResult> LoanEventsAsync(HttpContext http, IDbContextFactory<LosDbContext> dbFactory, long? cursor, int? limit)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        var from = Math.Max(cursor ?? 0, 0);
        var size = Math.Clamp(limit ?? 200, 1, 500);
        await using var db = await dbFactory.CreateDbContextAsync();
        var (clientId, connected) = await CallerAsync(db, http, companyId);
        var visible = Visible(db, companyId, connected).Select(a => a.LoanAccountNo);
        var settled = DateTime.UtcNow - EventSettle;
        var found = await db.LoanEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.CompanyId == companyId && e.Id > from && visible.Contains(e.LoanAccountNo)
                && (e.OriginClientId == null || e.OriginClientId != clientId))
            .OrderBy(e => e.Id).Take(size + 1).ToListAsync();
        // stop at the first one still settling: skipping it and returning a later one would move the cursor past it for good
        found = found.TakeWhile(e => e.CreatedAt <= settled).ToList();
        var events = found.Take(size).ToList();

        return Results.Ok(new
        {
            events = events.Select(e => new
            {
                eventId = e.EventId, cursor = e.Id, type = e.Type, accountNumber = e.LoanAccountNo, instalmentNo = e.InstalmentNo,
                amount = e.Amount, date = Day(e.Date), mode = e.Mode, reference = e.Reference, receiptNo = e.ReceiptNo,
                origin = e.OriginClientId == null ? "lms" : "partner", externalReceiptId = e.ExternalReceiptId,
            }),
            nextCursor = events.Count > 0 ? events[^1].Id : from,
            more = found.Count > size,
        });
    }
}
