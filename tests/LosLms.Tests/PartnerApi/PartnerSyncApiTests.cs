using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LosLms.Tests;

/// <summary>
/// The two-way sync over real HTTP: disbursals, partner receipts, reversal and the event feed. Auth is a test handler giving the same
/// claims PartnerBearer does; company A's connection starts before its loans are released.
/// </summary>
public sealed partial class PartnerSyncApiTests : IAsyncLifetime
{
    private const int A = LosDbContext.SeedCompanyId;
    private const int B = 2;
    private const string Acc = "APP-1";
    private static readonly DateTime Connected = new(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    private SqliteConnection _connection = null!;
    private DbContextOptions<LosDbContext> _options = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        PartnerLoanApi.EventSettle = TimeSpan.Zero;
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite(_connection).Options;
        using (var db = NewContext())
        {
            db.Database.EnsureCreated();
            db.Companies.Add(new Company { Id = B, Name = "Company B" });
            db.PartnerClients.Add(new PartnerClient { Id = "lc_paavan", Name = "Paavan", Scopes = "loans:read loans:write", CreatedByUserId = "u", CreatedAt = Connected });
            db.PartnerConnections.Add(Link("conn-a", A));
            db.PartnerConnections.Add(Link("conn-b", B));
            Release(db, Acc, A, Connected.AddDays(1));
            // released before connecting; its account was only back-filled afterwards
            Release(db, "APP-OLD", A, Connected.AddDays(-30), accountOpened: Connected.AddDays(2));
            db.SaveChanges();
        }

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IDbContextFactory<LosDbContext>>(new TestFactory(this));
        builder.Services.AddSingleton<AdminRequestNotifier>();
        builder.Services.AddAuthentication(TestAuth.Scheme).AddScheme<AuthenticationSchemeOptions, TestAuth>(TestAuth.Scheme, _ => { });
        builder.Services.AddAuthorization(o =>
        {
            foreach (var scope in new[] { PartnerLoanApi.ReadPolicy, PartnerLoanApi.WritePolicy })
            {
                o.AddPolicy(scope, p => p.AddAuthenticationSchemes(TestAuth.Scheme).RequireClaim("scope", scope));
            }
        });

        _app = builder.Build();
        _app.UseJsonErrors();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapPartnerLoanApi();
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _http = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        _connection.Dispose();
    }

    [Fact]
    public async Task Disbursals_CarryTheFullLoan_AndOnlyThoseReleasedAfterConnecting()
    {
        var body = await Json(await Send(HttpMethod.Get, "/api/v1/disbursals"));

        var item = Assert.Single(body.GetProperty("items").EnumerateArray());
        Assert.Equal(Acc, item.GetProperty("accountNumber").GetString());
        Assert.Equal("9012", item.GetProperty("customer").GetProperty("aadhaarLast4").GetString());
        Assert.DoesNotContain("123456789012", body.GetRawText());
        Assert.Equal("TN01AB1234", item.GetProperty("vehicle").GetProperty("regNo").GetString());
        Assert.Equal(3, item.GetProperty("schedule").GetArrayLength());
        Assert.Equal(1000m, item.GetProperty("loan").GetProperty("emi").GetDecimal());
    }

    [Fact]
    public async Task Receipt_FillsOldestFirst_AndARepeatChangesNothing()
    {
        var first = await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 1400m));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(new[] { 1000m, 400m }, (await Json(first)).GetProperty("results").EnumerateArray().Select(r => r.GetProperty("amount").GetDecimal()));

        var again = await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 1400m));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 1500m))).StatusCode);

        using var db = NewContext();
        Assert.Equal(new[] { "Paid", "PartPaid", "Due" }, Statuses(db));
        Assert.Equal(2, db.Receipts.IgnoreQueryFilters().Count());
    }

    [Fact]
    public async Task Receipt_ThatCannotBeApplied_NeedsAttention_AndSavesNothing()
    {
        var tooMuch = await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 3000.01m));
        Assert.Equal(HttpStatusCode.Conflict, tooMuch.StatusCode);
        Assert.Equal("needs_attention", (await Json(tooMuch)).GetProperty("error").GetString());

        using (var db = NewContext())
        {
            db.Instalments.IgnoreQueryFilters().Single(i => i.LoanAccount!.LoanAccountNo == Acc && i.No == 2).Status = "Presented";
            db.SaveChanges();
        }

        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-2", 1500m))).StatusCode);

        using var after = NewContext();
        Assert.Empty(after.Receipts.IgnoreQueryFilters());
        Assert.Equal(0m, after.Instalments.IgnoreQueryFilters().AsEnumerable().Sum(i => i.PaidAmount));
    }

    [Fact]
    public async Task Receipts_AreRefused_ForAnotherCompany_AnOldLoan_AReadToken_AndBadInput()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 100m), company: B)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 100m, "APP-OLD"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 100m), scope: "loans:read")).StatusCode);
        var bad = await Send(HttpMethod.Post, "/api/v1/receipts", new { externalReceiptId = "", accountNumber = Acc, amount = -1, receivedOn = "01/07/2026", mode = "Gold" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);

        await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 100m));
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/v1/receipts/P-1", company: B)).StatusCode);
    }

    [Fact]
    public async Task Reversal_ReopensInstalments_KeepsTheRows_AndTheIdStaysUsed()
    {
        await Send(HttpMethod.Post, "/api/v1/receipts", Pay("PV/2026/1", 1400m));

        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, "/api/v1/receipts/PV/2026/1")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, "/api/v1/receipts/PV/2026/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "/api/v1/receipts", Pay("PV/2026/1", 1400m))).StatusCode);

        using var db = NewContext();
        Assert.Equal(new[] { "Due", "Due", "Due" }, Statuses(db));
        Assert.All(db.Receipts.IgnoreQueryFilters().ToList(), r => Assert.Equal("Reversed", r.Status));
    }

    [Fact]
    public async Task Events_ReportWhatLmsDid_ButNotTheCallersOwnReceipts()
    {
        await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 100m));
        using (var db = NewContext())
        {
            var account = db.LoanAccounts.IgnoreQueryFilters().Single(a => a.LoanAccountNo == Acc);
            var cash = await ReceiptService.RecordManualAsync(db, account, null, "Cash", 50m, new DateOnly(2026, 7, 2), null, "maker");
            await db.SaveChangesAsync();
            Assert.Null(await ReceiptService.ApproveManualAsync(db, cash.Id, "checker", true)); // pending raised nothing; approval does
            db.LoanCharges.Add(new LoanCharge { CompanyId = A, LoanAccountId = account.Id, Amount = 500m, Gst = 90m, CreatedAt = DateTime.UtcNow });
            account.Status = "Closed";
            account.ClosedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        var feed = await Json(await Send(HttpMethod.Get, "/api/v1/loan-events?cursor=0"));
        var types = feed.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).OrderBy(t => t).ToArray();
        Assert.Equal(new[] { "charge.raised", "loan.closed", "receipt.recorded" }, types);

        var next = feed.GetProperty("nextCursor").GetInt64();
        Assert.Empty((await Json(await Send(HttpMethod.Get, $"/api/v1/loan-events?cursor={next}"))).GetProperty("events").EnumerateArray());
        Assert.Empty((await Json(await Send(HttpMethod.Get, "/api/v1/loan-events", company: B))).GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task Events_NeverMoveTheCursorPastOneStillSettling()
    {
        using (var db = NewContext())
        {
            db.LoanEvents.Add(Event(DateTime.UtcNow.AddHours(1))); // lower id, not visible yet
            db.SaveChanges();
            db.LoanEvents.Add(Event(DateTime.UtcNow.AddHours(-1)));
            db.SaveChanges();
        }

        var feed = await Json(await Send(HttpMethod.Get, "/api/v1/loan-events?cursor=0"));

        Assert.Empty(feed.GetProperty("events").EnumerateArray());
        Assert.Equal(0, feed.GetProperty("nextCursor").GetInt64());

        static LoanEvent Event(DateTime at) =>
            new() { CompanyId = A, EventId = Guid.NewGuid().ToString(), Type = "loan.closed", LoanAccountNo = Acc, CreatedAt = at };
    }

    [Fact]
    public async Task AdminCancel_ReopensTheWholePayment_AndTellsThePartnerThatSentIt()
    {
        await Send(HttpMethod.Post, "/api/v1/receipts", Pay("P-1", 1400m));
        using (var db = NewContext())
        {
            var id = db.Receipts.IgnoreQueryFilters().OrderBy(r => r.Id).First().Id;
            Assert.NotNull(await ReceiptService.CancelAsync(db, id, "officer", false, "wrong"));
            Assert.NotNull(await ReceiptService.CancelAsync(db, id, "admin", true, " "));
            Assert.Null(await ReceiptService.CancelAsync(db, id, "admin", true, "entered twice"));
        }

        using var after = NewContext();
        Assert.Equal(new[] { "Due", "Due", "Due" }, Statuses(after));
        var events = (await Json(await Send(HttpMethod.Get, "/api/v1/loan-events"))).GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(("receipt.reversed", "lms", "P-1"),
            (e.GetProperty("type").GetString(), e.GetProperty("origin").GetString(), e.GetProperty("externalReceiptId").GetString())));
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static PartnerConnection Link(string id, int company) =>
        new() { Id = id, CompanyId = company, ClientId = "lc_paavan", ApprovedByUserId = "u", Scopes = "loans:read loans:write", CreatedAt = Connected };

    private static void Release(LosDbContext db, string id, int company, DateTime openedAt, DateTime? accountOpened = null)
    {
        db.Disbursements.Add(new Disbursement { ApplicationId = id, ReleasedAt = openedAt });
        db.Applications.Add(new Application
        {
            Id = id, CompanyId = company, CustomerName = "Asha", Disbursed = true, DisbursalDate = DateOnly.FromDateTime(openedAt), LoanAmount = 2800m,
        });
        db.Parties.Add(new Party { ApplicationId = id, PartyType = "Applicant", FullName = "Asha", Aadhaar = "123456789012" });
        db.SecurityDetails.Add(new SecurityDetail { ApplicationId = id, AssetType = "Vehicle", RegNo = "TN01AB1234" });
        db.LoanAccounts.Add(new LoanAccount
        {
            CompanyId = company, ApplicationId = id, LoanAccountNo = id, Principal = 2800m, Tenure = 3, OpenedAt = accountOpened ?? openedAt,
            Instalments = Enumerable.Range(1, 3).Select(n => new Instalment
            {
                CompanyId = company, No = n, DueDate = new DateOnly(2026, 6 + n, 5), Emi = 1000m, Principal = 900m, Interest = 100m,
            }).ToList(),
        });
    }

    private static string[] Statuses(LosDbContext db) =>
        db.Instalments.IgnoreQueryFilters().Where(i => i.LoanAccount!.LoanAccountNo == Acc).OrderBy(i => i.No).Select(i => i.Status).ToArray();

    private static object Pay(string id, decimal amount, string account = Acc) =>
        new { externalReceiptId = id, accountNumber = account, amount, receivedOn = "2026-07-01", mode = "UPI", reference = "utr1" };

    private Task<HttpResponseMessage> Send(HttpMethod method, string url, object? body = null, int company = A, string scope = "loans:read loans:write")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Add("X-Test-Company", company.ToString());
        request.Headers.Add("X-Test-Scope", scope);
        return _http.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage reply) => await reply.Content.ReadFromJsonAsync<JsonElement>();

    private LosDbContext NewContext()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, TenantContext.SuperAdminRole) }, "test"));
        var tenant = new TenantContext(new FakeAuth(principal), new HttpContextAccessor(), new ActingCompanyStore());
        tenant.EnsureLoadedAsync().GetAwaiter().GetResult();
        return new LosDbContext(_options, tenant);
    }

    private LosDbContext Anonymous()
    {
        var tenant = new TenantContext(new FakeAuth(new ClaimsPrincipal(new ClaimsIdentity())), new HttpContextAccessor(), new ActingCompanyStore());
        tenant.EnsureLoadedAsync().GetAwaiter().GetResult();
        return new LosDbContext(_options, tenant);
    }

    private sealed class TestFactory(PartnerSyncApiTests owner) : IDbContextFactory<LosDbContext>
    {
        public LosDbContext CreateDbContext() => owner.Anonymous();
    }

    private sealed class FakeAuth(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        public const string Scheme = "TestPartner";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var company = Request.Headers["X-Test-Company"].ToString();
            var claims = new List<Claim> { new("company_id", company), new("connection_id", company == "2" ? "conn-b" : "conn-a") };
            claims.AddRange(Request.Headers["X-Test-Scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(s => new Claim("scope", s)));
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), Scheme);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
