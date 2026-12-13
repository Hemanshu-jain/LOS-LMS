using System.Globalization;
using LosLms.Data;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>The company's own application-number counter (KIS-2026-000001), shared by the dashboard and the demo-loan action.</summary>
public static class ApplicationIds
{
    /// <remarks>
    /// ponytail: highest-sequence-plus-one. Two officers creating an application in the same instant can collide; the fix is a database
    /// sequence or retry-on-duplicate-key, worth adding once this is genuinely multi-user rather than now.
    /// </remarks>
    public static async Task<string> NextAsync(LosDbContext db, int? companyId)
    {
        // Each company's own unique code prefixes its ids, so the number is sequential PER COMPANY yet globally unique. A user with no
        // company (a SuperAdmin) falls back to LOS. Filters are ignored: the prefix is already company-specific, and the demo action
        // runs without a company scope.
        var code = companyId is { } id
            ? await db.Companies.IgnoreQueryFilters().Where(c => c.Id == id).Select(c => c.Code).FirstOrDefaultAsync()
            : null;
        code = string.IsNullOrWhiteSpace(code) ? "LOS" : code.ToUpperInvariant();

        var prefix = $"{code}-{ApiBillingService.TodayIst().Year}-";
        var highest = await db.Applications.IgnoreQueryFilters()
            .Where(a => a.Id.StartsWith(prefix))
            .OrderByDescending(a => a.Id)
            .Select(a => a.Id)
            .FirstOrDefaultAsync();

        var next = highest is not null && int.TryParse(highest.AsSpan(prefix.Length), out var parsed) ? parsed + 1 : 1;
        return prefix + next.ToString("D6", CultureInfo.InvariantCulture);
    }
}
