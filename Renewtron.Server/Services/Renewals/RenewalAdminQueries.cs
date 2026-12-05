using Microsoft.EntityFrameworkCore;
using Renewtron.Data;

namespace Renewtron.Services;

/// <summary>Filters for the admin renewals grid (comma-separated values for multi-select facets).</summary>
public sealed record RenewalListQuery(
    string? Abn = null,
    string? Status = null,
    string? InitiatedBy = null,
    string? Source = null,
    string? FailedAtStep = null,
    string? ErrorCategory = null,
    DateTime? DateFrom = null,
    DateTime? DateTo = null,
    string? View = null,
    int Page = 1,
    int PageSize = 10);

/// <summary>One page of the grid plus the option counts for each facet.</summary>
public sealed record RenewalListPage(int TotalCount, int Page, int PageSize, IReadOnlyList<object> Items, object Facets);

/// <summary>The admin renewals grid and its KPI strip: read-only queries, kept out of the endpoint.</summary>
public static class RenewalAdminQueries
{
    public static async Task<RenewalListPage> ListAsync(ApplicationDbContext db, RenewalListQuery filter)
    {
        var (abn, status, initiatedBy, source, failedAtStep, errorCategory, dateFrom, dateTo, view, page, pageSize) = filter;
        page = Math.Max(1, page);
        // view=toFix: the "Renewals to fix" queue, same test as the sidebar badge.
        var toFix = string.Equals(view, "toFix", StringComparison.OrdinalIgnoreCase);
        pageSize = Math.Clamp(pageSize, 1, 200);

        // Facet params accept comma-separated multi-values ("Failed,Pending").
        var statusValues = Renewtron.Modules.Helpers.ParseEnumList<RenewalStatus>(status);
        var sourceValues = Renewtron.Modules.Helpers.ParseEnumList<RenewalSource>(source);
        var initiatedByValues = Renewtron.Modules.Helpers.ParseEnumList<SearchInitiator>(initiatedBy);
        var categoryValues = (errorCategory ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // One filter pipeline, with each facet dimension excludable so its own option
        // counts can be computed under the OTHER selections (classic faceted search).
        IQueryable<RenewalRequest> Filtered(bool applyStatus = true, bool applySource = true, bool applyInitiatedBy = true, bool applyCategory = true)
        {
            IQueryable<RenewalRequest> q = db.RenewalRequests.AsNoTracking();
            if (toFix)
                q = q.Where(r => !r.IsTest).Where(WorkQueues.RenewalNeedsPerson);
            if (!string.IsNullOrWhiteSpace(abn))
                q = q.Where(r => r.SearchResult.SearchLog.Abn.Contains(abn));
            if (!string.IsNullOrWhiteSpace(failedAtStep))
                q = q.Where(r => r.FailedAtStep == failedAtStep);
            if (dateFrom.HasValue)
                q = q.Where(r => r.InitiatedAt >= dateFrom.Value);
            if (dateTo.HasValue)
            {
                var dt = dateTo.Value.AddDays(1);
                q = q.Where(r => r.InitiatedAt < dt);
            }
            if (applyStatus && statusValues.Length > 0)
                q = q.Where(r => statusValues.Contains(r.Status));
            if (applySource && sourceValues.Length > 0)
                q = q.Where(r => sourceValues.Contains(r.Source));
            if (applyInitiatedBy && initiatedByValues.Length > 0)
                q = q.Where(r => initiatedByValues.Contains(r.SearchResult.SearchLog.InitiatedBy));
            if (applyCategory && categoryValues.Length > 0)
                q = q.Where(r => r.ErrorCategory != null && categoryValues.Contains(r.ErrorCategory));
            return q;
        }

        var query = Filtered()
            .Include(r => r.SearchResult).ThenInclude(s => s.SearchLog)
            .Include(r => r.StripePayment)
            .Include(r => r.Lead);

        var statusFacet = await Filtered(applyStatus: false)
            .GroupBy(r => r.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var sourceFacet = await Filtered(applySource: false)
            .GroupBy(r => r.Source).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var initiatedByFacet = await Filtered(applyInitiatedBy: false)
            .GroupBy(r => r.SearchResult.SearchLog.InitiatedBy).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var categoryFacet = await Filtered(applyCategory: false)
            .Where(r => r.ErrorCategory != null)
            .GroupBy(r => r.ErrorCategory).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();

        var facets = new
        {
            status = statusFacet.OrderByDescending(f => f.Count).Select(f => new { value = f.Key.ToString(), count = f.Count }),
            source = sourceFacet.OrderByDescending(f => f.Count).Select(f => new { value = f.Key.ToString(), count = f.Count }),
            initiatedBy = initiatedByFacet.OrderByDescending(f => f.Count).Select(f => new { value = f.Key.ToString(), count = f.Count }),
            errorCategory = categoryFacet.OrderByDescending(f => f.Count).Select(f => new { value = f.Key!, count = f.Count }),
        };

        var totalCount = await query.CountAsync();
        var now = DateTime.UtcNow;

        var rows = await query
            // The latest try at ASIC first: a retried renewal comes back to the top when it runs again.
            .OrderByDescending(r => r.LastAttemptAt ?? r.InitiatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new
            {
                id = r.Id,
                abn = r.SearchResult.SearchLog.Abn,
                businessName = r.SearchResult.BusinessName,
                renewalYears = r.RenewalYears,
                amount = r.Amount,
                status = r.Status.ToString(),
                source = r.Source.ToString(),
                isTest = r.IsTest,
                paymentType = r.PaymentType.ToString(),
                initiatedAt = r.InitiatedAt,
                completedAt = r.CompletedAt,
                email = r.Email,
                errorMessage = r.ErrorMessage,
                failedAtStep = r.FailedAtStep,
                errorCategory = r.ErrorCategory,
                attemptCount = r.AttemptCount,
                lastAttemptAt = r.LastAttemptAt,
                nextRetryAt = r.NextRetryAt,
                handledAt = r.HandledAt,
                transactionReference = r.TransactionReference,
                bpayReference = r.BpayReference,
                bpayPaidAt = r.BpayPaidAt,
                initiatedByLabel = r.SearchResult.SearchLog.InitiatedBy.ToString(),
                stripePaymentSucceeded = r.StripePayment != null && r.StripePayment.PaymentStatus == StripePaymentStatuses.Succeeded,
                cardBrand = r.StripePayment != null ? r.StripePayment.CardBrand : null,
                cardLast4 = r.StripePayment != null ? r.StripePayment.CardLast4 : null,
                lead = r.Lead == null ? null : new { id = r.Lead.Id, fullName = r.Lead.FullName, email = r.Lead.Email },
            })
            .ToListAsync();

        // Time the row has been in its CURRENT status (TimeSpan ops aren't translatable in EF,
        // so compute in memory). A terminal row entered its status at CompletedAt; an in-flight
        // row (or a failed one, which has no CompletedAt) has been in status since it was initiated.
        var items = rows.Select(r => new
        {
            r.id, r.abn, r.businessName, r.renewalYears, r.amount, r.status, r.source, r.isTest,
            r.paymentType, r.initiatedAt, r.completedAt, r.email, r.errorMessage, r.failedAtStep,
            r.errorCategory, r.attemptCount, r.lastAttemptAt, r.nextRetryAt,
            r.transactionReference, r.bpayReference, r.bpayPaidAt, r.initiatedByLabel, r.stripePaymentSucceeded,
            r.cardBrand, r.cardLast4, r.lead,
            timeInStatusHours = r.completedAt.HasValue
                ? Math.Round((now - r.completedAt.Value).TotalHours, 1)
                : Math.Round((now - r.initiatedAt).TotalHours, 1),
        }).ToList();

        return new RenewalListPage(totalCount, page, pageSize, items.Cast<object>().ToList(), facets);
    }

    /// <summary>
    /// The top of the ASIC runs page: when Renewtron last tried a name at ASIC, and how today's
    /// and the last 7 days' tries went. Unfiltered, and without test customers. A try counts on
    /// the day of its latest attempt; days are Sydney days, like every recurring job.
    /// </summary>
    public static async Task<object> RunsSummaryAsync(ApplicationDbContext db)
    {
        var now = DateTime.UtcNow;
        var aest = TimeZoneInfo.FindSystemTimeZoneById("AUS Eastern Standard Time");
        var aestNow = TimeZoneInfo.ConvertTimeFromUtc(now, aest);
        var todayStart = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(aestNow.Date, DateTimeKind.Unspecified), aest);
        var weekStart = todayStart.AddDays(-6);
        var staleCutoff = now.AddHours(-2);

        var recent = await db.RenewalRequests.AsNoTracking()
            .Where(r => !r.IsTest && (r.LastAttemptAt ?? r.InitiatedAt) >= weekStart)
            .Select(r => new { At = r.LastAttemptAt ?? r.InitiatedAt, r.Status, r.NextRetryAt, r.ErrorCategory, r.HandledAt })
            .ToListAsync();

        object Tally(DateTime from)
        {
            var rows = recent.Where(r => r.At >= from).ToList();
            bool WillRetry(RenewalStatus s, DateTime? next, string? cat) =>
                s == RenewalStatus.Failed && (next != null || cat == RenewalErrorCategories.NotDueYet);
            return new
            {
                tried = rows.Count,
                renewed = rows.Count(r => r.Status == RenewalStatus.Completed),
                going = rows.Count(r => (r.Status == RenewalStatus.Pending || r.Status == RenewalStatus.Processing) && r.At >= staleCutoff),
                stuck = rows.Count(r => (r.Status == RenewalStatus.Pending || r.Status == RenewalStatus.Processing) && r.At < staleCutoff && r.HandledAt == null),
                willRetry = rows.Count(r => WillRetry(r.Status, r.NextRetryAt, r.ErrorCategory)),
                failed = rows.Count(r => r.Status == RenewalStatus.Failed && !WillRetry(r.Status, r.NextRetryAt, r.ErrorCategory)),
            };
        }

        var lastAttemptAt = await db.RenewalRequests.AsNoTracking().Where(r => !r.IsTest)
            .MaxAsync(r => (DateTime?)(r.LastAttemptAt ?? r.InitiatedAt));
        var lastRenewedAt = await db.RenewalRequests.AsNoTracking().Where(r => !r.IsTest && r.Status == RenewalStatus.Completed)
            .MaxAsync(r => r.CompletedAt);

        return new { lastAttemptAt, lastRenewedAt, today = Tally(todayStart), week = Tally(weekStart) };
    }
}
