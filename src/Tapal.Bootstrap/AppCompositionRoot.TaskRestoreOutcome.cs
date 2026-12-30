using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Composition;

public static partial class AppCompositionRoot
{
    // Explicit caller operation, never ordinary startup/absence/parsed import.
    // Before Data root admission the actual host remains caller-owned. After
    // admission the existing Data constructor is the sole retained close owner.
    public static RuleSupportedRestoreTaskOutcomeObserver CreateTaskRestoreOutcomeObserver(
        IPlatformServices actualOwnedHost, string productionDataDirectory, SupportedRestoreTaskRestartRequest expected)
    {
        ArgumentNullException.ThrowIfNull(actualOwnedHost);
        RuleSupportedRestoreTaskOutcomeObserver.ValidateRequest(expected);
        var actual = new RuleSupportedRestoreTaskTargetComposition(actualOwnedHost);
        return RuleSupportedRestoreTaskOutcomeObserver.CreateExplicit(productionDataDirectory, actualOwnedHost.SecretStore,
            actual, expected, (selected, request, token) =>
                actual.CreateRestoreOutcomeObservationStore(selected).ObserveOriginalRestoreOutcomeAsync(request, token));
    }
}
