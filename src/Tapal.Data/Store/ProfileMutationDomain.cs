using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>Actual finite mutation intent ownership for a configured profile.</summary>
/// <remarks>This domain supplies exclusion only. It cannot issue a complete export receipt.</remarks>
public sealed partial class ProfileMutationDomain : IProfileMutationDomainLifetime
{
    private const int MaximumTickets = 256;
    private readonly object gate = new();
    private readonly string applicationRoot, profileRoot;
    private readonly Dictionary<object, Participant> participants = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Writer> writers = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Execution> executions = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ProfileMutationReadLease> reads = new(ReferenceEqualityComparer.Instance);
    internal static readonly AsyncLocal<ProfileMutationReadLease.Execution?> currentRead = new();
    private static readonly AsyncLocal<Execution?> currentExecution = new();
    private bool sealedForPause, closing;
    private Pause? pause;
    private Task? close, initialization;
    private static readonly object provisioningGate = new();
    private static readonly HashSet<ProfileMutationDomain> provisioningOwners = new(ReferenceEqualityComparer.Instance);

    private ProfileMutationDomain(string applicationRoot, string profileRoot)
    { this.applicationRoot = Path.GetFullPath(applicationRoot); this.profileRoot = Path.GetFullPath(profileRoot); }

    // Pure configuration gives composition strong custody of this actual owner
    // BEFORE asynchronous native/header provisioning can fail.
    public static ProfileMutationDomain ConfigureSelected(string applicationIoRoot, string selectedProfileRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationIoRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(selectedProfileRoot);
        return new ProfileMutationDomain(applicationIoRoot, selectedProfileRoot);
    }

    public static async Task<ProfileMutationDomain> CreateAsync(string applicationIoRoot,
        string selectedProfileRoot, CancellationToken cancellationToken)
    {
        var owner = ConfigureSelected(applicationIoRoot, selectedProfileRoot);
        await owner.InitializeAsync(cancellationToken).ConfigureAwait(false);
        return owner;
    }

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (initialization is not null) return initialization;
            if (closing) throw new InvalidOperationException("The profile mutation domain is closing.");
            cancellationToken.ThrowIfCancellationRequested();
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (provisioningGate)
            {
                if (provisioningOwners.Count >= 16)
                    throw new InvalidOperationException("The profile provisioning owner budget is full.");
                provisioningOwners.Add(this);
            }
            initialization = admitted.Task;
        }
        _ = InitializeCoreAsync(cancellationToken, admitted);
        return admitted.Task;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken, TaskCompletionSource completion)
    {
        try
        {
            await ProfileMutationProcessLease.ProvisionAsync(applicationRoot, profileRoot,
                cancellationToken).ConfigureAwait(false);
            lock (provisioningGate) provisioningOwners.Remove(this);
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            // A failed convenience CreateAsync cannot drop an uncertain actual
            // owner. The finite private registry and native resource registry
            // keep it; confirmed failed provisioning needs no such hold.
            if (error is not ProfileMutationRetirementException)
                lock (provisioningGate) provisioningOwners.Remove(this);
            completion.TrySetException(error);
        }
    }

    private void RequireInitialized()
    {
        if (initialization is not { IsCompletedSuccessfully: true })
            throw new InvalidOperationException("The profile mutation protocol has not initialized successfully.");
        RequireOriginalRestoreExecution();
    }

    // Binding records the actual object used by composition. Binding alone is
    // not proof that all its entry points are hooked. Whole capture composition
    // must separately require its reviewed complete participant set.
    public IProfileMutationParticipant BindParticipant(object actualOwner, ProfileMutationFamily family)
    {
        ArgumentNullException.ThrowIfNull(actualOwner);
        if (!Enum.IsDefined(family)) throw new ArgumentOutOfRangeException(nameof(family));
        lock (gate)
        {
            RequireInitialized();
            if (currentRead.Value is not null)
                throw new InvalidOperationException("A capture read cannot admit a writer.");
            if (closing || sealedForPause || writers.Count != 0 || pause is not null)
                throw new InvalidOperationException("Participant binding is already closed.");
            if (participants.ContainsKey(actualOwner)) throw new InvalidOperationException("This participant is already bound.");
            var participant = new Participant(this, actualOwner, family);
            participants.Add(actualOwner, participant); return participant;
        }
    }

    public static void RequireConfiguredParticipant(IProfileMutationParticipant actualParticipant, object actualOwner)
    {
        if (actualParticipant is not Participant issued || !ReferenceEquals(issued.ActualOwner, actualOwner))
            throw new InvalidOperationException("A nominal participant cannot provide profile ownership.");
        issued.RequireRegistered();
    }

    public void RequireOwnParticipant(IProfileMutationParticipant actualParticipant, object actualOwner)
    {
        lock (gate)
            if (actualParticipant is not Participant issued ||
                !participants.TryGetValue(actualOwner, out var registered) ||
                !ReferenceEquals(issued, registered) || !ReferenceEquals(issued.ActualOwner, actualOwner))
                throw new InvalidOperationException("The participant does not belong to this exact domain and owner.");
    }

    public static ProfilePhysicalResourceLoan? CurrentPhysicalResources
    {
        get
        {
            if (currentRead.Value is { } read && read.Owner.HasLiveExecution(read))
                return read.Owner.PhysicalResources;
            if (currentExecution.Value is not { } current) return RuleProfileRootIoAdmission.CurrentPhysicalResources;
            lock (current.Owner.Domain.gate)
                return current.Live && current.Owner.Domain.executions.Contains(current)
                    ? current.Owner.PhysicalResources : null;
        }
    }

    public static void RecordCurrentBodyFailure(Exception error)
    {
        RuleProfileRootIoAdmission.Current?.RecordBodyFailure(error);
        if (currentRead.Value is { } read && read.Owner.HasLiveExecution(read))
            read.Owner.RecordBodyFailure(error);
        if (currentExecution.Value is { } current)
            lock (current.Owner.Domain.gate)
                if (current.Live && current.Owner.Domain.executions.Contains(current)) current.Owner.RecordBodyFailure(error);
    }

    internal static void RequireIndependentRootEntry(string actualApplicationRoot)
    {
        if (currentRead.Value is not null)
            throw new InvalidOperationException("A capture read cannot create an independent root writer.");
        if (currentExecution.Value is { } active)
            lock (active.Owner.Domain.gate)
                if (!active.Live || !active.Owner.Domain.executions.Contains(active) ||
                    !string.Equals(Path.TrimEndingDirectorySeparator(active.Owner.Domain.applicationRoot), actualApplicationRoot,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("The selected producer cannot cross application roots.");
    }

    internal static Action<bool>? CaptureIndependentRootSelfWaitGuard(string actualApplicationRoot)
    {
        RequireIndependentRootEntry(actualApplicationRoot);
        if (currentExecution.Value is not { } actual) return null;
        return exclusive =>
        {
            lock (actual.Owner.Domain.gate)
                if (exclusive && actual.Live && actual.Owner.Domain.executions.Contains(actual) && actual.Owner.IsPhysicallyActive)
                    throw new InvalidOperationException("The root producer cannot upgrade its encompassing selected application exclusion.");
        };
    }

    internal static IDisposable SuspendSelectedExecutionForRootIo(RuleProfileRootIoAdmission actualOwner)
    {
        actualOwner.RequireCurrent();
        if (currentRead.Value is not null)
            throw new InvalidOperationException("A capture read cannot lend ownership to a root writer.");
        var retained = new IndependentRootScope(currentExecution.Value);
        currentExecution.Value = null;
        return retained;
    }
    private sealed class IndependentRootScope(Execution? previous) : IDisposable
    {
        private bool disposed;
        public void Dispose()
        {
            if (disposed) return;
            currentExecution.Value = previous; disposed = true;
        }
    }

    // Capture the actual private producer before a lower process-lock factory.
    // The action grants no new ownership: it only refuses release beneath real
    // retained physical debt, without joining its encompassing writer lifetime.
    public static Action? CaptureCurrentLowerPhysicalRetirementGuard()
    {
        if (currentExecution.Value is not { } current) return null;
        lock (current.Owner.Domain.gate)
        {
            if (!current.Live || !current.Owner.Domain.executions.Contains(current)) return null;
            return current.Owner.RequireLowerPhysicalRetirement;
        }
    }

    // Internal notification working diagnostic, not a source/effect grant.
    // Read the original bounded ledger without its allocating ToArray view.
    internal static bool HasOriginalRetirementDebt(IProfileMutationWriter actualWriter)
    {
        if(actualWriter is not Writer issued)throw new InvalidOperationException("The writer was not privately issued.");
        return issued.HasOriginalNotificationRetirementDebt;
    }

    internal static ProfilePhysicalResourceLoan GetPhysicalResources(IProfileMutationWriter actualWriter)
    {
        if (actualWriter is not Writer issued)
            throw new InvalidOperationException("The writer was not privately issued.");
        return issued.PhysicalResources;
    }

    internal static void RequireCurrentPhysicalResources(IProfileMutationParticipant actualParticipant,
        object actualOwner, ProfilePhysicalResourceLoan exactLoan)
    {
        RequireConfiguredParticipant(actualParticipant, actualOwner);
        if (actualParticipant is not Participant participant || currentExecution.Value is not { } current)
            throw new InvalidOperationException("The physical dependency has no actual admitted producer.");
        lock (participant.Domain.gate)
            if (!ReferenceEquals(current.Owner.Domain, participant.Domain) || !current.Live ||
                !participant.Domain.executions.Contains(current) || !current.Owner.IsPhysicallyActive ||
                !current.Owner.retainedPhysicalOwners.Contains(exactLoan))
                throw new InvalidOperationException("The exact physical dependency is not retained by this live producer.");
    }

    internal static Task RetirePhysicalResourcesAsync(IProfileMutationWriter actualWriter)
    {
        if (actualWriter is not Writer issued) throw new InvalidOperationException("The writer was not privately issued.");
        return issued.RetireInnerPhysicalOwnersAsync();
    }

    internal static void RetirePhysicalResourcesSynchronously(IProfileMutationWriter actualWriter)
    {
        if (actualWriter is not Writer issued) throw new InvalidOperationException("The writer was not privately issued.");
        issued.RetireInnerPhysicalOwnersSynchronously();
    }

    public static void RequireNotCurrentExecution(IProfileMutationWriter actualWriter)
    {
        if (actualWriter is not Writer issued)
            throw new InvalidOperationException("The mutation writer was not privately issued.");
        lock (issued.Domain.gate)
            for (var current = currentExecution.Value; current is not null; current = current.Previous)
                if (issued.Domain.executions.Contains(current) && issued.IsAncestorOf(current.Owner))
                    throw new InvalidOperationException("An admitted producer cannot close its encompassing physical owner.");
    }

    private Writer Reserve(Participant participant)
    {
        if (RuleProfileRootIoAdmission.Current is { } root && !ReferenceEquals(root, originalRestoreRoot))
            throw new InvalidOperationException("An independent root producer cannot borrow a selected-store writer.");
        lock (gate)
        {
            RequireInitialized();
            if (currentRead.Value is not null)
                throw new InvalidOperationException("A capture read cannot admit a writer.");
            if (!participants.TryGetValue(participant.ActualOwner, out var exact) || !ReferenceEquals(exact, participant))
                throw new InvalidOperationException("The profile participant is not configured.");
            var active = currentExecution.Value;
            Writer? parent = null;
            if (active is not null && ReferenceEquals(active.Owner.Domain, this))
            {
                // An ambient reference transports an identity, but the private
                // live execution and parent registries provide the admission.
                if (!executions.Contains(active) || !active.Live || !writers.Contains(active.Owner) ||
                    !active.Owner.IsPhysicallyActive)
                    throw new InvalidOperationException("The parent mutation execution is no longer admitted.");
                parent = active.Owner;
            }
            if (parent is null && (closing || sealedForPause))
                throw new InvalidOperationException("New profile mutation admission is closed.");
            if (writers.Count >= MaximumTickets) throw new InvalidOperationException("The profile mutation ticket budget is full.");
            var writer = new Writer(this, participant, parent);
            writers.Add(writer);
            try { parent?.Children.Add(writer); }
            catch
            {
                // No physical work has started and this private ticket has not
                // been returned. A failed second registry cannot leave a ghost
                // unactivated intent that permanently refuses later capture.
                writers.Remove(writer); parent?.Children.Remove(writer); throw;
            }
            return writer;
        }
    }

    // No public data, participant count or parsed binding may turn this lease
    // into a successful full-profile capture. It only drains admitted intents
    // and holds the two real cooperating-process exclusions.
    public Task<IProfileMutationPause> PauseWritersAsync(CancellationToken cancellationToken)
        => PauseWritersCore(cancellationToken, allowInactiveRefusal: false) ??
            throw new InvalidOperationException("The profile pause was not admitted.");

    // Null is a source-issued pre-admission busy/closing owner/intent/pause
    // refusal only. DEFAULT Pause preserves every original throw and actual
    // Task; Try also preserves self/retirement/init/acquisition failures.
    // This is not pause/cleanup or capture authority.
    public Task<IProfileMutationPause>? TryPauseWritersAsync(CancellationToken cancellationToken)
        => PauseWritersCore(cancellationToken, allowInactiveRefusal: true);

    private Task<IProfileMutationPause>? PauseWritersCore(CancellationToken cancellationToken, bool allowInactiveRefusal)
    {
        RuleProfileRootIoAdmission.RequireNotCurrentApplicationProducer(applicationRoot);
        if (allowInactiveRefusal)
        {
            if (!RuleProfileRootIoAdmission.TryRequireNoInactiveApplicationOwners(applicationRoot)) return null;
        }
        else RuleProfileRootIoAdmission.RequireNoInactiveApplicationOwners(applicationRoot);
        Pause admitted;
        lock (gate)
        {
            RequireInitialized();
            if (currentExecution.Value is { } active && ReferenceEquals(active.Owner.Domain, this) && executions.Contains(active))
                throw new InvalidOperationException("A writer cannot capture its own mutation domain.");
            if (closing || sealedForPause || pause is not null)
            {
                if (allowInactiveRefusal) return null;
                throw new InvalidOperationException("The profile is already paused or closing.");
            }
            // A queued synchronous intent can require a later user activation.
            // Holding a capture seal while waiting for that decision would stop
            // the very operation that must settle it. Refuse this capture before
            // changing admission; the exact intent remains available to its owner.
            if (writers.Any(writer => !writer.HasActivationStarted))
            {
                if (allowInactiveRefusal) return null;
                throw new InvalidOperationException("An inactive mutation intent must be activated or abandoned before capture.");
            }
            admitted = new Pause(this, writers.ToArray());
            sealedForPause = true;
            pause = admitted; // all join/start promises exist before physical work
        }
        admitted.Start(cancellationToken);
        return admitted.Admission.Task;
    }

    public ProfileMutationReadLease RetainCaptureRead(IProfileMutationPause actualPause,
        IProfileMutationParticipant actualParticipant, object actualOwner)
    {
        ArgumentNullException.ThrowIfNull(actualOwner);
        lock (gate)
        {
            RequireInitialized();
            if (closing || actualPause is not Pause issued || !ReferenceEquals(issued, pause) ||
                !issued.IsExclusive || actualParticipant is not Participant participant ||
                !participants.TryGetValue(actualOwner, out var configured) ||
                !ReferenceEquals(participant, configured) || !ReferenceEquals(participant.ActualOwner, actualOwner))
                throw new InvalidOperationException("The actual configured capture read is unavailable.");
            if (reads.Count >= MaximumTickets) throw new InvalidOperationException("The capture read budget is full.");
            var read = new ProfileMutationReadLease(this, actualParticipant, actualOwner);
            reads.Add(read);
            try { issued.Reads.Add(read); return read; }
            catch { reads.Remove(read); issued.Reads.Remove(read); throw; }
        }
    }

    internal void RequireCaptureRead(ProfileMutationReadLease read, IProfileMutationParticipant participant, object actualOwner)
    {
        lock (gate)
        {
            if (!reads.Contains(read) || !ReferenceEquals(read.Domain, this) ||
                !ReferenceEquals(read.Participant, participant) || !ReferenceEquals(read.ActualOwner, actualOwner) ||
                pause?.IsPhysicallyHeld != true)
                throw new InvalidOperationException("The exact capture read owner is no longer held.");
        }
    }

    internal void RetireCaptureRead(ProfileMutationReadLease read)
    { lock (gate) { reads.Remove(read); pause?.Reads.Remove(read); } }

    public void RequireNotCurrentDomainProducer()
    {
        RuleProfileRootIoAdmission.RequireNotCurrentApplicationProducer(applicationRoot);
        lock (gate)
        {
            for (var active = currentExecution.Value; active is not null; active = active.Previous)
                if (active.Live && ReferenceEquals(active.Owner.Domain, this) && executions.Contains(active))
                    throw new InvalidOperationException("A writer cannot close its own mutation domain.");
            if (currentRead.Value is { } read && ReferenceEquals(read.Owner.Domain, this) &&
                reads.Contains(read.Owner) && read.Owner.HasLiveExecution(read))
                throw new InvalidOperationException("A read cannot close its encompassing mutation domain.");
        }
    }

    public Task CloseProfileMutationDomainAsync()
    {
        RequireNotCurrentDomainProducer();
        TaskCompletionSource admitted; Writer[] captured; Pause? actualPause;
        lock (gate)
        {
            if (close is not null) return close;
            captured = writers.ToArray(); actualPause = pause;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = true; close = admitted.Task;
        }
        _ = CompleteDomainCloseAsync(initialization, captured, actualPause, admitted);
        return admitted.Task;
    }

    private static async Task CompleteDomainCloseAsync(Task? actualInitialization, Writer[] captured,
        Pause? actualPause, TaskCompletionSource completion)
    {
        try { await CloseAsync(actualInitialization, captured, actualPause, completion).ConfigureAwait(false); }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private static async Task CloseAsync(Task? actualInitialization, Writer[] captured, Pause? actualPause, TaskCompletionSource completion)
    {
        Exception? first = null;
        if (actualInitialization is not null)
            try { await actualInitialization.ConfigureAwait(false); } catch (Exception error) { first = error; }
        // Start every actual owner before joining any parent: a parent can be
        // waiting for a child that was already admitted at the same boundary.
        var retirements = new Task[captured.Length];
        for (var index = 0; index < captured.Length; index++)
            try { retirements[index] = captured[index].DisposeAsync().AsTask(); }
            catch (Exception error) { first ??= error; retirements[index] = Task.CompletedTask; }
        for (var index = 0; index < retirements.Length; index++)
            try { await retirements[index].ConfigureAwait(false); }
            catch (Exception error) { first ??= captured[index].FirstFailure ?? error; }
        foreach (var writer in captured)
            try { await writer.Settlement.ConfigureAwait(false); }
            catch (Exception error) { first ??= writer.FirstFailure ?? error; }
        if (actualPause is not null)
            try { await actualPause.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
    }

    private sealed class Participant(ProfileMutationDomain domain, object actualOwner, ProfileMutationFamily family)
        : IProfileMutationParticipant
    {
        internal ProfileMutationDomain Domain { get; } = domain;
        internal object ActualOwner { get; } = actualOwner;
        internal ProfileMutationFamily Family { get; } = family;
        public bool IsBoundTo(object candidate) => ReferenceEquals(candidate, ActualOwner);
        public IProfileMutationWriter ReserveWriter() => Domain.Reserve(this);
        internal void RequireRegistered()
        {
            lock (Domain.gate)
                if (!Domain.participants.TryGetValue(ActualOwner, out var exact) || !ReferenceEquals(exact, this))
                    throw new InvalidOperationException("The participant was not issued by this domain.");
        }
    }

    private sealed class Writer : IProfileMutationWriter
    {
        internal readonly ProfileMutationDomain Domain;
        internal readonly Participant Participant;
        internal readonly Writer? Parent;
        internal readonly ProfilePhysicalResourceLoan PhysicalResources;
        internal readonly HashSet<Writer> Children = new(ReferenceEqualityComparer.Instance);
        private readonly TaskCompletionSource settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Exception> retirementFailures = new(64);
        internal readonly HashSet<object> retainedPhysicalOwners = new(8, ReferenceEqualityComparer.Instance);
        internal readonly HashSet<Execution> activeExecutions = new(ReferenceEqualityComparer.Instance);
        private TaskCompletionSource? activation, closure, drain;
        private Task? innerRetirement;
        private ProfileMutationProcessLease? physical;
        private Exception? firstFailure;
        private bool closing, activated;

        internal Writer(ProfileMutationDomain domain, Participant participant, Writer? parent)
        {
            Domain = domain; Participant = participant; Parent = parent;
            PhysicalResources = new(RecordRetirementFailure);
            retainedPhysicalOwners.Add(PhysicalResources);
        }
        public Task Settlement => settled.Task;
        internal bool HasActivationStarted => activation is not null;
        public Exception? FirstFailure { get { lock (Domain.gate) return firstFailure; } }
        public IReadOnlyList<Exception> RetirementFailures { get { lock (Domain.gate) return retirementFailures.ToArray(); } }
        internal bool HasOriginalNotificationRetirementDebt
        {
            get
            {
                lock(Domain.gate)if(retirementFailures.Count!=0)return true;
                return PhysicalResources.FirstRetirementFailure is not null;
            }
        }
        public bool IsPhysicallyActive
        {
            get { lock (Domain.gate) return activated && (Parent is null ? Domain.HasOriginalRestoreExclusion(physical) : Parent.IsPhysicallyActive); }
        }

        public Task ActivateAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource admitted;
            lock (Domain.gate)
            {
                if (closing) throw new InvalidOperationException("The mutation intent is retiring.");
                if (activation is not null) return activation.Task;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); activation = admitted;
            }
            _ = ActivateCoreAsync(cancellationToken, admitted); return admitted.Task;
        }

        private async Task ActivateCoreAsync(CancellationToken cancellationToken, TaskCompletionSource completion)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Parent is null)
                {
                    ProfileMutationProcessLease? actual = null;
                    if (!Domain.TryBorrowOriginalRestoreExclusion(PhysicalResources))
                        actual = await ProfileMutationProcessLease.AcquireAsync(Domain.applicationRoot,
                            Domain.profileRoot, exclusive: false, cancellationToken).ConfigureAwait(false);
                    lock (Domain.gate) { physical = actual; activated = true; }
                }
                else
                {
                    lock (Domain.gate)
                    {
                        if (!Domain.writers.Contains(Parent) || !Parent.IsPhysicallyActive)
                            throw new InvalidOperationException("The retained parent lost physical ownership.");
                        activated = true;
                    }
                }
                completion.TrySetResult();
            }
            catch (Exception error) { RecordBodyFailure(error); completion.TrySetException(error); }
        }

        public bool TryActivate()
        {
            TaskCompletionSource admitted;
            lock (Domain.gate)
            {
                if (closing) throw new InvalidOperationException("The mutation intent is retiring.");
                if (activation is not null) return activation.Task.IsCompletedSuccessfully;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); activation = admitted;
            }
            try
            {
                var borrowedRoot = Parent is null && Domain.TryBorrowOriginalRestoreExclusion(PhysicalResources);
                var actual = Parent is null && !borrowedRoot ? ProfileMutationProcessLease.TryAcquire(Domain.applicationRoot, Domain.profileRoot) : null;
                lock (Domain.gate)
                {
                    if (Parent is null && !borrowedRoot && actual is null)
                    {
                        admitted.TrySetException(new IOException("The shared mutation exclusion is busy; abandon this intent before retrying."));
                        _ = admitted.Task.Exception; // exact failed promise observed, never successful activation
                        return false;
                    }
                    if (Parent is not null && (!Domain.writers.Contains(Parent) || !Parent.IsPhysicallyActive))
                        throw new InvalidOperationException("The retained parent lost physical ownership.");
                    physical = actual; activated = true;
                }
                admitted.TrySetResult(); return true;
            }
            catch (Exception error) { RecordBodyFailure(error); admitted.TrySetException(error); throw; }
        }

        public IProfileMutationExecution EnterExecution()
        {
            Domain.RequireOriginalRestoreExecution();
            lock (Domain.gate)
            {
                if (closing || !Domain.writers.Contains(this) || !IsPhysicallyActive)
                    throw new InvalidOperationException("The mutation execution is unavailable.");
                if (Domain.executions.Count >= MaximumTickets)
                    throw new InvalidOperationException("The mutation execution budget is full.");
                var execution = new Execution(this, currentExecution.Value);
                Domain.executions.Add(execution);
                try
                {
                    activeExecutions.Add(execution);
                    currentExecution.Value = execution;
                    return execution;
                }
                catch
                {
                    Domain.executions.Remove(execution); activeExecutions.Remove(execution);
                    execution.Live = false; execution.Settlement.TrySetResult();
                    throw;
                }
            }
        }

        public Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(actualProducer);
            cancellationToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var execution = (Execution)EnterExecution();
            // Restore the caller's ambient state before starting the async body;
            // the exact registered execution is installed only in that body.
            try
            {
                currentExecution.Value = execution.Previous;
                _ = RunAsync(actualProducer, execution, completion); return completion.Task;
            }
            catch (Exception error)
            {
                RecordBodyFailure(error);
                try { execution.Dispose(); }
                catch (Exception retirement) { RecordRetirementFailure(retirement); }
                throw;
            }
        }

        private async Task RunAsync<T>(Func<Task<T>> producer, Execution execution, TaskCompletionSource<T> completion)
        {
            var prior = currentExecution.Value;
            try
            {
                currentExecution.Value = execution;
                completion.TrySetResult(await producer().ConfigureAwait(false));
            }
            catch (Exception error) { RecordBodyFailure(error); completion.TrySetException(error); }
            finally
            {
                try { execution.Dispose(); }
                catch (Exception retirement) { RecordRetirementFailure(retirement); }
                try { currentExecution.Value = prior; }
                catch (Exception retirement) { RecordRetirementFailure(retirement); }
            }
        }

        public void RecordBodyFailure(Exception error)
        {
            ArgumentNullException.ThrowIfNull(error);
            if (error is ProfileMutationRetirementException physicalFailure)
            {
                RecordBodyFailure(physicalFailure.InnerException!);
                foreach (var retirement in physicalFailure.RetirementFailures) RecordRetirementFailure(retirement);
                return;
            }
            lock (Domain.gate) firstFailure ??= error;
            Parent?.RecordBodyFailure(error);
        }
        public void RecordRetirementFailure(Exception error)
        {
            ArgumentNullException.ThrowIfNull(error);
            lock (Domain.gate) { firstFailure ??= error; if (retirementFailures.Count < 64) retirementFailures.Add(error); }
            Parent?.RecordRetirementFailure(error);
            if (Parent is null) Domain.originalRestoreRoot?.RecordRetirementFailure(error);
        }
        public void RetainPhysicalOwner(object actualOwner)
        {
            ArgumentNullException.ThrowIfNull(actualOwner);
            lock (Domain.gate)
            {
                if (retainedPhysicalOwners.Contains(actualOwner)) return;
                if (closing && !(currentExecution.Value is { } active && active.Live &&
                    Domain.executions.Contains(active) && IsAncestorOf(active.Owner)))
                    throw new InvalidOperationException("New physical owner admission is closed.");
                if (retainedPhysicalOwners.Count >= 8) throw new InvalidOperationException("The physical owner budget is full.");
                retainedPhysicalOwners.Add(actualOwner);
            }
        }
        public void AbandonSynchronous()
        {
            TaskCompletionSource admitted;
            ProfilePhysicalResourceLoan[] physicalLoans;
            ProfileDatabaseLifecycleResourceSlot[] lowerSlots;
            lock (Domain.gate)
            {
                if (closure is not null)
                {
                    if (!closure.Task.IsCompleted) throw new InvalidOperationException("Async intent retirement is already running.");
                    closure.Task.GetAwaiter().GetResult(); return;
                }
                if (activeExecutions.Count != 0 || Children.Count != 0 || activation?.Task.IsCompleted == false)
                    throw new InvalidOperationException("A synchronous abandon cannot wait for an admitted producer.");
                physicalLoans = retainedPhysicalOwners.OfType<ProfilePhysicalResourceLoan>().ToArray();
                lowerSlots = retainedPhysicalOwners.OfType<ProfileDatabaseLifecycleResourceSlot>().ToArray();
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); closing = true; closure = admitted;
            }
            Exception? retirement; lock (Domain.gate) retirement = retirementFailures.FirstOrDefault();
            foreach (var loan in physicalLoans)
                try { loan.DisposeSynchronously(); }
                catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
            foreach (var lower in lowerSlots)
                try { lower.DisposeSynchronously(); }
                catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
            if (physical is not null && retirement is null)
                try { physical.DisposeSynchronously(); }
                catch (Exception error) { retirement = error; RecordRetirementFailure(error); }
            lock (Domain.gate)
            {
                if (retirement is null) { retainedPhysicalOwners.Clear(); Domain.writers.Remove(this); Parent?.Children.Remove(this); }
                if (firstFailure is null) settled.TrySetResult(); else settled.TrySetException(firstFailure);
                if (retirement is null) admitted.TrySetResult(); else admitted.TrySetException(retirement);
            }
            if (retirement is not null) ExceptionDispatchInfo.Capture(retirement).Throw();
        }
        public Task AbandonAsync() => DisposeAsync().AsTask();
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (Domain.gate)
            {
                for (var active = currentExecution.Value; active is not null; active = active.Previous)
                    if (Domain.executions.Contains(active) && IsAncestorOf(active.Owner))
                        throw new InvalidOperationException("An admitted producer cannot retire its encompassing mutation intent.");
                if (closure is not null) return new ValueTask(closure.Task);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); closing = true; closure = admitted;
            }
            _ = CompleteRetirementAsync(admitted); return new ValueTask(admitted.Task);
        }
        internal bool IsAncestorOf(Writer child)
        { for (var owner = child; owner is not null; owner = owner.Parent) if (ReferenceEquals(owner, this)) return true; return false; }

        internal void RequireLowerPhysicalRetirement()
        {
            Exception? actualFailure;
            lock (Domain.gate)
            {
                actualFailure = retirementFailures.FirstOrDefault();
                foreach (var loan in retainedPhysicalOwners.OfType<ProfilePhysicalResourceLoan>())
                    actualFailure ??= loan.FirstRetirementFailure;
                foreach (var child in Children)
                    actualFailure ??= child.retirementFailures.FirstOrDefault();
                if (actualFailure is null && Children.Count != 0)
                    throw new InvalidOperationException("A lower descriptor cannot retire while an actual child is still retained.");
            }
            if (actualFailure is not null) ExceptionDispatchInfo.Capture(actualFailure).Throw();
        }

        public Task DrainAsync()
        {
            TaskCompletionSource admitted;
            lock (Domain.gate)
            {
                for (var active = currentExecution.Value; active is not null; active = active.Previous)
                    if (Domain.executions.Contains(active) && IsAncestorOf(active.Owner))
                        throw new InvalidOperationException("A producer cannot drain its encompassing mutation intent.");
                if (drain is not null) return drain.Task;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); closing = true; drain = admitted;
            }
            _ = CompleteDrainAsync(admitted); return admitted.Task;
        }

        private async Task CompleteDrainAsync(TaskCompletionSource completion)
        {
            try { await DrainCoreAsync(completion).ConfigureAwait(false); }
            catch (Exception error) { RecordBodyFailure(error); completion.TrySetException(error); }
        }

        private async Task DrainCoreAsync(TaskCompletionSource completion)
        {
            Task? started; lock (Domain.gate) started = activation?.Task;
            if (started is not null) try { await started.ConfigureAwait(false); } catch (Exception error) { RecordBodyFailure(error); }
            Execution[] running; lock (Domain.gate) running = activeExecutions.ToArray();
            foreach (var execution in running) await execution.Settlement.Task.ConfigureAwait(false);
            Writer[] children; lock (Domain.gate) children = Children.ToArray();
            foreach (var child in children)
                try { await child.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { RecordRetirementFailure(error); }
            // Producer errors are diagnostic facts of their original operation.
            // Drain does not rethrow an old failure as the current SQL result.
            completion.TrySetResult();
        }

        private async Task CompleteRetirementAsync(TaskCompletionSource completion)
        {
            try { await RetireAsync(completion).ConfigureAwait(false); }
            catch (Exception error)
            {
                RecordRetirementFailure(error); settled.TrySetException(FirstFailure ?? error);
                completion.TrySetException(error);
            }
        }

        internal Task RetireInnerPhysicalOwnersAsync()
        {
            RequireNotCurrentExecution(this);
            TaskCompletionSource admitted;
            lock (Domain.gate)
            {
                if (innerRetirement is not null) return innerRetirement;
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                innerRetirement = admitted.Task;
            }
            _ = CompleteInnerRetirementAsync(admitted);
            return admitted.Task;
        }

        private async Task CompleteInnerRetirementAsync(TaskCompletionSource completion)
        {
            try
            {
                await DrainAsync().ConfigureAwait(false);
                ProfilePhysicalResourceLoan[] physicalLoans;
                lock (Domain.gate) physicalLoans = retainedPhysicalOwners.OfType<ProfilePhysicalResourceLoan>().ToArray();
                foreach (var loan in physicalLoans)
                    try { await loan.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirementFailure(error); }
                Exception? failure;
                lock (Domain.gate) failure = retirementFailures.FirstOrDefault();
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
            catch (Exception error)
            {
                RecordRetirementFailure(error);
                completion.TrySetException(error);
            }
        }

        internal void RetireInnerPhysicalOwnersSynchronously()
        {
            ProfilePhysicalResourceLoan[] physicalLoans;
            lock (Domain.gate)
            {
                // The synchronous failed-acquisition path cannot join children
                // or an unfinished retirement; their actual custody is retained.
                if (Children.Count != 0)
                    throw new InvalidOperationException("Synchronous physical retirement cannot join an admitted child.");
                if (innerRetirement is { } previous)
                {
                    if (!previous.IsCompleted)
                        throw new InvalidOperationException("The actual inner retirement is still running.");
                    previous.GetAwaiter().GetResult(); return;
                }
                physicalLoans = retainedPhysicalOwners.OfType<ProfilePhysicalResourceLoan>().ToArray();
            }
            foreach (var loan in physicalLoans)
                try { loan.DisposeSynchronously(); }
                catch (Exception error) { RecordRetirementFailure(error); }
            Exception? failure;
            lock (Domain.gate) failure = retirementFailures.FirstOrDefault();
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private async Task RetireAsync(TaskCompletionSource completion)
        {
            Exception? retirement = null;
            try { await DrainAsync().ConfigureAwait(false); }
            catch (Exception error) { retirement = error; RecordRetirementFailure(error); }
            try { await RetireInnerPhysicalOwnersAsync().ConfigureAwait(false); }
            catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
            ProfileDatabaseLifecycleResourceSlot[] lowerSlots;
            lock (Domain.gate) lowerSlots = retainedPhysicalOwners.OfType<ProfileDatabaseLifecycleResourceSlot>().ToArray();
            foreach (var lower in lowerSlots)
                try { await lower.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { retirement ??= error; RecordRetirementFailure(error); }
            lock (Domain.gate) retirement ??= retirementFailures.FirstOrDefault();
            var retirementConfirmed = retirement is null;
            if (physical is not null && retirementConfirmed)
                try { await physical.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { retirement ??= error; retirementConfirmed = false; RecordRetirementFailure(error); }
            lock (Domain.gate)
            {
                if (retirementConfirmed && retirementFailures.Count == 0)
                { retainedPhysicalOwners.Clear(); Domain.writers.Remove(this); Parent?.Children.Remove(this); }
                // Failed lower or protocol retirement retains the exact owner.
                if (firstFailure is null) settled.TrySetResult(); else settled.TrySetException(firstFailure);
                if (retirement is null) completion.TrySetResult(); else completion.TrySetException(retirement);
            }
        }
    }

    private sealed class Execution(Writer owner, Execution? previous) : IProfileMutationExecution
    {
        internal Writer Owner { get; } = owner;
        internal Execution? Previous { get; } = previous;
        internal bool Live = true;
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            lock (Owner.Domain.gate)
            {
                if (!Live) return;
                Live = false; Owner.Domain.executions.Remove(this); Owner.activeExecutions.Remove(this);
                Settlement.TrySetResult();
                if (ReferenceEquals(currentExecution.Value, this)) currentExecution.Value = Previous;
            }
        }
    }

    private sealed class Pause(ProfileMutationDomain domain, Writer[] originalWriters) : IProfileMutationPause
    {
        internal readonly TaskCompletionSource<IProfileMutationPause> Admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly HashSet<ProfileMutationReadLease> Reads = new(ReferenceEqualityComparer.Instance);
        private readonly object closeGate = new();
        private ProfileMutationProcessLease? physical;
        private Task? close;
        private bool retiring;
        public Exception? FirstFailure { get; private set; }
        public bool IsExclusive => physical?.IsHeld == true && !retiring;
        internal bool IsPhysicallyHeld => physical?.IsHeld == true;
        internal void Start(CancellationToken cancellationToken) => _ = StartAsync(cancellationToken);
        private async Task StartAsync(CancellationToken cancellationToken)
        {
            Exception? first = null;
            foreach (var writer in originalWriters)
                try { await writer.Settlement.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            try
            {
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                physical = await ProfileMutationProcessLease.AcquireAsync(domain.applicationRoot,
                    domain.profileRoot, exclusive: true, cancellationToken).ConfigureAwait(false);
                Admission.TrySetResult(this);
            }
            catch (Exception error)
            {
                FirstFailure = error;
                lock (domain.gate)
                {
                    // Known failed acquisition with all prior owners retired may
                    // resume writers. Uncertain OS retirement retains the seal.
                    if (error is not ProfileMutationRetirementException &&
                        originalWriters.All(x => !domain.writers.Contains(x)) && physical is null &&
                        ReferenceEquals(domain.pause, this))
                    { domain.pause = null; domain.sealedForPause = false; }
                }
                Admission.TrySetException(error); Settlement.TrySetException(error);
            }
        }
        public ValueTask DisposeAsync()
        {
            if (currentRead.Value is { } read && ReferenceEquals(read.Owner.Domain, domain))
                throw new InvalidOperationException("A capture read cannot retire its encompassing pause.");
            TaskCompletionSource admitted;
            lock (domain.gate)
            lock (closeGate)
            {
                if (close is not null) return new ValueTask(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); retiring = true; close = admitted.Task;
            }
            _ = CompleteCloseAsync(admitted); return new ValueTask(admitted.Task);
        }
        private async Task CompleteCloseAsync(TaskCompletionSource completion)
        {
            try { await CloseAsync().ConfigureAwait(false); completion.TrySetResult(); }
            catch (Exception error)
            {
                FirstFailure ??= error;
                Settlement.TrySetException(FirstFailure);
                completion.TrySetException(error);
            }
        }
        private async Task CloseAsync()
        {
            Exception? first = FirstFailure;
            try { await Admission.Task.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            ProfileMutationReadLease[] retained; lock (domain.gate) retained = Reads.ToArray();
            foreach (var read in retained)
                try { await read.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            var confirmed = retained.All(x => x.PhysicalRetirementConfirmed);
            // Unknown lower retirement retains the exact exclusive owner. A
            // failed read body with confirmed close is not such a debt.
            if (physical is not null && confirmed) try { await physical.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; confirmed = false; }
            lock (domain.gate)
            {
                if (first is null && confirmed && ReferenceEquals(domain.pause, this))
                { domain.pause = null; domain.sealedForPause = false; }
            }
            FirstFailure = first;
            if (first is null) Settlement.TrySetResult(); else Settlement.TrySetException(first);
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
