namespace Renewtron.Data;

/// <summary>
/// The declaration a customer signs straight after paying: they are the business name holder
/// (or authorised to act for them) and not disqualified, in ASIC's words. ASIC refuses ASIC key
/// enquiries sent for a holder who hasn't signed anything, so staff use this signature on the
/// pages they send ASIC. One row per signing, kept as signed: the text shown and the drawing.
/// </summary>
public class SignedDeclaration
{
    public Guid Id { get; set; }
    public DateTime SignedAt { get; set; }

    /// <summary>"Checkout" (Renewtron's own card checkout) or "Ontraport" (the welcome page after an Ontraport order form).</summary>
    public string Source { get; set; } = "";

    /// <summary>The wizard lead that paid, for a Checkout signing.</summary>
    public Guid? LeadId { get; set; }
    /// <summary>The Ontraport contact that paid, for an Ontraport signing (also set on a Checkout one when the lead has it).</summary>
    public string? OntraportContactId { get; set; }

    /// <summary>Who signed, as we know them from the lead or the sale (empty until the sale is synced, for Ontraport).</summary>
    public string FullName { get; set; } = "";
    public string? Email { get; set; }
    public string? Abn { get; set; }
    /// <summary>The business names paid for, one per line.</summary>
    public string? BusinessNames { get; set; }

    /// <summary>The declaration exactly as it was on the page, one point per line.</summary>
    public string Declaration { get; set; } = "";
    /// <summary>The drawn signature: a PNG with a transparent background.</summary>
    public byte[] SignaturePng { get; set; } = [];

    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
}
