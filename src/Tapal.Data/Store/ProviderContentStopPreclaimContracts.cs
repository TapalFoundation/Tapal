namespace Tapal.Data.Store;

/// <summary>
/// A complete explicit Stop review for one proven account incarnation. The
/// caller supplies a new operation ID so an ambiguous commit can be looked up
/// after reopen. This request is not authority to stop a worker.
/// </summary>
public sealed record ProviderContentStopRosterRequest(
    Guid OperationId, string AccountId, string AccountIncarnationId,
    IReadOnlyList<ProviderContentFetchTicket> Tickets);

/// <summary>One exact ticket slot in a previously committed Stop roster.</summary>
public sealed record ProviderContentStopClaimRequest(
    Guid OperationId, string AccountId, string AccountIncarnationId,
    int Ordinal, ProviderContentFetchTicket Ticket);

public enum ProviderContentStopClaimState
{
    Missing, NotAttempted, Unconfirmed, Acknowledged
}

/// <summary>
/// A read-only journal observation. Missing is not proof that an attempted
/// effect did not commit. Unconfirmed is not permission to retry. No state here
/// grants an effect call; the later journal-aware effect route must validate a
/// committed preclaim again in its own transaction.
/// </summary>
public sealed record ProviderContentStopClaimObservation(ProviderContentStopClaimState State);

/// <summary>
/// Dormant D2b journal prerequisite. Prepare commits the whole exact roster
/// with all tickets NotAttempted. CommitPreclaim commits one Unconfirmed ticket
/// in a separate transaction before any effect. Only a normally returned
/// preclaim grants a single-use, store-bound effect capability. Neither method
/// invokes an effect or retries after an ambiguous commit. Observe is for
/// reconciliation and cannot grant effect authority.
/// </summary>
public interface IProviderContentStopPreclaimStore
{
    Task PrepareProviderContentStopRosterAsync(
        ProviderContentStopRosterRequest request, CancellationToken cancellationToken);
    Task<ProviderContentStopEffectCapability> CommitProviderContentStopPreclaimAsync(
        ProviderContentStopClaimRequest request, CancellationToken cancellationToken);
    Task<ProviderContentStopClaimObservation> ObserveProviderContentStopClaimAsync(
        ProviderContentStopClaimRequest request, CancellationToken cancellationToken);
}

public enum ProviderContentStopRetentionOutcomeKind
{
    Retired = 0,
    NothingEligible = 1,
    HeldAccountRemovalPending = 2,
    HeldCompactCapacityFull = 3,
    HeldSchemaUnavailable = 4
}

public sealed record ProviderContentStopCapacitySnapshot(
    long LiveAccountIncarnationOperations,
    long LiveAccountIncarnationTickets,
    long LiveGlobalTickets,
    long RetiredAccountIncarnationOperations,
    long RetiredAccountIncarnationTickets,
    long RetiredGlobalOperations,
    long RetiredGlobalTokens,
    long RemovalTombstones,
    int MaxLivePerIncarnationTickets = 4096,
    int MaxLiveGlobalTickets = 65536,
    int MaxRetiredPerIncarnationTickets = 4096,
    int MaxRetiredGlobalOperations = 16384,
    int MaxRetiredGlobalTokens = 65536,
    int MaxRemovalTombstones = 65536)
{
    public bool CanAdmitLiveRoster(int ticketCount) =>
        ticketCount is >= 1 and <= 512 &&
        LiveAccountIncarnationTickets + ticketCount <= MaxLivePerIncarnationTickets &&
        LiveGlobalTickets + ticketCount <= MaxLiveGlobalTickets;

    public bool CanRetireCompactOperation(int ticketCount) =>
        ticketCount is >= 1 and <= 512 &&
        RetiredAccountIncarnationTickets + ticketCount <= MaxRetiredPerIncarnationTickets &&
        RetiredGlobalOperations + 1 <= MaxRetiredGlobalOperations &&
        RetiredGlobalTokens + ticketCount <= MaxRetiredGlobalTokens;
}

public sealed record ProviderContentStopRetentionResult(
    ProviderContentStopRetentionOutcomeKind Outcome,
    DateTimeOffset CapturedUtcNow,
    DateTimeOffset CutoffUtc,
    int RetiredOperationCount,
    int RetiredTicketCount,
    int SkippedUnderAgeOrIncompleteCount,
    int SkippedMalformedOrFutureCount,
    ProviderContentStopCapacitySnapshot CapacityAfter,
    string? HoldReason = null);

public enum ProviderContentStopRollbackDisposition
{
    VerifiedCurrent = 0,
    BootstrapEmptyHistory = 1,
    HeldBackupRollbackSuspected = 2,
    HeldExternalHeadUnreconciled = 3,
    HeldInvalidExternalHead = 4
}

public sealed record ProviderContentStopHistoryHeadSnapshot(
    long MonotonicGeneration,
    long LiveOperationCount,
    long RetiredOperationCount,
    long RemovalTombstoneCount,
    string CanonicalHeadDigest,
    DateTimeOffset RecordedAtUtc);

public sealed record ProviderContentStopRollbackFenceVerdict(
    ProviderContentStopRollbackDisposition Disposition,
    ProviderContentStopHistoryHeadSnapshot ObservedHead,
    ProviderContentStopHistoryHeadSnapshot? TrustedHead,
    string? HoldReason)
{
    public bool AllowsStopAdmission =>
        Disposition is ProviderContentStopRollbackDisposition.VerifiedCurrent
            or ProviderContentStopRollbackDisposition.BootstrapEmptyHistory;
}

/// <summary>
/// External trusted Stop-history generation/digest store used to detect valid older
/// SQLCipher backup rollbacks lacking newer Stop markers or tombstones (<c>L1182</c>).
/// </summary>
public interface IProviderContentStopHistoryHeadStore
{
    Task<ProviderContentStopHistoryHeadSnapshot?> ReadTrustedHeadAsync(CancellationToken cancellationToken);
    Task WriteTrustedHeadAsync(ProviderContentStopHistoryHeadSnapshot head, CancellationToken cancellationToken);
}

public sealed record ProviderContentStopPreclaimAdmissionResult(
    bool Admitted,
    string? HoldCode,
    ProviderContentStopRetentionResult? RetentionResult,
    ProviderContentStopRollbackFenceVerdict? RollbackVerdict,
    ProviderContentStopCapacitySnapshot? CapacityAfter);
