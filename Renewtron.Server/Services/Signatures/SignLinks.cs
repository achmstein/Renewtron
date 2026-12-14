using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renewtron.Data;
using Renewtron.Services.Email;
using Renewtron.Settings;

namespace Renewtron.Services;

/// <summary>What sending signing links to everyone waiting did.</summary>
public sealed record SignLinkRun(int Sent, int AlreadyAsked, int NoEmail, int Failed);

/// <summary>
/// The link a client who hasn't signed gets by email: their own way to the "Confirm and sign" page,
/// for clients who paid before the page existed (or left it). The token names one key request and is
/// sealed with the server's data-protection keys, so it can't be made up or changed; it lasts
/// <see cref="Lifetime"/>. Signing through it covers every request of that client.
/// </summary>
public sealed class SignLinks(
    IDataProtectionProvider dataProtection,
    ApplicationDbContext db,
    IEmailTemplates templates,
    IEmailSender sender,
    IOptionsSnapshot<WinBackSettings> site,
    ILogger<SignLinks> logger)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(60);

    /// <summary>"Send to everyone waiting" skips a client emailed this recently.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromDays(3);

    private ITimeLimitedDataProtector Protector =>
        dataProtection.CreateProtector("Renewtron.SignLink.v1").ToTimeLimitedDataProtector();

    public string Token(Guid requestId) => Protector.Protect(requestId.ToString("N"), Lifetime);

    /// <summary>The key request a token names; null when it's not one of ours, or has expired.</summary>
    public Guid? Read(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 1000) return null;
        try
        {
            return Guid.TryParseExact(Protector.Unprotect(token.Trim(), out _), "N", out var id) ? id : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>The page on the renewal site; the local address when Renewtron runs on this machine.</summary>
    public string Url(Guid requestId, HttpRequest? request = null)
    {
        var root = request is not null && request.Host.Host is "localhost" or "127.0.0.1"
            ? LocalRoot(request)
            : (site.Value.SiteUrl ?? "").Trim().TrimEnd('/');
        return $"{root}/sign?t={Uri.EscapeDataString(Token(requestId))}";
    }

    /// <summary>The page's own address when running locally: the dev proxy rewrites Host to the API's port.</summary>
    private static string LocalRoot(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (Uri.TryCreate(origin, UriKind.Absolute, out var o)) return o.GetLeftPart(UriPartial.Authority);
        if (Uri.TryCreate(request.Headers.Referer.ToString(), UriKind.Absolute, out var r)) return r.GetLeftPart(UriPartial.Authority);
        return $"{request.Scheme}://{request.Host}";
    }

    /// <summary>Emails the client their link and notes when. Throws when the email didn't go.</summary>
    public async Task SendAsync(AsicKeyRequest request, HttpRequest? http = null, CancellationToken ct = default)
    {
        if (!request.Email.Contains('@')) throw new InvalidOperationException("The client has no email address.");
        var model = EmailModels.SignRequest(request, Url(request.Id, http));
        var email = await templates.RenderAsync(EmailTemplateCatalog.SignRequest, model, ct);
        if (!email.Enabled) throw new InvalidOperationException("The \"Please sign for your ASIC key\" email is switched off (Emails → Templates).");

        await sender.SendAsync(new EmailToSend(EmailTemplateCatalog.SignRequest, request.Email.Trim(), email.Subject, email.Text, email.Html,
            ClientId: request.ClientId, TemplateKey: email.Key, TemplateVersion: email.Version), ct);

        // Every open request of this client was asked about by this one email.
        var now = DateTime.UtcNow;
        var emailLower = request.Email.Trim().ToLower();
        var mine = await db.AsicKeyRequests
            .Where(r => r.Id == request.Id || r.Email.ToLower() == emailLower)
            .Where(r => r.Status != AsicKeyRequestStatus.Submitted && r.Status != AsicKeyRequestStatus.KeyReceived)
            .ToListAsync(ct);
        foreach (var r in mine) { r.SignLinkSentAt = now; r.SignLinkSends++; }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// One email per client still to sign: every open key request (to send, or not sent) whose client
    /// hasn't signed, skipping test customers and anyone emailed in the last <see cref="ResendAfter"/>.
    /// </summary>
    public async Task<SignLinkRun> SendToAllWaitingAsync(HttpRequest? http = null, CancellationToken ct = default)
    {
        var since = DateTime.UtcNow - ResendAfter;
        var waiting = await SignatureService.WhereSigned(db.AsicKeyRequests, db, signed: false)
            .Where(r => !r.IsTest && (r.Status == AsicKeyRequestStatus.Pending || r.Status == AsicKeyRequestStatus.Failed || r.Status == AsicKeyRequestStatus.Manual))
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        int sent = 0, asked = 0, noEmail = 0, failed = 0;
        foreach (var client in waiting.GroupBy(r => r.Email.Trim().ToLower()))
        {
            if (!client.Key.Contains('@')) { noEmail++; continue; }
            if (client.Any(r => r.SignLinkSentAt >= since)) { asked++; continue; }
            try
            {
                await SendAsync(client.First(), http, ct);
                sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Signing link to {Email} not sent", client.Key);
                failed++;
            }
        }
        return new SignLinkRun(sent, asked, noEmail, failed);
    }
}
