using System.Text;
using Tapal.App.Services;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int HistoricalMaximumActiveProducers = 4;
    private const int HistoricalMaximumFacts = 64;
    private const string HistoricalGlobalScope = "tapal-global-unassigned-check";
    private readonly object historicalOwnershipGate = new();
    private readonly HashSet<HistoricalOwnershipFlight> historicalOwnershipFlights = [];
    private readonly TaskCompletionSource<bool> historicalOwnershipDrain =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ActorResultPublicationHandoff? historicalOwnershipIngress;
    private ActorResultPublicationHandoff? historicalOwnershipPublication;
    private readonly SemaphoreSlim historicalOwnershipPublicationSlot = new(1, 1);
    private HistoricalOwnershipFlight? historicalOwnershipCurrent;
    private HistoricalOwnershipScope? historicalOwnershipLastScope;
    private HistoricalOwnershipScope? historicalOwnershipPendingScope;
    private bool historicalOwnershipPendingIngress;
    private bool historicalOwnershipIngressWorker;
    private Task? historicalOwnershipIngressTask;
    private bool historicalOwnershipClosed;
    private Task? historicalOwnershipClose;
    private string? historicalOwnershipHeldReason;
    private long historicalOwnershipDataIntent;
    private int historicalOwnershipFeedbackBudget = 1;
    private HistoricalOwnershipScope? historicalOwnershipReservedFeedbackScope;
    private HistoricalOwnershipScope? historicalOwnershipFeedbackHeldScope;
    private readonly AsyncLocal<HistoricalOwnershipScope?> historicalOwnershipFeedback = new();
    private HistoricalOwnershipScope? historicalOwnershipPendingFeedback;

    private sealed record HistoricalOwnershipScope(
        AccountNodeViewModel? SelectedAccount, long SelectedRevision, long SelectionIntent,
        long AccountsRevision, long PaneRevision, bool Visible, long DataIntent);

    private enum HistoricalOwnershipResultState
    {
        Admitted, Checking, Complete, Partial, Unavailable, Superseded,
        PublicationHeld, Closed
    }

    private sealed class HistoricalOwnershipFlight(
        long generation, HistoricalOwnershipScope scope, AccountNodeViewModel[] accounts)
    {
        internal long Generation { get; } = generation;
        internal HistoricalOwnershipScope Scope { get; } = scope;
        internal AccountNodeViewModel[] Accounts { get; } = accounts;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource<bool> Retirement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool>? CancellationSettlement { get; set; }
        internal HistoricalOwnershipResultState State { get; set; } = HistoricalOwnershipResultState.Admitted;
        internal HistoricalMailOwnershipObservation? GlobalResult { get; set; }
        internal bool GlobalPublished { get; set; }
        internal StatusActorAdmission? LastActorAdmission { get; set; }
        internal StatusActorTurnOutcome? LastActorOutcome { get; set; }
        internal string? CallbackFaultType { get; set; }
        internal HistoricalMailOwnershipObservation?[] Results { get; } = new HistoricalMailOwnershipObservation?[accounts.Length];
        internal HistoricalMailOwnershipObservation?[] ObservedResults { get; } = new HistoricalMailOwnershipObservation?[accounts.Length];
        internal long[] NodeIntents { get; } = new long[accounts.Length];
        internal bool BodyFinished { get; set; }
        internal Task? Producer { get; set; }
    }

    private void InitializeHistoricalMailOwnershipOwner(
        StatusPresentationActorBinding? binding, StatusPresentationHeadlessActor? host)
    {
        // A legacy unbound VM has no verified publication actor. Hold this
        // optional diagnostic rather than assign its UI from a query worker.
        if (binding is null || (binding.IsHeadless &&
            (host is null || !ReferenceEquals(host.Binding, binding)))) return;
        ActorResultPublicationHandoff NewHandoff() => binding.IsHeadless
            ? ActorResultPublicationHandoff.ForHeadlessHost(host!)
            : ActorResultPublicationHandoff.ForCurrentLiveActor(binding);
        historicalOwnershipIngress = NewHandoff();
        historicalOwnershipPublication = NewHandoff();
        historicalMutationControl = NewHandoff();
        localMailOutcomePublication = NewHandoff();
    }

    private bool IsHistoricalOwnershipActor =>
        statusPresentationActor is { IsCurrentActor: true };

    private HistoricalOwnershipScope CaptureHistoricalOwnershipScope() =>
        new(selectedAccount, selectedAccountSetterRevision, selectedAccountSelectionIntentRevision,
            historicalAccountNodes.Revision, senderSettingsPaneRevision,
            !disposed && initialized && IsSettingsSection &&
            (IsSettingsAccountsSection || IsSettingsDiagnosticsSection),
            historicalOwnershipDataIntent);

    private bool MatchesHistoricalOwnershipScope(HistoricalOwnershipScope scope) =>
        IsHistoricalOwnershipActor &&
        scope.SelectedRevision == selectedAccountSetterRevision &&
        scope.SelectionIntent == selectedAccountSelectionIntentRevision &&
        ReferenceEquals(scope.SelectedAccount, selectedAccount) &&
        scope.AccountsRevision == historicalAccountNodes.Revision &&
        scope.PaneRevision == senderSettingsPaneRevision &&
        scope.DataIntent == historicalOwnershipDataIntent &&
        scope.Visible == (!disposed && initialized && IsSettingsSection &&
            (IsSettingsAccountsSection || IsSettingsDiagnosticsSection));

    private bool OwnsHistoricalOwnershipFlight(HistoricalOwnershipFlight flight)
    {
        lock (historicalOwnershipGate)
            if (historicalOwnershipClosed || disposed ||
                !ReferenceEquals(historicalOwnershipCurrent, flight) ||
                !ReferenceEquals(historicalMailOwnershipRefreshCts, flight.Cancellation) ||
                flight.Generation != historicalMailOwnershipGeneration ||
                flight.Cancellation.IsCancellationRequested) return false;
        return historicalMailOwnershipMutationDepth == 0 &&
            flight.Scope.Visible && MatchesHistoricalOwnershipScope(flight.Scope);
    }

    private static bool SameHistoricalLogicalScope(
        HistoricalOwnershipScope left, HistoricalOwnershipScope right) =>
        ReferenceEquals(left.SelectedAccount, right.SelectedAccount) &&
        left.AccountsRevision == right.AccountsRevision && left.PaneRevision == right.PaneRevision &&
        left.Visible == right.Visible && left.DataIntent == right.DataIntent;

    private bool CoalesceHistoricalOwnershipNotificationFeedback()
    {
        if (historicalOwnershipFeedback.Value is not { } feedback) return false;
        var scope = CaptureHistoricalOwnershipScope();
        // Full authority checks SelectionIntent, including equal choices.
        // Logical feedback deliberately ignores it to keep repeats finite.
        if (SameHistoricalLogicalScope(feedback, scope)) return true;
        var exhausted = false;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed) return true;
            if (historicalOwnershipReservedFeedbackScope is { } reserved &&
                SameHistoricalLogicalScope(reserved, scope)) return true;
            if (historicalOwnershipFeedbackBudget == 0)
            {
                historicalOwnershipFeedbackHeldScope = scope;
                exhausted = true;
            }
            else
            {
                historicalOwnershipFeedbackBudget--;
                historicalOwnershipReservedFeedbackScope = scope;
            }
        }
        if (exhausted)
        {
            // Observer feedback may replace the latest held copy, but may not
            // manufacture an endless sequence of actor notification turns.
            var mayReplay = historicalOwnershipGlobalRecoveryBudget > 0;
            if (mayReplay) historicalOwnershipGlobalRecoveryBudget--;
            var notice = StoreHistoricalGlobalPresentation(scope, HistoricalGlobalNoticeKind.Held,
                "Local mail ownership needs a fresh user review after repeated settings changes. Select this account again, or leave and reopen this settings view, to retry.",
                globalUnassignedMailOwnershipObservation, stale: true, checking: false,
                queueReplay: mayReplay);
            if (mayReplay && notice is not null) _ = TryDeliverHistoricalGlobalNotice(notice);
        }
        else RequestHistoricalOwnershipIngress();
        return true;
    }

    private void QueueHistoricalMailOwnershipRefresh()
    {
        if (historicalOwnershipIngress is null) return;
        if (!IsHistoricalOwnershipActor)
        {
            RequestHistoricalOwnershipIngress();
            return;
        }
        if (CoalesceHistoricalOwnershipNotificationFeedback()) return;
        var scope = CaptureHistoricalOwnershipScope();
        if (historicalOwnershipLastScope is not { } last || !SameHistoricalLogicalScope(last, scope))
        {
            historicalOwnershipFeedbackBudget = 1;
            historicalOwnershipFeedbackHeldScope = null;
            ResetHistoricalNotificationRecoveryForGenuineIntent();
        }
        AdmitHistoricalOwnershipRefresh();
    }

    private void QueueHistoricalMailOwnershipAfterUserSelection()
    {
        if (historicalOwnershipIngress is null || !IsHistoricalOwnershipActor) return;
        if (CoalesceHistoricalOwnershipNotificationFeedback()) return;
        var scope = CaptureHistoricalOwnershipScope();
        lock (historicalOwnershipGate)
            if (historicalOwnershipCurrent is { } current &&
                current.Scope == scope && !current.BodyFinished) return;
        // This explicit command tail permits a later same-account retry. It
        // cannot be manufactured repeatedly by its own summary subscribers.
        checked { historicalOwnershipDataIntent++; }
        historicalOwnershipFeedbackBudget = 1;
        historicalOwnershipFeedbackHeldScope = null;
        ResetHistoricalNotificationRecoveryForGenuineIntent();
        AdmitHistoricalOwnershipRefresh();
    }

    private void QueueHistoricalMailOwnershipAfterLocalChange()
    {
        if (historicalOwnershipIngress is null) return;
        // Only the existing completed local-writer or mutation-scope-close
        // tails use this origin. Their real invalidation must survive an
        // inherited observer ExecutionContext after an asynchronous write.
        if (!IsHistoricalOwnershipActor)
        {
            RequestHistoricalOwnershipIngress(dataChanged: true, completedLocalChange: true);
            return;
        }
        checked { historicalOwnershipDataIntent++; }
        historicalOwnershipFeedbackBudget = 1;
        historicalOwnershipFeedbackHeldScope = null;
        ResetHistoricalNotificationRecoveryForGenuineIntent();
        AdmitHistoricalOwnershipRefresh();
    }

    private void RequestHistoricalOwnershipIngress(bool dataChanged = false, bool completedLocalChange = false, bool capacityRetry = false)
    {
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed || disposed) return;
            var feedback = historicalOwnershipFeedback.Value;
            historicalOwnershipPendingFeedback = !historicalOwnershipPendingIngress
                ? feedback
                : historicalOwnershipPendingFeedback is null || feedback is null
                    ? null : feedback;
            historicalOwnershipPendingIngress = true;
            checked { historicalOwnershipIngressRequestRevision++; }
            // Off-actor producer requests cannot write UI intent fields.
            // This bit is consumed once in the actor turn below.
            historicalOwnershipPendingDataChanged |= dataChanged;
            historicalOwnershipPendingLocalChange |= completedLocalChange;
            historicalOwnershipPendingCapacityRetry |= capacityRetry;
            if (historicalOwnershipIngressWorker) return;
            StartHistoricalOwnershipIngressWorkerUnderGate();
        }
    }

    private bool historicalOwnershipPendingDataChanged;
    private bool historicalOwnershipPendingLocalChange;
    private bool historicalOwnershipPendingCapacityRetry;

    private void StartHistoricalOwnershipIngressWorkerUnderGate()
    {
        historicalOwnershipIngressWorker = true;
        var worker = Task.Run(DrainHistoricalOwnershipIngressAsync);
        historicalOwnershipIngressTask = worker;
        _ = worker.ContinueWith(task =>
        {
            if (task.IsFaulted) _ = task.Exception;
            lock (historicalOwnershipGate)
            {
                historicalOwnershipIngressWorker = false;
                if (ReferenceEquals(historicalOwnershipIngressTask, task))
                    historicalOwnershipIngressTask = null;
                if (!historicalOwnershipClosed && (historicalOwnershipPendingIngress ||
                    historicalOwnershipPendingGlobalNotice is not null))
                    StartHistoricalOwnershipIngressWorkerUnderGate();
                CompleteHistoricalOwnershipDrainUnderGate();
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task DrainHistoricalOwnershipIngressAsync()
    {
        long requestRevision = 0;
        long globalRevision = 0;
        StatusActorAdmission? lastAdmission = null;
        HistoricalMutationFlight[] endTickets = [];
        try
        {
            while (true)
            {
                bool processIngress;
                HistoricalGlobalNotice? notice;
                lock (historicalOwnershipGate)
                {
                    if (historicalOwnershipClosed || (!historicalOwnershipPendingIngress &&
                        historicalOwnershipPendingGlobalNotice is null)) break;
                    processIngress = historicalOwnershipPendingIngress;
                    historicalOwnershipPendingIngress = false;
                    notice = historicalOwnershipPendingGlobalNotice;
                    historicalOwnershipPendingGlobalNotice = null;
                    requestRevision = historicalOwnershipIngressRequestRevision;
                    globalRevision = historicalOwnershipGlobalRevision;
                    endTickets = TakeHistoricalMutationEndTicketsUnderGate();
                }
                var claimed = false;
                var endIntentConsumed = false;
                var submission = await Task.Run(() => historicalOwnershipIngress!.TrySubmit(() =>
                {
                    lock (historicalOwnershipGate)
                    {
                        if (historicalOwnershipClosed || disposed) return;
                        claimed = true;
                    }
                    if (notice is not null) ReplayHistoricalGlobalNotice(notice);
                    if (!processIngress) return;
                    bool dataChanged;
                    bool completedLocalChange;
                    bool capacityRetry;
                    HistoricalOwnershipScope? feedback;
                    lock (historicalOwnershipGate)
                    {
                        if (historicalOwnershipClosed || disposed) return;
                        dataChanged = historicalOwnershipPendingDataChanged;
                        historicalOwnershipPendingDataChanged = false;
                        completedLocalChange = historicalOwnershipPendingLocalChange;
                        historicalOwnershipPendingLocalChange = false;
                        capacityRetry = historicalOwnershipPendingCapacityRetry;
                        historicalOwnershipPendingCapacityRetry = false;
                        feedback = historicalOwnershipPendingFeedback;
                        historicalOwnershipPendingFeedback = null;
                    }
                    var scope = CaptureHistoricalOwnershipScope();
                    if (capacityRetry && !completedLocalChange && historicalOwnershipFeedbackHeldScope is { } held &&
                        SameHistoricalLogicalScope(held, scope)) return;
                    if (!completedLocalChange && !capacityRetry && feedback is not null &&
                        SameHistoricalLogicalScope(feedback, scope)) return;
                    if (dataChanged) checked { historicalOwnershipDataIntent++; }
                    var latestScope = CaptureHistoricalOwnershipScope();
                    var newLogicalScope = historicalOwnershipLastScope is not { } last ||
                        !SameHistoricalLogicalScope(last, latestScope);
                    if (completedLocalChange || (!capacityRetry && feedback is null && newLogicalScope))
                    {
                        historicalOwnershipFeedbackBudget = 1;
                        historicalOwnershipFeedbackHeldScope = null;
                        ResetHistoricalNotificationRecoveryForGenuineIntent();
                    }
                    AdmitHistoricalOwnershipRefresh();
                    endIntentConsumed = completedLocalChange;
                })).ConfigureAwait(false);
                lastAdmission = submission.Admission;
                if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                {
                    RetainHistoricalIngressHold(
                        submission.Receipt is null && submission.Admission == StatusActorAdmission.Accepted
                            ? HistoricalIngressHoldKind.MissingReceipt : HistoricalIngressHoldKind.Admission,
                        submission.Admission, null, null, requestRevision, globalRevision);
                    SettleHistoricalMutationEndTickets(endTickets,
                        new(submission.Admission == StatusActorAdmission.Busy
                            ? HistoricalMutationReceiptKind.Busy : HistoricalMutationReceiptKind.Closed,
                            submission.Admission));
                    endTickets = [];
                    break;
                }
                var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
                if (outcome != StatusActorTurnOutcome.Completed || !claimed)
                {
                    RetainHistoricalIngressHold(!claimed && outcome == StatusActorTurnOutcome.Completed
                            ? HistoricalIngressHoldKind.OwnerClosed : HistoricalIngressHoldKind.ActorTurn,
                        submission.Admission, outcome, null, requestRevision, globalRevision);
                    SettleHistoricalMutationEndTickets(endTickets,
                        new(outcome == StatusActorTurnOutcome.HeldActorFault
                            ? HistoricalMutationReceiptKind.ActorFault : HistoricalMutationReceiptKind.Closed,
                            submission.Admission, outcome));
                    endTickets = [];
                    break;
                }
                SettleHistoricalMutationEndTickets(endTickets,
                    new(endIntentConsumed ? HistoricalMutationReceiptKind.Completed :
                        HistoricalMutationReceiptKind.NotificationHeld, submission.Admission, outcome));
                endTickets = [];
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RecordOriginalRulesEndFailure(endTickets, error);
            RetainHistoricalIngressHold(HistoricalIngressHoldKind.ActorFault,
                lastAdmission, null, error.GetType().Name, requestRevision, globalRevision);
            SettleHistoricalMutationEndTickets(endTickets,
                new(HistoricalMutationReceiptKind.ActorFault, lastAdmission, FaultType: error.GetType().Name));
        }
        catch (Exception error)
        {
            RecordOriginalRulesEndFailure(endTickets, error);
            throw;
        }
        finally
        {
            SettleOriginalRulesEndTicketsOnExceptionalExit(endTickets);
        }
    }

    private void AdmitHistoricalOwnershipRefresh()
    {
        if (!IsHistoricalOwnershipActor || disposed) return;
        var scope = CaptureHistoricalOwnershipScope();
        HistoricalOwnershipFlight? prior;
        HistoricalOwnershipFlight? admitted = null;
        TaskCompletionSource<bool>? cancelPrior;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed) return;
            // All Checking/result/stale callbacks from the same scope are
            // feedback, including later posted turns. They do not advance a
            // generation, notify again or consume another producer slot.
            if (historicalOwnershipLastScope is { } last && SameHistoricalLogicalScope(last, scope) &&
                historicalOwnershipPendingScope is null) return;
            historicalOwnershipLastScope = scope;
            historicalOwnershipPendingScope = null;
            historicalOwnershipReservedFeedbackScope = null;
            var generation = checked(++historicalMailOwnershipGeneration);
            prior = historicalOwnershipCurrent;
            historicalOwnershipCurrent = null;
            historicalMailOwnershipRefreshCts = null;
            cancelPrior = ReserveHistoricalCancellationUnderGate(prior);
            if (scope.Visible && historicalMailOwnershipMutationDepth == 0)
            {
                if (historicalOwnershipFlights.Count < HistoricalMaximumActiveProducers)
                {
                    var accounts = Accounts.Where(account => !account.IsUnified)
                        .Take(HistoricalMailOwnershipAccountViewLimit).ToArray();
                    if (scope.SelectedAccount is { IsUnified: false } selected &&
                        Accounts.Contains(selected) && !accounts.Contains(selected))
                        accounts[^1] = selected;
                    admitted = new HistoricalOwnershipFlight(generation, scope, accounts);
                    historicalOwnershipFlights.Add(admitted);
                    historicalOwnershipCurrent = admitted;
                    historicalMailOwnershipRefreshCts = admitted.Cancellation;
                }
                else historicalOwnershipPendingScope = scope;
            }
        }
        if (prior is not null && cancelPrior is not null)
            _ = CancelHistoricalOwnershipFlightAsync(prior, cancelPrior);
        if (admitted is not null)
        {
            // The actual body Task is retained before it can submit Checking.
            // Its retirement starts only after that Task has truly settled.
            lock (historicalOwnershipGate)
            {
                var flight = admitted;
                var producer = Task.Run(() => RunHistoricalOwnershipProducerAsync(flight));
                flight.Producer = producer;
                _ = producer.ContinueWith(task =>
                {
                    var error = task.IsFaulted ? task.Exception!.InnerException ?? task.Exception : null;
                    _ = RetireHistoricalOwnershipFlightAsync(flight, error);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            if (OwnsHistoricalOwnershipFlight(admitted))
            {
                Volatile.Write(ref historicalOwnershipIngressNeedsUserReview, 0);
                var notice = StoreHistoricalGlobalPresentation(scope, HistoricalGlobalNoticeKind.Pending,
                    "Local mail ownership check pending; no current clean result is established.",
                    globalUnassignedMailOwnershipObservation, stale: true, checking: false, admitted);
                if (notice is not null) _ = TryDeliverHistoricalGlobalNotice(notice);
            }
            return;
        }
        if (!scope.Visible) return;
        HoldHistoricalOwnershipPresentation(scope,
            historicalMailOwnershipMutationDepth > 0
                ? "Local mail ownership may have changed; a new check waits for the active local change."
                : "Local mail ownership check is held while earlier checks settle. No current clean result was established.");
    }

    private void HoldHistoricalOwnershipPresentation(HistoricalOwnershipScope scope, string reason,
        HistoricalOwnershipFlight? flight = null)
    {
        var notice = StoreHistoricalGlobalPresentation(scope, HistoricalGlobalNoticeKind.Held,
            reason, globalUnassignedMailOwnershipObservation, stale: true, checking: false, flight);
        if (notice is not null) _ = TryDeliverHistoricalGlobalNotice(notice);
    }

    private bool PublishHistoricalOwnershipChecking(HistoricalOwnershipFlight flight)
    {
        if (!OwnsHistoricalOwnershipFlight(flight)) return false;
        if (ReserveHistoricalNodeNotificationTurn(flight) is null) return false;
        flight.State = HistoricalOwnershipResultState.Checking;
        for (var index = 0; index < Accounts.Count; index++)
        {
            if (!OwnsHistoricalOwnershipFlight(flight)) return false;
            var account = Accounts[index];
            if (account.IsUnified) continue;
            var scanIndex = Array.IndexOf(flight.Accounts, account);
            var confirmed = account.TrySetOwnedLocalMailOwnership(null,
                skippedByViewLimit: scanIndex < 0, checking: scanIndex >= 0,
                () => OwnsHistoricalOwnershipFlight(flight), out var nodeIntent,
                out var notificationFaultType);
            if (notificationFaultType is not null)
                flight.CallbackFaultType ??= notificationFaultType;
            if (!confirmed) return false;
            if (scanIndex >= 0) flight.NodeIntents[scanIndex] = nodeIntent;
            if (!OwnsHistoricalOwnershipFlight(flight)) return false;
        }
        if (!OwnsHistoricalOwnershipFlight(flight) || !OwnsHistoricalNodeStates(flight)) return false;
        var notice = StoreHistoricalGlobalPresentation(flight.Scope, HistoricalGlobalNoticeKind.Checking,
            null, null, stale: false, checking: true, flight);
        return notice is not null && TryDeliverHistoricalGlobalNotice(notice) &&
            OwnsHistoricalOwnershipFlight(flight) && OwnsHistoricalNodeStates(flight);
    }

    private bool OwnsHistoricalNodeStates(HistoricalOwnershipFlight flight, int excludedNode = -1)
    {
        if (flight.GlobalPublished &&
            (!ReferenceEquals(globalUnassignedMailOwnershipObservation, flight.GlobalResult) ||
             globalUnassignedMailOwnershipIsStale || globalUnassignedMailOwnershipIsChecking)) return false;
        for (var index = 0; index < flight.Accounts.Length; index++)
            if (index != excludedNode && !flight.Accounts[index].OwnsLocalMailOwnershipPublication(
                    flight.NodeIntents[index], flight.Results[index],
                    skippedByViewLimit: false, checking: flight.Results[index] is null)) return false;
        return true;
    }

    private bool PublishHistoricalOwnershipResult(
        HistoricalOwnershipFlight flight, int index, HistoricalMailOwnershipObservation observation)
    {
        if (!OwnsHistoricalOwnershipFlight(flight) || !OwnsHistoricalNodeStates(flight)) return false;
        if (index < 0)
        {
            var notice = StoreHistoricalGlobalPresentation(flight.Scope, HistoricalGlobalNoticeKind.Snapshot,
                null, observation, stale: false, checking: false, flight);
            if (notice is null) return false;
            flight.GlobalPublished = true;
            if (!TryDeliverHistoricalGlobalNotice(notice)) return false;
        }
        else
        {
            var reservedNotice = ReserveHistoricalNodeNotificationTurn(flight);
            if (reservedNotice is null) return false;
            var confirmed = flight.Accounts[index].TrySetOwnedLocalMailOwnership(observation,
                skippedByViewLimit: false, checking: false,
                () => OwnsHistoricalOwnershipFlight(flight) &&
                    OwnsHistoricalNodeStates(flight, excludedNode: index), out var intent,
                out var notificationFaultType);
            if (notificationFaultType is not null)
                flight.CallbackFaultType ??= notificationFaultType;
            if (!confirmed) return false;
            flight.NodeIntents[index] = intent;
            flight.Results[index] = observation;
            if (!OwnsHistoricalOwnershipFlight(flight) || !OwnsHistoricalNodeStates(flight) ||
                !OwnsHistoricalGlobalNotice(reservedNotice)) return false;
            Volatile.Write(ref historicalOwnershipGlobalNotificationHeld, 0);
        }
        return OwnsHistoricalOwnershipFlight(flight) && OwnsHistoricalNodeStates(flight);
    }

    private async Task<bool> PublishHistoricalOwnershipOnActorAsync(
        HistoricalOwnershipFlight flight, Func<bool> publication)
    {
        var acquired = false;
        try
        {
            try
            {
                await historicalOwnershipPublicationSlot.WaitAsync(flight.Cancellation.Token)
                    .ConfigureAwait(false);
                acquired = true;
            }
            catch (OperationCanceledException) when (flight.Cancellation.IsCancellationRequested)
            {
                flight.State = HistoricalOwnershipResultState.Superseded;
                return false;
            }
            var claimed = false;
            var published = false;
            var submission = historicalOwnershipPublication!.TrySubmit(() =>
            {
                if (!OwnsHistoricalOwnershipFlight(flight)) return;
                claimed = true;
                var priorFeedback = historicalOwnershipFeedback.Value;
                historicalOwnershipFeedback.Value = flight.Scope;
                try { published = publication(); }
                finally
                {
                    if (!published) HoldHistoricalGlobalNoticeForInterruptedFlight(flight);
                    historicalOwnershipFeedback.Value = priorFeedback;
                }
            }, flight.Cancellation.Token);
            flight.LastActorAdmission = submission.Admission;
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            {
                flight.State = submission.Admission == StatusActorAdmission.Closed
                    ? HistoricalOwnershipResultState.Closed : HistoricalOwnershipResultState.PublicationHeld;
                return false;
            }
            try
            {
                // No cancellation-shortened wait after accepted admission.
                // The actual receipt settles before this producer can retire.
                var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
                flight.LastActorOutcome = outcome;
                if (outcome == StatusActorTurnOutcome.Completed && claimed && published) return true;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                flight.CallbackFaultType ??= error.GetType().Name;
                System.Diagnostics.Debug.WriteLine($"Historical ownership publication held: {error.GetType().Name}");
            }
            flight.State = HistoricalOwnershipResultState.PublicationHeld;
            return false;
        }
        finally { if (acquired) historicalOwnershipPublicationSlot.Release(); }
    }

    private async Task RunHistoricalOwnershipProducerAsync(HistoricalOwnershipFlight flight)
    {
        Exception? producerError = null;
        try
        {
            if (!await PublishHistoricalOwnershipOnActorAsync(flight,
                    () => PublishHistoricalOwnershipChecking(flight)).ConfigureAwait(false)) return;
            for (var index = -1; index < flight.Accounts.Length; index++)
            {
                if (flight.Cancellation.IsCancellationRequested) return;
                var accountId = index < 0 ? HistoricalGlobalScope : flight.Accounts[index].Id;
                HistoricalMailOwnershipObservation frozen;
                try
                {
                    var observed = historicalMailOwnershipObserver is null ? null :
                        await historicalMailOwnershipObserver.ObserveHistoricalMailOwnershipAsync(
                            accountId, null, flight.Cancellation.Token).ConfigureAwait(false);
                    frozen = FreezeHistoricalOwnershipObservation(accountId, observed);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    frozen = UnavailableHistoricalMailOwnership(accountId);
                }
                // Keep immutable producer results before actor admission, even
                // when Busy/closed/superseded means no UI publication follows.
                if (index < 0) flight.GlobalResult = frozen;
                else flight.ObservedResults[index] = frozen;
                var resultIndex = index;
                if (!await PublishHistoricalOwnershipOnActorAsync(flight,
                        () => PublishHistoricalOwnershipResult(flight, resultIndex, frozen))
                        .ConfigureAwait(false)) return;
            }
            var all = flight.Results.Append(flight.GlobalResult);
            flight.State = all.Any(value => value is null ||
                    value.Status is HistoricalMailOwnershipStatus.Unavailable or HistoricalMailOwnershipStatus.UnsupportedHistory)
                ? HistoricalOwnershipResultState.Unavailable
                : all.Any(value => value!.Status == HistoricalMailOwnershipStatus.Partial)
                    ? HistoricalOwnershipResultState.Partial : HistoricalOwnershipResultState.Complete;
        }
        catch (Exception error)
        {
            producerError = error;
            flight.State = HistoricalOwnershipResultState.PublicationHeld;
        }
        finally
        {
            // A result callback may have stored a clean value before failing.
            // Retain stale truth if this exact owner still controls that scope.
            if (flight.State is HistoricalOwnershipResultState.Checking or HistoricalOwnershipResultState.PublicationHeld)
            {
                try
                {
                    await PublishHistoricalOwnershipOnActorAsync(flight, () =>
                    {
                        if (!OwnsHistoricalOwnershipFlight(flight)) return false;
                        HoldHistoricalOwnershipPresentation(flight.Scope,
                            "Local mail ownership publication was interrupted. No current clean result was established; select this account again, or leave and reopen this settings view, to retry.", flight);
                        return false;
                    }).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException) { producerError ??= error; }
            }
            lock (historicalOwnershipGate)
            {
                flight.BodyFinished = true;
                if (ReferenceEquals(historicalOwnershipCurrent, flight)) historicalOwnershipCurrent = null;
                if (ReferenceEquals(historicalMailOwnershipRefreshCts, flight.Cancellation))
                    historicalMailOwnershipRefreshCts = null;
            }
        }
        if (producerError is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(producerError).Throw();
    }

    private static HistoricalMailOwnershipObservation FreezeHistoricalOwnershipObservation(
        string accountId, HistoricalMailOwnershipObservation? result)
    {
        if (result is null || !string.Equals(result.AccountId, accountId, StringComparison.Ordinal) ||
            !Enum.IsDefined(result.Status) || result.Facts is null ||
            result.Facts.Count > HistoricalMaximumFacts ||
            !HistoricalCountIsValid(result.FolderLinkCount) ||
            !HistoricalCountIsValid(result.LabelLinkCount) ||
            !HistoricalCountIsValid(result.UnassignedLinkCount))
            return UnavailableHistoricalMailOwnership(accountId);
        var facts = result.Facts.Take(HistoricalMaximumFacts + 1).ToArray();
        if (facts.Length > HistoricalMaximumFacts || facts.Any(fact => fact is null ||
            !HistoricalIdentityIsFinite(fact.MessageId) || !HistoricalIdentityIsFinite(fact.FolderId) ||
            !HistoricalIdentityIsFinite(fact.LabelId) || !HistoricalIdentityIsFinite(fact.MessageAccountId) ||
            !HistoricalIdentityIsFinite(fact.ContainerAccountId)))
            return UnavailableHistoricalMailOwnership(accountId);
        return result with
        {
            Facts = Array.AsReadOnly(facts),
            Status = result.Status == HistoricalMailOwnershipStatus.Complete && result.HasMore
                ? HistoricalMailOwnershipStatus.Partial : result.Status
        };
    }

    private static bool HistoricalCountIsValid(int? count) => count is null or >= 0 and <= 65;
    private static bool HistoricalIdentityIsFinite(string? identity) => identity is null ||
        (identity.Length <= 256 && Encoding.UTF8.GetByteCount(identity) <= 256);

    private static TaskCompletionSource<bool>? ReserveHistoricalCancellationUnderGate(
        HistoricalOwnershipFlight? flight)
    {
        if (flight is null || flight.BodyFinished || flight.CancellationSettlement is not null) return null;
        return flight.CancellationSettlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task CancelHistoricalOwnershipFlightAsync(
        HistoricalOwnershipFlight flight, TaskCompletionSource<bool> settlement)
    {
        try
        {
            await flight.Cancellation.CancelAsync().ConfigureAwait(false);
            settlement.TrySetResult(true);
        }
        catch (Exception error)
        {
            settlement.TrySetException(error);
            _ = settlement.Task.Exception;
        }
    }

    private async Task RetireHistoricalOwnershipFlightAsync(HistoricalOwnershipFlight flight, Exception? error)
    {
        Task cancellation;
        lock (historicalOwnershipGate)
            cancellation = flight.CancellationSettlement?.Task ?? Task.CompletedTask;
        try { await cancellation.ConfigureAwait(false); }
        catch (Exception fault) { error = error is null ? fault : new AggregateException(error, fault); }
        try { flight.Cancellation.Dispose(); }
        catch (Exception fault) { error = error is null ? fault : new AggregateException(error, fault); }
        var retryPending = false;
        lock (historicalOwnershipGate)
        {
            historicalOwnershipFlights.Remove(flight);
            retryPending = !historicalOwnershipClosed && historicalOwnershipPendingScope is not null;
            if (error is null) flight.Retirement.TrySetResult(true);
            else
            {
                flight.Retirement.TrySetException(error);
                _ = flight.Retirement.Task.Exception;
            }
            CompleteHistoricalOwnershipDrainUnderGate();
        }
        if (retryPending) RequestHistoricalOwnershipIngress(capacityRetry: true);
    }

    private void CompleteHistoricalOwnershipDrainUnderGate()
    {
        if (historicalOwnershipClosed && historicalOwnershipFlights.Count == 0 &&
            historicalMutationFlights.Count == 0 &&
            !historicalOwnershipIngressWorker && !localMailOutcomeWorker)
            historicalOwnershipDrain.TrySetResult(true);
    }

    private Task CloseHistoricalMailOwnershipOwner()
    {
        List<(HistoricalOwnershipFlight Flight, TaskCompletionSource<bool> Settlement)> cancellations = [];
        Task close;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClose is not null) return historicalOwnershipClose;
            historicalOwnershipClosed = true;
            historicalOwnershipCurrent = null;
            historicalMailOwnershipRefreshCts = null;
            historicalOwnershipPendingScope = null;
            historicalOwnershipLastScope = null;
            historicalOwnershipReservedFeedbackScope = null;
            historicalOwnershipFeedbackHeldScope = null;
            historicalOwnershipPendingIngress = false;
            historicalOwnershipPendingGlobalNotice = null;
            historicalOwnershipCurrentGlobalNotice = null;
            SettleHistoricalMutationEndTickets(historicalMutationEndTickets.Values,
                new(HistoricalMutationReceiptKind.Closed));
            historicalMutationEndTickets.Clear();
            // Captured End tickets are retained on their exact flight even if
            // the ingress worker has already removed its pending dictionary.
            foreach (var mutation in historicalMutationFlights)
                if (mutation.EndRequested) mutation.End.TrySetResult(new(HistoricalMutationReceiptKind.Closed));
            foreach (var flight in historicalOwnershipFlights)
                if (ReserveHistoricalCancellationUnderGate(flight) is { } settlement)
                    cancellations.Add((flight, settlement));
            CompleteHistoricalOwnershipDrainUnderGate();
            historicalOwnershipClose = Task.WhenAll(
                historicalOwnershipIngress?.CloseAdmission() ?? Task.CompletedTask,
                historicalOwnershipPublication?.CloseAdmission() ?? Task.CompletedTask,
                historicalMutationControl?.CloseAdmission() ?? Task.CompletedTask,
                localMailOutcomePublication?.CloseAdmission() ?? Task.CompletedTask,
                localMailOutcomeWorkerTask ?? Task.CompletedTask,
                Task.WhenAll(historicalMutationFlights.Select(mutation => mutation.Retirement.Task)),
                historicalOwnershipDrain.Task,
                historicalOwnershipIngressTask ?? Task.CompletedTask,
                Task.WhenAll(historicalOwnershipFlights.Select(flight => flight.Retirement.Task)));
            close = historicalOwnershipClose;
        }
        foreach (var (flight, settlement) in cancellations)
            _ = CancelHistoricalOwnershipFlightAsync(flight, settlement);
        return close;
    }
}
