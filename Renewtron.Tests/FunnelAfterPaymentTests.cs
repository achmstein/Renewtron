using Microsoft.EntityFrameworkCore;
using Renewtron.Data;
using Renewtron.Modules;

namespace Renewtron.Tests;

public class FunnelAfterPaymentTests
{
    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static void Add(ApplicationDbContext db, string visitor, string step, string path) =>
        db.FunnelEvents.Add(new FunnelEvent
        {
            Id = Guid.NewGuid(), VisitorId = visitor, SessionId = visitor, Step = step, Path = path, CreatedAt = DateTime.UtcNow,
        });

    [Fact]
    public async Task Counts_people_per_place_and_who_left_without_signing()
    {
        await using var db = Db();
        var lead = "/confirmation/" + Guid.NewGuid();
        // Checkout: a signs and goes on; b signs twice (reload); c leaves; d errors then carries on.
        Add(db, "a", FunnelSteps.SignViewed, lead); Add(db, "a", FunnelSteps.SignSubmitted, lead); Add(db, "a", FunnelSteps.PortalSent, lead);
        Add(db, "b", FunnelSteps.SignViewed, lead); Add(db, "b", FunnelSteps.SignViewed, lead); Add(db, "b", FunnelSteps.SignSubmitted, lead);
        Add(db, "c", FunnelSteps.SignViewed, lead);
        Add(db, "d", FunnelSteps.SignViewed, lead); Add(db, "d", FunnelSteps.SignFailed, lead); Add(db, "d", FunnelSteps.SignSkipped, lead); Add(db, "d", FunnelSteps.PortalSent, lead);
        // Order form: e signs, can't be signed in, never presses the button.
        Add(db, "e", FunnelSteps.SignViewed, "/welcome"); Add(db, "e", FunnelSteps.SignSubmitted, "/welcome"); Add(db, "e", FunnelSteps.PortalLoginShown, "/welcome");
        // Emailed link: f opens and leaves.
        Add(db, "f", FunnelSteps.SignViewed, "/sign");
        // Wizard steps are not part of this report.
        Add(db, "g", FunnelSteps.PaymentViewed, "/payment/x");
        await db.SaveChangesAsync();

        var rows = await FunnelModule.AfterPaymentReport(db.FunnelEvents);

        var checkout = rows.Single(r => r.Where == "checkout");
        Assert.Equal(4, checkout.SignViewed);
        Assert.Equal(2, checkout.Signed);
        Assert.Equal(1, checkout.SignFailed);
        Assert.Equal(1, checkout.CarriedOnWithoutSigning);
        Assert.Equal(1, checkout.LeftWithoutSigning);
        Assert.Equal(2, checkout.PortalSent);

        var orderForm = rows.Single(r => r.Where == "order_form");
        Assert.Equal(1, orderForm.Signed);
        Assert.Equal(0, orderForm.PortalSent);
        Assert.Equal(1, orderForm.PortalLoginShown);

        var link = rows.Single(r => r.Where == "email_link");
        Assert.Equal(1, link.SignViewed);
        Assert.Equal(1, link.LeftWithoutSigning);
    }

    [Fact]
    public void After_payment_steps_are_accepted_but_kept_out_of_the_wizard_path()
    {
        foreach (var step in FunnelSteps.AfterPayment)
        {
            Assert.True(FunnelSteps.IsKnown(step));
            Assert.DoesNotContain(FunnelSteps.Ordered, s => s.Step == step);
        }
    }
}
