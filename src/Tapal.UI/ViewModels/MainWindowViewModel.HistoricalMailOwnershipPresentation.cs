using Tapal.App.Services;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private enum HistoricalGlobalNoticeKind { Pending, Held, MutationHeld, Checking, Snapshot }

    private sealed class HistoricalGlobalNotice(
        HistoricalOwnershipScope scope, long generation, long revision,
        HistoricalGlobalNoticeKind kind, HistoricalOwnershipFlight? flight)
    {
        internal HistoricalOwnershipScope Scope { get; } = scope;
        internal long Generation { get; } = generation;
        internal long Revision { get; } = revision;
        internal HistoricalGlobalNoticeKind Kind { get; } = kind;
        internal HistoricalOwnershipFlight? Flight { get; } = flight;
        internal string? FaultType { get; set; }
    }

    private enum HistoricalIngressHoldKind { Admission, MissingReceipt, OwnerClosed, ActorTurn, ActorFault }

    private sealed record HistoricalIngressHold(
        HistoricalIngressHoldKind Kind, StatusActorAdmission? Admission,
        StatusActorTurnOutcome? Outcome, string? FaultType);

    private HistoricalGlobalNotice? historicalOwnershipCurrentGlobalNotice;
    private HistoricalGlobalNotice? historicalOwnershipPendingGlobalNotice;
    private long historicalOwnershipGlobalRevision;
    private long historicalOwnershipLastQueuedGlobalRevision;
    private int historicalOwnershipGlobalNotificationHeld;
    private int historicalOwnershipGlobalNotificationDepth;
    private int historicalOwnershipGlobalRecoveryBudget = 1;
    private HistoricalIngressHold? historicalOwnershipLastIngressHold;
    private int historicalOwnershipIngressNeedsUserReview;
    private long historicalOwnershipIngressRequestRevision;

    private string? CurrentHistoricalOwnershipHeldReason
    {
        get
        {
            if (Volatile.Read(ref historicalOwnershipIngressNeedsUserReview) != 0 &&
                Volatile.Read(ref historicalOwnershipLastIngressHold) is { } held)
            {
                var detail = held.Kind switch
                {
                    HistoricalIngressHoldKind.Admission => $"admission {held.Admission}",
                    HistoricalIngressHoldKind.MissingReceipt => "Accepted without a completion receipt",
                    HistoricalIngressHoldKind.OwnerClosed => "owner closed before its actor action",
                    HistoricalIngressHoldKind.ActorTurn => $"turn {held.Outcome}",
                    _ => $"actor fault {held.FaultType}"
                };
                return $"Local mail ownership diagnostic ingress is held ({detail}). No current clean result was established. Select this account again, or leave and reopen this settings view, to retry.";
            }
            return historicalOwnershipHeldReason;
        }
    }

    private bool OwnsHistoricalGlobalNotice(HistoricalGlobalNotice notice) =>
        IsHistoricalOwnershipActor && !disposed &&
        !historicalOwnershipClosed && notice.Generation == historicalMailOwnershipGeneration &&
        notice.Revision == historicalOwnershipGlobalRevision &&
        ReferenceEquals(historicalOwnershipCurrentGlobalNotice, notice) &&
        MatchesHistoricalOwnershipScope(notice.Scope);

    private HistoricalGlobalNotice? StoreHistoricalGlobalPresentation(
        HistoricalOwnershipScope scope, HistoricalGlobalNoticeKind kind,
        string? heldReason, HistoricalMailOwnershipObservation? observation,
        bool stale, bool checking, HistoricalOwnershipFlight? flight = null,
        bool queueReplay = true)
    {
        if (!MatchesHistoricalOwnershipScope(scope) || disposed) return null;
        HistoricalGlobalNotice notice;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed || !MatchesHistoricalOwnershipScope(scope) ||
                (flight is not null && !OwnsHistoricalOwnershipFlight(flight))) return null;
            notice = new HistoricalGlobalNotice(scope, historicalMailOwnershipGeneration,
                checked(++historicalOwnershipGlobalRevision), kind, flight);
            historicalOwnershipCurrentGlobalNotice = notice;
            // A current actor-owned notice supersedes only the visible prior
            // ingress reason. Its exact refusal metadata remains retained.
            Volatile.Write(ref historicalOwnershipIngressNeedsUserReview, 0);
            historicalOwnershipHeldReason = heldReason;
            globalUnassignedMailOwnershipObservation = observation;
            globalUnassignedMailOwnershipIsStale = stale;
            globalUnassignedMailOwnershipIsChecking = checking;
            Volatile.Write(ref historicalOwnershipGlobalNotificationHeld, 1);
            // Register one joined notification replay before any observer sees
            // this change. It does not start another historical query.
            if (queueReplay) QueueHistoricalGlobalNoticeUnderGate(notice);
            else if (historicalOwnershipPendingGlobalNotice is not null)
                historicalOwnershipPendingGlobalNotice = notice;
        }
        return notice;
    }

    private HistoricalGlobalNotice? ReserveHistoricalNodeNotificationTurn(
        HistoricalOwnershipFlight flight)
    {
        if (!OwnsHistoricalOwnershipFlight(flight) ||
            historicalOwnershipCurrentGlobalNotice is not { } current ||
            current.Generation != flight.Generation) return null;
        // Reserve one real, joined replay before a node callback can consume
        // clean text and then fail. This keeps current global values unchanged
        // and does not publish another healthy global event. A healthy node
        // result acknowledges only this exact reservation; an interrupted
        // result reuses it for the latest Held successor of this generation.
        return StoreHistoricalGlobalPresentation(flight.Scope, current.Kind,
            historicalOwnershipHeldReason, globalUnassignedMailOwnershipObservation,
            globalUnassignedMailOwnershipIsStale, globalUnassignedMailOwnershipIsChecking, flight);
    }

    private void QueueHistoricalGlobalNoticeUnderGate(HistoricalGlobalNotice notice)
    {
        if (historicalOwnershipClosed || notice.Revision == historicalOwnershipLastQueuedGlobalRevision)
            return;
        historicalOwnershipLastQueuedGlobalRevision = notice.Revision;
        historicalOwnershipPendingGlobalNotice = notice;
        if (!historicalOwnershipIngressWorker) StartHistoricalOwnershipIngressWorkerUnderGate();
    }

    private bool TryDeliverHistoricalGlobalNotice(HistoricalGlobalNotice notice)
    {
        if (!OwnsHistoricalGlobalNotice(notice)) return false;
        if (historicalOwnershipGlobalNotificationDepth != 0) return false;
        var priorFeedback = historicalOwnershipFeedback.Value;
        historicalOwnershipFeedback.Value = notice.Scope;
        historicalOwnershipGlobalNotificationDepth++;
        var nodesDelivered = true;
        var globalDelivered = false;
        try
        {
            // Publish the held global value before any node callback can
            // change an equal selection witness. Otherwise a stale-node
            // callback could prevent every later global held event.
            if (!OwnsHistoricalGlobalNotice(notice)) return false;
            OnPropertyChanged(nameof(GlobalUnassignedMailOwnershipSummary));
            globalDelivered = OwnsHistoricalGlobalNotice(notice);
            if (!globalDelivered) return false;
            if (notice.Kind == HistoricalGlobalNoticeKind.Held)
            {
                // Retain every existing skipped-account state. This fanout is
                // not a constant-work claim; only query/fact/producer custody
                // and notification replay admission are capped here.
                for (var index = 0; index < Accounts.Count; index++)
                {
                    if (!OwnsHistoricalGlobalNotice(notice)) return false;
                    var account = Accounts[index];
                    if (account.IsUnified) continue;
                    var confirmed = account.TryMarkOwnedLocalMailOwnershipStale(
                        () => OwnsHistoricalGlobalNotice(notice), out var faultType);
                    if (faultType is not null)
                    {
                        notice.FaultType ??= faultType;
                        if (notice.Flight is { } flight) flight.CallbackFaultType ??= faultType;
                    }
                    nodesDelivered &= confirmed;
                    if (!OwnsHistoricalGlobalNotice(notice)) return false;
                }
            }
            if (!OwnsHistoricalGlobalNotice(notice)) return false;
            if (globalDelivered && nodesDelivered)
                Volatile.Write(ref historicalOwnershipGlobalNotificationHeld, 0);
            return globalDelivered && nodesDelivered;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            notice.FaultType ??= error.GetType().Name;
            if (notice.Flight is { } flight) flight.CallbackFaultType ??= error.GetType().Name;
            return false;
        }
        finally
        {
            historicalOwnershipGlobalNotificationDepth--;
            historicalOwnershipFeedback.Value = priorFeedback;
            if ((!globalDelivered || !OwnsHistoricalGlobalNotice(notice)) &&
                ReferenceEquals(historicalOwnershipCurrentGlobalNotice, notice) &&
                notice.Revision == historicalOwnershipGlobalRevision)
                HoldLatestHistoricalGlobalNoticeAfterInterruption(notice);
        }
    }

    private void ReplayHistoricalGlobalNotice(HistoricalGlobalNotice notice)
    {
        if (Volatile.Read(ref historicalOwnershipGlobalNotificationHeld) == 0) return;
        if (!OwnsHistoricalGlobalNotice(notice))
        {
            var held = historicalOwnershipCurrentGlobalNotice;
            // The worker may have captured this reserved notice before an
            // inline callback failed. Consume that existing replay turn for
            // its current Held successor, even when recovery admission is
            // exhausted. This never borrows a newer generation, renders a
            // clean successor or queues another actor turn/query.
            if (held is null || held.Kind != HistoricalGlobalNoticeKind.Held ||
                held.Generation != notice.Generation || held.Revision <= notice.Revision ||
                !OwnsHistoricalGlobalNotice(held)) return;
            notice = held;
        }
        _ = TryDeliverHistoricalGlobalNotice(notice);
    }

    private void HoldLatestHistoricalGlobalNoticeAfterInterruption(HistoricalGlobalNotice prior)
    {
        if (!IsHistoricalOwnershipActor || disposed || historicalOwnershipClosed ||
            prior.Generation != historicalMailOwnershipGeneration ||
            prior.Revision != historicalOwnershipGlobalRevision) return;
        // A callback may make an equal explicit account choice and invalidate
        // the old notice without creating a new stored account selection. Keep
        // the latest exact scope conservative, with one notification recovery
        // budget; no rescan and no older overwrite of a newer notice.
        var scope = CaptureHistoricalOwnershipScope();
        var mayQueue = historicalOwnershipGlobalRecoveryBudget > 0;
        if (mayQueue) historicalOwnershipGlobalRecoveryBudget--;
        HistoricalGlobalNotice notice;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed || prior.Revision != historicalOwnershipGlobalRevision) return;
            notice = new HistoricalGlobalNotice(scope, historicalMailOwnershipGeneration,
                checked(++historicalOwnershipGlobalRevision), HistoricalGlobalNoticeKind.Held, prior.Flight)
            { FaultType = prior.FaultType ?? prior.Flight?.CallbackFaultType };
            historicalOwnershipCurrentGlobalNotice = notice;
            Volatile.Write(ref historicalOwnershipIngressNeedsUserReview, 0);
            historicalOwnershipHeldReason = "Local mail ownership notification was interrupted. No current clean result was established; select this account again, or leave and reopen this settings view, to retry.";
            globalUnassignedMailOwnershipIsStale = true;
            globalUnassignedMailOwnershipIsChecking = false;
            Volatile.Write(ref historicalOwnershipGlobalNotificationHeld, 1);
            if (mayQueue) QueueHistoricalGlobalNoticeUnderGate(notice);
            else if (historicalOwnershipPendingGlobalNotice is not null)
                historicalOwnershipPendingGlobalNotice = notice;
        }
    }

    private void HoldHistoricalGlobalNoticeForInterruptedFlight(HistoricalOwnershipFlight flight)
    {
        var notice = historicalOwnershipCurrentGlobalNotice;
        if (notice is null || !ReferenceEquals(notice.Flight, flight) ||
            notice.Generation != flight.Generation ||
            notice.Generation != historicalMailOwnershipGeneration) return;
        // A node observer may revoke an equal selection witness without
        // creating a new flight. Revoke clean presentation as well, but never
        // replace a notice already held for the latest exact scope or B's
        // legitimately newer generation. This does not admit another query.
        if (notice.Kind == HistoricalGlobalNoticeKind.Held &&
            MatchesHistoricalOwnershipScope(notice.Scope)) return;
        HoldLatestHistoricalGlobalNoticeAfterInterruption(notice);
    }

    private void RetainHistoricalIngressHold(
        HistoricalIngressHoldKind kind, StatusActorAdmission? admission,
        StatusActorTurnOutcome? outcome, string? faultType,
        long failedRequestRevision, long failedGlobalRevision)
    {
        lock (historicalOwnershipGate)
        {
            historicalOwnershipLastIngressHold = new(kind, admission, outcome, faultType);
            // An older failed turn may not poison an already stored newer
            // owner's notice. Its exact refusal remains retained separately.
            if (historicalOwnershipGlobalRevision > failedGlobalRevision) return;
            Volatile.Write(ref historicalOwnershipIngressNeedsUserReview, 1);
            // Preserve a legitimate newer request rather than making A's
            // refusal discard B. Otherwise retain flags for explicit retry
            // without automatically spinning against Busy/Closed.
            if (historicalOwnershipIngressRequestRevision <= failedRequestRevision)
                historicalOwnershipPendingIngress = false;
            if (historicalOwnershipPendingGlobalNotice is { } pending &&
                pending.Revision <= failedGlobalRevision)
                historicalOwnershipPendingGlobalNotice = null;
            Volatile.Write(ref historicalOwnershipGlobalNotificationHeld, 1);
        }
    }

    private void ResetHistoricalNotificationRecoveryForGenuineIntent()
    {
        historicalOwnershipGlobalRecoveryBudget = 1;
    }
}
