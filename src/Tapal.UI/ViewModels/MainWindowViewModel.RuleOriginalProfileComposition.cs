using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly IRuleOriginalContinuityStoreIssuer? originalRulesContinuityIssuer;

    private static IRuleOriginalContinuityStoreIssuer? RequireOriginalRulesProfileComposition(
        IRuleOriginalContinuityStoreIssuer? configuredIssuer,
        ILocalMailStore actualLocalStore,
        IMailCommandService actualCommandStore)
    {
        if (configuredIssuer is null) return null;
        // Constructor composition is explicit. The same local/command store
        // must already carry this exact issuer and selected-profile binding.
        // This readonly witness grants no effect, replay or Undo authority.
        if (!ReferenceEquals(actualLocalStore, actualCommandStore) ||
            actualCommandStore is not IRuleOriginalContinuityCompositionWitness witness ||
            !witness.HasBoundRuleOriginalContinuityIssuer(configuredIssuer))
            throw new InvalidOperationException("The original Rules caller and store have different profile composition.");
        return configuredIssuer;
    }
}
