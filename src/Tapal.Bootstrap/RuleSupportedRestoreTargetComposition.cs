using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Composition;

/// <summary>
/// Explicit supported-restore prerequisite only. Trusted host code supplies its
/// actual production directory/secrets/native factory and retains this creator.
/// Nothing registers or invokes it on normal startup, missing state or parsing.
/// Full typed import/quarantine/completion/UI wiring remains unavailable.
/// </summary>
internal static class RuleSupportedRestoreTargetComposition
{
    internal static RuleSupportedRestoreTargetCreator CreateExplicitDistinctTargetOwner(
        string configuredProductionDataDirectory, ISecretStore actualSecrets,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualNativeFactory) =>
        new(configuredProductionDataDirectory, actualSecrets, actualNativeFactory);

    // Explicit ownership transfer of a separate actual host, never a borrowed
    // ordinary production platform. The original root retains its close owner.
    internal static RuleSupportedRestoreTargetCreator CreateExplicitDistinctTargetOwner(
        string configuredProductionDataDirectory, ISecretStore actualSecrets,
        Func<IRuleFreshProfileCreationIssuer?, IRuleContinuityNativeBacking> actualNativeFactory,
        IPlatformServices actualOwnedTaskHost)
    {
        var tasks = new RuleSupportedRestoreTaskTargetComposition(actualOwnedTaskHost);
        return new(configuredProductionDataDirectory, actualSecrets, actualNativeFactory, tasks.Create, tasks, tasks.CreateAppearance, tasks.CreateComposer);
    }
}
