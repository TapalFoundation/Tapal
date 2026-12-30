using Tapal.Core.Domain;

namespace Tapal.Mime;

/// <summary>Explicit resource limits for one in-memory MIME import document.</summary>
public sealed record MimeImportLimits(
    int MaximumRawBytes,
    int MaximumMimeDepth,
    int MaximumEntities,
    int MaximumDecodedAttachmentBytes,
    int MaximumAggregateDecodedBytes,
    int MaximumProjectedTextCharacters)
{
    /// <summary>Bounded resource policy used by local file import entry points.</summary>
    public static MimeImportLimits LocalFileDefault { get; } = new(
        LocalImportByteResourcePolicy.MaximumRawBytes, 64,
        LocalImportByteResourcePolicy.MaximumAttachmentCount,
        LocalImportByteResourcePolicy.MaximumAttachmentBytes,
        checked((int)LocalImportByteResourcePolicy.MaximumAggregateAttachmentBytes),
        LocalImportByteResourcePolicy.MaximumProjectedTextCharacters);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumRawBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumRawBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumMimeDepth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumMimeDepth, 256);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumEntities);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumDecodedAttachmentBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumDecodedAttachmentBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumAggregateDecodedBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaximumAggregateDecodedBytes, Array.MaxLength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaximumProjectedTextCharacters);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(
            MaximumDecodedAttachmentBytes, MaximumAggregateDecodedBytes);
    }

    /// <summary>Rejects settings the local byte store cannot publish before source work begins.</summary>
    public void RequireLocalStoreCompatibility()
    {
        Validate();
        if (MaximumRawBytes > LocalImportByteResourcePolicy.MaximumRawBytes ||
            MaximumEntities > LocalImportByteResourcePolicy.MaximumAttachmentCount ||
            MaximumDecodedAttachmentBytes > LocalImportByteResourcePolicy.MaximumAttachmentBytes ||
            MaximumAggregateDecodedBytes > LocalImportByteResourcePolicy.MaximumAggregateAttachmentBytes ||
            MaximumProjectedTextCharacters > LocalImportByteResourcePolicy.MaximumProjectedTextCharacters)
            throw new ArgumentOutOfRangeException(nameof(MimeImportLimits),
                "The configured MIME limits exceed the local byte store's finite import policy.");
    }
}
