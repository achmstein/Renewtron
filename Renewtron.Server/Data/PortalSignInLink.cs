namespace Renewtron.Data;

/// <summary>
/// A one-click Business Portal sign-in link, and what happened when someone used it. Renewtron
/// writes the row when it hands a link to the browser (checkout, the Ontraport welcome page);
/// the portal reports each try (<c>POST /api/partner/sign-in-link-attempts</c>) on its sync run.
/// A link Renewtron didn't record here (one in an email) gets its row from the portal's report.
/// This is how the admin sees who actually got into the portal after paying, and why not.
/// </summary>
public class PortalSignInLink
{
    /// <summary>The token's jti (a Guid, "N" format): the portal reports it back.</summary>
    public string Jti { get; set; } = string.Empty;

    /// <summary>One of <see cref="PortalSignInLinkKinds"/>.</summary>
    public string Kind { get; set; } = PortalSignInLinkKinds.Email;

    public Guid? LeadId { get; set; }
    public string? OntraportContactId { get; set; }

    /// <summary>When Renewtron handed it out; null for a link first heard of from the portal.</summary>
    public DateTime? IssuedAt { get; set; }

    public int Attempts { get; set; }
    public DateTime? FirstTriedAt { get; set; }
    public DateTime? LastTriedAt { get; set; }

    /// <summary>The portal's answer to the latest try: one of <see cref="PortalSignInOutcomes"/>.</summary>
    public string? LastOutcome { get; set; }

    /// <summary>When it signed them in (a link does that at most once).</summary>
    public DateTime? SignedInAt { get; set; }
}

public static class PortalSignInLinkKinds
{
    public const string Checkout = "checkout";
    public const string OrderForm = "order_form";
    public const string Email = "email";
}

/// <summary>What the portal answers a sign-in link with (its SignInLinkError reasons, plus success).</summary>
public static class PortalSignInOutcomes
{
    public const string SignedIn = "signed-in";
    public const string Expired = "expired";
    public const string Used = "used";
    public const string Invalid = "invalid";
    public const string NotReady = "not-ready";
    public const string ExistingAccount = "existing-account";

    public static readonly string[] All = [SignedIn, Expired, Used, Invalid, NotReady, ExistingAccount];
}
