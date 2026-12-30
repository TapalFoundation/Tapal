using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Constructed only by the configured actual distinct target producer. Routing
/// is withheld. Only explicitly bounded inert-history import is available; no
/// whole restore completion API exists. The known fence is
/// retained private data even after close, not permission reconstructed later.
/// </summary>
public sealed partial class OwnedRuleSupportedRestoreTargetLease : RuleSupportedRestoreTargetLease
{
    private readonly RuleSupportedRestoreTargetCreator creator;
    private readonly RuleDesktopProfileSelection selection;
    private readonly object gate = new();
    private readonly SemaphoreSlim readGate = new(1, 1);
    private readonly List<Task> reads = new(16);
    private Task? failedAdmission;
    private Task<ProfileTransferRestoreInputSummary>? retainedPreparation;
    private ProfileTransferRestoreEnvelopeOwner.RetainedTypedInput? preparedInput;
    private Task<SupportedRestorePeerImportObservation>? retainedPeerImport;
    private Task<SupportedRestorePeerImportObservation>? retainedDurableImport;
    private Task<SupportedRestoreAttemptReconciliation>? retainedAttemptRead;
    private RestoreStagingSet? restoreStaging;
    private SqliteLocalMailStore.RestoreAttemptWrite? restoreAttempt;
    private SupportedRestorePeerImportObservation? knownDurableImport;
    private ISupportedRestoreLocalTaskTarget? taskTarget;
    private ISupportedRestoreAppearanceTarget? appearanceTarget;
    public SupportedRestoreAppearancePublicationObservation? ActualAppearancePublication => appearanceTarget?.ActualPublication;
    public SupportedRestoreAppearanceValues? ExactVerifiedAppearance => appearanceTarget?.ExactVerifiedValues;
    public Task? ActualAppearancePhysicalSettlement => appearanceTarget?.ActualPhysicalSettlement;
    // These private original Task facts remain available after main rollback or
    // target failure. They are not part of the main-store durable receipt/map.
    public SupportedRestoreTaskCommitObservation? ActualLocalTaskCommit => taskTarget?.ActualCommitObservation;
    public Task? ActualLocalTaskPhysicalSettlement => taskTarget?.ActualPhysicalSettlement;
    public SupportedRestoreTaskDurableObservation? ActualLocalTaskDurableOutcome => taskTarget?.ActualDurableOutcome;
    private Task<ProfileTransferRestoreApplicabilityObservation>? retainedApplicability;
    private SupportedRestorePeerImportObservation? knownPeerImport;
    private ProfileOwnedDatabaseLease? catalog;
    private ProfileOwnedDatabaseLease? lifecycle;
    private SqliteConnection? connection;
    private SqliteLocalMailStore? store;
    private ProfileTransferRestoreEnvelopeOwner? source;
    private RuleSupportedRestoreTargetFenceSession? fence;
    private IAsyncDisposable? fencePhysicalRetirement;
    private Task? close;
    private bool closing;
    private Exception? firstFailure;
    private RuleSupportedRestoreFenceFact? known;

    internal OwnedRuleSupportedRestoreTargetLease(RuleSupportedRestoreTargetCreator creator,
        RuleDesktopProfileSelection actualPrivateSelection, string actualEnrollmentMarker,
        ProfileOwnedDatabaseLease catalog, ProfileOwnedDatabaseLease lifecycle, SqliteConnection connection,
        SqliteLocalMailStore actualStore, ProfileTransferRestoreEnvelopeOwner actualSource)
    {
        this.creator = creator; selection = actualPrivateSelection;
        this.catalog = catalog; this.lifecycle = lifecycle; this.connection = connection;
        store = actualStore; source = actualSource; EnrollmentWholeMarkerSha256 = actualEnrollmentMarker;
    }
    public override IRuleSupportedRestoreTargetIssuer Issuer => creator;
    public override RuleContinuityProfileBinding TargetBinding => selection.Binding;
    public override string CreationAttemptId => selection.CreationAttemptId;
    public override string AuthorityGeneration => selection.AuthorityGeneration;
    public override string EnrollmentWholeMarkerSha256 { get; }
    public override string PrivateRulesRoot => selection.PrivateRulesRoot;
    public RuleContinuityNativeWriteState NativeIntentWriteState => fence?.NativeIntentWriteState ?? RuleContinuityNativeWriteState.NotAttempted;
    public RuleContinuityMarkerWriteState FenceMarkerWriteState => fence?.FenceMarkerWriteState ?? RuleContinuityMarkerWriteState.NotAttempted;
    public RuleSupportedRestoreFenceFact? KnownFence => Volatile.Read(ref known);
    public bool OwnsCurrentFence => IsCurrentlyOwned && fence is { OwnsKnownFence: true };
    public SupportedRestorePeerImportObservation? KnownPeerImport => Volatile.Read(ref knownPeerImport);
    public SupportedRestorePeerImportObservation? KnownDurableImport => Volatile.Read(ref knownDurableImport);
    internal Exception? FirstFailure { get { lock (gate) return firstFailure; } }
    private void Record(Exception error) { lock (gate) firstFailure ??= error; }
    internal bool OwnsActualResources
    {
        get
        {
            lock (gate)
                return !closing && firstFailure is null && creator.IsOpen &&
                catalog is { SafeFileHandle.IsClosed: false } && lifecycle is { SafeFileHandle.IsClosed: false } &&
                connection is { State: System.Data.ConnectionState.Open } && store is not null &&
                source is { } actualSource && actualSource.OwnsDistinctTargetIssuer(creator);
        }
    }
    public override bool IsCurrentlyOwned => creator.OwnsTargetLease(this);
    internal Task<RuleSupportedRestoreFenceFact> StartFenceAsync(IRuleContinuityNativeBacking actualBacking)
    {
        lock (gate)
        {
            if (!OwnsActualResources || fence is not null) throw RuleFreshProfileCreator.Held();
            ProfilePhysicalResourceLoan? actualFenceLoan = null;
            var actual = new RuleSupportedRestoreTargetFenceSession(creator, this, actualBacking,
                fact => Volatile.Write(ref known, fact), () =>
                {
                    var physical = actualFenceLoan ?? throw RuleFreshProfileCreator.Held();
                    if (physical.FirstRetirementFailure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
                    creator.RootOwnership.RequireConfirmedHigherRetirement();
                });
            // This exact adapter strongly owns the real fence before its
            // producer, and joins physical B separately from public body A.
            var physicalRetirement = actual.ActualPhysicalRetirementOwner;
            creator.RootOwnership.RetainActualOwner(physicalRetirement);
            fencePhysicalRetirement = physicalRetirement;
            fence = actual;
            return creator.RootOwnership.RunRetainedAsync(async () =>
            {
                var execution = lifecycle!.EnterExecution();
                RuleSupportedRestoreFenceFact? produced = null; Exception? bodyFailure = null;
                try
                {
                    var physical = ProfileMutationDomain.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held();
                    actualFenceLoan = physical; // direct exact-loan adoption before native start
                    physical.Retain(physicalRetirement);
                    produced = await actual.FenceAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error) { bodyFailure = error; creator.RootOwnership.RecordBodyFailure(error); }
                finally
                {
                    try { execution.Dispose(); }
                    catch (Exception error) { bodyFailure ??= error; creator.RootOwnership.RecordRetirementFailure(error); }
                }
                if (bodyFailure is not null) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
                return produced!;
            });
        }
    }
    /// <summary>
    /// Validate and retain the authenticated input under this exact fresh fenced
    /// target. The first admitted budget/token and complete Task remain cached.
    /// Its closed summary is data only: no import, completion, selection or
    /// readiness is granted, and every existing compatibility hold remains.
    /// </summary>
    public Task<ProfileTransferRestoreInputSummary> PrepareRetainedInputAsync(
        ProfileTransferRestoreInputBudget budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget);
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedPreparation is { } original) return original;
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnsActualResources || !OwnsCurrentFence || failedAdmission is not null)
                throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = PrepareRetainedInputActualAsync(start.Task, budget, cancellationToken);
            retainedPreparation = actual; // Complete producer retained before source validation or callbacks.
            start.TrySetResult(true); return actual;
        }
    }
    private async Task<ProfileTransferRestoreInputSummary> PrepareRetainedInputActualAsync(
        Task start, ProfileTransferRestoreInputBudget budget, CancellationToken token)
    {
        var acquired = false; Exception? first = null; ProfileTransferRestoreInputSummary? result = null;
        try
        {
            await start.ConfigureAwait(false);
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            if (!IsCurrentlyOwned || !OwnsCurrentFence || source is not { } actualSource ||
                !actualSource.OwnsDistinctTargetIssuer(creator)) throw RuleFreshProfileCreator.Held();
            // One genuine child validates the source; it never receives this
            // enclosing target Task or closes the target. The input owner keeps
            // its own validation/read/physical retirement identities separately.
            var held = await creator.RootOwnership.RunRetainedAsync(() =>
                actualSource.ValidateAndRetainTypedInputForTargetAsync(creator, budget, token)).ConfigureAwait(false);
            lock (gate) preparedInput = held; // Retain before observing even the inert summary.
            result = held.Summary;
            if (!IsCurrentlyOwned || !OwnsCurrentFence || !ReferenceEquals(source, actualSource) ||
                !ReferenceEquals(preparedInput, held) || !actualSource.OwnsDistinctTargetIssuer(creator))
                throw RuleFreshProfileCreator.Held();
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (acquired) try { readGate.Release(); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
    // Preparation owns readGate while its original input child runs. That
    // exact child/ancestor frame must not await preparation, a queued target
    // read, or target close. Reuse the input owner's actual frame guard;
    // without preparation, original creator/fence cleanup remains unchanged.
    private void RequireNotCurrentPreparation()
    {
        if (retainedComposerImport is not null || retainedPeerImport is not null || retainedDurableImport is not null || retainedAttemptRead is not null || retainedApplicability is not null) creator.RootOwnership.RequireNotCurrentProducer();
        if (retainedPreparation is not null && source is { } actualInput)
            ProfileTransferRestoreInputSession.RequireNotCurrent(actualInput);
    }
    // Exact target-owned cached applicability. Returned data cannot replace
    // the privately issued input/plan or grant a writer/Prepared capability.
    public Task<ProfileTransferRestoreApplicabilityObservation> ObserveConfiguredApplicabilityAsync(CancellationToken token)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedApplicability is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (retainedComposerImport is not null || closing || preparedInput is null || retainedPreparation?.IsCompletedSuccessfully != true ||
                !OwnsCurrentFence || !OwnsActualResources || failedAdmission is not null ||
                retainedPeerImport is not null || retainedDurableImport is not null) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = ObserveConfiguredApplicabilityActualAsync(start.Task, token);
            retainedApplicability = actual; start.TrySetResult(); return actual;
        }
    }
    private async Task<ProfileTransferRestoreApplicabilityObservation> ObserveConfiguredApplicabilityActualAsync(
        Task start, CancellationToken token)
    {
        var acquired = false; Exception? first = null; ProfileTransferRestoreApplicabilityObservation? result = null;
        try
        {
            await start.ConfigureAwait(false);
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            var held = preparedInput ?? throw RuleFreshProfileCreator.Held();
            var actualSource = source ?? throw RuleFreshProfileCreator.Held();
            RequireCurrentPeerImport(held, actualSource); token.ThrowIfCancellationRequested();
            var plan = await creator.RootOwnership.RunRetainedAsync(async () =>
                await held.PrepareConfiguredImportPlanAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
            RequireCurrentPeerImport(held, actualSource); token.ThrowIfCancellationRequested();
            result = plan.Observation;
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (acquired) try { readGate.Release(); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
    /// <summary>One complete original-target import attempt. This never clears
    /// the held marker, supplies Prepared coverage, selects the target or
    /// restores provider sessions. A known commit remains observable if later
    /// cleanup fails; the same producer is never automatically replayed.</summary>
    public Task<SupportedRestorePeerImportObservation> ImportPreparedPeerHistoryAsync(CancellationToken cancellationToken)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedPeerImport is { } original) return original;
            cancellationToken.ThrowIfCancellationRequested();
            if (retainedComposerImport is not null || retainedPreparation?.IsCompletedSuccessfully != true || preparedInput is null ||
                !OwnsActualResources || !OwnsCurrentFence || failedAdmission is not null || retainedDurableImport is not null) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = ImportPreparedPeerHistoryActualAsync(start.Task, cancellationToken);
            retainedPeerImport = actual; start.TrySetResult(); return actual;
        }
    }
    private async Task<SupportedRestorePeerImportObservation> ImportPreparedPeerHistoryActualAsync(Task start, CancellationToken token)
    {
        var acquired = false; Exception? first = null; SupportedRestorePeerImportObservation? result = null;
        try
        {
            await start.ConfigureAwait(false);
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            var held = preparedInput ?? throw RuleFreshProfileCreator.Held();
            var actualSource = source ?? throw RuleFreshProfileCreator.Held();
            RequireCurrentPeerImport(held, actualSource);
            result = await creator.RootOwnership.RunRetainedAsync(async () =>
            {
                // Exhaustive actual retained-input applicability and memory
                // admission settle before SQL or one-shot item consumption.
                var plan = await held.PreparePeerImportPlanAsync(token).ConfigureAwait(false);
                RequireCurrentPeerImport(held, actualSource);
                return await store!.ImportSupportedRestorePeerHistoryAsync(connection!, lifecycle!, TargetBinding.DatabaseEpoch,
                    held, plan, () => RequireCurrentPeerImport(held, actualSource),
                    observation => Volatile.Write(ref knownPeerImport, observation), token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (acquired) try { readGate.Release(); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
    /// <summary>One cached original-target attempt: bounded inert peer history
    /// plus actual encrypted quarantine for unsupported carriers. No complete
    /// family import, Ready, selected profile, provider credentials or replay.</summary>
    public Task<SupportedRestorePeerImportObservation> ImportPreparedWithQuarantineAsync(CancellationToken token)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedDurableImport is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (retainedComposerImport is not null || retainedPeerImport is not null || preparedInput is null || retainedPreparation?.IsCompletedSuccessfully != true ||
                !OwnsActualResources || !OwnsCurrentFence || failedAdmission is not null) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = ImportDurableActualAsync(start.Task, token);
            retainedDurableImport = actual; start.TrySetResult(); return actual;
        }
    }
    private async Task<SupportedRestorePeerImportObservation> ImportDurableActualAsync(Task start, CancellationToken token)
    {
        var acquired = false; Exception? first = null; SupportedRestorePeerImportObservation? result = null;
        try
        {
            await start.ConfigureAwait(false);
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            var held = preparedInput ?? throw RuleFreshProfileCreator.Held();
            var actualSource = source ?? throw RuleFreshProfileCreator.Held(); RequireCurrentPeerImport(held, actualSource);
            result = await creator.RootOwnership.RunRetainedAsync(async () =>
            {
                var configured = await held.PrepareConfiguredImportPlanAsync(token).ConfigureAwait(false);
                RequireCurrentPeerImport(held, actualSource);
                var plan = configured.DurablePlan ?? throw new ProfileTransferRestoreApplicabilityRefusedException(configured.Observation);
                // This source admission creates genuine per-record issuers,
                // but cannot manufacture their independent durable File/Main
                // outcome. Hold before receiver/key/native/SQL factories.
                plan.RequireMailAssetFileMainOutcome();
                var actualStore = store!;
                var mailOutcomeCredit = SqliteLocalMailStore.MailOutcomeCapacities(plan);
                var taskReceiver = creator.HasConfiguredTaskTarget ? plan.TaskReceiverBytes : 0;
                var appearanceReceiver = creator.HasConfiguredAppearanceTarget ? plan.AppearanceReceiverBytes : 0;
                var receiverBytes = checked(actualStore.RestoreStagingReceiverCharge(plan) + SqliteLocalMailStore.JournalRestoreWorkingCharge(plan) + taskReceiver + appearanceReceiver + SqliteLocalMailStore.MailRestoreWorkingCharge(plan) + mailOutcomeCredit.Working);
                // Includes independently derived recipient/control capacity for
                // structured rows; immutable bodies remain source-owned until
                // each genuine Main callback/native promise has settled.
                var outputBytes = taskReceiver == 0 ? 0L :
                    TaskRestoreProjection.OutcomeStagingCharge(Enumerable.Range(0, plan.ManifestCount).Sum(i => plan.Entry(i).TaskCarrier?.ContentRows ?? 0)); var q = 0;
                for (var item = 0; item < plan.ManifestCount; item++)
                    if (plan.Entry(item).Quarantine)
                    { var length = plan.ManifestItem(item).PlaintextLength;
                        outputBytes = checked(outputBytes + length + 20L * ((length + 65535L) / 65536L) + 41L); q++; }
                foreach (var record in plan.MailAssets)
                { var length = record.Target.PlaintextLength;
                    outputBytes = checked(outputBytes + length + 20L * ((length + 65535L) / 65536L) + 41L); }
                outputBytes = checked(outputBytes + mailOutcomeCredit.Staging);
                var totalWriters = checked(q + plan.MailAssets.Count);
                if (receiverBytes > plan.MaximumTargetReceiverBytes || outputBytes > plan.MaximumTargetStagingBytes ||
                    totalWriters > ProfileTransferRestoreInputSession.MaximumMailAssetWriterSlots ||
                    checked(24 + 6 * totalWriters + (taskReceiver == 0 ? 0 : TaskRestoreProjection.RestoreOpenDescriptors) + (appearanceReceiver == 0 ? 0 : 8) + mailOutcomeCredit.Descriptors) > plan.MaximumOpenDescriptors) throw RuleFreshProfileCreator.Held();
                // No receiver factory precedes explicit total credit. Source
                // peak remains independently owned; fixed target capacity is
                // retained through SQL/final native retirement, never recycled
                // when an individual source item finishes.
                if (taskReceiver != 0)
                {
                    var actualTask = creator.CreateActualTaskTarget(selection, () => RequireCurrentPeerImport(held, actualSource));
                    lock (gate) taskTarget = actualTask;
                }
                if (appearanceReceiver != 0)
                {
                    var actualAppearance = creator.CreateActualAppearanceTarget(selection, () => RequireCurrentPeerImport(held, actualSource));
                    lock (gate) appearanceTarget = actualAppearance;
                }
                var slots = new RestoreStagingSet(this, actualStore, plan, q);
                lock (gate) restoreStaging = slots;
                var attempt = new SqliteLocalMailStore.RestoreAttemptWrite(slots, plan,
                    TargetBinding.DatabaseEpoch, KnownFence?.WholeMarkerSha256 ?? throw RuleFreshProfileCreator.Held());
                lock (gate) restoreAttempt = attempt; // Before admission/native effects.
                await actualStore.AdmitSupportedRestoreAttemptAsync(connection!, lifecycle!, attempt,
                    () => RequireCurrentPeerImport(held, actualSource), token).ConfigureAwait(false);
                RequireCurrentPeerImport(held, actualSource);
                return await actualStore.ImportSupportedRestorePeerHistoryAsync(connection!, lifecycle!, TargetBinding.DatabaseEpoch,
                    held, plan, () => RequireCurrentPeerImport(held, actualSource),
                    observation => Volatile.Write(ref knownDurableImport, observation), token, attempt).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (restoreStaging is { } slots)
                try { await slots.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
            if (acquired) try { readGate.Release(); }
                catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result!;
    }
    public SupportedRestoreMailAssetOutcomeObservation? ActualMailAssetOutcome => restoreStaging?.ActualMailOutcome;
    // Point-in-time persisted-state reconciliation only. A failed one-shot
    // remains held; no retry/activation is issued from a Committed observation.
    public Task<SupportedRestoreAttemptReconciliation> ObserveRetainedAttemptAsync(CancellationToken token)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            if (retainedAttemptRead is { } original) return original;
            token.ThrowIfCancellationRequested();
            if (closing || retainedDurableImport is not { IsCompleted: true } || restoreAttempt is null ||
                !creator.IsOpen || catalog is not { SafeFileHandle.IsClosed: false } || lifecycle is not { SafeFileHandle.IsClosed: false } ||
                connection is not { State: System.Data.ConnectionState.Open } || store is null) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            retainedAttemptRead = ObserveAttemptActualAsync(start.Task, token); start.TrySetResult(); return retainedAttemptRead;
        }
    }
    private async Task<SupportedRestoreAttemptReconciliation> ObserveAttemptActualAsync(Task start, CancellationToken token)
    {
        var acquired = false; Exception? first = null; SupportedRestoreAttemptReconciliation? result = null;
        try
        {
            await start.ConfigureAwait(false); await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            result = await creator.RootOwnership.RunRetainedAsync(() =>
                store!.ReadSupportedRestoreAttemptAsync(connection!, lifecycle!, restoreAttempt!, token)).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; Record(error); }
        finally { if (acquired) try { readGate.Release(); } catch (Exception error) { first ??= error; Record(error); } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result!;
    }
    // A fixed source-specific child roster, not a second transaction/source
    // actor. The original lifecycle loan retains this ONE child before native
    // work; it joins only actual writer children, never its enclosing import.
    internal sealed class RestoreStagingSet : IAsyncDisposable
    {
        private readonly OwnedRuleSupportedRestoreTargetLease target;
        private readonly SqliteLocalMailStore store;
        private readonly ProfileTransferRestoreInputSession.PeerImportPlan plan;
        private readonly SqliteLocalMailStore.SelectedStagingWriter?[] writers;
        private readonly int[] manifestOrdinals;
        private readonly string[] tokens;
        private readonly int quarantineCount;
        private readonly ProfileTransferRestoreInputSession.MailAssetRecord?[] assetRecords;
        private readonly string?[] attachmentIds;
        private SqliteLocalMailStore.JournalFingerprintBuffer? journalFingerprint;
        private SqliteLocalMailStore.OriginalMailAssetRestoreTransaction? mailOutcome;
        internal SupportedRestoreMailAssetOutcomeObservation? ActualMailOutcome => mailOutcome?.Observation;
        private readonly object gate = new();
        private ProfilePhysicalResourceLoan? physical;
        private Task? close;
        private Exception? retirement;
        internal bool RetirementConfirmed => close?.IsCompletedSuccessfully == true && retirement is null;
        internal RestoreStagingSet(OwnedRuleSupportedRestoreTargetLease target, SqliteLocalMailStore store,
            ProfileTransferRestoreInputSession.PeerImportPlan exactPlan, int q)
        {
            this.target = target; this.store = store; plan = exactPlan;
            plan.RequireMailAssetFileMainOutcome(); quarantineCount = q;
            var total = checked(q + plan.MailAssets.Count);
            if (total > ProfileTransferRestoreInputSession.MaximumMailAssetWriterSlots) throw RuleFreshProfileCreator.Held();
            writers = new SqliteLocalMailStore.SelectedStagingWriter?[total]; manifestOrdinals = new int[total]; tokens = new string[total];
            assetRecords = new ProfileTransferRestoreInputSession.MailAssetRecord?[plan.MailAssets.Count];
            attachmentIds = new string?[plan.MailAssetUses.Count];
            var slot = 0;
            for (var ordinal = 0; ordinal < plan.ManifestCount; ordinal++)
                if (plan.Entry(ordinal).Quarantine)
                { if (slot == q) throw RuleFreshProfileCreator.Held();
                    manifestOrdinals[slot] = ordinal; tokens[slot++] = Guid.NewGuid().ToString("N"); }
            if (slot != q) throw RuleFreshProfileCreator.Held();
            for (var index = 0; index < assetRecords.Length; index++)
            {
                var record = plan.MailAssets[index]; assetRecords[index] = record;
                manifestOrdinals[slot] = record.Item; tokens[slot++] = Guid.NewGuid().ToString("N");
            }
            for (var index = 0; index < attachmentIds.Length; index++)
                if (plan.MailAssetUses[index].Row.Child?.AttachmentId is { } originalAttachment)
                {
                    var id = Guid.NewGuid().ToString("N");
                    if (id == originalAttachment || Array.IndexOf(attachmentIds, id) >= 0) throw RuleFreshProfileCreator.Held();
                    attachmentIds[index] = id;
                }
            // Combined target credit was checked before this child factory.
            // One sink belongs to this target and is reused only while its
            // original serialized SQL producer and physical loan are current.
            if (plan.JournalRows != 0)
                journalFingerprint = new(SqliteLocalMailStore.JournalFingerprintCapacity(
                    LocalJournalInput.MaximumTitleCharacters, LocalJournalInput.MaximumBodyCharacters));
        }
        internal string JournalFingerprint(SqliteLocalMailStore exactStore, JournalEntryDraft draft)
        {
            target.RequireCurrentPeerImport(target.preparedInput ?? throw RuleFreshProfileCreator.Held(),
                target.source ?? throw RuleFreshProfileCreator.Held());
            lock (gate)
            {
                if (close is not null || !ReferenceEquals(store, exactStore) || !ReferenceEquals(target.store, store) ||
                    !ReferenceEquals(target.restoreStaging, this) || physical is null ||
                    !ReferenceEquals(RuleProfileRootIoAdmission.CurrentPhysicalResources, physical) || journalFingerprint is null)
                    throw RuleFreshProfileCreator.Held();
                // Synchronous, exclusive borrow: no await or owned callback can
                // outlive the original gate. Reset clears the previous content;
                // it neither frees the retained array nor regrants capacity.
                return SqliteLocalMailStore.JournalCreationFingerprint(draft, journalFingerprint);
            }
        }
        // AttemptJournal's Count is the original whole-manifest quarantine
        // intent roster. Record writers never acquire that V7 receipt authority.
        internal int Count => quarantineCount;
        internal int TotalWriterCount => writers.Length;
        internal int ManifestOrdinal(int slot) => manifestOrdinals[slot];
        internal string PublicationToken(int slot) => tokens[slot];
        internal string PlannedStageKey(int slot) => ".staging/generic-publication-" + tokens[slot] + ".capture";
        internal string PlannedFinalKey(int slot) => slot >= quarantineCount &&
            assetRecords[slot - quarantineCount]?.Target.Type == ProfileTransferAssetType.RawMime
                ? "raw/generic-raw-" + tokens[slot] + ".eml"
                : "attachments/generic-attachment-" + tokens[slot] + "/content.blob";
        internal void RequirePublicationScope(int slot)
        { if (slot < 0 || slot >= TotalWriterCount) throw RuleFreshProfileCreator.Held();
            if (slot >= quarantineCount) plan.RequireMailAssetFileMainOutcome(); }
        internal void BindActualPhysical()
        {
            var actual = RuleProfileRootIoAdmission.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held();
            lock (gate)
            { if (physical is null) { actual.Retain(this); physical = actual; }
                else if (!ReferenceEquals(physical, actual)) throw RuleFreshProfileCreator.Held(); }
        }
        internal void RequireWriterOwned(SqliteLocalMailStore.SelectedStagingWriter writer, SqliteLocalMailStore exactStore, int slot)
        {
            lock (gate)
                if (close is not null || !ReferenceEquals(store, exactStore) || !ReferenceEquals(target.store, store) ||
                    !ReferenceEquals(target.restoreStaging, this) || slot < 0 || slot >= writers.Length ||
                    !ReferenceEquals(writers[slot], writer)) throw RuleFreshProfileCreator.Held();
        }
        internal void RequireActiveWriter(SqliteLocalMailStore.SelectedStagingWriter writer, SqliteLocalMailStore exactStore, int slot)
        {
            RequireWriterOwned(writer, exactStore, slot);
            if (physical is null || !ReferenceEquals(RuleProfileRootIoAdmission.CurrentPhysicalResources, physical)) throw RuleFreshProfileCreator.Held();
            target.RequireCurrentPeerImport(target.preparedInput ?? throw RuleFreshProfileCreator.Held(),
                target.source ?? throw RuleFreshProfileCreator.Held());
        }
        internal void RequireOriginalTaskOutcome(SqliteLocalMailStore exactStore, SqliteLocalMailStore.RestoreAttemptWrite exactAttempt,
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed, int ordinal)
        {
            target.RequireCurrentPeerImport(target.preparedInput ?? throw RuleFreshProfileCreator.Held(),
                target.source ?? throw RuleFreshProfileCreator.Held());
            if (close is not null || !ReferenceEquals(store, exactStore) || !ReferenceEquals(target.store, store) ||
                !ReferenceEquals(target.restoreStaging, this) || !ReferenceEquals(target.restoreAttempt, exactAttempt) ||
                !ReferenceEquals(exactAttempt.Plan, plan) || !ReferenceEquals(exactAttempt.Target, this) ||
                ordinal < 0 || ordinal >= plan.ManifestCount || plan.Entry(ordinal).TaskCarrier is null ||
                borrowed.Item.ItemId != plan.ManifestItem(ordinal).ItemId || target.taskTarget is null)
                throw RuleFreshProfileCreator.Held();
        }
        internal SupportedRestoreTaskOutcomeResource CreateOriginalTaskOutcome(
            SqliteLocalMailStore.OriginalTaskRestoreTransaction original, SqliteLocalMailStore.RestoreAttemptWrite exactAttempt,
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed, int ordinal, ISupportedRestoreLocalTaskTarget actualTask)
        {
            RequireOriginalTaskOutcome(store, exactAttempt, borrowed, ordinal);
            if (!ReferenceEquals(actualTask, target.taskTarget)) throw RuleFreshProfileCreator.Held();
            var carrier = plan.Entry(ordinal).TaskCarrier ?? throw RuleFreshProfileCreator.Held();
            var binding = new SupportedRestoreTaskOutcomeBinding(target.selection.Binding.InstallationId,
                target.selection.Binding.ProfileFingerprint, target.CreationAttemptId, exactAttempt.TargetEpoch,
                exactAttempt.AttemptId, exactAttempt.FenceSha, exactAttempt.SourceEpoch, exactAttempt.ManifestSha,
                exactAttempt.ItemsExpected, plan.ExpectedMappings, Count, carrier);
            TaskRestoreOutcomeCodec.ValidateBinding(binding);
            return new(original, actualTask, Path.GetDirectoryName(target.selection.Options.DatabasePath)!, binding);
        }
        internal void RequireOriginalMailOutcome(SqliteLocalMailStore exactStore, SqliteLocalMailStore.RestoreAttemptWrite exactAttempt)
        {
            target.RequireCurrentPeerImport(target.preparedInput ?? throw RuleFreshProfileCreator.Held(),
                target.source ?? throw RuleFreshProfileCreator.Held());
            plan.RequireMailAssetFileMainOutcome();
            if (close is not null || !ReferenceEquals(store, exactStore) || !ReferenceEquals(target.store, store) ||
                !ReferenceEquals(target.restoreStaging, this) || !ReferenceEquals(target.restoreAttempt, exactAttempt) ||
                !ReferenceEquals(exactAttempt.Plan, plan) || !ReferenceEquals(exactAttempt.Target, this) || !plan.HasMailAssets)
                throw RuleFreshProfileCreator.Held();
        }
        internal SupportedRestoreMailAssetOutcomeBinding CreateOriginalMailOutcomeBinding(SqliteLocalMailStore exactStore,
            SqliteLocalMailStore.RestoreAttemptWrite exactAttempt, int intentBytes, int imageBytes)
        {
            RequireOriginalMailOutcome(exactStore, exactAttempt);
            return new(target.selection.Binding.InstallationId, target.selection.Binding.ProfileFingerprint,
                target.CreationAttemptId, exactAttempt.TargetEpoch, exactAttempt.AttemptId, exactAttempt.FenceSha,
                exactAttempt.SourceEpoch, exactAttempt.ManifestSha, plan.SourceCatalog, exactAttempt.ItemsExpected,
                plan.ExpectedMappings, Count, plan.MailAssets.Count, KeyConfiguration, intentBytes, imageBytes);
        }
        internal SupportedRestoreMailAssetOutcomeResource CreateOriginalMailOutcome(
            SqliteLocalMailStore.OriginalMailAssetRestoreTransaction original, SqliteLocalMailStore exactStore,
            SqliteLocalMailStore.RestoreAttemptWrite exactAttempt, SupportedRestoreMailAssetIntent actualIntent)
        {
            RequireOriginalMailOutcome(exactStore, exactAttempt); original.RequireOriginal(false);
            if (mailOutcome is not null) throw RuleFreshProfileCreator.Held();
            mailOutcome = original;
            return new(original, Path.GetDirectoryName(target.selection.Options.DatabasePath)!, actualIntent);
        }
        internal void RequireMailOutcomeWriter(int index, SqliteLocalMailStore.SelectedStagingWriter writer)
        {
            plan.RequireMailAssetFileMainOutcome();
            if (index < 0 || index >= assetRecords.Length || !ReferenceEquals(Writer(quarantineCount + index), writer))
                throw RuleFreshProfileCreator.Held();
            RequireActiveWriter(writer, store, quarantineCount + index);
        }
        internal string PlannedMailAttachmentIdentity(ProfileTransferRestoreInputSession.MailAssetUse use)
        {
            plan.RequireMailAssetFileMainOutcome();
            for (var i = 0; i < plan.MailAssetUses.Count; i++)
                if (ReferenceEquals(plan.MailAssetUses[i], use)) return attachmentIds[i] ?? throw RuleFreshProfileCreator.Held();
            throw RuleFreshProfileCreator.Held();
        }
        internal async Task ImportOriginalTaskBeforeQuarantineAsync(
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
            SqliteLocalMailStore.OriginalTaskRestoreTransaction? originalTransaction, CancellationToken token)
        {
            BindActualPhysical();
            var entry = borrowed.PeerImportDisposition(plan);
            if (entry.TaskCarrier is not { } carrier || target.taskTarget is not { } actualTask) return;
            borrowed.RequireCurrentTaskCarrier(plan);
            if (originalTransaction is null) throw RuleFreshProfileCreator.Held();
            var outcome = originalTransaction.CreateResource(actualTask);
            await actualTask.ImportOnceAsync(carrier, new(outcome),
                (consume, cancellation) => borrowed.ReadOriginalTaskRowsAsync(plan, consume, cancellation), token).ConfigureAwait(false);
            // The target already owns the actual committed receipt before a
            // failed reset/main callback/quarantine can change outward success.
            if (actualTask.ActualCommitObservation is not { CommitState: SupportedRestoreTaskCommitState.Committed } observation ||
                !ReferenceEquals(observation.Carrier, carrier) || actualTask.ActualPhysicalSettlement?.IsCompletedSuccessfully != true ||
                actualTask.ActualDurableOutcome?.Acknowledgement != SupportedRestoreTaskDurableAcknowledgement.Acknowledged)
                throw RuleFreshProfileCreator.Held();
            borrowed.ResetOriginalTaskForQuarantine(plan);
        }
        internal async Task ImportOriginalAppearanceBeforeQuarantineAsync(
            ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed, CancellationToken token)
        {
            BindActualPhysical();
            var entry = borrowed.PeerImportDisposition(plan);
            if (entry.AppearanceCarrier is not { } carrier || target.appearanceTarget is not { } actual) return;
            borrowed.RequireCurrentAppearanceCarrier(plan);
            await actual.ImportOnceAsync(carrier,
                (consume, cancellation) => borrowed.ReadOriginalAppearanceAsync(plan, consume, cancellation), token).ConfigureAwait(false);
            if (actual.ActualPublication is not { State: SupportedRestoreAppearancePublicationState.Published } publication ||
                !ReferenceEquals(publication.Carrier, carrier) || actual.ExactVerifiedValues != publication.Intended ||
                actual.ActualPhysicalSettlement?.IsCompletedSuccessfully != true) throw RuleFreshProfileCreator.Held();
            borrowed.ResetOriginalAppearanceForQuarantine(plan);
        }
        internal async Task CaptureAsync(int manifestOrdinal,
            ProfileTransferRestoreInputSession.OwnedConsumptionItem actualBorrow, CancellationToken token)
        {
            BindActualPhysical(); var slot = -1;
            for (var candidate = 0; candidate < quarantineCount; candidate++)
                if (manifestOrdinals[candidate] == manifestOrdinal) { slot = candidate; break; }
            if (slot < 0 || actualBorrow.Item.ItemId != plan.ManifestItem(manifestOrdinal).ItemId) throw RuleFreshProfileCreator.Held();
            SqliteLocalMailStore.SelectedStagingWriter writer;
            lock (gate)
            {
                if (close is not null || writers[slot] is not null) throw RuleFreshProfileCreator.Held();
                writer = new(store, this, slot, actualBorrow); writers[slot] = writer; // Before lower children.
            }
            Exception? first = null;
            try
            {
                writer.PrepareRestoreChildren();
                var content = await writer.CaptureRestoreAsync(token).ConfigureAwait(false);
                var item = plan.ManifestItem(manifestOrdinal);
                if (content.PlaintextLength != item.PlaintextLength || content.Sha256Hash != item.PlaintextSha256)
                    throw new InvalidDataException("The actual authenticated quarantine copy differs from its same manifest item.");
            }
            catch (Exception error) { first = error; writer.RecordBody(error); }
            finally
            {
                // Includes failed lower preparation before Capture was issued.
                // This joins only the exact borrowed item's copied receiver,
                // never its enclosing consumption or target producer.
                try { await writer.SettleRestoreCopiedInputAsync().ConfigureAwait(false); }
                catch (Exception error) { first ??= error; writer.RecordRetirement(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal async Task CaptureMailAssetsAsync(ProfileTransferRestoreInputSession.OwnedConsumptionItem actualBorrow,
            CancellationToken token, SqliteLocalMailStore.OriginalMailAssetRestoreTransaction? outcome = null)
        {
            plan.RequireMailAssetFileMainOutcome(); BindActualPhysical();
            if (!actualBorrow.PeerImportDisposition(plan).MailAssetPack) throw RuleFreshProfileCreator.Held();
            await actualBorrow.ReadOriginalMailAssetsAsync(plan, async (record, cancellation) =>
            {
                record.RequireCurrent(plan); var slot = -1;
                for (var index = 0; index < assetRecords.Length; index++)
                    if (ReferenceEquals(assetRecords[index], record.Record)) { slot = quarantineCount + index; break; }
                if (slot < quarantineCount || actualBorrow.Item.ItemId != record.Record.Target.ManifestItemId)
                    throw RuleFreshProfileCreator.Held();
                SqliteLocalMailStore.SelectedStagingWriter writer;
                lock (gate)
                {
                    if (close is not null || writers[slot] is not null) throw RuleFreshProfileCreator.Held();
                    writer = new(store, this, slot, record); writers[slot] = writer;
                }
                Exception? first = null;
                try
                {
                    writer.PrepareRestoreChildren();
                    if(outcome is not null)outcome.BindLivePublication(slot - quarantineCount,writer);
                    var content = await writer.CaptureRestoreAsync(cancellation).ConfigureAwait(false);
                    record.RequireCurrent(plan);
                    if (content.PlaintextLength != record.Record.Target.PlaintextLength ||
                        content.Sha256Hash != record.Record.Target.PlaintextSha256) throw RuleFreshProfileCreator.Held();
                    // Publication/ack/restart belongs to the separately admitted
                    // durable outcome owner; a staged copy is never a FileAck.
                }
                catch (Exception error) { first = error; writer.RecordBody(error); }
                finally
                { try { await writer.SettleRestoreCopiedInputAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; writer.RecordRetirement(error); } }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (outcome is not null)
                {
                    outcome.RequireOriginal(); record.RequireCurrent(plan);
                    outcome.RequirePublicationPrepared(slot - quarantineCount,writer);
                    await writer.PublishRestoreAsync(cancellation).ConfigureAwait(false);
                    await outcome.AcknowledgePublishedAsync(slot - quarantineCount, writer, cancellation).ConfigureAwait(false);
                    record.RequireCurrent(plan);
                }
            }, token).ConfigureAwait(false);
        }
        internal SqliteLocalMailStore.SelectedStagingWriter RequirePublishedMailAsset(
            ProfileTransferRestoreInputSession.MailAssetUse exactUse)
        {
            plan.RequireMailAssetFileMainOutcome(); BindActualPhysical();
            var use = -1; var slot = -1;
            for (var index = 0; index < plan.MailAssetUses.Count; index++)
                if (ReferenceEquals(plan.MailAssetUses[index], exactUse)) { use = index; break; }
            for (var index = 0; index < assetRecords.Length; index++)
                if (ReferenceEquals(assetRecords[index], exactUse.Record)) { slot = quarantineCount + index; break; }
            if (use < 0 || slot < quarantineCount) throw RuleFreshProfileCreator.Held();
            var writer = Writer(slot); RequireActiveWriter(writer, store, slot);
            if (!writer.RestorePublished || writer.RestoreContent.PlaintextLength != exactUse.Record.Target.PlaintextLength ||
                writer.RestoreContent.Sha256Hash != exactUse.Record.Target.PlaintextSha256 ||
                writer.RestoreFinalKey != PlannedFinalKey(slot)) throw RuleFreshProfileCreator.Held();
            return writer;
        }
        internal string RequireMailAttachmentIdentity(ProfileTransferRestoreInputSession.MailAssetUse exactUse)
        {
            _ = RequirePublishedMailAsset(exactUse);
            for (var index = 0; index < plan.MailAssetUses.Count; index++)
                if (ReferenceEquals(plan.MailAssetUses[index], exactUse)) return attachmentIds[index] ?? throw RuleFreshProfileCreator.Held();
            throw RuleFreshProfileCreator.Held();
        }
        internal SqliteLocalMailStore.SelectedStagingWriter Writer(int slot) => writers[slot] ?? throw RuleFreshProfileCreator.Held();
        internal string KeyConfiguration => store.RestoreStagingKeyConfiguration;
        internal void RecordBody(Exception error) => target.Record(error);
        internal void RecordRetirement(Exception error)
        { lock (gate) retirement ??= error; target.Record(error); target.creator.RootOwnership.RecordRetirementFailure(error); }
        public ValueTask DisposeAsync()
        {
            for (var slot = 0; slot < writers.Length; slot++) writers[slot]?.RequireNotCurrentBody();
            TaskCompletionSource start;
            lock (gate)
            { if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); close = CloseAsync(start.Task); }
            start.TrySetResult(); return new(close);
        }
        private async Task CloseAsync(Task start)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            for (var slot = writers.Length - 1; slot >= 0; slot--)
                if (writers[slot] is { } writer)
                    try { await writer.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
            // Independent clear/retirement is attempted even if a native
            // writer failed. This child does not join its enclosing import.
            try { lock (gate) { journalFingerprint?.Dispose(); journalFingerprint = null; } }
            catch (Exception error) { first ??= error; RecordRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            if (retirement is not null) ExceptionDispatchInfo.Capture(retirement).Throw();
        }
    }
    private void RequireCurrentPeerImport(ProfileTransferRestoreEnvelopeOwner.RetainedTypedInput held,
        ProfileTransferRestoreEnvelopeOwner actualSource)
    {
        if (!OwnsActualResources || !OwnsCurrentFence || !ReferenceEquals(preparedInput, held) ||
            !ReferenceEquals(source, actualSource) || !actualSource.OwnsDistinctTargetIssuer(creator))
            throw RuleFreshProfileCreator.Held();
    }
    public override Task<RuleFreshProfileJournalObservation> ObservePristineTargetAsync(CancellationToken cancellationToken)
    {
        RequireNotCurrentPreparation();
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OwnsActualResources || reads.Count >= 16 || failedAdmission is not null) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = ReadActualAsync(start.Task);
            // Retain the Task even if later list insertion refuses. Admission is
            // unreleased until this real identity has a close-join route.
            failedAdmission = actual;
            try { reads.Add(actual); failedAdmission = null; start.TrySetResult(null); }
            catch (Exception error) { Record(error); start.TrySetResult(error); }
            return actual;
        }
    }
    private async Task<RuleFreshProfileJournalObservation> ReadActualAsync(Task<Exception?> start)
    {
        var acquired = false; Exception? first = null; RuleFreshProfileJournalObservation? result = null;
        try
        {
            if (await start.ConfigureAwait(false) is { } refused) ExceptionDispatchInfo.Capture(refused).Throw();
            await readGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); acquired = true;
            if (!IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            selection.RequireExistingRouting();
            // Borrow the already owned same connection. Never reacquire Data
            // lifecycle from a native producer or overlap same-connection reads.
            result = await creator.RootOwnership.RunRetainedAsync(async () =>
            {
                var execution = lifecycle!.EnterExecution();
                RuleFreshProfileJournalObservation? observed = null; Exception? bodyFailure = null;
                try { observed = await store!.ReadSupportedRestorePristineTargetAsync(connection!).ConfigureAwait(false); }
                catch (Exception error) { bodyFailure = error; creator.RootOwnership.RecordBodyFailure(error); }
                finally
                {
                    try { execution.Dispose(); }
                    catch (Exception error) { bodyFailure ??= error; creator.RootOwnership.RecordRetirementFailure(error); }
                }
                if (bodyFailure is not null) ExceptionDispatchInfo.Capture(bodyFailure).Throw();
                return observed!;
            }).ConfigureAwait(false);
            if (result.DatabaseEpoch != TargetBinding.DatabaseEpoch || result.JournalHead != 0 ||
                result.CompleteOriginalCount != 0 || !result.AccountsEmpty || !IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
        }
        catch (Exception error) { first = error; Record(error); }
        finally
        {
            if (acquired) try { readGate.Release(); } catch (Exception error) { first ??= error; Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
    public override ValueTask DisposeAsync()
    {
        RequireNotCurrentPreparation();
        lifecycle?.RequireNotCurrentExecution();
        lock (gate)
        {
            if (close is not null) return new(close);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = CloseActualAsync(start.Task);
            closing = true; creator.Retire(this); close = actual; start.TrySetResult(true); return new(actual);
        }
    }
    private async Task CloseActualAsync(Task start)
    {
        await start.ConfigureAwait(false);
        // This helper is reached only OUTSIDE the target creation/fence producer.
        // The creator itself joins its real creation Task before calling Close.
        // No enclosing target task was registered with the envelope owner.
        // Join the exact complete preparation before retiring any target or
        // source resources. The source's child owns no enclosing target join,
        // so its own later physical retirement cannot form an ancestor cycle.
        if (retainedPreparation is { } preparation)
            try { await preparation.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (retainedComposerImport is { } composerImport)
            try { await composerImport.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (composerTarget is { } composer)
            try { await creator.RootOwnership.RetireExternalAsync(composer).ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
        if (retainedApplicability is { } applicability)
            try { await applicability.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (retainedPeerImport is { } imported)
            try { await imported.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (retainedDurableImport is { } durable)
            try { await durable.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (retainedAttemptRead is { } reconciled)
            try { await reconciled.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (appearanceTarget is { } actualAppearance)
            try { await creator.RootOwnership.RetireExternalAsync(actualAppearance).ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
        if (taskTarget is { } actualTask)
            try { await creator.RootOwnership.RetireExternalAsync(actualTask).ConfigureAwait(false); }
            catch (Exception error) { Record(error); }
        if (restoreStaging is { } slots)
            try { await slots.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        var actualFence = fence;
        if (actualFence is not null)
        {
            try { await creator.RootOwnership.RetireExternalAsync(fencePhysicalRetirement!).ConfigureAwait(false); }
            catch (Exception error) { Record(actualFence.FirstFailure ?? error); }
            // Historical producer A stays outward without pretending that a
            // successfully settled physical retirement is uncertain B.
            if (actualFence.FirstFailure is { } bodyFailure) Record(bodyFailure);
        }
        for (var i = 0; i < reads.Count; i++)
            try { await reads[i].ConfigureAwait(false); } catch (Exception error) { Record(error); }
        if (failedAdmission is { } failed) try { await failed.ConfigureAwait(false); } catch (Exception error) { Record(error); }
        var actualStore = store;
        if (actualStore is not null && (restoreStaging is null || restoreStaging.RetirementConfirmed))
            try { actualStore.RetireSupportedRestoreTargetSecrets(); store = null; }
            catch (Exception error) { Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
        // A registered original appearance uncertainty retains only these
        // dependent lower owners; do not turn its higher refusal into slot B.
        if (!creator.RootOwnership.HasRegisteredFileEffectUncertainty)
        {
            var actualConnection = connection;
            if (actualConnection is not null) try { creator.RootOwnership.RequireConfirmedHigherRetirement(); await lifecycle!.RetireIndependentResourceAsync(actualConnection).ConfigureAwait(false); connection = null; } catch (Exception error) { Record(error); creator.RootOwnership.RecordRetirementFailure(error); }
            var actualLifecycle = lifecycle;
            if (actualLifecycle is not null) try { await actualLifecycle.DisposeAsync().ConfigureAwait(false); lifecycle = null; } catch (Exception error) { Record(error); }
            var actualCatalog = catalog;
            if (actualCatalog is not null) try { await actualCatalog.DisposeAsync().ConfigureAwait(false); catalog = null; } catch (Exception error) { Record(error); }
        }
        var actualSource = source;
        if (actualSource is not null)
        {
            try
            {
                // The root owns this exact input since before admission and
                // caches its actual close in one of16 external retirement
                // slots. A failed public close is unconfirmed: retain the input
                // and root registration without relabeling historical A as B.
                await creator.RootOwnership.RetireExternalAsync(actualSource).ConfigureAwait(false);
                source = null; preparedInput = null;
            }
            catch (Exception error) { Record(error); }
        }
        try { readGate.Dispose(); } catch (Exception error) { Record(error); }
        if (FirstFailure is { } first) ExceptionDispatchInfo.Capture(first).Throw();
        // Never publish Ready or selection, adopt history, delete the target,
        // erase its held provenance or claim secure physical erasure on close.
    }
}
