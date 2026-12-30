namespace Tapal.Core.Contracts;

public sealed record RuleOriginalPreviewCaptureStoreContext(
    RuleOriginalPreviewCaptureRequest Request, long ObservedJournalHeadRevision,
    IRetainedRuleOriginalContinuityJournalReader JournalReader);

/// <summary>
/// Same actual configured original issuer and ownership order; separate typed
/// input rather than a manufactured eligible plan or single-account context.
/// There is no default/no-op successful adapter. Data still requires the exact
/// live lease/checkpoint issuer and full native/file/SQL actual acknowledgements.
/// </summary>
public interface IRuleOriginalPreviewCaptureContinuityIssuer : IRuleOriginalContinuityStoreIssuer
{
    Task<RuleOriginalContinuityStoreLease> AcquireCapturedPreviewAsync(
        RuleOriginalPreviewCaptureStoreContext context, CancellationToken cancellationToken);
}
