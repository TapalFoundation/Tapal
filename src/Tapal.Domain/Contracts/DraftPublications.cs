namespace Tapal.Core.Contracts;

/// <summary>
/// Exact identity of one local save intent. RequestSha256 is a versioned binding
/// of the original operation, destination and serialized payload, not a content
/// ownership token. Different bytes at the same OperationId are a conflict.
/// </summary>
public sealed record DraftPublicationIdentity(string AccountId, string OperationId,
    string MessageId, string FolderId, int RequestVersion, string RequestSha256);

public enum DraftPublicationWriteKind
{
    Committed,
    AlreadyCommitted,
    Pending,
    Held,
    NotAdmitted,
    Conflict
}

public enum DraftPublicationObservationKind
{
    Unknown,
    Planned,
    Committed,
    Held
}

public enum DraftPublicationReason
{
    AccountMissing,
    DestinationMissing,
    ScopeMismatch,
    IdentityOccupied,
    ScopeChanged,
    PlanMismatch,
    ResourceLimit,
    Cancelled,
    PublicationFailed
}

/// <summary>
/// Committed/AlreadyCommitted acknowledge the historical atomic local draft and
/// initial queue insertion, not current row existence, provider delivery or file
/// ownership. Pending/Held must not authorize republishing or a replacement ID.
/// Identity always describes this supplied request; a foreign-account collision
/// must not disclose the other request. Successful acknowledgements have no reason.
/// </summary>
public sealed record DraftPublicationResult(DraftPublicationWriteKind Kind,
    DraftPublicationIdentity Identity, DraftPublicationReason? Reason = null);

/// <summary>
/// Immutable historical identity with observed lifecycle state. ScopeIsCurrent
/// is a sticky preparation witness observation, not permission to resume. The
/// receipt exposes no private publication namespace, storage key or content.
/// A terminal receipt remains observable after queue/message/account deletion.
/// </summary>
public sealed record DraftPublicationReceipt(DraftPublicationIdentity Identity,
    bool ScopeIsCurrent, DateTimeOffset PreparedAt, DateTimeOffset? TerminalAt,
    DraftPublicationReason? HoldReason);

/// <summary>
/// A complete same-transaction account-scoped publication-journal observation.
/// Unknown has no journal receipt and does not exclude a separate immutable
/// pre-preparation cancellation fence; exact-original Abandon reconciles that.
/// every other kind has one. Corrupt/unsupported retained evidence is an explicit
/// failure, never Unknown. Planned has no terminal time/reason; Committed has a
/// terminal time and no reason; Held has a terminal time and a finite reason.
/// Reading never publishes, adopts files, refreshes authority or changes state.
/// </summary>
public sealed record DraftPublicationObservation(DraftPublicationObservationKind Kind,
    DraftPublicationReceipt? Receipt = null);

/// <summary>
/// Compatibility save callers received a known noncommitted outcome. Preserve
/// its original request identity for observation; this is not evidence that no
/// attachment was published or permission to create a replacement save identity.
/// </summary>
public sealed class DraftPublicationRefusedException : InvalidOperationException
{
    public DraftPublicationResult Result { get; }

    public DraftPublicationRefusedException(DraftPublicationResult result)
        : base("The draft save requires review of its original operation before continuing.")
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!Enum.IsDefined(result.Kind) || result.Kind is DraftPublicationWriteKind.Committed or DraftPublicationWriteKind.AlreadyCommitted)
            throw new ArgumentException("Only a known noncommitted draft result can be retained.", nameof(result));
        Result = result;
    }
}

/// <summary>
/// A result was acknowledged or coherently observed before owned-resource cleanup
/// failed. Retain that result and show secondary cleanup attention. This does not
/// convert a commit exception into success or authorize a fresh retry identity.
/// </summary>
public sealed class DraftPublicationAcknowledgedException : Exception
{
    public DraftPublicationResult Result { get; }

    public DraftPublicationAcknowledgedException(DraftPublicationResult result, Exception cleanupFailure)
        : base("The draft result was recorded, but local cleanup did not finish. Review the retained result before continuing.", cleanupFailure)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(cleanupFailure);
        if (!Enum.IsDefined(result.Kind))
            throw new ArgumentException("The retained draft result kind is unsupported.", nameof(result));
        Result = result;
    }
}
