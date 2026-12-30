using Avalonia.Threading;
using Tapal.Data.Store;

namespace Tapal.App.Services;

// Started describes only a claimed synchronous call that returned a tracked
// Task. It says nothing about the eventual effect or its commit.
internal enum ActorProviderContentStopStartKind
{
    Started,
    RejectedByOwner,
    HeldBeforeClaim,
    HeldActorFault,
    ClaimedUnconfirmed
}

internal sealed record ActorProviderContentStopStartSettlement(
    ActorProviderContentStopStartKind Kind, Task<ProviderContentAbandonmentResult>? Effect = null, Exception? StartError = null);

internal sealed record ActorProviderContentStopStartReceipt(
    long Id, Task<ActorProviderContentStopStartSettlement> Settlement);

internal readonly record struct ActorProviderContentStopStartSubmission(
    StatusActorAdmission Admission, ActorProviderContentStopStartReceipt? Receipt);

/// <summary>
/// One claimed actor turn runs a Stop callback that validates its exact owner,
/// reserves one ticket and invokes the abandonment store before releasing the
/// owner gate. A null return refuses before any store call. The caller must await
/// the returned Task and its own producer before interpreting an effect result;
/// CloseAdmission also joins that Task, including a faulted or canceled Task.
/// This is separate from the completed-result publication handoff.
/// </summary>
internal sealed class ActorProviderContentStopStartHandoff
{
    private sealed class Turn(long id, Func<Task<ProviderContentAbandonmentResult>?> start)
    {
        internal long Id { get; } = id;
        internal Func<Task<ProviderContentAbandonmentResult>?> Start { get; } = start;
        internal TaskCompletionSource<ActorProviderContentStopStartSettlement> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Claimed { get; set; }
        internal bool Settled { get; set; }
    }

    private readonly object gate = new();
    private readonly Dispatcher? liveDispatcher;
    private readonly StatusPresentationHeadlessActor? headlessHost;
    private readonly TaskCompletionSource<bool> completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Turn? pending;
    private long nextId;
    private bool active;
    private bool closed;

    private ActorProviderContentStopStartHandoff(Dispatcher dispatcher)
    {
        liveDispatcher = dispatcher;
        dispatcher.ShutdownStarted += OnLiveDispatcherShutdownStarted;
        try
        {
            var probe = dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Background);
            _ = probe.GetTask().ContinueWith(task =>
                {
                    if (task.IsFaulted) _ = task.Exception;
                    if (!task.IsCompletedSuccessfully) _ = CloseAdmission();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch { _ = CloseAdmission(); }
    }

    private ActorProviderContentStopStartHandoff(StatusPresentationHeadlessActor host) =>
        headlessHost = host;

    internal static ActorProviderContentStopStartHandoff ForCurrentLiveActor(
        StatusPresentationActorBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.IsHeadless || !binding.IsCurrentActor || !Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("Create a live effect-start handoff on its bound UI actor.");
        return new ActorProviderContentStopStartHandoff(Dispatcher.UIThread);
    }

    internal static ActorProviderContentStopStartHandoff ForCurrentHeadlessHost(
        StatusPresentationHeadlessActor host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.Binding.IsCurrentActor)
            throw new InvalidOperationException("Create a headless effect-start handoff on its bound actor.");
        return new ActorProviderContentStopStartHandoff(host);
    }

    /// <summary>
    /// The callback must hold the Stop owner's gate across exact-flight,
    /// cancellation and disposal checks, ticket reservation, and synchronous
    /// store Task invocation. It must return that Task immediately without
    /// notifying observers; null is permitted only before any effect starts.
    /// Cancellation here is admission-only and must be rechecked after claim.
    /// Any callback exception is conservatively ClaimedUnconfirmed.
    /// At most one start or captured Task is active at a time.
    /// </summary>
    internal ActorProviderContentStopStartSubmission TryStartStop(
        Func<Task<ProviderContentAbandonmentResult>?> start,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        Turn turn;
        bool actorInline;
        lock (gate)
        {
            if (closed) return new(StatusActorAdmission.Closed, null);
            if (cancellationToken.IsCancellationRequested)
                return new(StatusActorAdmission.CanceledBeforeAdmission, null);
            if (active) return new(StatusActorAdmission.Busy, null);
            actorInline = IsCurrentActor;
            turn = new Turn(checked(++nextId), start);
            active = true;
            if (!actorInline) pending = turn;
        }

        var receipt = new ActorProviderContentStopStartReceipt(turn.Id, turn.Settlement.Task);
        var accepted = new ActorProviderContentStopStartSubmission(StatusActorAdmission.Accepted, receipt);
        if (liveDispatcher is not null)
        {
            if (actorInline) Execute(turn);
            else QueueLiveTurn(turn.Id);
            return accepted;
        }

        try
        {
            var submission = headlessHost!.TrySubmitNormal(() => Execute(turn), cancellationToken);
            if (submission.Admission != StatusActorAdmission.Accepted)
            {
                CompleteBeforeClaim(turn, ActorProviderContentStopStartKind.HeldBeforeClaim);
                return new(submission.Admission, null);
            }
            if (submission.Receipt is null)
                CompleteBeforeClaim(turn, ActorProviderContentStopStartKind.HeldActorFault);
            else
                _ = submission.Receipt.Settlement.ContinueWith(
                    task => RelayHeadlessSettlement(turn, task), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch
        {
            // A host fault before its action is known to be claimed cannot
            // authorize a store call; a later queued delegate is made inert.
            CompleteBeforeClaim(turn, ActorProviderContentStopStartKind.HeldActorFault);
        }
        return accepted;
    }

    /// <summary>
    /// Close admission and join the claimed Task, even when its producer has
    /// not awaited it yet. The owner must also join its producer, which records
    /// acknowledged or unconfirmed results after the Task settles. A claimed
    /// turn may enter its callback after closure and must recheck its owner.
    /// </summary>
    internal Task CloseAdmission()
    {
        lock (gate)
        {
            if (!closed)
            {
                closed = true;
                if (liveDispatcher is not null && pending is { } queued)
                    CompleteBeforeClaimLocked(queued, ActorProviderContentStopStartKind.HeldBeforeClaim);
                FinishCloseLocked();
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

    private void QueueLiveTurn(long id)
    {
        try
        {
            // The dispatcher closure holds an ID, not the effect callback.
            var operation = liveDispatcher!.InvokeAsync(
                () => DrainLivePending(id), DispatcherPriority.Background, CancellationToken.None);
            _ = operation.GetTask().ContinueWith(
                task => RelayLiveSettlement(id, task), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch
        {
            lock (gate)
                if (pending is { } turn && turn.Id == id)
                    CompleteBeforeClaimLocked(turn, ActorProviderContentStopStartKind.HeldActorFault);
            _ = CloseAdmission();
        }
    }

    private void DrainLivePending(long id)
    {
        Turn? turn;
        lock (gate)
        {
            turn = pending?.Id == id ? pending : null;
            if (turn is not null) pending = null;
        }
        if (turn is not null) Execute(turn);
    }

    private void RelayLiveSettlement(long id, Task dispatcherTask)
    {
        if (dispatcherTask.IsFaulted) _ = dispatcherTask.Exception;
        lock (gate)
            if (pending is { } turn && turn.Id == id)
                CompleteBeforeClaimLocked(turn, ActorProviderContentStopStartKind.HeldActorFault);
        if (!dispatcherTask.IsCompletedSuccessfully) _ = CloseAdmission();
    }

    private void RelayHeadlessSettlement(Turn turn, Task<StatusActorTurnOutcome> hostTask)
    {
        var kind = hostTask.IsCompletedSuccessfully &&
            hostTask.Result == StatusActorTurnOutcome.HeldBeforeClaim
                ? ActorProviderContentStopStartKind.HeldBeforeClaim
                : ActorProviderContentStopStartKind.HeldActorFault;
        if (hostTask.IsFaulted) _ = hostTask.Exception;
        // Completed means Execute already settled the start receipt. If that
        // invariant breaks, fail closed without starting a later effect.
        CompleteBeforeClaim(turn, kind);
    }

    private void Execute(Turn turn)
    {
        lock (gate)
        {
            if (turn.Settled) return;
            if (ReferenceEquals(pending, turn)) pending = null;
            if (closed || !IsCurrentActor)
            {
                CompleteBeforeClaimLocked(turn, closed
                    ? ActorProviderContentStopStartKind.HeldBeforeClaim
                    : ActorProviderContentStopStartKind.HeldActorFault);
                return;
            }
            turn.Claimed = true;
        }

        try
        {
            var effect = turn.Start();
            if (effect is null)
            {
                CompleteClaimed(turn, ActorProviderContentStopStartKind.RejectedByOwner, null);
                return;
            }
            lock (gate)
            {
                turn.Settled = true;
                turn.Settlement.TrySetResult(new(ActorProviderContentStopStartKind.Started, effect));
            }
            _ = effect.ContinueWith(task =>
                {
                    if (task.IsFaulted) _ = task.Exception;
                    lock (gate)
                    {
                        active = false;
                        FinishCloseLocked();
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception error)
        {
            CompleteClaimed(turn, ActorProviderContentStopStartKind.ClaimedUnconfirmed, error);
        }
    }

    private void CompleteClaimed(Turn turn, ActorProviderContentStopStartKind kind, Exception? error)
    {
        lock (gate)
        {
            if (turn.Settled) return;
            turn.Settled = true;
            active = false;
            turn.Settlement.TrySetResult(new(kind, StartError: error));
            FinishCloseLocked();
        }
    }

    private void CompleteBeforeClaim(Turn turn, ActorProviderContentStopStartKind kind)
    {
        lock (gate) CompleteBeforeClaimLocked(turn, kind);
    }

    private void CompleteBeforeClaimLocked(Turn turn, ActorProviderContentStopStartKind kind)
    {
        if (turn.Settled || turn.Claimed) return;
        turn.Settled = true;
        if (ReferenceEquals(pending, turn)) pending = null;
        active = false;
        turn.Settlement.TrySetResult(new(kind));
        FinishCloseLocked();
    }

    private void FinishCloseLocked()
    {
        if (closed && !active) completion.TrySetResult(true);
    }
}
