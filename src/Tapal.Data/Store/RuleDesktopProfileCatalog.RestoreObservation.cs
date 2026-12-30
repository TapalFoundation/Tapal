using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store;

public static partial class RuleDesktopProfileCatalog
{
    // Observation routing only. This does not select, recreate a creator,
    // supply a native fence or upgrade saved IDs to ownership authority.
    internal static async Task<RuleDesktopProfileSelection> ObserveExistingRestoreRouteAsync(
        string productionDataDirectory, SupportedRestoreTaskRestartRequest expected, CancellationToken token) =>
        await ObserveExistingRestoreRouteAsync(productionDataDirectory, expected.InstallationId, expected.ProfileId,
            expected.CreationAttemptId, expected.TargetEpoch, token).ConfigureAwait(false);
    internal static Task<RuleDesktopProfileSelection> ObserveExistingRestoreRouteAsync(
        string productionDataDirectory, SupportedRestoreMailAssetRestartRequest expected, CancellationToken token) =>
        ObserveExistingRestoreRouteAsync(productionDataDirectory, expected.InstallationId, expected.ProfileId,
            expected.CreationAttemptId, expected.TargetEpoch, token);
    private static async Task<RuleDesktopProfileSelection> ObserveExistingRestoreRouteAsync(string productionDataDirectory,
        string installationId, string profileId, string creationAttemptId, string targetEpoch, CancellationToken token)
    {
        RequireSupportedProfilePlatform();
        var rootOwnership = RuleProfileRootIoAdmission.Current ?? throw Held();
        var root = Root(productionDataDirectory);
        await rootOwnership.AcquireApplicationAsync(false, false, null, token).ConfigureAwait(false);
        FreshProfilePhysicalClaim.RequirePrivateDirectory(root);
        await rootOwnership.AcquireCollectionControlAsync(root, false).ConfigureAwait(false);
        var catalog = await rootOwnership.AcquireLifecycleAsync(Path.Combine(root, "catalog.v1"), true, token).ConfigureAwait(false);
        using var execution = catalog.EnterExecution();
        if (await ReadInstallationAsync(root).ConfigureAwait(false) != installationId) throw Held();
        var claim = await ReadExactBoundedAsync(Path.Combine(root, profileId + ".creation.v1"), 176).ConfigureAwait(false);
        if (claim != "TPFC1|" + installationId + "|" + profileId + "|" + creationAttemptId +
            "\nEPOCH|" + targetEpoch + "\n") throw Held();
        // No .selected/generation exists for this held target. Empty generation
        // explicitly denotes unavailable observation data, never a substitute
        // issuer. The existing selection constructor supplies paths only here.
        var route = new RuleDesktopProfileSelection(root, new(installationId, profileId, targetEpoch),
            creationAttemptId, string.Empty);
        FreshProfilePhysicalClaim.RequirePrivateDirectory(route.ProfileDirectory);
        await rootOwnership.AcquireExistingProfileControlAsync(route.ProfileDirectory).ConfigureAwait(false);
        foreach (var leaf in new[] { "store", "blobs", "config", "cache", "logs", "rules" })
            FreshProfilePhysicalClaim.RequirePrivateDirectory(Path.Combine(route.ProfileDirectory, leaf));
        if (await ReadInstallationAsync(root).ConfigureAwait(false) != installationId ||
            await ReadExactBoundedAsync(Path.Combine(root, profileId + ".creation.v1"), 176).ConfigureAwait(false) != claim)
            throw Held();
        return route;
    }
}
