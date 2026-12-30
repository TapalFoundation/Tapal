using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.ExceptionServices;

namespace Tapal.App.ViewModels;

/// <summary>
/// A stable, read-only mailbox presentation. Producer rows are staged as one
/// complete array; a content hold masks all new reads before notifications.
/// Reset observers may reenter and reserve a newer hold. That new state wins
/// immediately, while nested Reset notifications are delivered after the
/// current notification finishes.
/// </summary>
public sealed class MessageRowsCollection : IReadOnlyList<MessageRowViewModel>, IList,
    INotifyCollectionChanged, INotifyPropertyChanged
{
    private MessageRowViewModel[] staged = [];
    private Func<bool> isHeld = static () => false;
    private Func<long> visibleGeneration = static () => 0;
    private int notifying;
    private bool pendingReset;
    private sealed class OwnerReleaseState
    {
        internal bool Released;
    }

    private readonly OwnerReleaseState releaseState = new();
    private readonly object syncRoot = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BindHoldProbe(Func<bool> held, Func<long> generation)
    {
        if (Volatile.Read(ref releaseState.Released)) throw new ObjectDisposedException(nameof(MessageRowsCollection));
        isHeld = held ?? throw new ArgumentNullException(nameof(held));
        visibleGeneration = generation ?? throw new ArgumentNullException(nameof(generation));
    }

    // The public ItemsSource can outlive its view-model. Release its rows,
    // owner-backed probes and subscribers after the existing owner joins.
    internal void ReleaseForOwnerDisposal()
    {
        Volatile.Write(ref releaseState.Released, true);
        Volatile.Write(ref staged, []);
        isHeld = static () => true;
        visibleGeneration = static () => long.MinValue;
        CollectionChanged = null;
        PropertyChanged = null;
        pendingReset = false;
    }

    private (MessageRowViewModel[] Rows, long Generation) CaptureSnapshot()
    {
        var generation = visibleGeneration();
        if (isHeld()) return ([], generation);
        var rows = Volatile.Read(ref staged);
        return isHeld() || visibleGeneration() != generation
            ? ([], generation) : (rows, generation);
    }

    private MessageRowViewModel[] Snapshot => CaptureSnapshot().Rows;

    public int Count => Snapshot.Length;
    public MessageRowViewModel this[int index] => Snapshot[index];
    public int IndexOf(MessageRowViewModel row) => Array.IndexOf(Snapshot, row);
    public bool Contains(MessageRowViewModel row) => Array.IndexOf(Snapshot, row) >= 0;
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => syncRoot;
    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("The visible mailbox is read-only.");
    }
    int IList.Add(object? value) => throw new NotSupportedException("The visible mailbox is read-only.");
    void IList.Clear() => throw new NotSupportedException("The visible mailbox is read-only.");
    bool IList.Contains(object? value) => value is MessageRowViewModel row && Contains(row);
    int IList.IndexOf(object? value) => value is MessageRowViewModel row ? IndexOf(row) : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException("The visible mailbox is read-only.");
    void IList.Remove(object? value) => throw new NotSupportedException("The visible mailbox is read-only.");
    void IList.RemoveAt(int index) => throw new NotSupportedException("The visible mailbox is read-only.");
    void ICollection.CopyTo(Array array, int index)
    {
        var (rows, generation) = CaptureSnapshot();
        Array.Copy(rows, 0, array, index, rows.Length);
        if (visibleGeneration() != generation)
            throw new InvalidOperationException("The message view changed while copying rows.");
    }
    public IEnumerator<MessageRowViewModel> GetEnumerator()
    {
        var (rows, generation) = CaptureSnapshot();
        return new RevocableEnumerator(rows, generation, visibleGeneration, isHeld, releaseState);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class RevocableEnumerator : IEnumerator<MessageRowViewModel>
    {
        private MessageRowViewModel[]? rows;
        private Func<long>? generation;
        private Func<bool>? held;
        private readonly long admittedGeneration;
        private readonly OwnerReleaseState releaseState;
        private int index = -1;

        internal RevocableEnumerator(
            MessageRowViewModel[] rows, long admittedGeneration,
            Func<long> generation, Func<bool> held, OwnerReleaseState releaseState)
        {
            this.rows = rows;
            this.admittedGeneration = admittedGeneration;
            this.generation = generation;
            this.held = held;
            this.releaseState = releaseState;
        }

        private bool OwnsRows() => !Volatile.Read(ref releaseState.Released) &&
            rows is not null && held is { } hold &&
            generation is { } current && !hold() && current() == admittedGeneration;

        public MessageRowViewModel Current =>
            OwnsRows() && rows is { } currentRows &&
                index >= 0 && index < currentRows.Length
                ? currentRows[index]
                : throw new InvalidOperationException("The message view changed during enumeration.");

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (!OwnsRows() || rows is not { } currentRows) return false;
            index++;
            return index < currentRows.Length && OwnsRows();
        }

        public void Reset() =>
            throw new NotSupportedException();

        public void Dispose()
        {
            rows = null;
            generation = null;
            held = null;
        }
    }

    internal int StagedCount => Volatile.Read(ref staged).Length;
    internal bool StagedContains(MessageRowViewModel row) =>
        Volatile.Read(ref staged).Any(candidate => ReferenceEquals(candidate, row));

    internal void ReplaceAll(IReadOnlyList<MessageRowViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (Volatile.Read(ref releaseState.Released)) return;
        Volatile.Write(ref staged, rows.ToArray());
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void Clear() => ReplaceAll([]);

    internal void Add(MessageRowViewModel row)
    {
        if (Volatile.Read(ref releaseState.Released)) return;
        var old = Volatile.Read(ref staged);
        var next = new MessageRowViewModel[old.Length + 1];
        Array.Copy(old, next, old.Length);
        next[^1] = row;
        Volatile.Write(ref staged, next);
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void Insert(int index, MessageRowViewModel row)
    {
        if (Volatile.Read(ref releaseState.Released)) return;
        var old = Volatile.Read(ref staged);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (index > old.Length) throw new ArgumentOutOfRangeException(nameof(index));
        var next = new MessageRowViewModel[old.Length + 1];
        Array.Copy(old, 0, next, 0, index);
        next[index] = row;
        Array.Copy(old, index, next, index + 1, old.Length - index);
        Volatile.Write(ref staged, next);
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void NotifyVisibleStateChanged()
    {
        if (Volatile.Read(ref releaseState.Released)) return;
        if (notifying != 0)
        {
            pendingReset = true;
            return;
        }
        ExceptionDispatchInfo? firstFailure = null;
        var deliveries = 0;
        do
        {
            pendingReset = false;
            notifying++;
            try
            {
                DeliverPropertyChanged(nameof(Count));
                DeliverPropertyChanged("Item[]");
                DeliverCollectionReset();
            }
            finally
            {
                notifying--;
            }
            deliveries++;
            if (deliveries == 16 && pendingReset)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(new InvalidOperationException(
                    "The message view changed repeatedly during notification."));
                pendingReset = false;
            }
        } while (pendingReset);
        firstFailure?.Throw();

        void DeliverPropertyChanged(string name)
        {
            var args = new PropertyChangedEventArgs(name);
            foreach (var handler in PropertyChanged?.GetInvocationList() ?? [])
            {
                try { ((PropertyChangedEventHandler)handler)(this, args); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }
        }

        void DeliverCollectionReset()
        {
            var args = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset);
            foreach (var handler in CollectionChanged?.GetInvocationList() ?? [])
            {
                try { ((NotifyCollectionChangedEventHandler)handler)(this, args); }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }
        }
    }
}
