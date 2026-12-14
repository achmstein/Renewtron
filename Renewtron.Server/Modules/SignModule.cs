using Carter;
using Renewtron.Services;

namespace Renewtron.Modules;

/// <summary>
/// The "Confirm and sign" page straight after paying (Renewtron's checkout, or the welcome page
/// after an Ontraport order form), before the Business Portal. See <see cref="SignatureService"/>.
/// </summary>
public sealed class SignModule : ICarterModule
{
    public sealed record SignRequest(Guid? LeadId, string? ContactId, string? Signature, string? Token = null);

    public const string RateLimitPolicy = "sign";

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        // The wording the page shows, so what's stored is what was on screen.
        app.MapGet("/api/sign/declaration", (SignatureService signatures) => Results.Ok(new { points = signatures.Declaration }))
            .WithTags("Wizard");

        // A signing link (emailed to a client who hasn't signed): their first name and business
        // names for the page, and whether it's still to sign. Nothing else about them.
        app.MapGet("/api/sign/link", async (string? t, SignatureService signatures, CancellationToken ct) =>
        {
            var (status, firstName, names) = await signatures.LinkAsync(t, ct);
            return Results.Ok(new { status, firstName, names });
        }).WithTags("Wizard").RequireRateLimiting(RateLimitPolicy);

        app.MapPost("/api/sign", async (SignRequest body, SignatureService signatures, HttpContext http, ILogger<SignModule> logger) =>
        {
            var (ip, ua) = Helpers.ClientInfo(http);
            var outcome = await signatures.SignAsync(new SignInput(body.LeadId, body.ContactId, body.Signature, ip, ua, body.Token), http.RequestAborted);
            logger.LogInformation("Declaration for {Who}: {Outcome}",
                body.LeadId is { } id ? $"lead {id}" : !string.IsNullOrWhiteSpace(body.Token) ? "a signing link" : $"Ontraport contact {body.ContactId}", outcome);

            return outcome switch
            {
                SignOutcome.Signed or SignOutcome.AlreadySigned => Results.Ok(new { status = "signed" }),
                SignOutcome.Waiting => Results.Ok(new { status = "waiting" }),
                SignOutcome.Closed => Results.Ok(new { status = "closed" }),
                _ => Results.BadRequest(new { error = "Please sign in the box before submitting." }),
            };
        }).WithTags("Wizard").RequireRateLimiting(RateLimitPolicy);
    }
}
