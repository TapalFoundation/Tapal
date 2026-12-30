using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

/// <summary>
/// Explicit trusted composition only, one distinct target attempt. Production
/// startup/absence/parsed imports never select this creator. Own it until the
/// returned target lease closes. No provider setup or .selected file is written.
/// </summary>
public sealed partial class RuleSupportedRestoreTargetCreator : IRuleSupportedRestoreTargetIssuer, IAsyncDisposable
{
    private readonly string productionDirectory;
    private readonly ISecretStore secrets;
    private readonly Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> nativeFactory;
    private readonly RuleProfileRootIoAdmission rootOwnership;
    private readonly Func<RuleDesktopProfileSelection, ProfilePhysicalResourceLoan, Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
        ISupportedRestoreLocalTaskTarget>? taskTargetFactory;
    private readonly Func<RuleDesktopProfileSelection, ProfilePhysicalResourceLoan, Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
        ISupportedRestoreAppearanceTarget>? appearanceTargetFactory;
    internal bool HasConfiguredTaskTarget => taskTargetFactory is not null;
    internal bool HasConfiguredAppearanceTarget => appearanceTargetFactory is not null;
    internal ISupportedRestoreLocalTaskTarget CreateActualTaskTarget(RuleDesktopProfileSelection selected, Action requireCurrent)
    {
        requireCurrent();
        var factory = taskTargetFactory ?? throw RuleFreshProfileCreator.Held();
        var target = factory(selected, rootOwnership.PhysicalResources, () =>
        { rootOwnership.RequireCurrent(); return RuleProfileRootIoAdmission.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held(); }, requireCurrent,
            rootOwnership.RequireConfirmedHigherRetirement, rootOwnership.RecordBodyFailure, rootOwnership.RecordRetirementFailure) ?? throw RuleFreshProfileCreator.Held();
        // Actual owner is retained before its first producer/native factory.
        rootOwnership.RetainActualOwner(target); rootOwnership.RetainOriginalTaskOutcomeUncertainty(target);
        return target;
    }
    internal ISupportedRestoreAppearanceTarget CreateActualAppearanceTarget(RuleDesktopProfileSelection selected, Action requireCurrent)
    {
        requireCurrent();
        if (selected.ProfileDirectory.Length > 4096) throw RuleFreshProfileCreator.Held();
        var factory = appearanceTargetFactory ?? throw RuleFreshProfileCreator.Held();
        var target = factory(selected, rootOwnership.PhysicalResources, () =>
        { rootOwnership.RequireCurrent(); return RuleProfileRootIoAdmission.CurrentPhysicalResources ?? throw RuleFreshProfileCreator.Held(); }, requireCurrent,
            rootOwnership.RequireConfirmedHigherRetirement, rootOwnership.RecordBodyFailure, rootOwnership.RecordRetirementFailure) ?? throw RuleFreshProfileCreator.Held();
        rootOwnership.RetainActualOwner(target);
        rootOwnership.RetainOriginalAppearanceUncertainty(target);
        return target;
    }
    internal RuleProfileRootIoAdmission RootOwnership => rootOwnership;
    private readonly object gate = new();
    private Task<OwnedRuleSupportedRestoreTargetLease>? creation;
    private Task? producer;
    private OwnedRuleSupportedRestoreTargetLease? latest;
    private Task? close;
    private int closing;
    public RuleSupportedRestoreTargetCreator(string configuredProductionDataDirectory, ISecretStore actualSecrets,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> configuredNativeFactory,
        Func<RuleDesktopProfileSelection, ProfilePhysicalResourceLoan, Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
            ISupportedRestoreLocalTaskTarget>? configuredTaskTargetFactory = null,
        IAsyncDisposable? actualOwnedTaskFactory = null,
        Func<RuleDesktopProfileSelection, ProfilePhysicalResourceLoan, Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
            ISupportedRestoreAppearanceTarget>? configuredAppearanceTargetFactory = null,
        Func<RuleDesktopProfileSelection, ProfileMutationDomain, Action<IAsyncDisposable>, ProfilePhysicalResourceLoan, Func<ProfilePhysicalResourceLoan>, Action, Action, Action<Exception>, Action<Exception>,
            ISupportedRestoreComposerTarget>? configuredComposerTargetFactory = null)
    {
        ArgumentNullException.ThrowIfNull(actualSecrets); ArgumentNullException.ThrowIfNull(configuredNativeFactory);
        productionDirectory = Path.GetFullPath(configuredProductionDataDirectory); secrets = actualSecrets; nativeFactory = configuredNativeFactory;
        if ((configuredTaskTargetFactory is null) != (actualOwnedTaskFactory is null))
            throw new ArgumentException("The configured Task factory must transfer its actual owned host together.");
        if (configuredAppearanceTargetFactory is not null && actualOwnedTaskFactory is null)
            throw new ArgumentException("The appearance target factory requires the same actual transferred host owner.");
        if (configuredComposerTargetFactory is not null && actualOwnedTaskFactory is null)
            throw new ArgumentException("The Composer target factory requires the actual transferred host owner.");
        rootOwnership = RuleProfileRootIoAdmission.Reserve(productionDirectory, this);
        try
        {
            if (actualOwnedTaskFactory is not null)
            { rootOwnership.RetainActualOwner(actualOwnedTaskFactory); rootOwnership.PhysicalResources.Retain(actualOwnedTaskFactory); }
            taskTargetFactory = configuredTaskTargetFactory;
            appearanceTargetFactory = configuredAppearanceTargetFactory;
            composerTargetFactory = configuredComposerTargetFactory;
        }
        catch { rootOwnership.RetireFailedConstructor(); throw; }
    }
    internal bool IsOpen => Volatile.Read(ref closing) == 0 && rootOwnership.IsOpen;
    public bool OwnsTargetLease(RuleSupportedRestoreTargetLease lease) =>
        lease is OwnedRuleSupportedRestoreTargetLease actual && ReferenceEquals(actual.Issuer, this) &&
        ReferenceEquals(Volatile.Read(ref latest), actual) && IsOpen && actual.OwnsActualResources;
    internal void Retire(OwnedRuleSupportedRestoreTargetLease exact) => Interlocked.CompareExchange(ref latest, null, exact);

    /// <summary>
    /// This is an explicit consumer of the actual transferred envelope owner.
    /// Once admission succeeds the caller must not use or close it separately.
    /// Every prior source extraction is joined BEFORE target allocation. The
    /// envelope is retained data; it supplies no target/native/creation rights.
    /// </summary>
    public Task<OwnedRuleSupportedRestoreTargetLease> CreateAndFenceDistinctAsync(
        ProfileTransferRestoreEnvelopeOwner actualOwnedInput, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualOwnedInput);
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (closing != 0 || creation is not null || !actualOwnedInput.IsCurrentlyOwned) throw RuleFreshProfileCreator.Held();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var promise = new TaskCompletionSource<OwnedRuleSupportedRestoreTargetLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Retain the complete producer/cleanup promise before input admission
            // or catalog/creator/SQL/native work. A refusal stays a real joined
            // task; there is no second identity or automatic retry.
            creation = promise.Task;
            producer = CompleteCreationAsync(start.Task, promise, actualOwnedInput);
            try
            {
                // Retain this exact live input before its ownership admission
                // or any source/target work. This uses one of the root's
                // preallocated64 reference slots. Refused admission never
                // closes or adopts a different issuer's input.
                rootOwnership.RetainActualOwner(actualOwnedInput);
                start.TrySetResult(actualOwnedInput.TryAdmitDistinctTarget(this));
            }
            catch (Exception error)
            {
                promise.TrySetException(error); start.TrySetResult(false);
            }
            return creation;
        }
    }
    private async Task CompleteCreationAsync(Task<bool> start,
        TaskCompletionSource<OwnedRuleSupportedRestoreTargetLease> completion, ProfileTransferRestoreEnvelopeOwner source)
    {
        try
        {
            if (!await start.ConfigureAwait(false)) throw RuleFreshProfileCreator.Held();
            completion.TrySetResult(await rootOwnership.RunRetainedAsync(() => CreateActualAsync(source)).ConfigureAwait(false));
        }
        catch (Exception error)
        {
            // Refused input admission never transfers it from a different
            // actual owner. Once CreateActual enters, that producer owns every
            // input/resource retirement on all exits before this settlement.
            completion.TrySetException(error);
        }
    }
    private async Task<OwnedRuleSupportedRestoreTargetLease> CreateActualAsync(ProfileTransferRestoreEnvelopeOwner actualSource)
    {
        ProfileOwnedDatabaseLease? catalog = null; ProfileOwnedDatabaseLease? lifecycle = null; SqliteConnection? connection = null;
        SqliteLocalMailStore? store = null; RuleFreshProfileCreator? fresh = null;
        OwnedRuleSupportedRestoreTargetLease? target = null; Exception? first = null;
        var source = actualSource;
        try
        {
            await source.JoinPriorEnvelopeProducersAsync().ConfigureAwait(false);
            if (!IsOpen || !source.OwnsDistinctTargetIssuer(this)) throw RuleFreshProfileCreator.Held();
            var admission = await RuleDesktopProfileCatalog.AcquireRestoreTargetCatalogAsync(productionDirectory).ConfigureAwait(false);
            catalog = admission.Catalog;
            fresh = new(admission.Root, admission.Installation, secrets);
            var actualCreation = await fresh.CreateDistinctAsync(CancellationToken.None).ConfigureAwait(false);
            var binding = actualCreation.Binding; var attempt = actualCreation.CreationAttemptId;
            var enrollment = new RuleFreshProfileEnrollmentSession(fresh, nativeFactory(fresh) ?? throw RuleFreshProfileCreator.Held());
            var known = await enrollment.EnrollAsync(actualCreation, CancellationToken.None).ConfigureAwait(false);
            known.RequireCompletedRoutingFacts();
            if (known.Binding != binding || known.CreationAttemptId != attempt || !RuleFreshProfileCreator.Hex(known.AuthorityGeneration, 32) ||
                !RuleFreshProfileCreator.Hex(known.WholeMarkerSha256, 64)) throw RuleFreshProfileCreator.Held();
            // Enrollment consumed and closed the original positive creation lease.
            // Its routing facts do not recreate authority; THIS producer retains
            // its private original attempt and catalog continuously across close.
            var retiredFresh = fresh;
            await retiredFresh.DisposeAsync().ConfigureAwait(false); fresh = null;
            if (!IsOpen || !source.OwnsDistinctTargetIssuer(this)) throw RuleFreshProfileCreator.Held();
            var selected = new RuleDesktopProfileSelection(admission.Root, binding, attempt, known.AuthorityGeneration!);
            foreach (var leaf in new[] { "config", "cache", "logs" })
            FreshProfilePhysicalClaim.CreatePrivateDistinctDirectory(Path.Combine(selected.ProfileDirectory, leaf));
            selected.RequireExistingRouting();
            await rootOwnership.AcquireExistingProfileControlAsync(selected.ProfileDirectory).ConfigureAwait(false);
            store = new(selected.Options, secrets);
            var existingNative = nativeFactory(null) ?? throw RuleFreshProfileCreator.Held();
            var coordinator = new RuleOriginalContinuityStoreCoordinator(binding, existingNative, selected.PrivateRulesRoot);
            store.BindRuleOriginalContinuityIssuer(coordinator);
            // Complete explicit Initialize through all readiness owners BEFORE
            // admitting this new real lifecycle; never use a borrowed shortcut.
            await store.InitializeAsync(CancellationToken.None).ConfigureAwait(false);
            var owned = await store.AcquireSupportedRestoreTargetAdmissionAsync(selected).ConfigureAwait(false);
            lifecycle = owned.Lifecycle; connection = owned.Connection;
            if (!IsOpen || !source.OwnsDistinctTargetIssuer(this)) throw RuleFreshProfileCreator.Held();
            target = new(this, selected, known.WholeMarkerSha256!, catalog, lifecycle, connection, store, source);
            rootOwnership.RetainActualOwner(target);
            lock (gate)
            {
                if (!IsOpen || !target.OwnsActualResources) throw RuleFreshProfileCreator.Held();
                Volatile.Write(ref latest, target);
            }
            catalog = null; lifecycle = null; connection = null; store = null; source = null!;
            await target.StartFenceAsync(existingNative).ConfigureAwait(false);
            if (!target.OwnsCurrentFence) throw RuleFreshProfileCreator.Held();
            var result = target; target = null; return result;
        }
        catch (Exception error) { first = target?.FirstFailure ?? error; rootOwnership.RecordBodyFailure(error); }
        finally
        {
            if (target is not null) try { await target.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (connection is not null) try { await lifecycle!.RetireIndependentResourceAsync(connection).ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (store is not null) try { store.RetireSupportedRestoreTargetSecrets(); } catch (Exception error) { first ??= error; }
            if (lifecycle is not null) try { await lifecycle.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (fresh is not null) try { await fresh.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (catalog is not null) try { await catalog.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (source is not null)
                try { await rootOwnership.RetireExternalAsync(source).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; }
        }
        if (target is not null && (target.KnownFence is not null ||
            target.NativeIntentWriteState != RuleContinuityNativeWriteState.NotAttempted ||
            target.FenceMarkerWriteState != RuleContinuityMarkerWriteState.NotAttempted))
        {
            // Diagnostic allocation cannot replace the already retained actual
            // first failure. Partial states remain explicitly not a known fence.
            RuleSupportedRestoreTargetKnownException reported;
            try { reported = new(target.KnownFence, target.NativeIntentWriteState, target.FenceMarkerWriteState, first!); }
            catch (Exception) { ExceptionDispatchInfo.Capture(first!).Throw(); throw; }
            throw reported;
        }
        ExceptionDispatchInfo.Capture(first!).Throw(); throw RuleFreshProfileCreator.Held();
    }
    public ValueTask DisposeAsync()
    {
        rootOwnership.RequireNotCurrentProducer();
        lock (gate)
        {
            if (close is not null) return new(close);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var actual = CloseAsync(start.Task, creation, producer, rootOwnership); closing = 1; close = actual; start.TrySetResult(true); return new(actual);
        }
    }
    private static async Task CloseAsync(Task start, Task<OwnedRuleSupportedRestoreTargetLease>? actualCreation, Task? actualProducer, RuleProfileRootIoAdmission actualRootOwnership)
    {
        await start.ConfigureAwait(false); Exception? first = null; OwnedRuleSupportedRestoreTargetLease? target = null;
        if (actualCreation is not null) try { target = await actualCreation.ConfigureAwait(false); } catch (Exception error) { first = error; }
        if (actualProducer is not null) try { await actualProducer.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (target is not null) try { await target.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        try { await actualRootOwnership.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}

public sealed class RuleSupportedRestoreTargetKnownException : IOException
{
    internal RuleSupportedRestoreTargetKnownException(RuleSupportedRestoreFenceFact? actualKnown,
        RuleContinuityNativeWriteState actualNativeState, RuleContinuityMarkerWriteState actualMarkerState, Exception first)
        : base("The target attempt retains its actual write/readback facts and remains held.", first)
    { KnownFence = actualKnown; NativeIntentWriteState = actualNativeState; FenceMarkerWriteState = actualMarkerState; }
    public RuleSupportedRestoreFenceFact? KnownFence { get; }
    public RuleContinuityNativeWriteState NativeIntentWriteState { get; }
    public RuleContinuityMarkerWriteState FenceMarkerWriteState { get; }
}
