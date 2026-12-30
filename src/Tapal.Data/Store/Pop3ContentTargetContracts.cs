namespace Tapal.Data.Store;

/// <summary>
/// Captured before RETR. AttemptToken is a fresh caller-stable token retained
/// unchanged after uncertainty; settings/scope must not be refreshed on retry.
/// </summary>
public sealed record Pop3ContentTargetRequest(string AccountId, string ScopeToken,
    long ExpectedAccountLifecycleVersion, Pop3MaildropDescriptor Descriptor,
    string Uidl, string InitialFolderId, string AttemptToken);

public enum Pop3ContentTargetAdmissionKind
{
    Ready, RecordedAttempt, RequestMismatch, ScopeMismatch, FolderMismatch,
    MissingTarget, IdentityConflict, PendingLocalOperation, RecoveryRequired, ResourceLimit
}

/// <summary>Retained source identity, not current content availability or deletion ownership.</summary>
public sealed record Pop3UidlTarget(string MessageId, string AccountId, string ScopeToken,
    long AccountLifecycleVersion, string Uidl, string InitialFolderId, DateTimeOffset ReservedAtUtc,
    bool IsMessageCurrent, string? FirstPublicationToken, string? FirstRawSha256, long? FirstRawLength);

/// <summary>
/// Only a newly acknowledged Ready permits one new retrieval. RecordedAttempt
/// is observational and never renews a token or permits automatic RETR.
/// PlaceholderCreated is an acknowledgement from this call, not a body-import count.
/// </summary>
public sealed record Pop3ContentTargetAdmission(Pop3ContentTargetAdmissionKind Kind,
    Pop3UidlTarget? Target = null, ProviderContentFetchTicket? Ticket = null,
    bool PlaceholderCreated = false, ProviderContentFetchObservation? Fetch = null,
    ProviderContentPublicationObservation? Publication = null);

/// <summary>
/// Unselected pre-content-request prerequisite. Requires an explicitly enrolled
/// scope and existing destination; never creates/enables an account or folder.
/// Commit exceptions leave an unconfirmed outcome; retain the original request.
/// </summary>
public interface IPop3ContentTargetStore
{
    Task<Pop3ContentTargetAdmission> ReservePop3ContentTargetAsync(Pop3ContentTargetRequest request, CancellationToken ct);
}
