using Microsoft.EntityFrameworkCore;
using Renewtron.Data;
using Renewtron.Modules;
using Renewtron.Services;
using Renewtron.Settings;
using static Renewtron.Services.PortalSignInLinkService;

namespace Renewtron.Tests;

public class PortalSignInLinkTests
{
    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static readonly DateTime T0 = new(2026, 12, 18, 1, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Checkout_link_returns_the_jti_inside_its_token()
    {
        var portal = new PortalSettings { BaseUrl = "https://portal.test", MagicLinkSigningKey = new string('k', 40) };
        var link = portal.CheckoutSignIn("a@test.com", DateTimeOffset.UtcNow, DateTime.UtcNow)!.Value;

        Assert.EndsWith("&from=checkout", link.Url);
        var token = Uri.UnescapeDataString(link.Url.Split("t=")[1].Split('&')[0]);
        var payload = token.Split('.')[0].Replace('-', '+').Replace('_', '/');
        var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=')));
        Assert.Contains($"\"jti\":\"{link.Jti}\"", json);
    }

    [Fact]
    public async Task Reports_update_issued_links_and_start_rows_for_emailed_ones()
    {
        await using var db = Db();
        await RecordIssuedAsync(db, "aaa", PortalSignInLinkKinds.Checkout, leadId: Guid.NewGuid());

        var taken = await RecordAttemptsAsync(db, [
            new("aaa", PortalSignInOutcomes.NotReady, T0, true),
            new("aaa", PortalSignInOutcomes.SignedIn, T0.AddSeconds(3), true),
            new("aaa", PortalSignInOutcomes.Used, T0.AddMinutes(5), true),
            new("bbb", PortalSignInOutcomes.Expired, T0, false),
            new("ccc", "nonsense", T0, false),
            new(null, PortalSignInOutcomes.SignedIn, T0, false),
        ]);

        Assert.Equal(4, taken);
        var a = await db.PortalSignInLinks.SingleAsync(l => l.Jti == "aaa");
        Assert.Equal(3, a.Attempts);
        Assert.Equal(T0.AddSeconds(3), a.SignedInAt);
        Assert.Equal(PortalSignInOutcomes.SignedIn, a.LastOutcome); // a later "used" click doesn't undo it

        var b = await db.PortalSignInLinks.SingleAsync(l => l.Jti == "bbb");
        Assert.Equal(PortalSignInLinkKinds.Email, b.Kind);
        Assert.Null(b.IssuedAt);
        Assert.Equal(PortalSignInOutcomes.Expired, b.LastOutcome);
        Assert.False(await db.PortalSignInLinks.AnyAsync(l => l.Jti == "ccc"));
    }

    [Fact]
    public async Task Report_counts_signed_in_never_opened_and_where_the_rest_stopped()
    {
        await using var db = Db();
        await RecordIssuedAsync(db, "in", PortalSignInLinkKinds.Checkout);
        await RecordIssuedAsync(db, "never", PortalSignInLinkKinds.Checkout);
        await RecordIssuedAsync(db, "existing", PortalSignInLinkKinds.Checkout);
        await RecordIssuedAsync(db, "form", PortalSignInLinkKinds.OrderForm);
        var now = DateTime.UtcNow;
        await RecordAttemptsAsync(db, [
            new("in", PortalSignInOutcomes.SignedIn, now, true),
            new("existing", PortalSignInOutcomes.ExistingAccount, now, true),
            new("form", PortalSignInOutcomes.NotReady, now, true),
        ]);

        var rows = await FunnelModule.PortalLinkReport(db, now.AddDays(-1), now.AddDays(1));

        var checkout = rows.Single(r => r.Kind == PortalSignInLinkKinds.Checkout);
        Assert.Equal(3, checkout.Issued);
        Assert.Equal(2, checkout.Opened);
        Assert.Equal(1, checkout.SignedIn);
        Assert.Equal(1, checkout.NeverOpened);
        Assert.Equal(1, checkout.StuckAt[PortalSignInOutcomes.ExistingAccount]);
        Assert.Equal(1, rows.Single(r => r.Kind == PortalSignInLinkKinds.OrderForm).StuckAt[PortalSignInOutcomes.NotReady]);
    }
}
