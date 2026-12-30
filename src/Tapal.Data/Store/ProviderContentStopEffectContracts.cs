namespace Tapal.Data.Store;

/// <summary>
/// Dormant D2c/D2e effect route for one normally acknowledged preclaim.
/// A successful return acknowledges the typed result in the same database
/// transaction as any fetch-ticket/publication change. A thrown call, including
/// an ambiguous commit, is not a reason to retry the effect: observe/reconcile
/// the exact operation and ticket after reopen. This is not worker-death proof.
/// </summary>
public interface IProviderContentStopEffectStore
{
    Task<ProviderContentAbandonmentResult> AbandonClaimedProviderContentAttemptAsync(
        ProviderContentStopEffectCapability capability, CancellationToken cancellationToken);
}
