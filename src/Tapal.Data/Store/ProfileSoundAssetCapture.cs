using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// One configured application sound source. The real selected composition binds
/// this exact owner before handoff. Read capture and selected sound publication
/// retain that owner; neither issues a complete profile, output registry, restore
/// or native playback permission.
/// </summary>
public sealed class ProfileSoundAssetCapture : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly ProfileMutationDomain domain;
    private readonly NotificationSoundAssets.ProfileSoundSource source;
    private IProfileMutationParticipant? participant;
    private readonly Func<Stream, CancellationToken, Task<NotificationSoundImportResult>> importDispatcher;
    private NotificationSoundAssets.ProfileSoundImportBinding? importBinding;

    public ProfileSoundAssetCapture(ProfileMutationDomain actualDomain,
        NotificationSoundAssets.ProfileSoundSource actualPhysicalSource)
    {
        ArgumentNullException.ThrowIfNull(actualDomain); ArgumentNullException.ThrowIfNull(actualPhysicalSource);
        domain = actualDomain; source = actualPhysicalSource; // Pure memory; no path, key or native access.
        selectionDispatcher = ReserveConfiguredSelection;
        importDispatcher = ImportConfiguredAsync; // Exact delegate exists before participant/binding admission.
    }

    public void BindProfileMutationParticipant(IProfileMutationParticipant actualParticipant)
    {
        domain.RequireOwnParticipant(actualParticipant, this);
        lock (gate)
        {
            if (participant is not null && !ReferenceEquals(participant, actualParticipant))
                throw new InvalidOperationException("The sound capture owner is already configured.");
            importBinding = source.BindConfiguredImportOwner(this, importDispatcher);
            importBinding.BindSelectionIssuer(this, selectionDispatcher);
            participant = actualParticipant;
        }
    }

    public ProfileMutationReadLease RetainCaptureRead(IProfileMutationPause actualPause)
    {
        IProfileMutationParticipant actual;
        lock (gate) actual = participant ?? throw Unconfigured();
        return domain.RetainCaptureRead(actualPause, actual, this);
    }

    /// <summary>
    /// Caller retains the actual finite output registry before entry. Required
    /// names and resulting facts are inert source data; only that registry can
    /// issue each StageProducer. All retained local sounds, including orphaned
    /// sounds still usable by pending OS requests, are copied without source writes.
    /// </summary>
    public async Task<NotificationSoundAssets.ProfileSoundCensus> CaptureAsync(
        ProfileMutationReadLease actualRead, IReadOnlyList<string> requiredImportedNames,
        Func<NotificationSoundAssets.ProfileSoundEntry, ProfileExportOutputRegistry.StageProducer> actualStageFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualRead);
        IProfileMutationParticipant actual;
        lock (gate) actual = participant ?? throw Unconfigured();
        actualRead.RequireCurrentOwnership(actual, this);
        var operation = source.ReserveCapture(requiredImportedNames, actualStageFactory,
            actualRead.RecordBodyFailure, actualRead.RecordRetirementFailure);
        Exception? first = null; NotificationSoundAssets.ProfileSoundCensus? value = null;
        try
        {
            actualRead.RetainPhysicalOwner(operation); // Before actual ImportGate/native/helper effects.
            value = await actualRead.RunRetainedAsync(actual, this,
                () => operation.RunAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; actualRead.RecordBodyFailure(error); }
        try { await operation.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { actualRead.RecordRetirementFailure(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value ?? throw Unconfigured();
    }

    /// <summary>One paused configured read owns the selected sound group before
    /// its Source registers any output. Registry/leaf/fact data cannot issue it.</summary>
    public ArchiveOperation ReserveArchiveCapture(ProfileMutationReadLease actualRead,
        ProfileExportOutputRegistry actualRegistry, ProfileExportAssetLedger actualLedger)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(actualRegistry);
        ArgumentNullException.ThrowIfNull(actualLedger);
        IProfileMutationParticipant actual; NotificationSoundAssets.ProfileSoundImportBinding binding;
        lock (gate) { actual = participant ?? throw Unconfigured(); binding = importBinding ?? throw Unconfigured(); }
        actualRead.RequireCurrentOwnership(actual, this); actualLedger.RequireOutputRegistry(actualRegistry);
        var operation = new ArchiveOperation(this, actual, actualRead, binding, actualRegistry, actualLedger);
        // The exact Data receiver, its blocked close runner and observers already
        // exist before Source/Ledger registration, including a failed return.
        actualRead.RetainPhysicalOwner(operation);
        try { operation.Register(); return operation; }
        catch (Exception error) { operation.RecordBody(error); operation.StartFailedRegistrationClose(); throw; }
    }

    public sealed class ArchiveOperation : IAsyncDisposable
    {
        private readonly object gate = new();
        private readonly ProfileSoundAssetCapture owner;
        private readonly IProfileMutationParticipant participant;
        private readonly ProfileMutationReadLease read;
        private readonly NotificationSoundAssets.ProfileSoundImportBinding binding;
        private readonly ProfileExportOutputRegistry registry;
        private readonly ProfileExportAssetLedger ledger;
        private readonly Action<Exception> bodyObserver, retirementObserver;
        private NotificationSoundAssets.ProfileSoundArchiveGroup? group;
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource registrationSettlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private Task? run, use, close;
        private Exception? firstBody, firstRetirement;
        private bool closing, registrationFinished;
        private static readonly AsyncLocal<ArchiveFrame?> currentArchive = new();
        private sealed class ArchiveFrame(ArchiveOperation owner, ArchiveFrame? parent)
        {
            internal readonly ArchiveOperation Owner = owner;
            internal readonly ArchiveFrame? Parent = parent;
            internal bool Live;
            internal Task? Actual, Child;
        }
        internal ArchiveOperation(ProfileSoundAssetCapture owner, IProfileMutationParticipant participant,
            ProfileMutationReadLease read, NotificationSoundAssets.ProfileSoundImportBinding binding,
            ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger)
        {
            this.owner = owner; this.participant = participant; this.read = read; this.binding = binding;
            this.registry = registry; this.ledger = ledger;
            bodyObserver = RecordBody; retirementObserver = RecordRetirement;
            closeRunner = CloseCoreAsync();
        }
        internal void Register()
        {
            try
            {
                lock (gate) if (closing) throw Unconfigured();
                read.RequireCurrentOwnership(participant, owner);
                group = owner.source.ReserveArchiveCapture(binding, owner, read, this,
                    registry, ledger, bodyObserver, retirementObserver);
            }
            finally { lock (gate) registrationFinished = true; registrationSettlement.TrySetResult(); }
        }
        internal void StartFailedRegistrationClose()
        {
            lock (gate) { closing = true; close = closeRunner; }
            closeStart.TrySetResult();
        }
        public Task<NotificationSoundAssets.ProfileSoundCensus> RunAsync(CancellationToken token)
        {
            RequireNotCurrent(); read.RequireCurrentOwnership(participant, owner); token.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task<NotificationSoundAssets.ProfileSoundCensus> actual;
            lock (gate)
            {
                if (closing || !registrationFinished || group is null) throw Unconfigured();
                if (run is Task<NotificationSoundAssets.ProfileSoundCensus> previous) return previous;
                var frame = new ArchiveFrame(this, currentArchive.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunCoreAsync(frame, start.Task, token); frame.Actual = actual; frame.Live = true; run = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<NotificationSoundAssets.ProfileSoundCensus> RunCoreAsync(ArchiveFrame frame, Task start, CancellationToken token)
        {
            Exception? first = null; NotificationSoundAssets.ProfileSoundCensus? known = null;
            try
            {
                await start.ConfigureAwait(false); currentArchive.Value = frame;
                var actualGroup = group ?? throw Unconfigured();
                var actual = read.RunRetainedAsync(participant, owner,
                    () => actualGroup.RunAsync(binding, owner, read, this, token), token);
                frame.Child = actual; known = await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                // The physical child never waits for this encompassing runner.
                if (group is { } actualGroup)
                    try { var actual = actualGroup.ClosePhysicalAsync(); frame.Child = actual; await actual.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                try { currentArchive.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known ?? throw Unconfigured();
        }
        /// <summary>All occurrences are streamed in this one genuinely retained
        /// use. Eight files do not impose an eight-reference or 256-item limit.</summary>
        public Task<T> RunRetainedOutputUseAsync<T>(
            Func<NotificationSoundAssets.ProfileSoundArchiveGroup, CancellationToken, Task<T>> actualConsumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualConsumer); RequireNotCurrent();
            read.RequireCurrentOwnership(participant, owner); token.ThrowIfCancellationRequested();
            TaskCompletionSource start; Task<T> actual;
            lock (gate)
            {
                if (closing || group is null || run is not { IsCompletedSuccessfully: true } || use is not null || firstRetirement is not null)
                    throw Unconfigured();
                var frame = new ArchiveFrame(this, currentArchive.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = UseCoreAsync(frame, start.Task, actualConsumer, token);
                frame.Actual = actual; frame.Live = true; use = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> UseCoreAsync<T>(ArchiveFrame frame, Task start,
            Func<NotificationSoundAssets.ProfileSoundArchiveGroup, CancellationToken, Task<T>> consumer, CancellationToken token)
        {
            Exception? first = null; T value = default!;
            try
            {
                await start.ConfigureAwait(false); currentArchive.Value = frame;
                read.RequireCurrentOwnership(participant, owner);
                var actualGroup = group ?? throw Unconfigured();
                var actual = read.RunRetainedAsync(participant, owner,
                    () => actualGroup.RunRetainedOutputUseAsync(binding, owner, read, this, consumer, token), token);
                frame.Child = actual; value = await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentArchive.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return value;
        }
        private void RequireNotCurrent()
        {
            group?.RequireNotCurrentOutputUse();
            for (var frame = currentArchive.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Unconfigured();
        }
        internal void RecordBody(Exception error)
        { lock (gate) firstBody ??= error; read.RecordBodyFailure(error); }
        private void RecordRetirement(Exception error)
        {
            Exception? body; lock (gate) { firstRetirement ??= error; body = firstBody; }
            if (body is not null) read.RecordBodyFailure(body);
            read.RecordRetirementFailure(error);
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(); // Before returning even the cached close.
            lock (gate) { if (close is not null) return new(close); closing = true; close = closeRunner; }
            closeStart.TrySetResult(); return new(closeRunner);
        }
        private async Task CloseCoreAsync()
        {
            await closeStart.Task.ConfigureAwait(false);
            await registrationSettlement.Task.ConfigureAwait(false);
            Exception? first = null; Task? actualRun, actualUse;
            lock (gate) { actualRun = run; actualUse = use; }
            if (actualRun is not null) try { await actualRun.ConfigureAwait(false); } catch { /* retained historical A */ }
            if (actualUse is not null) try { await actualUse.ConfigureAwait(false); } catch { /* retained historical A */ }
            try
            {
                // A pure registration failure can occur after Source published
                // the exact group but before its return. Retrieve that same owner.
                group ??= owner.source.FindArchiveReservation(binding, owner, read, this);
                if (group is { } actual)
                {
                    await actual.DisposeAsync().ConfigureAwait(false);
                    actual.ReleaseClosedBinding(binding, owner, read, this);
                }
            }
            catch (Exception error) { first = error; RecordRetirement(error); }
            lock (gate) first ??= firstRetirement;
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            // No read, encompassing Source, Ledger, Registry or full Stage close.
            // Exact fields remain retained by this read's genuine receiver.
        }
    }
    /// <summary>Selected publication after a genuinely configured ApplicationAssets
    /// writer. Picker acquisition remains a distinct caller-lifetime prerequisite.</summary>
    private async Task<NotificationSoundImportResult> ImportConfiguredAsync(Stream input, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input); token.ThrowIfCancellationRequested();
        IProfileMutationParticipant actual; NotificationSoundAssets.ProfileSoundImportBinding binding;
        lock (gate) { actual = participant ?? throw Unconfigured(); binding = importBinding ?? throw Unconfigured(); }
        domain.RequireOwnParticipant(actual, this);
        IProfileMutationWriter? writer = null;
        NotificationSoundAssets.ProfileSoundImport? physical = null;
        ProfilePhysicalResourceLoan? loan = null;
        bool retained = false;
        NotificationSoundImportResult? result = null;
        Exception? firstBody = null, firstRetirement = null;
        // Every adapter/delegate is allocated before ReserveWriter. The enclosing
        // producer catches any remaining real reservation/start failure and abandons it.
        Action<Exception> body = error => writer!.RecordBodyFailure(error);
        Action<Exception> retirement = error => writer!.RecordRetirementFailure(error);
        Func<Task<NotificationSoundImportResult>> producer = () =>
        {
            loan = ProfileMutationDomain.CurrentPhysicalResources ?? throw Unconfigured();
            loan.Retain(physical!); retained = true; // Exact child before library/input/native factories.
            return physical!.RunAsync(input, token);
        };
        try
        {
            writer = actual.ReserveWriter();
            physical = binding.ReservePhysicalImport(body, retirement);
            await writer.ActivateAsync(token).ConfigureAwait(false);
            result = await writer.RunRetainedAsync(producer, token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            firstBody = error;
            writer?.RecordBodyFailure(error); // Ordinary handled negative import results never enter this catch.
        }
        if (physical is not null)
        {
            try
            {
                if (retained) await loan!.RetireAsync(physical).ConfigureAwait(false);
                else await physical.DisposeAsync().ConfigureAwait(false); // Pure reserved child, no physical producer started.
            }
            catch (Exception error) { firstRetirement = error; writer?.RecordRetirementFailure(error); }
        }
        if (writer is not null)
        {
            try { await writer.DisposeAsync().ConfigureAwait(false); } // Also abandons an inactive actual intent.
            catch (Exception error) { firstRetirement ??= error; writer.RecordRetirementFailure(error); }
        }
        if (firstBody is not null) ExceptionDispatchInfo.Capture(firstBody).Throw();
        // Negative content/capacity outcomes preserve their ordinary safe message.
        // A positive known publication plus real B is historical knowledge only;
        // the outward result cannot assert confirmed successful retirement.
        if (firstRetirement is not null) return result is { Succeeded: false } ? result : NotificationSoundAssets.FailedImportResult();
        return result ?? throw Unconfigured();
    }

    private readonly Func<object, object, Func<bool>, CancellationToken, NotificationSoundAssets.ProfileSoundSelection> selectionDispatcher;

    private NotificationSoundAssets.ProfileSoundSelection ReserveConfiguredSelection(
        object origin, object main, Func<bool> ownsView, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IProfileMutationParticipant actual; NotificationSoundAssets.ProfileSoundImportBinding binding;
        lock (gate) { actual = participant ?? throw Unconfigured(); binding = importBinding ?? throw Unconfigured(); }
        domain.RequireOwnParticipant(actual, this);
        var state = new SelectedImportState(binding, origin, main, ownsView, token);
        try
        {
            state.Writer = actual.ReserveWriter();
            state.Writer.RetainPhysicalOwner(state); // Strong custody even when the caller cannot receive this state.
            state.Loan = new ProfilePhysicalResourceLoan(state.ObserveRetirement);
            state.Writer.RetainPhysicalOwner(state.Loan); // Genuine recognized inner physical dependency before picker.
            state.Anchor = binding.ReservePhysicalImport(state.ObserveBody, state.ObserveRetirement);
            state.Loan.Retain(state.Anchor);
            state.Selection = binding.AttachPhysicalSelection(state.Anchor, origin, main, ownsView,
                state.ImportAsync, state.CloseAsync, state.ObserveBody, state.ObserveRetirement, token);
            state.Selection.InitializeMemory();
            return state.Selection;
        }
        catch (Exception error)
        {
            state.ObserveBody(error);
            state.StartClose(); // The preheld real state keeps its single close task and every partial child.
            throw;
        }
    }

    private sealed class SelectedImportState
    {
        private readonly object gate = new();
        internal IProfileMutationWriter? Writer;
        internal ProfilePhysicalResourceLoan? Loan;
        internal NotificationSoundAssets.ProfileSoundImport? Anchor;
        internal NotificationSoundAssets.ProfileSoundSelection? Selection;
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private Exception? body, retirement;
        internal SelectedImportState(NotificationSoundAssets.ProfileSoundImportBinding binding,
            object origin, object main, Func<bool> owns, CancellationToken token)
        { closeRunner = CloseCoreAsync(); }
        internal void ObserveBody(Exception error) { lock (gate) body ??= error; }
        internal void ObserveRetirement(Exception error)
        {
            Exception? first; lock (gate) { retirement ??= error; first = body; }
            if (first is not null) try { Writer?.RecordBodyFailure(first); } catch { }
            try { Writer?.RecordRetirementFailure(error); } catch { }
        }
        internal async Task<NotificationSoundImportResult> ImportAsync(
            NotificationSoundAssets.ProfileSoundPickerPhysical picker, CancellationToken token)
        {
            var actual = Writer ?? throw Unconfigured();
            await actual.ActivateAsync(token).ConfigureAwait(false); // SAME inactive intent, before URL scope/fd/read.
            return await actual.RunRetainedAsync(async () =>
            {
                var stream = await picker.OpenReadAsync(token).ConfigureAwait(false);
                return await (Anchor ?? throw Unconfigured()).RunAsync(stream, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        internal void StartClose() { closeStart.TrySetResult(); }
        internal Task CloseAsync()
        {
            Selection?.RequireNotCurrentProducer();
            StartClose(); return closed.Task;
        }
        private async Task CloseCoreAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                if (Anchor is { } anchor)
                {
                    try { if (Loan is { } loan) await loan.RetireAsync(anchor).ConfigureAwait(false); else await anchor.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; ObserveRetirement(error); }
                }
                if (Writer is { } writer)
                {
                    try { await writer.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; ObserveRetirement(error); }
                }
                lock (gate) first ??= retirement;
            }
            catch (Exception error) { first ??= error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
    }

    // Root owns this exact source barrier; each read/import child closes only
    // its own physical dependencies, never the encompassing domain or output registry.
    public ValueTask DisposeAsync() => source.DisposeAsync();
    private static InvalidOperationException Unconfigured() => new("The actual configured application sound source is unavailable.");
}
