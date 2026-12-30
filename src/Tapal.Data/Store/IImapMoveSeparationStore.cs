using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>
/// An explicit local decision to preserve an uncertain cached MOVE source as
/// separate from newly discovered destination mail. This does not prove whether
/// the server executed the MOVE or authorize a subsequent provider mutation.
/// </summary>
public sealed record ImapMoveSeparationRequest(
    string AccountId,
    string MessageId,
    string PendingOperationId,
    RemoteMessageLocation Source,
    string DestinationFolderProviderPath,
    string WriterGeneration,
    string? AccountIncarnationId = null);

public sealed record ImapDestinationScanIntent(
    ImapMoveSeparationRequest Request,
    string ScanToken,
    DateTimeOffset IssuedAtUtc);

// A durable unselected start bound to one immutable separation case. A zero
// cursor records no applied UID page and cannot authorize scan completion.
public sealed record ImapDestinationScanStartRequest(
    string AccountId,
    string MessageId,
    string IntentScanToken,
    string AdmittedWriterGeneration,
    uint UidValidity,
    uint HighWaterExclusive);

public sealed record ImapDestinationScanStart(
    ImapDestinationScanStartRequest Request,
    string ScanGeneration,
    DateTimeOffset StartedAtUtc);

public enum ImapDestinationScanStartOutcome { Issued, Existing, Conflict, NotEligible }

public sealed record ImapDestinationScanStartResult(
    ImapDestinationScanStartOutcome Outcome,
    ImapDestinationScanStart? Start = null);

// Read-only retained-case progress. A cursor is only the last committed page,
// never proof that the case, mailbox or historical recovery is complete.
public enum ImapDestinationScanProgressOutcome { Unstarted, Started, NotEligible }

public sealed record ImapDestinationScanProgressResult(
    ImapDestinationScanProgressOutcome Outcome,
    ImapDestinationScanStart? Start = null,
    uint PersistedThroughUid = 0);

// One bounded numeric UID interval from the exact admitted mailbox epoch.
// Summaries are provider observations, not trusted cursor proof by themselves.
public sealed record ImapDestinationScanPageRequest(
    ImapDestinationScanStart Start,
    string ObservedDestinationFolderProviderPath,
    uint RequestedAfterUid,
    int RequestedUidSpan,
    uint ScannedThroughUid,
    IReadOnlyList<ProviderMessageSnapshot> Summaries);

public enum ImapDestinationScanPageOutcome { Committed, Stale, NotEligible }

public sealed record ImapDestinationScanPageResult(
    ImapDestinationScanPageOutcome Outcome,
    uint PersistedThroughUid,
    int Applied = 0,
    int NotApplied = 0);

public enum ImapMoveSeparationOutcome { Issued, Existing, Conflict, NotEligible }

public sealed record ImapMoveSeparationResult(
    ImapMoveSeparationOutcome Outcome,
    ImapDestinationScanIntent? Intent = null);

public interface IImapMoveSeparationStore
{
    // Exact retained intent and current local eligibility are checked under
    // the account writer. A later provider observation still needs fresh
    // current-configuration admission and the same owner.
    Task<ImapDestinationScanProgressResult> ReadRetainedImapDestinationScanProgressAsync(
        ProviderAccountWriterLease owner,
        ImapDestinationScanIntent intent,
        CancellationToken cancellationToken);

    // Unselected prerequisite only. The caller must admit the exact current
    // account configuration generation and provider mailbox observation while
    // retaining this owner. Start issuance alone advances no cursor and proves
    // no scan completion.
    Task<ImapDestinationScanStartResult> BeginUnselectedImapDestinationScanAsync(
        ProviderAccountWriterLease owner,
        ImapDestinationScanStartRequest request,
        CancellationToken cancellationToken);

    // Unselected prerequisite only. The store commits summary effects, exact
    // typed decisions and one contiguous cursor page in a single transaction.
    // The caller must re-admit current configuration and the provider page
    // under this owner; a committed page never implies scan completion.
    Task<ImapDestinationScanPageResult> ApplyUnselectedImapDestinationScanPageAsync(
        ProviderAccountWriterLease owner,
        ImapDestinationScanPageRequest request,
        CancellationToken cancellationToken);

    // Enumerate immutable cases under the retained account writer, in exact
    // message-id order. A new case inserted before afterMessageId is found on
    // a later walk from the beginning. Reading a case does not admit a scan:
    // the caller must still verify its current configuration generation.
    Task<IReadOnlyList<ImapDestinationScanIntent>> ListRetainedImapDestinationScanIntentsAsync(
        ProviderAccountWriterLease owner,
        string accountId,
        string? afterMessageId,
        int limit,
        CancellationToken cancellationToken);

    // Account-removal callers use this under their retained account writer
    // before revocation/private cleanup. The deletion transaction and schema
    // trigger still recheck because an observation alone is not authority.
    Task<bool> HasRetainedImapDestinationScanIntentAsync(
        string accountId,
        CancellationToken cancellationToken);

    // The caller must first verify the exact configuration generation and
    // explicit user decision under this retained account writer. The store
    // binds the supplied generation but cannot read encrypted UI configuration.
    Task<ImapMoveSeparationResult> SeparatePendingImapMoveAsync(
        ProviderAccountWriterLease owner,
        ImapMoveSeparationRequest request,
        CancellationToken cancellationToken);
}
