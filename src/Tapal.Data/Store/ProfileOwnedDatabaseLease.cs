using System.Runtime.ExceptionServices;
using Microsoft.Win32.SafeHandles;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>Retains an actual lifecycle descriptor and its outer mutation intent.</summary>
public sealed class ProfileOwnedDatabaseLease : IAsyncDisposable
{
    private readonly FileStream actual;
    private readonly IProfileMutationWriter? writer;
    private readonly ProfileDatabaseLifecycleResourceSlot? physicalSlot;
    private readonly RuleProfileRootIoAdmission? independentRoot;
    private readonly ProfilePhysicalResourceLoan? independentPhysical;
    private readonly string? exclusiveRestoreLockPath;
    private readonly object gate = new();
    private Task? close;
    private OriginalNotificationRetirement? notificationRetirement;
    internal ProfileOwnedDatabaseLease(FileStream actual, IProfileMutationWriter? writer,
        ProfileDatabaseLifecycleResourceSlot? physicalSlot = null,
        RuleProfileRootIoAdmission? independentRoot = null, ProfilePhysicalResourceLoan? independentPhysical = null,
        string? exclusiveRestoreLockPath = null)
    {
        this.actual = actual; this.writer = writer; this.physicalSlot = physicalSlot;
        this.independentRoot = independentRoot; this.independentPhysical = independentPhysical;
        this.exclusiveRestoreLockPath = exclusiveRestoreLockPath;
        writer?.RetainPhysicalOwner(this);
    }
    // Data only: no file/lease/ownership grant and no externally issued writer.
    public sealed class FreshDocumentLockObservation
    {
        internal FreshDocumentLockObservation() { }
        private int factoryState;
        private ProfileDatabaseLifecycleResourceSlot? originalSlot;
        private ProfileOwnedDatabaseLease? issuedLease;
        public ProfileOwnedDatabaseLease? ActualIssuedLease => Volatile.Read(ref issuedLease);
        internal void RetainOriginalSlotBeforeFactory(ProfileDatabaseLifecycleResourceSlot actual) => originalSlot = actual;
        internal void RetainGenuinelyIssuedLease(ProfileOwnedDatabaseLease actual) => Volatile.Write(ref issuedLease, actual);
        // Only the exact original child has disposal custody here. Both actual
        // owners cache their close; this never retires or waits for a Root.
        public ValueTask RetireActualRetainedChildAsync() => ActualIssuedLease is { } issued ? issued.DisposeAsync() :
            originalSlot is { } slot ? slot.DisposeAsync() : ValueTask.CompletedTask;
        public bool FactoryAttempted => Volatile.Read(ref factoryState) != 0;
        public bool ActualStreamReturned => Volatile.Read(ref factoryState) == 2;
        internal void ObserveFactoryAttempted() => Volatile.Write(ref factoryState, 1);
        internal void ObserveActualStreamReturned() => Volatile.Write(ref factoryState, 2);
    }
    public SafeFileHandle SafeFileHandle => actual.SafeFileHandle;
    internal FileStream ActualFile => actual;
    // Only a genuinely exclusive fresh lock on this live original Root lease
    // may supply this assertion. The observer borrows; it owns no descriptor.
    public void RequireActualFreshDocumentLock(string actualDatabasePath)
    {
        lock (gate)
        {
            if (close is not null || independentRoot is null || exclusiveRestoreLockPath is null ||
                !string.Equals(exclusiveRestoreLockPath, Path.GetFullPath(actualDatabasePath) + ".lifecycle.lock", StringComparison.Ordinal))
                throw new InvalidOperationException("The original exclusive document lease is unavailable.");
            independentRoot.RequireCurrent();
            try { LocalDatabaseLease.RequireActualNamedFreshLock(actual.SafeFileHandle, exclusiveRestoreLockPath); }
            catch (Exception error) { RecordBodyFailure(error); throw; }
        }
    }
    public IProfileMutationExecution EnterExecution()
    {
        try { return writer?.EnterExecution() ?? independentRoot?.EnterPhysicalExecution(independentPhysical!) ?? EmptyExecution.Instance; }
        catch (Exception bodyFailure) { RecordBodyFailure(bodyFailure); throw; }
    }
    internal void PrepareOriginalNotificationReadRetirement()
    {
        lock(gate)
        {
            if(close is not null || writer is null || notificationRetirement is not null)
                throw new InvalidOperationException("Original read retirement cannot be prepared.");
            notificationRetirement=new();
        }
    }
    internal Task JoinOriginalNotificationReadRetirementAsync()=>
        (notificationRetirement ?? throw new InvalidOperationException("Original read retirement was not prepared.")).Producer;

    // Internal negative-read working custody only. Own cached close may have
    // returned bodyA while actual cleanup succeeded. Suppressed nestedB stays
    // visible on the ORIGINAL writer/physical loan and prevents this result.
    // This is never provider/effect/full-Close permission.
    internal bool HasReturnedOriginalReadRetirement
    {
        get
        {
            lock(gate)
                if(close is not {IsCompleted:true} || writer is null ||
                    notificationRetirement?.Producer is not {IsCompleted:true})return false;
            return !ProfileMutationDomain.HasOriginalRetirementDebt(writer);
        }
    }

    public void RequireNotCurrentExecution()
    {
        if (writer is not null) ProfileMutationDomain.RequireNotCurrentExecution(writer);
        independentRoot?.RequireNotCurrentPhysicalProducer(independentPhysical!);
    }
    public Task<T> RunRetainedAsync<T>(Func<Task<T>> actualProducer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        cancellationToken.ThrowIfCancellationRequested();
        if (writer is not null) return writer.RunRetainedAsync(actualProducer, cancellationToken);
        if (independentRoot is null) return actualProducer();
        return independentRoot.RunRetainedAsync(async () =>
        {
            using var execution = EnterExecution();
            return await actualProducer().ConfigureAwait(false);
        });
    }
    public void RecordBodyFailure(Exception error)
    { writer?.RecordBodyFailure(error); independentRoot?.RecordBodyFailure(error); }
    internal void RecordBodyFailureForRetirementScope(Exception error, ref Exception? scopeFirstFailure)
    {
        if (writer is null && independentRoot is null) return;
        scopeFirstFailure ??= error;
        RecordBodyFailure(error);
    }

    public void RecordRetirementFailure(Exception error)
    { writer?.RecordRetirementFailure(error); independentRoot?.RecordRetirementFailure(error); }

    internal Task RetireIndependentResourceAsync(IAsyncDisposable resource) => independentPhysical is null
        ? resource.DisposeAsync().AsTask() : independentPhysical.RetireAsync(resource);

    public static Task<ProfileOwnedDatabaseLease> AcquireAsync(string databasePath,
        IProfileMutationParticipant actualParticipant, object actualOwner,
        CancellationToken cancellationToken, bool requireExisting = false,
        ProfilePhysicalResourceLoan? innerPhysicalResources = null) =>
        AcquireCoreAsync(databasePath, actualParticipant, actualOwner, cancellationToken, requireExisting, null, innerPhysicalResources);

    // Unconfigured ordinary callers retain their original lifecycle behavior.
    // A non-null participant must still be an exact private issued owner.
    public static Task<ProfileOwnedDatabaseLease> AcquireOptionalAsync(string databasePath,
        IProfileMutationParticipant? actualParticipant, object actualOwner,
        CancellationToken cancellationToken, bool requireExisting = false,
        ProfilePhysicalResourceLoan? innerPhysicalResources = null, Func<Task>? beforePhysicalAcquisition = null,
        bool requireNewLock = false, FreshDocumentLockObservation? freshLockObservation = null,
        bool requireExistingParent = false) =>
        AcquireCoreAsync(databasePath, actualParticipant, actualOwner, cancellationToken, requireExisting, null, innerPhysicalResources, beforePhysicalAcquisition: beforePhysicalAcquisition, requireNewLock: requireNewLock, freshLockObservation: freshLockObservation, requireExistingParent: requireExistingParent);

    internal static async Task<ProfileOwnedDatabaseLease> AcquireCoreAsync(string databasePath,
        IProfileMutationParticipant? actualParticipant, object actualOwner,
        CancellationToken cancellationToken, bool requireExisting,
        Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope? existingDiagnostics,
        ProfilePhysicalResourceLoan? innerPhysicalResources = null, Action? beforeLowerAcquisition = null,
        Func<Task>? beforePhysicalAcquisition = null, bool requireNewLock = false, FreshDocumentLockObservation? freshLockObservation = null,
        bool requireExistingParent = false)
    {
        IProfileMutationWriter? intent = null; FileStream? actual = null; Exception? first = null;
        ProfileDatabaseLifecycleResourceSlot? physicalSlot = null;
        try
        {
            if (requireExistingParent && actualParticipant is null)
                throw new InvalidOperationException("The existing-parent document route requires its configured original participant.");
            if ((requireNewLock && (requireExisting || actualParticipant is not null || RuleProfileRootIoAdmission.Current is null ||
                freshLockObservation is null || freshLockObservation.FactoryAttempted)) || (!requireNewLock && freshLockObservation is not null))
                throw new InvalidOperationException("Exclusive document creation requires the genuine unconfigured restore Root.");
            if (actualParticipant is not null)
            {
                ProfileMutationDomain.RequireConfiguredParticipant(actualParticipant, actualOwner);
                if (innerPhysicalResources is not null)
                    ProfileMutationDomain.RequireCurrentPhysicalResources(actualParticipant, actualOwner, innerPhysicalResources);
                intent = actualParticipant.ReserveWriter();
                await intent.ActivateAsync(cancellationToken).ConfigureAwait(false);
                return await intent.RunRetainedAsync(AcquirePhysicalAsync, cancellationToken).ConfigureAwait(false);
            }
            if (RuleProfileRootIoAdmission.Current is { } actualRoot)
            {
                if (beforePhysicalAcquisition is not null) await beforePhysicalAcquisition().ConfigureAwait(false);
                beforeLowerAcquisition?.Invoke();
                return await actualRoot.AcquireLifecycleAsync(databasePath, requireExisting, cancellationToken, requireNewLock, freshLockObservation).ConfigureAwait(false);
            }
            return await AcquirePhysicalAsync().ConfigureAwait(false);

            async Task<ProfileOwnedDatabaseLease> AcquirePhysicalAsync()
            {
                if (intent is not null)
                {
                    physicalSlot = new(error => { intent.RecordRetirementFailure(error); existingDiagnostics?.RecordRetirementFailure(error); },
                        innerPhysicalResources ?? ProfileMutationDomain.GetPhysicalResources(intent),
                        () => ProfileMutationDomain.RetirePhysicalResourcesAsync(intent),
                        () => ProfileMutationDomain.RetirePhysicalResourcesSynchronously(intent));
                    intent.RetainPhysicalOwner(physicalSlot);
                }
                var diagnostics = intent is null ? existingDiagnostics :
                    new Tapal.Data.Store.Sqlite.ClaimedProviderDiagnosticFaultScope(
                        error => { intent.RecordBodyFailure(error); existingDiagnostics?.RecordBodyFailure(error); },
                        physicalSlot!.RecordRetirementFailure);
                if (beforePhysicalAcquisition is not null)
                    await beforePhysicalAcquisition().ConfigureAwait(false);
                beforeLowerAcquisition?.Invoke();
                actual = diagnostics is null
                    ? requireExisting ? await LocalDatabaseLease.AcquireExistingAsync(databasePath, cancellationToken).ConfigureAwait(false)
                        : await LocalDatabaseLease.AcquireAsync(databasePath, cancellationToken).ConfigureAwait(false)
                    : await LocalDatabaseLease.AcquireForProfileAsync(databasePath, cancellationToken, requireExisting, diagnostics,
                        physicalSlot is null ? null : physicalSlot.RetainActual,
                        physicalSlot is null ? null : physicalSlot.ConfirmAttemptRetired,
                        requireExistingParent: requireExistingParent).ConfigureAwait(false);
                return new ProfileOwnedDatabaseLease(actual, intent, physicalSlot);
            }
        }
        catch (Exception error) { first = error; intent?.RecordBodyFailure(error); existingDiagnostics?.RecordBodyFailure(error); }
        if (physicalSlot is not null) try { await physicalSlot.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { existingDiagnostics?.RecordRetirementFailure(error); }
        else if (actual is not null) try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { existingDiagnostics?.RecordRetirementFailure(error); }
        if (intent is not null) try { await intent.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { existingDiagnostics?.RecordRetirementFailure(error); }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw first!;
    }

    public ValueTask DisposeAsync()
    {
        RequireNotCurrentExecution();
        TaskCompletionSource admitted;
        lock (gate)
        {
            if (close is not null) return new ValueTask(close);
            admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task;
        }
        if(notificationRetirement is { } observed)
        {
            var actualProducer=CloseAsync(admitted,observed.Start);
            observed.Publish(actualProducer);
        }
        else _ = CloseAsync(admitted); // Original unarmed behavior.
        return new ValueTask(admitted.Task);
    }

    private async Task CloseAsync(TaskCompletionSource completion,Task? originalNotificationStart=null)
    {
        if(originalNotificationStart is not null)await originalNotificationStart.ConfigureAwait(false);
        Exception? first = null;
        if (writer is not null)
            try { await writer.DrainAsync().ConfigureAwait(false); }
            catch (Exception error) { first = error; }
        var innerRetirementConfirmed = true;
        if (writer is not null)
            try { await ProfileMutationDomain.RetirePhysicalResourcesAsync(writer).ConfigureAwait(false); }
            catch (Exception error) { first ??= error; innerRetirementConfirmed = false; }
        // Uncertain inner native/SQLite retirement keeps BOTH the lower database
        // descriptor and outer shared protocol. Attempt-all applies to independent
        // physical resources, not releasing a lock beneath a still-owned child.
        try
        {
            if (innerRetirementConfirmed)
            {
                if (physicalSlot is null) await actual.DisposeAsync().ConfigureAwait(false);
                else await physicalSlot.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        if (writer is not null)
            try { await writer.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
        if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
    }

    private sealed class EmptyExecution : IProfileMutationExecution
    {
        internal static readonly EmptyExecution Instance = new();
        public void Dispose() { }
    }
}
