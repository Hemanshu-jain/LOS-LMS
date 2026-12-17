using System.Net;
using System.Security.Claims;
using System.Text;
using LosLms.Data;
using LosLms.Models;
using LosLms.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace LosLms.Tests;

/// <summary>Emailing and WhatsApp-ing a generated PDF: only for a file the user's company can see, attached, replied to the company, recorded.</summary>
public sealed class DocumentShareTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"share-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<LosDbContext> _options;
    private readonly Capture _mail = new();
    private readonly FakeGoogle _google = new();

    public DocumentShareTests()
    {
        _options = new DbContextOptionsBuilder<LosDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options;
        using var db = new LosDbContext(_options, TenantContext.ForSeeding());
        db.Database.EnsureCreated();
        db.Companies.Add(new Company { Id = 101, Code = "ONE", Name = "One Finance", ContactEmail = "loans@one.in" });
        db.Companies.Add(new Company { Id = 102, Code = "TWO", Name = "Two Finance" });
        db.Applications.Add(new Application { Id = "A1", CompanyId = 101 });
        db.Parties.Add(new Party { ApplicationId = "A1", PartyType = "Applicant", Email = "asha@example.in", Mobile = "9876543210" });
        db.SaveChanges();
    }

    private DocumentShare For(int companyId)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "officer-" + companyId), new Claim(TenantContext.CompanyIdClaim, companyId.ToString())], "test"));
        var tenant = new TenantContext(new FakeAuth(user), new HttpContextAccessor(), new ActingCompanyStore());
        return new DocumentShare(new TenantDbContextFactory(_options, tenant), _mail, new AuditService(_options), new SendThrottle(), tenant, Gmail());
    }

    private GmailSender Gmail()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vault:Key"] = "test-key" }).Build();
        return new GmailSender(new PasswordVault(_options, config, null!), _google,
            Options.Create(new GoogleLoginOptions { ClientId = "id", ClientSecret = "secret" }));
    }

    private List<AuditEntry> Audit()
    {
        using var db = new LosDbContext(_options, TenantContext.ForSeeding());
        return db.AuditEntries.OrderBy(a => a.Id).ToList();
    }

    [Fact]
    public async Task ThePdfGoesAttachedWithTheCompanyAsReplyToAndIsRecorded()
    {
        var problem = await For(101).EmailAsync("A1", " asha@example.in ", "Welcome letter", "w.pdf", [1, 2, 3]);

        Assert.Null(problem);
        var sent = Assert.Single(_mail.Sent);
        Assert.Equal(("asha@example.in", "Welcome letter from One Finance", "loans@one.in", "w.pdf"),
            (sent.To, sent.Subject, sent.ReplyTo, sent.Attachment!.FileName));
        var entry = Assert.Single(Audit());
        Assert.Equal(("document.emailed", 101, "officer-101", "w.pdf emailed to asha@example.in (A1)"), (entry.Action, entry.CompanyId, entry.ActorUserId, entry.Detail));
    }

    [Theory]
    [InlineData(null, null)]                  // never verified: the system's address, company name
    [InlineData("LOANS@one.in", "loans@one.in")] // verified: the company's own
    [InlineData("old@one.in", null)]          // the company email changed after it was verified
    public async Task TheCompanysOwnAddressIsUsedOnlyWhileItIsTheVerifiedOne(string? verified, string? from)
    {
        using (var db = new LosDbContext(_options, TenantContext.ForSeeding()))
        {
            db.Companies.Single(c => c.Id == 101).VerifiedSenderEmail = verified;
            db.SaveChanges();
        }

        Assert.Null(await For(101).EmailAsync("A1", "asha@example.in", "CAM", "c.pdf", [1]));

        Assert.Equal(new EmailFrom("One Finance", from), Assert.Single(_mail.Sent).From);
    }

    [Fact]
    public async Task AnotherCompanyCanNeitherSendNorSeeTheBorrower()
    {
        var other = For(102);

        Assert.Null(await other.ContactAsync("A1"));
        Assert.Equal("This loan file is not available to you.", await other.EmailAsync("A1", "x@example.in", "CAM", "c.pdf", [1]));
        await other.SharedAsync("A1", "c.pdf", shareWindow: true);

        Assert.Empty(_mail.Sent);
        Assert.Empty(Audit());
    }

    [Fact]
    public async Task AFailedSendSaysSoAndRecordsNothing()
    {
        _mail.Fail = true;

        Assert.Equal("The email could not be sent. Check the address and try again.",
            await For(101).EmailAsync("A1", "asha@example.in", "CAM", "c.pdf", [1]));
        Assert.Empty(Audit());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a@b.in,c@d.in")]
    [InlineData("Asha <asha@example.in>")]
    [InlineData("asha@localhost")]
    public async Task OnlyOnePlainAddressIsAccepted(string to)
    {
        Assert.Equal("Enter one valid email address.", await For(101).EmailAsync("A1", to, "CAM", "c.pdf", [1]));
        Assert.Empty(_mail.Sent);
    }

    [Theory]
    [InlineData("9876543210", "919876543210")]
    [InlineData("+91 98765 43210", "919876543210")]
    [InlineData("9198765432", "919198765432")] // ten digits that happen to start with 91
    [InlineData("12345", null)]
    [InlineData(null, null)]
    public void WhatsAppNumberIsNinetyOnePlusTheTenDigits(string? mobile, string? expected) =>
        Assert.Equal(expected, DocumentShare.WhatsAppNumber(mobile));

    [Fact]
    public void TheWhatsAppMessageNamesTheCompanyAndTheDocument() =>
        Assert.Equal("One Finance: please find your welcome letter.", DocumentShare.Message("One Finance", "Welcome letter"));

    [Fact]
    public async Task AConnectedUserSendsThroughTheirOwnGmailAndNoOneElses()
    {
        Gmail().Save("officer-101", "asha.officer@gmail.com", "refresh-101");

        Assert.Null(await For(101).EmailAsync("A1", "asha@example.in", "Welcome letter", "w.pdf", [1, 2, 3]));

        Assert.Empty(_mail.Sent);
        Assert.Contains("refresh_token=refresh-101", _google.TokenRequest);
        Assert.Contains("From: asha.officer@gmail.com\r\nTo: asha@example.in\r\n", _google.Message);
        Assert.Contains("filename=\"w.pdf\"", _google.Message);
        Assert.Contains("from asha.officer@gmail.com", Assert.Single(Audit()).Detail);
        Assert.Null(Gmail().ConnectedAddress("officer-102"));
    }

    [Theory]
    [InlineData("{\"error\":\"invalid_grant\"}", GmailSender.Reconnect)]
    [InlineData("{\"error\":\"internal\"}", "Gmail did not accept the email. Nothing was sent; try again.")]
    public async Task ARefusedGmailNeverFallsBackToAnotherAddress(string answer, string told)
    {
        Gmail().Save("officer-101", "asha.officer@gmail.com", "refresh-101");
        _google.TokenRefusal = answer;

        Assert.Equal(told, await For(101).EmailAsync("A1", "asha@example.in", "CAM", "c.pdf", [1]));

        Assert.Empty(_mail.Sent);
        Assert.Null(_google.Message);
        Assert.Empty(Audit());
    }

    [Fact]
    public async Task DisconnectingRevokesAndForgetsTheToken()
    {
        Gmail().Save("officer-101", "asha.officer@gmail.com", "refresh-101");

        await Gmail().DisconnectAsync("officer-101");

        Assert.Contains("token=refresh-101", _google.Revoked);
        Assert.Null(Gmail().ConnectedAddress("officer-101"));
    }

    public void Dispose() => File.Delete(_file);

    private sealed class FakeGoogle : HttpMessageHandler, IHttpClientFactory
    {
        public string? TokenRefusal { get; set; }
        public string TokenRequest { get; private set; } = "";
        public string? Message { get; private set; }
        public string Revoked { get; private set; } = "";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/token":
                    TokenRequest = body;
                    return TokenRefusal is null ? Reply(HttpStatusCode.OK, "{\"access_token\":\"at\"}") : Reply(HttpStatusCode.BadRequest, TokenRefusal);
                case "/revoke":
                    Revoked = body;
                    return Reply(HttpStatusCode.OK, "{}");
                default:
                    Message = body;
                    return Reply(HttpStatusCode.OK, "{}");
            }
        }

        private static HttpResponseMessage Reply(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed record Message(string To, string Subject, EmailAttachment? Attachment, string? ReplyTo, EmailFrom? From);

    private sealed class Capture : IEmailSender
    {
        public List<Message> Sent { get; } = [];

        public bool Fail { get; set; }

        public bool IsConfigured => true;

        public string? DefaultFrom => "noreply@system.in";

        public Task<bool> SendAsync(string to, string subject, string html, string text, EmailAttachment? attachment = null, string? replyTo = null, EmailFrom? from = null)
        {
            if (!Fail)
            {
                Sent.Add(new Message(to, subject, attachment, replyTo, from));
            }

            return Task.FromResult(!Fail);
        }
    }

    private sealed class FakeAuth(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }
}
