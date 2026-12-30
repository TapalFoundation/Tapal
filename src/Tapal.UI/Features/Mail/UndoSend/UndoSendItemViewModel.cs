using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

/// <summary>A durable held send. Only an acknowledged usable surface starts its local clock.</summary>
public sealed class UndoSendItemViewModel : ObservableObject, IDisposable
{
    private readonly object gate = new();
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private readonly QueuedMailOperation original;
    private readonly ILocalMailStore store;
    private readonly IMailCommandService commands;
    private readonly TimeProvider clock;
    private readonly TimeSpan interval;
    private readonly Func<Task> changed;
    private readonly Func<QueuedMailOperation, Task<bool>>? confirmedCancellation;
    private readonly Func<bool> canPresent;
    private string generation;
    private string detail;
    private string queueStatus = "send_undo_hold";
    private bool owned;
    private bool presented;
    private bool busy;
    private bool cancellationRequested;
    private bool disposed;
    private long presentationEpoch;
    private CancellationTokenSource? window;
    private Task windowTask = Task.CompletedTask;
    private (string Detail, bool CanUndo, bool CanResume, bool IsTerminalConfirmed)? lastPublished;
    private bool notificationQueued;

    public UndoSendItemViewModel(QueuedMailOperation operation, bool ownsPresentation,
        ILocalMailStore store, IMailCommandService commands, TimeProvider clock,
        TimeSpan interval, Func<Task> changed, Func<bool> canPresent, string? title = null,
        Func<QueuedMailOperation, Task<bool>>? confirmedCancellation = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(canPresent);
        if (operation.Kind != MessageOperationKind.Send || !operation.IsAwaitingUndoWindow ||
            operation.QueueStatus != "send_undo_hold" || string.IsNullOrWhiteSpace(operation.UndoPresentationGeneration) ||
            operation.AttemptCount != 0 || operation.LastAttemptAt is not null || operation.ReplayLeaseExpiresAt is not null)
            throw new ArgumentException("An unattempted held send with a presentation generation is required.", nameof(operation));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        original = operation;
        Id = operation.Id;
        Title = CreateTitle(operation, title);
        generation = operation.UndoPresentationGeneration;
        this.store = store;
        this.commands = commands;
        this.clock = clock;
        this.interval = interval;
        this.changed = changed;
        this.confirmedCancellation = confirmedCancellation;
        this.canPresent = canPresent;
        owned = ownsPresentation;
        detail = ownsPresentation ? "Preparing the Undo window. Sending is held."
            : "Sending is paused. Resume the Undo window or cancel this send.";
        UndoCommand = new AsyncRelayCommand(UndoAsync, () => CanUndo);
        ResumeCommand = new AsyncRelayCommand(ResumeAsync, () => CanResume);
        lastPublished = PresentationStateLocked();
    }

    public string Id { get; }
    public string Title { get; }
    public string Detail { get { lock (gate) return detail; } }
    public bool CanUndo { get { lock (gate) return CanUndoLocked(); } }
    public bool CanResume { get { lock (gate) return CanResumeLocked(); } }
    public bool IsTerminalConfirmed { get { lock (gate) return queueStatus is "cancelled" or "completed"; } }
    public IAsyncRelayCommand UndoCommand { get; }
    public IAsyncRelayCommand ResumeCommand { get; }
    public Task PendingWindowTask { get { lock (gate) return windowTask; } }

    private bool CanUndoLocked() => !disposed && !cancellationRequested &&
        queueStatus is "send_undo_hold" or "pending" or "paused" or "review_required" or "conflict" or "unknown";
    private bool CanResumeLocked() => !disposed && queueStatus == "send_undo_hold" && !owned && !busy && !cancellationRequested;
    private bool CanPresentNow()
    {
        try { return canPresent(); }
        catch (Exception) { return false; }
    }

    public void UpdatePresentation(bool visibleAndInteractive)
    {
        lock (gate)
        {
            if (disposed) return;
            if (!visibleAndInteractive || !CanPresentNow())
            {
                // Even a loss during renewal/before the first acknowledgement
                // invalidates that admission. A later frame cannot renew ownership.
                presentationEpoch++;
                presented = false;
                owned = false;
                StopWindowLocked();
                if (queueStatus == "send_undo_hold" && !cancellationRequested && !busy)
                    detail = "Sending is paused. Resume for a new full Undo window.";
            }
            else
            {
                presented = true;
                if (queueStatus == "send_undo_hold" && owned && !busy && !cancellationRequested && window is null)
                {
                    var cancellation = new CancellationTokenSource();
                    window = cancellation;
                    var next = RunWindowAsync(generation, presentationEpoch, clock.GetTimestamp(), cancellation);
                    windowTask = windowTask.IsCompleted ? next : Task.WhenAll(windowTask, next);
                }
            }
        }
        NotifyState();
    }

    private async Task RunWindowAsync(string token, long epoch, long started, CancellationTokenSource cancellation)
    {
        bool enteredMutation = false;
        bool ownsBusyState = false;
        try
        {
            await Task.Yield();
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var remaining = interval - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) break;
                lock (gate)
                {
                    if (!CanRunLocked(token, epoch, cancellation)) return;
                    detail = $"Undo available for {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))} seconds.";
                }
                NotifyState();
                await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), clock, cancellation.Token);
            }
            await mutationGate.WaitAsync(cancellation.Token);
            enteredMutation = true;
            bool? released = null;
            try
            {
                Task<bool> publication;
                lock (gate)
                {
                    if (!CanRunLocked(token, epoch, cancellation)) return;
                    busy = true;
                    ownsBusyState = true;
                    detail = "Queuing the message. Undo can still try to cancel before sending starts.";
                    // Invocation and Undo/hide intent have one admission order.
                    // Cancellation can stop a storage wait; a commit that already
                    // won is reconciled below, never described as rolled back.
                    publication = commands.ReleaseHeldSendAsync(Id, token, clock.GetUtcNow(), cancellation.Token);
                }
                NotifyState();
                released = await publication;
            }
            catch (Exception) { /* A thrown publication may still have committed. */ }
            if (released == true)
            {
                lock (gate)
                {
                    owned = false;
                    queueStatus = "pending";
                    if (!cancellationRequested) detail = DescribeStatusLocked();
                }
            }
            else await ReconcileCoreAsync(preserveOwnedWindow: false, CancellationToken.None);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            lock (gate)
            {
                owned = false;
                StopWindowLocked();
                if (!cancellationRequested) detail = DescribeStatusLocked();
            }
        }
        finally
        {
            lock (gate)
            {
                if (ownsBusyState) busy = false;
                if (ReferenceEquals(window, cancellation)) window = null;
            }
            if (enteredMutation) mutationGate.Release();
            cancellation.Dispose();
            NotifyState();
        }
        if (enteredMutation) await NotifyChangedSafelyAsync();
    }

    private bool CanRunLocked(string token, long epoch, CancellationTokenSource cancellation) =>
        !disposed && CanPresentNow() && queueStatus == "send_undo_hold" && owned && presented && !busy &&
        !cancellationRequested && generation == token && presentationEpoch == epoch &&
        ReferenceEquals(window, cancellation) && !cancellation.IsCancellationRequested;

    private async Task UndoAsync()
    {
        var cancellationConfirmed = false;
        string expectedGeneration;
        string observedStatus;
        lock (gate)
        {
            if (!CanUndoLocked()) return;
            expectedGeneration = generation;
            observedStatus = queueStatus;
            cancellationRequested = true;
            presentationEpoch++;
            owned = false;
            StopWindowLocked();
            detail = "Cancelling this send…";
        }
        NotifyState();
        await mutationGate.WaitAsync();
        try
        {
            bool? cancelled = null;
            try
            {
                if (observedStatus is "send_undo_hold" or "unknown")
                {
                    // Unknown can mean a transient exact-read failure while the
                    // original generation is still held. Its SQL fence is safe
                    // to try before the pending-after-release observation.
                    cancelled = await store.CancelHeldSendByIdentityAsync(
                        Id, original.AccountId, expectedGeneration, clock.GetUtcNow(), CancellationToken.None);
                }
                if (cancelled == false || observedStatus == "pending")
                    cancelled = await TryCancelReleasedOriginalAsync(expectedGeneration);
                if (cancelled is null)
                    cancelled = await store.CancelOperationAsync(Id, clock.GetUtcNow(), CancellationToken.None);
            }
            catch (Exception) { /* Read the stable row before reporting an outcome. */ }
            if (cancelled == true)
            {
                lock (gate) queueStatus = "cancelled";
                cancellationConfirmed = true;
            }
            else await ReconcileCoreAsync(preserveOwnedWindow: false, CancellationToken.None);
            lock (gate)
            {
                cancellationRequested = false;
                detail = DescribeStatusLocked();
            }
        }
        finally { mutationGate.Release(); NotifyState(); }
        if (cancellationConfirmed && confirmedCancellation is not null)
        {
            bool trackingSettled;
            try { trackingSettled = await confirmedCancellation(original); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { trackingSettled = false; }
            if (!trackingSettled)
            {
                lock (gate) detail = "Send cancelled. Its reply-tracking request needs review.";
                NotifyState();
            }
        }
        await NotifyChangedSafelyAsync();
    }

    private async Task<bool> TryCancelReleasedOriginalAsync(string expectedGeneration)
    {
        // The timer can release a held row while Undo waits for mutationGate.
        // Re-read exact durable identity, then let SQL prove it has not changed
        // or been claimed since this observation.
        var observed = await store.GetPreparedSendAsync(Id, CancellationToken.None);
        if (observed is null || observed.Id != original.Id ||
            observed.Kind != MessageOperationKind.Send ||
            observed.AccountId != original.AccountId ||
            observed.MessageId != original.MessageId ||
            observed.CreatedAt != original.CreatedAt ||
            observed.SerializedPayload != original.SerializedPayload ||
            observed.UndoPresentationGeneration != expectedGeneration ||
            observed.QueueStatus != "pending" || observed.IsAwaitingUndoWindow ||
            observed.AttemptCount != 0 || observed.LastAttemptAt is not null ||
            observed.ReplayLeaseExpiresAt is not null || observed.RequiresReview ||
            observed.HasConflict || observed.IsPaused)
            return false;
        return await store.CancelReleasedPreparedSendAsync(
            original, expectedGeneration, clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task ResumeAsync()
    {
        string previous;
        var next = Guid.NewGuid().ToString("N");
        long epoch;
        lock (gate)
        {
            if (!CanResumeLocked() || !CanPresentNow()) return;
            previous = generation;
            epoch = presentationEpoch;
            busy = true;
            presented = false;
            detail = "Preparing a new Undo window. Sending remains held.";
        }
        NotifyState();
        await mutationGate.WaitAsync();
        try
        {
            bool? renewed = null;
            try
            {
                Task<bool> renewal;
                lock (gate)
                {
                    if (disposed || cancellationRequested || epoch != presentationEpoch || !CanPresentNow()) return;
                    renewal = commands.RenewHeldSendPresentationAsync(Id, previous, next, CancellationToken.None);
                }
                renewed = await renewal;
            }
            catch (Exception) { /* A new token alone is not a usable presentation. */ }
            await ReconcileCoreAsync(preserveOwnedWindow: false, CancellationToken.None);
            lock (gate)
            {
                if (!disposed && !cancellationRequested && renewed == true && queueStatus == "send_undo_hold" &&
                    generation == next && epoch == presentationEpoch && CanPresentNow())
                {
                    owned = true;
                    presented = false;
                    detail = "Preparing the Undo window. Sending is held.";
                }
                else if (!cancellationRequested) detail = DescribeStatusLocked();
            }
        }
        finally
        {
            lock (gate)
            {
                busy = false;
                if (!owned && !cancellationRequested) detail = DescribeStatusLocked();
            }
            mutationGate.Release();
            NotifyState();
        }
        await NotifyChangedSafelyAsync();
    }

    /// <summary>
    /// Refresh an existing item by its durable ID. A changed generation or uncertain
    /// state withdraws ownership; observing a held row never resumes it automatically.
    /// </summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken = default,
        Func<Action, Task<bool>>? publishChangedOnOwner = null)
    {
        await mutationGate.WaitAsync(cancellationToken);
        Exception? bodyFailure = null;
        try { await ReconcileCoreAsync(preserveOwnedWindow: true, cancellationToken); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { bodyFailure = error; }
        finally { mutationGate.Release(); }
        Exception? publicationFailure = null;
        try
        {
            if (publishChangedOnOwner is null) NotifyState();
            else await NotifyStateOwnedAsync(publishChangedOnOwner);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { publicationFailure = error; }
        if (bodyFailure is not null && publicationFailure is not null)
            throw new AggregateException(bodyFailure, publicationFailure);
        if (bodyFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bodyFailure).Throw();
        if (publicationFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(publicationFailure).Throw();
    }

    private async Task ReconcileCoreAsync(bool preserveOwnedWindow, CancellationToken cancellationToken)
    {
        QueuedMailOperation? observed = null;
        try { observed = await store.GetPreparedSendAsync(Id, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { /* Leave a retryable unknown state, not a success claim. */ }
        lock (gate)
        {
            if (disposed) return;
            var valid = observed is not null && observed.Id == Id && observed.Kind == MessageOperationKind.Send &&
                observed.AccountId == original.AccountId && observed.MessageId == original.MessageId &&
                observed.CreatedAt == original.CreatedAt && observed.SerializedPayload == original.SerializedPayload &&
                !string.IsNullOrWhiteSpace(observed.UndoPresentationGeneration);
            var validHold = valid && observed!.QueueStatus == "send_undo_hold" && observed.IsAwaitingUndoWindow &&
                observed.AttemptCount == 0 && observed.LastAttemptAt is null && observed.ReplayLeaseExpiresAt is null;
            var preserve = preserveOwnedWindow && owned && validHold && generation == observed!.UndoPresentationGeneration;
            queueStatus = valid && (observed!.QueueStatus != "send_undo_hold" || validHold) &&
                observed!.QueueStatus is "send_undo_hold" or "pending" or "paused" or "review_required" or
                    "conflict" or "processing" or "completed" or "cancelled"
                ? observed!.QueueStatus : "unknown";
            if (valid) generation = observed!.UndoPresentationGeneration!;
            if (!preserve)
            {
                owned = false;
                StopWindowLocked();
                if (!cancellationRequested) detail = DescribeStatusLocked();
            }
        }
    }

    private string DescribeStatusLocked() => queueStatus switch
    {
        "send_undo_hold" => "Sending is paused. Resume for a new full Undo window, or cancel this send.",
        "pending" => "Queued for sending. Undo can try to cancel before sending starts.",
        "paused" => "Sending is paused in outgoing mail. Undo can cancel this message.",
        "review_required" or "conflict" => "This send needs review in outgoing mail. Undo can try to cancel it.",
        "processing" => "This send is being processed. Undo is no longer available; review outgoing mail.",
        "completed" => "This send has completed in the outgoing queue.",
        "cancelled" => "Send cancelled from the outgoing queue.",
        _ => "Send status could not be confirmed. Retry Undo or review outgoing mail."
    };

    private void StopWindowLocked()
    {
        window?.Cancel();
        window = null;
    }

    private (string Detail, bool CanUndo, bool CanResume, bool IsTerminalConfirmed) PresentationStateLocked() =>
        (detail, CanUndoLocked(), CanResumeLocked(), queueStatus is "cancelled" or "completed");

    private long notificationReservationRevision;

    private (Action Publish, long Revision)? PrepareStatePublication(bool takeOwnership = false)
    {
        lock (gate)
        {
            if (notificationQueued && !takeOwnership) return null;
            if (lastPublished == PresentationStateLocked())
            {
                // An older detached UI post must not later publish this
                // owner's already-settled observation.
                if (takeOwnership && notificationQueued)
                {
                    notificationQueued = false;
                    notificationReservationRevision++;
                }
                return null;
            }
            notificationQueued = true;
            var revision = ++notificationReservationRevision;
            Action publish = () => PublishState(revision);
            return (publish, revision);
        }
    }

    private void PublishState(long revision)
    {
        (string Detail, bool CanUndo, bool CanResume, bool IsTerminalConfirmed) current;
        (string Detail, bool CanUndo, bool CanResume, bool IsTerminalConfirmed)? previous;
        lock (gate)
        {
            if (!notificationQueued || notificationReservationRevision != revision) return;
            notificationQueued = false;
            current = PresentationStateLocked();
            previous = lastPublished;
            if (previous == current) return;
            lastPublished = current;
        }
        if (previous?.Detail != current.Detail) OnPropertyChanged(nameof(Detail));
        if (previous?.CanUndo != current.CanUndo)
        {
            OnPropertyChanged(nameof(CanUndo));
            UndoCommand.NotifyCanExecuteChanged();
        }
        if (previous?.CanResume != current.CanResume)
        {
            OnPropertyChanged(nameof(CanResume));
            ResumeCommand.NotifyCanExecuteChanged();
        }
        if (previous?.IsTerminalConfirmed != current.IsTerminalConfirmed)
            OnPropertyChanged(nameof(IsTerminalConfirmed));
    }

    private void NotifyState()
    {
        var publish = PrepareStatePublication();
        if (publish is null) return;
        if (Dispatcher.UIThread.CheckAccess()) publish.Value.Publish();
        else Dispatcher.UIThread.Post(publish.Value.Publish);
    }

    private async Task NotifyStateOwnedAsync(Func<Action, Task<bool>> publishOnOwner)
    {
        var publish = PrepareStatePublication(takeOwnership: true);
        if (publish is null) return;
        var settled = false;
        try { settled = await publishOnOwner(publish.Value.Publish); }
        finally
        {
            if (!settled)
                lock (gate)
                {
                    if (notificationQueued && notificationReservationRevision == publish.Value.Revision)
                        notificationQueued = false;
                }
        }
        if (!settled)
            throw new InvalidOperationException("The held-send row notification did not settle on its owner.");
    }

    private async Task NotifyChangedSafelyAsync()
    {
        // A backlog/recovery refresh failure must not change a confirmed durable
        // send outcome or be misreported as a failed cancellation/publication.
        try { await changed(); }
        catch (Exception) { }
    }

    private static string CreateTitle(QueuedMailOperation operation, string? supplied)
    {
        // The exact payload remains owned for reconciliation; deriving a title
        // must not parse or clone its potentially large JSON document.
        var clean = new string((supplied ?? string.Empty).Where(character => !char.IsControl(character)).Take(96).ToArray()).Trim();
        return clean.Length > 0 ? clean : $"Message prepared at {operation.CreatedAt.ToLocalTime():HH:mm:ss}";
    }

    public void Dispose() => DisposeCore(onCurrentOwner: false);

    internal void DisposeOnCurrentOwner() => DisposeCore(onCurrentOwner: true);

    private void DisposeCore(bool onCurrentOwner)
    {
        lock (gate)
        {
            disposed = true;
            presentationEpoch++;
            presented = false;
            owned = false;
            StopWindowLocked();
        }
        // In-flight storage observations may still finish. Do not dispose the
        // semaphore until those owned continuations have released it.
        if (onCurrentOwner)
        {
            var publication = PrepareStatePublication(takeOwnership: true);
            if (publication is { } prepared) prepared.Publish();
        }
        else NotifyState();
    }
}
