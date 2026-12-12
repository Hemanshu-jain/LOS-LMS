using LosLms.Data;
using LosLms.Models;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>
/// SuperAdmin-only: three obviously fake ACTIVE loans in a testing company, to try the loan page. Built with the real
/// <see cref="LoanAccountService.OpenAsync"/>, so the schedule is exactly what a release makes.
/// </summary>
/// <remarks>
/// Safety, by construction: no EnachMandate and no MandateId (the scheduler only picks accounts with a mandate; collect-early refuses
/// without one), no Digio call anywhere in this file, no Disbursement row (the partner feed only shows loans with a released payout, so
/// partners never see these). Only <c>Application.IsDemo</c> rows are ever deleted.
/// </remarks>
public static class DemoLoans
{
    private sealed record Shape(string Name, string Pan, string Mobile, decimal Principal, decimal Roi, int Tenure, int FirstEmiDaysAgo, int Paid, decimal PartPaid);

    // "ZZ" in the PAN's 4th/5th place and a mobile starting 0 cannot belong to a real person.
    private static readonly Shape[] Shapes =
    {
        new("Demo Fresh Loan", "DEMZZ0001Z", "0000000001", 300000m, 12m, 24, -20, 0, 0m),     // nothing paid, first EMI in 20 days
        new("Demo Overdue Loan", "DEMZZ0002Z", "0000000002", 150000m, 14m, 12, 70, 2, 0m),    // 2 paid, 3rd 10 days late
        new("Demo Zero Rate Loan", "DEMZZ0003Z", "0000000003", 60000m, 0m, 6, 25, 1, 0.5m),   // 0% ROI, EMI 2 half paid
    };

    public const int Count = 3;

    private static async Task<(Company? Company, string? Refused)> CheckAsync(LosDbContext db, int companyId, string typedCode)
    {
        var company = await db.Companies.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == companyId);
        return company is null || string.IsNullOrWhiteSpace(company.Code)
            || !string.Equals(company.Code.Trim(), typedCode?.Trim(), StringComparison.OrdinalIgnoreCase)
                ? (null, "Type the company code exactly to confirm.")
                : (company, null);
    }

    /// <summary>Returns null on success, else why it refused. Refuses when demo loans already exist, or when the company has a loan that is not a demo.</summary>
    public static async Task<string?> AddAsync(DbContextOptions<LosDbContext> options, int companyId, string typedCode, DateTime? nowUtc = null)
    {
        await using var db = new LosDbContext(options, TenantContext.ForSeeding());
        var (company, refused) = await CheckAsync(db, companyId, typedCode);
        if (company is null)
        {
            return refused;
        }

        if (await db.Applications.IgnoreQueryFilters().AnyAsync(a => a.CompanyId == companyId && a.IsDemo))
        {
            return "Demo loans are already added. Remove them first to add again.";
        }

        // a real-looking loan cannot be told apart from a real company's, so a company with one is not a testing account
        var real = await db.LoanAccounts.IgnoreQueryFilters().Where(a => a.CompanyId == companyId).Select(a => a.ApplicationId).ToListAsync();
        if (real.Count > 0)
        {
            return $"This company already has {real.Count} loan(s) that are not demo loans, so it is not treated as a testing account.";
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var today = DigioCollect.TodayIst(now);
        await using var tx = await db.Database.BeginTransactionAsync();
        foreach (var s in Shapes)
        {
            var first = today.AddDays(-s.FirstEmiDaysAgo);
            var application = new Application
            {
                Id = await ApplicationIds.NextAsync(db, companyId), CompanyId = companyId, IsDemo = true, Status = "Sanctioned", CurrentStage = 8,
                CustomerName = s.Name, LoanAmount = s.Principal, Tenure = s.Tenure, Roi = s.Roi, Disbursed = true,
                DisbursalDate = first.AddMonths(-1), FirstEmiDate = first, EmiDayOfMonth = first.Day,
            };
            db.Applications.Add(application);
            db.Parties.Add(new Party
            {
                ApplicationId = application.Id, PartyType = "Applicant", FullName = s.Name, Pan = s.Pan, Mobile = s.Mobile,
                City = "Demo City", State = "Demo", Address1 = "Demo loan for testing, not a real customer",
            });
            await db.SaveChangesAsync();

            var account = await LoanAccountService.OpenAsync(db, application, s.Principal, s.Roi, s.Tenure, first, first.Day, null, null, now);
            if (account is null)
            {
                return "The schedule could not be built, nothing was added.";
            }

            await db.SaveChangesAsync();
            foreach (var i in account.Instalments.OrderBy(i => i.No).Take(s.Paid + (s.PartPaid > 0 ? 1 : 0)))
            {
                var amount = i.No <= s.Paid ? i.Emi : Math.Round(i.Emi * s.PartPaid, 2);
                db.Receipts.Add(new Receipt
                {
                    CompanyId = companyId, LoanAccountId = account.Id, InstalmentId = i.Id, Source = "Manual", Amount = amount, ReceivedOn = i.DueDate,
                    Reference = "DEMO", Status = "Approved", CreatedAt = now, ReceiptNo = await ReceiptService.NextNumberAsync(db, companyId, i.DueDate),
                });
                ReceiptService.ApplyToInstalment(i, amount, i.DueDate);
                await db.SaveChangesAsync(); // one at a time: the receipt number counter reads what is saved
            }
        }

        // The context writes a partner event for every receipt it saves. These loans are invisible to the partner feed anyway (no released
        // payout), but nothing about a demo loan should sit in the event table either.
        var nos = await db.Applications.IgnoreQueryFilters().Where(a => a.CompanyId == companyId && a.IsDemo).Select(a => a.Id).ToListAsync();
        await db.LoanEvents.IgnoreQueryFilters().Where(e => e.CompanyId == companyId && nos.Contains(e.LoanAccountNo)).ExecuteDeleteAsync();
        await tx.CommitAsync();
        return null;
    }

    /// <summary>Deletes only what <see cref="AddAsync"/> made (the IsDemo applications and everything hanging off them). Returns null on success.</summary>
    public static async Task<string?> RemoveAsync(DbContextOptions<LosDbContext> options, int companyId, string typedCode)
    {
        await using var db = new LosDbContext(options, TenantContext.ForSeeding());
        var (company, refused) = await CheckAsync(db, companyId, typedCode);
        if (company is null)
        {
            return refused;
        }

        var ids = await db.Applications.IgnoreQueryFilters().Where(a => a.CompanyId == companyId && a.IsDemo).Select(a => a.Id).ToListAsync();
        if (ids.Count == 0)
        {
            return "There are no demo loans to remove.";
        }

        var accounts = db.LoanAccounts.IgnoreQueryFilters().Where(a => ids.Contains(a.ApplicationId));
        var accountIds = accounts.Select(a => a.Id);
        var instalmentIds = db.Instalments.IgnoreQueryFilters().Where(i => accountIds.Contains(i.LoanAccountId)).Select(i => i.Id);
        var numbers = accounts.Select(a => a.LoanAccountNo);

        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Presentations.IgnoreQueryFilters().Where(p => instalmentIds.Contains(p.InstalmentId)).ExecuteDeleteAsync();
        await db.Receipts.IgnoreQueryFilters().Where(r => accountIds.Contains(r.LoanAccountId)).ExecuteDeleteAsync();
        await db.LoanCharges.IgnoreQueryFilters().Where(c => accountIds.Contains(c.LoanAccountId)).ExecuteDeleteAsync();
        await db.CollectionTasks.IgnoreQueryFilters().Where(t => accountIds.Contains(t.LoanAccountId)).ExecuteDeleteAsync();
        await db.LoanEvents.IgnoreQueryFilters().Where(e => numbers.Contains(e.LoanAccountNo)).ExecuteDeleteAsync();
        await db.Instalments.IgnoreQueryFilters().Where(i => accountIds.Contains(i.LoanAccountId)).ExecuteDeleteAsync();
        await db.LoanAccounts.IgnoreQueryFilters().Where(a => ids.Contains(a.ApplicationId)).ExecuteDeleteAsync();
        await db.AdminRequests.IgnoreQueryFilters().Where(r => ids.Contains(r.ApplicationId)).ExecuteDeleteAsync();
        await db.Parties.IgnoreQueryFilters().Where(p => ids.Contains(p.ApplicationId)).ExecuteDeleteAsync();
        await db.Applications.IgnoreQueryFilters().Where(a => a.IsDemo && ids.Contains(a.Id)).ExecuteDeleteAsync();
        await tx.CommitAsync();
        return null;
    }
}
