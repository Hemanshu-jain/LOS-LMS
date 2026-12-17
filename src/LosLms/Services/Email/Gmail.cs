using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace LosLms.Services;

/// <summary>
/// A user's own Gmail, connected send-only. The refresh token lives sealed in the <see cref="PasswordVault"/> under that
/// user's own key, and every call takes the signed-in user's id, so nobody can send through anyone else's mailbox.
/// </summary>
public sealed class GmailSender(PasswordVault vault, IHttpClientFactory httpFactory, IOptions<GoogleLoginOptions> google)
{
    public const string Scheme = "Gmail";
    public const string CallbackPath = "/signin-gmail";
    public const string SendScope = "https://www.googleapis.com/auth/gmail.send";

    public const string Reconnect = "Your Gmail connection has expired or was removed. Reconnect Gmail, then send again. Nothing was sent.";
    private const string Failed = "Gmail did not accept the email. Nothing was sent; try again.";

    private sealed record Account(string Email, string RefreshToken);

    public bool Enabled => google.Value.Enabled;

    private static string Key(string userId) => "gmail:" + userId;

    private Account? Find(string? userId) =>
        Enabled && !string.IsNullOrEmpty(userId) && vault.TryReveal(Key(userId)) is { } json ? JsonSerializer.Deserialize<Account>(json) : null;

    /// <summary>The Gmail address this user has connected, or null.</summary>
    public string? ConnectedAddress(string? userId) => Find(userId)?.Email;

    public void Save(string userId, string email, string refreshToken) =>
        vault.Store(Key(userId), JsonSerializer.Serialize(new Account(email, refreshToken)));

    /// <summary>Tells Google to drop the permission, then deletes our copy either way.</summary>
    public async Task DisconnectAsync(string userId)
    {
        if (Find(userId) is { } account)
        {
            try
            {
                using var response = await Client().PostAsync("https://oauth2.googleapis.com/revoke",
                    new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = account.RefreshToken }));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { /* our copy still goes */ }
        }

        vault.Remove(Key(userId));
    }

    /// <summary>Sends from the user's own address. Returns null on success, otherwise what to tell the user.</summary>
    public async Task<string?> SendAsync(string userId, string to, string subject, string text, string fileName, byte[] bytes)
    {
        if (Find(userId) is not { } account)
        {
            return Reconnect;
        }

        try
        {
            var client = Client();
            using var token = await client.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = google.Value.ClientId!,
                ["client_secret"] = google.Value.ClientSecret!,
                ["refresh_token"] = account.RefreshToken,
                ["grant_type"] = "refresh_token",
            }));
            var body = await token.Content.ReadAsStringAsync();
            if (!token.IsSuccessStatusCode)
            {
                return body.Contains("invalid_grant", StringComparison.Ordinal) ? Reconnect : Failed;
            }

            using var json = JsonDocument.Parse(body);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://gmail.googleapis.com/upload/gmail/v1/users/me/messages/send?uploadType=media")
            {
                Content = new ByteArrayContent(Mime(account.Email, to, subject, text, fileName, bytes)),
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("message/rfc822");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", json.RootElement.GetProperty("access_token").GetString());

            using var sent = await client.SendAsync(request);
            return sent.IsSuccessStatusCode ? null
                : sent.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden ? Reconnect
                : Failed;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return Failed;
        }
    }

    private HttpClient Client() => httpFactory.CreateClient();

    /// <summary>
    /// The message Gmail's send call takes. Everything that came from a person is base64 encoded, so none of it can add a
    /// header; the two addresses are checked before this (DocumentShare.ValidEmail, Google's own answer).
    /// </summary>
    public static byte[] Mime(string from, string to, string subject, string text, string fileName, byte[] bytes)
    {
        static string Word(string value) => $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(value))}?=";
        static string Block(byte[] value) => Convert.ToBase64String(value, Base64FormattingOptions.InsertLineBreaks);

        var name = fileName.All(c => c is >= ' ' and < (char)127 && c is not ('"' or '\\')) ? fileName : Word(fileName);
        var boundary = "los-" + Guid.NewGuid().ToString("N");
        return Encoding.ASCII.GetBytes(string.Join("\r\n",
            $"From: {from}",
            $"To: {to}",
            $"Subject: {Word(subject)}",
            "MIME-Version: 1.0",
            $"Content-Type: multipart/mixed; boundary=\"{boundary}\"",
            "",
            $"--{boundary}",
            "Content-Type: text/plain; charset=utf-8",
            "Content-Transfer-Encoding: base64",
            "",
            Block(Encoding.UTF8.GetBytes(text)),
            $"--{boundary}",
            $"Content-Type: application/pdf; name=\"{name}\"",
            "Content-Transfer-Encoding: base64",
            $"Content-Disposition: attachment; filename=\"{name}\"",
            "",
            Block(bytes),
            $"--{boundary}--",
            ""));
    }

    /// <summary>
    /// The connect flow is the framework's Google handler under its own scheme and callback, so the state value and the
    /// correlation cookie (CSRF) are its own. Nothing is signed in: the token is stored for the user who started it.
    /// </summary>
    public static void Configure(GoogleOptions o, GoogleLoginOptions google)
    {
        o.ClientId = google.ClientId!;
        o.ClientSecret = google.ClientSecret!;
        o.CallbackPath = CallbackPath;
        o.AccessType = "offline";
        o.Scope.Clear();
        o.Scope.Add("openid");
        o.Scope.Add("email");
        o.Scope.Add(SendScope);

        o.Events.OnCreatingTicket = context =>
        {
            var granted = context.TokenResponse.Response?.RootElement.TryGetProperty("scope", out var scope) == true ? scope.GetString() : "";
            context.Properties.Items["refresh"] = granted?.Split(' ').Contains(SendScope) == true ? context.RefreshToken : null;
            return Task.CompletedTask;
        };
        o.Events.OnTicketReceived = async context =>
        {
            var services = context.HttpContext.RequestServices;
            var signedIn = (await context.HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme)).Principal;
            var userId = signedIn?.FindFirstValue(ClaimTypes.NameIdentifier);
            var email = context.Principal?.FindFirstValue(ClaimTypes.Email);
            var items = context.Properties?.Items;
            var notice = "failed";
            if (userId is not null && items is not null && items.TryGetValue("user", out var starter) && starter == userId && DocumentShare.ValidEmail(email) is { } address)
            {
                if (items.TryGetValue("refresh", out var refresh) && !string.IsNullOrEmpty(refresh))
                {
                    services.GetRequiredService<GmailSender>().Save(userId, address, refresh);
                    await services.GetRequiredService<AuditService>().WriteAsync("gmail.connected", CompanyOf(signedIn!), userId, address);
                    notice = "connected";
                }
                else
                {
                    notice = "noscope";
                }
            }

            var back = items?.TryGetValue("next", out var next) == true && SafeNext(next) is { } safe ? "&next=" + Uri.EscapeDataString(safe) : "";
            context.Response.Redirect("/account/email?notice=" + notice + back);
            context.HandleResponse();
        };
        o.Events.OnRemoteFailure = context =>
        {
            context.Response.Redirect("/account/email?notice=failed");
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }

    /// <summary>A same-site path to come back to, or null: never another site, never a protocol-relative link.</summary>
    public static string? SafeNext(string? next) =>
        next is { Length: > 1 and <= 300 } && next[0] == '/' && next[1] is not ('/' or '\\') && !next.Any(char.IsControl) ? next : null;

    /// <summary>Where a new account goes after it is created: the optional Connect Gmail step (when Google is set up), then on to <paramref name="landing"/>.</summary>
    public string AfterSignup(string landing) =>
        Enabled ? "/account/email?welcome=1&next=" + Uri.EscapeDataString(landing) : landing;

    public static int? CompanyOf(ClaimsPrincipal user) =>
        int.TryParse(user.FindFirstValue(TenantContext.CompanyIdClaim), out var id) ? id : null;

    public static void MapConnect(WebApplication app) =>
        app.MapGet("/account/gmail/connect", (HttpContext http, GmailSender gmail, string? next) =>
        {
            if (!gmail.Enabled || http.User.FindFirstValue(ClaimTypes.NameIdentifier) is not { } userId)
            {
                return Results.NotFound();
            }

            // "consent" every time: without it Google leaves out the refresh token on a reconnect.
            var properties = new GoogleChallengeProperties { RedirectUri = "/account/email", Prompt = "consent" }; // RedirectUri is only a fallback: the ticket handler redirects
            properties.Items["user"] = userId;
            properties.Items["next"] = SafeNext(next);
            return Results.Challenge(properties, [Scheme]);
        }).RequireAuthorization();
}
