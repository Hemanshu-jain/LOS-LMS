using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>
/// Two people (or two presses) on one receipt: the second one read it before the first saved, and reads the instalment after.
/// The instalment's own concurrency check cannot see that, so the receipt's status has to.
/// </summary>
public sealed class ReceiptRaceTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"race-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<LosDbContext> _options;

    public ReceiptRaceTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = Ctx();
        db.Database.EnsureCreated();
        db.Applications.Add(new Application { Id = "A1", CompanyId = 1 });
        db.SaveChanges();
    }

    private LosDbContext Ctx() => new(_options, TenantContext.ForSeeding());

    [Fact]
    public async Task Approving_twice_applies_the_money_once()
    {
        var id = await PendingAsync(onAccount: false);
        using var late = Ctx();
        await late.Receipts.SingleAsync(r => r.Id == id); // read while it was still waiting

        using (var first = Ctx()) { Assert.Null(await ReceiptService.ApproveManualAsync(first, id, "admin-1", true)); }
        var refused = await ReceiptService.ApproveManualAsync(late, id, "admin-2", true);

        Assert.Equal("That receipt was already approved or cancelled. Reload to see it.", refused);
        Assert.Equal(500m, await PaidAsync());
    }

    [Fact]
    public async Task Approving_cannot_bring_back_a_receipt_just_rejected()
    {
        var id = await PendingAsync(onAccount: true); // no instalment: nothing else would notice
        using var late = Ctx();
        await late.Receipts.SingleAsync(r => r.Id == id);

        using (var first = Ctx()) { Assert.Null(await ReceiptService.CancelAsync(first, id, "admin-1", true, "wrong amount")); }
        Assert.NotNull(await ReceiptService.ApproveManualAsync(late, id, "admin-2", true));

        using var read = Ctx();
        Assert.Equal("Rejected", (await read.Receipts.SingleAsync()).Status);
    }

    [Fact]
    public async Task Cancelling_twice_takes_the_money_off_once()
    {
        var id = await PendingAsync(onAccount: false);
        var other = await PendingAsync(onAccount: false);
        using (var db = Ctx())
        {
            Assert.Null(await ReceiptService.ApproveManualAsync(db, id, "admin-1", true));
        }

        using (var db = Ctx()) { Assert.Null(await ReceiptService.ApproveManualAsync(db, other, "admin-1", true)); }
        using var late = Ctx();
        await late.Receipts.SingleAsync(r => r.Id == id);

        using (var first = Ctx()) { Assert.Null(await ReceiptService.CancelAsync(first, id, "admin-1", true, "cheque bounced")); }
        Assert.NotNull(await ReceiptService.CancelAsync(late, id, "admin-2", true, "cheque bounced"));

        Assert.Equal(500m, await PaidAsync()); // the other receipt's money stays
    }

    private async Task<int> PendingAsync(bool onAccount)
    {
        using var db = Ctx();
        var account = await db.LoanAccounts.Include(a => a.Instalments).FirstOrDefaultAsync();
        if (account is null)
        {
            account = await LoanAccountService.OpenAsync(db, await db.Applications.SingleAsync(), 100_000m, 12m, 12, new DateOnly(2026, 11, 5), null, null, null);
            await db.SaveChangesAsync();
        }

        // recorded by staff, so it waits (an Admin's own receipt would count at once)
        var tenant = new TenantContext(new Staff(), new HttpContextAccessor(), new ActingCompanyStore());
        await tenant.EnsureLoadedAsync();
        using var staff = new LosDbContext(_options, tenant);
        var receipt = await ReceiptService.RecordManualAsync(
            staff, account!, onAccount ? null : account!.Instalments.Single(i => i.No == 1).Id, "Cash", 500m, new DateOnly(2026, 11, 5), null, "officer");
        await staff.SaveChangesAsync();
        return receipt.Id;
    }

    private async Task<decimal> PaidAsync()
    {
        using var db = Ctx();
        return (await db.Instalments.SingleAsync(i => i.No == 1)).PaidAmount;
    }

    private sealed class Staff : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(
            new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "officer"), new Claim(TenantContext.CompanyIdClaim, "1") }, "test"))));
    }

    public void Dispose()
    {
        File.Delete(_file);
    }
}
