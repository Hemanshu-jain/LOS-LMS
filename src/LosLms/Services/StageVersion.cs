using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>Thrown when a page tries to save a file that has changed since the page loaded it.</summary>
public sealed class StaleApplicationException : Exception
{
    public const string Text = "Changed by someone else. Reload this page to see their changes.";

    public StaleApplicationException() : base(Text) { }
}

/// <summary>
/// The one version check behind every stage page's Save, auto-save and Complete stage. A page remembers
/// <see cref="Application.Version"/> from when it loaded; <see cref="ClaimAsync"/> refuses a save from an old
/// copy BEFORE anything is written, then bumps the version. The column is also an EF concurrency token, so two
/// saves racing past the check still cannot both win.
/// </summary>
public static class StageVersion
{
    /// <summary>Loads the tracked application, throws if the page's copy is old, else bumps the version.</summary>
    public static async Task<Application> ClaimAsync(LosDbContext db, string applicationId, int pageVersion)
    {
        var application = await db.Applications.FirstAsync(a => a.Id == applicationId);
        if (application.Version != pageVersion)
        {
            throw new StaleApplicationException();
        }

        application.Version++;
        return application;
    }

    /// <summary>True when a failure means someone else saved the application first.</summary>
    public static bool IsStale(Exception e) =>
        e is StaleApplicationException || (e is DbUpdateConcurrencyException c && c.Entries.Any(x => x.Entity is Application));

    /// <summary>
    /// Stage moves, send-backs and rejections happen in many places; bumping here means none can forget.
    /// A save that already claimed the version has bumped it and is left alone.
    /// </summary>
    public static void BumpOnStageMove(DbContext db)
    {
        foreach (var e in db.ChangeTracker.Entries<Application>())
        {
            if (e.State == EntityState.Modified
                && (e.Property(a => a.CurrentStage).IsModified || e.Property(a => a.Status).IsModified)
                && !e.Property(a => a.Version).IsModified)
            {
                e.Entity.Version++;
            }
        }
    }
}
