namespace Tapal.App.ViewModels;

/// <summary>
/// Joins small auxiliary local reads that may outlive a page's visible timeout.
/// Register before launching the actual read, and close admission before the
/// owner releases its store. A timed-out page may publish a fallback while the
/// real read remains a joined dependency until it settles.
/// </summary>
internal sealed class JoinedLocalReadWork
{
    private const int MaximumActiveReads = 8;

    internal sealed class Registration(JoinedLocalReadWork owner) : IDisposable
    {
        private JoinedLocalReadWork? owner = owner;

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Complete();
    }

    private readonly object gate = new();
    private readonly CancellationTokenSource closeCancellation = new();
    private readonly TaskCompletionSource<bool> drained =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? closeSettlement;
    private int active;
    private bool closed;

    internal CancellationToken CloseToken => closeCancellation.Token;

    internal Registration? TryRegister(out bool admissionClosed)
    {
        lock (gate)
        {
            admissionClosed = closed;
            if (closed || active >= MaximumActiveReads) return null;
            active = checked(active + 1);
            return new Registration(this);
        }
    }

    internal Task CloseAsync()
    {
        TaskCompletionSource<bool> settlement;
        lock (gate)
        {
            if (closeSettlement is not null) return closeSettlement.Task;
            closed = true;
            if (active == 0) drained.TrySetResult(true);
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closeSettlement = settlement;
        }
        // Cancellation callbacks may reenter registration/owner code. Never
        // invoke them while holding the admission gate, and await their
        // settlement plus the actual reads before disposing this source.
        _ = CompleteCloseAsync(settlement);
        return settlement.Task;
    }

    private async Task CompleteCloseAsync(TaskCompletionSource<bool> settlement)
    {
        Exception? error = null;
        try { await closeCancellation.CancelAsync().ConfigureAwait(false); }
        catch (Exception exception) { error = exception; }
        try { await drained.Task.ConfigureAwait(false); }
        catch (Exception exception) { error ??= exception; }
        closeCancellation.Dispose();
        if (error is null) settlement.TrySetResult(true);
        else
        {
            settlement.TrySetException(error);
            _ = settlement.Task.Exception;
        }
    }

    private void Complete()
    {
        lock (gate)
        {
            active--;
            if (closed && active == 0) drained.TrySetResult(true);
        }
    }
}
