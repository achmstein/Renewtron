namespace Renewtron.Settings;

/// <summary>
/// Text messages forwarded from a phone (see <see cref="Data.InboundSms"/>). Bound from "SmsInbox".
/// </summary>
public class SmsInboxSettings
{
    /// <summary>
    /// The secret last part of the address the phone posts to (/api/sms-inbox/{Key}). It is the
    /// only thing that stops a stranger posting messages, so: long and random. Blank (or shorter
    /// than <see cref="MinKeyLength"/>) turns the address off.
    /// </summary>
    public string? Key { get; set; }

    /// <summary>
    /// True: ASIC card payments take the bank's one-time code from these messages.
    /// False: from the Ontraport conversation, as before.
    /// </summary>
    public bool UseForOtp { get; set; }

    public const int MinKeyLength = 24;

    public bool Ready => Key is { Length: >= MinKeyLength };
}
