namespace Renewtron.Data;

/// <summary>
/// One text message forwarded from a person's phone (an iPhone Shortcut posts it to
/// /api/sms-inbox/{key}): the bank's card-approval texts, so Renewtron can read them
/// itself. Kept for <see cref="KeepFor"/>, then deleted: they carry approval links and codes.
/// </summary>
public class InboundSms
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    public Guid Id { get; set; }
    public DateTime ReceivedAt { get; set; }
    /// <summary>The link in the text: the one the phone picked out, else the first one found in the text.</summary>
    public string? Link { get; set; }
    /// <summary>The whole text, when the phone sent it.</summary>
    public string? Message { get; set; }
    /// <summary>Exactly what the phone posted, for when it isn't in the shape we expected.</summary>
    public string Raw { get; set; } = string.Empty;
    /// <summary>When a payment took its code from this message. A code is taken once.</summary>
    public DateTime? UsedAt { get; set; }
}
