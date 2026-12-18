namespace Renewtron.Settings;

/// <summary>
/// The Business Portal — where customers see their business names, renewals and ASIC keys
/// after buying here. Bound from "Portal" (Portal__BaseUrl at deploy). Empty BaseUrl means
/// no portal links anywhere.
/// </summary>
public class PortalSettings
{
    /// <summary>e.g. https://portal.example.com.au — no trailing slash needed.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Shared with the portal (≥32 chars). When set with BaseUrl, emails carry a
    /// one-click sign-in link instead of the plain sign-in page.</summary>
    public string? MagicLinkSigningKey { get; set; }

    /// <summary>A signed, single-use, 72-hour sign-in link for this customer; null when the
    /// portal or the signing key isn't configured (callers fall back to <see cref="LoginUrl"/>).</summary>
    public string? SignInUrl(string? email, DateTimeOffset now) => CreateSignInUrl(email, now, null);

    /// <summary>A sign-in link for the checkout's confirmation page. The payer typed the email,
    /// so the portal honours it only for an account created after this wizard run began
    /// (<paramref name="leadCreatedAt"/>), i.e. by this purchase — never an existing one.</summary>
    /// <remarks>Marked <c>from=checkout</c>: the confirmation page sends the payer there itself
    /// (no mail scanner ever sees it), so the portal signs them in without asking for a click.</remarks>
    public string? CheckoutSignInUrl(string? email, DateTimeOffset now, DateTime leadCreatedAt) =>
        CheckoutSignIn(email, now, leadCreatedAt)?.Url;

    /// <summary><see cref="CheckoutSignInUrl"/> with the link's jti, so the caller can record it
    /// (<see cref="Data.PortalSignInLink"/>) and match the portal's report of how it went.</summary>
    public (string Url, string Jti)? CheckoutSignIn(string? email, DateTimeOffset now, DateTime leadCreatedAt) =>
        CreateSignIn(email, now, new DateTimeOffset(DateTime.SpecifyKind(leadCreatedAt, DateTimeKind.Utc))) is { } link
            ? (link.Url + "&from=checkout", link.Jti)
            : null;

    private string? CreateSignInUrl(string? email, DateTimeOffset now, DateTimeOffset? notAccountBefore) =>
        CreateSignIn(email, now, notAccountBefore)?.Url;

    private (string Url, string Jti)? CreateSignIn(string? email, DateTimeOffset now, DateTimeOffset? notAccountBefore)
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(email)
            || string.IsNullOrEmpty(MagicLinkSigningKey) || MagicLinkSigningKey.Length < 32)
            return null;
        var jti = Guid.NewGuid();
        var token = Services.PortalLinks.CreateSignInToken(email, MagicLinkSigningKey, now, jti, notAccountBefore);
        return ($"{BaseUrl.Trim().TrimEnd('/')}/auth/link?t={Uri.EscapeDataString(token)}", jti.ToString("N"));
    }

    /// <summary>The portal's sign-in page, pre-filled with the customer's email; null when unset.</summary>
    public string? LoginUrl(string? email)
    {
        if (string.IsNullOrWhiteSpace(BaseUrl)) return null;
        var root = BaseUrl.Trim().TrimEnd('/');
        return string.IsNullOrWhiteSpace(email)
            ? $"{root}/login"
            : $"{root}/login?email={Uri.EscapeDataString(email.Trim())}";
    }
}
