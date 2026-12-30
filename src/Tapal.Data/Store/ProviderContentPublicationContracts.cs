using Tapal.Core.Domain;
using Tapal.Core.Contracts;
using System.Text.Json.Serialization;

namespace Tapal.Data.Store;

public enum ProviderContentPublicationKind { Unknown, Planned, Committed, Held }

public enum ProviderContentPublicationHoldCode
{
    TicketStale, Cancelled, ScopeMismatch, TargetMissing, LocationUncertain,
    PendingLocalOperation, PlanMismatch, PublicationUnavailable, ArchiveInvalid,
    ArchiveLimit, InvalidContent, ResourceLimit
}

/// <summary>
/// Retained publication history, not proof that this generation remains selected,
/// its files remain available, or a worker stopped. The original fetch binding is
/// immutable; its creation time is distinct from publication preparation time.
/// </summary>
public sealed record ProviderContentPublicationRecord(
    ProviderContentFetchTicket Fetch,
    int PayloadVersion,
    string PayloadSha256,
    ProviderContentProjectionStatus ProjectionStatus,
    IReadOnlyList<ProviderContentDiagnosticCode> Diagnostics,
    int PlannedBlobCount,
    int AttachmentCount,
    DateTimeOffset PreparedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    ProviderContentPublicationHoldCode? HoldCode)
{
    /// <summary>Null identifies a historical v1 plan; nonnull binds new List-ID evidence to v1 content.</summary>
    public string? ListEvidenceSha256 { get; init; }

    /// <summary>Null is historical; a new digest binds recorded Importance to the exact v1 content.</summary>
    public string? ImportanceEvidenceSha256 { get; init; }

    /// <summary>Null is historical and cannot select new cleaning header inputs.</summary>
    public string? CleaningProtectionEvidenceSha256 { get; init; }
}

public sealed record ProviderContentPublicationObservation(
    ProviderContentPublicationKind Kind, ProviderContentPublicationRecord? Publication = null);

/// <summary>
/// Read-only, unselected prerequisite for exact-token commit reconciliation.
/// Unknown also means outside the requested account. Planned never authorizes
/// retry, file adoption, deletion or automatic cancellation. Unsupported versions
/// and malformed evidence fail explicitly, never become Unknown or Committed.
/// </summary>
public interface IProviderContentPublicationObserver
{
    Task<ProviderContentPublicationObservation> ReadProviderContentPublicationAsync(
        string accountId, string fetchToken, CancellationToken cancellationToken);
}

public enum ProviderContentWriteKind { Committed, AlreadyCommitted, Pending, Held, NotAdmitted, Conflict }

/// <summary>
/// Only Committed/AlreadyCommitted acknowledge publication history. NotAdmitted
/// created no publication plan; Held is a durable terminal plan outcome. Pending
/// must be reconciled, never blindly republished. Exceptions remain uncertain.
/// </summary>
public sealed record ProviderContentWriteResult(
    ProviderContentWriteKind Kind, string? MessageId = null, ProviderContentPublicationHoldCode? HoldCode = null)
{
    /// <summary>Only a normally returned new Complete Inbox commit may carry this original observation.</summary>
    [JsonIgnore]
    public ProviderCommittedInboxOriginal? CommittedInboxOriginal { get; internal init; }
}

/// <summary>
/// Copied original commit facts, not write authority, current selection, sender
/// authentication or proof that all replies were received. No raw bytes/handles.
/// The publisher constructs this before commit and returns it only with the
/// genuine committed result after its actual SQL cleanup has returned.
/// </summary>
public sealed class ProviderCommittedInboxOriginal
{
    internal ProviderCommittedInboxOriginal(MailSourceLifetimeClaim source, string folderId,
        string fetchToken, ProviderContentFetchRoute route, string pointer, string rawSha256, long rawBytes,
        long commitOrder = 0)
    {
        Source = source; FolderId = folderId; FetchToken = fetchToken; Route = route;
        RawPointerWitness = pointer; RawSha256 = rawSha256; RawBytes = rawBytes;
        CommitOrder = commitOrder;
    }
    public MailSourceLifetimeClaim Source { get; }
    public string FolderId { get; }
    public string FetchToken { get; }
    public ProviderContentFetchRoute Route { get; }
    public string RawPointerWitness { get; }
    public string RawSha256 { get; }
    public long RawBytes { get; }
    /// <summary>Original final-transaction order, or zero for explicitly unorderable history.</summary>
    public long CommitOrder { get; }
}

/// <summary>A bounded historical page, never current source or replay authority.</summary>
public sealed record ProviderReplyWatchCatchUpPage(long HighWater,
    IReadOnlyList<ProviderCommittedInboxOriginal> Originals, bool HasMore,
    bool OrderUnavailable, bool CursorOutsideHistory);

public interface IProviderReplyWatchCatchUpStore
{
    Task<ProviderReplyWatchCatchUpPage> ReadReplyWatchCatchUpPageAsync(
        MailSourceLifetimeClaim watched, long afterCommitOrder, CancellationToken cancellationToken);
}

/// <summary>Actual product child awaited by the original provider, never an async-void event.</summary>
public interface IProviderReceivedOriginalConsumer
{
    bool IsEnabled { get; }
    Task<ProviderReplyWatchCheckResult> ConsumeAsync(ProviderCommittedInboxOriginal original,
        CancellationToken cancellationToken);
}

/// <summary>Read-only exact original pair admission; no recapture by ID or provider work.</summary>
public interface IProviderCommittedInboxPublicationStore : IProviderContentPublicationStore
{
    Task<ProviderContentWriteResult> ReplaceProviderContentWithInboxObservationAsync(string accountId,
        string fetchToken, ProviderContentPayload payload, CancellationToken cancellationToken);
}

public interface IProviderCommittedOriginalVerificationStore
{
    Task<bool> VerifyReceivedReplyOriginalsAsync(ProviderCommittedInboxOriginal incoming,
        MailSourceLifetimeClaim watched, string watchedRawPointerWitness, CancellationToken cancellationToken);
}

public interface IProviderContentPublicationStore : IProviderContentPublicationObserver
{
    /// <summary>
    /// Captures borrowed payload synchronously. The token must precede the network
    /// fetch; this content-only command preserves flags, folder, thread and labels.
    /// Non-POP dates retain provider-summary semantics. POP Complete adopts the
    /// MIME HeaderDate, or epoch/unknown when absent; RawRetained preserves the
    /// current exact date pair. POP raw hash/length must match its first committed
    /// original when present. No stale authority is renewed and no files are deleted.
    /// </summary>
    Task<ProviderContentWriteResult> ReplaceProviderContentAsync(string accountId, string fetchToken,
        ProviderContentPayload payload, CancellationToken cancellationToken);
}
