using System.Net;
using System.Security.Claims;
using System.Text.Json;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>A partner app sending new EMI dates (PartnerDateChanges.cs), over the same seeded loan: three EMIs of 1000.</summary>
public sealed partial class PartnerSyncApiTests
{
    private static readonly DateOnly Today = DigioCollect.TodayIst(DateTime.UtcNow);

    private static DateOnly Due(int no) => Today.AddDays(10 + 30 * (no - 1));

    /// <summary>The seeded dates are fixed in the past; put them ahead of today without raising events.</summary>
    private void Setup(bool autoApply = true)
    {
        using var db = NewContext();
        for (var no = 1; no <= 3; no++)
        {
            var (n, date) = (no, Due(no));
            db.Instalments.IgnoreQueryFilters().Where(i => i.No == n).ExecuteUpdate(s => s.SetProperty(i => i.DueDate, date));
        }

        db.Companies.ExecuteUpdate(s => s.SetProperty(c => c.ApplyPartnerDateChanges, autoApply));
        if (!db.Users.IgnoreQueryFilters().Any(u => u.Id == "admin"))
        {
            db.Users.Add(new ApplicationUser { Id = "admin", UserName = "admin", NormalizedUserName = "ADMIN", DisplayName = "Admin", CompanyId = A });
            db.SaveChanges();
        }
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    private static object Change(string id, params (int No, int ShiftDays)[] changes) => Body(id, Acc, changes);

    private static object Body(string id, string account, params (int No, int ShiftDays)[] changes) => new
    {
        externalChangeId = id, accountNumber = account,
        changes = changes.Select(c => new { instalmentNo = c.No, oldDueDate = Iso(Due(c.No)), newDueDate = Iso(Due(c.No).AddDays(c.ShiftDays)) }),
    };

    private Task<HttpResponseMessage> Post(object body, int company = A) => Send(HttpMethod.Post, "/api/v1/due-date-changes", body, company);

    private DateOnly[] Dates()
    {
        using var db = NewContext();
        return db.Instalments.IgnoreQueryFilters().Where(i => i.LoanAccount!.LoanAccountNo == Acc).OrderBy(i => i.No).Select(i => i.DueDate).ToArray();
    }

    private static DateOnly[] Unmoved() => new[] { Due(1), Due(2), Due(3) };

    private static async Task<List<(int No, string Code)>> Refusals(HttpResponseMessage reply)
    {
        Assert.Equal(HttpStatusCode.Conflict, reply.StatusCode);
        var body = await Json(reply);
        Assert.Equal("refused", body.GetProperty("error").GetString());
        return body.GetProperty("details").EnumerateArray()
            .Select(d => (d.GetProperty("instalmentNo").GetInt32(), d.GetProperty("code").GetString()!)).ToList();
    }

    private async Task<List<JsonElement>> Feed() =>
        (await Json(await Send(HttpMethod.Get, "/api/v1/loan-events"))).GetProperty("events").EnumerateArray().ToList();

    [Fact]
    public async Task DateChange_IsAllOrNothing_AndNamesEveryBadEmi()
    {
        Setup();
        using (var db = NewContext())
        {
            db.Instalments.IgnoreQueryFilters().Where(i => i.No == 2).ExecuteUpdate(s => s.SetProperty(i => i.Status, "Paid"));
        }

        var bad = await Post(Change("C-1", (1, 5), (2, 5), (3, -100)));

        Assert.Equal(new[] { (2, "paid"), (3, "date_passed") }, await Refusals(bad));
        Assert.Equal(Unmoved(), Dates());
        // refused changes are not kept, so the same id can be sent again
        Assert.Equal(HttpStatusCode.Created, (await Post(Change("C-1", (1, 5)))).StatusCode);
    }

    [Theory]
    [InlineData("Paid", 5, "paid")]
    [InlineData("Bounced", 5, "bounced")]
    [InlineData("Presented", 5, "debit_on_the_way")]
    [InlineData("Due", -10, "date_passed")]
    [InlineData("Due", 30, "neighbour")]
    public async Task DateChange_RefusalCodes(string status, int shift, string code)
    {
        Setup();
        using (var db = NewContext())
        {
            db.Instalments.IgnoreQueryFilters().Where(i => i.No == 1).ExecuteUpdate(s => s.SetProperty(i => i.Status, status));
        }

        Assert.Equal(new[] { (1, code) }, await Refusals(await Post(Change("C-1", (1, shift)))));
        Assert.Equal(Unmoved(), Dates());
    }

    [Fact]
    public async Task DateChange_DebitRowStaleDate_AndClosedLoan_AreRefused()
    {
        Setup();
        var stale = new { externalChangeId = "C-1", accountNumber = Acc, changes = new[]
            { new { instalmentNo = 1, oldDueDate = Iso(Due(1).AddDays(-1)), newDueDate = Iso(Due(1).AddDays(3)) } } };
        Assert.Equal(new[] { (1, "conflict") }, await Refusals(await Post(stale)));

        using (var db = NewContext())
        {
            var id = db.Instalments.IgnoreQueryFilters().Single(i => i.LoanAccount!.LoanAccountNo == Acc && i.No == 1).Id;
            db.Presentations.Add(new Presentation { Id = "p1", CompanyId = A, InstalmentId = id, Status = "Sent", Amount = 1000m });
            db.SaveChanges();
        }

        Assert.Equal(new[] { (1, "debit_on_the_way") }, await Refusals(await Post(Change("C-2", (1, 3)))));

        using (var db = NewContext())
        {
            db.LoanAccounts.IgnoreQueryFilters().Where(a => a.LoanAccountNo == Acc).ExecuteUpdate(s => s.SetProperty(a => a.Status, "Closed"));
        }

        var closed = await Post(Change("C-3", (2, 3)));
        Assert.Equal("loan_not_active", (await Json(closed)).GetProperty("error").GetString());
        Assert.Equal(Unmoved(), Dates());
    }

    [Fact]
    public async Task DateChange_AnotherCompanysOrAnOldLoan_AReadToken_AndBadInput_AreRefused()
    {
        Setup();
        Assert.Equal(HttpStatusCode.NotFound, (await Post(Change("C-1", (1, 5)), company: B)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post(Body("C-1", "APP-OLD", (1, 5)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await Send(HttpMethod.Post, "/api/v1/due-date-changes", Change("C-1", (1, 5)), scope: "loans:read")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(Change("C-1", (1, 5), (1, 6)))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(Change("C-1", (1, 0)))).StatusCode);
        var absurd = new { externalChangeId = "C-1", accountNumber = Acc, changes = new[] { new { instalmentNo = 2, oldDueDate = Iso(Due(2)), newDueDate = "0001-01-01" } } };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Post(absurd)).StatusCode);
        Assert.Equal(Unmoved(), Dates());

        Assert.Equal(HttpStatusCode.Created, (await Post(Change("C-1", (1, 5)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/api/v1/due-date-changes/C-1", company: B)).StatusCode);
    }

    [Fact]
    public async Task DateChange_ARepeatGetsTheSameAnswer_AndOtherContentUnderTheSameIdIsRefused()
    {
        Setup();
        Assert.Equal(HttpStatusCode.Created, (await Post(Change("PV/1", (1, 5)))).StatusCode);
        var again = await Post(Change("PV/1", (1, 5))); // the old date in it no longer matches LOS: the stored answer wins
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("approved", (await Json(again)).GetProperty("status").GetString());
        var other = await Post(Change("PV/1", (1, 6)));
        Assert.Equal("conflict", (await Json(other)).GetProperty("error").GetString());
        Assert.Equal(Due(1).AddDays(5), Dates()[0]);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/v1/due-date-changes/PV/1")).StatusCode);
    }

    [Fact]
    public async Task DateChange_TheLastEmiLimit_IsLiftedOnlyWhenTheWholeRestShifts()
    {
        Setup();
        // one month is the most for the last EMI alone, and for a list that leaves an EMI in between behind
        Assert.Equal(new[] { (3, "last_limit") }, await Refusals(await Post(Change("C-1", (3, 90)))));
        Assert.Equal(new[] { (3, "last_limit") }, await Refusals(await Post(Change("C-2", (1, 5), (3, 90)))));

        Assert.Equal(HttpStatusCode.Created, (await Post(Change("C-3", (2, 90), (3, 90)))).StatusCode);
        Assert.Equal(new[] { Due(1), Due(2).AddDays(90), Due(3).AddDays(90) }, Dates());
        using var db = NewContext();
        Assert.Equal(Due(3), db.Instalments.IgnoreQueryFilters().Single(i => i.LoanAccount!.LoanAccountNo == Acc && i.No == 3).OriginalDueDate);
    }

    [Fact]
    public async Task DateChange_AppliedAtOnce_IsRecordedAsViaTheApp_AndNotEchoedBack()
    {
        Setup(autoApply: true);
        var reply = await Post(Change("C-1", (1, 5), (2, 5)));
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal(new[] { Due(1).AddDays(5), Due(2).AddDays(5), Due(3) }, Dates());

        using var db = NewContext();
        var request = Assert.Single(db.AdminRequests.IgnoreQueryFilters().ToList());
        Assert.Equal((AdminRequest.PartnerDueDates, AdminRequest.Approved), (request.RequestType, request.Status));
        Assert.StartsWith("Via ", request.RequestReason);
        var events = db.LoanEvents.IgnoreQueryFilters().ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(("emi.rescheduled", "lc_paavan"), (e.Type, e.OriginClientId)));
        Assert.Empty(await Feed());
    }

    [Fact]
    public async Task DateChange_WaitsForAnAdmin_ThenAppliesWithoutEcho()
    {
        Setup(autoApply: false);
        var reply = await Post(Change("C-1", (1, 5)));
        Assert.Equal(HttpStatusCode.Accepted, reply.StatusCode);
        Assert.Equal("pending", (await Json(reply)).GetProperty("status").GetString());
        Assert.Equal(Unmoved(), Dates());

        var (ok, message) = await Decide(approve: true);

        Assert.True(ok, message);
        Assert.Equal(Due(1).AddDays(5), Dates()[0]);
        Assert.Empty(await Feed());
        Assert.Equal("approved", await StatusOf("C-1"));
    }

    [Fact]
    public async Task DateChange_IsCheckedAgainAtApproval_AndADenialReachesTheApp()
    {
        Setup(autoApply: false);
        await Post(Change("C-1", (1, 5), (2, 5)));
        using (var db = NewContext())
        {
            db.Instalments.IgnoreQueryFilters().Where(i => i.No == 2).ExecuteUpdate(s => s.SetProperty(i => i.Status, "Paid"));
        }

        var (ok, message) = await Decide(approve: true);
        Assert.False(ok);
        Assert.Contains("EMI 2", message);
        Assert.Equal(Unmoved(), Dates());
        Assert.Equal("pending", await StatusOf("C-1"));

        Assert.True((await Decide(approve: false, note: "already paid")).Ok);
        Assert.Equal("denied", await StatusOf("C-1"));
    }

    [Fact]
    public async Task DateChange_AMoveMadeInLms_StillReachesTheApp()
    {
        Setup();
        using (var db = NewContext())
        {
            db.Instalments.IgnoreQueryFilters().First(i => i.LoanAccount!.LoanAccountNo == Acc && i.No == 1).DueDate = Due(1).AddDays(2);
            db.SaveChanges();
        }

        Assert.Equal("emi.rescheduled", Assert.Single(await Feed()).GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(TenantContext.AdminRole, true)]
    [InlineData(TenantContext.StaffRole, false)]
    [InlineData(TenantContext.SuperAdminRole, false)]
    public async Task DateChange_OnlyACompanyAdminTurnsAutoApplyOn(string role, bool allowed)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
            { new Claim(ClaimTypes.Role, role), new Claim(TenantContext.CompanyIdClaim, A.ToString()) }, "test"));
        var tenant = new TenantContext(new FakeAuth(principal), new HttpContextAccessor(), new ActingCompanyStore());
        await tenant.EnsureLoadedAsync();
        await using var db = new LosDbContext(_options, tenant);
        Assert.False(db.Companies.AsNoTracking().Single(c => c.Id == A).ApplyPartnerDateChanges); // off by default

        Assert.Equal(allowed, await PartnerLoanApi.SetAutoApplyAsync(db, tenant, true));

        Assert.Equal(allowed, db.Companies.AsNoTracking().Single(c => c.Id == A).ApplyPartnerDateChanges);
    }

    private async Task<(bool Ok, string Message)> Decide(bool approve, string? note = null)
    {
        await using var db = NewContext();
        return await DueDateMove.DecideAsync(db, db.AdminRequests.IgnoreQueryFilters().Single().Id, approve, note, "admin");
    }

    private async Task<string?> StatusOf(string id) =>
        (await Json(await Send(HttpMethod.Get, "/api/v1/due-date-changes/" + id))).GetProperty("status").GetString();
}
