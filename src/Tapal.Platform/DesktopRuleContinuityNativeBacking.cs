using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>Dedicated native prerequisite; deliberately unselected by existing composition.</summary>
public sealed class DesktopRuleContinuityNativeBacking : IRuleContinuityNativeBacking
{
    private readonly IRuleFreshProfileCreationIssuer? trustedFreshIssuer;
    public DesktopRuleContinuityNativeBacking(IRuleFreshProfileCreationIssuer? trustedFreshIssuer) =>
        this.trustedFreshIssuer = trustedFreshIssuer;

    public async Task<RuleContinuityNativeLease> AcquireAsync(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken) =>
        await ReserveAcquisition(expectedBinding, cancellationToken).AcquireAsync().ConfigureAwait(false);
    internal RuleContinuityNativeAcquisitionCustody ReserveAcquisition(
        RuleContinuityProfileBinding expectedBinding, CancellationToken cancellationToken) =>
        RuleContinuityNativeAcquisitionCustody.Reserve(expectedBinding, trustedFreshIssuer, cancellationToken);
}
