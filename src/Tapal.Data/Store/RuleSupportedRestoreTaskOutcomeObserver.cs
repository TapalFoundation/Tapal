using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store;

// Explicit observation operation only. It owns a separately transferred host
// and existing-only root controls. It issues no restore/selection/replay rights.
public sealed class RuleSupportedRestoreTaskOutcomeObserver : IAsyncDisposable
{
    private readonly RuleProfileRootIoAdmission root;
    private readonly string productionDirectory;
    private readonly ISecretStore secrets;
    private readonly SupportedRestoreTaskRestartRequest request;
    private readonly Func<RuleDesktopProfileSelection, SupportedRestoreTaskRestartRequest, CancellationToken,
        Task<SupportedRestoreTaskRestartObservation>> observeOriginalTask;
    private readonly object gate = new();
    private Task<SupportedRestoreTaskRestartObservation>? producer;
    private Task? close;
    private SupportedRestoreTaskRestartObservation? observed;
    private RuleSupportedRestoreTaskOutcomeObserver(string productionDirectory, ISecretStore secrets,
        IAsyncDisposable actualOwnedHost, SupportedRestoreTaskRestartRequest request,
        Func<RuleDesktopProfileSelection, SupportedRestoreTaskRestartRequest, CancellationToken,
            Task<SupportedRestoreTaskRestartObservation>> observeOriginalTask)
    {
        this.productionDirectory = productionDirectory; this.secrets = secrets; this.request = request;
        this.observeOriginalTask = observeOriginalTask;
        root = RuleProfileRootIoAdmission.Reserve(productionDirectory, this);
        try { root.RetainActualOwner(actualOwnedHost); root.PhysicalResources.Retain(actualOwnedHost); }
        catch { root.RetireFailedConstructor(); throw; }
    }
    public static RuleSupportedRestoreTaskOutcomeObserver CreateExplicit(string productionDirectory, ISecretStore actualSecrets,
        IAsyncDisposable actualOwnedHost, SupportedRestoreTaskRestartRequest expected,
        Func<RuleDesktopProfileSelection, SupportedRestoreTaskRestartRequest, CancellationToken,
            Task<SupportedRestoreTaskRestartObservation>> observeOriginalTask)
    {
        ArgumentNullException.ThrowIfNull(actualSecrets); ArgumentNullException.ThrowIfNull(actualOwnedHost);
        ArgumentNullException.ThrowIfNull(observeOriginalTask); ValidateRequest(expected);
        return new(Path.GetFullPath(productionDirectory), actualSecrets, actualOwnedHost, expected, observeOriginalTask);
    }
    // Pure bounded validation only; supplies no root, path or effect ownership.
    public static void ValidateRequest(SupportedRestoreTaskRestartRequest expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (!RuleFreshProfileCreator.Hex(expected.InstallationId, 32) || !RuleFreshProfileCreator.Hex(expected.ProfileId, 64) ||
            !RuleFreshProfileCreator.Hex(expected.CreationAttemptId, 32) || !RuleFreshProfileCreator.Hex(expected.TargetEpoch, 32) ||
            !RuleFreshProfileCreator.Hex(expected.MainAttemptId, 32) || expected.MaximumTaskRows <= 0 ||
            expected.MaximumTaskRows > TaskRestoreOutcomeCodec.MaximumRows || expected.MaximumManifestItems is < 1 or > ProfileTransferEnvelopeLimits.MaximumItems ||
            TaskRestoreProjection.ObserverCharge(expected.MaximumTaskRows, expected.MaximumManifestItems) > expected.MaximumOwnedMemoryBytes ||
            TaskRestoreProjection.OutcomeStagingCharge(expected.MaximumTaskRows) > expected.MaximumStagingBytes ||
            expected.MaximumOpenDescriptors < 24 + TaskRestoreProjection.RestoreOpenDescriptors)
            throw new InvalidOperationException("The explicit Task observation credit or routing is unavailable.");
    }
    public SupportedRestoreTaskRestartObservation? ActualObservation => Volatile.Read(ref observed);
    public Task<SupportedRestoreTaskRestartObservation> ObserveOnceAsync(CancellationToken token)
    {
        root.RequireNotCurrentProducer();
        lock (gate)
        {
            if (producer is not null) return producer;
            if (close is not null) throw new InvalidOperationException("The explicit Task observer is closed.");
            token.ThrowIfCancellationRequested();
            producer = root.RunRetainedAsync(async () =>
            {
                var selected = await RuleDesktopProfileCatalog.ObserveExistingRestoreRouteAsync(productionDirectory, request, token).ConfigureAwait(false);
                var task = await observeOriginalTask(selected, request, token).ConfigureAwait(false);
                var mainState = "Unavailable";
                if ((task.Task.Acknowledged ?? task.Task.Precommit ?? task.Task.Intent)?.Binding is { } binding)
                {
                    var originalMain = new SqliteLocalMailStore(selected.Options, secrets);
                    mainState = await originalMain.ObserveOriginalTaskRestoreAttemptAsync(binding, token).ConfigureAwait(false);
                }
                var retained = task with { MainState = mainState, FreshObserverPhysicalSettlementKnown = false };
                Volatile.Write(ref observed, retained); return retained;
            });
            return producer;
        }
    }
    public ValueTask DisposeAsync()
    {
        root.RequireNotCurrentProducer();
        lock (gate) return new(close ??= CloseActualAsync());
    }
    private async Task CloseActualAsync()
    {
        Exception? first = null;
        if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception error) { first = error; }
        try { await root.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        if (observed is { } actualObservation)
            Volatile.Write(ref observed, actualObservation with { FreshObserverPhysicalSettlementKnown = true });
    }
}
