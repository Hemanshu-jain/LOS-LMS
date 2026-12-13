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

    /// <summary>One EMI of a list sent by a partner app: what it thinks the date is, and the date it wants.</summary>
    public sealed record DateChange(int No, DateOnly Was, DateOnly On);

    public sealed record Refusal(int InstalmentNo, string Code, string Reason);

    public static string Encode(IEnumerable<DateChange> changes) =>
        string.Join(';', changes.OrderBy(c => c.No).Select(c => Key(c.No, c.On, c.Was)));

    public static List<DateChange> Decode(string changes) =>
        changes.Split(';').Select(Parse).Select(p => new DateChange(p.InstalmentId, p.Was, p.On)).ToList();

    /// <summary>
    /// The dates this EMI may move to: after today and the previous EMI, before the next EMI. The last EMI has no next one, so it may go
    /// at most one month past its first date.
    /// </summary>
    /// <param name="moved">New dates of other EMIs moving in the same list: neighbours are judged on the final set.</param>
    /// <param name="shiftsRest">The list moves every unpaid EMI up to the last, so the last one has no upper limit.</param>
    public static (DateOnly From, DateOnly To) Window(
        IReadOnlyCollection<Instalment> all, Instalment i, DateOnly today, IReadOnlyDictionary<int, DateOnly>? moved = null, bool shiftsRest = false)
    {
        DateOnly DateOf(Instalment x) => moved is not null && moved.TryGetValue(x.No, out var d) ? d : x.DueDate;
        var from = today.AddDays(1);
        if (all.FirstOrDefault(x => x.No == i.No - 1) is { } previous && DateOf(previous) >= from)
        {
            from = DateOf(previous).AddDays(1);
        }

        var next = all.FirstOrDefault(x => x.No == i.No + 1);
        return (from, next is not null ? DateOf(next).AddDays(-1)
            : shiftsRest ? DateOnly.MaxValue : (i.OriginalDueDate ?? i.DueDate).AddMonths(1));
    }

    private static async Task<string?> CheckAsync(LosDbContext db, Instalment? i, DateOnly on, DateOnly today)
    {
        if (i?.LoanAccount is not { Status: "Active" } account)
        {
            return "This loan is not active.";
        }

        return (await ProblemAsync(db, account.Instalments, i, on, today))?.Message;
    }

    /// <summary>Why this one EMI cannot take this date, or null. The one place the rules live, for the officer screen and partner lists.</summary>
    private static async Task<(string Code, string Message)?> ProblemAsync(
        LosDbContext db, IReadOnlyCollection<Instalment> all, Instalment i, DateOnly on, DateOnly today,
        IReadOnlyDictionary<int, DateOnly>? moved = null, bool shiftsRest = false)
    {
        // a bounced EMI has its own re-presentation dates
        if (i.Status is not ("Due" or "PartPaid"))
        {
            var code = i.Status switch { "Bounced" => "bounced", "Presented" => "debit_on_the_way", _ => "paid" };
            return (code, $"EMI {i.No} is {i.Status.ToLowerInvariant()}: its date cannot be moved.");
        }

        // a partner's request has no signed-in company, and the instalment is already the company's own
        if (await db.Presentations.IgnoreQueryFilters()
                .AnyAsync(p => p.InstalmentId == i.Id && (p.Status == "Created" || p.Status == "Sent" || p.Status == "InProgress")))
        {
            return ("debit_on_the_way", "A debit for this EMI is already on its way, so the date cannot be moved.");
        }

        var (from, to) = Window(all, i, today, moved, shiftsRest);
        if (on >= from && on <= to && on != i.DueDate)
        {
            return null;
        }

        var why = on <= today ? "date_passed" : on > to && all.All(x => x.No <= i.No) ? "last_limit" : "neighbour";
        return (why, from > to ? $"EMI {i.No} has no date left to move to." : to == DateOnly.MaxValue
            ? $"Pick a different date from {from:d MMM yyyy}."
            : $"Pick a different date from {from:d MMM yyyy} to {to:d MMM yyyy}.");
    }

    /// <summary>Every EMI of a partner's list that cannot move, judged on the final set of dates. Empty = all may move.</summary>
    public static async Task<List<Refusal>> CheckListAsync(LosDbContext db, LoanAccount account, IReadOnlyList<DateChange> changes, DateOnly today)
    {
        var moved = changes.ToDictionary(c => c.No, c => c.On);
        var first = changes.Min(c => c.No);
        // one EMI on its own always keeps the last-EMI limit
        var shiftsRest = changes.Count > 1
            && account.Instalments.Where(x => x.No >= first && x.Status is not ("Paid" or "Waived")).All(x => moved.ContainsKey(x.No));
        var refused = new List<Refusal>();
        foreach (var c in changes.OrderBy(c => c.No))
        {
            var i = account.Instalments.FirstOrDefault(x => x.No == c.No);
            if (i is null || i.DueDate != c.Was)
            {
                refused.Add(new(c.No, "conflict", i is null ? $"There is no EMI {c.No}." : $"EMI {c.No} is due {i.DueDate:yyyy-MM-dd} in LOS, not {c.Was:yyyy-MM-dd}."));
            }
            else if (await ProblemAsync(db, account.Instalments, i, c.On, today, moved, shiftsRest) is { } p)
            {
                refused.Add(new(c.No, p.Code, p.Message));
            }
        }

        return refused;
    }

    /// <summary>Only the dates change. The caller checks first and saves.</summary>
    public static void Apply(LoanAccount account, IEnumerable<DateChange> changes)
    {
        foreach (var c in changes)
        {
            Move(account.Instalments.First(x => x.No == c.No), c.On);
        }
    }

    private static void Move(Instalment i, DateOnly on)
    {
        i.OriginalDueDate ??= i.DueDate;
        i.DueDate = on;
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
        var r = await db.AdminRequests.FirstOrDefaultAsync(x => x.Id == requestId
            && (x.RequestType == AdminRequest.DueDateMove || x.RequestType == AdminRequest.PartnerDueDates)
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

        if (r.RequestType == AdminRequest.PartnerDueDates)
        {
            var sent = await db.PartnerDateChanges.FirstAsync(x => x.AdminRequestId == r.Id);
            var account = await db.LoanAccounts.Include(a => a.Instalments)
                .FirstOrDefaultAsync(a => a.CompanyId == sent.CompanyId && a.LoanAccountNo == sent.LoanAccountNo);
            if (account is not { Status: "Active" })
            {
                return (false, "This loan is not active. Deny the request.");
            }

            var changes = Decode(sent.Changes);
            var refused = await CheckListAsync(db, account, changes, DigioCollect.TodayIst(nowUtc));
            if (refused.Count > 0)
            {
                return (false, string.Join(" ", refused.Select(x => $"EMI {x.InstalmentNo}: {x.Reason}"))
                    + " Nothing was moved. Deny the request.");
            }

            Apply(account, changes);
            db.EventOrigin = sent.ClientId; // the app that asked must not hear its own change back
            await db.SaveChangesAsync();
            return (true, $"Approved. {changes.Count} EMI date(s) moved.");
        }

        var (instalmentId, on, was) = Parse(key);
        var i = await LoadAsync(db, instalmentId);
        var why = i is not null && i.DueDate != was ? "The date of this EMI has changed since the request." : await CheckAsync(db, i, on, DigioCollect.TodayIst(nowUtc));
        if (why is not null)
        {
            return (false, why + " Deny the request, then raise a new one if still needed.");
        }

        Move(i!, on);
        await db.SaveChangesAsync();
        return (true, $"Approved. EMI {i.No} is now due {on:d MMM yyyy}.");
    }
}
