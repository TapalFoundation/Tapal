using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>Finite TRAC0002 closed data; no current/effect/native/restore issuer interface.</summary>
public sealed class RuleContinuityArchivedSourceSnapshotCohort
{
    internal RuleContinuityArchivedSourceSnapshotCohort(RuleContinuityProfileBinding binding,
        long exportedAt, byte[] sql, RuleOriginalSourceSqlSnapshot snapshot,
        RuleOriginalSourceSnapshotFault fault, bool retirementAttempted, bool retirementFailed,
        RuleOriginalInertArchivedSourceContinuity? continuity, byte[]? encryptedMarker,
        byte[]? anchor, RuleContinuityWholeMarker? markerActive, string[] inherited,
        int markerFraming, byte[] canonical)
    {
        ExpectedBinding = binding; ExportedAtUnixMilliseconds = exportedAt; SqlBytes = sql;
        Sql = snapshot; FirstFault = fault; PhysicalRetirementAttempted = retirementAttempted;
        PhysicalRetirementFailed = retirementFailed; Continuity = continuity;
        EncryptedMarkerBytes = encryptedMarker; AnchorBytes = anchor; SourceActiveMarker = markerActive;
        InheritedCohortSha256s = Array.AsReadOnly(inherited); SourceMarkerFraming = markerFraming;
        Bytes = canonical; Sha256 = RuleContinuityWholeMarkerCodec.Hash(canonical);
    }
    public RuleContinuityProfileBinding ExpectedBinding { get; }
    public long ExportedAtUnixMilliseconds { get; }
    public RuleOriginalSourceSqlSnapshot Sql { get; }
    public RuleOriginalSourceSnapshotFault FirstFault { get; }
    public bool PhysicalRetirementAttempted { get; }
    public bool PhysicalRetirementFailed { get; }
    public RuleOriginalInertArchivedSourceContinuity? Continuity { get; }
    public IReadOnlyList<string> InheritedCohortSha256s { get; }
    public string Sha256 { get; }
    public int CanonicalByteCount => Bytes.Length;
    internal byte[] SqlBytes { get; }
    internal byte[]? EncryptedMarkerBytes { get; }
    internal byte[]? AnchorBytes { get; }
    // Actual canonical source marker facts remain separate from SQL rows/unknown minima.
    public RuleContinuityWholeMarker? SourceActiveMarker { get; }
    internal int SourceMarkerFraming { get; }
    internal byte[] Bytes { get; }
}

// Preserve one physical order across legacy and SQL-only entries. Filtered
// public views cannot be concatenated to reconstruct the original frame.
internal sealed class RuleContinuityArchiveEntry
{
    internal RuleContinuityArchiveEntry(RuleContinuityArchivedHistoryCohort legacy)
    { Legacy = legacy; Bytes = legacy.Bytes; Sha256 = legacy.Sha256; Inherited = legacy.InheritedCohortSha256s; }
    internal RuleContinuityArchiveEntry(RuleContinuityArchivedSourceSnapshotCohort sql)
    { SourceSnapshot = sql; Bytes = sql.Bytes; Sha256 = sql.Sha256; Inherited = sql.InheritedCohortSha256s; }
    internal RuleContinuityArchivedHistoryCohort? Legacy { get; }
    internal RuleContinuityArchivedSourceSnapshotCohort? SourceSnapshot { get; }
    internal byte[] Bytes { get; }
    internal string Sha256 { get; }
    internal IReadOnlyList<string> Inherited { get; }
}

/// <summary>Canonical flat TRAF0001 source data. Encoding/parsing is never producer-origin admission.</summary>
public sealed class RuleContinuitySourceArchiveSet
{
    internal RuleContinuitySourceArchiveSet(RuleContinuityArchiveEntry[] entries, byte[] bytes)
    { Entries = Array.AsReadOnly(entries); Bytes = bytes; Sha256 = RuleContinuityWholeMarkerCodec.Hash(bytes); }
    internal IReadOnlyList<RuleContinuityArchiveEntry> Entries { get; }
    internal byte[] Bytes { get; }
    public RuleContinuityArchivedSourceSnapshotCohort Source => Entries[^1].SourceSnapshot!;
    public int CohortCount => Entries.Count;
    public string Sha256 { get; }
    public int CanonicalByteCount => Bytes.Length;
}
