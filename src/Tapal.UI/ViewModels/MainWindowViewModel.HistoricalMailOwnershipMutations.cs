using System.Runtime.ExceptionServices;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int HistoricalMaximumRetainedMutations = 4;
    private const int HistoricalMaximumMutationEffects = 64;
    private readonly HashSet<HistoricalMutationFlight> historicalMutationFlights = [];
    private readonly Dictionary<long, HistoricalMutationFlight> historicalMutationEndTickets = [];
    private readonly Dictionary<long, HistoricalMutationFlight> historicalMutationInterruptedResults = [];
    private ActorResultPublicationHandoff? historicalMutationControl;
    private long historicalMutationNextId;
    private long historicalMutationAnnouncementRevision;

    private enum HistoricalMutationReceiptKind
    {
        Completed, NonvisualLegacy, Busy, Closed, Superseded, NotificationHeld,
        CancellationFault, CapacityHeld, OriginalOutcomeHeld, ActorFault
    }

    private sealed record HistoricalMutationReceipt(
        HistoricalMutationReceiptKind Kind, StatusActorAdmission? Admission = null,
        StatusActorTurnOutcome? Outcome = null, string? FaultType = null);

    private sealed class HistoricalMutationNotInvokedException(HistoricalMutationReceipt receipt)
        : InvalidOperationException($"Local mail mutation was not invoked ({receipt.Kind}).")
    {
        internal HistoricalMutationReceipt Receipt { get; } = receipt;
    }

    private enum HistoricalMutationEffectState { Reserved, NotInvoked, Invoked, Acknowledged, Unconfirmed }

    private sealed record HistoricalMutationEffectSource(
        string Kind, string AccountId, string? MessageId, string Subject,
        string? OperationId = null, string? RecoveryId = null,
        RuleApplyMessagePlan? RulePlan = null, string? AccountLabel = null);

    private sealed class HistoricalMutationEffect(int ordinal, HistoricalMutationEffectSource? source)
    {
        internal int Ordinal { get; } = ordinal;
        internal HistoricalMutationEffectSource? Source { get; } = source;
        internal DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
        internal DateTimeOffset? ObservedAt { get; set; }
        internal bool Kept { get; set; }
        internal HashSet<int> PublishedRuleUndoReceipts { get; } = [];
        internal TaskCompletionSource<bool> Start { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Producer { get; set; }
        internal Task? ServiceTask { get; set; }
        internal HistoricalMutationEffectState State { get; set; }
        internal object? OwnedResult { get; set; }
        internal string? FaultType { get; set; }
        internal HistoricalMutationReceipt? Admission { get; set; }
    }

    private sealed class HistoricalMutationFlight(MainWindowViewModel owner, long id)
    {
        internal long Id { get; } = id;
        internal TaskCompletionSource<bool> Start { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Retirement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<HistoricalMutationReceipt> End { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Producer { get; set; }
        internal Task? Body { get; set; }
        internal bool Active { get; set; } = true;
        internal bool BodyStarted { get; set; }
        internal bool EndRequested { get; set; }
        internal bool Interrupted { get; set; }
        internal bool LegacyNonvisual { get; } = owner.historicalMutationControl is null;
        internal HistoricalMutationReceipt? Entry { get; set; }
        internal HistoricalMutationReceipt? Close { get; set; }
        internal OriginalMailRulesCloseFlight? OriginalRulesClose { get; set; }
        internal HistoricalOwnershipScope? EntryScope { get; set; }
        internal long EntryGeneration { get; set; }
        internal long EntryAnnouncement { get; set; }
        internal string? BodyFaultType { get; set; }
        internal List<HistoricalMutationEffect> Effects { get; } = [];

        internal Task<T> InvokeAsync<T>(Func<Task<T>> effect, Func<T, T>? freeze = null,
            HistoricalMutationEffectSource? source = null) =>
            owner.RunHistoricalMutationEffectAsync(this, effect, freeze, source);

        internal void RecordRuleUndoPublished(RuleApplyResult original, RuleApplyActionReceipt receipt)
        {
            lock (owner.historicalOwnershipGate)
            {
                var effect = Effects.SingleOrDefault(item => ReferenceEquals(item.OwnedResult, original));
                if (effect is null) return;
                for (var index = 0; index < original.Receipts.Count; index++)
                    if (ReferenceEquals(original.Receipts[index], receipt))
                    {
                        effect.PublishedRuleUndoReceipts.Add(index);
                        return;
                    }
            }
        }
    }

    // This private count is derived from exact leases. Closing A never removes B.
    private int historicalMailOwnershipMutationDepth
    {
        get
        {
            lock (historicalOwnershipGate)
                return historicalMutationFlights.Count(flight => flight.Active);
        }
    }

    private Task RunHistoricalMailOwnershipMutationAsync(Func<HistoricalMutationFlight, Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        HistoricalMutationFlight flight;
        Task producer;
        lock (historicalOwnershipGate)
        {
            if (historicalOwnershipClosed || disposed)
                return Task.FromException(new HistoricalMutationNotInvokedException(
                    new(HistoricalMutationReceiptKind.Closed)));
            if (historicalMutationFlights.Count + historicalMutationInterruptedResults.Count >=
                HistoricalMaximumRetainedMutations)
                return Task.FromException(new HistoricalMutationNotInvokedException(
                    new(HistoricalMutationReceiptKind.CapacityHeld)));
            flight = new HistoricalMutationFlight(this, checked(++historicalMutationNextId));
            historicalMutationFlights.Add(flight);
            // The first await cannot run a callback. Retain the actual whole
            // producer before releasing its start, including issuer acquisition,
            // command, cleanup and the joined End in its finally.
            producer = RunHistoricalMutationProducerAsync(flight, body);
            flight.Producer = producer;
            _ = producer.ContinueWith(task => RetireHistoricalMutationProducer(flight, task),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        flight.Start.TrySetResult(true);
        return producer;
    }

    private async Task RunHistoricalMutationProducerAsync(
        HistoricalMutationFlight flight, Func<HistoricalMutationFlight, Task> body)
    {
        // Preserve the original caller context for the separately qualified
        // unbound compatibility route. A verified route starts its body on its
        // real actor below; it never downgrades Busy/Closed to unbound execution.
        await flight.Start.Task;
        Exception? firstError = null;
        try
        {
            if (flight.LegacyNonvisual)
            {
                lock (historicalOwnershipGate)
                {
                    RequireHistoricalMutationOpenUnderGate(flight);
                    flight.Entry = new(HistoricalMutationReceiptKind.NonvisualLegacy);
                    flight.BodyStarted = true;
                }
                flight.Body = body(flight);
            }
            else
            {
                await PrepareHistoricalMutationEntryAsync(flight).ConfigureAwait(false);
                Task? actualBody = null;
                Exception? bodyStartError = null;
                var entry = await SubmitHistoricalMutationControlAsync(() =>
                {
                    var proof = PublishHistoricalMutationStale(flight,
                        flight.EntryScope!, flight.EntryGeneration, flight.EntryAnnouncement);
                    flight.Entry = proof;
                    if (proof.Kind != HistoricalMutationReceiptKind.Completed) return;
                    lock (historicalOwnershipGate)
                    {
                        if (!HistoricalMutationIsOpenUnderGate(flight))
                        {
                            flight.Entry = new(HistoricalMutationReceiptKind.Closed);
                            return;
                        }
                        flight.BodyStarted = true;
                    }
                    try { actualBody = body(flight); flight.Body = actualBody; }
                    catch (Exception error) { bodyStartError = error; }
                }).ConfigureAwait(false);
                if (bodyStartError is not null) ExceptionDispatchInfo.Capture(bodyStartError).Throw();
                if (actualBody is null)
                    throw new HistoricalMutationNotInvokedException(
                        entry.Kind == HistoricalMutationReceiptKind.Completed
                            ? flight.Entry ?? new(HistoricalMutationReceiptKind.Superseded) : entry);
            }
            await flight.Body!.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            firstError = error;
            flight.Interrupted = true;
            flight.BodyFaultType = error.GetType().Name;
        }
        finally
        {
            // The body normally awaits every effect. Still join each actual
            // reserved task if a later private caller forgets an await or its
            // own callback fails; an End promise cannot stand in for it.
            Task[] effects;
            lock (historicalOwnershipGate)
                effects = flight.Effects.Where(effect => effect.Producer is not null)
                    .Select(effect => effect.Producer!).ToArray();
            try { await Task.WhenAll(effects).ConfigureAwait(false); }
            catch (Exception error)
            {
                flight.Interrupted = true;
                flight.BodyFaultType ??= error.GetType().Name;
                // The body may have deliberately handled this exact effect
                // fault (for example its Rules Unconfirmed path). Observe and
                // retain it; do not throw it again as a new cleanup failure.
            }
            try
            {
                flight.Close = await RequestHistoricalMutationEnd(flight).ConfigureAwait(false);
                if (flight.Close.Kind is not (HistoricalMutationReceiptKind.Completed or
                    HistoricalMutationReceiptKind.NonvisualLegacy)) flight.Interrupted = true;
            }
            catch (Exception error)
            {
                flight.Interrupted = true;
                flight.BodyFaultType ??= error.GetType().Name;
                firstError ??= error;
            }
        }
        if (firstError is not null) ExceptionDispatchInfo.Capture(firstError).Throw();
    }

    private async Task PrepareHistoricalMutationEntryAsync(HistoricalMutationFlight flight)
    {
        HistoricalOwnershipFlight? prior = null;
        TaskCompletionSource<bool>? cancellation = null;
        Task cancellationJoin = Task.CompletedTask;
        var receipt = await SubmitHistoricalMutationControlAsync(() =>
        {
            lock (historicalOwnershipGate)
            {
                if (!HistoricalMutationIsOpenUnderGate(flight))
                {
                    flight.Entry = new(HistoricalMutationReceiptKind.Closed);
                    return;
                }
                flight.EntryScope = CaptureHistoricalOwnershipScope();
                flight.EntryGeneration = checked(++historicalMailOwnershipGeneration);
                flight.EntryAnnouncement = checked(++historicalMutationAnnouncementRevision);
                prior = historicalOwnershipCurrent;
                historicalOwnershipCurrent = null;
                historicalMailOwnershipRefreshCts = null;
                historicalOwnershipLastScope = null;
                historicalOwnershipPendingScope = null;
                cancellation = ReserveHistoricalCancellationUnderGate(prior);
                cancellationJoin = prior?.CancellationSettlement?.Task ?? Task.CompletedTask;
            }
        }).ConfigureAwait(false);
        if (receipt.Kind != HistoricalMutationReceiptKind.Completed || flight.EntryScope is null)
            throw new HistoricalMutationNotInvokedException(flight.Entry ?? receipt);
        // Detachment and callback settlement were reserved before CancelAsync.
        // The actor is free while real cancellation callbacks finish.
        if (prior is not null && cancellation is not null)
            await CancelHistoricalOwnershipFlightAsync(prior, cancellation).ConfigureAwait(false);
        try { await cancellationJoin.ConfigureAwait(false); }
        catch (Exception error)
        {
            flight.Entry = new(HistoricalMutationReceiptKind.CancellationFault,
                FaultType: error.GetType().Name);
            throw new HistoricalMutationNotInvokedException(flight.Entry);
        }
    }

    private HistoricalMutationReceipt PublishHistoricalMutationStale(
        HistoricalMutationFlight flight, HistoricalOwnershipScope scope, long generation, long announcement)
    {
        bool Owns()
        {
            lock (historicalOwnershipGate)
                return HistoricalMutationIsOpenUnderGate(flight) &&
                    generation == historicalMailOwnershipGeneration &&
                    announcement == historicalMutationAnnouncementRevision &&
                    MatchesHistoricalOwnershipScope(scope);
        }
        if (!Owns()) return new(HistoricalMutationReceiptKind.Superseded);
        var priorFeedback = historicalOwnershipFeedback.Value;
        historicalOwnershipFeedback.Value = scope;
        try
        {
            var accounts = Accounts.Where(account => !account.IsUnified).ToArray();
            var stale = new (AccountNodeViewModel Node, long Intent)[accounts.Length];
            // Reserve real joined notification debt before any observable node
            // or global callback. This notice has no second node fanout, so it
            // cannot erase the exact tokens used by this mutation proof.
            var notice = StoreHistoricalGlobalPresentation(scope,
                HistoricalGlobalNoticeKind.MutationHeld,
                "Local mail ownership requires a new check after this change. No current clean snapshot was established.",
                globalUnassignedMailOwnershipObservation, stale: true, checking: false);
            if (notice is null || !TryDeliverHistoricalGlobalNotice(notice) || !Owns())
                return new(HistoricalMutationReceiptKind.NotificationHeld, FaultType: notice?.FaultType);
            for (var index = 0; index < accounts.Length; index++)
            {
                if (!Owns() || !OwnsHistoricalGlobalNotice(notice))
                    return new(HistoricalMutationReceiptKind.Superseded);
                var account = accounts[index];
                var delivered = account.TryMarkOwnedLocalMailOwnershipStale(
                    () => Owns() && OwnsHistoricalGlobalNotice(notice), out var intent, out var fault);
                stale[index] = (account, intent);
                if (!delivered || !Owns() || !account.OwnsConfirmedLocalMailOwnershipMutationStale(intent))
                {
                    notice.FaultType ??= fault;
                    HoldLatestHistoricalGlobalNoticeAfterInterruption(notice);
                    return new(fault is null ? HistoricalMutationReceiptKind.Superseded :
                        HistoricalMutationReceiptKind.NotificationHeld, FaultType: fault);
                }
            }
            if (!Owns() || !OwnsHistoricalGlobalNotice(notice) ||
                stale.Any(item => !item.Node.OwnsConfirmedLocalMailOwnershipMutationStale(item.Intent)))
                return new(HistoricalMutationReceiptKind.Superseded);
            return new(HistoricalMutationReceiptKind.Completed);
        }
        finally { historicalOwnershipFeedback.Value = priorFeedback; }
    }

    private Task<T> RunHistoricalMutationEffectAsync<T>(
        HistoricalMutationFlight flight, Func<Task<T>> effect, Func<T, T>? freeze,
        HistoricalMutationEffectSource? source)
    {
        ArgumentNullException.ThrowIfNull(effect);
        HistoricalMutationEffect owned;
        Task<T> producer;
        lock (historicalOwnershipGate)
        {
            RequireHistoricalMutationOpenUnderGate(flight);
            if (flight.Effects.Count >= HistoricalMaximumMutationEffects ||
                flight.Effects.Any(item => item.Producer is { IsCompleted: false }))
                return Task.FromException<T>(new HistoricalMutationNotInvokedException(
                    new(HistoricalMutationReceiptKind.CapacityHeld)));
            if (source is { Kind: "Rules" } && HasUnresolvedOriginalRuleSourceUnderGate(source))
                return Task.FromException<T>(new HistoricalMutationNotInvokedException(
                    new(HistoricalMutationReceiptKind.OriginalOutcomeHeld)));
            owned = new HistoricalMutationEffect(flight.Effects.Count + 1, source);
            flight.Effects.Add(owned);
            producer = RunHistoricalMutationEffectProducerAsync(flight, owned, effect, freeze);
            owned.Producer = producer;
        }
        owned.Start.TrySetResult(true);
        return producer;
    }

    private async Task<T> RunHistoricalMutationEffectProducerAsync<T>(
        HistoricalMutationFlight flight, HistoricalMutationEffect owned,
        Func<Task<T>> effect, Func<T, T>? freeze)
    {
        await owned.Start.Task;
        Task<T>? service = null;
        Exception? invocationError = null;
        void Invoke()
        {
            lock (historicalOwnershipGate)
            {
                if (!HistoricalMutationIsOpenUnderGate(flight))
                {
                    owned.Admission = new(HistoricalMutationReceiptKind.Closed);
                    return;
                }
                if (owned.Source is { Kind: "Rules" } source && HasUnresolvedOriginalRuleSourceUnderGate(source))
                {
                    owned.Admission = new(HistoricalMutationReceiptKind.OriginalOutcomeHeld);
                    return;
                }
                owned.State = HistoricalMutationEffectState.Invoked;
            }
            // The exact original delegate is called once, outside the gate.
            // Close after this claim joins its real producer, even if the call
            // has not yet returned its first Task. It is no longer NotInvoked.
            try { service = effect(); owned.ServiceTask = service; }
            catch (Exception error) { invocationError = error; }
        }
        try
        {
            if (flight.LegacyNonvisual)
            {
                owned.Admission = new(HistoricalMutationReceiptKind.NonvisualLegacy);
                Invoke();
            }
            else
            {
                var turn = await SubmitHistoricalMutationControlAsync(() =>
                {
                    HistoricalOwnershipScope scope;
                    long generation;
                    long announcement;
                    lock (historicalOwnershipGate)
                    {
                        if (!HistoricalMutationIsOpenUnderGate(flight))
                        {
                            owned.Admission = new(HistoricalMutationReceiptKind.Closed);
                            return;
                        }
                        scope = CaptureHistoricalOwnershipScope();
                        generation = checked(++historicalMailOwnershipGeneration);
                        announcement = checked(++historicalMutationAnnouncementRevision);
                    }
                    owned.Admission = PublishHistoricalMutationStale(flight, scope, generation, announcement);
                    if (owned.Admission.Kind == HistoricalMutationReceiptKind.Completed) Invoke();
                }).ConfigureAwait(false);
                // A receipt failure after invocation cannot erase the actual
                // command task or its eventual acknowledged result.
                if (owned.State != HistoricalMutationEffectState.Invoked &&
                    turn.Kind != HistoricalMutationReceiptKind.Completed) owned.Admission = turn;
            }
            if (owned.State != HistoricalMutationEffectState.Invoked)
            {
                owned.State = HistoricalMutationEffectState.NotInvoked;
                throw new HistoricalMutationNotInvokedException(owned.Admission ??
                    new(HistoricalMutationReceiptKind.Superseded));
            }
            if (invocationError is not null) ExceptionDispatchInfo.Capture(invocationError).Throw();
            var result = await service!.ConfigureAwait(false);
            var retained = freeze is null ? result : freeze(result);
            lock (historicalOwnershipGate)
            {
                owned.OwnedResult = retained;
                owned.State = HistoricalMutationEffectState.Acknowledged;
                owned.ObservedAt = DateTimeOffset.UtcNow;
            }
            return retained;
        }
        catch (Exception error)
        {
            lock (historicalOwnershipGate)
            {
                owned.FaultType = error.GetType().Name;
                owned.ObservedAt = DateTimeOffset.UtcNow;
                if (owned.State == HistoricalMutationEffectState.Invoked)
                {
                    owned.State = HistoricalMutationEffectState.Unconfirmed;
                    flight.Interrupted = true;
                }
            }
            throw;
        }
    }

    private async Task<HistoricalMutationReceipt> SubmitHistoricalMutationControlAsync(Action action)
    {
        StatusActorSubmission submission;
        try { submission = historicalMutationControl!.TrySubmit(action); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(HistoricalMutationReceiptKind.ActorFault, FaultType: error.GetType().Name);
        }
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            return new(submission.Admission == StatusActorAdmission.Busy
                ? HistoricalMutationReceiptKind.Busy : HistoricalMutationReceiptKind.Closed,
                submission.Admission, FaultType: submission.Receipt is null &&
                    submission.Admission == StatusActorAdmission.Accepted ? "MissingReceipt" : null);
        var outcome = await submission.Receipt.Settlement.ConfigureAwait(false);
        return new(outcome == StatusActorTurnOutcome.Completed ? HistoricalMutationReceiptKind.Completed :
            outcome == StatusActorTurnOutcome.HeldActorFault ? HistoricalMutationReceiptKind.ActorFault :
            HistoricalMutationReceiptKind.Closed, submission.Admission, outcome);
    }

    private bool HistoricalMutationIsOpenUnderGate(HistoricalMutationFlight flight) =>
        !historicalOwnershipClosed && !disposed && flight.Active &&
        flight.OriginalRulesClose is null && historicalMutationFlights.Contains(flight);

    private void RequireHistoricalMutationOpenUnderGate(HistoricalMutationFlight flight)
    {
        if (!HistoricalMutationIsOpenUnderGate(flight))
            throw new HistoricalMutationNotInvokedException(new(HistoricalMutationReceiptKind.Closed));
    }

    private Task<HistoricalMutationReceipt> RequestHistoricalMutationEnd(HistoricalMutationFlight flight)
    {
        lock (historicalOwnershipGate)
        {
            if (flight.EndRequested) return flight.End.Task;
            flight.EndRequested = true;
            flight.Active = false;
            if (historicalOwnershipClosed || disposed)
                flight.End.TrySetResult(new(HistoricalMutationReceiptKind.Closed));
            else if (flight.LegacyNonvisual)
                flight.End.TrySetResult(new(HistoricalMutationReceiptKind.NonvisualLegacy));
            else
            {
                historicalMutationEndTickets[flight.Id] = flight;
                historicalOwnershipPendingIngress = true;
                historicalOwnershipPendingDataChanged = true;
                historicalOwnershipPendingLocalChange = true;
                checked { historicalOwnershipIngressRequestRevision++; }
                if (!historicalOwnershipIngressWorker) StartHistoricalOwnershipIngressWorkerUnderGate();
            }
            return flight.End.Task;
        }
    }

    private HistoricalMutationFlight[] TakeHistoricalMutationEndTicketsUnderGate()
    {
        var tickets = historicalMutationEndTickets.Values.ToArray();
        historicalMutationEndTickets.Clear();
        foreach (var ticket in tickets)
            if (ticket.OriginalRulesClose is { } close) close.EndProducer = historicalOwnershipIngressTask;
        return tickets;
    }

    private static void SettleHistoricalMutationEndTickets(
        IEnumerable<HistoricalMutationFlight> tickets, HistoricalMutationReceipt receipt)
    {
        foreach (var flight in tickets) flight.End.TrySetResult(receipt);
    }

    private void RetireHistoricalMutationProducer(HistoricalMutationFlight flight, Task producer)
    {
        if (producer.IsFaulted) _ = producer.Exception;
        lock (historicalOwnershipGate)
        {
            historicalMutationFlights.Remove(flight);
            if (flight.Interrupted && flight.Effects.Any(effect =>
                effect.State is HistoricalMutationEffectState.Acknowledged or
                    HistoricalMutationEffectState.Unconfirmed or HistoricalMutationEffectState.NotInvoked))
            {
                historicalMutationInterruptedResults[flight.Id] = flight;
                AdvanceLocalMailOutcomeRevisionUnderGate();
            }
            flight.Retirement.TrySetResult(true);
            CompleteHistoricalOwnershipDrainUnderGate();
        }
    }
}
