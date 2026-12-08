using Renewtron.Data;
using Microsoft.Extensions.Options;
using Renewtron.Abstractions;
using Renewtron.Settings;
using Stripe;

namespace Renewtron.Services;

public class StripePaymentService : IStripePaymentService
{
    private readonly StripeSettings _settings;
    private readonly TestModeSettings _testMode;

    public StripePaymentService(IOptionsSnapshot<StripeSettings> settings, IOptionsSnapshot<TestModeSettings> testMode)
    {
        _settings = settings.Value;
        _testMode = testMode.Value;
        StripeConfiguration.ApiKey = _settings.SecretKey;
    }

    /// <summary>The key goes on every request, so a test charge can never fall back to the live key.</summary>
    private RequestOptions Options(bool testMode, string? idempotencyKey = null)
    {
        if (testMode && !_testMode.StripeReady)
            throw new InvalidOperationException("Test mode needs Stripe test keys (Settings → Test mode).");
        return new RequestOptions
        {
            ApiKey = testMode ? _testMode.StripeSecretKey : _settings.SecretKey,
            IdempotencyKey = idempotencyKey,
        };
    }

    public async Task<StripeConfirmResult> ConfirmPaymentAsync(
        decimal amount,
        string customerEmail,
        string description,
        Dictionary<string, string> metadata,
        string paymentMethodId,
        string? idempotencyKey = null,
        bool testMode = false)
    {
        try
        {
            var service = new PaymentIntentService();

            // One PaymentIntent per order: the order's key always returns the same intent,
            // so a retry with another card confirms it again instead of opening a new one.
            // A PaymentIntent can only succeed once, so the order can't be charged twice.
            var paymentIntent = await service.CreateAsync(new PaymentIntentCreateOptions
            {
                Amount = (long)(amount * 100), // Stripe expects amount in cents
                Currency = "aud",
                Description = description,
                // No ReceiptEmail: Stripe emails a receipt to it on every live charge, whatever
                // the Dashboard's receipt setting says. The address goes in metadata instead,
                // so the payment still shows who paid.
                Metadata = new Dictionary<string, string>(metadata) { ["customer_email"] = customerEmail },
                AutomaticPaymentMethods = new PaymentIntentAutomaticPaymentMethodsOptions
                {
                    Enabled = true,
                    AllowRedirects = "never",
                },
            }, Options(testMode, idempotencyKey));

            // Each attempt brings a fresh card token, so this key is new per attempt but
            // the same if the exact request is resent.
            paymentIntent = await service.ConfirmAsync(paymentIntent.Id, new PaymentIntentConfirmOptions
            {
                PaymentMethod = paymentMethodId,
                Expand = ["latest_charge"],
            }, Options(testMode, $"{paymentIntent.Id}:{paymentMethodId}"));

            return paymentIntent.Status switch
            {
                StripePaymentStatuses.Succeeded => new StripeConfirmResult(
                    Success: true, RequiresAction: false,
                    paymentIntent.Id, paymentIntent.ClientSecret,
                    CardOf(paymentIntent), ErrorMessage: null),

                // Issuer wants 3D Secure. Not a decline — the browser must run the
                // challenge via stripe.handleNextAction(clientSecret), then the client
                // calls the completion endpoint to record the renewal.
                "requires_action" => new StripeConfirmResult(
                    Success: false, RequiresAction: true,
                    paymentIntent.Id, paymentIntent.ClientSecret,
                    Card: null, ErrorMessage: null),

                _ => new StripeConfirmResult(
                    Success: false, RequiresAction: false,
                    paymentIntent.Id, paymentIntent.ClientSecret,
                    Card: null, ErrorMessage: $"Payment status: {paymentIntent.Status}"),
            };
        }
        catch (StripeException ex)
        {
            return new StripeConfirmResult(false, false, null, null, null, ex.Message);
        }
    }

    public async Task<StripeIntentState?> GetPaymentIntentAsync(string paymentIntentId, bool testMode = false)
    {
        try
        {
            var service = new PaymentIntentService();
            var paymentIntent = await service.GetAsync(paymentIntentId, new PaymentIntentGetOptions
            {
                Expand = ["latest_charge"],
            }, Options(testMode));
            return new StripeIntentState(
                paymentIntent.Id,
                paymentIntent.Status,
                paymentIntent.Amount,
                paymentIntent.Metadata ?? new Dictionary<string, string>(),
                CardOf(paymentIntent));
        }
        catch (StripeException)
        {
            return null;
        }
    }

    public async Task<StripeRefundResult> RefundAsync(string paymentIntentId, string idempotencyKey, bool testMode = false)
    {
        try
        {
            var refund = await new RefundService().CreateAsync(new RefundCreateOptions
            {
                PaymentIntent = paymentIntentId,
                Reason = "requested_by_customer",
            }, Options(testMode, idempotencyKey));
            // "pending" is normal for some cards: the refund is accepted and settles later.
            var ok = refund.Status is "succeeded" or "pending";
            return new StripeRefundResult(ok, refund.Id, refund.Status, ok ? null : $"Stripe says the refund {refund.Status}.");
        }
        catch (StripeException ex)
        {
            return new StripeRefundResult(false, null, null, ex.StripeError?.Message ?? ex.Message);
        }
    }

    public async Task<long?> RefundedCentsAsync(string paymentIntentId, bool testMode = false)
    {
        try
        {
            var intent = await new PaymentIntentService().GetAsync(paymentIntentId, new PaymentIntentGetOptions
            {
                Expand = ["latest_charge"],
            }, Options(testMode));
            return intent.LatestCharge?.AmountRefunded ?? 0;
        }
        catch (StripeException)
        {
            return null;
        }
    }

    private static StripeCardInfo? CardOf(PaymentIntent paymentIntent)
    {
        var card = paymentIntent.LatestCharge?.PaymentMethodDetails?.Card;
        if (card is null) return null;
        return new StripeCardInfo(card.Brand, card.Last4, card.ExpMonth.ToString(), card.ExpYear.ToString());
    }
}
