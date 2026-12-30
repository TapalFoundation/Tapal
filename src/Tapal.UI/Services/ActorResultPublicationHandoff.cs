using Avalonia.Threading;

namespace Tapal.App.Services;

/// <summary>
/// A one-pending-turn, receipt-bearing handoff for an already-completed result.
/// This owns no registry/query operation and does not infer whether an operation
/// committed or whether owner checks allowed publication. The view-model owner
/// must close and join it before releasing state captured by an accepted turn.
/// </summary>
internal sealed class ActorResultPublicationHandoff
{
    private sealed class Turn(long id, Action action)
    {
        internal long Id { get; } = id;
        internal Action Action { get; } = action;
        internal TaskCompletionSource<StatusActorTurnOutcome> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Settled { get; set; }
    }

    private readonly object gate = new();
    private readonly Dispatcher? liveDispatcher;
    private readonly StatusPresentationHeadlessActor? headlessHost;
    private readonly TaskCompletionSource<bool> completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Turn? pending;
    private long nextId;
    private int active;
    private bool closed;

    private ActorResultPublicationHandoff(Dispatcher liveDispatcher)
    {
        this.liveDispatcher = liveDispatcher;
        liveDispatcher.ShutdownStarted += OnLiveDispatcherShutdownStarted;
        try
        {
            // A public operation receipt also detects an already-finished
            // dispatcher shutdown whose lifecycle event this late factory
            // could not observe. It carries no VM/result state.
            var probe = liveDispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background);
            _ = probe.GetTask().ContinueWith(
                task =>
                {
                    if (task.IsFaulted) _ = task.Exception;
                    if (!task.IsCompletedSuccessfully) _ = CloseAdmission();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch
        {
            _ = CloseAdmission();
        }
    }

    private ActorResultPublicationHandoff(StatusPresentationHeadlessActor headlessHost) =>
        this.headlessHost = headlessHost;

    internal static ActorResultPublicationHandoff ForCurrentLiveActor(
        StatusPresentationActorBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.IsHeadless || !binding.IsCurrentActor || !Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Create a live result handoff on its bound UI actor.");
        return new ActorResultPublicationHandoff(Dispatcher.UIThread);
    }

    internal static ActorResultPublicationHandoff ForHeadlessHost(
        StatusPresentationHeadlessActor host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new ActorResultPublicationHandoff(host);
    }

    /// <summary>
    /// Cancellation is checked only before admission. Accepted work has a
    /// receipt that must settle even if its caller stops waiting. The action
    /// must be synchronous and must not start untracked async publication;
    /// Completed means it returned, not that a registry operation committed or
    /// owner checks allowed publication. A full pending slot returns Busy
    /// immediately; an actor-inline turn never waits for it.
    /// A claimed action may begin after CloseAdmission returns, so its owner
    /// must still check its own disposed/generation gate inside the action.
    /// </summary>
    internal StatusActorSubmission TrySubmit(
        Action action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        Turn turn;
        bool actorInline;
        lock (gate)
        {
            if (closed) return new(StatusActorAdmission.Closed, null);
            if (cancellationToken.IsCancellationRequested)
                return new(StatusActorAdmission.CanceledBeforeAdmission, null);
            actorInline = IsCurrentActor;
            if (!actorInline && pending is not null)
                return new(StatusActorAdmission.Busy, null);

            turn = new Turn(checked(++nextId), action);
            active++;
            if (!actorInline) pending = turn;
        }

        var accepted = new StatusActorSubmission(StatusActorAdmission.Accepted,
            new StatusActorTurnReceipt(turn.Id, turn.Settlement.Task));
        if (liveDispatcher is not null)
        {
            if (actorInline)
            {
                Execute(turn);
            }
            else
            {
                QueueLiveTurn(turn.Id);
            }
            return accepted;
        }

        try
        {
            var submission = headlessHost!.TrySubmitNormal(() => Execute(turn), cancellationToken);
            if (submission.Admission != StatusActorAdmission.Accepted)
            {
                // The host refused before its action was queued. The caller
                // retains ownership of the completed registry result.
                Complete(turn, StatusActorTurnOutcome.HeldBeforeClaim);
                return new(submission.Admission, null);
            }
            if (submission.Receipt is null)
            {
                // Never turn a broken host admission invariant into a bare
                // Accepted result without an observable settlement receipt.
                Complete(turn, StatusActorTurnOutcome.HeldActorFault);
                return accepted;
            }

            _ = submission.Receipt.Settlement.ContinueWith(
                task => RelayHeadlessSettlement(turn, task),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch
        {
            // A host submission fault does not say the registry operation
            // failed. The accepted handoff receipt carries actor uncertainty.
            Complete(turn, StatusActorTurnOutcome.HeldActorFault);
        }
        return accepted;
    }

    /// <summary>
    /// Close this handoff's admission, not the shared headless host. A live
    /// queued turn is held immediately. A headless queued turn settles when its
    /// host executes/holds it; Completion joins that result and claimed turns.
    /// Await the returned task outside the actor before releasing captured VM
    /// or registry-result state.
    /// </summary>
    internal Task CloseAdmission()
    {
        lock (gate)
        {
            if (!closed)
            {
                closed = true;
                if (liveDispatcher is not null && pending is { } queued)
                    CompleteLocked(queued, StatusActorTurnOutcome.HeldBeforeClaim);
                if (active == 0) completion.TrySetResult(true);
            }
        }

        if (liveDispatcher is not null)
            liveDispatcher.ShutdownStarted -= OnLiveDispatcherShutdownStarted;
        return completion.Task;
    }

    internal Task Completion => completion.Task;

    private bool IsCurrentActor =>
        headlessHost?.Binding.IsCurrentActor ?? liveDispatcher!.CheckAccess();

    private void OnLiveDispatcherShutdownStarted(object? sender, EventArgs args) =>
        _ = CloseAdmission();

    private void QueueLiveTurn(long turnId)
    {
        try
        {
            // Keep this ID-only closure in a separate method from the
            // headless Turn closure. A held live turn releases its captured
            // state even when an inert dispatcher callback remains queued.
            var operation = liveDispatcher!.InvokeAsync(
                () => DrainLivePending(turnId), DispatcherPriority.Background,
                CancellationToken.None);
            _ = operation.GetTask().ContinueWith(
                task => RelayLiveSettlement(turnId, task),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch
        {
            lock (gate)
            {
                if (pending is { } turn && turn.Id == turnId)
                    CompleteLocked(turn, StatusActorTurnOutcome.HeldActorFault);
            }
            _ = CloseAdmission();
        }
    }

    private void DrainLivePending(long turnId)
    {
        Turn? turn;
        lock (gate)
        {
            turn = pending?.Id == turnId ? pending : null;
            if (turn is not null) pending = null;
        }
        if (turn is not null) Execute(turn);
    }

    private void RelayLiveSettlement(long turnId, Task operationSettlement)
    {
        // Observe unexpected dispatcher callback faults even after the turn
        // was held. This result never describes the registry operation.
        var error = operationSettlement.IsFaulted
            ? operationSettlement.Exception!.InnerException ?? operationSettlement.Exception
            : null;
        lock (gate)
        {
            var turn = pending;
            if (turn is null || turn.Id != turnId) return;
            if (error is not null) CompleteLocked(turn, error);
            else CompleteLocked(turn, StatusActorTurnOutcome.HeldActorFault);
        }
        if (!operationSettlement.IsCompletedSuccessfully) _ = CloseAdmission();
    }

    private void Execute(Turn turn)
    {
        lock (gate)
        {
            if (turn.Settled) return;
            if (ReferenceEquals(pending, turn)) pending = null;
            if (closed || !IsCurrentActor)
            {
                CompleteLocked(turn, closed
                    ? StatusActorTurnOutcome.HeldBeforeClaim
                    : StatusActorTurnOutcome.HeldActorFault);
                return;
            }
            // The turn is now claimed. CloseAdmission will wait for it, rather
            // than treating its later action as a pre-claim refusal.
        }

        try
        {
            turn.Action();
            Complete(turn, StatusActorTurnOutcome.Completed);
        }
        catch (Exception error)
        {
            Complete(turn, error);
        }
    }

    private void RelayHeadlessSettlement(
        Turn turn, Task<StatusActorTurnOutcome> hostSettlement)
    {
        if (hostSettlement.IsCompletedSuccessfully)
        {
            Complete(turn, hostSettlement.Result == StatusActorTurnOutcome.Completed
                ? StatusActorTurnOutcome.HeldActorFault
                : hostSettlement.Result);
        }
        else if (hostSettlement.IsFaulted)
        {
            Complete(turn, hostSettlement.Exception!.InnerException ?? hostSettlement.Exception);
        }
        else
        {
            Complete(turn, StatusActorTurnOutcome.HeldActorFault);
        }
    }

    private void Complete(Turn turn, StatusActorTurnOutcome outcome)
    {
        lock (gate) CompleteLocked(turn, outcome);
    }

    private void Complete(Turn turn, Exception error)
    {
        lock (gate) CompleteLocked(turn, error);
    }

    private void CompleteLocked(Turn turn, Exception error)
    {
        if (turn.Settled) return;
        turn.Settled = true;
        if (ReferenceEquals(pending, turn)) pending = null;
        turn.Settlement.TrySetException(error);
        if (--active == 0 && closed) completion.TrySetResult(true);
    }

    private void CompleteLocked(Turn turn, StatusActorTurnOutcome outcome)
    {
        if (turn.Settled) return;
        turn.Settled = true;
        if (ReferenceEquals(pending, turn)) pending = null;
        turn.Settlement.TrySetResult(outcome);
        if (--active == 0 && closed) completion.TrySetResult(true);
    }
}
