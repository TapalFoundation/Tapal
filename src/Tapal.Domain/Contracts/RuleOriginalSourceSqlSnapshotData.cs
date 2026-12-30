namespace Tapal.Core.Contracts;

/// <summary>Closed source data only; none of these states acknowledges physical reading or grants authority.</summary>
public enum RuleOriginalSourceSqlReadState { Unobserved = 0, Unavailable = 1, Complete = 2, Incomplete = 3 }
public enum RuleOriginalSourceSqlFault { Ownership = 0, MissingKey = 1, Read = 2, Schema = 3, Corrupt = 4, Capacity = 5, Cancelled = 6 }
public enum RuleOriginalSourceMinimumHeadKnowledge { NotStoredInFormat = 0, CanonicalUndoSourceOriginal = 1 }

/// <summary>
/// Exact physical column data, including timestamps and Undo journal revisions.
/// Format3 has no action_count or request_fingerprint column: those values stay
/// null rather than being inferred from a move count or a request object.
/// Public construction is data only. Capture validates and freezes every byte.
/// </summary>
public sealed record RuleOriginalSourceSqlRow(
    int RosterFormatVersion, string ExecutionId, string DatabaseEpoch,
    string ProfileFingerprint, string? StoredRequestFingerprint,
    string RosterSha256, IReadOnlyList<byte> RosterBytes,
    int GroupCount, int? StoredActionCount, string State,
    string? ReceiptSha256, IReadOnlyList<byte>? ReceiptBytes,
    string CreatedAtUtcText, string? TerminalAtUtcText,
    RuleOriginalPreviewCaptureDisposition? CapturedDisposition,
    string? SourceExecutionId, string? PriorHeldUndoId,
    long? ReservationRevision, long? TerminalRevision, string? StoredHeldReason);

/// <summary>
/// Strict immutable source SQL facts. An unknown format1/2 original minimum
/// remains null. The snapshot head is not an original request floor or terminal
/// revision. SQL and marker/native observations remain separate historical data.
/// This type is neither an execution request nor a continuity/readback receipt.
/// </summary>
public sealed class RuleOriginalSourceSqlOriginal
{
    internal RuleOriginalSourceSqlOriginal(RuleOriginalSourceSqlRow row,
        string documentGeneration, string documentFingerprint, string? accountId,
        string? accountIncarnation, long? originalMinimum,
        RuleOriginalExecutionObservationDisposition disposition, string? canonicalWholeReason,
        RuleOriginalEncodedRoster? roster, IReadOnlyList<RuleOriginalApplyGroupReceipt> groups,
        RuleOriginalEncodedUndo? undo)
    {
        Row = row; DocumentGeneration = documentGeneration; DocumentFingerprint = documentFingerprint;
        AccountId = accountId; AccountIncarnationId = accountIncarnation; OriginalMinimumJournalHeadRevision = originalMinimum;
        Disposition = disposition; CanonicalWholeReason = canonicalWholeReason;
        OriginalMinimumHeadKnowledge = originalMinimum is null ? RuleOriginalSourceMinimumHeadKnowledge.NotStoredInFormat
            : RuleOriginalSourceMinimumHeadKnowledge.CanonicalUndoSourceOriginal;
        Roster = roster; AcknowledgedGroups = groups; Undo = undo;
    }
    public RuleOriginalSourceSqlRow Row { get; }
    public string DocumentGeneration { get; }
    public string DocumentFingerprint { get; }
    public string? AccountId { get; }
    public string? AccountIncarnationId { get; }
    public long? OriginalMinimumJournalHeadRevision { get; }
    public RuleOriginalSourceMinimumHeadKnowledge OriginalMinimumHeadKnowledge { get; }
    public RuleOriginalExecutionObservationDisposition Disposition { get; }
    public string? CanonicalWholeReason { get; }
    // An Undo SHA is a canonical derived identity, not a stored request header.
    public string CanonicalIdentityFingerprint => Row.StoredRequestFingerprint ?? Row.RosterSha256;
    internal RuleOriginalEncodedRoster? Roster { get; }
    internal IReadOnlyList<RuleOriginalApplyGroupReceipt> AcknowledgedGroups { get; }
    internal RuleOriginalEncodedUndo? Undo { get; }
}

/// <summary>
/// Finite frozen SQL source data. Complete means the data claims whole coverage;
/// only a separately retained actual Data producer can certify physical origin.
/// Neither parse success nor this record supplies native, restore, fresh, replay
/// or Undo permission. Unavailable never contains invented empty SQL facts.
/// </summary>
public sealed class RuleOriginalSourceSqlSnapshot
{
    internal RuleOriginalSourceSqlSnapshot(RuleOriginalSourceSqlReadState state,
        int? maximumFormat, string? catalogSha, string? epoch, long? head, int? count,
        RuleOriginalSourceSqlFault? fault, RuleOriginalSourceSqlOriginal[] rows)
    { ReadState = state; MaximumObservedRosterFormat = maximumFormat; ObservedCatalogSha256 = catalogSha;
      ObservedDatabaseEpoch = epoch; ObservedJournalHeadRevision = head; CompleteObservedRowCount = count;
      Fault = fault; Originals = Array.AsReadOnly(rows); }
    // Explicit source shape context; null preserves every old TRSS1/2 wire.
    public int? SourceCatalogVersion { get; internal init; }
    public RuleOriginalSourceSqlReadState ReadState { get; }
    public int? MaximumObservedRosterFormat { get; }
    public string? ObservedCatalogSha256 { get; }
    public string? ObservedDatabaseEpoch { get; }
    public long? ObservedJournalHeadRevision { get; }
    public int? CompleteObservedRowCount { get; }
    public RuleOriginalSourceSqlFault? Fault { get; }
    public IReadOnlyList<RuleOriginalSourceSqlOriginal> Originals { get; }
}
