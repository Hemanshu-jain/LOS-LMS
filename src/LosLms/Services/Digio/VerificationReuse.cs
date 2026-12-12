using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>The person as typed on the new application (a saved row or an unsaved form): the fields the match rule needs.</summary>
public sealed record ReusePerson(int PartyId, string? Pan, string? Aadhaar, string? Name, DateOnly? Dob)
{
    public static ReusePerson Of(Party p) => new(p.Id, p.Pan, p.Aadhaar, p.FullName, p.DateOfBirth);
    public static ReusePerson Of(PartyForm p) => new(p.Id, p.Pan, p.Aadhaar, p.FullName, p.DateOfBirth);
    internal string Fingerprint => KycEvidenceCheck.FingerprintOf(Pan, Name, Dob);
}

/// <summary>An earlier verification that can be used again. <see cref="VerifiedAt"/> is the ORIGINAL date (a reused row keeps its source's date).</summary>
public sealed record ReuseOffer(string Subject, long EvidenceId, string ApplicationId, DateTime VerifiedAt);

/// <summary>What the screen shows for one subject: an offer, or a short note why none (null/null = nothing earlier on file).</summary>
public sealed record ReuseResult(ReuseOffer? Offer, string? Note);

/// <summary>
/// A returning customer's earlier PAN / Aadhaar verification used again instead of a second Digio call (no call, no charge, no price needed).
/// Same company only. The earlier verdict must be Verified, in the same Digio environment rules, inside the age limit counted from the
/// ORIGINAL check, and the PAN+name+DOB fingerprint it was reached on must equal the new party's now. AML is never reused.
/// Only the verdict is copied (a new evidence row pointing at its source): no identifiers, files or Digio data.
/// </summary>
public static class VerificationReuse
{
    public static readonly TimeSpan PanMaxAge = TimeSpan.FromDays(365);
    public static readonly TimeSpan AadhaarMaxAge = TimeSpan.FromDays(183);

    public static readonly string[] Subjects = ["PAN", "AADHAAR"];

    private static TimeSpan MaxAge(string subject) => subject == "PAN" ? PanMaxAge : AadhaarMaxAge;

    public static async Task<ReuseResult> FindAsync(LosDbContext db, int companyId, string applicationId, ReusePerson me, string subject, bool production, DateTime now)
    {
        if (Array.IndexOf(Subjects, subject) < 0 || me.PartyId == 0)
        {
            return new(null, null);
        }

        var settings = await db.DigioSettings.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.CompanyId == companyId);
        if (settings is null || !(subject == "PAN" ? settings.PanVerify : settings.DigiLocker))
        {
            return new(null, null);
        }

        // the new party must belong to this company and application, and have nothing on file yet (otherwise there is nothing to reuse into)
        var mine = await db.Parties.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(p => p.Id == me.PartyId && p.ApplicationId == applicationId && p.Application!.CompanyId == companyId);
        if (!mine || (await VerificationLock.StatusAsync(db, companyId, applicationId, me.PartyId, subject)).HasResult)
        {
            return new(null, null);
        }

        var key = Blank(subject == "PAN" ? me.Pan : me.Aadhaar);
        if (key is null)
        {
            return new(null, null);
        }

        var sources = await db.Parties.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.ApplicationId != applicationId && p.Application!.CompanyId == companyId
                && (subject == "PAN" ? p.Pan == key : p.Aadhaar == key))
            .ToListAsync();
        if (sources.Count == 0)
        {
            return new(null, null);
        }

        var ids = sources.Select(s => s.Id).ToList();
        var evidence = await db.VerificationEvidence.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.CompanyId == companyId && e.Subject == subject && e.PartyId != null && ids.Contains(e.PartyId.Value) && e.Verdict == "Verified")
            .ToListAsync();
        var usable = evidence.Where(e => !(production && e.Environment == "Sandbox")).ToList();
        if (usable.Count == 0)
        {
            return new(null, null);
        }

        var fresh = usable.Where(e => now - (e.SourceVerifiedAt ?? e.CreatedAt) <= MaxAge(subject)).ToList();
        if (fresh.Count == 0)
        {
            return new(null, $"The earlier {Label(subject)} check is older than {(subject == "PAN" ? "12" : "6")} months: verify again.");
        }

        var mineFingerprint = me.Fingerprint;
        foreach (var e in fresh.OrderByDescending(e => e.SourceVerifiedAt ?? e.CreatedAt).ThenByDescending(e => e.Id))
        {
            var source = sources.First(s => s.Id == e.PartyId);
            // the fingerprint the check was reached on; a first-hand Aadhaar check has none, so the earlier person's current PAN+name+DOB stands in for it
            var theirs = e.InputFingerprint ?? (subject == "PAN" ? null : KycEvidenceCheck.Fingerprint(source));
            if (theirs is not null && theirs == mineFingerprint && !string.IsNullOrWhiteSpace(me.Name))
            {
                return new(new ReuseOffer(subject, e.Id, source.ApplicationId, e.SourceVerifiedAt ?? e.CreatedAt), null);
            }
        }

        return new(null, "Details differ from the verified record (PAN, name or date of birth): verify again.");
    }

    /// <summary>Writes the reused verdict. Re-runs <see cref="FindAsync"/> so nothing the screen sent is trusted. Returns the offer used, or null.</summary>
    public static async Task<ReuseOffer?> ApplyAsync(LosDbContext db, int companyId, string applicationId, ReusePerson me, string subject, bool production, string? userId, DateTime now)
    {
        var offer = (await FindAsync(db, companyId, applicationId, me, subject, production, now)).Offer;
        if (offer is null)
        {
            return null;
        }

        var source = await db.VerificationEvidence.IgnoreQueryFilters().AsNoTracking().FirstAsync(e => e.Id == offer.EvidenceId && e.CompanyId == companyId);
        db.VerificationEvidence.Add(new VerificationEvidence
        {
            CompanyId = companyId, ApplicationId = applicationId, PartyId = me.PartyId, Subject = subject, Verdict = "Verified",
            Summary = Cut($"Reused from {offer.ApplicationId}: {source.Summary}", 300),
            Environment = source.Environment, InputFingerprint = me.Fingerprint, // Aadhaar too: the gate then treats it as stale if the name/DOB/PAN are edited afterwards,
            DecidedByUserId = userId, CreatedAt = now,
            ReusedFromApplicationId = offer.ApplicationId, ReusedFromEvidenceId = offer.EvidenceId, SourceVerifiedAt = offer.VerifiedAt,
        });
        var party = await db.Parties.IgnoreQueryFilters().FirstAsync(p => p.Id == me.PartyId);
        if (subject == "PAN") { party.PanVerified = true; } else { party.AadhaarVerified = true; }
        await db.SaveChangesAsync();
        return offer;
    }

    /// <summary>The "Copy details" action: every subject that qualifies. Returns how many checks were reused.</summary>
    public static async Task<int> ApplyAllAsync(LosDbContext db, int companyId, string applicationId, ReusePerson me, bool production, string? userId, DateTime now)
    {
        var n = 0;
        foreach (var subject in Subjects)
        {
            if (await ApplyAsync(db, companyId, applicationId, me, subject, production, userId, now) is not null) { n++; }
        }

        return n;
    }

    private static string Label(string subject) => subject == "PAN" ? "PAN" : "Aadhaar";
    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
}
