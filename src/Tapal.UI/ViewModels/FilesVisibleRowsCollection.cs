using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.ExceptionServices;

namespace Tapal.App.ViewModels;

/// <summary>
/// A stable, read-only Files presentation. Producer rows are staged as one
/// complete array; a content hold masks all new reads before notifications.
/// Reset observers may reenter and reserve a newer hold. That new state wins
/// immediately, while nested Reset notifications are delivered after the
/// current notification finishes.
/// </summary>
public sealed class FilesVisibleRowsCollection : IReadOnlyList<AttachmentMemoryItemViewModel>, IList,
    INotifyCollectionChanged, INotifyPropertyChanged
{
    private AttachmentMemoryItemViewModel[] staged = [];
    private Func<bool> isHeld = static () => false;
    private Func<long> visibleGeneration = static () => 0;
    private int notifying;
    private bool pendingReset;
    private Func<bool>? pendingResetContinuation;
    private long notificationIntent;
    internal Func<bool>? NotificationContinuation { get; private set; }
    private bool released;
    private readonly object syncRoot = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void BindHoldProbe(Func<bool> held, Func<long> generation)
    {
        if (released) throw new ObjectDisposedException(nameof(FilesVisibleRowsCollection));
        isHeld = held ?? throw new ArgumentNullException(nameof(held));
        visibleGeneration = generation ?? throw new ArgumentNullException(nameof(generation));
    }

    // The public ItemsSource can outlive its view-model. Drop both row custody
    // and VM-capturing probes after the owner has joined every producer.
    internal void ReleaseForOwnerDisposal()
    {
        released = true;
        Volatile.Write(ref staged, []);
        isHeld = static () => true;
        visibleGeneration = static () => long.MinValue;
        CollectionChanged = null;
        PropertyChanged = null;
        pendingReset = false;
        pendingResetContinuation = null;
        NotificationContinuation = null;
    }

    private (AttachmentMemoryItemViewModel[] Rows, long Generation) CaptureSnapshot()
    {
        var generation = visibleGeneration();
        if (isHeld()) return ([], generation);
        var rows = Volatile.Read(ref staged);
        return isHeld() || visibleGeneration() != generation
            ? ([], generation) : (rows, generation);
    }

    private AttachmentMemoryItemViewModel[] Snapshot => CaptureSnapshot().Rows;

    public int Count => Snapshot.Length;
    public AttachmentMemoryItemViewModel this[int index] => Snapshot[index];
    public int IndexOf(AttachmentMemoryItemViewModel row) => Array.IndexOf(Snapshot, row);
    public bool Contains(AttachmentMemoryItemViewModel row) => Array.IndexOf(Snapshot, row) >= 0;
    bool IList.IsFixedSize => true;
    bool IList.IsReadOnly => true;
    bool ICollection.IsSynchronized => false;
    object ICollection.SyncRoot => syncRoot;
    object? IList.this[int index]
    {
        get => this[index];
        set => throw new NotSupportedException("The visible Files is read-only.");
    }
    int IList.Add(object? value) => throw new NotSupportedException("The visible Files is read-only.");
    void IList.Clear() => throw new NotSupportedException("The visible Files is read-only.");
    bool IList.Contains(object? value) => value is AttachmentMemoryItemViewModel row && Contains(row);
    int IList.IndexOf(object? value) => value is AttachmentMemoryItemViewModel row ? IndexOf(row) : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException("The visible Files is read-only.");
    void IList.Remove(object? value) => throw new NotSupportedException("The visible Files is read-only.");
    void IList.RemoveAt(int index) => throw new NotSupportedException("The visible Files is read-only.");
    void ICollection.CopyTo(Array array, int index)
    {
        var (rows, generation) = CaptureSnapshot();
        Array.Copy(rows, 0, array, index, rows.Length);
        if (visibleGeneration() != generation)
            throw new InvalidOperationException("The Files view changed while copying rows.");
    }
    public IEnumerator<AttachmentMemoryItemViewModel> GetEnumerator()
    {
        var (rows, generation) = CaptureSnapshot();
        return new RevocableEnumerator(rows, generation, visibleGeneration, isHeld);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class RevocableEnumerator : IEnumerator<AttachmentMemoryItemViewModel>
    {
        private AttachmentMemoryItemViewModel[]? rows;
        private Func<long>? generation;
        private Func<bool>? held;
        private readonly long admittedGeneration;
        private int index = -1;

        internal RevocableEnumerator(
            AttachmentMemoryItemViewModel[] rows, long admittedGeneration,
            Func<long> generation, Func<bool> held)
        {
            this.rows = rows;
            this.admittedGeneration = admittedGeneration;
            this.generation = generation;
            this.held = held;
        }

        private bool OwnsRows() => rows is not null && held is { } hold &&
            generation is { } current && !hold() && current() == admittedGeneration;

        public AttachmentMemoryItemViewModel Current =>
            OwnsRows() && rows is { } currentRows &&
                index >= 0 && index < currentRows.Length
                ? currentRows[index]
                : throw new InvalidOperationException("The Files view changed during enumeration.");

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
    internal bool StagedContains(AttachmentMemoryItemViewModel row) =>
        Volatile.Read(ref staged).Any(candidate => ReferenceEquals(candidate, row));

    internal void ReplaceAll(IReadOnlyList<AttachmentMemoryItemViewModel> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (released) return;
        Volatile.Write(ref staged, rows.ToArray());
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void Clear() => ReplaceAll([]);

    internal void Add(AttachmentMemoryItemViewModel row)
    {
        if (released) return;
        var old = Volatile.Read(ref staged);
        var next = new AttachmentMemoryItemViewModel[old.Length + 1];
        Array.Copy(old, next, old.Length);
        next[^1] = row;
        Volatile.Write(ref staged, next);
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void Insert(int index, AttachmentMemoryItemViewModel row)
    {
        if (released) return;
        var old = Volatile.Read(ref staged);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (index > old.Length) throw new ArgumentOutOfRangeException(nameof(index));
        var next = new AttachmentMemoryItemViewModel[old.Length + 1];
        Array.Copy(old, 0, next, 0, index);
        next[index] = row;
        Array.Copy(old, index, next, index + 1, old.Length - index);
        Volatile.Write(ref staged, next);
        if (!isHeld()) NotifyVisibleStateChanged();
    }

    internal void NotifyVisibleStateChanged() => NotifyVisibleStateChanged(null, null);

    internal void NotifyVisibleStateChanged(Func<bool>? continuation) => NotifyVisibleStateChanged(continuation, null);

    internal void NotifyVisibleStateChanged(Func<bool>? continuation, Action<Exception>? retainFailure)
    {
        var intent = ++notificationIntent;
        if (notifying != 0 || continuation?.Invoke() == false)
        {
            pendingReset = true;
            pendingResetContinuation = continuation;
            return;
        }
        ExceptionDispatchInfo? firstFailure = null;
        var deliveries = 0;
        do
        {
            bool Current() => continuation is null ||
                notificationIntent == intent && continuation();
            if (!Current()) break;
            pendingReset = false;
            var priorContinuation = NotificationContinuation;
            NotificationContinuation = continuation is null ? null : Current;
            notifying++;
            var delivered = false;
            try
            {
                DeliverPropertyChanged(nameof(Count));
                if (Current()) DeliverPropertyChanged("Item[]");
                if (Current()) DeliverCollectionReset();
                delivered = Current();
            }
            finally
            {
                if ((!Current() || continuation is not null && !delivered) && !pendingReset)
                {
                    pendingReset = true;
                    pendingResetContinuation = continuation;
                }
                notifying--;
                NotificationContinuation = priorContinuation;
            }
            deliveries++;
            if (deliveries == 16 && pendingReset)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(new InvalidOperationException(
                    "The Files view changed repeatedly during notification."));
                if (continuation is null) pendingReset = false;
                break;
            }
            if (pendingReset)
            {
                // A nested request retains its own continuation. Revoked A
                // cannot acknowledge B, and a live B gets the bounded replay.
                continuation = pendingResetContinuation;
                intent = notificationIntent;
                if (continuation?.Invoke() == false) break;
            }

            void DeliverPropertyChanged(string name)
            {
                var args = new PropertyChangedEventArgs(name);
                foreach (var handler in PropertyChanged?.GetInvocationList() ?? [])
                {
                    if (!Current()) return;
                    try { ((PropertyChangedEventHandler)handler)(this, args); }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        RetainFailure(exception);
                        firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                    }
                    catch (Exception exception) when (retainFailure is not null)
                    {
                        RetainFailure(exception);
                        throw;
                    }
                }
            }

            void DeliverCollectionReset()
            {
                var args = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset);
                foreach (var handler in CollectionChanged?.GetInvocationList() ?? [])
                {
                    if (!Current()) return;
                    try { ((NotifyCollectionChangedEventHandler)handler)(this, args); }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        RetainFailure(exception);
                        firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                    }
                    catch (Exception exception) when (retainFailure is not null)
                    {
                        RetainFailure(exception);
                        throw;
                    }
                }
            }
        } while (pendingReset);
        firstFailure?.Throw();

        void RetainFailure(Exception error)
        {
            // The reached owned producer records its first error before a
            // later excluded subscriber fault. This sink has no authority to
            // change dispatch, debt, or replace the original callback error.
            try { retainFailure?.Invoke(error); }
            catch (Exception) { }
        }
    }
}
