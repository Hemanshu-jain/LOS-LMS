using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LosLms.Tests;

/// <summary>
/// The version check behind every stage page's Save, auto-save and Complete stage: a page that is behind the file is refused before
/// anything is written, its own repeated saves keep working, and an old page can never push a sent-back file forward.
/// </summary>
public sealed class StageVersionTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"stagever-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<LosDbContext> _options;

    public StageVersionTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = Open();
        db.Database.EnsureCreated();
        db.Applications.Add(new Application { Id = "A1", CompanyId = 1, CurrentStage = 3, Status = "In progress", CustomerName = "old@x.in" });
        db.SaveChanges();
    }

    private LosDbContext Open() => new(_options, TenantContext.ForSeeding());

    /// <summary>What a stage page does on save: claim its loaded version, edit, save; returns the version the page then holds.</summary>
    private async Task<int> SaveAsync(int pageVersion, string name, bool complete = false)
    {
        await using var db = Open();
        var application = await StageVersion.ClaimAsync(db, "A1", pageVersion);
        application.CustomerName = name;
        if (complete)
        {
            application.CurrentStage = Math.Max(application.CurrentStage, 4);
        }

        await db.SaveChangesAsync();
        return application.Version;
    }

    private async Task<Application> ReadAsync()
    {
        await using var db = Open();
        return await db.Applications.AsNoTracking().FirstAsync(a => a.Id == "A1");
    }

    [Fact]
    public async Task AStaleSaveIsRefusedAndWritesNothing()
    {
        var loaded = (await ReadAsync()).Version;
        await SaveAsync(loaded, "new@x.in"); // someone else saved first

        var refused = await Assert.ThrowsAsync<StaleApplicationException>(() => SaveAsync(loaded, "stale@x.in"));

        Assert.Equal("Changed by someone else. Reload this page to see their changes.", refused.Message);
        Assert.Equal("new@x.in", (await ReadAsync()).CustomerName);
    }

    [Fact]
    public async Task APagesOwnRepeatedSavesKeepWorking()
    {
        var version = (await ReadAsync()).Version;

        version = await SaveAsync(version, "one@x.in");
        version = await SaveAsync(version, "two@x.in");
        version = await SaveAsync(version, "three@x.in");

        Assert.Equal("three@x.in", (await ReadAsync()).CustomerName);
        Assert.Equal(version, (await ReadAsync()).Version);
    }

    [Fact]
    public async Task ASendBackMakesAnOldPagesCompleteRefusedSoItCannotPushTheFileForward()
    {
        var loaded = (await ReadAsync()).Version; // the page is open on stage 3

        await using (var db = Open()) // an Admin sends the file back to stage 2 — a stage move, nobody claims the version here
        {
            (await db.Applications.FirstAsync(a => a.Id == "A1")).CurrentStage = 2;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<StaleApplicationException>(() => SaveAsync(loaded, "stale@x.in", complete: true));

        var after = await ReadAsync();
        Assert.Equal(2, after.CurrentStage);
        Assert.Equal("old@x.in", after.CustomerName);
    }

    [Fact]
    public async Task ARejectionAlsoMakesOldPagesStale()
    {
        var loaded = (await ReadAsync()).Version;

        await using (var db = Open())
        {
            (await db.Applications.FirstAsync(a => a.Id == "A1")).Status = "Rejected";
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<StaleApplicationException>(() => SaveAsync(loaded, "stale@x.in"));
    }

    [Fact]
    public async Task TwoSavesThatBothPassTheCheckCannotBothWin()
    {
        var loaded = (await ReadAsync()).Version;

        await using var first = Open();
        await using var second = Open();
        (await StageVersion.ClaimAsync(first, "A1", loaded)).CustomerName = "first@x.in";
        (await StageVersion.ClaimAsync(second, "A1", loaded)).CustomerName = "second@x.in";

        await first.SaveChangesAsync();
        var lost = await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync());

        Assert.True(StageVersion.IsStale(lost));
        Assert.Equal("first@x.in", (await ReadAsync()).CustomerName);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_file); } catch (IOException) { /* temp file, the OS cleans it up */ }
    }
}
