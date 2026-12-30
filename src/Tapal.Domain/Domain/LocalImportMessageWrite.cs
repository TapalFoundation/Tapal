namespace Tapal.Core.Domain;

/// <summary>Shared finite envelope for local MIME projection and byte-store publication.</summary>
public static class LocalImportByteResourcePolicy
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    public const int MaximumAttachmentCount = 4096;
    public const int MaximumAttachmentBytes = 64 * 1024 * 1024;
    public const long MaximumAggregateAttachmentBytes = 256L * 1024 * 1024;
    public const int MaximumProjectedTextCharacters = 4 * 1024 * 1024;
}

/// <summary>Borrowed attachment bytes. Import snapshots these before returning its task.</summary>
public sealed record LocalImportAttachmentPayload(
    string FileName,
    string ContentType,
    ReadOnlyMemory<byte> Content)
{
    /// <summary>Byte import requires explicit values, including confirmed absent headers.</summary>
    public AttachmentMimeMetadata? MimeMetadata { get; init; }
}

/// <summary>
/// A complete import projection and original MIME octets. Message.Parts and
/// Message.Attachments must be empty: the store creates their keys and identities.
/// Bcc must be explicit, including an empty list when absent. Callers must finish
/// MIME validation before invoking this persistence boundary; it is not a parser.
/// </summary>
public sealed record LocalImportMessageWrite(
    MailMessage Message,
    ReadOnlyMemory<byte> RawMime,
    IReadOnlyList<LocalImportAttachmentPayload> Attachments,
    IReadOnlyList<string> LegacyCandidateIds,
    string? RunFingerprint,
    DateTimeOffset ImportedAtUtc)
{
    /// <summary>
    /// Optional exact Apple EMLX container observation ID. The store validates
    /// run/account/folder/MIME bytes and links only a Created or verified exact
    /// Duplicate outcome inside that outcome's own transaction.
    /// </summary>
    public string? EmlxSourceId { get; init; }

    // A public with-expression may carry this proof, but cannot issue one or
    // transplant it to different bytes at the store snapshot boundary.
    private ParserIssuedMimeListId? listIdProof { get; init; }
    private ParserIssuedMimeImportance? importanceProof { get; init; }
    private Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? cleaningProtectionProof { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? CleaningProtectionHeaders => cleaningProtectionProof;
    internal LocalImportMessageWrite WithParsedCleaningProtection(
        Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation value) => this with { cleaningProtectionProof = value };


    /// <summary>Recorded only by the original parser; Unknown is not Normal.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MailImportance ObservedImportance => importanceProof?.Value ?? MailImportance.Unknown;
    public bool HasImportanceProofForRaw(string rawSha256) => importanceProof?.Matches(rawSha256) == true;
    internal LocalImportMessageWrite WithParsedImportance(MailImportance value, string rawSha256) =>
        this with { importanceProof = new ParserIssuedMimeImportance(value, rawSha256) };


    /// <summary>Parser evidence for the captured raw MIME only.</summary>
    public InboxMailingListEvidence MailingListEvidence => listIdProof is { } proof
        ? new(proof.ObservedId, InboxClassificationSource.VerifiedMimeListId)
        : InboxMailingListEvidence.Unknown;

    public bool HasListIdProofForRaw(string rawSha256) =>
        listIdProof is { } proof && string.Equals(proof.RawSha256, rawSha256, StringComparison.Ordinal);

    // The current MIME path issues this bound value; existing Domain friends
    // also have internal access. The store still recomputes
    // the hash after synchronously copying the public request's raw bytes.
    internal LocalImportMessageWrite WithParsedListId(string observedId, string rawSha256) =>
        this with { listIdProof = new ParserIssuedMimeListId(observedId, rawSha256) };

    private sealed class ParserIssuedMimeListId(string observedId, string rawSha256)
    {
        internal string ObservedId { get; } = observedId;
        internal string RawSha256 { get; } = rawSha256;
    }
}

public enum LocalImportMessageWriteDisposition
{
    Created,
    Duplicate,
    Conflict,
    ContentUnavailable,
    Ambiguous
}

/// <summary>Duplicate/conflict paths never grant creation ownership to the current run.</summary>
public sealed record LocalImportMessageWriteResult(
    LocalImportMessageWriteDisposition Disposition,
    string? MessageId)
{
    public int PreservedLegacyCandidateCount { get; init; }
}
