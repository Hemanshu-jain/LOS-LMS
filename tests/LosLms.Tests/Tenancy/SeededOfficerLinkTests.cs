using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LosLms.Tests;

/// <summary>The startup step that turns an application's officer NAME into the user record (IdentitySeeder.LinkSeededApplicationsAsync).</summary>
public sealed class SeededOfficerLinkTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"officer-link-{Guid.NewGuid():N}.db");

    [Fact]
    public async Task SameName_AcrossCompanies_LinksTheOwnCompanysUser_AndLeavesAnAmbiguousOneUnlinked()
    {
        var options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using (var db = new LosDbContext(options, TenantContext.ForSeeding()))
        {
            db.Database.EnsureCreated();
            db.Companies.Add(new Company { Id = 2, Name = "Second Co", Code = "SEC" });
            foreach (var (id, name, company) in new[] { ("a", "R. Shah", 1), ("b", "R. Shah", 2), ("c", "K. Rao", 2), ("d", "K. Rao", 2), ("e", "Only Elsewhere", 2) })
            {
                db.Users.Add(new ApplicationUser { Id = id, UserName = id, NormalizedUserName = id.ToUpperInvariant(), DisplayName = name, CompanyId = company });
            }

            db.Applications.Add(new Application { Id = "A1", CompanyId = 1, AssignedOfficer = "R. Shah" });
            db.Applications.Add(new Application { Id = "A2", CompanyId = 2, AssignedOfficer = "R. Shah" });
            db.Applications.Add(new Application { Id = "A3", CompanyId = 2, AssignedOfficer = "K. Rao" });
            db.Applications.Add(new Application { Id = "A4", CompanyId = 1, AssignedOfficer = "Only Elsewhere" });
            db.SaveChanges();
        }

        await IdentitySeeder.LinkSeededApplicationsAsync(new ServiceCollection().AddSingleton(options).BuildServiceProvider());

        using var check = new LosDbContext(options, TenantContext.ForSeeding());
        Assert.Equal(new[] { "a", "b", null, null },
            check.Applications.IgnoreQueryFilters().OrderBy(a => a.Id).Select(a => a.AssignedOfficerId).ToArray());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch (IOException) { }
    }
}
