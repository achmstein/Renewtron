using System.Text.RegularExpressions;
using Asic.Integrations.Payment.ThreeDS;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Renewtron.Data;
using Renewtron.Settings;

namespace Renewtron.Services;

/// <summary>
/// The bank's one-time code, read from the text messages a phone forwards to Renewtron
/// (<see cref="InboundSms"/>), e.g. "NEVER SHARE THIS CODE: To complete your ISC2ASICPortalWeb
/// transaction AUD 108.00, enter code 147892. Not you? Contact NAB immediately."
/// </summary>
public class InboxSmsProvider(
    IServiceScopeFactory scopes,
    IOptionsMonitor<SmsInboxSettings> settings,
    ILogger<InboxSmsProvider> logger) : ISmsProvider
{
    /// <summary>How long to wait for the text: the phone forwards it when it next has signal.</summary>
    public TimeSpan WaitFor { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan PollEvery { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The bank sends the text a moment before the payment starts waiting for it, so a text that
    /// arrived just before counts too. Safe because a code is taken once (<see cref="InboundSms.UsedAt"/>).
    /// </summary>
    private static readonly TimeSpan JustBefore = TimeSpan.FromSeconds(30);

    public async Task<string> GetOtpAsync()
    {
        var from = DateTime.UtcNow - JustBefore;
        var until = DateTime.UtcNow + WaitFor;
        logger.LogInformation("Waiting for the bank's code from the phone (up to {Minutes:0.#} minutes)", WaitFor.TotalMinutes);

        while (true)
        {
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var waiting = await db.InboundSms
                    .Where(m => m.ReceivedAt >= from && m.UsedAt == null)
                    .OrderBy(m => m.ReceivedAt)
                    .ToListAsync();
                foreach (var sms in waiting)
                {
                    var code = ExtractCode(sms.Message);
                    if (code is null) continue;
                    sms.UsedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                    // The code itself stays out of the log.
                    logger.LogInformation("Bank code taken from the text received at {ReceivedAt:u} (message {Id})", sms.ReceivedAt, sms.Id);
                    return code;
                }
            }

            if (DateTime.UtcNow >= until)
                throw new InvalidOperationException(
                    $"No text with the bank's code reached Renewtron from the phone within {WaitFor.TotalMinutes:0.#} minutes. " +
                    "The bank may have declined the payment, or the phone isn't forwarding its texts (off, no signal, or its Shortcut stopped).");
            await Task.Delay(PollEvery);
        }
    }

    public Task<string?> CheckAsync() => Task.FromResult(settings.CurrentValue.Ready
        ? null
        : "The phone's text messages aren't set up: SmsInbox:Key is missing or too short.");

    /// <summary>
    /// The code in a bank text: the number after the word "code", else a 6 to 8 digit number
    /// standing on its own. Never the amount ("108.00") or digits inside a word ("ISC2ASIC…").
    /// </summary>
    public static string? ExtractCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var afterCode = Regex.Match(text, @"\bcode\s*(?:is|:)?\s*(\d{4,8})(?![\d.,]\d)\b", RegexOptions.IgnoreCase);
        if (afterCode.Success) return afterCode.Groups[1].Value;
        var alone = Regex.Match(text, @"(?<![\w.,$])(\d{6,8})(?![.,]?\d)\b");
        return alone.Success ? alone.Groups[1].Value : null;
    }
}

/// <summary>
/// Where payments read the bank's code from: the phone's forwarded texts when
/// <see cref="SmsInboxSettings.UseForOtp"/> is on, otherwise the Ontraport conversation.
/// Read each time, so the switch takes effect without a restart.
/// </summary>
public class SmsProviderSwitch(
    IOptionsMonitor<SmsInboxSettings> settings,
    InboxSmsProvider inbox,
    OntraportSmsProvider ontraport) : ISmsProvider
{
    private ISmsProvider Current => settings.CurrentValue.UseForOtp ? inbox : ontraport;

    public Task<string> GetOtpAsync() => Current.GetOtpAsync();
    public Task<string?> CheckAsync() => Current.CheckAsync();
}
