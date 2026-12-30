using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Security;

namespace Tapal.Platform;

/// <summary>
/// The actual producer and physical resources of one selected existing-key read.
/// Retain this object in the caller's physical loan before calling ReadAsync.
/// Reading a value does not prove native/helper retirement.
/// </summary>
public sealed partial class PlatformSecretReadOperation : IAsyncDisposable,
    IConditionalSecureStorageObservation, IConditionalSecureStorageRemoval
{
    private const int MaximumResources = 8;
    private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
    private readonly object gate = new();
    private readonly Resource?[] resources = new Resource?[MaximumResources];
    private readonly string name;
    private readonly Func<PlatformSecretReadOperation, string, CancellationToken, Task<string?>> read;
    private readonly Action<PlatformSecretReadOperation, Task> confirmPhysicalRetirement;
    private int resourceCount;
    private Task<string?>? result;
    private Task? producer;
    private Task? physicalClose;
    private Exception? bodyFailure;
    private Exception? producerRestorationFailure;
    private bool actualPhysicalCleanupProduced;
    private readonly ISecretStore? observedStore;
    private readonly Func<ConditionalRemovalObservation, string, Action, PlatformSecretReadOperation>? reserveRemoval;
    private ConditionalRemovalObservation? observedEntry;
    private bool removalReserved;
    private readonly ConditionalRemovalObservation? removalEntry;
    private string? expectedRemovalValue;
    private Action? requireRemovalCurrent;
    private SecureStorageRemovalResult? actualRemovalResult;

    internal PlatformSecretReadOperation(string name,
        Func<PlatformSecretReadOperation, string, CancellationToken, Task<string?>> actualRead,
        Action<PlatformSecretReadOperation, Task> actualRetirementConfirmation,
        PlatformHistoricalKeyInputBudget? mutableInputBudget = null,
        ISecretStore? actualObservedStore = null,
        Func<ConditionalRemovalObservation, string, Action, PlatformSecretReadOperation>? actualRemovalReservation = null,
        ConditionalRemovalObservation? actualRemovalEntry = null,
        string? actualExpectedRemovalValue = null, Action? actualRequireRemovalCurrent = null)
    {
        this.name = name;
        read = actualRead;
        confirmPhysicalRetirement = actualRetirementConfirmation;
        InitializeMutableCompletion(mutableInputBudget);
        observedStore = actualObservedStore;
        reserveRemoval = actualRemovalReservation;
        removalEntry = actualRemovalEntry;
        expectedRemovalValue = actualExpectedRemovalValue;
        requireRemovalCurrent = actualRequireRemovalCurrent;
        if ((observedStore is null) != (reserveRemoval is null) ||
            (removalEntry is null) != (expectedRemovalValue is null) ||
            (removalEntry is null) != (requireRemovalCurrent is null) ||
            (mutableInputBudget is not null && (reserveRemoval is not null || removalEntry is not null)))
            throw new InvalidOperationException("The conditional secret observation is not bound to its actual owner.");
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken)
    {
        if (mutableBudget is not null) throw InvalidMutableInput();
        if (HasConditionalRemoval)
            throw new InvalidOperationException("The witnessed removal must use its declared removal producer.");
        return ReadAdmittedAsync(cancellationToken);
    }

    internal Task<string?> ReadObservedAsync(CancellationToken cancellationToken) =>
        JoinActualResultAsync(ReadAsync(cancellationToken));

    private async Task<string?> JoinActualResultAsync(Task<string?> actualResult)
    {
        Task actualProducer;
        lock (gate) actualProducer = producer ?? throw new InvalidOperationException("The actual read producer is unavailable.");
        // The value promise may settle just before its actual producer returns.
        // Join that exact producer before exposing an observation for removal.
        await actualProducer.ConfigureAwait(false);
        return await actualResult.ConfigureAwait(false);
    }

    public SecureStorageRemovalResult? ActualResult { get { lock (gate) return actualRemovalResult; } }

    public async Task<SecureStorageRemovalResult> RemoveAsync(CancellationToken cancellationToken)
    {
        if (!HasConditionalRemoval)
            throw new PlatformNotSupportedException("This actual read has no witnessed conditional removal producer.");
        await JoinActualResultAsync(ReadAdmittedAsync(cancellationToken)).ConfigureAwait(false);
        return ActualResult ?? throw new InvalidOperationException("The actual removal outcome is unconfirmed.");
    }

    IConditionalSecureStorageRemoval IConditionalSecureStorageObservation.ReserveRemoval(
        string expectedValue, Action requireCurrent) =>
        ReserveConditionalRemoval(observedStore, name, expectedValue, requireCurrent);

    internal IConditionalSecureStorageRemoval ReserveConditionalRemoval(ISecretStore? exactStore,
        string exactName, string expectedValue, Action requireCurrent)
    {
        ArgumentNullException.ThrowIfNull(expectedValue);
        ArgumentNullException.ThrowIfNull(requireCurrent);
        ConditionalRemovalObservation actual;
        Func<ConditionalRemovalObservation, string, Action, PlatformSecretReadOperation> factory;
        lock (gate)
        {
            factory = reserveRemoval ?? throw new PlatformNotSupportedException(
                "This backend has no qualified original-entry removal owner.");
            if (!ReferenceEquals(exactStore, observedStore) || !string.Equals(name, exactName, StringComparison.Ordinal) ||
                physicalClose is not null || removalReserved || mutableBudget is not null ||
                result is not { IsCompletedSuccessfully: true } || producer is not { IsCompletedSuccessfully: true })
                throw new InvalidOperationException("The original successful secret observation is stale or already consumed.");
            actual = observedEntry ?? throw new InvalidOperationException("No existing native entry was observed.");
            removalReserved = true; // One admission, not a native generation or a retry grant.
        }
        // Do not nest this operation lock with the provider's original registry.
        // The opaque immutable actual observation transfers to the retained child.
        return factory(actual, expectedValue, requireCurrent);
    }

    internal bool HasConditionalRemoval => removalEntry is not null;
    internal bool CanObserveConditionalRemoval => reserveRemoval is not null;
    internal void ObserveConditionalRemovalEntry(ReadOnlySpan<char> actualEncodedEntry)
    {
        lock (gate)
        {
            if (!OwnsActualProducerFrame() || reserveRemoval is null || observedEntry is not null)
                throw new InvalidOperationException("The actual native entry observation is unavailable.");
            observedEntry = new(this, observedStore!, name, new string(actualEncodedEntry));
        }
    }
    internal bool MatchesOriginalEncodedEntry(ReadOnlySpan<char> actualEncodedEntry) =>
        (removalEntry ?? throw new InvalidOperationException("The original native observation is unavailable."))
            .Matches(actualEncodedEntry);
    internal bool MatchesExpectedRemovalValue(string actualValue) =>
        HasConditionalRemoval && string.Equals(actualValue, expectedRemovalValue, StringComparison.Ordinal);
    internal void RequireConditionalRemovalCurrent(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        (requireRemovalCurrent ?? throw new InvalidOperationException("The original removal admission is unavailable."))();
        cancellationToken.ThrowIfCancellationRequested();
    }
    internal void RecordConditionalRemovalResult(SecureStorageRemovalResult actual)
    {
        lock (gate)
        {
            if (!OwnsActualProducerFrame() || !HasConditionalRemoval || actualRemovalResult is not null || !Enum.IsDefined(actual))
                throw new InvalidOperationException("The actual conditional removal receipt is unavailable.");
            actualRemovalResult = actual;
        }
    }

    internal sealed class ConditionalRemovalObservation
    {
        private readonly PlatformSecretReadOperation original;
        private readonly string encodedEntry;
        internal ISecretStore Store { get; }
        internal string Name { get; }
        internal ConditionalRemovalObservation(PlatformSecretReadOperation original, ISecretStore store,
            string name, string actualEncodedEntry)
        {
            if (!original.OwnsActualProducerFrame() || original.reserveRemoval is null ||
                !ReferenceEquals(store, original.observedStore) || !string.Equals(name, original.name, StringComparison.Ordinal))
                throw new InvalidOperationException("The native observation must come from its actual read producer.");
            this.original = original; Store = store; Name = name; encodedEntry = actualEncodedEntry;
        }
        internal void RequireActualReservation(ISecretStore store)
        {
            lock (original.gate)
                if (!ReferenceEquals(Store, store) || !ReferenceEquals(original.observedEntry, this) ||
                    !original.removalReserved || original.physicalClose is not null ||
                    original.result is not { IsCompletedSuccessfully: true } ||
                    original.producer is not { IsCompletedSuccessfully: true })
                    throw new InvalidOperationException("The actual original observation reservation is unavailable.");
        }
        internal bool Matches(ReadOnlySpan<char> current) => current.SequenceEqual(encodedEntry.AsSpan());
    }

    private Task<string?> ReadAdmittedAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource<bool> start;
        Task<string?> retained;
        lock (gate)
        {
            if (physicalClose is not null || result is not null)
                throw new InvalidOperationException("The selected secret read is already admitted or closing.");
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Admission is memory-only. Neither public promise is published
            // until the linked frame and blocked actual bridge already exist.
            var frame = new ProducerFrame(this, currentProducer.Value);
            var actualProducer = ProduceAsync(start.Task, completion, frame, cancellationToken);
            result = retained = completion.Task;
            producer = actualProducer;
        }
        start.TrySetResult(true);
        return retained;
    }

    private async Task ProduceAsync(Task start, TaskCompletionSource<string?> completion,
        ProducerFrame frame, CancellationToken cancellationToken)
    {
        string? value = null;
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false);
            currentProducer.Value = frame;
            frame.Active = true;
            value = await read(this, name, cancellationToken).ConfigureAwait(false);
            if (HasConditionalRemoval && (value is not null || ActualResult is null))
                throw new InvalidOperationException("The actual conditional removal producer has no confirmed result.");
            if (mutableBudget is not null)
            {
                // Historical backends finish the same producer into mutable output.
                // A non-null compatibility result would reveal an unconverted reader.
                if (value is not null) throw InvalidMutableInput();
                FinishMissingMutableOutputIfNeeded();
            }
        }
        catch (Exception error)
        {
            lock (gate) bodyFailure ??= error;
            first = error;
        }
        finally
        {
            frame.Active = false;
            try { currentProducer.Value = frame.Previous; }
            catch (Exception error)
            {
                // Keep context restoration debt separate from the earlier
                // provider A. The physical join cannot confirm this producer.
                lock (gate) producerRestorationFailure ??= error;
                first ??= error;
            }
        }
        // Admission, body and frame restoration all settle before publishing
        // the read result. No failed frame setup leaves an uncompleted promise.
        if (first is null) completion.TrySetResult(value);
        else completion.TrySetException(first);
    }

    internal Resource Reserve(Action<Resource> actualClose, Resource? prerequisite = null)
    {
        lock (gate)
        {
            // A closing caller still joins the already admitted actual producer;
            // it must not prevent that producer from recording newly returned resources.
            if (physicalClose is not null && !OwnsActualProducerFrame())
                throw new InvalidOperationException("The selected secret resource admission is closed.");
            if (resourceCount == MaximumResources)
                throw new InvalidOperationException("The selected secret read exceeds its finite physical resource limit.");
            var actual = new Resource(actualClose, prerequisite);
            resources[resourceCount++] = actual;
            return actual;
        }
    }

    // The reviewed mobile provider reserves its actual SDK group in memory and
    // retains it here before any SDK factory or native callback can begin.
    // This internal object reference is not a public provider capability grant.
    internal Resource ReserveActualPhysicalOwner(IAsyncDisposable exactOwner)
    {
        ArgumentNullException.ThrowIfNull(exactOwner);
        if (ReferenceEquals(exactOwner, this))
            throw new InvalidOperationException("A selected secret operation cannot own its own retirement.");
        lock (gate)
        {
            if (physicalClose is not null && !OwnsActualProducerFrame())
                throw new InvalidOperationException("The selected secret resource admission is closed.");
            if (resourceCount == MaximumResources)
                throw new InvalidOperationException("The selected secret read exceeds its finite physical resource limit.");
            var actual = new Resource(null, null, exactOwner);
            resources[resourceCount++] = actual;
            return actual;
        }
    }

    private bool OwnsActualProducerFrame()
    {
        for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
            if (frame.Active && ReferenceEquals(frame.Owner, this)) return true;
        return false;
    }

    public ValueTask DisposeAsync()
    {
        // Refuse genuine producer/ancestor recursion before consulting the cache.
        if (OwnsActualProducerFrame() || OwnsCurrentMutableOutputBorrow())
            throw new InvalidOperationException("The selected secret producer cannot join its own physical retirement.");
        TaskCompletionSource<bool>? start = null;
        Task retained;
        lock (gate)
        {
            if (physicalClose is null)
            {
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                physicalClose = start.Task;
            }
            retained = physicalClose;
        }
        if (start is not null) _ = CloseActualAsync(start, retained);
        return new(retained);
    }

    private async Task CloseActualAsync(TaskCompletionSource<bool> completion, Task retained)
    {
        try
        {
            // This genuine bridge catches provider A. It settles only after the
            // producer's finally, so historical A cannot masquerade as physical B.
            Task? actualProducer;
            lock (gate) actualProducer = producer;
            if (actualProducer is not null) await actualProducer.ConfigureAwait(false);
            Exception? first;
            lock (gate) first = producerRestorationFailure;
            for (var index = resourceCount - 1; index >= 0; index--)
            {
                try { await resources[index]!.JoinPhysicalRetirementAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            await RetireActualMutableOutputAsync().ConfigureAwait(false);
            lock (gate)
            {
                observedEntry = null;
                expectedRemovalValue = null;
                requireRemovalCurrent = null;
            }
            // Only this genuine close producer can admit the exact provider's
            // confirmation after every physical resource and mutable output settles.
            lock (gate) actualPhysicalCleanupProduced = true;
            confirmPhysicalRetirement(this, retained);
            completion.TrySetResult(true);
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private sealed class ProducerFrame(PlatformSecretReadOperation owner, ProducerFrame? previous)
    {
        internal PlatformSecretReadOperation Owner { get; } = owner;
        internal ProducerFrame? Previous { get; } = previous;
        internal volatile bool Active;
    }

    internal sealed class Resource(Action<Resource>? actualClose, Resource? prerequisite,
        IAsyncDisposable? actualPhysicalOwner = null)
    {
        private readonly object gate = new();
        private Task? physicalClose;
        // Keep the exact SDK group and its actual cached join task strongly held,
        // including a failed call/AsTask admission or an uncertain child close.
        private readonly IAsyncDisposable? physicalOwner = actualPhysicalOwner;
        private Task? actualOwnerRetirement;
        internal byte[]? Bytes;
        internal IntPtr Pointer;

        internal Task JoinPhysicalRetirementAsync()
        {
            TaskCompletionSource<bool>? start = null;
            Task retained;
            lock (gate)
            {
                if (physicalClose is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    physicalClose = start.Task;
                }
                retained = physicalClose;
            }
            if (start is not null) _ = CloseActualAsync(start);
            return retained;
        }

        private async Task CloseActualAsync(TaskCompletionSource<bool> completion)
        {
            try
            {
                // Native item release depends on the exact copied-content
                // retirement. A failed prerequisite keeps this actual item held.
                if (prerequisite is not null)
                    await prerequisite.JoinPhysicalRetirementAsync().ConfigureAwait(false);
                if (physicalOwner is not null)
                {
                    // The concrete provider group owns its cached real retirement
                    // before returning this ValueTask. Never block a native/UI
                    // thread through a synchronous Action or retry that close.
                    var actualJoin = physicalOwner.DisposeAsync();
                    actualOwnerRetirement = actualJoin.AsTask();
                    await actualOwnerRetirement.ConfigureAwait(false);
                }
                else
                {
                    actualClose!(this);
                }
                Bytes = null;
                Pointer = IntPtr.Zero;
                completion.TrySetResult(true);
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }
}
