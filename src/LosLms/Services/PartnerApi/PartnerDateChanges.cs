using System.Globalization;
using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>
/// A partner app sends new EMI dates for one loan (docs/PARTNER-SYNC-CONTRACT.md section 4). All or nothing, by DueDateMove's rules.
/// Applied at once or held for the company's Admin, as the company chose.
/// </summary>
public static partial class PartnerLoanApi
{
    private const int MaxDateChanges = 360;

    public sealed record DateChangeIn(int? InstalmentNo, string? OldDueDate, string? NewDueDate);

    public sealed record DateChangesIn(string? ExternalChangeId, string? AccountNumber, string? Reason, List<DateChangeIn?>? Changes);

    private static void MapDateChanges(RouteGroupBuilder api)
    {
        api.MapPost("/due-date-changes", PostDateChangesAsync).RequireAuthorization(WritePolicy);
        api.MapGet("/due-date-changes/{**externalChangeId}", GetDateChangesAsync).RequireAuthorization(ReadPolicy);
    }

    /// <summary>The "apply without approval" switch. Only the company's own Admin may turn it; false = refused.</summary>
    public static async Task<bool> SetAutoApplyAsync(LosDbContext db, TenantContext who, bool on)
    {
        if (!who.IsAdmin || who.IsSuperAdmin || who.CompanyId is not { } companyId)
        {
            return false;
        }

        (await db.Companies.FirstAsync(c => c.Id == companyId)).ApplyPartnerDateChanges = on;
        await db.SaveChangesAsync();
        return true;
    }

    private static async Task<IResult> PostDateChangesAsync(
        DateChangesIn? body, HttpContext http, IDbContextFactory<LosDbContext> dbFactory, AdminRequestNotifier notifier,
        ILogger<LosDbContext> log)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        var externalId = body?.ExternalChangeId?.Trim() ?? string.Empty;
        var accountNo = body?.AccountNumber?.Trim() ?? string.Empty;
        var reason = body?.Reason?.Trim() ?? string.Empty;
        var errors = new List<RowError>();
        if (externalId.Length is 0 or > 60) errors.Add(new(0, "externalChangeId", "is required, at most 60 characters"));
        if (accountNo.Length is 0 or > 30) errors.Add(new(0, "accountNumber", "is required, at most 30 characters"));
        if (reason.Length > 500) errors.Add(new(0, "reason", "at most 500 characters"));
        var changes = new List<DueDateMove.DateChange>();
        if (body?.Changes is not { Count: > 0 and <= MaxDateChanges } sent)
        {
            errors.Add(new(0, "changes", $"must list 1 to {MaxDateChanges} instalments"));
        }
        else
        {
            for (var row = 1; row <= sent.Count; row++)
            {
                var c = sent[row - 1];
                var no = c?.InstalmentNo ?? 0;
                if (no < 1 || changes.Any(x => x.No == no)) errors.Add(new(row, "instalmentNo", "is required, each instalment once"));
                else if (!TryDay(c!.OldDueDate, out var was) || !TryDay(c.NewDueDate, out var on) || was == on)
                    errors.Add(new(row, "newDueDate", "oldDueDate and newDueDate must be different dates like 2026-09-30"));
                else changes.Add(new(no, was, on));
            }
        }

        if (errors.Count > 0) return Err(422, "validation_failed", "The change is not valid. Nothing was saved.", errors);

        var content = DueDateMove.Encode(changes);
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var (clientId, connected) = await CallerAsync(db, http, companyId);
            var account = await Visible(db, companyId, connected).Include(a => a.Instalments).FirstOrDefaultAsync(a => a.LoanAccountNo == accountNo);
            if (account is null) return Err(404, "not_found", $"No loan with account number {accountNo}.");

            if (await FindChangeAsync(db, companyId, clientId, externalId) is { } earlier)
            {
                return earlier.LoanAccountNo == account.LoanAccountNo && earlier.Changes == content
                    ? Results.Ok(Reply(earlier))
                    : Err(409, "conflict", "This externalChangeId was already used with different content. Send a new id.");
            }

            if (account.Status != "Active") return Err(409, "loan_not_active", $"The loan is {account.Status.ToLowerInvariant()}.");
            var now = DateTime.UtcNow;
            var refused = await DueDateMove.CheckListAsync(db, account, changes, DigioCollect.TodayIst(now));
            if (refused.Count > 0)
            {
                return Results.Json(new { error = "refused", message = "Nothing was changed.", details = refused }, statusCode: 409);
            }

            var apply = await db.Companies.AnyAsync(c => c.Id == companyId && c.ApplyPartnerDateChanges);
            var partner = Partner(http);
            var via = "Via " + partner + (reason.Length > 0 ? ": " + reason : string.Empty);
            var record = new PartnerDateChange
            {
                CompanyId = companyId, ClientId = clientId, PartnerName = partner, ExternalChangeId = externalId,
                LoanAccountNo = account.LoanAccountNo, Changes = content, CreatedAt = now,
                AdminRequest = new AdminRequest
                {
                    ApplicationId = account.ApplicationId, RequestType = AdminRequest.PartnerDueDates, RequestedAt = now,
                    RequestReason = via, SubjectKey = externalId,
                    Status = apply ? AdminRequest.Approved : AdminRequest.Pending, ReviewedAt = apply ? now : null,
                },
            };
            db.PartnerDateChanges.Add(record);
            if (apply)
            {
                DueDateMove.Apply(account, changes);
                db.EventOrigin = clientId;
            }

            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                continue; // a parallel post took this id, or a payment landed on one of the EMIs: look again
            }

            await notifier.NotifyAsync(companyId);
            log.LogInformation("AUDIT {Count} EMI date change(s) {ExternalId} on {Account} {Outcome} Via {Partner} company {CompanyId}",
                changes.Count, externalId, account.LoanAccountNo, apply ? "applied" : "sent for approval", partner, companyId);
            return Results.Json(Reply(record), statusCode: apply ? 201 : 202);
        }
    }

    private static async Task<IResult> GetDateChangesAsync(string externalChangeId, HttpContext http, IDbContextFactory<LosDbContext> dbFactory)
    {
        if (!TryCompany(http, out var companyId)) return Err(401, "unauthorized", "Token has no company.");
        await using var db = await dbFactory.CreateDbContextAsync();
        var (clientId, _) = await CallerAsync(db, http, companyId);
        var found = await FindChangeAsync(db, companyId, clientId, externalChangeId.Trim());
        return found is null ? Err(404, "not_found", $"No date change with id {externalChangeId}.") : Results.Ok(Reply(found));
    }

    private static Task<PartnerDateChange?> FindChangeAsync(LosDbContext db, int companyId, string clientId, string externalId) =>
        db.PartnerDateChanges.IgnoreQueryFilters().AsNoTracking().Include(x => x.AdminRequest)
            .FirstOrDefaultAsync(x => x.CompanyId == companyId && x.ClientId == clientId && x.ExternalChangeId == externalId);

    private static object Reply(PartnerDateChange x) => new
    {
        externalChangeId = x.ExternalChangeId,
        accountNumber = x.LoanAccountNo,
        status = x.AdminRequest!.Status switch { AdminRequest.Approved => "approved", AdminRequest.Pending => "pending", _ => "denied" },
        changes = DueDateMove.Decode(x.Changes).Select(c => new { instalmentNo = c.No, oldDueDate = Day(c.Was), newDueDate = Day(c.On) }),
        receivedAt = Utc(x.CreatedAt),
        decidedAt = x.AdminRequest.ReviewedAt is { } at ? Utc(at) : (DateTime?)null,
        note = x.AdminRequest.ReviewNote,
    };

    private static DateTime Utc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Utc);

    private static bool TryDay(string? s, out DateOnly day) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)
        && day.Year is >= 2000 and <= 2100; // the neighbour rule steps a day either side of each date
}
