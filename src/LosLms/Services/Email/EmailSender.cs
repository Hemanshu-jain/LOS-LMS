using System.Net;
using System.Net.Mail;
using System.Net.Http.Json;

namespace LosLms.Services;

/// <summary>Sends one email. Never throws: a mail problem must not break sign-up or a password reset.</summary>
public sealed record EmailAttachment(string FileName, byte[] Bytes, string ContentType = "application/pdf");

/// <summary>Who an email comes from: a display name, and an address only when the relay has verified it (else the system's own).</summary>
public sealed record EmailFrom(string Name, string? Address = null);

public interface IEmailSender
{
    /// <summary>False until a way to send is set: <c>Brevo__ApiKey</c> or <c>Smtp__Host</c>, plus <c>Smtp__From</c>.</summary>
    bool IsConfigured { get; }

    /// <summary>The system's own sender address, used when the caller names none.</summary>
    string? DefaultFrom { get; }

    /// <returns>True when the message was handed to the mail server; false when not configured or the send failed.</returns>
    Task<bool> SendAsync(string to, string subject, string html, string text, EmailAttachment? attachment = null, string? replyTo = null, EmailFrom? from = null);
}

/// <summary>
/// With <c>Brevo__ApiKey</c> set, sends through Brevo's HTTPS API (a plain POST, so it works wherever the host blocks SMTP);
/// otherwise SMTP over STARTTLS with System.Net.Mail, configured from <c>Smtp__Host/Port/User/Password/From/FromName</c> (values
/// trimmed). Production relays through Brevo on port 2525 because Render blocks 25/465/587. One attempt, logged on failure;
/// with no SMTP configured the email (link included) is logged at Information instead, so development and tests work.
/// </summary>
public sealed class SmtpEmailSender(IConfiguration config, ILogger<SmtpEmailSender> log, IHttpClientFactory? http = null) : IEmailSender
{
    private const string BrevoUrl = "https://api.brevo.com/v3/smtp/email";

    private string? ApiKey => config.Trimmed("Brevo:ApiKey");

    public bool IsConfigured => (ApiKey is not null || config.Trimmed("Smtp:Host") is not null) && config.Trimmed("Smtp:From") is not null;

    public string? DefaultFrom => config.Trimmed("Smtp:From");

    public async Task<bool> SendAsync(string to, string subject, string html, string text, EmailAttachment? attachment = null, string? replyTo = null, EmailFrom? from = null)
    {
        if (!IsConfigured)
        {
            log.LogInformation("SMTP is not configured, so this email was not sent. To: {To} | Subject: {Subject}\n{Text}", to, subject, text);
            return false;
        }

        if (ApiKey is { } key)
        {
            return await SendViaApiAsync(key, to, subject, html, text, attachment, replyTo, from);
        }

        try
        {
            using var message = new MailMessage { Subject = subject, Body = text, IsBodyHtml = false };
            message.From = new MailAddress(from?.Address ?? DefaultFrom!, from?.Name ?? config.Trimmed("Smtp:FromName") ?? "LOS/LMS");
            message.To.Add(to);
            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, null, "text/html"));

            if (replyTo is not null)
            {
                message.ReplyToList.Add(replyTo);
            }

            if (attachment is not null)
            {
                message.Attachments.Add(new Attachment(new MemoryStream(attachment.Bytes), attachment.FileName, attachment.ContentType)); // disposed with the message
            }

            var port = int.TryParse(config.Trimmed("Smtp:Port"), out var p) ? p : 587;
            using var client = new SmtpClient(config.Trimmed("Smtp:Host")!, port)
            {
                // STARTTLS on 587/2525. Only a local mail catcher (MailHog etc.) needs Smtp__EnableSsl=false; never set it for a real relay.
                EnableSsl = !string.Equals(config.Trimmed("Smtp:EnableSsl"), "false", StringComparison.OrdinalIgnoreCase),
                Timeout = 15_000,
            };
            if (config.Trimmed("Smtp:User") is { } user)
            {
                client.Credentials = new NetworkCredential(user, config.Trimmed("Smtp:Password") ?? string.Empty);
            }

            await client.SendMailAsync(message);
            return true;
        }
        catch (Exception ex)
        {
            // The message text (which holds a one-time link) and the credentials are deliberately not logged.
            log.LogWarning("Email to {To} could not be sent: {Error}", Mask(to), ex.GetType().Name + ": " + (ex.InnerException?.Message ?? ex.Message));
            return false;
        }
    }

    private async Task<bool> SendViaApiAsync(string key, string to, string subject, string html, string text, EmailAttachment? attachment, string? replyTo, EmailFrom? from)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, BrevoUrl)
            {
                Content = JsonContent.Create(new
                {
                    sender = new { name = from?.Name ?? config.Trimmed("Smtp:FromName") ?? "LOS/LMS", email = from?.Address ?? DefaultFrom },
                    to = new[] { new { email = to } },
                    subject,
                    htmlContent = html,
                    textContent = text,
                    replyTo = replyTo is null ? null : new { email = replyTo },
                    attachment = attachment is null ? null : new[] { new { name = attachment.FileName, content = Convert.ToBase64String(attachment.Bytes) } },
                }),
            };
            request.Headers.Add("api-key", key);
            using var client = http?.CreateClient() ?? new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            using var response = await client.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                return true;
            }

            // Only the status code: neither the key, the message text (one-time links) nor the reply body is logged.
            log.LogWarning("Email to {To} could not be sent: Brevo answered {Status}", Mask(to), (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning("Email to {To} could not be sent: {Error}", Mask(to), ex.GetType().Name);
            return false;
        }
    }

    private static string Mask(string address)
    {
        var at = address.IndexOf('@');
        return at < 1 ? "***" : address[0] + "***" + address[at..];
    }
}

/// <summary>
/// Caps how many emails one address can be sent per hour, so the public "resend" and "forgot password" forms can't be
/// used to flood someone's inbox. In memory (one server); the per-IP request limiter is separate.
/// </summary>
public sealed class SendThrottle
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(1);
    private const int MaxKeys = 10_000;

    private readonly Dictionary<string, List<DateTime>> _sent = [];
    private readonly object _gate = new();

    /// <summary>True (and counts it) when <paramref name="key"/> may be sent one more email within the window.</summary>
    public bool Allow(string key, DateTime now, int max = 3)
    {
        lock (_gate)
        {
            var times = _sent.TryGetValue(key, out var t) ? t.Where(x => now - x < Window).ToList() : [];
            if (times.Count >= max)
            {
                return false;
            }

            times.Add(now);
            _sent.Remove(key);
            if (_sent.Count >= MaxKeys)
            {
                _sent.Remove(_sent.Keys.First()); // oldest first
            }

            _sent[key] = times;
            return true;
        }
    }
}
