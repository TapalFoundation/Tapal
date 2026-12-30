namespace Tapal.Data.Store;

public enum ProviderContentUnresolvedSnapshotKind { Complete, LimitExceeded }

/// <summary>
/// All Planned publication records for one exact account at one database snapshot,
/// or LimitExceeded with an empty list. Includes stale/cancelled fetch tickets and
/// records whose account/message no longer exists. This is retained history, not
/// proof that a worker stopped, that files are usable, or authority to retry,
/// cancel, adopt or delete anything. ObservedAtUtc is a local observation time.
/// </summary>
public sealed record ProviderContentUnresolvedSnapshot(
    ProviderContentUnresolvedSnapshotKind Kind,
    string AccountId,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<ProviderContentPublicationRecord> Publications);

/// <summary>
/// Bounded read-only prerequisite for provider sync recovery. Malformed or
/// unsupported history fails explicitly. Complete results contain at most 256
/// immutable publication records; overflow never exposes an actionable prefix.
/// </summary>
public interface IProviderContentPublicationRecoveryStore
{
    Task<ProviderContentUnresolvedSnapshot> ReadUnresolvedProviderContentPublicationsAsync(
        string accountId, CancellationToken cancellationToken);
}

public enum ProviderContentAbandonmentKind
{
    Unknown, TicketMismatch, AlreadyCommitted, AlreadyHeld,
    PublicationCancelled, FetchCancelled, AlreadyInactive
}

/// <summary>
/// Exact scoped observations after an explicit request to stop one attempt.
/// New changes are acknowledged only after commit. Existing publication history
/// does not prove current message selection, file availability or worker death.
/// Unknown also means outside the requested account; it exposes no foreign data.
/// </summary>
public sealed record ProviderContentAbandonmentResult(
    ProviderContentAbandonmentKind Kind,
    ProviderContentFetchObservation Fetch,
    ProviderContentPublicationObservation Publication,
    bool TicketCancellationChanged = false);

public interface IProviderContentAbandonmentStore
{
    /// <summary>
    /// Explicitly stops the selected exact immutable fetch attempt; never selects
    /// work automatically from age or listing. Planned publication becomes Held
    /// (Cancelled), atomically with ticket cancellation. Committed/other Held
    /// history, current message content and all files remain untouched. An active
    /// publisher may finish before this command acquires exclusion, in which case
    /// its commitment is reported rather than undone. Exceptions are uncertain
    /// until exact-token readback; no new fetch authority is granted.
    /// </summary>
    Task<ProviderContentAbandonmentResult> AbandonProviderContentAttemptAsync(
        string accountId, ProviderContentFetchTicket expected, CancellationToken cancellationToken);
}
