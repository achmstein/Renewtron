using Renewtron.Data;

namespace Renewtron.Services;

/// <summary>
/// The one place that decides a paid renewal's status. It works from what the pipeline stores
/// today: the paying record's own state (the Ontraport sale) and the ASIC runs for it.
/// Pure: no database, no clock except <c>today</c>, so every rule is unit-tested.
/// </summary>
public static class RenewalOrderProjection
{
    /// <summary>ASIC opens a name's renewal 29 days before it's due (David wants strictly under 30).</summary>
    public const int WindowDays = 29;

    /// <summary>
    /// ASIC stops offering a name for renewal online this long after it falls due: Renewtron has
    /// never completed a renewal later than this (measured Nov 2026), and the sale pipeline gives up here.
    /// </summary>
    public const int TooLateDays = 30;

    private const string TooLateNote = "Paid, but more than 30 days past the due date: ASIC no longer renews it online. Decide: register it again, or refund.";

    private const string InProgressNote = "Past its due date, and ASIC says a renewal for this ABN is already in progress, so Renewtron can't start this one. Check at ASIC for an unpaid transaction. Renewtron still tries each morning.";

    /// <summary>What the paying record says, before any ASIC run.</summary>
    public enum SourceState
    {
        /// <summary>Paid, nothing started yet (waiting, queued for the next run, or re-checked daily).</summary>
        NotStarted,
        /// <summary>Handed to the renewal pipeline; the attempts say the rest.</summary>
        Queued,
        Completed,
        /// <summary>Failed before any renewal run (the ASIC name search).</summary>
        Failed,
        /// <summary>Ontraport says not to renew it (underpaid, disputed, cancelling…).</summary>
        Ineligible,
    }

    public sealed record Source(
        SourceState State,
        DateOnly? DueDate,
        string? Message = null,
        DateTime? HandledAt = null,
        string? HandledNote = null,
        /// <summary>ASIC's last search said "not due for renewal".</summary>
        bool AsicSaidNotDue = false,
        /// <summary>
        /// The run the paying record points at (the sale's RenewalRequestId; for wizard and manual
        /// renewals, the renewal itself). Older runs it let go of are history: they only count if
        /// one of them renewed the name.
        /// </summary>
        Guid? LinkedAttemptId = null,
        /// <summary>ASIC's name search didn't get an answer and is tried again on its own at this time.</summary>
        DateTime? NextSearchAt = null,
        /// <summary>The order's stored outcome (<see cref="RenewalOrder.Outcome"/>), set by a person or the ASIC check.</summary>
        RenewalOrderReason? Outcome = null,
        DateTime? OutcomeAt = null,
        string? Evidence = null,
        /// <summary>ASIC's last search said "a renewal for this ABN is already in progress", so nothing could be started.</summary>
        bool AsicSaidInProgress = false);

    /// <summary>How often a name ASIC isn't offering now is looked at again.</summary>
    public static readonly TimeSpan RecheckNotOffered = TimeSpan.FromDays(7);

    /// <summary>The stage a stored outcome puts an order in.</summary>
    public static RenewalOrderStage StageOf(RenewalOrderReason outcome) => outcome switch
    {
        RenewalOrderReason.NotOfferedNow => RenewalOrderStage.Waiting,
        < RenewalOrderReason.RenewedElsewhere => RenewalOrderStage.NeedsPerson,
        _ => RenewalOrderStage.Closed,
    };

    public sealed record Attempt(
        Guid Id,
        RenewalStatus Status,
        DateTime InitiatedAt,
        string? ErrorCategory = null,
        string? ErrorMessage = null,
        DateTime? CompletedAt = null,
        DateTime? NextRetryAt = null,
        DateTime? HandledAt = null,
        string? HandledNote = null);

    public sealed record Result(
        RenewalOrderStage Stage,
        RenewalOrderReason? Reason = null,
        DateTime? NextActionAt = null,
        string? Note = null,
        Guid? CurrentAttemptId = null,
        DateTime? RenewedAt = null);

    public static Result Compute(Source source, IReadOnlyList<Attempt> attempts, DateOnly today)
    {
        // Renewed once is renewed: a later failed run (a duplicate) doesn't undo it.
        if (attempts.Where(a => a.Status == RenewalStatus.Completed).OrderBy(a => a.CompletedAt ?? a.InitiatedAt).FirstOrDefault() is { } done)
            return new(RenewalOrderStage.Renewed, CurrentAttemptId: done.Id, RenewedAt: done.CompletedAt ?? done.InitiatedAt);
        if (source.State == SourceState.Completed)
            return new(RenewalOrderStage.Renewed, CurrentAttemptId: Latest(attempts)?.Id);

        var current = source.LinkedAttemptId is { } linked ? attempts.FirstOrDefault(a => a.Id == linked) : null;

        // A stored outcome: closed stays closed; a stop for a person (lapsed, wrong name, not
        // offered now) holds until a newer ASIC run starts.
        if (source.Outcome is { } outcome)
        {
            var stage = StageOf(outcome);
            var newerRun = Latest(attempts) is { } last && source.OutcomeAt is { } decided && last.InitiatedAt > decided;
            if (stage == RenewalOrderStage.Closed || !newerRun)
                return new(stage, outcome,
                    NextActionAt: stage == RenewalOrderStage.Waiting ? source.OutcomeAt + RecheckNotOffered : null,
                    Note: source.Evidence, CurrentAttemptId: current?.Id ?? Latest(attempts)?.Id);
        }

        // Settled outside Renewtron (the old "handled"), on the paying record or its last run.
        var handledAt = source.HandledAt ?? current?.HandledAt;
        if (handledAt != null)
            return new(RenewalOrderStage.Closed, RenewalOrderReason.RenewedElsewhere,
                Note: source.HandledNote ?? current?.HandledNote ?? "Marked handled.", CurrentAttemptId: current?.Id ?? Latest(attempts)?.Id);

        var overdue = source.DueDate is { } due && due < today;
        var tooLate = source.DueDate is { } late && today.DayNumber - late.DayNumber > TooLateDays;

        if (current is not null)
        {
            if (current.Status is RenewalStatus.Pending or RenewalStatus.Processing)
                return new(RenewalOrderStage.Renewing, CurrentAttemptId: current.Id);
            // Paid early: waiting for ASIC to open the renewal, checked again on that date.
            if (current.Status == RenewalStatus.Failed && current.ErrorCategory == RenewalErrorCategories.NotDueYet && current.NextRetryAt is { } check)
                return new(RenewalOrderStage.Waiting, NextActionAt: check, CurrentAttemptId: current.Id);
            if (current.NextRetryAt is { } retry)
                return new(RenewalOrderStage.Renewing, NextActionAt: retry, CurrentAttemptId: current.Id);
            return FromFailedAttempt(current, source, overdue, tooLate, today);
        }

        switch (source.State)
        {
            case SourceState.Ineligible:
                return FromIneligible(source.Message);
            case SourceState.Failed when source.NextSearchAt is { } searchAgain:
                return new(RenewalOrderStage.Renewing, NextActionAt: searchAgain,
                    Note: "ASIC didn't answer the name search; Renewtron tries again on its own.");
            case SourceState.Failed:
                return new(RenewalOrderStage.NeedsPerson, NameNotFound(source.Message) ? RenewalOrderReason.NameNotFound : RenewalOrderReason.AttemptsExhausted,
                    Note: source.Message);
        }

        // Not started. Without a due date nothing will start it: say so instead of "due".
        if (source.DueDate is null)
            return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.NoDueDate,
                Note: "Neither Ontraport nor ASIC gave a due date, so Renewtron can't tell when to renew it. Check the name at ASIC.");
        // Past ASIC's online window: the pipeline won't start it, and ASIC wouldn't take it.
        if (tooLate)
            return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.TooLate, Note: TooLateNote);
        // Past due and ASIC keeps answering "already in progress": the daily run can't start it and
        // the name is heading for cancellation, so it isn't simply "due". A person looks at ASIC.
        if (source.AsicSaidInProgress && overdue)
            return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.InProgressAtAsic, Note: InProgressNote);
        // ASIC saying "not due" within a month after our due date: someone renewed it.
        if (source.AsicSaidNotDue && overdue)
            return new(RenewalOrderStage.Closed, RenewalOrderReason.RenewedElsewhere,
                Note: "ASIC says it isn't due, though our due date has passed: renewed outside Renewtron.");
        if (source.DueDate is { } d && d.DayNumber - today.DayNumber > WindowDays)
            return new(RenewalOrderStage.Waiting, NextActionAt: d.AddDays(-WindowDays).ToDateTime(TimeOnly.MinValue));
        return new(RenewalOrderStage.Due);
    }

    private static Result FromFailedAttempt(Attempt a, Source source, bool overdue, bool tooLate, DateOnly today)
    {
        Result Needs(RenewalOrderReason reason) => new(RenewalOrderStage.NeedsPerson, reason, Note: a.ErrorMessage, CurrentAttemptId: a.Id);
        switch (a.ErrorCategory)
        {
            case RenewalErrorCategories.PaymentRisk:
                return Needs(RenewalOrderReason.VerifyPaymentAtAsic);
            case RenewalErrorCategories.CardDeclined:
                return Needs(RenewalOrderReason.CardDeclined);
            case RenewalErrorCategories.BankCodeMissing:
                return Needs(RenewalOrderReason.BankCodeMissing);
            case RenewalErrorCategories.AlreadyInProgress:
                return Needs(RenewalOrderReason.InProgressAtAsic);
            case RenewalErrorCategories.NotDueYet:
                // More than a month late, "not due" is ASIC no longer offering it, not a renewal.
                if (tooLate)
                    return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.TooLate, Note: TooLateNote, CurrentAttemptId: a.Id);
                if (overdue)
                    return new(RenewalOrderStage.Closed, RenewalOrderReason.RenewedElsewhere,
                        Note: "ASIC says it isn't due, though our due date has passed: renewed outside Renewtron.", CurrentAttemptId: a.Id);
                return source.DueDate is { } d && d.DayNumber - today.DayNumber > WindowDays
                    ? new(RenewalOrderStage.Waiting, NextActionAt: d.AddDays(-WindowDays).ToDateTime(TimeOnly.MinValue), CurrentAttemptId: a.Id)
                    : new(RenewalOrderStage.Due, Note: "ASIC said it wasn't due yet; try again.", CurrentAttemptId: a.Id);
            case RenewalErrorCategories.Terminal:
                return Needs(NameNotFound(a.ErrorMessage) ? RenewalOrderReason.NameNotFound : RenewalOrderReason.AsicRefused);
            default:
                // Transient (or unknown) with nothing scheduled: Renewtron has stopped trying.
                return Needs(RenewalOrderReason.AttemptsExhausted);
        }
    }

    private static Result FromIneligible(string? message)
    {
        var m = message ?? "";
        if (m.Contains("minimum renewal fee", StringComparison.OrdinalIgnoreCase))
            return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.BelowMinimumFee, Note: message);
        if (m.Contains("DISPUTE", StringComparison.OrdinalIgnoreCase))
            return new(RenewalOrderStage.Closed, RenewalOrderReason.Disputed, Note: message);
        if (m.Contains("refund", StringComparison.OrdinalIgnoreCase))
            return new(RenewalOrderStage.Closed, RenewalOrderReason.Refunded, Note: message);
        if (m.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
            return new(RenewalOrderStage.Closed, RenewalOrderReason.ClientCancelling, Note: message);
        return new(RenewalOrderStage.NeedsPerson, RenewalOrderReason.Ineligible, Note: message);
    }

    private static bool NameNotFound(string? message)
    {
        var m = message ?? "";
        return m.Contains("not found under ABN", StringComparison.OrdinalIgnoreCase)
            || m.Contains("No business names found", StringComparison.OrdinalIgnoreCase)
            || m.Contains("Could not find business name", StringComparison.OrdinalIgnoreCase)
            || m.Contains("check the ABN", StringComparison.OrdinalIgnoreCase);
    }

    private static Attempt? Latest(IReadOnlyList<Attempt> attempts) =>
        attempts.OrderByDescending(a => a.InitiatedAt).FirstOrDefault();

    /// <summary>The paying sale's state, as the projection reads it.</summary>
    public static SourceState FromSale(OntraportSaleStatus status) => status switch
    {
        OntraportSaleStatus.RenewalCompleted => SourceState.Completed,
        OntraportSaleStatus.RenewalQueued => SourceState.Queued,
        OntraportSaleStatus.RenewalFailed => SourceState.Failed,
        OntraportSaleStatus.IneligibleForRenewal => SourceState.Ineligible,
        // Synced, waiting, ASIC not yet due / in progress (re-checked daily), and the old
        // "more than 30 days past due" give-up: none of them were started.
        _ => SourceState.NotStarted,
    };

}
