using Carter;
using Microsoft.EntityFrameworkCore;
using Renewtron.Data;
using Renewtron.Services;

namespace Renewtron.Modules;

/// <summary>
/// Records how far each visitor gets through the renewal wizard, and reports the drop-off.
/// The browser also fires GA4/Meta events, but those get blocked often enough that the
/// numbers here are the ones to trust.
/// </summary>
public sealed class FunnelModule : ICarterModule
{
    public record TrackRequest(
        string Step,
        string? VisitorId,
        string? SessionId,
        Guid? LeadId,
        string? Abn,
        string? Source,
        string? Detail,
        string? Path,
        string? Referrer);

    /// <summary>
    /// The source shown for visitors who came with no source tag. It isn't stored on any event,
    /// so filtering by it means "visitors with no other source in the window".
    /// </summary>
    public const string Direct = "direct";

    /// <summary>
    /// Events of one source's visitors in [from, to). A tagged source matches its events; "direct"
    /// matches every event of a visitor who has no tagged event in the window, which is how the
    /// source list counts them (an event literally tagged "direct" counts as direct too).
    /// </summary>
    private static IQueryable<FunnelEvent> OfSource(IQueryable<FunnelEvent> query, ApplicationDbContext db,
        string? source, DateTime from, DateTime to)
    {
        if (string.IsNullOrWhiteSpace(source)) return query;
        if (!string.Equals(source, Direct, StringComparison.OrdinalIgnoreCase))
            return query.Where(e => e.Source == source);
        return query.Where(e => !db.FunnelEvents.Any(o => o.VisitorId == e.VisitorId
            && o.CreatedAt >= from && o.CreatedAt < to && o.Source != null && o.Source != Direct));
    }

    private static string? Trim(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    public record AfterPaymentRow(
        string Where,
        string Label,
        int SignViewed,
        int Signed,
        int SignFailed,
        int CarriedOnWithoutSigning,
        int LeftWithoutSigning,
        int PortalSent,
        int PortalLoginShown);

    private static readonly string[] AfterPaymentSteps = FunnelSteps.AfterPayment;

    /// <summary>Where someone met the sign page, from the page it was on.</summary>
    private static readonly (string Where, string Label, string PathPrefix)[] AfterPaymentPlaces =
    [
        ("checkout", "Renewtron checkout", "/confirmation"),
        ("order_form", "Ontraport order form", "/welcome"),
        ("email_link", "Emailed signing link", "/sign"),
    ];

    /// <summary>
    /// What paid customers did between paying and the Business Portal, per place, counted in
    /// people. "Left without signing" is everyone who saw the sign page and neither signed nor
    /// carried on. The portal can't be followed further: whether they then signed in there is
    /// the portal's to know.
    /// </summary>
    public static async Task<List<AfterPaymentRow>> AfterPaymentReport(IQueryable<FunnelEvent> events)
    {
        var rows = await events
            .Where(e => AfterPaymentSteps.Contains(e.Step))
            .Select(e => new { e.VisitorId, e.Step, e.Path })
            .Distinct()
            .ToListAsync();

        string? PlaceOf(string? path) => path is null ? null
            : AfterPaymentPlaces.FirstOrDefault(p => path.StartsWith(p.PathPrefix, StringComparison.OrdinalIgnoreCase)).Where;

        var byPlace = rows
            .Select(r => new { r.VisitorId, r.Step, Where = PlaceOf(r.Path) })
            .Where(r => r.Where is not null)
            .ToList();

        return AfterPaymentPlaces.Select(p =>
        {
            var here = byPlace.Where(r => r.Where == p.Where).ToList();
            HashSet<string> Who(string step) => here.Where(r => r.Step == step).Select(r => r.VisitorId).ToHashSet();
            var viewed = Who(FunnelSteps.SignViewed);
            var signed = Who(FunnelSteps.SignSubmitted);
            var skipped = Who(FunnelSteps.SignSkipped);
            var failed = Who(FunnelSteps.SignFailed);
            var portal = Who(FunnelSteps.PortalSent);
            var loginShown = Who(FunnelSteps.PortalLoginShown);
            return new AfterPaymentRow(
                p.Where,
                p.Label,
                SignViewed: viewed.Count,
                Signed: signed.Count,
                SignFailed: failed.Count,
                CarriedOnWithoutSigning: skipped.Count(v => !signed.Contains(v)),
                LeftWithoutSigning: viewed.Count(v => !signed.Contains(v) && !skipped.Contains(v)),
                PortalSent: portal.Count,
                PortalLoginShown: loginShown.Count(v => !portal.Contains(v)));
        }).ToList();
    }

    public record PortalLinkRow(
        string Kind,
        int Issued,
        int Opened,
        int SignedIn,
        int NeverOpened,
        Dictionary<string, int> StuckAt);

    /// <summary>
    /// Portal sign-in links in [from, to) by kind: handed out (checkout, welcome page; emailed
    /// ones only count once tried), opened, signed in, and for everyone else the portal's last
    /// answer ("existing-account", "expired", ...). Outcomes arrive on the portal's sync run, so
    /// the last few minutes are always behind.
    /// </summary>
    public static async Task<List<PortalLinkRow>> PortalLinkReport(ApplicationDbContext db, DateTime from, DateTime to)
    {
        var links = await db.PortalSignInLinks.AsNoTracking()
            .Where(l => (l.IssuedAt ?? l.FirstTriedAt) >= from && (l.IssuedAt ?? l.FirstTriedAt) < to)
            .Select(l => new { l.Kind, l.IssuedAt, l.FirstTriedAt, l.SignedInAt, l.LastOutcome })
            .ToListAsync();

        return new[] { PortalSignInLinkKinds.Checkout, PortalSignInLinkKinds.OrderForm, PortalSignInLinkKinds.Email }
            .Select(kind =>
            {
                var here = links.Where(l => l.Kind == kind).ToList();
                return new PortalLinkRow(
                    kind,
                    Issued: here.Count(l => l.IssuedAt != null),
                    Opened: here.Count(l => l.FirstTriedAt != null),
                    SignedIn: here.Count(l => l.SignedInAt != null),
                    NeverOpened: here.Count(l => l.FirstTriedAt == null),
                    StuckAt: here
                        .Where(l => l.SignedInAt == null && l.LastOutcome != null)
                        .GroupBy(l => l.LastOutcome!)
                        .ToDictionary(g => g.Key, g => g.Count()));
            })
            .ToList();
    }

    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost("/api/track", async (
            TrackRequest request,
            ApplicationDbContext db,
            HttpContext httpContext,
            ILogger<FunnelModule> logger) =>
        {
            // Never let tracking break the wizard: unknown steps and bad payloads are
            // dropped quietly rather than surfaced to the customer.
            if (!FunnelSteps.IsKnown(request.Step))
                return Results.NoContent();

            var visitorId = Trim(request.VisitorId, 64);
            var sessionId = Trim(request.SessionId, 64);
            if (visitorId is null || sessionId is null)
                return Results.NoContent();

            var (ip, ua) = Helpers.ClientInfo(httpContext);

            try
            {
                db.FunnelEvents.Add(new FunnelEvent
                {
                    Id = Guid.NewGuid(),
                    VisitorId = visitorId,
                    SessionId = sessionId,
                    Step = request.Step,
                    LeadId = request.LeadId,
                    Abn = Trim(Helpers.NormalizeAbn(request.Abn), 20),
                    Source = Trim(request.Source, 64),
                    Detail = Trim(request.Detail, 500),
                    Path = Trim(request.Path, 300),
                    Referrer = Trim(request.Referrer, 500),
                    CreatedAt = DateTime.UtcNow,
                    IpAddress = Trim(ip, 50),
                    UserAgent = Trim(ua, 500),
                });
                // The visit's own record of how far they got: the payment page is only seen here.
                if (request.Step == FunnelSteps.PaymentViewed && request.LeadId is { } leadId
                    && await db.Leads.FirstOrDefaultAsync(l => l.Id == leadId) is { } lead)
                    LeadService.Reached(lead, LeadProgress.PaymentPage);
                await db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to record funnel step {Step}", request.Step);
            }

            return Results.NoContent();
        }).WithTags("Wizard");

        var admin = app.MapGroup("/api/admin/funnel").RequireAuthorization().WithTags("Admin.Funnel");

        admin.MapGet("/", async (
            ApplicationDbContext db,
            DateTime? dateFrom = null,
            DateTime? dateTo = null,
            string? source = null) =>
        {
            var now = DateTime.UtcNow;
            var from = dateFrom?.ToUniversalTime() ?? now.AddDays(-30);
            var to = dateTo?.Date.AddDays(1).ToUniversalTime() ?? now.AddDays(1);

            var all = OfSource(db.FunnelEvents.AsNoTracking().Where(e => e.CreatedAt >= from && e.CreatedAt < to),
                db, source, from, to);
            // The wizard's numbers: what happens after paying is reported apart (afterPayment below).
            var query = all.Where(e => !AfterPaymentSteps.Contains(e.Step));

            // One row per visitor per step — everything below is counted off people, not hits.
            var reached = await query
                .GroupBy(e => new { e.VisitorId, e.Step })
                .Select(g => new { g.Key.VisitorId, g.Key.Step, Hits = g.Count() })
                .ToListAsync();

            var visitorsByStep = reached
                .GroupBy(r => r.Step)
                .ToDictionary(g => g.Key, g => g.Count());
            var hitsByStep = reached
                .GroupBy(r => r.Step)
                .ToDictionary(g => g.Key, g => g.Sum(r => r.Hits));

            var totalVisitors = reached.Select(r => r.VisitorId).Distinct().Count();

            var steps = FunnelSteps.Ordered.Select((s, i) =>
            {
                var visitors = visitorsByStep.GetValueOrDefault(s.Step, 0);
                var previous = i == 0 ? visitors : visitorsByStep.GetValueOrDefault(FunnelSteps.Ordered[i - 1].Step, 0);
                var entered = visitorsByStep.GetValueOrDefault(FunnelSteps.Ordered[0].Step, 0);
                return new
                {
                    step = s.Step,
                    label = s.Label,
                    visitors,
                    events = hitsByStep.GetValueOrDefault(s.Step, 0),
                    droppedFromPrevious = Math.Max(previous - visitors, 0),
                    stepConversionPct = previous > 0 ? Math.Round((decimal)visitors * 100m / previous, 1) : 0m,
                    overallConversionPct = entered > 0 ? Math.Round((decimal)visitors * 100m / entered, 1) : 0m,
                };
            }).ToList();

            var exits = FunnelSteps.Exits.Select(s => new
            {
                step = s.Step,
                label = s.Label,
                visitors = visitorsByStep.GetValueOrDefault(s.Step, 0),
            }).ToList();

            // The headline number David asked for: where does each person stop?
            var furthestByVisitor = reached
                .GroupBy(r => r.VisitorId)
                .Select(g => g.OrderByDescending(r => FunnelSteps.RankOf(r.Step)).First().Step);
            var stoppedAt = furthestByVisitor
                .GroupBy(s => s)
                .Select(g => new
                {
                    step = g.Key,
                    label = FunnelSteps.LabelFor(g.Key),
                    visitors = g.Count(),
                    rank = FunnelSteps.RankOf(g.Key),
                })
                .OrderBy(s => s.rank)
                .ToList();

            var completedVisitors = visitorsByStep.GetValueOrDefault(FunnelSteps.RenewalComplete, 0);

            // Source breakdown — how well Ontraport links convert against everything else.
            // A visitor who arrives twice from different campaigns counts under each.
            var visitorSources = await query
                .Where(e => e.Source != null && e.Source != Direct)
                .Select(e => new { e.VisitorId, Source = e.Source! })
                .Distinct()
                .ToListAsync();

            var completedVisitorIds = reached
                .Where(r => r.Step == FunnelSteps.RenewalComplete)
                .Select(r => r.VisitorId)
                .ToHashSet();
            var taggedVisitorIds = visitorSources.Select(v => v.VisitorId).ToHashSet();

            var sourceGroups = visitorSources
                .GroupBy(v => v.Source)
                .Select(g => new { Source = g.Key, Visitors = g.Select(v => v.VisitorId).Distinct().ToList() })
                .ToList();

            var directVisitors = reached
                .Select(r => r.VisitorId)
                .Distinct()
                .Where(id => !taggedVisitorIds.Contains(id))
                .ToList();
            if (directVisitors.Count > 0)
                sourceGroups.Add(new { Source = Direct, Visitors = directVisitors });

            var bySource = sourceGroups
                .Select(g => new
                {
                    source = g.Source,
                    visitors = g.Visitors.Count,
                    completed = g.Visitors.Count(completedVisitorIds.Contains),
                    conversionPct = g.Visitors.Count > 0
                        ? Math.Round((decimal)g.Visitors.Count(completedVisitorIds.Contains) * 100m / g.Visitors.Count, 1)
                        : 0m,
                })
                .OrderByDescending(s => s.visitors)
                .ToList();

            // Visitors and renewals per day across the selected range (capped at 90 days),
            // so the trend chart matches the numbers above it.
            var chartFrom = from < to.AddDays(-90) ? to.AddDays(-90) : from;
            var dailyRaw = await query
                .Where(e => e.CreatedAt >= chartFrom && (e.Step == FunnelSteps.AbnViewed || e.Step == FunnelSteps.RenewalComplete))
                .GroupBy(e => new { e.CreatedAt.Year, e.CreatedAt.Month, e.CreatedAt.Day, e.Step })
                .Select(g => new { g.Key.Year, g.Key.Month, g.Key.Day, g.Key.Step, Count = g.Select(e => e.VisitorId).Distinct().Count() })
                .ToListAsync();
            var lastDay = DateOnly.FromDateTime((to > now ? now : to.AddTicks(-1)).Date);
            var firstDay = DateOnly.FromDateTime(chartFrom.Date);
            var daily = Enumerable.Range(0, lastDay.DayNumber - firstDay.DayNumber + 1).Select(i =>
            {
                var date = firstDay.AddDays(i);
                int CountFor(string step) => dailyRaw
                    .Where(d => d.Step == step && d.Year == date.Year && d.Month == date.Month && d.Day == date.Day)
                    .Sum(d => d.Count);
                return new { date = date.ToString("yyyy-MM-dd"), visitors = CountFor(FunnelSteps.AbnViewed), renewed = CountFor(FunnelSteps.RenewalComplete) };
            }).ToList();

            // The same headline numbers for the window just before this one, for "vs previous period".
            var span = (to > now ? now : to) - from;
            var previousQuery = OfSource(db.FunnelEvents.AsNoTracking().Where(e => e.CreatedAt >= from - span && e.CreatedAt < from),
                db, source, from - span, from).Where(e => !AfterPaymentSteps.Contains(e.Step));

            var afterPayment = await AfterPaymentReport(all);
            // Links carry no traffic source, so these are shown only for all sources.
            var portalLinks = string.IsNullOrWhiteSpace(source) ? await PortalLinkReport(db, from, to) : null;
            var previousVisitors = await previousQuery.Select(e => e.VisitorId).Distinct().CountAsync();
            var previousCompleted = await previousQuery.Where(e => e.Step == FunnelSteps.RenewalComplete).Select(e => e.VisitorId).Distinct().CountAsync();

            return Results.Ok(new
            {
                totalVisitors,
                completedVisitors,
                conversionPct = totalVisitors > 0 ? Math.Round((decimal)completedVisitors * 100m / totalVisitors, 1) : 0m,
                steps,
                exits,
                stoppedAt,
                bySource,
                daily,
                afterPayment,
                portalLinks,
                previous = new
                {
                    totalVisitors = previousVisitors,
                    completedVisitors = previousCompleted,
                    conversionPct = previousVisitors > 0 ? Math.Round((decimal)previousCompleted * 100m / previousVisitors, 1) : 0m,
                },
            });
        });
    }
}
