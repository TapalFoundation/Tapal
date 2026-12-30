using System.Runtime.ExceptionServices;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed partial class AndroidKeyStoreSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedPhysicalReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedPhysicalReads = new(MaximumSelectedPhysicalReads);

    private PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    private PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget) =>
        ReservePhysicalRead(name, mutableBudget, null, null, null);

    private PlatformSecretReadOperation ReservePhysicalRemoval(
        PlatformSecretReadOperation.ConditionalRemovalObservation original, string expectedValue, Action requireCurrent)
    {
        original.RequireActualReservation(this);
        return ReservePhysicalRead(original.Name, null, original, expectedValue, requireCurrent);
    }

    private PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget,
        PlatformSecretReadOperation.ConditionalRemovalObservation? removalEntry,
        string? expectedRemovalValue, Action? requireRemovalCurrent)
    {
        ValidateName(name);
        ThrowIfDisposed();
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new PlatformNotSupportedException("The fixed Android registry requires its actual registry transaction owner.");
        lock (selectedPhysicalReadGate)
        {
            if (selectedPhysicalReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The Android selected secret read limit is held.");
            // This entire graph is memory-only. SDK work cannot start before
            // both this provider and the caller's real loan own the operation.
            mutableBudget?.ReserveKnownControls(1048576, 8192);
            var group = new SelectedReadGroup(this, name);
            var canObserve = mutableBudget is null && removalEntry is null;
            var actual = new PlatformSecretReadOperation(name, group.ReadAsync, ConfirmPhysicalReadRetirement, mutableBudget,
                canObserve ? this : null, canObserve ? ReservePhysicalRemoval : null,
                removalEntry, expectedRemovalValue, requireRemovalCurrent);
            actual.ReserveActualPhysicalOwner(group);
            selectedPhysicalReads.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalReadRetirement(PlatformSecretReadOperation actual, Task retained)
    {
        lock (selectedPhysicalReadGate)
        {
            actual.RequireActualProviderRetirement(retained);
            if (!selectedPhysicalReads.Contains(actual))
                throw new InvalidOperationException("The actual Android secret retirement is unconfirmed.");
            selectedPhysicalReads.Remove(actual);
        }
    }

    private sealed class SelectedReadGroup : IAsyncDisposable
    {
        private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
        private readonly object admissionGate = new();
        private readonly AndroidKeyStoreSecretStore store;
        private readonly string reservedName;
        private PlatformSecretReadOperation? actualOperation;
        private readonly AndroidSelectedSecretReadJni sdk;
        private readonly TaskCompletionSource<bool> physicalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<string?>? actualRead;
        private Task? physicalClose;
        private Exception? firstBodyFailure;
        private Exception? contextRetirementFailure;
        private bool processGateAcquired;

        internal SelectedReadGroup(AndroidKeyStoreSecretStore store, string name)
        {
            this.store = store;
            reservedName = name;
            sdk = new AndroidSelectedSecretReadJni(store.preferences, name, KeyAlias, PayloadVersion,
                error => { writeFailureRequiresRestart = true; return WriteFailure(error); });
        }

        internal Task<string?> ReadAsync(PlatformSecretReadOperation operation, string name,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> start;
            Task<string?> retained;
            lock (admissionGate)
            {
                if (actualRead is not null || physicalClose is not null)
                    throw new InvalidOperationException("The actual Android read is already admitted or closing.");
                if (!string.Equals(reservedName, name, StringComparison.Ordinal))
                    throw new InvalidOperationException("The actual Android read is bound to another secret name.");
                actualOperation = operation;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new ProducerFrame(this, currentProducer.Value);
                actualRead = retained = ProduceAsync(start.Task, frame, cancellationToken);
            }
            start.TrySetResult(true);
            return retained;
        }

        private async Task<string?> ProduceAsync(Task start, ProducerFrame frame, CancellationToken cancellationToken)
        {
            string? value = null;
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                store.ThrowIfDisposed();
                await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                processGateAcquired = true;
                store.ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                ThrowIfWriteFailed();
                // No await occurs inside the JNI leaf. Its exact local refs,
                // native copies and cached cleanup stay on this producer thread.
                if (actualOperation!.HasConditionalRemoval)
                    actualOperation.RequireConditionalRemovalCurrent(cancellationToken);
                value = sdk.Read(actualOperation!, cancellationToken);
            }
            catch (Exception error)
            {
                first = error;
                lock (admissionGate) firstBodyFailure ??= error;
            }
            finally
            {
                // Reserve and drive the real SDK cleanup while the common
                // operation's actual read frame still protects callback joins.
                try { sdk.CloseOnProducerThread(); }
                catch (Exception error) { first ??= error; }
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error)
                {
                    lock (admissionGate) contextRetirementFailure ??= error;
                    first ??= error;
                }
                // The gate is the dependent lower resource. Historical read A
                // does not make retirement fail; genuine SDK/context B does.
                var physicalRetirement = SettlePhysicalRetirement();
                first ??= physicalRetirement;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return value;
        }

        private Exception? SettlePhysicalRetirement()
        {
            try
            {
                sdk.RequirePhysicalRetirementCompleted();
                Exception? context;
                lock (admissionGate) context = contextRetirementFailure;
                if (context is not null) ExceptionDispatchInfo.Capture(context).Throw();
                if (processGateAcquired)
                {
                    Gate.Release();
                    processGateAcquired = false;
                }
                physicalCompletion.TrySetResult(true);
                return null;
            }
            catch (Exception error)
            {
                physicalCompletion.TrySetException(error);
                return error;
            }
        }

        public ValueTask DisposeAsync()
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && ReferenceEquals(frame.Owner, this))
                    throw new InvalidOperationException("The actual Android producer cannot join its own retirement.");
            Task? read;
            lock (admissionGate)
            {
                if (physicalClose is not null) return new(physicalClose);
                read = actualRead;
                physicalClose = physicalCompletion.Task;
            }
            if (read is null)
            {
                // An abandoned memory-only reservation has no JNI thread/refs.
                try { sdk.CloseOnProducerThread(); }
                catch (Exception) { /* The genuine cached SDK task stores B. */ }
                SettlePhysicalRetirement();
            }
            // An admitted producer always drives its own synchronous cleanup.
            // Do not move local-reference cleanup onto this joining thread or
            // wait for an encompassing operation/root/UI producer from a child.
            return new(physicalCompletion.Task);
        }

        private sealed class ProducerFrame(SelectedReadGroup owner, ProducerFrame? previous)
        {
            internal SelectedReadGroup Owner { get; } = owner;
            internal ProducerFrame? Previous { get; } = previous;
            internal volatile bool Active;
        }
    }
}
