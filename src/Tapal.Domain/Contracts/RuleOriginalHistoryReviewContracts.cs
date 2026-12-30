namespace Tapal.Core.Contracts;

// Stable historical identity only. No new original, effect, retry or Undo request.
public sealed record RuleOriginalHistoryReviewRequest(string ExecutionId, string RequestFingerprint,
    string RosterSha256, int RosterFormatVersion, string ExpectedDatabaseEpoch, long MinimumJournalHeadRevision);

public sealed record RuleOriginalHistoryReviewContext(string DatabaseEpoch, long ObservedJournalHeadRevision,
    int CompleteJournalRowCount, IRetainedRuleOriginalContinuityJournalReader JournalReader);

/// <summary>Complete original historical data. Parsed/local facts never issue a live authority.</summary>
public sealed record RuleOriginalHistoryEntry(string ExecutionId, string ProfileFingerprint,
    string RequestFingerprint, string RosterSha256, int RosterFormatVersion, string DatabaseEpoch,
    RuleOriginalExecutionObservationDisposition Disposition, RuleOriginalHistoricalFacts? EffectFacts,
    RuleOriginalEncodedPreviewCapture? PreviewCapture, string? HeldReason)
{
    public RuleOriginalEncodedUndo? OriginalUndo { get; init; }
    public IReadOnlyList<RuleOriginalUndoMoveReceipt>? OriginalUndoMoves { get; init; }
    public long? MinimumOriginalJournalHeadRevision { get; init; }
    public long? OriginalOutcomeJournalHeadRevision { get; init; }
    public long? RecordedAtUnixMilliseconds { get; init; }
    public RuleContinuityAnchorStage? ContinuityStageAtRead { get; init; }
}

/// <summary>
/// Closed read observations. ContinuityVerified means the complete existing
/// native/key/authenticated marker and every actual SQL original matched during
/// the retained read. Local facts remain useful when that read is held, and are
/// explicitly unverified. Neither form proves current authority or provider delivery.
/// No prefix is called complete; unavailable/oversize history stays held.
/// </summary>
public sealed record RuleOriginalHistoryListing(string DatabaseEpoch, long ObservedJournalHeadRevision,
    IReadOnlyList<RuleOriginalHistoryEntry> Originals, bool CompleteLocalListing,
    bool ContinuityVerified, long? NativeSequence, string? WholeMarkerSha256, string? ContinuityHeldReason)
{
    // Separate inert source observations physically bound by the target marker
    // at this read. They are never included in Originals/active SQL counts and
    // neither ContinuityVerified nor these data fields verify current source
    // SQL, release a restore hold or grant replay/adoption/Undo/effect rights.
    public IReadOnlyList<RuleOriginalInertArchivedHistory> ArchivedSourceHistory { get; init; } =
        Array.Empty<RuleOriginalInertArchivedHistory>();

    // Independent physically observed SQL/native source snapshots remain inert.
    public IReadOnlyList<RuleOriginalInertArchivedSourceSnapshot> ArchivedSourceSnapshots { get; init; } =
        Array.Empty<RuleOriginalInertArchivedSourceSnapshot>();

    // Retained for first-error propagation, never presented as private debug text.
    public Exception? Failure { get; init; }
}

public sealed class RuleOriginalHistoryReadKnownException(RuleOriginalHistoryListing actualKnown, Exception firstFailure)
    : Exception("Original history was read; later retirement requires review.", firstFailure)
{
    public RuleOriginalHistoryListing Result { get; } = actualKnown;
}

public interface IRuleOriginalHistoryReviewIssuer : IRuleOriginalPreviewCaptureContinuityIssuer
{
    bool OwnsReviewLease(RuleOriginalHistoryReviewLease lease);
    Task<RuleOriginalHistoryReviewLease> AcquireHistoryReviewAsync(
        RuleOriginalHistoryReviewContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Trusted configured retained read lease, acquired after the real Data lifecycle.
/// No prospective ID, capacity admission, native/file write or Prepared/MayStart
/// API exists. Close joins admitted reads before marker/native retirement.
/// </summary>
public abstract class RuleOriginalHistoryReviewLease(IRuleOriginalHistoryReviewIssuer issuer,
    RuleOriginalHistoryReviewContext context) : IAsyncDisposable
{
    public IRuleOriginalHistoryReviewIssuer Issuer { get; } = issuer;
    public RuleOriginalHistoryReviewContext Context { get; } = context;
    public abstract bool IsCurrentlyOwned { get; }
    public abstract Task<RuleOriginalHistoryListing> ReadKnownHistoryAsync(CancellationToken cancellationToken);
    /// <summary>
    /// Fresh unchanged-history read inside the same retained owner. The exact
    /// prior listing must be this lease's last actual read. Data supplies the
    /// post-DDL identity/head/count from its same existing connection after its
    /// writer and transaction retire, with the same retained JournalReader.
    /// Parsed context alone grants no authority. Unsupported issuers hold.
    /// </summary>
    public virtual Task<RuleOriginalHistoryListing> ReadFreshUnchangedHistoryAsync(
        RuleOriginalHistoryListing exactPrior, RuleOriginalHistoryReviewContext actualPostSqlSnapshot,
        CancellationToken cancellationToken) => throw new InvalidOperationException(
            "Same-owner fresh original history read is unavailable.");
    public abstract ValueTask DisposeAsync();
}
