using System.Security.Claims;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>A returning customer's earlier PAN / Aadhaar check used again: same company, fingerprint, age, environment, AML never, re-check flow intact.</summary>
public sealed class VerificationReuseTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
    private const string Pan = "ABCPE1234F";
    private const string Aadhaar = "123412341234";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"reuse-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<LosDbContext> _options;
    private int _oldParty, _newParty;

    public VerificationReuseTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = Db();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { Id = 2, Name = "Other" });
        db.SaveChanges();
        db.Applications.AddRange(new Application { Id = "OLD", CompanyId = 1, Status = "Sanctioned" }, new Application { Id = "NEW", CompanyId = 1 },
            new Application { Id = "OTHER", CompanyId = 2, Status = "Sanctioned" });
        db.SaveChanges();
        db.DigioSettings.AddRange(new DigioSettings { CompanyId = 1, PanVerify = true, DigiLocker = true, Aml = true }, new DigioSettings { CompanyId = 2, PanVerify = true, DigiLocker = true });
        var old = Person("OLD");
        var fresh = Person("NEW");
        db.Parties.AddRange(old, fresh);
        db.SaveChanges();
        _oldParty = old.Id;
        _newParty = fresh.Id;
        AddEvidence(db, "OLD", _oldParty, "PAN", 1, Now.AddDays(-30), KycEvidenceCheck.Fingerprint(old));
        AddEvidence(db, "OLD", _oldParty, "AADHAAR", 1, Now.AddDays(-30), null);
        AddEvidence(db, "OLD", _oldParty, "AML", 1, Now.AddDays(-30), KycEvidenceCheck.AmlFingerprint(old));
        db.SaveChanges();
    }

    private static Party Person(string app) => new() { ApplicationId = app, PartyType = "Applicant", FullName = "Raj Kumar", Pan = Pan, Aadhaar = Aadhaar, DateOfBirth = new DateOnly(1990, 1, 1) };

    private static void AddEvidence(LosDbContext db, string app, int party, string subject, int company, DateTime at, string? fingerprint, string env = "Production", string verdict = "Verified") =>
        db.VerificationEvidence.Add(new VerificationEvidence
        {
            CompanyId = company, ApplicationId = app, PartyId = party, Subject = subject, Verdict = verdict, Summary = "Name matches",
            Environment = env, InputFingerprint = fingerprint, CreatedAt = at,
        });

    private ReusePerson Me(LosDbContext db) => ReusePerson.Of(db.Parties.IgnoreQueryFilters().Single(p => p.Id == _newParty));

    [Fact]
    public async Task SameCompany_SamePerson_OffersPanAndAadhaar_NotAml()
    {
        using var db = Db();
        var pan = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "PAN", true, Now);
        var aadhaar = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "AADHAAR", true, Now);
        var aml = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "AML", true, Now);
        Assert.Equal("OLD", pan.Offer!.ApplicationId);
        Assert.Equal(Now.AddDays(-30), pan.Offer.VerifiedAt);
        Assert.NotNull(aadhaar.Offer);
        Assert.Null(aml.Offer); // AML is never reused
    }

    [Fact]
    public async Task Apply_WritesOneVerifiedRow_PointingAtItsSource_AndCopiesNoIdentifiers()
    {
        using var db = Db();
        var n = await VerificationReuse.ApplyAllAsync(db, 1, "NEW", Me(db), true, "staff-1", Now);
        Assert.Equal(2, n);
        var rows = db.VerificationEvidence.IgnoreQueryFilters().Where(e => e.ApplicationId == "NEW").ToList();
        Assert.Equal(["AADHAAR", "PAN"], rows.Select(r => r.Subject).Order().ToArray());
        var pan = rows.Single(r => r.Subject == "PAN");
        Assert.Equal("Verified", pan.Verdict);
        Assert.Equal("OLD", pan.ReusedFromApplicationId);
        Assert.Equal("staff-1", pan.DecidedByUserId);
        Assert.Equal(Now.AddDays(-30), pan.SourceVerifiedAt);
        Assert.Null(pan.DigioRequestId); // no Digio call happened
        Assert.Empty(db.DigioRequests.IgnoreQueryFilters());
        Assert.True(db.Parties.IgnoreQueryFilters().Single(p => p.Id == _newParty).PanVerified);
    }

    [Fact]
    public async Task ReusedRow_MeetsTheKycGateTest_AndGoesStaleIfTheNameIsEditedAfterwards()
    {
        using var db = Db();
        await VerificationReuse.ApplyAllAsync(db, 1, "NEW", Me(db), true, "staff-1", Now);
        var party = db.Parties.IgnoreQueryFilters().Single(p => p.Id == _newParty);
        var pan = db.VerificationEvidence.IgnoreQueryFilters().Single(e => e.ApplicationId == "NEW" && e.Subject == "PAN");
        // exactly what KycEvidenceCheck.Passes asks: Verified, not stale for the party's fingerprint, not sandbox in production
        Assert.Equal("Verified", pan.Verdict);
        Assert.False(pan.IsStaleFor(KycEvidenceCheck.Fingerprint(party)));
        party.FullName = "Someone Else";
        Assert.True(pan.IsStaleFor(KycEvidenceCheck.Fingerprint(party)));
        Assert.DoesNotContain(db.VerificationEvidence.IgnoreQueryFilters(), e => e.ApplicationId == "NEW" && e.Subject == "AML"); // AML still needs its own check
    }

    [Fact]
    public async Task OtherCompany_IsNeverUsed()
    {
        using (var db = Db())
        {
            // an identical person verified in company 2 only
            var p = db.Parties.IgnoreQueryFilters().Single(x => x.Id == _oldParty);
            db.VerificationEvidence.RemoveRange(db.VerificationEvidence.IgnoreQueryFilters());
            p.ApplicationId = "OTHER";
            db.SaveChanges();
            AddEvidence(db, "OTHER", p.Id, "PAN", 2, Now.AddDays(-5), KycEvidenceCheck.Fingerprint(p));
            db.SaveChanges();
        }

        using var db2 = Db();
        var r = await VerificationReuse.FindAsync(db2, 1, "NEW", Me(db2), "PAN", true, Now);
        Assert.Null(r.Offer);
        Assert.Null(r.Note);
        Assert.Null(await VerificationReuse.ApplyAsync(db2, 1, "NEW", Me(db2), "PAN", true, "u", Now));
    }

    [Fact]
    public async Task ChangedNameOrDob_NoOffer_AndTheDetailsDifferNote()
    {
        using var db = Db();
        var me = Me(db) with { Name = "Rajesh Kumar" };
        var r = await VerificationReuse.FindAsync(db, 1, "NEW", me, "PAN", true, Now);
        Assert.Null(r.Offer);
        Assert.Contains("Details differ", r.Note);
        var dob = Me(db) with { Dob = new DateOnly(1991, 1, 1) };
        Assert.Contains("Details differ", (await VerificationReuse.FindAsync(db, 1, "NEW", dob, "PAN", true, Now)).Note);
        Assert.Contains("Details differ", (await VerificationReuse.FindAsync(db, 1, "NEW", me, "AADHAAR", true, Now)).Note);
    }

    [Fact]
    public async Task TooOld_PanAfter12Months_AadhaarAfter6Months()
    {
        using var db = Db();
        var panEdge = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "PAN", true, Now.AddDays(-30).AddDays(365));
        var panOld = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "PAN", true, Now.AddDays(-30).AddDays(366));
        var aadhaarEdge = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "AADHAAR", true, Now.AddDays(-30).AddDays(183));
        var aadhaarOld = await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "AADHAAR", true, Now.AddDays(-30).AddDays(184));
        Assert.NotNull(panEdge.Offer);
        Assert.Null(panOld.Offer);
        Assert.Contains("12 months", panOld.Note);
        Assert.NotNull(aadhaarEdge.Offer);
        Assert.Null(aadhaarOld.Offer);
        Assert.Contains("6 months", aadhaarOld.Note);
    }

    [Fact]
    public async Task OnlyVerified_CountsAndSandboxNeverSatisfiesProduction()
    {
        using (var db = Db())
        {
            db.VerificationEvidence.RemoveRange(db.VerificationEvidence.IgnoreQueryFilters());
            var p = db.Parties.IgnoreQueryFilters().Single(x => x.Id == _oldParty);
            AddEvidence(db, "OLD", p.Id, "PAN", 1, Now.AddDays(-3), KycEvidenceCheck.Fingerprint(p), verdict: "Mismatch");
            AddEvidence(db, "OLD", p.Id, "AADHAAR", 1, Now.AddDays(-3), null, env: "Sandbox");
            db.SaveChanges();
        }

        using var db2 = Db();
        Assert.Null((await VerificationReuse.FindAsync(db2, 1, "NEW", Me(db2), "PAN", true, Now)).Offer);
        Assert.Null((await VerificationReuse.FindAsync(db2, 1, "NEW", Me(db2), "AADHAAR", true, Now)).Offer);   // sandbox evidence, production company
        Assert.NotNull((await VerificationReuse.FindAsync(db2, 1, "NEW", Me(db2), "AADHAAR", false, Now)).Offer); // sandbox company: fine
    }

    [Fact]
    public async Task ReusedAgain_KeepsTheOriginalDate_SoAgeCannotBeExtended()
    {
        using (var db = Db())
        {
            await VerificationReuse.ApplyAsync(db, 1, "NEW", Me(db), "PAN", true, "u", Now);
            db.Applications.Add(new Application { Id = "THIRD", CompanyId = 1 });
            db.SaveChanges();
            db.Parties.Add(Person("THIRD"));
            db.SaveChanges();
        }

        using var db2 = Db();
        var third = ReusePerson.Of(db2.Parties.IgnoreQueryFilters().Single(p => p.ApplicationId == "THIRD"));
        var late = Now.AddDays(340); // 370 days after the ORIGINAL check, only 340 after the first reuse
        Assert.Null((await VerificationReuse.FindAsync(db2, 1, "THIRD", third, "PAN", true, late)).Offer);
    }

    [Fact]
    public async Task AlreadyOnFile_NothingIsOfferedOrApplied()
    {
        using var db = Db();
        Assert.NotNull(await VerificationReuse.ApplyAsync(db, 1, "NEW", Me(db), "PAN", true, "u", Now));
        Assert.Null((await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "PAN", true, Now)).Offer);
        Assert.Null(await VerificationReuse.ApplyAsync(db, 1, "NEW", Me(db), "PAN", true, "u", Now)); // no double row
        Assert.Equal(1, db.VerificationEvidence.IgnoreQueryFilters().Count(e => e.ApplicationId == "NEW" && e.Subject == "PAN"));
    }

    [Fact]
    public async Task SwitchedOffProduct_OffersNothing()
    {
        using var db = Db();
        db.DigioSettings.IgnoreQueryFilters().Single(s => s.CompanyId == 1).PanVerify = false;
        db.SaveChanges();
        Assert.Null((await VerificationReuse.FindAsync(db, 1, "NEW", Me(db), "PAN", true, Now)).Offer);
    }

    [Fact]
    public async Task VerifyAgain_AfterAReuse_NeedsAnAdminGrant_AndAFreshRunThenLocksAsToday()
    {
        using var db = Db();
        await VerificationReuse.ApplyAsync(db, 1, "NEW", Me(db), "PAN", true, "u", Now);
        var status = await VerificationLock.StatusAsync(db, 1, "NEW", _newParty, "PAN");
        Assert.True(status.Locked);                                   // a reused row counts as a result
        Assert.Contains("Verified on", status.Reason);
        Assert.False(await VerificationLock.TryBeginAsync(db, 1, "NEW", _newParty, "PAN")); // staff alone: refused, nothing sent

        db.VerificationRechecks.Add(new VerificationRecheck { CompanyId = 1, ApplicationId = "NEW", PartyId = _newParty, Subject = "PAN", Reason = "name changed", GrantedByUserId = "admin", GrantedAt = Now });
        db.SaveChanges();
        Assert.True(await VerificationLock.TryBeginAsync(db, 1, "NEW", _newParty, "PAN"));  // the grant is used up once
        Assert.False(await VerificationLock.TryBeginAsync(db, 1, "NEW", _newParty, "PAN"));
    }

    private LosDbContext Db()
    {
        var tenant = new TenantContext(new NoUser(), new HttpContextAccessor(), new ActingCompanyStore());
        tenant.EnsureLoadedAsync().GetAwaiter().GetResult();
        return new LosDbContext(_options, tenant);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private sealed class NoUser : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
