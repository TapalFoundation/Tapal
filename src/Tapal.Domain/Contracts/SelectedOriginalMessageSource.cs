using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>Original local lifetimes, never an instruction to retry a read by ID.</summary>
public sealed record SelectedOriginalMessageSource(
    string AccountId, string AccountIncarnationId,
    string MessageId, string MessageLocalIncarnationToken);

/// <summary>Per-call destination limits, including known encoded temporaries; no allocation reservation or source authority.</summary>
public sealed record SelectedOriginalMessageReadLimits(
    long MaximumEncodedPayloadBytes = 8L * 1024 * 1024,
    long MaximumOwnedUtf16Characters = 4L * 1024 * 1024,
    int MaximumFieldEncodedBytes = 16 * 1024,
    int MaximumBodyFieldEncodedBytes = 4 * 1024 * 1024,
    int MaximumRecipientJsonEncodedBytes = 64 * 1024,
    int MaximumRecipientsPerList = 4096,
    int MaximumParts = 4096,
    int MaximumAttachments = 4096)
{
    // Existing selected raw/security/export ceiling, now owned once below both
    // MIME and Data. A ceiling is not a loan or an aggregate-memory theorem.
    public const int MaximumRawMimeObservationBytes = 64 * 1024 * 1024;
    public static SelectedOriginalMessageReadLimits Default { get; } = new();
    public bool IsWithinSupportedBounds =>
        MaximumEncodedPayloadBytes > 0 && MaximumEncodedPayloadBytes <= 8L * 1024 * 1024 &&
        MaximumOwnedUtf16Characters > 0 && MaximumOwnedUtf16Characters <= 4L * 1024 * 1024 &&
        MaximumFieldEncodedBytes > 0 && MaximumFieldEncodedBytes <= 16 * 1024 &&
        MaximumBodyFieldEncodedBytes > 0 && MaximumBodyFieldEncodedBytes <= 4 * 1024 * 1024 &&
        MaximumRecipientJsonEncodedBytes > 0 && MaximumRecipientJsonEncodedBytes <= 64 * 1024 &&
        MaximumRecipientsPerList is > 0 and <= 4096 &&
        MaximumParts is > 0 and <= 4096 && MaximumAttachments is > 0 and <= 4096;
}

/// <summary>Exact original witnesses plus finite policy; not an admitted read or later effect grant.</summary>
public sealed record SelectedOriginalMessageBoundedReadRequest(
    SelectedOriginalMessageSource Source, string ContentWitness, string RawPointerWitness,
    string ExpectedDatabaseEpoch, SelectedOriginalMessageReadLimits Limits);

public enum SelectedOriginalMessageBoundedReadStatus
{
    Complete = 0, SourceChanged = 1, LimitExceeded = 2, Unavailable = 3, InvalidStoredProjection = 4
}

/// <summary>Point-in-time data only. Refusals contain no partial message or witness assertion.</summary>
public sealed record SelectedOriginalMessageBoundedReadResult(
    SelectedOriginalMessageBoundedReadStatus Status, MailMessage? Message,
    string? ObservedDatabaseEpoch, string? ContentWitness, string? RawPointerWitness);

/// <summary>
/// Ephemeral exact original raw request. Limits fund this call's conservative
/// metadata admission independently of a prior content read or raw-byte sink.
/// This is not a persisted document, allocation reservation or later effect grant.
/// </summary>
public sealed record SelectedOriginalRawMimeBoundedStreamRequest(
    SelectedOriginalMessageSource Source, string ExpectedDatabaseEpoch,
    string RawPointerWitness, SelectedOriginalMessageReadLimits Limits)
{
    public override string ToString() => "Bounded selected-original raw request; witnesses omitted.";
}

/// <summary>Nonpersisted raw-read dispositions; the original raw enum is unchanged.</summary>
public enum SelectedOriginalRawMimeBoundedStreamStatus
{
    Complete = 0, AbsentPointer = 1, SourceChanged = 2, LimitExceeded = 3,
    Unavailable = 4, InvalidStoredProjection = 5
}

/// <summary>
/// Only Complete reports streamed bytes. Deliberate refusals occur before copy
/// and contain zero bytes. Entered copy/SQL/crypto/cleanup failures throw; callers
/// must discard their unpublished destination and await the entire returned Task.
/// </summary>
public sealed record SelectedOriginalRawMimeBoundedStreamResult(
    SelectedOriginalRawMimeBoundedStreamStatus Status, long BytesWritten);

/// <summary>
/// Ephemeral digest of the content actually read for the original detail.
/// Read/flag/folder mutations do not change the exported message projection.
/// This digest contains no plaintext and grants no later effect authority.
/// </summary>
public static class SelectedOriginalMessageContentWitness
{
    public static string? Create(MailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        const int maximumItems = 4_096;
        const long maximumCharacters = 64L * 1024 * 1024;
        if (message.Summary.To.Count > maximumItems || message.Summary.Cc.Count > maximumItems ||
            message.Bcc?.Count > maximumItems || message.Parts.Count > maximumItems ||
            message.Attachments.Count > maximumItems) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("tapal:selected-original-content:v1\0"u8);
        long characters = 0;
        var valid = true;
        Add(message.Summary.AccountId); Add(message.Summary.Id);
        Add(message.Summary.LocalIncarnationToken); Add(message.Summary.From);
        Add(message.Summary.Subject);
        Add(message.Summary.HasKnownDate ? "known-date" : "unknown-date");
        Add(message.Summary.Date.ToString("O", CultureInfo.InvariantCulture));
        List(message.Summary.To); List(message.Summary.Cc); List(message.Bcc);
        Add(message.PlainTextBody); Add(message.HtmlBody);
        Add(message.IsBodyTruncated ? "truncated" : "complete");
        Add(message.HasUsableProjection ? "usable" : "held");
        Add(message.Parts.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var part in message.Parts)
        {
            Add(part.ContentType); Add(part.FileName);
            Add(part.SizeBytes.ToString(CultureInfo.InvariantCulture)); Add(part.StorageKey);
        }
        Add(message.Attachments.Count.ToString(CultureInfo.InvariantCulture));
        foreach (var attachment in message.Attachments)
        {
            Add(attachment.Id); Add(attachment.AttachmentRowIncarnationToken);
            Add(attachment.FileName); Add(attachment.ContentType);
            Add(attachment.SizeBytes.ToString(CultureInfo.InvariantCulture));
            Add(attachment.ContentHash); Add(attachment.StorageKey);
            Add(attachment.MimeMetadata is null ? "unknown-mime" : "known-mime");
            Add(attachment.MimeMetadata?.ContentId); Add(attachment.MimeMetadata?.Disposition);
        }
        return valid ? Convert.ToHexStringLower(hash.GetHashAndReset()) : null;

        void List(IReadOnlyList<string>? items)
        {
            Add(items?.Count.ToString(CultureInfo.InvariantCulture));
            if (items is not null) foreach (var item in items) Add(item);
        }
        void Add(string? value)
        {
            if (!valid) return;
            characters += value?.Length ?? 0;
            if (characters > maximumCharacters) { valid = false; return; }
            Span<byte> header = stackalloc byte[5];
            header[0] = value is null ? (byte)0 : (byte)1;
            BinaryPrimitives.WriteInt32LittleEndian(header[1..], value?.Length ?? 0);
            hash.AppendData(header);
            if (value is null) return;
            for (var offset = 0; offset < value.Length; offset += 4_096)
                hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan(offset,
                    Math.Min(4_096, value.Length - offset))));
        }
    }
}
