namespace Tapal.Core.Contracts;

/// <summary>Full source tuple data only, never an Apply/Undo admission request.</summary>
public sealed record RuleOriginalArchivedIdentity(string ExecutionId, string ProfileFingerprint,
    string RequestFingerprint, string DocumentGeneration, string DocumentFingerprint,
    string? AccountId, string? AccountIncarnationId, string RosterSha256, string DatabaseEpoch,
    long MinimumJournalHeadRevision, int CompletePreviewGroupCount, int RosterFormatVersion);

/// <summary>
/// Source native marker observation and actual source SQL observation are
/// distinct. Null SourceNativeStage means SQL data, not a fabricated native
/// phase. SourceMissing is point-at-export absence, never no-call or retry.
/// Canonical payloads are immutable private historical data; not target rows.
/// </summary>
public sealed record RuleOriginalInertArchivedObservation(RuleOriginalArchivedIdentity Original,
    RuleOriginalExecutionObservationDisposition Disposition, long ObservedJournalHead,
    int? CompleteSourceSqlRowCount, RuleContinuityAnchorStage? SourceNativeStage,
    long? SourceNativeRecordedAtUnixMilliseconds, string? HeldReason,
    string? ObservedRosterSha256, string? ObservedReceiptSha256,
    int? ObservedGroupCount, int? ObservedActionCount, int? ObservedRosterFormatVersion,
    RuleOriginalPreviewCaptureDisposition? ObservedCapturedDisposition,
    bool? SourceSqlUndoMovesObserved,
    IReadOnlyList<byte>? CanonicalRoster, IReadOnlyList<byte>? CanonicalReceipt);

/// <summary>
/// Authenticated inert archive physically read under a target marker receipt.
/// This says nothing about the source's current SQL/native state, target SQL,
/// provider delivery, fresh enrollment, replay, adoption or current Undo.
/// SourceWholeMarkerSha256 and SourceActiveMarkerSha256 are distinct for a
/// source that already carried archives. Unobserved/Unavailable contain no
/// invented absent/pending/known SQL rows.
/// </summary>
public sealed record RuleOriginalInertArchivedHistory(RuleContinuityProfileBinding SourceBinding,
    string SourceAuthorityGeneration, string SourceMarkerKeyBindingSha256,
    long SourceSequence, long SourceNativeJournalHeadFloor, RuleContinuityAnchorStage SourceNativeStage,
    bool SourcePublicationPending, string? SourceCurrentOriginalId, string SourceWholeMarkerSha256,
    string SourceActiveMarkerSha256, string ArchiveSha256, IReadOnlyList<string> InheritedArchiveSha256s,
    long ExportedAtUnixMilliseconds, bool CompleteSourceSqlReadAtExport, bool SourceSqlReadUnavailable,
    bool IncompleteSourceSqlReadAtExport,
    long? SourceSqlJournalHead, int? SourceSqlRowCount,
    RuleOriginalExecutionObservationDisposition? UnavailableSourceDisposition,
    IReadOnlyList<RuleOriginalInertArchivedObservation> SourceNativeOriginals,
    IReadOnlyList<RuleOriginalInertArchivedObservation> SourceSqlOriginals);
