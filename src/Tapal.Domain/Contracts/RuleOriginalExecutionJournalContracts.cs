namespace Tapal.Core.Contracts;

// These IDs and hashes identify an earlier original request for observation.
// They are never write authority and must never be regenerated to retry an
// unresolved Apply. A continuity witness must be retained outside a restored
// database before an observed row can be treated as the same original history.
public sealed record RuleOriginalExecutionObservationRequest(
    string ExecutionId,
    string ProfileFingerprint,
    string RequestFingerprint,
    string ExpectedRosterSha256,
    string ExpectedDatabaseEpoch,
    long MinimumJournalHeadRevision);

public enum RuleOriginalExecutionObservationDisposition
{
    Unsupported,
    ContinuityHeld,
    OriginalMissingHeld,
    OriginalPending,
    OriginalHeld,
    OriginalAcknowledgedLocal,
    ForeignOriginal,
    CorruptOriginal,
    OriginalCapturedNoEffect,
    OriginalMovesUndoHeld,
    OriginalMovesUndoAcknowledgedLocal
}

/// <summary>
/// Bounded, read-only source observation. AcknowledgedLocal confirms only an
/// original terminal row in the currently opened private database; it does not
/// prove provider delivery, current Undo viability, or independent profile and
/// backup continuity. Roster/receipt bytes are bounded private opaque values;
/// this reader verifies their stored digests but cannot validate a future
/// producer's whole-roster format or grant effect admission.
/// </summary>
public sealed record RuleOriginalExecutionObservation(
    RuleOriginalExecutionObservationDisposition Disposition,
    string? DatabaseEpoch,
    long? JournalHeadRevision,
    string? RosterSha256,
    string? ReceiptSha256,
    int? GroupCount,
    int? ActionCount,
    IReadOnlyList<byte>? RosterBytes,
    IReadOnlyList<byte>? ReceiptBytes)
{
    /// <summary>
    /// Actual complete count from the same retained SQL snapshot as this row,
    /// when explicitly supplied by the retained reader. Null is unknown. The
    /// existing public observer leaves this absent. Count alone grants no
    /// continuity, fresh creation, no-call, replay or effect permission.
    /// </summary>
    public int? CompleteJournalRowCount { get; init; }
    // Null remains the older public observer convention. Positive capture-only
    // observations explicitly carry 2; no parsed number establishes authority.
    public int? RosterFormatVersion { get; init; }
    public RuleOriginalPreviewCaptureDisposition? CapturedDisposition { get; init; }
    public RuleOriginalEncodedUndo? OriginalUndo { get; init; }
    public IReadOnlyList<RuleOriginalUndoMoveReceipt>? OriginalUndoMoves { get; init; }
    public string? OriginalUndoHeldReason { get; init; }
}


/// <summary>
/// A caller-supplied private profile fingerprint used only to compare existing
/// original rows. This value is not an issuer token or independent restore proof.
/// </summary>
public sealed record RuleOriginalJournalIdentityObservationRequest(
    string ExpectedProfileFingerprint);

public enum RuleOriginalJournalIdentityDisposition
{
    Unsupported,
    InvalidProfileBindingHeld,
    UnestablishedHeld,
    MissingDatabaseOrLeaseHeld,
    MissingSidecarHeld,
    MissingJournalHeld,
    ForeignProfileHeld,
    CorruptJournalHeld,
    AccessHeld,
    Observed
}

public enum RuleOriginalJournalProfileBinding
{
    None,
    NoOriginalRows,
    MatchingOriginalRows
}

/// <summary>
/// Finite point-in-time data from one already established local database.
/// Observed and MatchingOriginalRows do not enroll a profile, prove an initial
/// trusted epoch/head, independent rollback continuity, absence of an effect,
/// physical durability, or authority to invoke or retry Rules Apply. Missing
/// WAL/SHM state conservatively holds; static source alone cannot prove SQLite
/// creates no sidecar bytes on every supported platform.
/// </summary>
public sealed record RuleOriginalJournalIdentityObservation(
    RuleOriginalJournalIdentityDisposition Disposition,
    string? DatabaseEpoch,
    long? JournalHeadRevision,
    RuleOriginalJournalProfileBinding ProfileBinding,
    string? FaultType = null);
