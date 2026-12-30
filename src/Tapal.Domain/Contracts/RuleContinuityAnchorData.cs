namespace Tapal.Core.Contracts;

/// <summary>
/// Exact observed values, not a profile creator, key issuer or authority lease.
/// The installation and database IDs use the existing 32-lowercase-hex shape;
/// the profile fingerprint is 64 lowercase hex. No ID is created by this data.
/// </summary>
public sealed record RuleContinuityProfileBinding(
    string InstallationId, string ProfileFingerprint, string DatabaseEpoch);

/// <summary>
/// The stable original ID and the digests of that same captured request and
/// whole roster. Missing history cannot be reconstructed from these digests.
/// These values never authorize replacement IDs, replay or current Undo.
/// </summary>
public sealed record RuleContinuityOriginalData(
    string ExecutionId, string RequestSha256, string RosterSha256);

public enum RuleContinuityAnchorStage
{
    EnrollmentPending = 0,
    Ready = 1,
    Prepared = 2,
    Reserved = 3,
    EffectMayHaveStarted = 4,
    LocalOutcomeKnown = 5,
    TerminalPublication = 6,
    SupportedRestoreHeld = 7
}

/// <summary>
/// Compact, unauthenticated continuity data. Sequence and JournalHeadFloor are
/// distinct nonnegative cooperating protocol values; neither is a hardware
/// counter and this type does not compare the two domains.
/// WholeMarkerSha256 identifies the entire bounded private marker, including
/// its retained history. MarkerKeyBindingSha256 observes its existing key
/// binding; neither digest proves native identity, authentication or durability.
///
/// EnrollmentPending has no original and is pending; Ready has no original
/// and is not pending. Prepared through TerminalPublication require the entire
/// original tuple. SupportedRestoreHeld is pending and may retain that tuple.
/// PublicationPending records unresolved stage publication. False is only a
/// data claim: actual issuer-bound native write/readback and marker/journal
/// reconciliation are required before any separate effect admission.
///
/// The full 1024-entry history stays outside this anchor. A missing, foreign,
/// restored, key-lost or uncertain binding stays held; parsing never enrolls,
/// proves no-call, resolves an exact receipt or admits Apply/Undo/reissue.
/// </summary>
public sealed record RuleContinuityAnchorData(
    int FormatVersion,
    string AuthorityGeneration,
    RuleContinuityProfileBinding Binding,
    long Sequence,
    long JournalHeadFloor,
    string WholeMarkerSha256,
    string MarkerKeyBindingSha256,
    RuleContinuityAnchorStage Stage,
    bool PublicationPending,
    RuleContinuityOriginalData? Original);

/// <summary>Validated canonical bytes only; no native acknowledgement or authority.</summary>
public sealed class RuleContinuityEncodedAnchor
{
    private readonly byte[] utf8Bytes;

    internal RuleContinuityEncodedAnchor(
        RuleContinuityAnchorData data, string canonicalText, byte[] ownedUtf8Bytes, string sha256)
    {
        Data = data;
        CanonicalText = canonicalText;
        utf8Bytes = ownedUtf8Bytes;
        Sha256 = sha256;
    }

    public RuleContinuityAnchorData Data { get; }
    public string CanonicalText { get; }
    public string Sha256 { get; }
    public int Utf8ByteCount => utf8Bytes.Length;
    public byte[] CopyUtf8Bytes() => (byte[])utf8Bytes.Clone();
}
