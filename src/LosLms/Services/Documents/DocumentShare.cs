using System.Net;
using System.Net.Mail;
using LosLms.Data;
using Microsoft.EntityFrameworkCore;

namespace LosLms.Services;

/// <summary>What the share buttons need to know about a loan file. Email and mobile are the borrower's.</summary>
public sealed record ShareContact(string? Email, string? WhatsAppNumber, string Company, string? ReplyTo, string? VerifiedFrom, string? Gmail = null);

/// <summary>
/// Emails a generated PDF, or builds the WhatsApp chat link for it. The loan file is always looked up through the
/// tenant-filtered context first, the same check the /files download makes, so another company's file is never sent.
/// </summary>
public sealed class DocumentShare(
    IDbContextFactory<LosDbContext> dbFactory, IEmailSender mail, AuditService audit, SendThrottle throttle, TenantContext tenant, GmailSender gmail)
{
    private const int MaxSendsPerHour = 30; // per user; the relay is shared by every company

    private readonly Dictionary<string, (DateTime At, Task<ShareContact?> Contact)> _contacts = [];

    public bool EmailReady => mail.IsConfigured;

    public bool GmailOffered => gmail.Enabled;

    /// <summary>The address an email about this file leaves from: the user's own Gmail if connected, else the company's once verified, else the system's.</summary>
    public string? FromAddress(ShareContact contact) => contact.Gmail ?? contact.VerifiedFrom ?? mail.DefaultFrom;

    public static bool SameAddress(string? verified, string? current) =>
        !string.IsNullOrWhiteSpace(verified) && string.Equals(verified.Trim(), current?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>A generated PDF already on file, under the name the download gives it; null when it is not there.</summary>
    public static async Task<(string FileName, byte[] Bytes)?> StoredAsync(IFileStore files, string? key) =>
        !string.IsNullOrWhiteSpace(key) && await files.ReadAllBytesAsync(key) is { Length: > 0 } bytes ? (Path.GetFileName(key), bytes) : null;

    /// <summary>Null when the file is not visible to this user. A table of documents asks once, not once per row.</summary>
    public Task<ShareContact?> ContactAsync(string applicationId)
    {
        if (!_contacts.TryGetValue(applicationId, out var cached) || DateTime.UtcNow - cached.At > TimeSpan.FromSeconds(10) || cached.Contact.IsFaulted)
        {
            _contacts[applicationId] = cached = (DateTime.UtcNow, LoadContactAsync(applicationId));
        }

        return cached.Contact;
    }

    private async Task<ShareContact?> LoadContactAsync(string applicationId)
    {
        await tenant.EnsureLoadedAsync();
        await using var db = await dbFactory.CreateDbContextAsync();
        var application = await db.Applications.AsNoTracking().Where(a => a.Id == applicationId).Select(a => new { a.CompanyId }).FirstOrDefaultAsync();
        if (application is null)
        {
            return null;
        }

        var borrower = await db.Parties.AsNoTracking()
            .Where(p => p.ApplicationId == applicationId && p.PartyType == "Applicant")
            .Select(p => new { p.Email, p.Mobile }).FirstOrDefaultAsync();
        var company = await db.Companies.AsNoTracking().Where(c => c.Id == application.CompanyId)
            .Select(c => new { c.Name, c.ContactEmail, c.VerifiedSenderEmail }).FirstOrDefaultAsync();

        return new ShareContact(borrower?.Email?.Trim(), WhatsAppNumber(borrower?.Mobile),
            company?.Name?.ReplaceLineEndings(" ").Trim() ?? "", ValidEmail(company?.ContactEmail),
            SameAddress(company?.VerifiedSenderEmail, company?.ContactEmail) ? ValidEmail(company?.ContactEmail) : null,
            gmail.ConnectedAddress(tenant.UserId));
    }

    /// <summary>91 + the ten-digit Indian mobile, or null when there is none to open a chat with.</summary>
    public static string? WhatsAppNumber(string? mobile)
    {
        var digits = new string((mobile ?? "").Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 12 && digits.StartsWith("91", StringComparison.Ordinal))
        {
            digits = digits[2..];
        }

        return digits.Length == 10 && digits[0] >= '6' ? "91" + digits : null;
    }

    /// <summary>The words that go with the file in WhatsApp.</summary>
    public static string Message(string company, string document) =>
        $"{(company.Length > 0 ? company + ": " : "")}please find your {Lower(document)}.";

    /// <summary>"Welcome letter" reads "welcome letter" mid-sentence; "CAM" stays "CAM".</summary>
    public static string Lower(string document) =>
        document.Length > 1 && char.IsUpper(document[1]) ? document : document.ToLowerInvariant();

    /// <summary>One plain address, trimmed; null for anything else (lists, display names, spaces).</summary>
    public static string? ValidEmail(string? text)
    {
        var address = text?.Trim();
        return address is { Length: > 0 and <= 200 } && !address.Any(c => char.IsWhiteSpace(c) || c is ',' or ';')
            && MailAddress.TryCreate(address, out var parsed) && parsed.Address == address && parsed.Host.Contains('.')
            ? address : null;
    }

    /// <summary>Sends the PDF. Returns null on success, otherwise what to tell the user.</summary>
    public async Task<string?> EmailAsync(string applicationId, string to, string document, string fileName, byte[] bytes)
    {
        if (ValidEmail(to) is not { } address)
        {
            return "Enter one valid email address.";
        }

        _contacts.Remove(applicationId);
        if (await ContactAsync(applicationId) is not { } contact)
        {
            return "This loan file is not available to you.";
        }

        if (contact.Gmail is null && !mail.IsConfigured)
        {
            return "Email is not set up on this system.";
        }

        if (!throttle.Allow($"share:{tenant.UserId}", DateTime.UtcNow, MaxSendsPerHour))
        {
            return "You have sent too many emails in the last hour. Try again later.";
        }

        var from = contact.Company.Length > 0 ? contact.Company : "your lender";
        var text = $"Please find your {Lower(document)} from {from} attached to this email.";
        var subject = $"{document} from {from}";
        if (contact.Gmail is { } own)
        {
            // Their own Gmail or nothing: a failure is reported, never re-sent from another address.
            if (await gmail.SendAsync(tenant.UserId!, address, subject, text, fileName, bytes) is { } problem)
            {
                return problem;
            }

            await RecordAsync("document.emailed", applicationId, $"{fileName} emailed to {address} from {own} ({applicationId})");
            return null;
        }

        var sent = await mail.SendAsync(address, subject, $"<p>{WebUtility.HtmlEncode(text)}</p>", text,
            new EmailAttachment(fileName, bytes), contact.ReplyTo,
            contact.Company.Length > 0 ? new EmailFrom(contact.Company, contact.VerifiedFrom) : null);
        if (!sent)
        {
            return "The email could not be sent. Check the address and try again.";
        }

        await RecordAsync("document.emailed", applicationId, $"{fileName} emailed to {address} ({applicationId})");
        return null;
    }

    /// <summary>
    /// Records that a document left through WhatsApp's route. Who received it is picked outside this system (the share window or
    /// WhatsApp itself), so the borrower's number is only noted when this system opened that chat.
    /// </summary>
    public async Task SharedAsync(string applicationId, string fileName, bool shareWindow)
    {
        if (await ContactAsync(applicationId) is { } contact)
        {
            var how = shareWindow
                ? "handed to the share window; app, recipient and sending happen there"
                : "downloaded and WhatsApp opened" + (contact.WhatsAppNumber is { } number ? " to " + number : "");
            await RecordAsync("document.shared", applicationId, $"{fileName} {how} ({applicationId})");
        }
    }

    private async Task RecordAsync(string action, string applicationId, string detail)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var companyId = await db.Applications.Where(a => a.Id == applicationId).Select(a => (int?)a.CompanyId).FirstOrDefaultAsync();
        await audit.WriteAsync(action, companyId, tenant.UserId, detail);
    }
}
