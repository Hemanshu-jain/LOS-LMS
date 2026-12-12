using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>Where one check stands. <see cref="Locked"/> = done and no re-check allowed (the button is disabled); <see cref="GrantOpen"/> = an Admin allowed one more run.</summary>
public sealed record LockStatus(bool HasResult, DateTime? VerifiedOn, bool GrantOpen, string? Verdict = null)
{
    public bool Locked => HasResult && !GrantOpen;

    /// <summary>"Verified on 29 Oct 2026" when locked (or "Checked on ..." when the verdict was a mismatch: it was not verified), else null (the button's disabled reason).</summary>
    public string? Reason => Locked
        ? (Verdict is "Mismatch" or "Failed" or "AcceptedMismatch" ? "Checked on " : "Verified on ") + (VerifiedOn is { } d ? d.ToLocalTime().ToString("d MMM yyyy") : "an earlier date")
        : null;

    public static readonly LockStatus Open = new(false, null, false);
}

/// <summary>
/// The owner's rule: no accidental API over-use. Once a check has a result on file (the newest evidence for that subject is Verified, Mismatch
/// or AcceptedMismatch) it cannot be run again until an Admin allows ONE re-check with a reason. Every verify method asks
/// <see cref="TryBeginAsync(LosDbContext,int,string,int?,string)"/> before it sends anything to Digio; the buttons only mirror <see cref="StatusAsync"/>.
/// </summary>
public static class VerificationLock
{
    public const string Refusal = "Already verified. Ask an Admin to allow a re-check.";

    private static readonly string[] Counts = ["Verified", "Mismatch", "AcceptedMismatch"];

    public static async Task<LockStatus> StatusAsync(LosDbContext db, int companyId, string applicationId, int? partyId, string subject)
    {
        var evidence = await db.VerificationEvidence.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.CompanyId == companyId && e.ApplicationId == applicationId && e.PartyId == partyId && e.Subject == subject && Counts.Contains(e.Verdict))
            .OrderByDescending(e => e.Id).Select(e => new { CreatedAt = e.SourceVerifiedAt ?? e.CreatedAt, e.Verdict }).FirstOrDefaultAsync();
        DateTime? when = evidence?.CreatedAt;
        var verdict = evidence?.Verdict;

        // The penny drop predates evidence: an existing Matched / NotMatched on the bank row counts as done.
        if (evidence is null && subject == "BANK_ACCOUNT")
        {
            var bank = await db.BankDetails.IgnoreQueryFilters().AsNoTracking()
                .Where(b => b.ApplicationId == applicationId && (b.PennyDropStatus == "Matched" || b.PennyDropStatus == "NotMatched"))
                .Select(b => new { b.PennyDropCheckedAt, b.PennyDropStatus }).FirstOrDefaultAsync();
            if (bank is not null)
            {
                when = bank.PennyDropCheckedAt ?? DateTime.UtcNow;
                verdict = bank.PennyDropStatus == "Matched" ? "Verified" : "Mismatch";
            }
        }

        if (when is null)
        {
            return LockStatus.Open;
        }

        var open = await db.VerificationRechecks.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(g => g.CompanyId == companyId && g.ApplicationId == applicationId && g.PartyId == partyId && g.Subject == subject && g.UsedAt == null);
        return new(true, when, open, verdict);
    }

    /// <summary>
    /// True when the run may go ahead: nothing on file yet, or an Admin's grant was used up right now (atomically, so two clicks cannot share
    /// one grant). Call it after the cheap input checks and any "same inputs, answer already on file" shortcut, immediately before the Digio call.
    /// </summary>
    public static async Task<bool> TryBeginAsync(LosDbContext db, int companyId, string applicationId, int? partyId, string subject)
    {
        if (!(await StatusAsync(db, companyId, applicationId, partyId, subject)).HasResult)
        {
            return true;
        }

        var grant = await db.VerificationRechecks.IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.CompanyId == companyId && g.ApplicationId == applicationId && g.PartyId == partyId && g.Subject == subject && g.UsedAt == null)
            .OrderBy(g => g.Id).Select(g => (long?)g.Id).FirstOrDefaultAsync();
        return grant is { } id
            && await db.VerificationRechecks.IgnoreQueryFilters().Where(g => g.Id == id && g.UsedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.UsedAt, DateTime.UtcNow)) == 1;
    }

    public static async Task<bool> TryBeginAsync(IDbContextFactory<LosDbContext> factory, int companyId, string applicationId, int? partyId, string subject)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await TryBeginAsync(db, companyId, applicationId, partyId, subject);
    }

    /// <summary>
    /// An Admin / SuperAdmin allows one re-check, with a reason. Returns null when granted, else why not. Only a check that is actually
    /// locked can be granted, and only one open grant at a time.
    /// </summary>
    public static async Task<string?> GrantAsync(LosDbContext db, int companyId, string applicationId, int? partyId, string subject, string? reason, string adminUserId, string? adminName)
    {
        if (!db.IsElevatedUser)
        {
            return "Only an Admin can allow a re-check.";
        }

        var why = reason?.Trim() ?? "";
        if (why.Length < 5)
        {
            return "Give a reason (at least a few words).";
        }

        var status = await StatusAsync(db, companyId, applicationId, partyId, subject);
        if (!status.HasResult)
        {
            return "Nothing has been verified yet, so there is nothing to re-check.";
        }

        if (status.GrantOpen)
        {
            return "A re-check is already allowed.";
        }

        var ask = await PendingAskAsync(db, applicationId, partyId, subject);
        if (ask is not null && ask.RequestedByUserId == adminUserId)
        {
            return "Whoever raised a request cannot decide it.";
        }

        db.VerificationRechecks.Add(new VerificationRecheck
        {
            CompanyId = companyId, ApplicationId = applicationId, PartyId = partyId, Subject = subject, Reason = why[..Math.Min(300, why.Length)],
            GrantedByUserId = adminUserId, GrantedByName = adminName is { Length: > 100 } ? adminName[..100] : adminName, GrantedAt = DateTime.UtcNow,
        });
        if (ask is not null)
        {
            await CloseAskAsync(db, ask.Id, AdminRequest.Approved, why, adminUserId);
        }

        await db.SaveChangesAsync();
        return null;
    }

    // ---- "Ask Admin": staff cannot allow a re-check, so they raise an ordinary Admin request that the Allow re-check form answers ----

    public static string KeyOf(string subject, int? partyId) => subject + "|" + partyId;

    public static (string Subject, int? PartyId) ParseKey(string? key)
    {
        var parts = (key ?? "").Split('|');
        return (parts[0], parts.Length > 1 && int.TryParse(parts[1], out var id) ? id : null);
    }

    /// <summary>The request staff raised for this check that no Admin has decided yet (at most one: <see cref="AskAsync"/> refuses a second).</summary>
    public static Task<AdminRequest?> PendingAskAsync(LosDbContext db, string applicationId, int? partyId, string subject)
    {
        var key = KeyOf(subject, partyId);
        return db.AdminRequests.AsNoTracking().FirstOrDefaultAsync(r => r.ApplicationId == applicationId && r.RequestType == AdminRequest.RecheckRequest
            && r.Status == AdminRequest.Pending && r.SubjectKey == key);
    }

    /// <summary>Staff ask for a re-check, with a reason. Returns null when raised, else why not. An Admin allows the re-check directly instead.</summary>
    public static async Task<string?> AskAsync(LosDbContext db, int companyId, string applicationId, int? partyId, string subject, string? reason, string userId)
    {
        if (db.IsElevatedUser)
        {
            return "An Admin can allow the re-check directly.";
        }

        var why = reason?.Trim() ?? "";
        if (why.Length < 5)
        {
            return "Give a reason (at least a few words).";
        }

        var status = await StatusAsync(db, companyId, applicationId, partyId, subject);
        if (!status.HasResult || status.GrantOpen)
        {
            return status.GrantOpen ? "A re-check is already allowed." : "Nothing has been verified yet, so there is nothing to re-check.";
        }

        if (await PendingAskAsync(db, applicationId, partyId, subject) is not null)
        {
            return "A re-check for this is already waiting for an Admin.";
        }

        db.AdminRequests.Add(new AdminRequest
        {
            ApplicationId = applicationId, RequestType = AdminRequest.RecheckRequest, RequestedByUserId = userId, RequestedAt = DateTime.UtcNow,
            RequestReason = why[..Math.Min(1000, why.Length)], SubjectKey = KeyOf(subject, partyId),
        });
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>An Admin says no, with a reason. Whoever raised it cannot decide it. Returns null when denied, else why not.</summary>
    public static async Task<string?> DenyAskAsync(LosDbContext db, string applicationId, int? partyId, string subject, string? note, string adminUserId)
    {
        if (!db.IsElevatedUser)
        {
            return "Only an Admin can decide this.";
        }

        if (await PendingAskAsync(db, applicationId, partyId, subject) is not { } ask)
        {
            return "That request is not waiting any more.";
        }

        if (ask.RequestedByUserId == adminUserId)
        {
            return "Whoever raised a request cannot decide it.";
        }

        var why = note?.Trim() ?? "";
        if (why.Length < 5)
        {
            return "Give the reason for denying.";
        }

        await CloseAskAsync(db, ask.Id, AdminRequest.Denied, why, adminUserId);
        await db.SaveChangesAsync();
        return null;
    }

    private static async Task CloseAskAsync(LosDbContext db, int requestId, string status, string note, string adminUserId)
    {
        var row = await db.AdminRequests.FirstAsync(r => r.Id == requestId);
        row.Status = status;
        row.ReviewedByUserId = adminUserId;
        row.ReviewedAt = DateTime.UtcNow;
        row.ReviewNote = note[..Math.Min(1000, note.Length)];
    }
}
