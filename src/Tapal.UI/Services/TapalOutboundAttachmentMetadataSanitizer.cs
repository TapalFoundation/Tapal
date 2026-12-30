// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Media;
using FrameworkRasterHeaderAdmission = Innvt.Framework.Core.Media.SupportedRasterHeaderAdmission;

namespace Tapal.App.Services;

public enum OutboundAttachmentRoute
{
    PickerDropPath = 0,
    FilesReuse = 1,
    Forward = 2,
    DraftRestore = 3,
    GeneratedAttachment = 4,
    SendScheduleRecheck = 5
}

public enum OutboundAttachmentSanitizationStatus
{
    Scrubbed = 0,
    CleanAlreadyNoSensitiveMetadata = 1,
    RetainedOriginalByUserChoice = 2,
    UnsupportedFormatDisclosed = 3
}

public sealed record OutboundAttachmentSanitizationPreview(
    string FileName,
    string ContentType,
    OutboundAttachmentRoute Route,
    bool StripMetadataByDefault,
    int OriginalByteCount,
    int SanitizedByteCount,
    IReadOnlyList<string> StrippedFieldsOrSegments,
    string DisclosureSummary,
    bool IsSupportedForScrubbing);

public sealed record OutboundAttachmentSanitizationReceipt(
    string AttachmentId,
    string FileName,
    OutboundAttachmentRoute Route,
    OutboundAttachmentSanitizationStatus Status,
    bool StrippedByDefaultOrUserChoice,
    IReadOnlyList<string> StrippedFields,
    string OriginalSha256Hex,
    string ChosenOutputSha256Hex,
    int ChosenByteCount,
    string DisclosureSummary,
    DateTimeOffset EvaluatedAtUtc);

public sealed record OutboundAttachmentSanitizationOutcome(
    byte[] ChosenBytes,
    OutboundAttachmentSanitizationPreview Preview,
    OutboundAttachmentSanitizationReceipt Receipt);

/// <summary>
/// Implements reviewed outbound image/attachment metadata removal for explicitly supported formats
/// (JPEG EXIF/XMP/IPTC/Comment segments and PNG tEXt/zTXt/iTXt/eXIf/tIME chunks) without mutating
/// the caller's original source bytes or file. Unsupported formats fail closed with honest disclosure.
/// </summary>
public sealed class TapalOutboundAttachmentMetadataSanitizer
{
    private static readonly HashSet<string> PngSensitiveChunks = new(StringComparer.Ordinal)
    {
        "tEXt",
        "zTXt",
        "iTXt",
        "eXIf",
        "tIME"
    };

    public OutboundAttachmentSanitizationOutcome PrepareForRoute(
        string attachmentId,
        string fileName,
        string contentType,
        ReadOnlyMemory<byte> sourceBytes,
        OutboundAttachmentRoute route,
        DateTimeOffset nowUtc,
        bool stripMetadata = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attachmentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var sourceSpan = sourceBytes.Span;
        var originalHash = ComputeSha256Hex(sourceSpan);

        if (TryScrubJpeg(sourceSpan, out var scrubbedJpeg, out var jpegStripped))
        {
            return BuildOutcome(
                attachmentId, fileName, contentType, route, nowUtc,
                stripMetadata, sourceSpan, originalHash, scrubbedJpeg, jpegStripped,
                supported: true,
                formatLabel: "JPEG");
        }

        if (TryScrubPng(sourceSpan, out var scrubbedPng, out var pngStripped))
        {
            return BuildOutcome(
                attachmentId, fileName, contentType, route, nowUtc,
                stripMetadata, sourceSpan, originalHash, scrubbedPng, pngStripped,
                supported: true,
                formatLabel: "PNG");
        }

        // Unsupported or non-standard structure: NEVER claim metadata was removed; copy owned bytes unchanged.
        var ownedCopy = sourceSpan.ToArray();
        var copiedHash = ComputeSha256Hex(ownedCopy);
        const string unsupportedDisclosure =
            "Metadata removal is only supported for validated JPEG and PNG images. Arbitrary documents, PDFs, or unrecognized binaries cannot be scrubbed automatically; review before sending.";

        var unsupportedPreview = new OutboundAttachmentSanitizationPreview(
            fileName,
            contentType,
            route,
            StripMetadataByDefault: true,
            sourceSpan.Length,
            ownedCopy.Length,
            [],
            unsupportedDisclosure,
            IsSupportedForScrubbing: false);

        var unsupportedReceipt = new OutboundAttachmentSanitizationReceipt(
            attachmentId,
            fileName,
            route,
            OutboundAttachmentSanitizationStatus.UnsupportedFormatDisclosed,
            StrippedByDefaultOrUserChoice: false,
            [],
            originalHash,
            copiedHash,
            ownedCopy.Length,
            unsupportedDisclosure,
            nowUtc);

        return new OutboundAttachmentSanitizationOutcome(ownedCopy, unsupportedPreview, unsupportedReceipt);
    }

    public bool VerifyAtCapture(
        ReadOnlyMemory<byte> chosenBytes,
        OutboundAttachmentSanitizationReceipt expectedReceipt,
        out string verificationSummary)
    {
        ArgumentNullException.ThrowIfNull(expectedReceipt);
        var liveHash = ComputeSha256Hex(chosenBytes.Span);
        if (chosenBytes.Length != expectedReceipt.ChosenByteCount ||
            !string.Equals(liveHash, expectedReceipt.ChosenOutputSha256Hex, StringComparison.Ordinal))
        {
            verificationSummary =
                $"Attachment bytes changed or diverged from recorded receipt for {expectedReceipt.FileName}; re-review before send/schedule capture.";
            return false;
        }

        verificationSummary =
            $"Verified {expectedReceipt.Status} receipt and SHA-256 integrity for {expectedReceipt.FileName} at {expectedReceipt.Route}.";
        return true;
    }

    private static OutboundAttachmentSanitizationOutcome BuildOutcome(
        string attachmentId,
        string fileName,
        string contentType,
        OutboundAttachmentRoute route,
        DateTimeOffset nowUtc,
        bool stripMetadata,
        ReadOnlySpan<byte> originalSpan,
        string originalHash,
        byte[] scrubbedBytes,
        IReadOnlyList<string> strippedSegments,
        bool supported,
        string formatLabel)
    {
        if (!stripMetadata)
        {
            var ownedOriginal = originalSpan.ToArray();
            var disclosure = strippedSegments.Count == 0
                ? $"User kept original {formatLabel}; no identifying metadata segments were found."
                : $"User chose to retain original {formatLabel} including {string.Join(", ", strippedSegments)}.";

            return new OutboundAttachmentSanitizationOutcome(
                ownedOriginal,
                new OutboundAttachmentSanitizationPreview(
                    fileName, contentType, route, StripMetadataByDefault: true,
                    originalSpan.Length, scrubbedBytes.Length, strippedSegments,
                    disclosure, supported),
                new OutboundAttachmentSanitizationReceipt(
                    attachmentId, fileName, route,
                    OutboundAttachmentSanitizationStatus.RetainedOriginalByUserChoice,
                    StrippedByDefaultOrUserChoice: false,
                    strippedSegments, originalHash, originalHash, ownedOriginal.Length,
                    disclosure, nowUtc));
        }

        var chosenHash = ComputeSha256Hex(scrubbedBytes);
        var status = strippedSegments.Count > 0
            ? OutboundAttachmentSanitizationStatus.Scrubbed
            : OutboundAttachmentSanitizationStatus.CleanAlreadyNoSensitiveMetadata;
        var summary = strippedSegments.Count > 0
            ? $"Removed {strippedSegments.Count} {formatLabel} metadata block(s) ({string.Join(", ", strippedSegments)}) into a new buffer; original file untouched."
            : $"Validated {formatLabel} contained no identifying metadata segments; clean copy staged.";

        return new OutboundAttachmentSanitizationOutcome(
            scrubbedBytes,
            new OutboundAttachmentSanitizationPreview(
                fileName, contentType, route, StripMetadataByDefault: true,
                originalSpan.Length, scrubbedBytes.Length, strippedSegments,
                summary, supported),
            new OutboundAttachmentSanitizationReceipt(
                attachmentId, fileName, route, status,
                StrippedByDefaultOrUserChoice: true,
                strippedSegments, originalHash, chosenHash, scrubbedBytes.Length,
                summary, nowUtc));
    }

    /// <summary>
    /// Evaluates raster attachment headers prior to native pixel decode using Framework Wave 12G's
    /// <see cref="FrameworkRasterHeaderAdmission"/> against Tapal's bounded preview budget.
    /// </summary>
    public BoundedRasterDecodePlan EvaluateRasterHeaderPlan(
        ReadOnlySpan<byte> sourceBytes,
        int? requestedMaxEdge = 2048,
        BoundedRasterPolicy? policy = null) =>
        new FrameworkRasterHeaderAdmission().EvaluateHeaderPlan(
            sourceBytes,
            sourceBytes.Length,
            policy ?? BoundedRasterPolicy.TapalPreviewDefault,
            requestedMaxEdge);

    private static bool TryScrubJpeg(
        ReadOnlySpan<byte> bytes,
        out byte[] scrubbed,
        out IReadOnlyList<string> strippedSegments)
    {
        scrubbed = [];
        strippedSegments = [];
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
        {
            return false;
        }

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes[..2]);
        var removed = new List<string>();
        var pos = 2;

        while (pos < bytes.Length)
        {
            if (bytes[pos] != 0xFF)
            {
                return false;
            }

            while (pos < bytes.Length && bytes[pos] == 0xFF)
            {
                pos++;
            }

            if (pos >= bytes.Length)
            {
                return false;
            }

            var marker = bytes[pos++];
            if (marker == 0xD9) // EOI
            {
                output.WriteByte(0xFF);
                output.WriteByte(0xD9);
                scrubbed = output.ToArray();
                strippedSegments = removed;
                return true;
            }

            if (marker == 0xDA) // SOS — write SOS segment + entropy payload to end
            {
                if (pos + 2 > bytes.Length) return false;
                var sosLength = BinaryPrimitives.ReadUInt16BigEndian(bytes[pos..(pos + 2)]);
                if (sosLength < 2 || pos + sosLength > bytes.Length) return false;
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(bytes[pos..]);
                scrubbed = output.ToArray();
                strippedSegments = removed;
                return true;
            }

            // Standalone markers (RST0..RST7 or TEM) have no length field.
            if (marker == 0x00 || marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                continue;
            }

            if (pos + 2 > bytes.Length)
            {
                return false;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes[pos..(pos + 2)]);
            if (segmentLength < 2 || pos + segmentLength > bytes.Length)
            {
                return false;
            }

            var isMetadataMarker = marker switch
            {
                0xE1 => true, // APP1 (EXIF / XMP)
                0xEC => true, // APP12
                0xED => true, // APP13 (IPTC)
                0xFE => true, // COM (Comment)
                _ => false
            };

            if (isMetadataMarker)
            {
                removed.Add(marker switch
                {
                    0xE1 => "APP1(EXIF/XMP)",
                    0xEC => "APP12",
                    0xED => "APP13(IPTC)",
                    0xFE => "COM",
                    _ => $"0x{marker:X2}"
                });
            }
            else
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(bytes[pos..(pos + segmentLength)]);
            }

            pos += segmentLength;
        }

        return false;
    }

    private static bool TryScrubPng(
        ReadOnlySpan<byte> bytes,
        out byte[] scrubbed,
        out IReadOnlyList<string> strippedChunks)
    {
        scrubbed = [];
        strippedChunks = [];
        ReadOnlySpan<byte> pngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (bytes.Length < 8 + 12 || !bytes[..8].SequenceEqual(pngSignature))
        {
            return false;
        }

        using var output = new MemoryStream(bytes.Length);
        output.Write(bytes[..8]);
        var removed = new List<string>();
        var pos = 8;
        var sawEnd = false;

        while (pos + 12 <= bytes.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes[pos..(pos + 4)]);
            if (length < 0 || pos + 12 + (long)length > bytes.Length)
            {
                return false;
            }

            var typeBytes = bytes[(pos + 4)..(pos + 8)];
            var chunkType = Encoding.ASCII.GetString(typeBytes);
            var totalChunkLength = 12 + length;

            if (PngSensitiveChunks.Contains(chunkType))
            {
                removed.Add(chunkType);
            }
            else
            {
                output.Write(bytes[pos..(pos + totalChunkLength)]);
            }

            pos += totalChunkLength;
            if (string.Equals(chunkType, "IEND", StringComparison.Ordinal))
            {
                sawEnd = true;
                break;
            }
        }

        if (!sawEnd || pos != bytes.Length)
        {
            return false;
        }

        scrubbed = output.ToArray();
        strippedChunks = removed;
        return true;
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
