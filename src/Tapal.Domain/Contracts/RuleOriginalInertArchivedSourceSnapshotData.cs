namespace Tapal.Core.Contracts;

/// <summary>Closed source data only. Null SQL minimums are genuinely not stored in formats1/2.</summary>
public sealed record RuleOriginalInertArchivedSourceMarkerIdentity(
    RuleContinuityProfileBinding ActualBinding, string AuthorityGeneration,
    string MarkerKeyBindingSha256, long NativeSequence, long JournalHeadFloor,
    RuleContinuityAnchorStage Stage, bool PublicationPending, string? CurrentOriginalId,
    string WholeMarkerSha256, int WholeMarkerFramingVersion);

/// <summary>Independent physically observed domains, never a live key/native/file receipt.</summary>
public sealed record RuleOriginalInertArchivedSourceContinuity(
    RuleOriginalSourceDomainReadState KeyReadState, RuleContinuityAuthorityHeldReason? KeyHeldReason,
    string? MarkerKeyBindingSha256, RuleOriginalSourceDomainReadState MarkerFileReadState,
    string? MarkerEnvelopeSha256, int MarkerEnvelopeByteCount,
    RuleOriginalSourceDomainReadState MarkerAuthenticationState,
    RuleOriginalInertArchivedSourceMarkerIdentity? AuthenticatedMarker,
    IReadOnlyList<RuleOriginalInertArchivedObservation> NativeOriginals,
    RuleOriginalSourceDomainReadState AnchorReadState, RuleContinuityAuthorityHeldReason? AnchorHeldReason,
    RuleContinuityAnchorData? Anchor, string? AnchorCanonicalSha256,
    RuleOriginalSourceInspectionFault FirstFault,
    bool PhysicalRetirementAttempted, bool PhysicalRetirementFailed);

/// <summary>
/// Separate inert archive view. ExpectedBinding is configured namespace data,
/// not SQL/native identity, source ownership, restore admission or currentness.
/// Exact TRSS0001 remains the complete SQL record, including physical nulls,
/// unknown minima, held reasons and incomplete/unavailable read distinctions.
/// Imported source entries never enter target active original reconciliation.
/// </summary>
public sealed record RuleOriginalInertArchivedSourceSnapshot(
    RuleContinuityProfileBinding ExpectedBinding, long ExportedAtUnixMilliseconds,
    string CohortSha256, string SqlCanonicalSha256, int SqlCanonicalByteCount,
    RuleOriginalSourceSqlSnapshot Sql,
    RuleOriginalSourceSnapshotFault FirstFault,
    bool PhysicalRetirementAttempted, bool PhysicalRetirementFailed,
    RuleOriginalInertArchivedSourceContinuity? Continuity,
    IReadOnlyList<string> InheritedCohortSha256s);
