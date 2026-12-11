using System.Security.Claims;
using System.Text.Json;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>Early / part collection (CollectEarly.cs): the money rules, on the same fake Digio and seeded loan as the scheduler tests.</summary>
public sealed partial class DigioCollectTests
{
    private string? _signedIn;

    private LosDbContext As(string role)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, role), new(TenantContext.CompanyIdClaim, "1") };
        if (role == "admin") { claims.Add(new Claim(ClaimTypes.Role, TenantContext.AdminRole)); }
        var tenant = new TenantContext(new SignedIn(new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))), new HttpContextAccessor(), new ActingCompanyStore());
        tenant.EnsureLoadedAsync().GetAwaiter().GetResult();
        return new LosDbContext(_options, tenant);
    }

    private Instalment Emi(int no)
    {
        using var db = Anonymous();
        return db.Instalments.IgnoreQueryFilters().AsNoTracking().Single(i => i.No == no);
    }

    private Task<string?> Ask(int no, decimal amount, DateOnly on, bool agreed = true)
    {
        using (var db = Anonymous()) // a request points at the user who raised it
        {
            foreach (var who in new[] { "staff", "admin" }.Where(who => !db.Users.IgnoreQueryFilters().Any(u => u.Id == who)))
            {
                db.Users.Add(new ApplicationUser { Id = who, UserName = who, NormalizedUserName = who.ToUpperInvariant(), DisplayName = who, CompanyId = 1 });
            }

            db.SaveChanges();
        }

        _signedIn = "staff";
        return Collect().RequestEarlyAsync(Emi(no).Id, amount, on, "customer asked", agreed, "staff", _now);
    }

    private async Task<(bool Ok, string Message)> Decide(string who = "admin", bool approve = true, string? note = null)
    {
        _signedIn = who == "staff" ? "staff" : "admin";
        int id;
        using (var db = Anonymous()) { id = db.AdminRequests.IgnoreQueryFilters().OrderByDescending(r => r.Id).First().Id; }
        return await Collect().DecideEarlyAsync(id, approve, note, who, _now);
    }

    private List<Presentation> Debits()
    {
        using var db = Anonymous();
        return db.Presentations.IgnoreQueryFilters().AsNoTracking().OrderBy(p => p.Attempt).ToList();
    }

    [Fact]
    public async Task Early_NothingIsDebited_UntilADifferentAdminApproves_AndASecondApprovalAddsNothing()
    {
        Assert.Null(await Ask(1, 4000m, _today.AddDays(1)));
        Assert.Empty(Debits());
        Assert.Empty(_digio.Calls);

        Assert.False((await Decide("staff")).Ok);   // not an Admin, and the requester
        Assert.Empty(Debits());

        var ok = await Decide();
        Assert.True(ok.Ok, ok.Message);
        Assert.False((await Decide()).Ok);

        var p = Assert.Single(Debits());
        Assert.Equal((4000m, _today.AddDays(1), "Sent"), (p.Amount, p.SettlementDate, p.Status));
        Assert.NotNull(p.RequestId);
        using var body = JsonDocument.Parse(Assert.Single(_digio.Calls).Body);
        Assert.Equal(400000L, body.RootElement.GetProperty("amount_in_paise").GetInt64());
        Assert.Equal(p.Id, body.RootElement.GetProperty("unique_key").GetString());
        Assert.Equal("Presented", Emi(1).Status);

        _signedIn = null;
        Assert.Equal(0, await Collect().PresentDueAsync(_now)); // never a second debit for the same EMI
    }

    [Fact]
    public async Task Early_Refusals_OverOutstanding_OverMandateMax_BadDate_TheScheduledDebitItself_NoAgreement_Duplicates()
    {
        var emi = Emi(1);
        Assert.NotNull(await Ask(1, emi.Emi + 1m, _today.AddDays(1)));          // more than is due
        Assert.NotNull(await Ask(1, 0m, _today.AddDays(1)));
        Assert.NotNull(await Ask(1, 100m, _today));                             // no time for the bank
        Assert.NotNull(await Ask(1, 100m, emi.DueDate.AddDays(1)));             // later than due: that is moving the date
        Assert.NotNull(await Ask(1, emi.Emi, emi.DueDate));                     // exactly the scheduled debit
        Assert.NotNull(await Ask(1, 100m, _today.AddDays(1), agreed: false));
        using (var db = Anonymous()) { db.EnachMandates.IgnoreQueryFilters().Single().MaximumAmount = 500m; db.SaveChanges(); }
        Assert.NotNull(await Ask(1, 600m, _today.AddDays(1)));                  // over the mandate maximum

        Assert.Null(await Ask(1, 500m, _today.AddDays(1)));
        Assert.NotNull(await Ask(1, 400m, _today.AddDays(1)));                  // one is already waiting
        Assert.False((await Decide(approve: false)).Ok);                        // a denial needs a note
        Assert.True((await Decide(approve: false, note: "no")).Ok);
        Assert.Empty(Debits());
    }

    [Fact]
    public async Task Early_ApprovalRechecks_WhenTheScheduledDebitWentOutFirst()
    {
        Assert.Null(await Ask(1, 100m, _today.AddDays(1)));
        _signedIn = null;
        Assert.Equal(1, await Collect().PresentDueAsync(_now));

        Assert.False((await Decide()).Ok);
        Assert.Single(Debits());
    }

    [Fact]
    public async Task Early_ASuccessfulPart_LeavesTheRestDue_AndNothingElseIsDebitedForIt()
    {
        Assert.Null(await Ask(1, 4000m, Emi(1).DueDate));
        Assert.True((await Decide()).Ok);
        _digio.On("GET", "/v3/client/nach_debit/scheduled/by_reference_id/" + Debits()[0].Id, _ => Plan("PAYMENT_SUCCESS", utr: "UTR1"));
        _signedIn = null;
        await Collect().ConfirmAsync(1, Debits()[0].Id);

        var after = Emi(1);
        Assert.Equal(("PartPaid", 4000m), (after.Status, after.PaidAmount));
        Assert.Equal(0, await Collect().PresentDueAsync(_now));
        Assert.Single(Debits());
    }

    [Fact]
    public async Task Early_AFailedEarlyDebit_IsNotABounce_AndTheNormalDebitStillGoes()
    {
        Assert.Null(await Ask(1, 4000m, _today.AddDays(1)));
        Assert.True((await Decide()).Ok);
        var first = Debits()[0];
        _digio.On("GET", "/v3/client/nach_debit/scheduled/by_reference_id/" + first.Id, _ => Plan("PAYMENT_FAILED", code: "04", reason: "Balance insufficient"));
        _signedIn = null;
        await Collect().ConfirmAsync(1, first.Id);

        Assert.Equal("Due", Emi(1).Status);
        using (var db = Anonymous()) { Assert.Empty(db.LoanCharges.IgnoreQueryFilters().ToList()); }

        Assert.Equal(1, await Collect().PresentDueAsync(_now));
        var regular = Debits()[1];
        Assert.Equal((2, Emi(1).Emi, (int?)null), (regular.Attempt, regular.Amount, regular.RequestId));
    }

    [Fact]
    public async Task Early_ADateBeyondTheLeadWindow_IsSentOnlyWhenItGetsThere_AndCancelledIfItNeverCould()
    {
        var on = Emi(2).DueDate.AddDays(-3);
        Assert.Null(await Ask(2, 1000m, on));
        Assert.True((await Decide()).Ok);
        Assert.Equal("Created", Debits().Single().Status);
        Assert.Empty(_digio.Calls);

        _signedIn = null;
        await Collect().PresentDueAsync(_now.AddHours(1));
        Assert.DoesNotContain(_digio.Calls, c => c.Body.Contains(Debits().Single(p => p.RequestId != null).Id));

        await Collect().PresentDueAsync(_now.AddDays(on.DayNumber - _today.DayNumber - 1));
        Assert.Equal("Sent", Debits().Single(p => p.RequestId != null).Status);

        // a second one that could not be sent before its date is cancelled, not sent late
        var next = Emi(3).DueDate.AddDays(-3);
        Assert.Null(await Ask(3, 1000m, next));
        Assert.True((await Decide()).Ok);
        _signedIn = null;
        await Collect().PresentDueAsync(_now.AddDays(next.DayNumber - _today.DayNumber + 1));
        Assert.Equal("Cancelled", Debits().Single(p => p.SettlementDate == next).Status);
    }

    private sealed class SignedIn(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }
}
