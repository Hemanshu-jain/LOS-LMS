using LosLms.Models;
using LosLms.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>Moving one EMI's due date (DueDateMove.cs), on the same seeded loan as the scheduler tests: EMI 1 is due in 2 days.</summary>
public sealed partial class DigioCollectTests
{
    private async Task<string?> AskMove(int no, DateOnly on, bool agreed = true)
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
        await using var staff = As("staff");
        return await DueDateMove.RequestAsync(staff, Emi(no).Id, on, "salary comes later", agreed, "staff", _now);
    }

    private async Task<(bool Ok, string Message)> DecideMove(string who = "admin", bool approve = true, string? note = null)
    {
        int id;
        using (var db = Anonymous()) { id = db.AdminRequests.IgnoreQueryFilters().OrderByDescending(r => r.Id).First().Id; }
        _signedIn = who;
        await using var acting = As(who);
        return await DueDateMove.DecideAsync(acting, id, approve, note, who, _now);
    }

    [Fact]
    public async Task Move_OnlyTheDateChanges_AfterADifferentAdminApproves_AndTheDebitFollowsIt()
    {
        var before = Emi(1);
        var on = before.DueDate.AddDays(10);
        Assert.Null(await AskMove(1, on));
        Assert.Equal(before.DueDate, Emi(1).DueDate);
        Assert.False((await DecideMove("staff")).Ok); // not an Admin, and the requester

        var ok = await DecideMove();
        Assert.True(ok.Ok, ok.Message);
        Assert.False((await DecideMove()).Ok);

        var after = Emi(1);
        Assert.Equal((on, before.DueDate, before.Emi, before.Principal, before.Interest, before.Status),
            (after.DueDate, after.OriginalDueDate!.Value, after.Emi, after.Principal, after.Interest, after.Status));
        Assert.Equal(before.DueDate.AddMonths(1), Emi(2).DueDate);

        using (var db = Anonymous())
        {
            var e = Assert.Single(db.LoanEvents.IgnoreQueryFilters().Where(x => x.Type == "emi.rescheduled").ToList());
            Assert.Equal((1, on, before.Emi, "was " + before.DueDate.ToString("yyyy-MM-dd")), (e.InstalmentNo, e.Date, e.Amount, e.Reference));
        }

        _signedIn = null;
        Assert.Equal(0, await Collect().PresentDueAsync(_now));                 // nothing on the old date
        Assert.Equal(1, await Collect().PresentDueAsync(_now.AddDays(10)));
        Assert.Equal(on, Assert.Single(Debits()).SettlementDate);
        Assert.Equal(0, LoanStanding.Compute([Emi(1)], on).DaysPastDue);        // DPD counts from the new date
        Assert.Equal(1, LoanStanding.Compute([Emi(1)], on.AddDays(1)).DaysPastDue);
    }

    [Fact]
    public async Task Move_Refusals_Dates_NoAgreement_Duplicates_Status_AndALiveDebit()
    {
        var due = Emi(1).DueDate;
        Assert.NotNull(await AskMove(1, _today));                       // not after today
        Assert.NotNull(await AskMove(1, due));                          // no change
        Assert.NotNull(await AskMove(1, Emi(2).DueDate));               // reaches the next EMI
        Assert.NotNull(await AskMove(2, due));                          // reaches the previous EMI
        Assert.NotNull(await AskMove(12, Emi(12).DueDate.AddMonths(1).AddDays(1))); // last EMI: one month at most
        Assert.NotNull(await AskMove(1, due.AddDays(5), agreed: false));

        Assert.Null(await AskMove(1, due.AddDays(5)));
        Assert.NotNull(await AskMove(1, due.AddDays(6)));               // one is already waiting
        Assert.False((await DecideMove(approve: false)).Ok);            // a denial needs a note
        Assert.True((await DecideMove(approve: false, note: "no")).Ok);

        using (var db = Anonymous()) { db.Instalments.IgnoreQueryFilters().Single(i => i.No == 3).Status = "Paid"; db.SaveChanges(); }
        Assert.NotNull(await AskMove(3, Emi(3).DueDate.AddDays(1)));

        Assert.Null(await AskMove(1, due.AddDays(5)));                  // raised, then the scheduled debit goes out
        _signedIn = null;
        Assert.Equal(1, await Collect().PresentDueAsync(_now));
        Assert.False((await DecideMove()).Ok);
        Assert.NotNull(await AskMove(1, due.AddDays(6)));
        Assert.Equal((due, (DateOnly?)null), (Emi(1).DueDate, Emi(1).OriginalDueDate));
    }

    [Fact]
    public async Task Move_ACancelledDebitForTheOldDate_DoesNotStopTheOneForTheNewDate()
    {
        _signedIn = null;
        Assert.Equal(1, await Collect().PresentDueAsync(_now));
        using (var db = Anonymous())
        {
            db.Presentations.IgnoreQueryFilters().Single().Status = "Cancelled";
            db.Instalments.IgnoreQueryFilters().Single(i => i.No == 1).Status = "Due";
            db.SaveChanges();
        }

        Assert.Equal(0, await Collect().PresentDueAsync(_now)); // same date: a cancelled debit stays cancelled
        var on = Emi(1).DueDate.AddDays(1);
        Assert.Null(await AskMove(1, on));
        Assert.True((await DecideMove()).Ok);

        _signedIn = null;
        Assert.Equal(1, await Collect().PresentDueAsync(_now.AddDays(1)));
        Assert.Equal((2, on), (Debits()[1].Attempt, Debits()[1].SettlementDate));
    }
}
