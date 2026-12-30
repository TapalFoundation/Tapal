namespace Tapal.Core.Domain;

/// <summary>Resource policy for one provider content payload, not a total heap or network limit.</summary>
public static class ProviderContentPayloadLimits
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    public const int MaximumAttachmentBytes = 64 * 1024 * 1024;
    public const int MaximumAggregateAttachmentBytes = 256 * 1024 * 1024;
    public const int MaximumAttachments = 4096;
    public const int MaximumProjectedTextCharacters = 4 * 1024 * 1024;
    public const int MaximumDiagnostics = 11;
}

/// <summary>
/// MIME-derived values, independent of provider summary identity, flags, location
/// and received date. Null header date/message ID or body means absent projection
/// value; no fallback date is invented. Bcc is explicit, including an empty list.
/// </summary>
public sealed record ProviderMimeProjection(
    string? HeaderMessageId,
    string From,
    IReadOnlyList<string> To,
    IReadOnlyList<string> Cc,
    IReadOnlyList<string> Bcc,
    string Subject,
    DateTimeOffset? HeaderDate,
    string? PlainTextBody,
    string? HtmlBody)
{
    // A public `with` can carry this immutable proof, but cannot mint one or
    // transplant it to another raw MIME hash at the store capture boundary.
    private ParserIssuedMimeListId? listIdProof { get; init; }
    private ParserIssuedMimeImportance? importanceProof { get; init; }
    private Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? cleaningProtectionProof { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation? CleaningProtectionHeaders => cleaningProtectionProof;
    internal ProviderMimeProjection WithParsedCleaningProtection(
        Tapal.Core.Contracts.OriginalCleaningProtectionHeaderObservation value) => this with { cleaningProtectionProof = value };


    /// <summary>Recorded only by the original parser; Unknown is not Normal.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public MailImportance ObservedImportance => importanceProof?.Value ?? MailImportance.Unknown;
    public bool HasImportanceProofForRaw(string rawSha256) => importanceProof?.Matches(rawSha256) == true;
    internal ProviderMimeProjection WithParsedImportance(MailImportance value, string rawSha256) =>
        this with { importanceProof = new ParserIssuedMimeImportance(value, rawSha256) };


    /// <summary>Verified only when parser-issued proof matches this payload's raw MIME hash.</summary>
    public InboxMailingListEvidence MailingListEvidence => listIdProof is { } proof
        ? new(proof.ObservedId, InboxClassificationSource.VerifiedMimeListId)
        : InboxMailingListEvidence.Unknown;

    public bool HasListIdProofForRaw(string rawSha256) =>
        listIdProof is { } proof && string.Equals(proof.RawSha256, rawSha256, StringComparison.Ordinal);

    // The current MIME issuance call site accepts the private-
    // constructor VerifiedMimeListId from ByteMimeParser and OwnedProviderContent's
    // SHA-256 of the exact parsed raw bytes.
    internal ProviderMimeProjection WithParsedListId(string observedId, string rawSha256) =>
        this with { listIdProof = new ParserIssuedMimeListId(observedId, rawSha256) };

    private sealed class ParserIssuedMimeListId(string observedId, string rawSha256)
    {
        internal string ObservedId { get; } = observedId;
        internal string RawSha256 { get; } = rawSha256;
    }
}

/// <summary>
/// One ordered occurrence, including zero-byte files and repeated identical
/// content. Filename is display metadata. MimeMetadata must be explicit, with
/// nullable fields representing confirmed absent CID/disposition, not unknown.
/// No storage key or provider attachment ID is inferred.
/// </summary>
public sealed record ProviderContentAttachmentPayload(
    int Ordinal,
    string FileName,
    string ContentType,
    ReadOnlyMemory<byte> Content,
    string Sha256,
    AttachmentMimeMetadata MimeMetadata);

/// <summary>
/// Borrowed content for a future atomic provider publication boundary. Complete
/// requires a nonnull projection, no diagnostics and all attachment occurrences;
/// RawRetained requires null projection, no attachments and explicit diagnostics.
/// Unknown is not a valid new payload. Empty original bytes may be RawRetained.
/// Hashes are lowercase SHA-256 of exact bytes, not identity or write authority.
///
/// Public construction does not validate or snapshot borrowed memory/collections.
/// A store must validate and synchronously snapshot everything before returning
/// its task; callers must not mutate inputs during capture. The MIME owner keeps
/// buffers alive until the awaited operation finishes, then clears them. These
/// values carry no fetch ticket, local import receipt or message/storage identity.
/// </summary>
public sealed record ProviderContentPayload(
    ReadOnlyMemory<byte> RawMime,
    string RawSha256,
    ProviderContentProjectionStatus Status,
    IReadOnlyList<ProviderContentDiagnosticCode> Diagnostics,
    ProviderMimeProjection? Projection,
    IReadOnlyList<ProviderContentAttachmentPayload> Attachments);
