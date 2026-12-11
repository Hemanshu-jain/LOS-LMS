using System.Globalization;
using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>
/// Move one unpaid EMI's due date: officer or Admin asks, a DIFFERENT Admin approves. Only the date changes (never an amount, interest,
/// another EMI or the loan terms); the first date stays on the instalment. DPD, the auto-debit and the partner API all read DueDate.
/// </summary>
public static class DueDateMove
{
    /// <summary>The request rides in AdminRequest.SubjectKey: "instalmentId|new yyyy-MM-dd|old yyyy-MM-dd".</summary>
    public static string Key(int instalmentId, DateOnly on, DateOnly was) =>
        string.Create(CultureInfo.InvariantCulture, $"{instalmentId}|{on:yyyy-MM-dd}|{was:yyyy-MM-dd}");

    public static (int InstalmentId, DateOnly On, DateOnly Was) Parse(string key)
    {
        var parts = key.Split('|');
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), Date(parts[1]), Date(parts[2]));

        static DateOnly Date(string s) => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The dates this EMI may move to: after today and the previous EMI, before the next EMI. The last EMI has no next one, so it may go
    /// at most one month past its first date.
    /// </summary>
    public static (DateOnly From, DateOnly To) Window(IReadOnlyCollection<Instalment> all, Instalment i, DateOnly today)
    {
        var from = today.AddDays(1);
        if (all.FirstOrDefault(x => x.No == i.No - 1) is { } previous && previous.DueDate >= from)
        {
            from = previous.DueDate.AddDays(1);
        }

        var next = all.FirstOrDefault(x => x.No == i.No + 1);
        return (from, next is not null ? next.DueDate.AddDays(-1) : (i.OriginalDueDate ?? i.DueDate).AddMonths(1));
    }

    private static async Task<string?> CheckAsync(LosDbContext db, Instalment? i, DateOnly on, DateOnly today)
    {
        if (i?.LoanAccount is not { Status: "Active" } account)
        {
            return "This loan is not active.";
        }

        // a bounced EMI has its own re-presentation dates
        if (i.Status is not ("Due" or "PartPaid"))
        {
            return $"EMI {i.No} is {i.Status.ToLowerInvariant()}: its date cannot be moved.";
        }

        var (from, to) = Window(account.Instalments, i, today);
        if (on < from || on > to || on == i.DueDate)
        {
            return from > to ? $"EMI {i.No} has no date left to move to." : $"Pick a different date from {from:d MMM yyyy} to {to:d MMM yyyy}.";
        }

        if (await db.Presentations.AnyAsync(p => p.InstalmentId == i.Id && (p.Status == "Created" || p.Status == "Sent" || p.Status == "InProgress")))
        {
            return "A debit for this EMI is already on its way, so the date cannot be moved.";
        }

        return null;
    }

    private static Task<Instalment?> LoadAsync(LosDbContext db, int instalmentId) =>
        db.Instalments.Include(x => x.LoanAccount!).ThenInclude(a => a.Instalments).FirstOrDefaultAsync(x => x.Id == instalmentId);

    /// <summary>Null when the request was raised, else why not.</summary>
    public static async Task<string?> RequestAsync(
        LosDbContext db, int instalmentId, DateOnly on, string? reason, bool customerAgreed, string userId, DateTime? nowUtc = null)
    {
        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 500)
        {
            return "Give the reason (up to 500 characters).";
        }

        if (!customerAgreed)
        {
            return "Tick that the customer has agreed.";
        }

        var i = await LoadAsync(db, instalmentId);
        if (await CheckAsync(db, i, on, DigioCollect.TodayIst(nowUtc)) is { } why)
        {
            return why;
        }

        var app = i!.LoanAccount!.ApplicationId;
        var prefix = instalmentId.ToString(CultureInfo.InvariantCulture) + "|";
        if (await db.AdminRequests.AnyAsync(r => r.ApplicationId == app && r.RequestType == AdminRequest.DueDateMove
                && r.Status == AdminRequest.Pending && r.SubjectKey!.StartsWith(prefix)))
        {
            return "A date change for this EMI is already waiting for an Admin.";
        }

        db.AdminRequests.Add(new AdminRequest
        {
            ApplicationId = app, RequestType = AdminRequest.DueDateMove, RequestedByUserId = userId,
            RequestedAt = nowUtc ?? DateTime.UtcNow, RequestReason = reason, SubjectKey = Key(instalmentId, on, i.DueDate),
        });
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>Approve or deny. Approval re-checks everything, then moves the date.</summary>
    public static async Task<(bool Ok, string Message)> DecideAsync(
        LosDbContext db, int requestId, bool approve, string? note, string adminUserId, DateTime? nowUtc = null)
    {
        note = note?.Trim();
        if (!db.IsElevatedUser)
        {
            return (false, "Only an Admin can decide this.");
        }

        // joined through Applications so an Admin only reaches their own company's requests
        var r = await db.AdminRequests.FirstOrDefaultAsync(x => x.Id == requestId && x.RequestType == AdminRequest.DueDateMove
            && db.Applications.Any(a => a.Id == x.ApplicationId));
        if (r is not { Status: AdminRequest.Pending, SubjectKey: { } key })
        {
            return (false, "That request is not waiting any more.");
        }

        if (string.Equals(r.RequestedByUserId, adminUserId, StringComparison.Ordinal))
        {
            return (false, "Whoever raised a request cannot decide it.");
        }

        if (!approve && string.IsNullOrEmpty(note))
        {
            return (false, "Give the reason for denying.");
        }

        r.Status = approve ? AdminRequest.Approved : AdminRequest.Denied;
        r.ReviewedByUserId = adminUserId;
        r.ReviewedAt = nowUtc ?? DateTime.UtcNow;
        r.ReviewNote = note is { Length: > 1000 } ? note[..1000] : note;
        if (!approve)
        {
            await db.SaveChangesAsync();
            return (true, "Denied.");
        }

        var (instalmentId, on, was) = Parse(key);
        var i = await LoadAsync(db, instalmentId);
        var why = i is not null && i.DueDate != was ? "The date of this EMI has changed since the request." : await CheckAsync(db, i, on, DigioCollect.TodayIst(nowUtc));
        if (why is not null)
        {
            return (false, why + " Deny the request, then raise a new one if still needed.");
        }

        i!.OriginalDueDate ??= i.DueDate;
        i.DueDate = on;
        await db.SaveChangesAsync();
        return (true, $"Approved. EMI {i.No} is now due {on:d MMM yyyy}.");
    }
}
