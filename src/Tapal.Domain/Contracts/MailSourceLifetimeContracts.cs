namespace Tapal.Core.Contracts;

/// <summary>
/// Exact original local source claims. IDs alone and partially known lifetimes
/// are not a verified source; this value is data, not permission to open mail.
/// </summary>
public sealed record MailSourceLifetimeClaim(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageLocalIncarnationToken);

/// <summary>
/// Capture requires the account lifetime already observed by the selected
/// row's account owner. The store must not infer a replacement account from IDs.
/// </summary>
public sealed record MailSourceCaptureRequest(
    string AccountId,
    string ExpectedAccountIncarnationId,
    string MessageId,
    string ExpectedMessageLocalIncarnationToken);

public enum MailSourceLifetimeVerificationStatus
{
    Held,
    Verified
}

/// <summary>
/// A matched read-only local snapshot. Null means no source was captured.
/// The caller must still own its editor and selection before keeping the claim.
/// </summary>
public sealed record MailSourceCaptureReceipt(MailSourceLifetimeClaim? Source)
{
    public MailSourceLifetimeVerificationStatus Status => Source is null
        ? MailSourceLifetimeVerificationStatus.Held
        : MailSourceLifetimeVerificationStatus.Verified;
}

/// <summary>
/// Point-in-time observation only. Reverify at later navigation admission;
/// this receipt does not own a task row, account view or reader publication.
/// </summary>
public sealed record MailSourceLifetimeVerificationReceipt(MailSourceLifetimeVerificationStatus Status);

/// <summary>
/// Optional local capability, without provider access or message-content reads.
/// Capture and persisted-claim verification are separate so an unknown legacy
/// link can never be treated as a request to capture today's matching IDs.
/// </summary>
public interface IMailSourceLifetimeVerificationService
{
    Task<MailSourceCaptureReceipt> CaptureMailSourceLifetimeAsync(
        MailSourceCaptureRequest selection, CancellationToken cancellationToken);

    Task<MailSourceLifetimeVerificationReceipt> VerifyMailSourceLifetimeAsync(
        MailSourceLifetimeClaim persisted, CancellationToken cancellationToken);
}
