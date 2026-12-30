namespace Tapal.Core.Contracts;

/// <summary>
/// Read-only configuration identity for the original Rules command store.
/// This is never a retained admission, native acknowledgment, current journal
/// observation, effect result, replay permission or current Undo authority.
/// </summary>
public interface IRuleOriginalContinuityCompositionWitness
{
    bool HasBoundRuleOriginalContinuityIssuer(IRuleOriginalContinuityStoreIssuer issuer);
}
