using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>Inert source data. An incomplete read preserves only exact completed snapshots, never complete coverage or authority.</summary>
public enum RuleArchiveSourceSqlReadState
{ Unobserved = 0, Unavailable = 1, CompleteReadAtExport = 2, IncompleteReadAtExport = 3 }

/// <summary>
/// Exact distinct source SQL observation. Native marker phase is retained in
/// the separate source marker, not inferred from this row or its absence.
/// Constructors and decoders freeze data only; no Apply/Undo request is issued.
/// </summary>
public sealed class RuleContinuityArchivedSqlOriginal
{
    internal RuleContinuityArchivedSqlOriginal(RuleContinuityMarkerRequest request,
        RuleOriginalExecutionObservation observation)
    { Request = request; Observation = observation; }
    public RuleContinuityMarkerRequest Request { get; }
    public RuleOriginalExecutionObservation Observation { get; }
}

/// <summary>
/// One exact historical source marker and its separately labelled SQL read
/// observations. An incomplete SQL read never claims complete coverage.
/// SourceWholeMarkerSha256 names the
/// exported full source frame; SourceActiveMarker contains only its exact
/// legacy active slice. Inherited cohorts are flattened and referenced by
/// immutable hash, in their original order. Neither source binding nor parse
/// success adopts these facts into target active originals.
/// </summary>
public sealed class RuleContinuityArchivedHistoryCohort
{
    internal RuleContinuityArchivedHistoryCohort(RuleContinuityWholeMarker sourceActive,
        string sourceWholeMarkerSha256, string[] inherited, long exportedAt,
        RuleArchiveSourceSqlReadState sqlRead, long? sqlHead, int? sqlCount,
        RuleOriginalExecutionObservationDisposition? unavailableDisposition,
        RuleContinuityArchivedSqlOriginal[] sqlOriginals, byte[] canonical)
    {
        SourceActiveMarker = sourceActive; SourceWholeMarkerSha256 = sourceWholeMarkerSha256;
        InheritedCohortSha256s = Array.AsReadOnly(inherited); ExportedAtUnixMilliseconds = exportedAt;
        SourceSqlReadState = sqlRead; SourceSqlJournalHead = sqlHead; SourceSqlRowCount = sqlCount;
        UnavailableSourceDisposition = unavailableDisposition;
        SourceSqlOriginals = Array.AsReadOnly(sqlOriginals); Bytes = canonical;
        Sha256 = RuleContinuityWholeMarkerCodec.Hash(canonical);
    }
    public RuleContinuityProfileBinding SourceBinding => SourceActiveMarker.Header.Binding;
    public RuleContinuityWholeMarker SourceActiveMarker { get; }
    public string SourceWholeMarkerSha256 { get; }
    public IReadOnlyList<string> InheritedCohortSha256s { get; }
    public long ExportedAtUnixMilliseconds { get; }
    public RuleArchiveSourceSqlReadState SourceSqlReadState { get; }
    public long? SourceSqlJournalHead { get; }
    public int? SourceSqlRowCount { get; }
    public RuleOriginalExecutionObservationDisposition? UnavailableSourceDisposition { get; }
    public IReadOnlyList<RuleContinuityArchivedSqlOriginal> SourceSqlOriginals { get; }
    public string Sha256 { get; }
    public int CanonicalByteCount => Bytes.Length;
    internal byte[] Bytes { get; }
}
