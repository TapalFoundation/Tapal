using System.Runtime.ExceptionServices;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed partial class AndroidKeyStoreSecretStore
{
    private const int MaximumSelectedPhysicalCreations = 64;
    private readonly object selectedCreationGate = new();
    private readonly HashSet<PlatformSecretCreationOperation> selectedCreations = new(MaximumSelectedPhysicalCreations);

    private PlatformSecretCreationOperation ReservePhysicalCreation(string name)
    {
        ValidateName(name);
        ThrowIfDisposed();
        RejectRegistryMutation(name);
        lock (selectedCreationGate)
        {
            if (selectedCreations.Count == MaximumSelectedPhysicalCreations)
                throw new InvalidOperationException("The Android selected secret creation limit is held.");
            var group = new SelectedCreationGroup(this, name);
            var actual = new PlatformSecretCreationOperation(name, group.CreateAsync, ConfirmPhysicalCreationRetirement);
            // The exact group owns the real process gate. Common's genuine
            // higher-child/context barrier must succeed before this lower slot.
            actual.RetainActual(group, lower: true);
            selectedCreations.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalCreationRetirement(PlatformSecretCreationOperation actual)
    {
        lock (selectedCreationGate)
        {
            if (!selectedCreations.Contains(actual))
                throw new InvalidOperationException("The actual Android creation retirement is unconfirmed.");
            selectedCreations.Remove(actual);
        }
    }

    private sealed class SelectedCreationGroup : IAsyncDisposable
    {
        private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
        private readonly object admissionGate = new();
        private readonly AndroidKeyStoreSecretStore store;
        private readonly string reservedName;
        private readonly ActualAttachedWorker worker;
        private Task<string>? actualCreation;
        private Task? physicalClose;
        private Task? closeRunner;
        private Exception? firstRetirementFailure;
        private bool processGateAcquired;
        private string? actualProduced;

        internal SelectedCreationGroup(AndroidKeyStoreSecretStore store, string name)
        {
            this.store = store;
            reservedName = name;
            // Pure memory-only leaf/worker graphs, delegates, receivers and
            // cached cleanup slots exist before the caller can start effects.
            worker = new(this, new AndroidSelectedSecretReadJni(store.preferences, name, KeyAlias, PayloadVersion),
                new AndroidSelectedSecretCreationJni(store.preferences, name, KeyAlias, PayloadVersion));
        }

        internal Task<string> CreateAsync(PlatformSecretCreationOperation operation, string name,
            string candidate, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            TaskCompletionSource<bool> start;
            Task<string> retained;
            lock (admissionGate)
            {
                if (actualCreation is not null || physicalClose is not null)
                    throw new InvalidOperationException("The actual Android creation is already admitted or closing.");
                if (!string.Equals(reservedName, name, StringComparison.Ordinal))
                    throw new InvalidOperationException("The actual Android creation is bound to another name.");
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new ProducerFrame(this, currentProducer.Value);
                actualCreation = retained = ProduceAsync(start.Task, frame, operation, candidate, cancellationToken);
            }
            start.TrySetResult(true);
            return retained;
        }

        private async Task<string> ProduceAsync(Task start, ProducerFrame frame,
            PlatformSecretCreationOperation operation, string candidate, CancellationToken cancellationToken)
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
                worker.Start(operation, candidate);
                value = await worker.Result.ConfigureAwait(false);
            }
            catch (Exception error) { operation.RecordBodyFailure(error); first = error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error) { RecordRetirementFailure(error); operation.RecordRetirementFailure(error); first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return value!;
        }

        private void ObserveProduced(PlatformSecretCreationOperation operation, string actual)
        {
            actualProduced = actual;
            operation.ObserveProduced(actual);
        }

        private static Exception ClassifyUncertainWrite(Exception error)
        {
            writeFailureRequiresRestart = true;
            return WriteFailure(error);
        }

        private void RecordRetirementFailure(Exception error)
        {
            lock (admissionGate) firstRetirementFailure ??= error;
        }

        public ValueTask DisposeAsync()
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && ReferenceEquals(frame.Owner, this))
                    throw new InvalidOperationException("The actual Android creation producer cannot join its own retirement.");
            worker.RequireNotCurrentWorker();
            TaskCompletionSource<bool>? start = null;
            Task retained;
            lock (admissionGate)
            {
                if (physicalClose is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    closeRunner = CloseAsync(start.Task, completion);
                    physicalClose = completion.Task;
                }
                retained = physicalClose;
            }
            start?.TrySetResult(true);
            return new(retained);
        }

        private async Task CloseAsync(Task start, TaskCompletionSource<bool> completion)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                Task<string>? producer;
                lock (admissionGate) producer = actualCreation;
                if (producer is not null)
                    try { await producer.ConfigureAwait(false); } catch (Exception) { /* historical A; exact physical B is separate */ }
                lock (admissionGate) first = firstRetirementFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                await worker.JoinPhysicalRetirementAsync().ConfigureAwait(false);
                lock (admissionGate) first = firstRetirementFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                // Actual JNI/cached native close, context, owned detach and
                // real Thread.Join have succeeded before this lower release.
                if (processGateAcquired)
                {
                    Gate.Release();
                    processGateAcquired = false;
                }
            }
            catch (Exception error) { RecordRetirementFailure(error); first ??= error; }
            if (first is null) completion.TrySetResult(true);
            else completion.TrySetException(first);
        }

        private sealed class ActualAttachedWorker
        {
            private readonly SelectedCreationGroup group;
            private readonly AndroidSelectedSecretReadJni read;
            private readonly AndroidSelectedSecretCreationJni creation;
            private readonly ThreadStart entry;
            private readonly TaskCompletionSource<string> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> physical = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly InvalidOperationException uncertainStart = new("The actual Android worker startup is unconfirmed.");
            private readonly ProducerFrame workerFrame;
            private PlatformSecretCreationOperation? operation;
            private string? candidate;
            private string? produced;
            private Thread? thread;
            private Exception? startupFailure;
            private Exception? firstPhysicalFailure;
            private bool startAttempted;
            private bool startReturned;
            private bool joinStarted;
            private bool readAdmitted;

            internal ActualAttachedWorker(SelectedCreationGroup group, AndroidSelectedSecretReadJni read,
                AndroidSelectedSecretCreationJni creation)
            {
                this.group = group;
                this.read = read;
                this.creation = creation;
                workerFrame = new(group, previous: null);
                entry = Run;
            }

            internal Task<string> Result => result.Task;

            internal void Start(PlatformSecretCreationOperation actual, string value)
            {
                operation = actual;
                candidate = value;
                workerFrame.Previous = currentProducer.Value;
                // CurrentRuntime only borrows the configured live VM; no
                // attachment or SDK peer is created on this caller thread.
                creation.CaptureRuntime();
                thread = new Thread(entry);
                thread.IsBackground = true;
                startAttempted = true;
                try
                {
                    thread.Start();
                    startReturned = true;
                }
                catch (Exception error)
                {
                    startupFailure = error;
                    firstPhysicalFailure ??= uncertainStart;
                    group.RecordRetirementFailure(uncertainStart);
                    actual.RecordBodyFailure(error);
                    actual.RecordRetirementFailure(uncertainStart);
                    // Do not infer that Start's fault means no actual thread.
                    // A concurrently entered worker remains strongly retained.
                    throw;
                }
            }

            private void Run()
            {
                Exception? first = null;
                Exception? retirement = null;
                try
                {
                    currentProducer.Value = workerFrame;
                    workerFrame.Active = true;
                    creation.AttachOnProducerThread();
                    // Pure read leaf: same actual attached worker and same held
                    // Gate. No public read/gate recursion or separate owner.
                    readAdmitted = true;
                    produced = read.Read();
                    if (produced is not null) group.ObserveProduced(operation!, produced);
                    // A null winner is used only after this actual child closes.
                    read.CloseOnProducerThread();
                    read.RequirePhysicalRetirementCompleted();
                    if (produced is null)
                    {
                        produced = creation.Create(candidate!, ClassifyUncertainWrite);
                        group.ObserveProduced(operation!, produced);
                    }
                }
                catch (Exception error) { operation!.RecordBodyFailure(error); first = error; }
                finally
                {
                    if (readAdmitted)
                        try { read.CloseOnProducerThread(); read.RequirePhysicalRetirementCompleted(); }
                        catch (Exception error) { retirement ??= error; }
                    try { creation.CloseOnProducerThread(); creation.RequirePhysicalRetirementCompleted(); }
                    catch (Exception error) { retirement ??= error; }
                    workerFrame.Active = false;
                    try { currentProducer.Value = workerFrame.Previous; }
                    catch (Exception error) { retirement ??= error; }
                    if (retirement is null)
                        try { creation.DetachOwnedAttachmentOnProducerThread(); }
                        catch (Exception error) { retirement ??= error; }
                    retirement ??= startupFailure is null ? null : uncertainStart;
                    // Completion plumbing cannot bypass the actual live-root park.
                    try
                    {
                        if (retirement is not null)
                        {
                            firstPhysicalFailure ??= retirement;
                            group.RecordRetirementFailure(retirement);
                            operation!.RecordRetirementFailure(retirement);
                            physical.TrySetException(retirement);
                        }
                        else physical.TrySetResult(true);
                        if (first is null && retirement is null) result.TrySetResult(produced!);
                        else result.TrySetException(first ?? retirement!);
                    }
                    finally
                    {
                        if (retirement is not null)
                        {
                            // This is the actual still-live producer, not a stored
                            // Thread/pointer assertion. It never exits or detaches on
                            // unknown local/global/Throwable/attachment retirement.
                            // Interrupts cannot fall through to thread exit; there is
                            // no cleanup retry, Stop, callback, borrowed handle or pop.
                            for (;;)
                            {
                                try { Thread.Sleep(Timeout.Infinite); }
                                catch (Exception) { /* keep exact live attachment and roots */ }
                            }
                        }
                    }
                }
            }

            internal void RequireNotCurrentWorker()
            {
                if (thread is not null && ReferenceEquals(thread, Thread.CurrentThread))
                    throw new InvalidOperationException("The actual Android worker cannot join itself.");
            }

            internal async Task JoinPhysicalRetirementAsync()
            {
                RequireNotCurrentWorker();
                if (!startAttempted)
                {
                    // A reservation abandoned before any worker/native effect.
                    // Leaf constructors contain only strongly owned managed data.
                    // Unstarted Thread/runtime fields remain strongly held by
                    // this exact preowned receiver; no OS worker or JNI effect
                    // was admitted. Final runtime constructor qualification is
                    // distinct from an actual attempted Start failure.
                    return;
                }
                if (!startReturned || startupFailure is not null)
                    ExceptionDispatchInfo.Capture(firstPhysicalFailure ?? uncertainStart).Throw();
                await physical.Task.ConfigureAwait(false);
                if (!joinStarted)
                {
                    joinStarted = true;
                    try
                    {
                        // The exact physical producer has finished its real
                        // native/context/detach path before this actual join.
                        thread!.Join();
                        joined.TrySetResult(true);
                    }
                    catch (Exception error) { firstPhysicalFailure ??= error; joined.TrySetException(error); }
                }
                await joined.Task.ConfigureAwait(false);
            }
        }

        private sealed class ProducerFrame(SelectedCreationGroup owner, ProducerFrame? previous)
        {
            internal SelectedCreationGroup Owner { get; } = owner;
            internal ProducerFrame? Previous = previous;
            internal volatile bool Active;
        }
    }
}
