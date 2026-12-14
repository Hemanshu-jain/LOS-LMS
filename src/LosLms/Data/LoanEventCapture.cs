using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Data;

/// <summary>
/// Turns pending changes into <see cref="LoanEvent"/> rows in the same transaction. Here, not at each writer: receipts, bounces, charges
/// and closures are saved from the pages, the Digio webhook, the schedulers and the partner API alike.
/// </summary>
internal static class LoanEventCapture
{
    public static async Task AddAsync(LosDbContext db, CancellationToken ct = default)
    {
        // a save that failed and is tried again on the same context must not report twice
        foreach (var stale in db.ChangeTracker.Entries<LoanEvent>().Where(e => e.State == EntityState.Added).ToList())
        {
            stale.State = EntityState.Detached;
        }

        var events = new List<LoanEvent>();
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            var added = entry.State == EntityState.Added;
            bool StatusChanged() => entry.State == EntityState.Modified && entry.Property("Status").IsModified;
            switch (entry.Entity)
            {
                case Receipt r when (added || StatusChanged()) && r.Status is "Approved" or "Reversed":
                    events.Add(new LoanEvent
                    {
                        Type = r.Status == "Approved" ? "receipt.recorded" : "receipt.reversed", CompanyId = r.CompanyId,
                        LoanAccountNo = await AccountNoAsync(db, r.LoanAccountId, ct), InstalmentNo = await InstalmentNoAsync(db, r.InstalmentId, ct),
                        Amount = r.Amount, Date = r.ReceivedOn, Mode = r.PaymentMode ?? r.Source, Reference = r.Reference,
                        ReceiptNo = r.ReceiptNo, ExternalReceiptId = r.ExternalReceiptId,
                        // cancelled here: the partner that sent the money must hear about it
                        OriginClientId = r.CancelledByUserId is null ? r.PartnerClientId : null,
                    });
                    break;

                case Presentation p when StatusChanged() && p.Status == "Failed":
                    var inst = await db.Instalments.IgnoreQueryFilters().Where(i => i.Id == p.InstalmentId)
                        .Select(i => new { i.No, i.LoanAccountId }).FirstOrDefaultAsync(ct);
                    if (inst is not null)
                    {
                        events.Add(new LoanEvent
                        {
                            Type = "debit.failed", CompanyId = p.CompanyId, LoanAccountNo = await AccountNoAsync(db, inst.LoanAccountId, ct),
                            InstalmentNo = inst.No, Amount = p.Amount, Date = p.SettlementDate, Mode = "NACH",
                            Reference = p.FailureReason ?? p.FailureCode,
                        });
                    }

                    break;

                case Instalment i when entry.State == EntityState.Modified && entry.Property("DueDate").IsModified
                        && entry.Property("DueDate").OriginalValue is DateOnly was && was != i.DueDate:
                    events.Add(new LoanEvent
                    {
                        Type = "emi.rescheduled", CompanyId = i.CompanyId, LoanAccountNo = await AccountNoAsync(db, i.LoanAccountId, ct),
                        InstalmentNo = i.No, Amount = i.Emi, Date = i.DueDate, OriginClientId = db.EventOrigin,
                        Reference = "was " + was.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    });
                    break;

                case LoanCharge c when added:
                    events.Add(new LoanEvent
                    {
                        Type = "charge.raised", CompanyId = c.CompanyId, LoanAccountNo = await AccountNoAsync(db, c.LoanAccountId, ct),
                        InstalmentNo = await InstalmentNoAsync(db, c.InstalmentId, ct), Amount = c.Amount + c.Gst,
                        Date = DateOnly.FromDateTime(c.CreatedAt.AddHours(5.5)), Reference = c.Kind,
                    });
                    break;

                case LoanAccount a when StatusChanged() && a.Status is "Closed" or "Foreclosed":
                    events.Add(new LoanEvent
                    {
                        Type = "loan.closed", CompanyId = a.CompanyId, LoanAccountNo = a.LoanAccountNo,
                        Date = DateOnly.FromDateTime((a.ClosedAt ?? DateTime.UtcNow).AddHours(5.5)), Reference = a.Status,
                    });
                    break;
            }
        }

        foreach (var e in events)
        {
            e.EventId = Guid.NewGuid().ToString();
            e.CreatedAt = DateTime.UtcNow;
        }

        db.LoanEvents.AddRange(events);
    }

    private static async Task<string> AccountNoAsync(LosDbContext db, int accountId, CancellationToken ct) =>
        await db.LoanAccounts.IgnoreQueryFilters().Where(a => a.Id == accountId).Select(a => a.LoanAccountNo).FirstOrDefaultAsync(ct) ?? string.Empty;

    private static async Task<int?> InstalmentNoAsync(LosDbContext db, int? instalmentId, CancellationToken ct) =>
        instalmentId is not { } id ? null
            : await db.Instalments.IgnoreQueryFilters().Where(i => i.Id == id).Select(i => (int?)i.No).FirstOrDefaultAsync(ct);
}
