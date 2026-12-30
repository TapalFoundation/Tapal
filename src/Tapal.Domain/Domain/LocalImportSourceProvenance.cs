namespace Tapal.Core.Domain;

public enum LocalImportSourceRunKind { Mbox = 1, Thunderbird = 2 }
public enum LocalImportSourceFileKind { Mbox = 1, Eml = 2 }
public enum LocalImportSourceObservationKind { Record = 1, HeldRemainder = 2 }

/// <summary>
/// Actual import limits, captured before reading. Version 1 recognizes reader
/// policies 1=strict mboxrd, 2=strict mboxo, 3=Thunderbird conservative.
/// These primitive contracts deliberately have no dependency on a MIME parser.
/// </summary>
public sealed record LocalImportSourcePolicy(
    int Version,
    int ReaderPolicy,
    int MaximumRawBytes,
    int MaximumMimeDepth,
    int MaximumEntities,
    int MaximumDecodedAttachmentBytes,
    int MaximumAggregateDecodedBytes,
    int MaximumProjectedTextCharacters,
    int MaximumEncodedRecordBytes,
    int MaximumEnvelopeBytes,
    int MaximumHeaderLookaheadBytes)
{
    public void Validate()
    {
        if (Version != 1 || ReaderPolicy is < 1 or > 3)
            throw new ArgumentException("Unsupported import source policy version or reader policy.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRawBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumRawBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumMimeDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumMimeDepth, 256);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumEntities);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumDecodedAttachmentBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumDecodedAttachmentBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumAggregateDecodedBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumAggregateDecodedBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumDecodedAttachmentBytes, MaximumAggregateDecodedBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumProjectedTextCharacters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumEncodedRecordBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumEncodedRecordBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaximumEnvelopeBytes, 6);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumEnvelopeBytes, MaximumEncodedRecordBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumHeaderLookaheadBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumHeaderLookaheadBytes, MaximumEncodedRecordBytes);
    }
}

public sealed record LocalImportSourceRun(
    string RunFingerprint,
    LocalImportSourceRunKind Kind,
    string TargetAccountId,
    LocalImportSourcePolicy Policy,
    DateTimeOffset CreatedAtUtc);

/// <summary>
/// Private source location, never a content identity or authorization to delete.
/// SourceId is an opaque lowercase GUID-N token, scoped to this run. Paths must
/// remain private local metadata and must not enter routine diagnostics/exports.
/// </summary>
public sealed record LocalImportSourceFile(
    string RunFingerprint,
    string SourceId,
    LocalImportSourceFileKind Kind,
    string PrivateAbsolutePath,
    string DestinationFolderId,
    DateTimeOffset RegisteredAtUtc);

/// <summary>
/// Immutable observed facts, persisted before message writes. Does not assert
/// that a message committed and grants no rollback or source deletion rights.
/// Offsets are relative to the source's beginning. Record requires a length and
/// exact original-wire hash; HeldRemainder has unknown length/hash and a detail
/// code. MBOX wire uses mbox-wire-v1:sha256; EML wire uses mime-bytes-v2:sha256.
/// DetailCode is a bounded machine code, never exception text or a private path.
/// </summary>
public sealed record LocalImportSourceObservation(
    string RunFingerprint,
    string SourceId,
    LocalImportSourceObservationKind Kind,
    long Offset,
    long? EncodedLength,
    string? WireFingerprint,
    string? MimeFingerprint,
    string? DetailCode);
