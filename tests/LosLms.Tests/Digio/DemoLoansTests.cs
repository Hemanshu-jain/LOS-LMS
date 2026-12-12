using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>The SuperAdmin "Add / Remove demo loans" action (DemoLoans.cs).</summary>
public sealed class DemoLoansTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"demo-loans-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<LosDbContext> _options;
    private readonly DateTime _now = new(2026, 12, 12, 6, 0, 0, DateTimeKind.Utc);

    public DemoLoansTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = Open();
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { Id = 4, Name = "Testing Finance", Code = "KIS" });
        db.Applications.Add(new Application { Id = "KIS-2026-000010", CompanyId = 4, CustomerName = "Real Person" });
        db.SaveChanges();
        db.Parties.Add(new Party { ApplicationId = "KIS-2026-000010", PartyType = "Applicant", FullName = "Real Person" });
        db.SaveChanges();
    }

    private LosDbContext Open() => new(_options, TenantContext.ForSeeding());

    private Task<string?> Add(string code = "KIS") => DemoLoans.AddAsync(_options, 4, code, _now);

    [Fact]
    public async Task Add_MakesThreeActiveLoansInThreeShapes_WithNothingThatCanDebitOrReachAPartner()
    {
        Assert.Null(await Add());
        using var db = Open();
        var apps = db.Applications.IgnoreQueryFilters().Where(a => a.IsDemo).OrderBy(a => a.Id).ToList();
        Assert.Equal(new[] { "KIS-2026-000011", "KIS-2026-000012", "KIS-2026-000013" }, apps.Select(a => a.Id)); // the company's own counter
        Assert.All(apps, a => Assert.StartsWith("Demo ", a.CustomerName));

        var accounts = db.LoanAccounts.IgnoreQueryFilters().Include(a => a.Instalments).OrderBy(a => a.ApplicationId).ToList();
        Assert.All(accounts, a => Assert.Equal(("Active", null), (a.Status, a.MandateId)));
        var today = DateOnly.FromDateTime(_now.AddHours(5.5));
        var standing = accounts.Select(a => LoanStanding.Compute(a.Instalments, today)).ToList();

        Assert.Equal((0, 0m), (standing[0].DaysPastDue, standing[0].TotalPaid));                      // fresh
        Assert.InRange(standing[1].DaysPastDue, 1, 15); // month lengths move it a little
        Assert.Equal(2, accounts[1].Instalments.Count(i => i.Status == "Paid")); // 2 paid, the 3rd late
        Assert.Equal(0m, accounts[2].Roi);                                                             // 0% ROI
        Assert.Equal(new[] { "Paid", "PartPaid" }, accounts[2].Instalments.OrderBy(i => i.No).Take(2).Select(i => i.Status));

        Assert.Empty(db.EnachMandates.IgnoreQueryFilters());
        Assert.Empty(db.Presentations.IgnoreQueryFilters());
        Assert.Empty(db.Disbursements.IgnoreQueryFilters()); // no released payout = invisible to the partner feed
        Assert.Empty(db.LoanEvents.IgnoreQueryFilters());
        Assert.Equal(4, db.Receipts.IgnoreQueryFilters().Count(r => r.Status == "Approved" && r.Reference == "DEMO"));
    }

    [Fact]
    public async Task Add_Twice_DoesNotStack()
    {
        Assert.Null(await Add());
        Assert.NotNull(await Add());
        using var db = Open();
        Assert.Equal(3, db.Applications.IgnoreQueryFilters().Count(a => a.IsDemo));
        Assert.Equal(3, db.LoanAccounts.IgnoreQueryFilters().Count());
    }

    [Fact]
    public async Task WrongCode_IsRefused_AndNothingChanges()
    {
        Assert.NotNull(await Add("XYZ"));
        Assert.NotNull(await Add(""));
        using var db = Open();
        Assert.Empty(db.LoanAccounts.IgnoreQueryFilters());
        Assert.NotNull(await DemoLoans.RemoveAsync(_options, 4, "nope"));
    }

    [Fact]
    public async Task Add_IsRefused_WhenTheCompanyAlreadyHasARealLoan()
    {
        using (var db = Open())
        {
            var app = db.Applications.IgnoreQueryFilters().Single();
            await LoanAccountService.OpenAsync(db, app, 100000m, 12m, 12, DateOnly.FromDateTime(_now).AddDays(10), null, null, null);
            db.SaveChanges();
        }

        Assert.Contains("not demo loans", await Add());
        using var check = Open();
        Assert.Equal(0, check.Applications.IgnoreQueryFilters().Count(a => a.IsDemo));
    }

    [Fact]
    public async Task Remove_DeletesOnlyTheDemoRows_IncludingWhatTheTesterAddedToThem()
    {
        Assert.Null(await Add());
        using (var db = Open())
        {
            var inst = db.Instalments.IgnoreQueryFilters().First();
            db.LoanCharges.Add(new LoanCharge { CompanyId = 4, LoanAccountId = inst.LoanAccountId, InstalmentId = inst.Id, Amount = 100m });
            db.SaveChanges(); // raises a charge.raised event, as a tester's own action would
        }

        Assert.Null(await DemoLoans.RemoveAsync(_options, 4, "kis"));
        using var after = Open();
        Assert.Equal("KIS-2026-000010", after.Applications.IgnoreQueryFilters().Single().Id);
        Assert.Equal("Real Person", after.Parties.IgnoreQueryFilters().Single().FullName);
        Assert.Empty(after.LoanAccounts.IgnoreQueryFilters());
        Assert.Empty(after.Instalments.IgnoreQueryFilters());
        Assert.Empty(after.Receipts.IgnoreQueryFilters());
        Assert.Empty(after.LoanCharges.IgnoreQueryFilters());
        Assert.Empty(after.LoanEvents.IgnoreQueryFilters());
        Assert.NotNull(await DemoLoans.RemoveAsync(_options, 4, "KIS")); // nothing left

        Assert.Null(await Add()); // and it can be added again
        using var again = Open();
        Assert.Equal(3, again.Applications.IgnoreQueryFilters().Count(a => a.IsDemo));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch (IOException) { }
    }
}
