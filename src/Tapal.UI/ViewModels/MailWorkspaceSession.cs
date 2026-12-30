namespace Tapal.App.ViewModels;

// The shell keeps the Avalonia-bound rows; this session owns the query and
// selection lifetime independently of those mutable collection instances.
internal sealed class MailWorkspaceSession : IDisposable
{
    private MailWorkspaceQueryPosition query = new(0, 0, false);
    private MailWorkspaceMessageIdentity? selectedIdentity;
    private readonly object loadGate = new();
    private CancellationTokenSource? loadCancellation;
    // While a detached source invokes synchronous cancellation callbacks, the
    // current generation still reports cancellation until a newer load wins.
    private long? cancelingLoadGeneration;
    private long viewGeneration;
    private long loadGeneration;
    private long readerGeneration;

    public MailWorkspaceQueryPosition Query => query;
    public MailWorkspaceMessageIdentity? SelectedIdentity => selectedIdentity;
    public long ViewGeneration => Volatile.Read(ref viewGeneration);
    public long LoadGeneration => Volatile.Read(ref loadGeneration);
    public long ReaderGeneration => Volatile.Read(ref readerGeneration);
    public bool IsCurrentLoadCancellationRequested
    {
        get
        {
            lock (loadGate)
            {
                return loadCancellation?.IsCancellationRequested == true ||
                       (cancelingLoadGeneration is { } canceling && canceling == loadGeneration);
            }
        }
    }

    public long AdvanceViewGeneration() => Interlocked.Increment(ref viewGeneration);
    public long AdvanceReaderGeneration() => Interlocked.Increment(ref readerGeneration);

    public CancellationToken BeginLoad(CancellationToken cancellationToken = default) =>
        BeginLoad(cancellationToken, stillOwns: null);

    // stillOwns is a callback-free owner probe. In particular, a selected-account
    // caller can decline its old load after Cancel invokes a nested new selection.
    public CancellationToken BeginLoad(CancellationToken cancellationToken, Func<bool>? stillOwns) =>
        BeginLoad(cancellationToken, stillOwns, expectedPriorGeneration: null);

    public CancellationToken BeginLoad(CancellationToken cancellationToken, Func<bool>? stillOwns,
        long? expectedPriorGeneration)
    {
        CancellationTokenSource? previous;
        long generation;
        lock (loadGate)
        {
            if (expectedPriorGeneration is { } expected && loadGeneration != expected)
                return new CancellationToken(canceled: true);
            if (stillOwns?.Invoke() == false) return new CancellationToken(canceled: true);
            generation = Interlocked.Increment(ref loadGeneration);
            previous = loadCancellation;
            loadCancellation = null;
            cancelingLoadGeneration = previous is null ? null : generation;
        }

        // Cancellation callbacks can synchronously begin a newer load. Never
        // invoke them under loadGate or touch the shared slot after detaching.
        CancelDetachedLoad(previous, generation);
        if (stillOwns?.Invoke() == false) return new CancellationToken(canceled: true);

        var next = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        try
        {
            lock (loadGate)
            {
                if (generation == loadGeneration && stillOwns?.Invoke() != false)
                {
                    var token = next.Token;
                    loadCancellation = next;
                    return token;
                }
            }
        }
        catch
        {
            next.Dispose();
            throw;
        }

        next.Dispose();
        return new CancellationToken(canceled: true);
    }

    public void CancelLoad()
    {
        CancellationTokenSource? previous;
        long generation;
        lock (loadGate)
        {
            generation = Interlocked.Increment(ref loadGeneration);
            previous = loadCancellation;
            loadCancellation = null;
            cancelingLoadGeneration = previous is null ? null : generation;
        }

        CancelDetachedLoad(previous, generation);
    }

    private void CancelDetachedLoad(CancellationTokenSource? previous, long generation)
    {
        try
        {
            previous?.Cancel();
        }
        finally
        {
            try
            {
                previous?.Dispose();
            }
            finally
            {
                lock (loadGate)
                {
                    if (cancelingLoadGeneration == generation)
                        cancelingLoadGeneration = null;
                }
            }
        }
    }

    public bool OwnsLoad(long generation, CancellationToken cancellationToken) =>
        generation == LoadGeneration && !cancellationToken.IsCancellationRequested;

    public void Select(MessageRowViewModel? row) =>
        selectedIdentity = row is null ? null : new(row.AccountId, row.Id);

    public MailWorkspacePageDecision DecidePage(
        IReadOnlyList<MessageRowViewModel> rows,
        MailWorkspaceQueryPosition nextQuery,
        MailWorkspaceMessageIdentity? preferredIdentity,
        bool requireRetainedSelection = false,
        bool leaveUnselected = false,
        MailWorkspacePageSelectionIntent selectionIntent = MailWorkspacePageSelectionIntent.Ordinary)
    {
        if (leaveUnselected ||
            selectionIntent == MailWorkspacePageSelectionIntent.ReturnAfterSelectedMove)
            return new(nextQuery, null);
        var retained = rows.FirstOrDefault(row => preferredIdentity?.Matches(row) == true);
        return new(nextQuery, requireRetainedSelection ? retained : retained ?? rows.FirstOrDefault());
    }

    public void PublishPage(MailWorkspacePageDecision decision) => query = decision.Query;

    public void RestoreQuery(MailWorkspaceQueryPosition previousQuery) => query = previousQuery;

    public void Dispose() => CancelLoad();
}

internal enum MailWorkspacePageSelectionIntent
{
    Ordinary,
    ReturnAfterSelectedMove
}

internal sealed record MailWorkspaceMessageIdentity(string AccountId, string MessageId)
{
    public bool Matches(MessageRowViewModel row) =>
        string.Equals(row.AccountId, AccountId, StringComparison.Ordinal) &&
        string.Equals(row.Id, MessageId, StringComparison.Ordinal);
}

internal sealed record MailWorkspaceQueryPosition(long Total, int Offset, bool HasMore);

internal sealed record MailWorkspacePageDecision(
    MailWorkspaceQueryPosition Query,
    MessageRowViewModel? SelectedRow);
