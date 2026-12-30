using Tapal.Core.Domain;

namespace Tapal.Data.Store;

/// <summary>Explicit protocol route; Imap never means the POP import path.</summary>
public enum ProviderContentFetchRoute { Gmail, Graph, Imap, Pop3 }

public sealed record ProviderContentFetchRequest(
    string AccountId,
    string MessageIdHint,
    string FolderId,
    ProviderContentFetchRoute Route,
    string ProviderMessageId,
    RemoteMessageLocation? ImapLocation = null);

/// <summary>
/// Durable observation captured before a new network fetch. Caller-supplied
/// fields grant no write authority; a future publisher must reread the token.
/// </summary>
public sealed record ProviderContentFetchTicket(
    string Token,
    string AccountId,
    string MessageId,
    string FolderId,
    ProviderContentFetchRoute Route,
    string ProviderMessageId,
    RemoteMessageLocation? ImapLocation,
    DateTimeOffset CreatedAtUtc,
    // NULL is historical/unverified, including a new ticket for a legacy
    // account whose own incarnation was never established. This public value
    // is an observation, not an authorization to mutate retained history.
    string? AccountIncarnationId = null);

public enum ProviderContentFetchAdmissionKind
{
    Ready, MissingTarget, ScopeMismatch, LocationUncertain, PendingLocalOperation, ResourceLimit
}

public sealed record ProviderContentFetchAdmission(
    ProviderContentFetchAdmissionKind Kind, ProviderContentFetchTicket? Ticket = null);

public enum ProviderContentFetchObservationKind { Unknown, Current, Stale, Cancelled }

public sealed record ProviderContentFetchObservation(
    ProviderContentFetchObservationKind Kind, ProviderContentFetchTicket? Ticket = null);

public enum ProviderContentFetchCurrentSnapshotKind { Complete, LimitExceeded }

/// <summary>
/// Complete current-ticket observations for one account at a single database
/// snapshot, or LimitExceeded with no prefix. This is not a list of historical
/// or planned publications, a dead-worker determination, or cancellation authority.
/// Tickets may change immediately after the snapshot. No pagination is needed:
/// the store admits at most 256 current tickets across all accounts.
/// </summary>
public sealed record ProviderContentFetchCurrentSnapshot(
    ProviderContentFetchCurrentSnapshotKind Kind,
    string AccountId,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<ProviderContentFetchObservation> Tickets);

/// <summary>
/// Unselected prerequisite for atomic provider publication. Begin is only for a
/// NEW fetch started after admission; it never authorizes already-fetched bytes.
/// Read and Cancel cannot renew a stale ticket. No content publication is exposed.
/// </summary>
public interface IProviderContentFetchStore
{
    Task<ProviderContentFetchAdmission> BeginProviderContentFetchAsync(
        ProviderContentFetchRequest request, CancellationToken cancellationToken);
    Task<ProviderContentFetchObservation> ReadProviderContentFetchAsync(
        string token, CancellationToken cancellationToken);
    Task<ProviderContentFetchObservation> CancelProviderContentFetchAsync(
        string token, CancellationToken cancellationToken);
    Task<ProviderContentFetchCurrentSnapshot> ListCurrentProviderContentFetchesAsync(
        string accountId, CancellationToken cancellationToken);
    /// <summary>
    /// Explicit cancellation of one exact token within the named account.
    /// Unknown also means the token does not belong to that scope. Listing and
    /// age alone never justify cancelling a worker; there is no blanket cancel.
    /// </summary>
    Task<ProviderContentFetchObservation> CancelProviderContentFetchAsync(
        string accountId, string token, CancellationToken cancellationToken);
}
