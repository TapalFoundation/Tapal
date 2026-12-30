using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace Tapal.Platform;

/// <summary>One provider-issued name-bound creation and its actual physical retirement.</summary>
/// <remarks>Retain this operation before generating its candidate. Produced text is historical data.</remarks>
public sealed class PlatformSecretCreationOperation : IAsyncDisposable
{
    private const int MaximumResources = 32;
    private static readonly AsyncLocal<Frame?> current = new();
    private readonly object gate = new();
    private readonly Resource?[] resources = new Resource?[MaximumResources];
    private readonly string name;
    private readonly Func<PlatformSecretCreationOperation, string, string, CancellationToken, Task<string>> create;
    private readonly Action<PlatformSecretCreationOperation> confirm;
    private int count;
    private Task<string>? result;
    private Task? producer;
    private Frame? actualProducerFrame;
    private Task? close;
    private string? produced;
    private Exception? firstBodyFailure;
    private Exception? firstRetirementFailure;
    private Exception? producerRestorationFailure;

    internal PlatformSecretCreationOperation(string name,
        Func<PlatformSecretCreationOperation, string, string, CancellationToken, Task<string>> create,
        Action<PlatformSecretCreationOperation> confirm)
    {
        this.name = name;
        this.create = create;
        this.confirm = confirm;
    }

    public string? ActualProduced => Volatile.Read(ref produced);

    public Task<string> CreateAsync(string candidate, CancellationToken cancellationToken)
    {
        TaskCompletionSource start;
        Task<string> actualResult;
        lock (gate)
        {
            if (result is not null || close is not null)
                throw new InvalidOperationException("The selected secret creation is already admitted or closing.");
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, null, current.Value);
            var runner = ProduceAsync(start.Task, completion, frame, candidate, cancellationToken);
            actualProducerFrame = frame;
            result = actualResult = completion.Task;
            producer = runner;
        }
        start.TrySetResult();
        return actualResult;
    }

    private async Task ProduceAsync(Task start, TaskCompletionSource<string> completion,
        Frame frame, string candidate, CancellationToken cancellationToken)
    {
        Exception? first = null;
        string? value = null;
        try
        {
            await start.ConfigureAwait(false);
            current.Value = frame;
            frame.Active = true;
            value = await create(this, name, candidate, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { RecordBodyFailure(error); first = error; }
        finally
        {
            frame.Active = false;
            try { current.Value = frame.Previous; }
            catch (Exception error)
            {
                lock (gate) producerRestorationFailure ??= error;
                RecordRetirementFailure(error); first ??= error;
            }
        }
        if (first is null) completion.TrySetResult(value!);
        else completion.TrySetException(first);
    }

    internal void ObserveProduced(string actual)
    {
        // Only the actual private provider producer calls this at its known boundary.
        Interlocked.CompareExchange(ref produced, actual, null);
    }

    internal void RecordBodyFailure(Exception error) { lock (gate) firstBodyFailure ??= error; }
    internal void RecordRetirementFailure(Exception error) { lock (gate) firstRetirementFailure ??= error; }

    internal Resource Reserve(Func<Resource, ValueTask> retire, Resource? prerequisite = null, bool lower = false)
    {
        lock (gate)
        {
            if (close is not null && !OwnsActualProducerFrame())
                throw new InvalidOperationException("Selected creation resource admission is closed.");
            if (count == MaximumResources)
                throw new InvalidOperationException("The selected creation resource limit is held.");
            var actual = new Resource(this, retire, prerequisite, lower);
            resources[count++] = actual;
            return actual;
        }
    }

    internal Resource RetainActual(IAsyncDisposable actual, Resource? prerequisite = null, bool lower = false)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (ReferenceEquals(actual, this))
            throw new InvalidOperationException("A selected creation cannot own its own close.");
        return Reserve(_ => actual.DisposeAsync(), prerequisite, lower);
    }

    private bool OwnsCurrentFrame(Resource? exact = null)
    {
        for (var frame = current.Value; frame is not null; frame = frame.Previous)
            if (frame.Active && ReferenceEquals(frame.Owner, this) &&
                (exact is null || ReferenceEquals(frame.Resource, exact))) return true;
        return false;
    }

    private bool OwnsActualProducerFrame()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Previous)
            if (frame.Active && ReferenceEquals(frame, actualProducerFrame)) return true;
        return false;
    }

    private async Task JoinHigherResourcesAsync(Resource actualLower)
    {
        // This graph contains the actual higher child slots; it never joins
        // the encompassing creation producer, caller loan or generated buffer.
        int actualCount;
        Exception? first;
        lock (gate) { actualCount = count; first = producerRestorationFailure; }
        // This genuine producer's known restoration B is negative debt only.
        // It cannot release the lower native exclusion after higher attempts.
        for (var index = actualCount - 1; index >= 0; index--)
        {
            Resource child;
            lock (gate) child = resources[index]!;
            if (ReferenceEquals(child, actualLower) || child.IsLower) continue;
            try { await child.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { RecordRetirementFailure(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    public ValueTask DisposeAsync()
    {
        if (OwnsCurrentFrame())
            throw new InvalidOperationException("The selected creation producer cannot join its own physical retirement.");
        TaskCompletionSource start;
        Task retained;
        lock (gate)
        {
            if (close is not null) return new(close);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frame = new Frame(this, null, current.Value);
            var runner = CloseAsync(start.Task, completion, frame);
            // Keep the actual runner and resources behind this cached task.
            retained = close = completion.Task;
            closeRunner = runner;
        }
        start.TrySetResult();
        return new(retained);
    }

    private Task? closeRunner;

    private async Task CloseAsync(Task start, TaskCompletionSource completion, Frame frame)
    {
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false);
            current.Value = frame;
            frame.Active = true;
            Task? actualProducer;
            lock (gate) actualProducer = producer;
            if (actualProducer is not null) await actualProducer.ConfigureAwait(false);
            int actualCount;
            lock (gate) actualCount = count;
            for (var index = actualCount - 1; index >= 0; index--)
            {
                Resource actual;
                lock (gate) actual = resources[index]!;
                try { await actual.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordRetirementFailure(error); first ??= error; }
            }
        }
        catch (Exception error) { RecordRetirementFailure(error); first ??= error; }
        finally
        {
            frame.Active = false;
            try { current.Value = frame.Previous; }
            catch (Exception error) { RecordRetirementFailure(error); first ??= error; }
        }
        lock (gate) first = firstRetirementFailure ?? first;
        if (first is not null) { completion.TrySetException(first); return; }
        // Only this private real close runner can issue the provider callback.
        try { confirm(this); completion.TrySetResult(); }
        catch (Exception error)
        {
            // Provider confirmation is memory-only. Keep the actual operation
            // strongly registered on failed bookkeeping; physical resources are closed.
            RecordRetirementFailure(error);
            completion.TrySetException(error);
        }
    }

    internal sealed class Resource : IAsyncDisposable
    {
        private readonly PlatformSecretCreationOperation owner;
        private readonly Func<Resource, ValueTask> retire;
        private readonly Resource? prerequisite;
        internal readonly bool IsLower;
        private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task runner;
        private readonly Frame closeFrame;
        private readonly InvalidOperationException uncertainFactory = new("A selected SDK factory did not expose its actual physical retirement.");
        private Exception? factoryFailure;
        private Exception? restorationFailure;
        internal object? Actual;
        internal byte[]? Bytes;
        internal IntPtr Pointer;
        internal GCHandle Pin;

        internal Resource(PlatformSecretCreationOperation owner, Func<Resource, ValueTask> retire, Resource? prerequisite, bool lower)
        {
            this.owner = owner;
            this.retire = retire;
            this.prerequisite = prerequisite;
            IsLower = lower;
            closeFrame = new Frame(owner, this, current.Value);
            runner = CloseAsync(); // blocked actual producer retained before any factory
        }

        // The enclosing operation owns this slot before the SDK constructor.
        // Failed return is conservatively held; null is never a release receipt.
        internal T ProduceSdk<T>(Func<T> factory, Action<T>? observeKnownReturn = null) where T : class
        {
            var frame = new Frame(owner, this, current.Value);
            Exception? first = null;
            try
            {
                current.Value = frame;
                frame.Active = true;
                Actual = factory();
                // Exact private status/winner observation follows plain actual
                // adoption and precedes any fallible context restoration.
                observeKnownReturn?.Invoke((T)Actual);
            }
            catch (Exception error) { factoryFailure ??= error; owner.RecordBodyFailure(error); first = error; }
            finally
            {
                frame.Active = false;
                try { current.Value = frame.Previous; }
                catch (Exception error) { restorationFailure ??= error; owner.RecordRetirementFailure(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return (T)Actual!;
        }

        // Used only for the source-qualified managed StreamWriter/SafeFileHandle
        // constructors over an already-owned file, which acquire no extra native owner.
        internal T ProduceManaged<T>(Func<T> factory) where T : class
        {
            var frame = new Frame(owner, this, current.Value);
            Exception? first = null;
            try { current.Value = frame; frame.Active = true; Actual = factory(); }
            catch (Exception error) { owner.RecordBodyFailure(error); first = error; }
            finally
            {
                frame.Active = false;
                try { current.Value = frame.Previous; }
                catch (Exception error) { restorationFailure ??= error; owner.RecordRetirementFailure(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return (T)Actual!;
        }

        internal void RequireNotCurrentRetirement()
        {
            if (owner.OwnsCurrentFrame(this))
                throw new InvalidOperationException("An actual creation child cannot join its own retirement.");
            if (IsLower && owner.OwnsActualProducerFrame())
                throw new InvalidOperationException("The actual creation producer cannot close its lower exclusion.");
        }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentRetirement();
            start.TrySetResult();
            return new(completion.Task);
        }

        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await start.Task.ConfigureAwait(false);
                current.Value = closeFrame;
                closeFrame.Active = true;
                if (IsLower) await owner.JoinHigherResourcesAsync(this).ConfigureAwait(false);
                if (prerequisite is not null) await prerequisite.DisposeAsync().ConfigureAwait(false);
                if (factoryFailure is not null && Actual is null) throw uncertainFactory;
                await retire(this).ConfigureAwait(false);
                if (restorationFailure is not null) ExceptionDispatchInfo.Capture(restorationFailure).Throw();
            }
            catch (Exception error) { owner.RecordRetirementFailure(error); first = error; }
            finally
            {
                closeFrame.Active = false;
                try { current.Value = closeFrame.Previous; }
                catch (Exception error) { owner.RecordRetirementFailure(error); first ??= error; }
            }
            if (first is null)
            {
                Actual = null; Bytes = null; Pointer = IntPtr.Zero;
                completion.TrySetResult();
            }
            else completion.TrySetException(first);
        }
    }

    private sealed class Frame(PlatformSecretCreationOperation owner, Resource? resource, Frame? previous)
    {
        internal readonly PlatformSecretCreationOperation Owner = owner;
        internal readonly Resource? Resource = resource;
        internal readonly Frame? Previous = previous;
        internal bool Active;
    }
}
