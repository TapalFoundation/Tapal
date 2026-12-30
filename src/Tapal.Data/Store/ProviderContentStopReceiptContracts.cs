namespace Tapal.Data.Store;

/// <summary>
/// A Stop receipt is historical observation only. In particular Unconfirmed is
/// never authority to invoke an effect again, even after a process restart.
/// </summary>
public enum ProviderContentStopReceiptReadKind
{
    Complete, Missing, Held, KeyUnavailable, Malformed, Retired
}

/// <summary>A token-free, immutable observation of one retained Stop slot.</summary>
public sealed record ProviderContentStopTicketReceipt(
    int Ordinal,
    ProviderContentStopClaimState State,
    DateTimeOffset FetchCreatedAtUtc,
    ProviderContentAbandonmentKind? ResultKind,
    ProviderContentFetchObservationKind? FetchKind,
    ProviderContentPublicationKind? PublicationKind,
    ProviderContentPublicationHoldCode? PublicationHoldCode,
    bool? TicketCancellationChanged,
    DateTimeOffset? AcknowledgedAtUtc)
{
    // Neither an unattempted/ambiguous claim nor a typed review-required
    // acknowledgement is a clean Stop result or permission to retry.
    public bool RequiresReview => State != ProviderContentStopClaimState.Acknowledged ||
        ResultKind is ProviderContentAbandonmentKind.Unknown or ProviderContentAbandonmentKind.TicketMismatch;
}

/// <summary>
/// An exact account-incarnation roster. Its ticket collection cannot be
/// mutated by a caller; no raw fetch token or effect capability is exposed.
/// </summary>
public sealed class ProviderContentStopOperationReceipt
{
    internal ProviderContentStopOperationReceipt(Guid operationId, string accountId,
        string accountIncarnationId, DateTimeOffset createdAtUtc,
        DateTimeOffset readyAtUtc, ProviderContentStopTicketReceipt[] tickets)
    {
        OperationId = operationId;
        AccountId = accountId;
        AccountIncarnationId = accountIncarnationId;
        CreatedAtUtc = createdAtUtc;
        ReadyAtUtc = readyAtUtc;
        Tickets = Array.AsReadOnly((ProviderContentStopTicketReceipt[])tickets.Clone());
    }

    public Guid OperationId { get; }
    public string AccountId { get; }
    public string AccountIncarnationId { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset ReadyAtUtc { get; }
    public IReadOnlyList<ProviderContentStopTicketReceipt> Tickets { get; }
}

/// <summary>
/// Exact compact evidence that a formerly complete Stop operation was
/// ordinarily retired. The per-ticket result and effect capability are gone;
/// the private replay reservations are never returned to callers.
/// </summary>
public sealed record ProviderContentStopRetiredOperationReceipt(
    Guid OperationId,
    string AccountId,
    string AccountIncarnationId,
    int TicketCount,
    DateTimeOffset RetiredAtUtc);

/// <summary>
/// Missing means no exact operation in this readable database snapshot for the
/// current requested account incarnation; it cannot prove global never-issuance
/// across an older backup, archive or another device. Retired means an exact
/// 0091 tombstone with all private replay reservations, not a recoverable ticket
/// roster or proof of individual effect outcomes. Held covers unavailable or
/// unverified history, including a removed account or changed incarnation;
/// Malformed never returns a partial roster/tombstone. Complete describes roster
/// structure, not clean Stop settlement. None grants retry.
/// </summary>
public sealed record ProviderContentStopReceiptReadResult(
    ProviderContentStopReceiptReadKind Kind,
    ProviderContentStopOperationReceipt? Operation = null,
    ProviderContentStopRetiredOperationReceipt? RetiredOperation = null);

public interface IProviderContentStopReceiptReader
{
    Task<ProviderContentStopReceiptReadResult> ReadProviderContentStopOperationAsync(
        Guid operationId, string accountId, string accountIncarnationId,
        CancellationToken cancellationToken);
}

public enum ProviderContentStopDurableReadKind
{
    Complete = 0,
    Missing = 1,
    Held = 2,
    KeyUnavailable = 3,
    Malformed = 4,
    Retired = 5,
    RemovedAccountTombstone = 6,
    HeldBackupRollback = 7
}

/// <summary>
/// Token-free evidence from schema <c>0123</c> (<c>provider_content_stop_removal_tombstones</c>)
/// proving an admitted Stop operation survived exact <c>DeleteLocalData</c> account removal (<c>D3d</c>).
/// Never exposes raw fetch tokens or recovery effect capabilities.
/// </summary>
public sealed record ProviderContentStopRemovalTombstoneReceipt(
    Guid OperationId,
    string AccountId,
    string AccountIncarnationId,
    Guid RemovalOperationId,
    int TicketCount,
    DateTimeOffset RetiredAtUtc,
    string SourceKind);

/// <summary>
/// Unified cross-reopen and post-removal Stop observation combining live <c>0089</c>, ordinary retired
/// <c>0091</c>, post-<c>DeleteLocalData</c> removal tombstones (<c>0123</c>), and <c>L1182</c> external
/// trusted head rollback detection (<c>D3d</c> / <c>D3</c>).
/// </summary>
public sealed record ProviderContentStopDurableReceiptObservation(
    ProviderContentStopDurableReadKind Kind,
    ProviderContentStopReceiptReadResult? LiveOrRetiredResult = null,
    ProviderContentStopRemovalTombstoneReceipt? RemovalTombstone = null,
    ProviderContentStopRollbackFenceVerdict? RollbackVerdict = null,
    string? DiagnosticCode = null);
