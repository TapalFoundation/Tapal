using System.Runtime.ExceptionServices;
using Tapal.Data.Store.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store;

// A private actor for configured catalog/creator entry points. Its finite registry
// and registered producer identities own real work; paths and parsed profile facts
// neither grant selected-store ownership nor authorize native/history effects.
internal sealed class RuleProfileRootIoAdmission : IAsyncDisposable
{
    private static readonly object registryGate = new();
    private static readonly HashSet<RuleProfileRootIoAdmission> owners = new(ReferenceEqualityComparer.Instance);
    private static readonly AsyncLocal<Execution?> current = new();
    private readonly object gate = new();
    private readonly HashSet<Execution> executions = new(ReferenceEqualityComparer.Instance);
    private readonly List<IAsyncDisposable> lowerOwners = new(16);
    private readonly HashSet<object> actualOwners = new(64, ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IAsyncDisposable, Task> externalRetirements = new(16, ReferenceEqualityComparer.Instance);
    private Exception? unconfirmedExternalRetirement;
    private OriginalFileEffectRegistration? fileEffects;
    private sealed class OriginalFileEffectRegistration(SupportedRestoreFileEffectFamily family,
        IAsyncDisposable actualOwner, SupportedRestoreFileEffectObservation observation,
        OriginalFileEffectRegistration? next)
    {
        internal readonly SupportedRestoreFileEffectFamily Family = family;
        internal readonly IAsyncDisposable ActualOwner = actualOwner;
        internal readonly SupportedRestoreFileEffectObservation Observation = observation;
        internal readonly OriginalFileEffectRegistration? Next = next;
        internal readonly TaskCompletionSource Retirement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool RetirementLaunched;
    }
    private readonly RuleProfileRootIoAdmission? parent;
    private readonly string applicationRoot;
    private readonly Action<bool>? rejectSelectedSelfWait;
    private ProfileMutationProcessLease.RootControl? application;
    private bool borrowedApplication, closing;
    private Task? close, failedConstructorRetirement;
    private Exception? firstBodyFailure, firstRetirementFailure;
    internal ProfilePhysicalResourceLoan PhysicalResources { get; }

    private RuleProfileRootIoAdmission(string configuredRoot, RuleProfileRootIoAdmission? parent)
    {
        applicationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configuredRoot)); this.parent = parent;
        PhysicalResources = new(RecordRetirementFailure);
        rejectSelectedSelfWait = ProfileMutationDomain.CaptureIndependentRootSelfWaitGuard(applicationRoot);
    }

    internal static RuleProfileRootIoAdmission Reserve(string configuredApplicationRoot, object? actualOwner = null)
    {
        var active = Current;
        var owner = new RuleProfileRootIoAdmission(configuredApplicationRoot, active);
        if (actualOwner is not null) owner.actualOwners.Add(actualOwner);
        ProfileMutationDomain.RequireIndependentRootEntry(owner.applicationRoot);
        if (active is not null && !SameRoot(active.applicationRoot, owner.applicationRoot))
            throw new InvalidOperationException("An independent root producer cannot enter a different application root.");
        lock (registryGate)
        {
            if (owners.Count >= 128) throw new InvalidOperationException("The root-IO owner budget is full.");
            owners.Add(owner);
        }
        try { active?.PhysicalResources.Retain(owner); }
        catch { lock (registryGate) owners.Remove(owner); throw; }
        return owner;
    }

    private static bool SameRoot(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    internal void RetireFailedConstructor()
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (failedConstructorRetirement is not null) return;
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            failedConstructorRetirement = admitted.Task;
        }
        _ = RetireFailedConstructorActualAsync(admitted);
    }
    private async Task RetireFailedConstructorActualAsync(TaskCompletionSource completion)
    {
        try { await DisposeAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error)
        {
            RecordRetirementFailure(error);
            // The cached real close remains faulted and retains uncertain owners.
            // The constructor's original exception stays outward and no rejected
            // object requires an unowned fire-and-forget cleanup.
            completion.TrySetResult();
        }
    }

    internal bool IsOpen { get { lock (gate) return !closing; } }

    internal static RuleProfileRootIoAdmission? Current
    {
        get
        {
            if (current.Value is not { } execution) return null;
            lock (execution.Owner.gate)
                return execution.Live && execution.Owner.executions.Contains(execution) ? execution.Owner : null;
        }
    }
    internal static ProfilePhysicalResourceLoan? CurrentPhysicalResources => current.Value is { } active &&
        ReferenceEquals(Current, active.Owner) ? active.PhysicalResources : null;

    internal static void RequireNotCurrentApplicationProducer(string actualApplicationRoot)
    {
        for (var active = current.Value; active is not null; active = active.Previous)
        {
            lock (active.Owner.gate)
            {
                if (active.Live && active.Owner.executions.Contains(active) && SameRoot(active.Owner.applicationRoot, actualApplicationRoot))
                    throw new InvalidOperationException("A root producer cannot wait for its own application exclusion.");
            }
        }
    }
    internal static void RequireNoInactiveApplicationOwners(string actualApplicationRoot)
        => _ = CheckNoInactiveApplicationOwners(actualApplicationRoot, allowInactiveRefusal: false);

    // False means exactly the original inactive-owner policy refused BEFORE
    // capture admission. Actual retirement debt still throws unchanged.
    internal static bool TryRequireNoInactiveApplicationOwners(string actualApplicationRoot)
        => CheckNoInactiveApplicationOwners(actualApplicationRoot, allowInactiveRefusal: true);

    private static bool CheckNoInactiveApplicationOwners(string actualApplicationRoot, bool allowInactiveRefusal)
    {
        lock (registryGate)
        {
            foreach (var owner in owners)
            {
                lock (owner.gate)
                {
                    if (!SameRoot(owner.applicationRoot, actualApplicationRoot)) continue;
                    if (owner.firstRetirementFailure is not null || owner.unconfirmedExternalRetirement is not null ||
                        owner.close is { IsCompletedSuccessfully: false })
                        throw new InvalidOperationException("Actual root retirement must settle successfully before capture.");
                    if (!owner.closing && owner.application is not null && owner.executions.Count == 0)
                    {
                        if (allowInactiveRefusal) return false;
                        throw new InvalidOperationException("An inactive creation/restore owner must finish or close before capture.");
                    }
                }
            }
        }
        return true;
    }

    internal void RequireCurrent()
    {
        if (!ReferenceEquals(Current, this)) throw new InvalidOperationException("The exact root producer is not currently admitted.");
        lock (registryGate) if (!owners.Contains(this)) throw new InvalidOperationException("The root owner is not registered.");
    }
    internal string SupportedRestoreApplicationRoot => applicationRoot;
    internal bool HoldsExactSupportedRestoreProfileControls(string exactProfileRoot)
    {
        lock (gate)
        {
            if (closing || application is not { } actualApplication || firstRetirementFailure is not null ||
                unconfirmedExternalRetirement is not null) return false;
            foreach (var retained in lowerOwners)
                if (retained is ProfileMutationProcessLease.RootControl control &&
                    control.IsExactHeldProfileControl(exactProfileRoot, actualApplication)) return true;
            return false;
        }
    }
    internal void RequireExactSupportedRestoreProfileControls(string exactProfileRoot)
    {
        RequireCurrent();
        if (!HoldsExactSupportedRestoreProfileControls(exactProfileRoot))
            throw new InvalidOperationException("The original Root does not own this exact fresh profile control.");
    }

    internal void RequireNotCurrentProducer()
    {
        for (var active = current.Value; active is not null; active = active.Previous)
        {
            lock (active.Owner.gate)
            {
                if (!active.Live || !active.Owner.executions.Contains(active)) continue;
                for (var ancestor = active.Owner; ancestor is not null; ancestor = ancestor.parent)
                    if (ReferenceEquals(ancestor, this))
                        throw new InvalidOperationException("A root producer cannot close its encompassing owner.");
            }
        }
    }
    internal Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        Execution<T> admitted;
        lock (gate)
        {
            if (closing || executions.Count >= 64) throw new InvalidOperationException("Root producer admission is closed or full.");
            admitted = new(this, actualProducer, current.Value);
            executions.Add(admitted); // both completion identities exist before launch
        }
        _ = RunActualAsync(admitted); return admitted.Result.Task;
    }
    private async Task RunActualAsync<T>(Execution<T> execution)
    {
        T? result = default; Exception? first = null; IDisposable? selected = null;
        try
        {
            current.Value = execution;
            selected = ProfileMutationDomain.SuspendSelectedExecutionForRootIo(this);
            execution.ActualProducer = execution.Producer();
            if (execution.ActualProducer is null) throw new InvalidOperationException("The root producer supplied no actual task.");
            result = await execution.ActualProducer.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { selected?.Dispose(); }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) { execution.Live = false; executions.Remove(execution); }
            execution.Settled.TrySetResult(); // before fallible ambient restoration
            try { current.Value = execution.Previous; }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        }
        if (first is null) execution.Result.TrySetResult(result!); else execution.Result.TrySetException(first);
    }
    private abstract class Execution(RuleProfileRootIoAdmission owner, Execution? previous, ProfilePhysicalResourceLoan? physical = null)
    {
        internal readonly RuleProfileRootIoAdmission Owner = owner;
        internal readonly Execution? Previous = previous;
        internal readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ProfilePhysicalResourceLoan PhysicalResources = physical ?? owner.PhysicalResources;
        internal bool Live = true;
    }
    private sealed class Execution<T>(RuleProfileRootIoAdmission owner, Func<Task<T>> producer, Execution? previous)
    : Execution(owner, previous)
    {
        internal readonly Func<Task<T>> Producer = producer;
        internal readonly TaskCompletionSource<T> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<T>? ActualProducer;
    }

    internal async Task AcquireApplicationAsync(bool allowProvision, bool exclusive,
        Action? bootstrapMissingApplication, CancellationToken token)
    {
        RequireCurrent();
        if (application is not null) { application.RequireHeld(); return; }
        if (parent?.application is { } inherited)
        {
            inherited.RequireHeld(); application = inherited; borrowedApplication = true; return;
        }
        // This positively configured bootstrap is owned in memory and by an
        // actual producer. An absent directory cannot yet supply global exclusion.
        // Do not advertise successful exclusion until the descriptor below exists.
        for (DirectoryInfo? ancestor = new(applicationRoot); ancestor is not null; ancestor = ancestor.Parent)
            if (ancestor.LinkTarget is not null || (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new IOException("The configured root has a linked ancestor.");
        var protocolPath = Path.Combine(applicationRoot, ".tapal-profile-mutation.application-io.v1.lock");
        rejectSelectedSelfWait?.Invoke(exclusive || (allowProvision && !File.Exists(protocolPath)));
        if (bootstrapMissingApplication is not null && !Directory.Exists(applicationRoot)) bootstrapMissingApplication();
        var retained = new ProfileMutationProcessLease.RootControl(applicationRoot);
        application = retained; // actual custody before any open/native/provision callback
        await retained.AcquireAsync(exclusive, allowProvision, token).ConfigureAwait(false);
    }
    internal async Task AcquireCollectionControlAsync(string actualCollection, bool allowProvision)
    {
        RequireCurrent(); application?.RequireHeld();
        if (application is null) throw new InvalidOperationException("Application exclusion must precede collection exclusion.");
        var retained = new ProfileMutationProcessLease.RootControl(actualCollection, application);
        RetainLower(retained);
        await retained.AcquireAsync(false, allowProvision, CancellationToken.None).ConfigureAwait(false);
    }
    internal async Task AcquireExistingProfileControlAsync(string actualProfileDirectory)
    {
        RequireCurrent(); application?.RequireHeld();
        if (application is null) throw new InvalidOperationException("Application exclusion must precede profile exclusion.");
        var retained = new ProfileMutationProcessLease.RootControl(actualProfileDirectory, application);
        RetainLower(retained);
        await retained.AcquireAsync(false, false, CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task AcquireNewProfileControlAsync(string actualProfileDirectory)
    {
        RequireCurrent(); application?.RequireHeld();
        if (application is null) throw new InvalidOperationException("Application exclusion must precede profile exclusion.");
        var retained = new ProfileMutationProcessLease.RootControl(actualProfileDirectory, application);
        RetainLower(retained);
        await retained.AcquireAsync(exclusive: false, allowProvision: true, CancellationToken.None).ConfigureAwait(false);
    }
    internal void RetainLower(IAsyncDisposable actual)
    {
        lock (gate)
        {
            if (closing || lowerOwners.Count >= 16) throw new InvalidOperationException("Root lower-owner admission is closed or full.");
            lowerOwners.Add(actual);
        }
    }
    internal async Task<ProfileOwnedDatabaseLease> AcquireLifecycleAsync(string actualPath, bool requireExisting,
        CancellationToken token, bool requireNewLock = false,
        ProfileOwnedDatabaseLease.FreshDocumentLockObservation? freshLockObservation = null)
    {
        RequireCurrent(); application?.RequireHeld();
        if (application is null) throw new InvalidOperationException("Application exclusion must precede lifecycle exclusion.");
        if (!Path.GetFullPath(actualPath).StartsWith(applicationRoot + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        throw new InvalidOperationException("The lower lifecycle is outside its configured root.");
        var childPhysical = new ProfilePhysicalResourceLoan(RecordRetirementFailure);
        PhysicalResources.Retain(childPhysical);
        var retained = new ProfileDatabaseLifecycleResourceSlot(RecordRetirementFailure, childPhysical,
            () => { RequireConfirmedHigherRetirement(); return Task.CompletedTask; }, RequireConfirmedHigherRetirement);
        RetainLower(retained); // retains failed acquisition/close, including each raw contention attempt
        freshLockObservation?.RetainOriginalSlotBeforeFactory(retained);
        var diagnostics = new ClaimedProviderDiagnosticFaultScope(RecordBodyFailure, retained.RecordRetirementFailure);
        try
        {
            var actual = await LocalDatabaseLease.AcquireForProfileAsync(actualPath, token, requireExisting,
                diagnostics, retained.RetainActual, retained.ConfirmAttemptRetired, requireNewLock, freshLockObservation).ConfigureAwait(false);
            var issued = new ProfileOwnedDatabaseLease(actual, null, retained, this, childPhysical,
                requireNewLock ? Path.GetFullPath(actualPath) + ".lifecycle.lock" : null);
            freshLockObservation?.RetainGenuinelyIssuedLease(issued);
            return issued;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    internal T Observe<T>(Func<T> actualObservation)
    {
        ArgumentNullException.ThrowIfNull(actualObservation);
        if (ReferenceEquals(Current, this)) return actualObservation();
        ProfileMutationDomain.RequireIndependentRootEntry(applicationRoot);
        var admitted = new PhysicalExecution(this, PhysicalResources, current.Value);
        lock (gate)
        {
            if (closing || executions.Count >= 64) throw new InvalidOperationException("Root observation admission is closed or full.");
            executions.Add(admitted);
        }
        IDisposable? selected = null; Exception? first = null; T? result = default;
        try
        {
            current.Value = admitted;
            selected = ProfileMutationDomain.SuspendSelectedExecutionForRootIo(this);
            result = actualObservation();
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { selected?.Dispose(); } catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            try { admitted.Dispose(); } catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }

    internal IProfileMutationExecution EnterPhysicalExecution(ProfilePhysicalResourceLoan actualPhysical)
    {
        RequireCurrent();
        var admitted = new PhysicalExecution(this, actualPhysical, current.Value);
        lock (gate)
        {
            if (closing || executions.Count >= 64) throw new InvalidOperationException("Root physical producer admission is closed or full.");
            executions.Add(admitted);
        }
        try { current.Value = admitted; return admitted; }
        catch
        {
            lock (gate) { admitted.Live = false; executions.Remove(admitted); }
            admitted.Settled.TrySetResult(); throw;
        }
    }
    private sealed class PhysicalExecution(RuleProfileRootIoAdmission owner,
        ProfilePhysicalResourceLoan actualPhysical, Execution? previous) : Execution(owner, previous, actualPhysical), IProfileMutationExecution
    {
        public void Dispose()
        {
            lock (Owner.gate)
            {
                if (!Live) return;
                Live = false; Owner.executions.Remove(this);
            }
            Settled.TrySetResult();
            try { current.Value = Previous; }
            catch (Exception error) { Owner.RecordRetirementFailure(error); throw; }
        }
    }
    internal void RequireNotCurrentPhysicalProducer(ProfilePhysicalResourceLoan actualPhysical)
    {
        for (var active = current.Value; active is not null; active = active.Previous)
            lock (gate)
                if (active.Live && executions.Contains(active) && ReferenceEquals(active.PhysicalResources, actualPhysical))
                    throw new InvalidOperationException("A root physical producer cannot close its encompassing lifecycle.");
    }

    internal async Task<FileStream> CreatePrivateFileAsync(string path, Action<FileStream>? adoptActualLower = null)
    {
        RequireCurrent();
        var resources = CurrentPhysicalResources ?? throw new InvalidOperationException("The private file has no actual producer loan.");
        var physical = adoptActualLower is null ? new PrivateFileOwner() : null;
        if (physical is not null) resources.Retain(physical); // before Unix/Windows physical factory
        void Adopt(FileStream actual)
        {
            if (physical is not null)
            {
                physical.Actual = actual; // custody before fallible alias admission
                resources.BindPhysicalAlias(actual, physical);
            }
            else adoptActualLower!(actual); // the genuine claim owner was retained before this call
        }
        try
        {
            if (OperatingSystem.IsWindows())
                return await WindowsOwnerOnlyTemporaryFile.CreateOwnedAsync(path,
                actual => { if (actual is FileStream file) Adopt(file); else resources.Retain(actual); },
                actual => new ValueTask(resources.RetireAsync(actual)), CancellationToken.None).ConfigureAwait(false);
            var created = FreshProfilePhysicalClaim.CreatePrivateFile(path);
            Adopt(created); return created;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    private sealed class PrivateFileOwner : IAsyncDisposable
    {
        internal FileStream? Actual;
        private readonly object gate = new();
        private Task? close;
        public ValueTask DisposeAsync()
        {
            TaskCompletionSource admitted;
            lock (gate)
            {
                if (close is not null) return new(close);
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
            }
            _ = CloseActualAsync(admitted); return new(admitted.Task);
        }
        private async Task CloseActualAsync(TaskCompletionSource completion)
        {
            try
            {
                if (Actual is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
                Actual = null; completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }
    }

    internal void RetainActualOwner(object actual)
    {
        lock (gate)
        {
            if (closing || actualOwners.Count >= 64) throw new InvalidOperationException("Root actual-owner admission is closed or full.");
            actualOwners.Add(actual);
        }
    }
    internal void RetainOriginalAppearanceUncertainty(ISupportedRestoreAppearanceTarget actual) =>
        RetainOriginalFileEffect(SupportedRestoreFileEffectFamily.Appearance, actual,
            actual.PhysicalUncertainty.OriginalFileEffect);
    internal void RetainOriginalTaskOutcomeUncertainty(ISupportedRestoreLocalTaskTarget actual) =>
        RetainOriginalFileEffect(SupportedRestoreFileEffectFamily.TaskOutcome, actual, actual.PhysicalUncertainty);
    internal void RetainOriginalMailOutcomeUncertainty(SupportedRestoreMailAssetOutcomeResource actual) =>
        RetainOriginalFileEffect(SupportedRestoreFileEffectFamily.MailAssetOutcome, actual, actual.PhysicalUncertainty);
    private void RetainOriginalFileEffect(SupportedRestoreFileEffectFamily family,
        IAsyncDisposable actual, SupportedRestoreFileEffectObservation observation)
    {
        RequireCurrent();
        // Trusted typed issuer reads the sealed core outside both Root locks.
        lock (registryGate)
        {
            var reachedCount = 0;
            for (var reached = this; reached is not null; reached = reached.parent)
                lock (reached.gate)
                {
                    var count = 0;
                    for (var registered = reached.fileEffects; registered is not null; registered = registered.Next)
                    {
                        count++;
                        if (registered.Family == family || ReferenceEquals(registered.ActualOwner, actual))
                            throw new InvalidOperationException("The original file-effect family is already retained.");
                    }
                    if (checked(++reachedCount) > 128 || reached.closing || !owners.Contains(reached) || count >= 3 ||
                        !reached.actualOwners.Contains(actual) && reached.actualOwners.Count >= 64 ||
                        reached.externalRetirements.ContainsKey(actual) || reached.externalRetirements.Count >= 16)
                        throw new InvalidOperationException("The original file-effect admission is unavailable.");
                }
            for (var reached = this; reached is not null; reached = reached.parent)
                lock (reached.gate)
                {
                    // Memory-only bounded controls are charged before this typed
                    // registration. A partial allocation refusal launches no effect.
                    var registration = new OriginalFileEffectRegistration(family, actual, observation, reached.fileEffects);
                    reached.actualOwners.Add(actual);
                    reached.externalRetirements.Add(actual, registration.Retirement.Task);
                    reached.fileEffects = registration;
                }
        }
    }
    internal bool HasRegisteredFileEffectUncertainty
    {
        get
        {
            lock (gate)
                for (var actual = fileEffects; actual is not null; actual = actual.Next)
                    if (actual.Observation.Actual != SupportedRestoreFileEffectUncertainty.None) return true;
            return false;
        }
    }
    private bool IsRegisteredFileEffectUncertainty(Exception error)
    {
        lock (gate)
            for (var actual = fileEffects; actual is not null; actual = actual.Next)
                if (actual.Observation.Actual != SupportedRestoreFileEffectUncertainty.None &&
                    ReferenceEquals(error, actual.Observation.Refusal)) return true;
        return false;
    }
    internal Task RetireExternalAsync(IAsyncDisposable actual)
    {
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (!actualOwners.Contains(actual)) throw new InvalidOperationException("The actual native/helper owner was not retained before its producer.");
            OriginalFileEffectRegistration? registered = null;
            for (var candidate = fileEffects; candidate is not null; candidate = candidate.Next)
                if (ReferenceEquals(candidate.ActualOwner, actual)) { registered = candidate; break; }
            if (registered is not null)
            {
                admitted = registered.Retirement; // retained before effect factories
                if (registered.RetirementLaunched) return admitted.Task;
                registered.RetirementLaunched = true;
            }
            else
            {
                if (externalRetirements.TryGetValue(actual, out var existing)) return existing;
                if (externalRetirements.Count >= 16) throw new InvalidOperationException("External retirement admission is full.");
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                externalRetirements.Add(actual, admitted.Task);
            }
        }
        _ = RetireExternalActualAsync(actual, admitted); return admitted.Task;
    }
    private async Task RetireExternalActualAsync(IAsyncDisposable actual, TaskCompletionSource completion)
    {
        try { await actual.DisposeAsync().ConfigureAwait(false); completion.TrySetResult(); }
        catch (Exception error)
        {
            // The external close API may also report historical A. Its failed
            // actual cached completion cannot confirm retirement; retain this
            // exact owner/task without inventing B or consulting captured facts.
            lock (gate) unconfirmedExternalRetirement ??= error;
            completion.TrySetException(error);
        }
    }

    internal void RecordBodyFailure(Exception error) { lock (gate) firstBodyFailure ??= error; }
    internal void RecordRetirementFailure(Exception error)
    {
        if (IsRegisteredFileEffectUncertainty(error))
        {
            // This exact opted-in refusal is not an observed native cleanup B.
            lock (gate) unconfirmedExternalRetirement ??= error;
            return;
        }
        lock (gate) firstRetirementFailure ??= error;
        parent?.RecordRetirementFailure(error); // diagnostics only; never an upward close/wait
    }
    internal Task RetirePhysicalAsync(IAsyncDisposable actual) => PhysicalResources.RetireAsync(actual);
    internal void RequireConfirmedHigherRetirement()
    {
        if (PhysicalResources.FirstRetirementFailure is { } loanFailure) ExceptionDispatchInfo.Capture(loanFailure).Throw();
        lock (gate)
        {
            if (firstRetirementFailure is { } actualFailure) ExceptionDispatchInfo.Capture(actualFailure).Throw();
            if (unconfirmedExternalRetirement is { } externalFailure) ExceptionDispatchInfo.Capture(externalFailure).Throw();
            for (var actual = fileEffects; actual is not null; actual = actual.Next)
                if (actual.Observation.Actual != SupportedRestoreFileEffectUncertainty.None)
                    ExceptionDispatchInfo.Capture(actual.Observation.Refusal).Throw();
        }
    }
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentProducer();
        Execution[] actualExecutions; TaskCompletionSource admitted;
        // Serializes only new opt-in registration against this original close
        // snapshot; no callbacks or disposal run under either admission lock.
        lock (registryGate)
        lock (gate)
        {
            if (close is not null) return new(close);
            actualExecutions = executions.ToArray();
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            closing = true; close = admitted.Task;
        }
        _ = CloseActualAsync(actualExecutions, admitted); return new(admitted.Task);
    }
    private async Task CloseActualAsync(Execution[] actualExecutions, TaskCompletionSource completion)
    {
        try
        {
            foreach (var execution in actualExecutions) await execution.Settled.Task.ConfigureAwait(false);
            // Attempt each independent actual child in the accepted
            // Appearance-then-Task-then-Mail order, including after a refusal.
            Exception? originalExternalFailure = null;
            for (var role = 1; role <= 3; role++)
            {
                OriginalFileEffectRegistration? registeredFileEffect = null;
                lock (gate)
                    for (var candidate = fileEffects; candidate is not null; candidate = candidate.Next)
                        if ((int)candidate.Family == role) { registeredFileEffect = candidate; break; }
                if (registeredFileEffect is null) continue;
                try { await RetireExternalAsync(registeredFileEffect.ActualOwner).ConfigureAwait(false); }
                catch (Exception error)
                {
                    lock (gate) originalExternalFailure ??= unconfirmedExternalRetirement ?? error;
                }
            }
            if (originalExternalFailure is not null) ExceptionDispatchInfo.Capture(originalExternalFailure).Throw();
            // The actual cached appearance child settles before a generic loan
            // can close its nested Root. A refusal retains dependent lower owners.
            lock (gate) if (unconfirmedExternalRetirement is { } externalFailure)
            ExceptionDispatchInfo.Capture(externalFailure).Throw();
            await PhysicalResources.DisposeAsync().ConfigureAwait(false);
            RequireConfirmedHigherRetirement();
            for (var i = lowerOwners.Count - 1; i >= 0; --i)
            {
                await lowerOwners[i].DisposeAsync().ConfigureAwait(false);
                lowerOwners.RemoveAt(i); // confirmed only; a failure keeps this and dependent lower owners
            }
            if (!borrowedApplication && application is { } actual)
            await actual.DisposeAsync().ConfigureAwait(false);
            application = null;
            lock (registryGate) owners.Remove(this);
            completion.TrySetResult();
        }
        catch (Exception error) { RecordRetirementFailure(error); completion.TrySetException(error); }
    }
}
