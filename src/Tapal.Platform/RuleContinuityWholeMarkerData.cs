using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>Complete original request header. Plans and protected skips are retained in the canonical roster, in supplied order.</summary>
public sealed record RuleContinuityMarkerRequest(
    string ExecutionId, string ProfileFingerprint, string RequestFingerprint,
    string DocumentGeneration, string DocumentFingerprint, string? AccountId,
    string? AccountIncarnationId, string RosterSha256, string DatabaseEpoch,
    long MinimumJournalHeadRevision, int CompletePreviewGroupCount)
{
    // Marker v1 has implicit roster1. A v2 frame carries this discriminator.
    public int RosterFormatVersion { get; init; } = 1;
}

/// <summary>
/// Historical private data only. Pending/held is never proof that no effect
/// happened. Exact local receipt facts do not prove provider delivery or Undo.
/// No decoded request is returned as an effect-capable Apply request.
/// </summary>
public sealed class RuleContinuityMarkerOriginal
{
    internal RuleContinuityMarkerOriginal(RuleContinuityMarkerRequest request,
        RuleContinuityAnchorStage stage, long recordedAtUnixMilliseconds,
        RuleOriginalExecutionObservationDisposition disposition, long observedHead,
        string? heldReason, byte[] roster, byte[]? receipt, RuleOriginalHistoricalFacts? facts,
        RuleOriginalEncodedPreviewCapture? capturedPreview = null, RuleOriginalEncodedUndo? originalUndo = null)
    {
        Request = request; Stage = stage; RecordedAtUnixMilliseconds = recordedAtUnixMilliseconds;
        Disposition = disposition; ObservedJournalHead = observedHead; HeldReason = heldReason;
        Roster = roster; Receipt = receipt; originalFacts = facts; CapturedPreview = capturedPreview; OriginalUndo = originalUndo;
    }
    public RuleContinuityMarkerRequest Request { get; }
    public RuleContinuityAnchorStage Stage { get; }
    public long RecordedAtUnixMilliseconds { get; }
    public RuleOriginalExecutionObservationDisposition Disposition { get; }
    public long ObservedJournalHead { get; }
    public string? HeldReason { get; }
    private readonly RuleOriginalHistoricalFacts? originalFacts;
    public RuleOriginalHistoricalFacts Facts => originalFacts ??
        throw new InvalidOperationException("Capture-only history has no v1 effect facts.");
    internal RuleOriginalEncodedPreviewCapture? CapturedPreview { get; }
    internal RuleOriginalEncodedUndo? OriginalUndo { get; }
    internal byte[] Roster { get; }
    internal byte[]? Receipt { get; }
}

public sealed record RuleContinuityMarkerHeader(
    RuleContinuityProfileBinding Binding, string AuthorityGeneration,
    string MarkerKeyBindingSha256, long Sequence, long JournalHeadFloor,
    RuleContinuityAnchorStage Stage, bool PublicationPending, string? CurrentOriginalId);

/// <summary>
/// Finite canonical whole history. Count 1024 is a maximum, not a promise that
/// 1024 maximum-size rosters fit the aggregate byte budget. No eviction, prefix
/// acceptance, private plaintext-byte accessor, or parsing-to-authority path.
/// </summary>
public sealed class RuleContinuityWholeMarker
{
    internal RuleContinuityWholeMarker(RuleContinuityMarkerHeader header,
        RuleContinuityMarkerOriginal[] originals, byte[] bytes, string sha256)
        : this(header, originals, bytes, sha256, Array.Empty<RuleContinuityArchivedHistoryCohort>()) { }
    internal RuleContinuityWholeMarker(RuleContinuityMarkerHeader header,
        RuleContinuityMarkerOriginal[] originals, byte[] bytes, string sha256,
        RuleContinuityArchivedHistoryCohort[] archivedCohorts)
    { Header = header; Originals = Array.AsReadOnly(originals); Bytes = bytes; Sha256 = sha256;
        ArchivedCohorts = Array.AsReadOnly(archivedCohorts);
        ArchiveEntries = Array.AsReadOnly(archivedCohorts.Select(x => new RuleContinuityArchiveEntry(x)).ToArray());
        SourceSqlCohorts = Array.Empty<RuleContinuityArchivedSourceSnapshotCohort>();
        FramingVersion = archivedCohorts.Length == 0 ? 0 : 4; }
    internal RuleContinuityWholeMarker(RuleContinuityMarkerHeader header, RuleContinuityMarkerOriginal[] originals,
        byte[] bytes, string sha256, RuleContinuityArchiveEntry[] entries, int framing)
    { Header = header; Originals = Array.AsReadOnly(originals); Bytes = bytes; Sha256 = sha256;
        ArchiveEntries = Array.AsReadOnly(entries); FramingVersion = framing;
        ArchivedCohorts = Array.AsReadOnly(entries.Where(x => x.Legacy is not null).Select(x => x.Legacy!).ToArray());
        SourceSqlCohorts = Array.AsReadOnly(entries.Where(x => x.SourceSnapshot is not null).Select(x => x.SourceSnapshot!).ToArray()); }
    public RuleContinuityMarkerHeader Header { get; }
    public IReadOnlyList<RuleContinuityMarkerOriginal> Originals { get; }
    // The existing Originals API always means target ACTIVE originals only.
    // Source archives never enter SQL count/head/Apply/Undo reconciliation.
    public IReadOnlyList<RuleContinuityMarkerOriginal> ActiveOriginals => Originals;
    public IReadOnlyList<RuleContinuityArchivedHistoryCohort> ArchivedCohorts { get; }

    public IReadOnlyList<RuleContinuityArchivedSourceSnapshotCohort> SourceSqlCohorts { get; }
    internal IReadOnlyList<RuleContinuityArchiveEntry> ArchiveEntries { get; }
    internal int FramingVersion { get; }

    public string Sha256 { get; }
    public int CanonicalByteCount => Bytes.Length;
    internal byte[] Bytes { get; }
}

public enum RuleContinuityMarkerWriteState { NotAttempted = 0, Accepted = 1, Unknown = 2 }

/// <summary>A held result never acknowledges continuity, even when rename was accepted.</summary>
public sealed record RuleContinuityMarkerResult(
    RuleContinuityAuthorityHeldReason? HeldReason,
    RuleContinuityMarkerWriteState WriteState,
    RuleContinuityWholeMarker? ObservedData,
    RuleContinuityMarkerAcknowledgement? Acknowledgement,
    string? FailureType)
{
    // The configured same-assembly coordinator preserves the actual earliest
    // fault through outer retirement. Public outcome details remain path-free.
    internal Exception? Failure { get; init; }
}

/// <summary>Exact issuer-owned actual file readback, not native or SQL acknowledgement.</summary>
public sealed class RuleContinuityMarkerAcknowledgement : IRuleContinuityMarkerAcknowledgement
{
    internal RuleContinuityMarkerAcknowledgement(RuleContinuityMarkerFileSession issuer,
        RuleContinuityWholeMarker marker, byte[] envelope)
    { Owner = issuer; Marker = marker; Envelope = envelope; }
    internal RuleContinuityMarkerFileSession Owner { get; }
    internal byte[] Envelope { get; }
    public RuleContinuityWholeMarker Marker { get; }
    public IRuleContinuityMarkerIssuer Issuer => Owner;
    public RuleContinuityProfileBinding Binding => Marker.Header.Binding;
    public string WholeMarkerSha256 => Marker.Sha256;
    public string MarkerKeyBindingSha256 => Marker.Header.MarkerKeyBindingSha256;
    public bool IsCurrentlyOwned => Owner.OwnsAcknowledgement(this);
}
