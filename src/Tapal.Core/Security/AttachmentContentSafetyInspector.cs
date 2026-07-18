using System.IO.Compression;

namespace Tapal.Core.Security;

public enum AttachmentContentSafetyDecision
{
    Allow,
    BlockExecutableContent,
    BlockActiveDocumentContent,
    BlockEncryptedArchive,
    BlockSuspiciousArchive
}

public sealed record AttachmentContentSafetyResult(
    AttachmentContentSafetyDecision Decision,
    string Detail)
{
    public bool IsAllowed => Decision == AttachmentContentSafetyDecision.Allow;

    public static AttachmentContentSafetyResult Allowed { get; } =
        new(AttachmentContentSafetyDecision.Allow, "No blocked content signature was detected.");
}

public static class AttachmentContentSafetyInspector
{
    private const int MaximumArchiveEntries = 10_000;
    private const long MaximumArchiveExpandedBytes = 256L * 1024L * 1024L;
    private const long MaximumNestedArchiveBytes = 32L * 1024L * 1024L;
    private const long ExpansionRatioMinimumBytes = 1L * 1024L * 1024L;
    private const long MaximumExpansionRatio = 200L;
    private const int MaximumArchiveDepth = 3;
    private const uint EndOfCentralDirectorySignature = 0x06054B50;
    private const uint CentralDirectoryEntrySignature = 0x02014B50;

    public static AttachmentContentSafetyResult Inspect(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var bytes = content.AsSpan();
        if (HasExecutableSignature(bytes))
        {
            return new AttachmentContentSafetyResult(
                AttachmentContentSafetyDecision.BlockExecutableContent,
                "Executable or script content was detected inside the attachment.");
        }

        if (HasLegacyActiveDocumentSignature(bytes))
        {
            return new AttachmentContentSafetyResult(
                AttachmentContentSafetyDecision.BlockActiveDocumentContent,
                "A legacy active-document container was detected inside the attachment.");
        }

        return HasZipSignature(bytes)
            ? InspectArchive(content, depth: 0)
            : AttachmentContentSafetyResult.Allowed;
    }

    private static bool HasExecutableSignature(ReadOnlySpan<byte> bytes)
    {
        if (StartsWith(bytes, [0x4D, 0x5A]) ||
            StartsWith(bytes, [0x7F, 0x45, 0x4C, 0x46]) ||
            StartsWith(bytes, [0xFE, 0xED, 0xFA, 0xCE]) ||
            StartsWith(bytes, [0xFE, 0xED, 0xFA, 0xCF]) ||
            StartsWith(bytes, [0xCE, 0xFA, 0xED, 0xFE]) ||
            StartsWith(bytes, [0xCF, 0xFA, 0xED, 0xFE]) ||
            StartsWith(bytes, [0xCA, 0xFE, 0xBA, 0xBE]) ||
            StartsWith(bytes, [0xCA, 0xFE, 0xBA, 0xBF]) ||
            StartsWith(bytes, [0x4C, 0x00, 0x00, 0x00, 0x01, 0x14, 0x02, 0x00]))
        {
            return true;
        }

        var offset = StartsWith(bytes, [0xEF, 0xBB, 0xBF]) ? 3 : 0;
        return bytes.Length >= offset + 2 && bytes[offset] == (byte)'#' && bytes[offset + 1] == (byte)'!';
    }

    private static bool HasLegacyActiveDocumentSignature(ReadOnlySpan<byte> bytes) =>
        StartsWith(bytes, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]);

    private static bool HasZipSignature(ReadOnlySpan<byte> bytes) =>
        StartsWith(bytes, [0x50, 0x4B, 0x03, 0x04]) ||
        StartsWith(bytes, [0x50, 0x4B, 0x05, 0x06]) ||
        StartsWith(bytes, [0x50, 0x4B, 0x07, 0x08]);

    private static AttachmentContentSafetyResult InspectArchive(byte[] content, int depth)
    {
        if (depth >= MaximumArchiveDepth)
        {
            return SuspiciousArchive("The attachment contains archives nested beyond the safe review depth.");
        }

        var encryptionDecision = InspectArchiveEncryption(content);
        if (encryptionDecision is not null)
        {
            return encryptionDecision;
        }

        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaximumArchiveEntries)
            {
                return SuspiciousArchive("The archive contains too many entries for safe local review.");
            }

            long expandedBytes = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.Length > MaximumArchiveExpandedBytes - expandedBytes)
                {
                    return SuspiciousArchive("The archive expands beyond the safe local review limit.");
                }

                expandedBytes += entry.Length;
                if (HasSuspiciousExpansionRatio(entry))
                {
                    return SuspiciousArchive("The archive contains an entry with an unsafe expansion ratio.");
                }

                var normalizedName = entry.FullName.Replace('\\', '/');
                if (HasUnsafeArchivePath(normalizedName) || IsSymbolicLink(entry))
                {
                    return SuspiciousArchive("The archive contains an unsafe path or symbolic link.");
                }

                if (normalizedName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                {
                    return new AttachmentContentSafetyResult(
                        AttachmentContentSafetyDecision.BlockActiveDocumentContent,
                        "A macro-enabled Office payload was detected inside the attachment.");
                }

                var fileName = Path.GetFileName(normalizedName);
                if (!string.IsNullOrWhiteSpace(fileName) &&
                    AttachmentOpenPolicy.HighProfileDefault.BlockedExtensions.Contains(Path.GetExtension(fileName)))
                {
                    return new AttachmentContentSafetyResult(
                        AttachmentContentSafetyDecision.BlockExecutableContent,
                        "The archive contains an executable, script, installer, shortcut, or macro-enabled file.");
                }

                if (string.IsNullOrWhiteSpace(fileName) || entry.Length == 0)
                {
                    continue;
                }

                var entryDecision = InspectArchiveEntry(entry, depth);
                if (!entryDecision.IsAllowed)
                {
                    return entryDecision;
                }
            }

            return AttachmentContentSafetyResult.Allowed;
        }
        catch (Exception exception) when (
            exception is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            return SuspiciousArchive("The archive structure is malformed or incomplete.");
        }
    }

    private static AttachmentContentSafetyResult InspectArchiveEntry(ZipArchiveEntry entry, int depth)
    {
        using var entryStream = entry.Open();
        Span<byte> signature = stackalloc byte[8];
        var signatureLength = ReadAtMost(entryStream, signature);
        var signatureBytes = signature[..signatureLength];
        if (HasExecutableSignature(signatureBytes))
        {
            return new AttachmentContentSafetyResult(
                AttachmentContentSafetyDecision.BlockExecutableContent,
                "The archive contains executable or script content with a misleading file name.");
        }

        if (HasLegacyActiveDocumentSignature(signatureBytes))
        {
            return new AttachmentContentSafetyResult(
                AttachmentContentSafetyDecision.BlockActiveDocumentContent,
                "The archive contains an active-document payload with a misleading file name.");
        }

        if (!HasZipSignature(signatureBytes))
        {
            return AttachmentContentSafetyResult.Allowed;
        }

        if (entry.Length > MaximumNestedArchiveBytes)
        {
            return SuspiciousArchive("A nested archive exceeds the safe inspection limit.");
        }

        var nestedContent = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
        signatureBytes.CopyTo(nestedContent);
        var offset = signatureLength;
        while (offset < nestedContent.Length)
        {
            var read = entryStream.Read(nestedContent.AsSpan(offset));
            if (read == 0)
            {
                return SuspiciousArchive("A nested archive ended before its declared length.");
            }

            offset += read;
        }

        return entryStream.ReadByte() == -1
            ? InspectArchive(nestedContent, depth + 1)
            : SuspiciousArchive("A nested archive exceeds its declared length.");
    }

    private static int ReadAtMost(Stream stream, Span<byte> destination)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = stream.Read(destination[total..]);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static bool HasSuspiciousExpansionRatio(ZipArchiveEntry entry)
    {
        if (entry.Length < ExpansionRatioMinimumBytes)
        {
            return false;
        }

        return entry.CompressedLength == 0 ||
               entry.Length / entry.CompressedLength > MaximumExpansionRatio;
    }

    private static AttachmentContentSafetyResult? InspectArchiveEncryption(ReadOnlySpan<byte> content)
    {
        if (!TryFindEndOfCentralDirectory(content, out var endOffset))
        {
            return SuspiciousArchive("The archive central directory is missing or unsupported.");
        }

        var end = content[endOffset..];
        var diskNumber = ReadUInt16(end, 4);
        var centralDirectoryDisk = ReadUInt16(end, 6);
        var entriesOnDisk = ReadUInt16(end, 8);
        var totalEntries = ReadUInt16(end, 10);
        var centralDirectorySize = ReadUInt32(end, 12);
        var centralDirectoryOffset = ReadUInt32(end, 16);
        if (diskNumber != 0 ||
            centralDirectoryDisk != 0 ||
            entriesOnDisk != totalEntries ||
            totalEntries == ushort.MaxValue ||
            centralDirectorySize == uint.MaxValue ||
            centralDirectoryOffset == uint.MaxValue)
        {
            return SuspiciousArchive("Multi-disk and ZIP64 archives require separate safety review.");
        }

        var directoryStart = checked((long)centralDirectoryOffset);
        var directoryEnd = directoryStart + centralDirectorySize;
        if (directoryStart < 0 || directoryEnd > content.Length || directoryEnd > endOffset)
        {
            return SuspiciousArchive("The archive central directory points outside the attachment.");
        }

        var cursor = checked((int)directoryStart);
        for (var index = 0; index < totalEntries; index++)
        {
            if (cursor > directoryEnd - 46 ||
                ReadUInt32(content, cursor) != CentralDirectoryEntrySignature)
            {
                return SuspiciousArchive("The archive central directory is malformed.");
            }

            var flags = ReadUInt16(content, cursor + 8);
            if ((flags & 0x0001) != 0)
            {
                return new AttachmentContentSafetyResult(
                    AttachmentContentSafetyDecision.BlockEncryptedArchive,
                    "The archive contains encrypted content that Tapal cannot inspect safely.");
            }

            var fileNameLength = ReadUInt16(content, cursor + 28);
            var extraLength = ReadUInt16(content, cursor + 30);
            var commentLength = ReadUInt16(content, cursor + 32);
            cursor = checked(cursor + 46 + fileNameLength + extraLength + commentLength);
        }

        return cursor == directoryEnd
            ? null
            : SuspiciousArchive("The archive central directory has unexpected trailing records.");
    }

    private static bool TryFindEndOfCentralDirectory(ReadOnlySpan<byte> content, out int offset)
    {
        var minimumOffset = Math.Max(0, content.Length - (ushort.MaxValue + 22));
        for (var candidate = content.Length - 22; candidate >= minimumOffset; candidate--)
        {
            if (ReadUInt32(content, candidate) != EndOfCentralDirectorySignature)
            {
                continue;
            }

            var commentLength = ReadUInt16(content, candidate + 20);
            if (candidate + 22 + commentLength == content.Length)
            {
                offset = candidate;
                return true;
            }
        }

        offset = -1;
        return false;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) =>
        (ushort)(bytes[offset] | (bytes[offset + 1] << 8));

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
        (uint)(bytes[offset] |
               (bytes[offset + 1] << 8) |
               (bytes[offset + 2] << 16) |
               (bytes[offset + 3] << 24));

    private static bool HasUnsafeArchivePath(string name) =>
        string.IsNullOrWhiteSpace(name) ||
        name.StartsWith("/", StringComparison.Ordinal) ||
        name.Contains('\0') ||
        name.Split('/', StringSplitOptions.RemoveEmptyEntries).Contains("..", StringComparer.Ordinal);

    private static bool IsSymbolicLink(ZipArchiveEntry entry) =>
        ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000;

    private static AttachmentContentSafetyResult SuspiciousArchive(string detail) =>
        new(AttachmentContentSafetyDecision.BlockSuspiciousArchive, detail);

    private static bool StartsWith(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> signature) =>
        bytes.Length >= signature.Length && bytes[..signature.Length].SequenceEqual(signature);
}
