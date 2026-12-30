namespace Tapal.Core.Domain;

/// <summary>
/// Immutable evidence of one fully read Apple Mail EMLX container. The envelope
/// is the original decimal length line (including LF or CRLF), the MIME range
/// contains exactly the declared bytes, and the trailer is every observed byte
/// after that range. Hashes describe the original source octets, not a decoded
/// plist, MBOX record, committed message, or authority to move/delete a source.
/// The path is private local metadata and must not enter routine diagnostics.
/// </summary>
public sealed record LocalImportEmlxSourceObservation(
    string RunFingerprint,
    string SourceId,
    string TargetAccountId,
    string DestinationFolderId,
    string PrivateAbsolutePath,
    int PolicyVersion,
    int MaximumMimeBytes,
    int MaximumTrailerBytes,
    int MaximumMimeDepth,
    int MaximumEntities,
    int MaximumDecodedAttachmentBytes,
    int MaximumAggregateDecodedBytes,
    int MaximumProjectedTextCharacters,
    int EnvelopeLength,
    long MimeOffset,
    long MimeLength,
    long TrailerOffset,
    long TrailerLength,
    long ContainerLength,
    string EnvelopeFingerprint,
    string MimeFingerprint,
    string TrailerFingerprint,
    string ContainerFingerprint,
    DateTimeOffset ObservedAtUtc);
