using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace Tapal.Platform;

public sealed partial class LinuxSecretServiceSecretStore
{
    private const int MaximumSelectedPhysicalReads = 64;
    private readonly object selectedReadGate = new();
    private readonly HashSet<PlatformSecretReadOperation> selectedReads = new();

    internal PlatformSecretReadOperation ReservePhysicalRead(string name) => ReservePhysicalRead(name, null);

    internal PlatformSecretReadOperation ReservePhysicalRead(string name, PlatformHistoricalKeyInputBudget? mutableBudget)
    {
        if (!ownsDefaultSecretToolRunner)
            throw new PlatformNotSupportedException("The injected Linux secret provider has no qualified selected physical read owner.");
        SelectedReadGroup.RequireNativePipeTarget();
        lock (selectedReadGate)
        {
            if (selectedReads.Count == MaximumSelectedPhysicalReads)
                throw new InvalidOperationException("The Linux selected secret read limit is held.");
            mutableBudget?.ReserveKnownControls(196608, 4096);
            var group = new SelectedReadGroup(this, name, mutableBudget);
            var actual = new PlatformSecretReadOperation(name, group.ReadAsync, ConfirmPhysicalReadRetirement, mutableBudget);
            actual.ReserveActualPhysicalOwner(group);
            selectedReads.Add(actual);
            return actual;
        }
    }

    private void ConfirmPhysicalReadRetirement(PlatformSecretReadOperation actual, Task retained)
    {
        lock (selectedReadGate)
        {
            actual.RequireActualProviderRetirement(retained);
            if (!selectedReads.Contains(actual))
                throw new InvalidOperationException("The actual Linux secret retirement is unconfirmed.");
            selectedReads.Remove(actual);
        }
    }

    private sealed partial class SelectedReadGroup : IAsyncDisposable
    {
        private static readonly AsyncLocal<ProducerFrame?> currentProducer = new();
        private readonly object admissionGate = new();
        private readonly LinuxSecretServiceSecretStore store;
        private readonly string name;
        private PlatformSecretReadOperation? actualOperation;
        private readonly bool registry;
        private readonly ActualProcess process;
        private readonly ActualExitWait exitWait;
        private readonly PhysicalPipe stdout;
        private readonly PhysicalPipe stderr;
        private readonly RegistryGate registryGate;
        private readonly OwnedCancellation deadline;
        private readonly OwnedCancellation linked;
        private readonly LinuxSecretServiceMetadataLookup.PhysicalRead metadata;
        private Task<string?>? readProducer;
        private Task? physicalClose;
        private Exception? readFrameRetirementFailure;
        private Exception? processSettlementFailure;
        private Exception? publicBodyFailure;
        private Task? exit;
        private Task? cleanupExit;

        internal SelectedReadGroup(LinuxSecretServiceSecretStore store, string name,
            PlatformHistoricalKeyInputBudget? mutableBudget)
        {
            this.store = store;
            this.name = name;
            registry = IsFixedRegistryName(name);
            process = new(this);
            exitWait = new(this, process);
            stdout = new(this);
            stderr = new(this);
            registryGate = new(this);
            deadline = new(this);
            linked = new(this);
            metadata = new(store.serviceName, name, mutableBudget);
        }

        internal Task<string?> ReadAsync(PlatformSecretReadOperation operation, string reservedName,
            CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> start;
            Task<string?> retained;
            lock (admissionGate)
            {
                if (readProducer is not null || physicalClose is not null)
                    throw new InvalidOperationException("The actual Linux secret read is already admitted or closing.");
                if (!string.Equals(name, reservedName, StringComparison.Ordinal))
                    throw new InvalidOperationException("The actual Linux read is bound to another secret name.");
                actualOperation = operation;
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var frame = new ProducerFrame(this, this, currentProducer.Value);
                var actual = ReadActualAsync(start.Task, frame, cancellationToken);
                readProducer = retained = actual;
            }
            start.TrySetResult(true);
            return retained;
        }

        private async Task<string?> ReadActualAsync(Task start, ProducerFrame frame,
            CancellationToken cancellationToken)
        {
            string? value = null;
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                cancellationToken.ThrowIfCancellationRequested();
                if (registry)
                {
                    RequireRegistryToolAdmission();
                    try { await RegistryToolGate.WaitAsync(cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    { throw new RegistryToolNotStartedCancellation(cancellationToken); }
                    registryGate.Acquired = true;
                    RequireRegistryToolAdmission();
                    if (cancellationToken.IsCancellationRequested)
                        throw new RegistryToolNotStartedCancellation(cancellationToken);
                    // Adopt the memory-only source before its timer can run.
                    deadline.Value = new CancellationTokenSource();
                    deadline.Value.CancelAfter(RegistryOperationDeadline);
                    linked.Value = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Value.Token);
                }
                var token = registry ? linked.Value!.Token : cancellationToken;
                var result = await ReadToolAsync(token).ConfigureAwait(false);
                if (registry) RequireRegistryToolResultBounds(result);
                if (result.ExitCode == 0 && result.StandardError.Length == 0)
                    value = actualOperation!.HasMutableCompletion ? null : result.StandardOutput;
                else if (result.ExitCode == 1 && result.StandardOutput.Length == 0 && result.StandardError.Length == 0)
                {
                    var facts = await metadata.ReadAsync(cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (facts.MatchingItems != 0 || facts.LockedItems != 0)
                        throw new InvalidOperationException("The Linux secret exists but is unavailable or locked.");
                }
                else
                    throw new InvalidOperationException($"Could not read secret from Linux Secret Service. Exit code: {result.ExitCode}.");
            }
            catch (Exception error)
            {
                first = error;
                lock (admissionGate) publicBodyFailure ??= error;
            }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; }
                catch (Exception error)
                {
                    lock (admissionGate) readFrameRetirementFailure ??= error;
                    first ??= error;
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return value;
        }

        private async Task<DesktopSecretToolResult> ReadToolAsync(CancellationToken token)
        {
            actualOperation!.ReserveMutableControls(checked(32768L + 4L * (store.serviceName.Length + (long)name.Length)), 256);
            var startInfo = new ProcessStartInfo("secret-tool")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = false,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "lookup", "service", store.serviceName, "account", name })
                startInfo.ArgumentList.Add(argument);
            process.Value.StartInfo = startInfo;
            try
            {
                process.StartAttempted = true;
                process.StartReturned = process.Value.Start();
                if (!process.StartReturned) throw new InvalidOperationException("Could not start secret-tool.");
                // Capture both externally referenced SDK readers/streams before
                // any pipe producer begins. Incomplete accessor custody is held.
                stdout.Reader = process.Value.StandardOutput;
                stdout.Source = stdout.Reader.BaseStream;
                stderr.Reader = process.Value.StandardError;
                stderr.Source = stderr.Reader.BaseStream;
                process.ExternalReadersAdopted = true;
                stdout.Begin(registry ? MaximumRegistryWireBytes : null, token);
                stderr.Begin(registry ? MaximumRegistryToolDiagnosticBytes : null, token);
                exit = exitWait.LogicalExit;
                exitWait.BeginLogicalWait(token);
                if (registry)
                {
                    var pending = new List<Task> { stdout.ReadProducer, stderr.ReadProducer, exit };
                    while (pending.Count != 0)
                    {
                        var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                        await completed.ConfigureAwait(false);
                        pending.Remove(completed);
                    }
                }
                else
                {
                    await exit.ConfigureAwait(false);
                    await stdout.ReadProducer.ConfigureAwait(false);
                    await stderr.ReadProducer.ConfigureAwait(false);
                }
                var code = process.Value.ExitCode;
                if (!registry && actualOperation.HasMutableCompletion && code == 0 && stderr.OrdinaryCharacterCount == 0)
                    stdout.CopyActualMutableOutput(actualOperation);

                var output = registry
                    ? code == 0 && stderr.Length == 0 ? DecodeRegistryOutput(stdout.Bytes, actualOperation) : stdout.Length == 0 ? string.Empty : "present"
                    : DecodeOrdinaryPipe(stdout.Bytes);
                var diagnostic = registry ? stderr.Length == 0 ? string.Empty : "present" : DecodeOrdinaryPipe(stderr.Bytes);
                return new DesktopSecretToolResult(code, output, diagnostic);
            }
            catch (Exception error)
            {
                Exception first;
                try { first = ClassifyToolFailure(error); }
                catch (Exception classificationFailure) { first = classificationFailure; }
                lock (admissionGate) publicBodyFailure ??= first;
                if (process.StartReturned)
                {
                    // This includes accessor and producer-admission failures,
                    // before the ordinary read/exit task body can be reached.
                    await SettleFailedToolAsync().ConfigureAwait(false);
                    if (registry && processSettlementFailure is not null)
                    {
                        Volatile.Write(ref registryToolPoisoned, 1);
                        throw RegistryToolUnconfirmed();
                    }
                }
                ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }

        private static Exception ClassifyToolFailure(Exception error) => error is Win32Exception native
            ? new InvalidOperationException("Linux production secrets require libsecret's secret-tool to be installed and unlocked.", native)
            : error;

        private async Task SettleFailedToolAsync()
        {
            Exception? first = null;
            try { if (!process.Value.HasExited) process.Value.Kill(entireProcessTree: true); }
            catch (Exception error) { first = error; }
            try
            {
                // Retain the same actual noncancelable wait before requesting
                // its cached worker/callback close. Never create a second wait.
                cleanupExit = exitWait.ActualPhysicalRetirement;
                exitWait.RequestPhysicalJoin();
                if (registry) await cleanupExit.WaitAsync(RegistryCleanupDeadline).ConfigureAwait(false);
                else await cleanupExit.ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; }
            // Explicit pipe close owns both real SDK streams and their actual
            // read producers. A failed cached join cannot be retried as success.
            try
            {
                if (registry) await stdout.RetireAsync().WaitAsync(RegistryCleanupDeadline).ConfigureAwait(false);
                else await stdout.RetireAsync().ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; }
            try
            {
                if (registry) await stderr.RetireAsync().WaitAsync(RegistryCleanupDeadline).ConfigureAwait(false);
                else await stderr.RetireAsync().ConfigureAwait(false);
            }
            catch (Exception error) { first ??= error; }
            lock (admissionGate) processSettlementFailure ??= first;
        }

        public ValueTask DisposeAsync()
        {
            exitWait.RequireNotCurrentActualProducer();
            RequireNotCurrentProducer(this, wholeGroup: true);
            TaskCompletionSource<bool>? start = null;
            Task retained;
            lock (admissionGate)
            {
                if (physicalClose is null)
                {
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    var frame = new ProducerFrame(this, this, currentProducer.Value);
                    var actual = CloseActualAsync(start.Task, frame);
                    physicalClose = actual;
                }
                retained = physicalClose;
            }
            start?.TrySetResult(true);
            return new(retained);
        }

        private async Task CloseActualAsync(Task start, ProducerFrame frame)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                currentProducer.Value = frame;
                frame.Active = true;
                Task<string?>? read;
                lock (admissionGate) read = readProducer;
                if (read is not null) { try { await read.ConfigureAwait(false); } catch (Exception) { } }
                lock (admissionGate) first = readFrameRetirementFailure ?? processSettlementFailure;
                try { await exitWait.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await metadata.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await stdout.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                try { await stderr.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                if (first is null)
                {
                    // The original Process SDK startup/access internals remain
                    // conditional. Failed admission cannot be confirmed by Close.
                    try { await process.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                }
                if (first is null)
                {
                    try { await linked.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                    try { await deadline.RetireAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
                }
            }
            catch (Exception error) { first ??= error; }
            finally
            {
                frame.Active = false;
                try { currentProducer.Value = frame.Previous; } catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            await registryGate.RetireAsync().ConfigureAwait(false);
        }

        private static void RequireNotCurrentProducer(object actual, bool wholeGroup)
        {
            for (var frame = currentProducer.Value; frame is not null; frame = frame.Previous)
                if (frame.Active && (wholeGroup ? ReferenceEquals(frame.Group, actual) : ReferenceEquals(frame.Owner, actual)))
                    throw new InvalidOperationException("The actual Linux secret producer cannot join its own physical retirement.");
        }

        private sealed class ProducerFrame(object owner, SelectedReadGroup group, ProducerFrame? previous)
        {
            internal object Owner { get; } = owner;
            internal SelectedReadGroup Group { get; } = group;
            internal ProducerFrame? Previous = previous;
            internal volatile bool Active;
        }

        private abstract class PhysicalResource
        {
            private readonly object retirementGate = new();
            private readonly TaskCompletionSource<bool> requested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly ProducerFrame frame;
            private readonly Task physicalProducer;
            private bool started;
            protected PhysicalResource(SelectedReadGroup group)
            {
                frame = new(this, group, null);
                physicalProducer = CloseWhenRequestedAsync(requested.Task);
            }
            protected Task RetainedPhysicalRetirement => physicalProducer;
            protected SelectedReadGroup OriginalGroup => frame.Group;

            internal Task RetireAsync()
            {
                RequireNotCurrentProducer(this, wholeGroup: false);
                lock (retirementGate)
                {
                    if (!started) { frame.Previous = currentProducer.Value; started = true; requested.TrySetResult(true); }
                }
                return physicalProducer;
            }
            private async Task CloseWhenRequestedAsync(Task requested)
            {
                Exception? first = null;
                try
                {
                    await requested.ConfigureAwait(false);
                    currentProducer.Value = frame;
                    frame.Active = true;
                    await CloseResourcesAsync().ConfigureAwait(false);
                }
                catch (Exception error) { first = error; }
                finally
                {
                    frame.Active = false;
                    try { currentProducer.Value = frame.Previous; } catch (Exception error) { first ??= error; }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }
            protected abstract Task CloseResourcesAsync();
        }

        // A logical cancellation does not retire the real SDK child wait.
        // This owner is constructed before Process.Start and holds every actual
        // worker/registration receiver until its one cached physical close.
        private sealed class ActualExitWait : PhysicalResource
        {
            private readonly object waitGate = new();
            private readonly SelectedReadGroup group;
            private readonly ActualProcess process;
            private readonly TaskCompletionSource<bool> logicalRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> logicalCancellation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> workerReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task logicalProducer;
            private readonly Task<Task<bool>> logicalOutcome;
            private readonly ProducerFrame logicalFrame;
            private readonly ProducerFrame workerFrame;
            private readonly ProducerFrame callbackFrame;
            private readonly ThreadStart actualWorkerDelegate;
            private readonly Action actualCancellationDelegate;
            private Thread? actualWorker;
            private CancellationTokenRegistration actualRegistration;
            private ValueTask actualRegistrationRetirement;
            private CancellationToken logicalToken;
            private bool logicalStarted;
            private bool logicalSignalAttempted;
            private bool logicalSignalReturned;
            private bool sealedForClose;
            private bool threadConstructionAttempted;
            private bool threadConstructionReturned;
            private bool threadConfigurationAttempted;
            private bool threadConfigurationReturned;
            private bool threadStartAttempted;
            private bool threadStartReturned;
            private bool workerEntered;
            private bool waitReturned;
            private bool registrationAttempted;
            private bool registrationReturned;
            private Exception? firstBodyFailure;
            private Exception? firstPhysicalFailure;
            private Exception? logicalFrameFailure;
            private Exception? workerFrameFailure;
            private Exception? callbackFrameFailure;
            private Exception? workerBodyFailure;

            internal ActualExitWait(SelectedReadGroup group, ActualProcess process) : base(group)
            {
                this.group = group;
                this.process = process;
                logicalFrame = new(this, group, null);
                workerFrame = new(this, group, null);
                callbackFrame = new(this, group, null);
                actualWorkerDelegate = RunActualWait;
                actualCancellationDelegate = SignalLogicalCancellation;
                logicalOutcome = Task.WhenAny(workerReturned.Task, logicalCancellation.Task);
                logicalProducer = RunLogicalWaitAsync(logicalRequested.Task);
            }

            internal Task LogicalExit => logicalProducer;
            internal Task ActualPhysicalRetirement => RetainedPhysicalRetirement;

            internal void BeginLogicalWait(CancellationToken token)
            {
                lock (waitGate)
                {
                    if (sealedForClose || logicalStarted)
                        throw new InvalidOperationException("The actual Linux child wait is already admitted or closing.");
                    logicalToken = token;
                    logicalFrame.Previous = currentProducer.Value;
                    logicalStarted = true;
                }
                // The group already retained LogicalExit before this signal.
                try
                {
                    lock (waitGate) logicalSignalAttempted = true;
                    if (!logicalRequested.TrySetResult(true))
                        throw new InvalidOperationException("The actual Linux logical wait signal is unconfirmed.");
                    lock (waitGate) logicalSignalReturned = true;
                }
                catch (Exception error)
                {
                    RecordBodyFailure(error);
                    RecordPhysicalFailure(error);
                    throw;
                }
            }

            internal void RequireNotCurrentActualProducer()
            {
                Thread? worker;
                lock (waitGate) worker = actualWorker;
                if (worker is not null && ReferenceEquals(worker, Thread.CurrentThread))
                    throw new InvalidOperationException("The actual Linux child wait worker cannot join its own retirement.");
                RequireNotCurrentProducer(this, wholeGroup: false);
            }

            internal new Task RetireAsync()
            {
                RequireNotCurrentActualProducer();
                return base.RetireAsync();
            }

            internal void RequestPhysicalJoin() => _ = RetireAsync();

            private async Task RunLogicalWaitAsync(Task<bool> requested)
            {
                Exception? first = null;
                if (!await requested.ConfigureAwait(false)) return;
                try
                {
                    currentProducer.Value = logicalFrame;
                    logicalFrame.Active = true;
                    // Preserve the original already-exited success precedence.
                    var exited = process.Value.HasExited;
                    if (!exited) logicalToken.ThrowIfCancellationRequested();
                    EnsureActualWorkerStarted();
                    // Match the original late exit check before registering a
                    // logical cancellation. No callback can retire this worker.
                    if (!exited && !process.Value.HasExited)
                    {
                        callbackFrame.Previous = currentProducer.Value;
                        registrationAttempted = true;
                        actualRegistration = logicalToken.Register(actualCancellationDelegate);
                        registrationReturned = true;
                    }
                    var actualOutcome = await logicalOutcome.ConfigureAwait(false);
                    if (ReferenceEquals(actualOutcome, logicalCancellation.Task))
                        logicalToken.ThrowIfCancellationRequested();
                    Exception? body, physical;
                    lock (waitGate)
                    {
                        body = workerBodyFailure;
                        physical = firstPhysicalFailure;
                    }
                    if (body is not null) ExceptionDispatchInfo.Capture(body).Throw();
                    if (physical is not null) ExceptionDispatchInfo.Capture(physical).Throw();
                }
                catch (Exception error)
                {
                    first = error;
                    RecordBodyFailure(error);
                }
                finally
                {
                    logicalFrame.Active = false;
                    try { currentProducer.Value = logicalFrame.Previous; }
                    catch (Exception error)
                    {
                        lock (waitGate) logicalFrameFailure ??= error;
                        RecordPhysicalFailure(error);
                        first ??= error;
                    }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            }

            private void EnsureActualWorkerStarted()
            {
                lock (waitGate)
                {
                    if (threadConstructionAttempted) return;
                    if (!process.StartReturned)
                        throw new InvalidOperationException("The actual Linux child has not successfully started.");
                    workerFrame.Previous = currentProducer.Value;
                    threadConstructionAttempted = true;
                    var worker = actualWorker = new Thread(actualWorkerDelegate);
                    threadConstructionReturned = true;
                    threadConfigurationAttempted = true;
                    worker.IsBackground = true;
                    threadConfigurationReturned = true;
                    threadStartAttempted = true;
                    worker.Start();
                    threadStartReturned = true;
                }
            }

            private void RunActualWait()
            {
                try
                {
                    lock (waitGate) workerEntered = true;
                    currentProducer.Value = workerFrame;
                    workerFrame.Active = true;
                    if (SynchronizationContext.Current is not null)
                        throw new PlatformNotSupportedException("The actual Linux child wait requires its dedicated SDK worker context.");
                    // This is the same actual SDK child Holder/event/reaper.
                    // No token, watcher, polling or competing waitpid is used.
                    var returned = process.Value.WaitForExit(Timeout.Infinite);
                    if (!returned)
                        throw new InvalidOperationException("The actual Linux infinite child wait did not confirm exit.");
                    lock (waitGate) waitReturned = true;
                }
                catch (Exception error)
                {
                    lock (waitGate) workerBodyFailure ??= error;
                    RecordBodyFailure(error);
                }
                finally
                {
                    workerFrame.Active = false;
                    try { currentProducer.Value = workerFrame.Previous; }
                    catch (Exception error)
                    {
                        lock (waitGate) workerFrameFailure ??= error;
                        RecordPhysicalFailure(error);
                    }
                }
                // This promise carries only managed producer return; the actual
                // raw body/context fields precede it. No fallible exception-list
                // adapter is the sole known-output/retirement handoff.
                try { workerReturned.TrySetResult(true); }
                catch (Exception error) { RecordPhysicalFailure(error); }
            }

            private void SignalLogicalCancellation()
            {
                var previous = currentProducer.Value;
                callbackFrame.Previous = previous;
                try
                {
                    currentProducer.Value = callbackFrame;
                    callbackFrame.Active = true;
                    logicalCancellation.TrySetResult(true);
                }
                catch (Exception error)
                {
                    RecordPhysicalFailure(error);
                }
                finally
                {
                    callbackFrame.Active = false;
                    try { currentProducer.Value = previous; }
                    catch (Exception error)
                    {
                        lock (waitGate) callbackFrameFailure ??= error;
                        RecordPhysicalFailure(error);
                    }
                }
            }

            private void RecordBodyFailure(Exception error)
            {
                lock (waitGate) firstBodyFailure ??= error;
                lock (group.admissionGate) group.publicBodyFailure ??= error;
            }

            private void RecordPhysicalFailure(Exception error)
            {
                lock (waitGate) firstPhysicalFailure ??= error;
            }

            protected override async Task CloseResourcesAsync()
            {
                Exception? first = null;
                bool requested;
                lock (waitGate)
                {
                    sealedForClose = true;
                    requested = logicalStarted;
                }
                if (!requested) logicalRequested.TrySetResult(false);
                // A failed accessor/early cancellation can precede logical wait
                // admission. The original kill-tree cleanup legitimately waits
                // for that same started child; activate this exact reservation,
                // never replace/retry an attempted worker factory.
                if (process.StartReturned)
                {
                    try { EnsureActualWorkerStarted(); }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                Thread? worker;
                bool entered, returned;
                lock (waitGate)
                {
                    worker = actualWorker;
                    entered = workerEntered;
                    returned = threadStartReturned;
                    first ??= firstPhysicalFailure ?? logicalFrameFailure;
                    if (logicalSignalAttempted && !logicalSignalReturned)
                        first ??= new InvalidOperationException("The actual Linux logical wait admission is unconfirmed.");
                    if (threadConstructionAttempted && !threadConstructionReturned)
                        first ??= new InvalidOperationException("The actual Linux wait worker construction is unconfirmed.");
                    if (threadConfigurationAttempted && !threadConfigurationReturned)
                        first ??= new InvalidOperationException("The actual Linux wait worker configuration is unconfirmed.");
                    if (threadStartAttempted && !returned && !entered)
                        first ??= new InvalidOperationException("The actual Linux wait worker start is unconfirmed.");
                }
                if (worker is not null && (returned || entered))
                {
                    try
                    {
                        worker.Join();
                        lock (waitGate) entered = workerEntered;
                        if (!entered)
                            throw new InvalidOperationException("The actual Linux wait worker body admission is unconfirmed.");
                        lock (waitGate) first ??= firstPhysicalFailure ?? workerFrameFailure;
                        if (first is null) await workerReturned.Task.ConfigureAwait(false);
                    }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                // If producer admission/settlement is genuinely uncertain, do
                // not join an unset logical promise or retire a registration
                // still being produced. The exact task/fields remain held.
                lock (waitGate) first ??= firstPhysicalFailure ?? workerFrameFailure;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                try { await logicalProducer.ConfigureAwait(false); } catch (Exception) { }
                if (registrationAttempted && !registrationReturned)
                    first ??= new InvalidOperationException("The actual Linux logical wait registration is unconfirmed.");
                if (registrationReturned)
                {
                    try
                    {
                        actualRegistrationRetirement = actualRegistration.DisposeAsync();
                        await actualRegistrationRetirement.ConfigureAwait(false);
                    }
                    catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                }
                lock (waitGate)
                    first ??= firstPhysicalFailure ?? logicalFrameFailure ?? workerFrameFailure ?? callbackFrameFailure;
                if (first is null && process.StartReturned)
                {
                    bool confirmed;
                    lock (waitGate) confirmed = waitReturned;
                    if (!confirmed)
                    {
                        // A returned wait body A is historical, not automatic B.
                        // Original kill-tree cleanup can have made this same SDK
                        // child terminal meanwhile. Observe that actual child;
                        // never infer terminal/native closure from a faulted task.
                        try { confirmed = process.Value.HasExited; }
                        catch (Exception error) { RecordPhysicalFailure(error); first ??= error; }
                        if (!confirmed && first is null)
                            first = new InvalidOperationException("The actual Linux child exit is unconfirmed.", workerBodyFailure);
                    }
                }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                actualWorker = null;
            }
        }

        private sealed class ActualProcess(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal readonly Process Value = new();
            internal bool StartAttempted;
            internal bool StartReturned;
            internal bool ExternalReadersAdopted;
            protected override Task CloseResourcesAsync()
            {
                if (StartAttempted && (!StartReturned || !ExternalReadersAdopted))
                    throw new InvalidOperationException("The Linux secret-tool SDK startup ownership is unconfirmed.");
                Value.Dispose();
                return Task.CompletedTask;
            }
        }

        private sealed class OwnedCancellation(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal CancellationTokenSource? Value;
            protected override Task CloseResourcesAsync()
            {
                Value?.Dispose();
                Value = null;
                return Task.CompletedTask;
            }
        }

        private sealed class RegistryGate(SelectedReadGroup group) : PhysicalResource(group)
        {
            internal bool Acquired;
            protected override Task CloseResourcesAsync()
            {
                if (Acquired) { RegistryToolGate.Release(); Acquired = false; }
                return Task.CompletedTask;
            }
        }
    }
}
