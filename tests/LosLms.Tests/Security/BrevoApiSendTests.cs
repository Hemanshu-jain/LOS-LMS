using System.Net;
using System.Text.Json;
using LosLms.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LosLms.Tests;

/// <summary>With Brevo__ApiKey set, email goes out as one HTTPS call to Brevo; without it nothing changes.</summary>
public sealed class BrevoApiSendTests
{
    private const string Key = "xkeysib-secret-value";

    private static IConfiguration Config(bool key = true, bool smtp = false) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?>
        {
            ["Smtp:From"] = "no-reply@x.test", ["Smtp:FromName"] = "LOS/LMS",
            ["Brevo:ApiKey"] = key ? " " + Key + "\n" : null, ["Smtp:Host"] = smtp ? "127.0.0.1" : null,
        }).Build();

    [Fact]
    public async Task TheMessageIsOnePostWithTheKeySenderReplyToAndAttachment()
    {
        var brevo = new FakeBrevo(HttpStatusCode.Created);
        var sender = new SmtpEmailSender(Config(), new ListLog(), brevo);

        Assert.True(sender.IsConfigured);
        Assert.True(await sender.SendAsync("asha@example.in", "Welcome letter", "<p>hi</p>", "hi",
            new EmailAttachment("w.pdf", [1, 2, 3]), "loans@one.in", new EmailFrom("One Finance", "loans@one.in")));

        Assert.Equal("https://api.brevo.com/v3/smtp/email", brevo.Url);
        Assert.Equal(Key, brevo.ApiKey);
        var body = JsonDocument.Parse(brevo.Body!).RootElement;
        Assert.Equal("One Finance", body.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("loans@one.in", body.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("asha@example.in", body.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Equal("loans@one.in", body.GetProperty("replyTo").GetProperty("email").GetString());
        Assert.Equal("w.pdf", body.GetProperty("attachment")[0].GetProperty("name").GetString());
        Assert.Equal("AQID", body.GetProperty("attachment")[0].GetProperty("content").GetString());
        Assert.Equal("hi", body.GetProperty("textContent").GetString());
    }

    [Fact]
    public async Task WithoutANamedSenderItUsesTheSystemFrom()
    {
        var brevo = new FakeBrevo(HttpStatusCode.Created);

        await new SmtpEmailSender(Config(), new ListLog(), brevo).SendAsync("a@b.test", "Hi", "<p>x</p>", "x");

        var sender = JsonDocument.Parse(brevo.Body!).RootElement.GetProperty("sender");
        Assert.Equal(("LOS/LMS", "no-reply@x.test"), (sender.GetProperty("name").GetString(), sender.GetProperty("email").GetString()));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task ARefusalReturnsFalseAndTheLogNeverHoldsTheKeyOrTheText(HttpStatusCode status)
    {
        var log = new ListLog();

        var sent = await new SmtpEmailSender(Config(), log, new FakeBrevo(status)).SendAsync("asha@example.in", "Hi", "<p>x</p>", "one-time-link");

        Assert.False(sent);
        var line = Assert.Single(log.Lines);
        Assert.Contains(((int)status).ToString(), line);
        Assert.DoesNotContain(Key, line);
        Assert.DoesNotContain("one-time-link", line);
    }

    [Fact]
    public async Task ANetworkFailureIsLoggedNotThrown()
    {
        Assert.False(await new SmtpEmailSender(Config(), new ListLog(), new FakeBrevo(throws: true)).SendAsync("a@b.test", "Hi", "<p>x</p>", "x"));
    }

    [Fact]
    public async Task WithoutTheKeyTheApiIsNeverCalled()
    {
        var brevo = new FakeBrevo(HttpStatusCode.Created);
        var sender = new SmtpEmailSender(Config(key: false), new ListLog(), brevo);

        Assert.False(sender.IsConfigured); // no key and no SMTP host: as before
        Assert.False(await sender.SendAsync("a@b.test", "Hi", "<p>x</p>", "x"));
        Assert.True(new SmtpEmailSender(Config(key: false, smtp: true), new ListLog(), brevo).IsConfigured);
        Assert.Null(brevo.Url);
    }

    private sealed class FakeBrevo(HttpStatusCode status = HttpStatusCode.OK, bool throws = false) : HttpMessageHandler, IHttpClientFactory
    {
        public string? Url { get; private set; }
        public string? ApiKey { get; private set; }
        public string? Body { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (throws)
            {
                throw new HttpRequestException("down");
            }

            (Url, ApiKey, Body) = (request.RequestUri!.ToString(), request.Headers.GetValues("api-key").Single(), await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"Key not found one-time-link\"}") };
        }
    }

    private sealed class ListLog : ILogger<SmtpEmailSender>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }
}
