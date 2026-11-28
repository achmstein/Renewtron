using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using Carter;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renewtron.Data;
using Renewtron.Settings;

namespace Renewtron.Modules;

/// <summary>
/// Where a phone forwards its text messages. An iPhone Shortcut ("when a message contains …")
/// posts JSON <c>{ "link": "...", "message": "..." }</c> to /api/sms-inbox/{key}; the key in the
/// address is the only credential (Shortcuts on someone else's phone: one thing to paste).
/// Each message is stored as it came; /api/admin/sms-inbox lists the latest.
/// </summary>
public sealed class SmsInboxModule : ICarterModule
{
    private const int MaxBodyBytes = 16 * 1024;

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/sms-inbox/{key}", async (
            string key,
            HttpRequest request,
            ApplicationDbContext db,
            IOptionsSnapshot<SmsInboxSettings> settings,
            ILogger<SmsInboxModule> logger,
            CancellationToken ct) =>
        {
            // A wrong key looks the same as no such address.
            if (!settings.Value.Ready || !SameKey(key, settings.Value.Key!))
            {
                // Logged (without the key) so a mistyped address on the phone can be told from silence.
                logger.LogWarning("Text message refused: wrong key in the address ({Length} characters, from {Agent})",
                    key.Length, request.Headers.UserAgent.ToString());
                return Results.NotFound();
            }

            var raw = await ReadBodyAsync(request, ct);
            if (raw is null) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            var (link, message) = Parse(raw, request.ContentType);
            if (link is null && message is null)
            {
                // The phone reached us but sent no text: its "message" field isn't the Shortcut Input variable.
                logger.LogWarning("Text message refused: nothing in it ({Bytes} bytes of {ContentType}, from {Agent}): {Raw}",
                    raw.Length, request.ContentType, request.Headers.UserAgent.ToString(), raw.Length > 200 ? raw[..200] : raw);
                return Results.BadRequest(new { error = "Nothing received: send JSON with \"link\" and/or \"message\"." });
            }

            var now = DateTime.UtcNow;
            db.InboundSms.Add(new InboundSms { Id = Guid.NewGuid(), ReceivedAt = now, Link = link, Message = message, Raw = raw });
            // A handful of texts a day, so the old ones are few: loaded and removed in the same save.
            var cutoff = now - InboundSms.KeepFor;
            db.InboundSms.RemoveRange(await db.InboundSms.Where(m => m.ReceivedAt < cutoff).ToListAsync(ct));
            await db.SaveChangesAsync(ct);

            // The link and text are credentials for a payment: only their shape goes to the log.
            logger.LogInformation("Text message received from the phone: link {HasLink}, {Length} characters of text",
                link is null ? "none" : new Uri(link).Host, message?.Length ?? 0);
            return Results.Ok(new { ok = true, receivedAt = now });
        }).WithTags("SmsInbox").DisableAntiforgery();

        app.MapGet("/api/admin/sms-inbox", async (ApplicationDbContext db, IOptionsSnapshot<SmsInboxSettings> settings, int take = 20) =>
        {
            var items = await db.InboundSms.AsNoTracking()
                .OrderByDescending(m => m.ReceivedAt)
                .Take(Math.Clamp(take, 1, 100))
                .Select(m => new { id = m.Id, receivedAt = m.ReceivedAt, usedAt = m.UsedAt, link = m.Link, message = m.Message, raw = m.Raw })
                .ToListAsync();
            return Results.Ok(new { ready = settings.Value.Ready, useForOtp = settings.Value.UseForOtp, keptForDays = (int)InboundSms.KeepFor.TotalDays, items });
        }).RequireAuthorization().WithTags("Admin.SmsInbox");
    }

    private static bool SameKey(string given, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(expected));

    /// <summary>The body as text, or null when it's bigger than a text message could be.</summary>
    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength > MaxBodyBytes) return null;
        var buffer = new byte[MaxBodyBytes + 1];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await request.Body.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0) break;
            read += n;
        }
        return read > MaxBodyBytes ? null : Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// <summary>
    /// The link and text out of what the phone posted. Shortcuts is set up by hand, so this takes
    /// what it gets: JSON (a value may be text or a list), a form, or the bare text of the message.
    /// When no link was picked out on the phone, the first one in the text is used.
    /// </summary>
    public static (string? Link, string? Message) Parse(string raw, string? contentType)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return (null, null);

        string? link = null, message = null;
        if (TryJsonObject(raw, out var json))
        {
            using (json)
                foreach (var property in json.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("link") || property.NameEquals("url") || property.NameEquals("urls")) link ??= Text(property.Value);
                    else if (property.NameEquals("message") || property.NameEquals("text") || property.NameEquals("body")) message ??= Text(property.Value);
                }
        }
        else if (contentType?.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
        {
            var form = HttpUtility.ParseQueryString(raw);
            link = Clean(form["link"]);
            message = Clean(form["message"]);
        }
        else
        {
            message = raw;
        }

        // A "link" that isn't one (the whole text put in the wrong box) is the message.
        var url = FirstUrl(link);
        if (url is null && link is not null) message ??= link;
        return (url ?? FirstUrl(message), message);
    }

    private static bool TryJsonObject(string raw, out JsonDocument json)
    {
        json = null!;
        if (!raw.StartsWith('{')) return false;
        try
        {
            json = JsonDocument.Parse(raw);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => Clean(value.GetString()),
        JsonValueKind.Array => Clean(string.Join("\n", value.EnumerateArray().Select(Text).Where(t => t is not null))),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => Clean(value.GetRawText()),
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FirstUrl(string? text)
    {
        if (text is null) return null;
        var match = Regex.Match(text, @"https?://[^\s<>""']+", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        // A full stop or bracket after a link in a sentence isn't part of it.
        var url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
        return Uri.TryCreate(url, UriKind.Absolute, out _) ? url : null;
    }
}
