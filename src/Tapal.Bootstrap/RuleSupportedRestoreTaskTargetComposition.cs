using Tapal.App.Services;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Composition;

// An actually transferred host close owner, not a source-derived target issuer.
// The existing creator root retains this before any native/Task factory starts.
internal sealed class RuleSupportedRestoreTaskTargetComposition : IAsyncDisposable
{
    private readonly ExplicitProfilePlatformOwner host;
    private bool created, appearanceCreated, composerCreated;
    internal RuleSupportedRestoreTaskTargetComposition(IPlatformServices actualOwnedHost)
    { ArgumentNullException.ThrowIfNull(actualOwnedHost); host = new(actualOwnedHost); }
    internal ISupportedRestoreLocalTaskTarget Create(RuleDesktopProfileSelection selection,
        ProfilePhysicalResourceLoan actualRootPhysical, Func<ProfilePhysicalResourceLoan> actualProducerPhysical, Action requireCurrent,
        Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        requireCurrent(); selection.RequireExistingRouting();
        if (created) throw new InvalidOperationException("The original Task target was already constructed.");
        created = true;
        var platform = CreateSelectedPlatform(selection);
        var legacy = new LocalTaskStore(platform);
        var original = new SqliteLocalTaskStore(platform, legacy, encryptAtRest: true);
        return original.CreateSupportedRestoreLocalTarget(actualRootPhysical, actualProducerPhysical, requireCurrent,
            requireConfirmedHigherRetirement, recordBody, recordRetirement);
    }
    internal ISupportedRestoreAppearanceTarget CreateAppearance(RuleDesktopProfileSelection selection,
        ProfilePhysicalResourceLoan actualRootPhysical, Func<ProfilePhysicalResourceLoan> actualProducerPhysical, Action requireCurrent,
        Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        requireCurrent(); selection.RequireExistingRouting();
        if (appearanceCreated) throw new InvalidOperationException("The original appearance target was already constructed.");
        appearanceCreated = true;
        var original = new AppearancePreferenceService(CreateSelectedPlatform(selection));
        return original.CreateSupportedRestoreTarget(actualRootPhysical, actualProducerPhysical, requireCurrent,
            requireConfirmedHigherRetirement, recordBody, recordRetirement);
    }
    internal ISupportedRestoreComposerTarget CreateComposer(RuleDesktopProfileSelection selection,
        ProfileMutationDomain actualDomain, Action<IAsyncDisposable> retainActualTarget, ProfilePhysicalResourceLoan actualRootPhysical,
        Func<ProfilePhysicalResourceLoan> actualProducerPhysical, Action requireCurrent,
        Action requireConfirmedHigherRetirement, Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        requireCurrent(); selection.RequireExistingRouting();
        if (composerCreated) throw new InvalidOperationException("The original Composer target was already constructed.");
        composerCreated = true;
        var original = new ComposerRecoveryService(CreateSelectedPlatform(selection));
        return original.CreateSupportedRestoreComposerTarget(actualDomain, retainActualTarget, actualRootPhysical,
            actualProducerPhysical, requireCurrent, requireConfirmedHigherRetirement, recordBody, recordRetirement);
    }

    // Explicit observer composition only. The genuine Data catalog observation
    // supplies this selection; saved identifiers alone never construct it here.
    internal SqliteLocalTaskStore CreateRestoreOutcomeObservationStore(RuleDesktopProfileSelection selection)
    {
        if (created || appearanceCreated || composerCreated)
            throw new InvalidOperationException("The explicit observer host already has a store.");
        created = true;
        var platform = CreateSelectedPlatform(selection);
        return new SqliteLocalTaskStore(platform, new LocalTaskStore(platform), encryptAtRest: true);
    }
    private ExplicitProfilePlatformServices CreateSelectedPlatform(RuleDesktopProfileSelection selection)
    {
        var paths = new AppDataPaths(Path.Combine(selection.ProfileDirectory, "config"),
            Path.GetDirectoryName(selection.Options.DatabasePath)!,
            Path.Combine(selection.ProfileDirectory, "cache"), Path.Combine(selection.ProfileDirectory, "logs"));
        return new ExplicitProfilePlatformServices(host, paths);
    }
    public ValueTask DisposeAsync() => new(host.JoinReleaseAsync());
}
