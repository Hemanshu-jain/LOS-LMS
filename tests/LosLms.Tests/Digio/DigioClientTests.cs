using System.Net;
using System.Security.Claims;
using System.Text;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Xunit;

namespace LosLms.Tests;

/// <summary>The Digio client's contract: gates, the request log written before the call, idempotency, error mapping, retries. A fake handler stands in for Digio.</summary>
public sealed class DigioClientTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"digio-cl-{Guid.NewGuid():N}.db");
    private readonly string _vaultDir = Path.Combine(Path.GetTempPath(), "los-vault-" + Guid.NewGuid().ToString("N"));
    private readonly DbContextOptions<LosDbContext> _options;
    private readonly ServiceProvider _provider;
    private readonly FakeDigio _digio = new();
    private bool _signedIn; // the billing tables are tenant-filtered: a bill is only visible to a signed-in user of that company

    public DigioClientTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using (var db = Anonymous())
        {
            db.Database.EnsureCreated();
            db.Applications.Add(new Application { Id = "A1", CompanyId = 1, CurrentStage = 3 }); // approved to proceed: Digio calls are allowed
            db.Applications.Add(new Application { Id = "WAITING", CompanyId = 1, CurrentStage = 2 }); // not yet approved by an Admin
            db.SaveChanges();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_options);
        services.AddSingleton<IDbContextFactory<LosDbContext>>(new Factory(this));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IWebHostEnvironment>(new FakeEnv(_vaultDir));
        services.AddSingleton<PasswordVault>();
        services.AddSingleton<IHttpClientFactory>(_digio);
        services.AddSingleton(Options.Create(new ApiBillingOptions()));
        services.AddScoped<ApiBillingService>();
        services.AddScoped<DigioClient>();
        _provider = services.BuildServiceProvider();
    }

    [Fact]
    public async Task NothingIsSentToDigio_ForAnApplicationAnAdminHasNotApproved()
    {
        var waiting = await Client().SendAsync(new DigioCall(1, HttpMethod.Post, "/x", new { }, ApplicationId: "WAITING", Free: "test call"));
        Assert.Equal(DigioStatus.Paused, waiting.Status);
        Assert.Contains("Admin", waiting.Error);
        Assert.Equal(0, _digio.Calls);

        var unknown = await Client().SendAsync(new DigioCall(1, HttpMethod.Post, "/x", new { }, ApplicationId: "NOPE", Free: "test call"));
        Assert.Equal(DigioStatus.Paused, unknown.Status); // an application that cannot be found is never treated as approved
        Assert.Equal(0, _digio.Calls);

        var approved = await Client().SendAsync(new DigioCall(1, HttpMethod.Post, "/x", new { }, ApplicationId: "A1", Free: "test call"));
        Assert.Equal(DigioStatus.Ok, approved.Status);
        Assert.Equal(1, _digio.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACompanyThatPaysDigioDirectly_IsNeverPausedOrBlockedOnPrice_AndIsNotBilled(bool direct)
    {
        _signedIn = true;
        using (var db = Anonymous())
        {
            db.Companies.Single(c => c.Id == 1).PaysDigioDirectly = direct;
            db.ApiInvoices.Add(new ApiInvoice { CompanyId = 1, PeriodStart = new DateOnly(2020, 1, 1), Subtotal = 10m, DueDate = new DateOnly(2020, 2, 8) });
            db.SaveChanges();
        }

        var call = new DigioCall(1, HttpMethod.Post, "/x", new { }, ApiCode: DigioRates.AmlScreen, ApplicationId: "A1"); // AML_SCREEN has no price row
        Assert.Equal(direct ? DigioStatus.Ok : DigioStatus.Paused, (await Client().SendAsync(call)).Status);
        Assert.Equal(direct ? 1 : 0, _digio.Calls);

        // A Digio call is logged at its real rate and marked as Digio's to bill; our own in-house Video KYC is still ours.
        var billing = _provider.CreateScope().ServiceProvider.GetRequiredService<ApiBillingService>();
        await billing.RecordAsync(1, DigioRates.IdVerify, true);
        await billing.RecordAsync(1, DigioRates.VideoKycInhouse, true);
        using var after = Anonymous();
        var logs = after.ApiUsageLogs.IgnoreQueryFilters().ToList();
        var id = logs.Single(l => l.ApiCode == DigioRates.IdVerify);
        Assert.Equal((1.50m, direct), (id.UnitRate, id.PaidToDigio));
        var video = logs.Single(l => l.ApiCode == DigioRates.VideoKycInhouse);
        Assert.Equal((1.00m, false), (video.UnitRate, video.PaidToDigio));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task AMonthOfDigioUsage_RaisesABill_OnlyWhenWeChargeForIt(bool direct, int bills)
    {
        _signedIn = true;
        using (var db = Anonymous())
        {
            db.Companies.Single(c => c.Id == 1).PaysDigioDirectly = direct;
            db.SaveChanges();
        }

        var billing = _provider.CreateScope().ServiceProvider.GetRequiredService<ApiBillingService>();
        await billing.RecordAsync(1, DigioRates.IdVerify, true, nowUtc: new DateTime(2020, 1, 15, 0, 0, 0, DateTimeKind.Utc));
        await billing.EnsureInvoicesAsync(1);

        using var after = Anonymous();
        Assert.Equal(bills, after.ApiInvoices.IgnoreQueryFilters().Count());
    }

    private static readonly DateTime Jan2020 = new(2020, 1, 15, 0, 0, 0, DateTimeKind.Utc);

    private ApiBillingService Billing() => _provider.CreateScope().ServiceProvider.GetRequiredService<ApiBillingService>();

    private void PayDigioDirectly(bool on)
    {
        using var db = Anonymous();
        db.Companies.Single(c => c.Id == 1).PaysDigioDirectly = on;
        db.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangingTheTickLater_NeitherRaisesNorDropsABill(bool directAtTheCall)
    {
        _signedIn = true;
        PayDigioDirectly(directAtTheCall);
        await Billing().RecordAsync(1, DigioRates.IdVerify, true, nowUtc: Jan2020);
        PayDigioDirectly(!directAtTheCall);
        await Billing().EnsureInvoicesAsync(1);

        using var after = Anonymous();
        var bills = after.ApiInvoices.IgnoreQueryFilters().ToList();
        Assert.Equal(directAtTheCall ? Array.Empty<decimal>() : new[] { 1.50m }, bills.Select(b => b.Subtotal).ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACallMeteredLater_FollowsHowItsRequestWasSent(bool sentDirect)
    {
        _signedIn = true;
        PayDigioDirectly(!sentDirect); // the tick has changed since
        using (var db = Anonymous())
        {
            db.DigioRequests.Add(new DigioRequest { Id = "r1", CompanyId = 1, DigioId = "DOC1", Product = "ESIGN", PaidToDigio = sentDirect });
            db.SaveChanges();
        }

        Assert.True(await Billing().RecordOnceAsync(1, DigioRates.ESignAadhaar, "DOC1:signer"));

        using var after = Anonymous();
        Assert.Equal(sentDirect, Assert.Single(after.ApiUsageLogs.IgnoreQueryFilters()).PaidToDigio);
    }

    [Fact]
    public async Task ADirectCompany_WithVideoKycAsWell_OwesOnlyTheVideoKyc_AndSeesBoth()
    {
        _signedIn = true;
        PayDigioDirectly(true);
        await Billing().RecordAsync(1, DigioRates.IdVerify, true, "A1", nowUtc: Jan2020);
        await Billing().RecordAsync(1, DigioRates.VideoKycInhouse, true, "A1", nowUtc: Jan2020);
        await Billing().RecordAsync(1, DigioRates.PennyDrop, true, "A1", nowUtc: Jan2020, unitRateOverride: 7m);
        await Billing().RecordAsync(1, "NOT_ON_THE_CARD", true, "A1", nowUtc: Jan2020); // never blocks a direct company
        await Billing().EnsureInvoicesAsync(null);

        var lines = await Billing().UsageForMonthAsync(1, new DateOnly(2020, 1, 1));
        Assert.Equal(1.00m, lines.Where(l => !l.PaidToDigio).Sum(l => l.Amount));
        Assert.Equal(8.50m, lines.Where(l => l.PaidToDigio).Sum(l => l.Amount));

        var entries = await new ApiUsageReport(new Factory(this)).EntriesAsync(1, new DateOnly(2020, 1, 1));
        var app = Assert.Single(ApiUsageReport.ByApplication(entries));
        Assert.Equal((1.00m, 8.50m), (app.Total, app.Direct));
        var csv = ApiUsageReport.Csv(entries, _ => "Acme");
        Assert.Equal(3, csv.Split("Paid to Digio directly").Length - 1);
        Assert.Equal(1, csv.Split("Billed by LOS/LMS").Length - 1);

        using var after = Anonymous();
        Assert.Equal(1.00m, Assert.Single(after.ApiInvoices.IgnoreQueryFilters()).Subtotal);
    }

    [Fact]
    public async Task TheMigrationsDataStep_MarksOnlyUnpricedDigioRowsOfDirectCompanies()
    {
        using (var db = Anonymous())
        {
            db.Companies.Single(c => c.Id == 1).PaysDigioDirectly = true;
            db.Companies.Add(new Company { Id = 2, Name = "Billed by us" });
            void Row(int company, string code, decimal rate) =>
                db.ApiUsageLogs.Add(new ApiUsageLog { CompanyId = company, ApiCode = code, UnitRate = rate, IsSuccess = true, CreatedAt = Jan2020 });
            Row(1, "ZERO_WHILE_DIRECT", 0m);
            Row(1, "PRICED_BEFORE_THE_TICK", 1.50m); // was billable when made and stays so
            Row(1, DigioRates.VideoKycInhouse, 0m);
            Row(2, "ZERO_OF_ANOTHER_COMPANY", 0m);
            db.SaveChanges();
        }

        using (var db = Anonymous())
        {
            foreach (var step in new LosLms.Migrations.AddPaidToDigio().UpOperations.OfType<SqlOperation>())
            {
                db.Database.ExecuteSqlRaw(step.Sql);
            }
        }

        using var after = Anonymous();
        Assert.Equal(new[] { "ZERO_WHILE_DIRECT" },
            after.ApiUsageLogs.IgnoreQueryFilters().Where(l => l.PaidToDigio).Select(l => l.ApiCode).ToArray());
    }

    [Fact]
    public async Task AnUnpaidCompany_IsPausedWithNoSignedInUser_ButStatusReadsAndCancellationsGoThrough()
    {
        using (var db = Anonymous())
        {
            db.ApiInvoices.Add(new ApiInvoice { CompanyId = 1, PeriodStart = new DateOnly(2020, 1, 1), Subtotal = 10m, DueDate = new DateOnly(2020, 2, 8) });
            db.SaveChanges();
        }

        var start = new DigioCall(1, HttpMethod.Post, "/x", new { }, ApplicationId: "A1", Free: "test call");
        Assert.Equal(DigioStatus.Paused, (await Client().SendAsync(start)).Status);
        Assert.Equal(0, _digio.Calls);

        Assert.Equal(DigioStatus.Ok, (await Client().SendAsync(start with { Method = HttpMethod.Get, Json = null })).Status);
        Assert.Equal(DigioStatus.Ok, (await Client().SendAsync(start with { EvenWhenUnpaid = true })).Status);
        Assert.Equal(2, _digio.Calls);
    }

    private DigioClient Client(bool configured = true, bool production = false)
    {
        var client = _provider.CreateScope().ServiceProvider.GetRequiredService<DigioClient>();
        if (configured)
        {
            client.SaveCredentials(1, new DigioCredentials("cid", "csecret", "wh", production));
        }

        return client;
    }

    private static DigioCall Tracked(string? requestId = null) =>
        new(1, HttpMethod.Post, "/v3/client/kyc/pan/verify", new { x = 1 }, Product: "KYC_ID", Operation: "PAN_VERIFY", ApplicationId: "A1", RequestId: requestId, Free: "test call");

    [Fact]
    public async Task NoKeys_SendsNothing_AndWritesNoRow()
    {
        var r = await Client(configured: false).SendAsync(Tracked());

        Assert.Equal(DigioStatus.NotConfigured, r.Status);
        Assert.Equal(0, _digio.Calls);
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task TrackedCall_WritesTheSendingRowBeforeTheCallLeaves_ThenCompletesIt()
    {
        string? statusDuringCall = null;
        _digio.OnSend = (_, _) =>
        {
            statusDuringCall = Rows().SingleOrDefault()?.Status;
            return (HttpStatusCode.OK, """{"id":"KID1","status":"success","secret_field":"PII"}""");
        };

        var r = await Client().SendAsync(Tracked());

        Assert.Equal("Sending", statusDuringCall);
        var row = Assert.Single(Rows());
        Assert.Equal(r.RequestId, row.Id);
        Assert.Equal(32, row.Id.Length);
        Assert.Equal(("Succeeded", "KID1", "success", "Sandbox"), (row.Status, row.DigioId, row.ProviderStatus, row.Environment));
        Assert.NotNull(row.CompletedAt);
        Assert.NotNull(row.ResultJson);
        Assert.DoesNotContain("PII", row.ResultJson); // stored sealed, never plain
        Assert.Contains("PII", _provider.GetRequiredService<PasswordVault>().Unseal(row.ResultJson!));
    }

    [Fact]
    public async Task RetryWithTheSameRequestId_ReusesTheRow()
    {
        var client = Client();
        _digio.OnSend = (_, _) => (HttpStatusCode.BadRequest, """{"code":"INVALID_PAN","message":"bad"}""");
        var first = await client.SendAsync(Tracked());
        _digio.OnSend = (_, _) => (HttpStatusCode.OK, """{"id":"KID2"}""");
        await client.SendAsync(Tracked(first.RequestId));

        var row = Assert.Single(Rows());
        Assert.Equal(("Succeeded", "KID2", null), (row.Status, row.DigioId, row.ErrorCode));
    }

    [Fact]
    public async Task Failure_IsMappedToPlainWords_NeverTheRawBody()
    {
        _digio.OnSend = (_, _) => (HttpStatusCode.Unauthorized, """{"code":"BAD_KEY","message":"internal secret details"}""");

        var r = await Client().SendAsync(Tracked());

        Assert.Equal(DigioStatus.Failed, r.Status);
        Assert.DoesNotContain("internal", r.Error);
        Assert.Contains("keys", r.Error);
        Assert.Equal("BAD_KEY", r.ErrorCode);
        Assert.Equal("Failed", Assert.Single(Rows()).Status);
    }

    [Fact]
    public async Task ProductionKeys_GoToTheProductionHost_AndAreRecordedAsProduction()
    {
        var r = await Client(production: true).SendAsync(Tracked());

        Assert.Equal("api.digio.in", _digio.LastHost);
        Assert.Equal("Production", r.Environment);
        Assert.Equal("Production", Assert.Single(Rows()).Environment);
    }

    [Fact]
    public async Task Get_IsRetriedOnceOnANetworkError_Post_IsNot()
    {
        _digio.OnSend = (_, _) => throw new HttpRequestException("down");
        var client = Client();

        var get = await client.SendAsync(new DigioCall(1, HttpMethod.Get, "/x", Free: "test call"));
        Assert.Equal(DigioStatus.Failed, get.Status);
        Assert.Equal(2, _digio.Calls);

        _digio.Calls = 0;
        await client.SendAsync(Tracked());
        Assert.Equal(1, _digio.Calls);
        Assert.Equal("Failed", Assert.Single(Rows()).Status);
    }

    [Fact]
    public async Task ACallWithNoBillingDeclaration_IsRefused_AndNothingIsSent()
    {
        DigioResult? result = null;
        try { result = await Client().SendAsync(new DigioCall(1, HttpMethod.Get, "/x")); }
        catch (InvalidOperationException) { /* a debug build throws instead, so it is found the day it is written */ }

        Assert.True(result is null || result.Status == DigioStatus.Failed);
        Assert.Equal(0, _digio.Calls);
    }

    [Fact]
    public async Task ACodeWithNoActivePrice_IsRefused_AndNothingIsSent()
    {
        var r = await Client().SendAsync(new DigioCall(1, HttpMethod.Post, "/client/v1/user/screen", new { }, ApiCode: DigioRates.AmlScreen)); // not in the quote, so not seeded

        Assert.Equal(DigioStatus.Failed, r.Status);
        Assert.Contains("Price not set for AML_SCREEN", r.Error);
        Assert.Equal(0, _digio.Calls);
        using var db = Anonymous();
        Assert.Empty(db.ApiUsageLogs.IgnoreQueryFilters());
    }

    [Fact]
    public async Task APricedCode_IsSent_AndMeteredOnSuccess()
    {
        var r = await Client().SendAsync(new DigioCall(1, HttpMethod.Post, "/client/v4/apis/verify/vehicle_rc", new { }, ApiCode: DigioRates.VehicleRc));

        Assert.Equal(DigioStatus.Ok, r.Status);
        using var db = Anonymous();
        var log = Assert.Single(db.ApiUsageLogs.IgnoreQueryFilters());
        Assert.Equal((DigioRates.VehicleRc, 2.00m, true), (log.ApiCode, log.UnitRate, log.IsSuccess));
    }

    [Fact]
    public async Task UntrackedCall_WritesNoRow()
    {
        var r = await Client().GetAsync(1, null, "/x", null, "test call");

        Assert.Equal(DigioStatus.Ok, r.Status);
        Assert.Null(r.RequestId);
        Assert.Empty(Rows());
    }

    private List<DigioRequest> Rows()
    {
        using var db = Anonymous();
        return db.DigioRequests.IgnoreQueryFilters().AsNoTracking().ToList();
    }

    private LosDbContext Anonymous()
    {
        var tenant = new TenantContext(new NoUser(_signedIn), new HttpContextAccessor(), new ActingCompanyStore());
        tenant.EnsureLoadedAsync().GetAwaiter().GetResult();
        return new LosDbContext(_options, tenant);
    }

    public void Dispose()
    {
        _provider.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        try { Directory.Delete(_vaultDir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class Factory(DigioClientTests owner) : IDbContextFactory<LosDbContext>
    {
        public LosDbContext CreateDbContext() => owner.Anonymous();
    }

    private sealed class NoUser(bool signedIn) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(signedIn
                ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(TenantContext.CompanyIdClaim, "1")], "test")
                : new ClaimsIdentity())));
    }

    private sealed class FakeEnv(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LosLms.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FakeDigio : IHttpClientFactory
    {
        public Func<HttpMethod, string, (HttpStatusCode, string)> OnSend { get; set; } = (_, _) => (HttpStatusCode.OK, "{}");
        public int Calls;
        public string? LastHost;

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(FakeDigio owner) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Calls++;
                owner.LastHost = request.RequestUri!.Host;
                var (code, body) = owner.OnSend(request.Method, request.RequestUri.PathAndQuery);
                return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8) });
            }
        }
    }
}
