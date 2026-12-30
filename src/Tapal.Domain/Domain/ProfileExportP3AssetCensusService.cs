// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Domain;

public enum ManagedAssetFamily
{
    BlobRoot = 0,
    PhotoCache = 1,
    CustomSounds = 2,
    RecoveryStaging = 3
}

public enum ManagedAssetEntryKind
{
    Referenced = 0,
    Staging = 1,
    LegacyAlternate = 2,
    Orphan = 3,
    UnknownManagedArtifact = 4,
    SymlinkRefused = 5
}

public sealed record ProfileExportAssetCandidate(
    string TableRouteId,
    string TableName,
    string OwnerId,
    int Ordinal,
    string MediaType,
    string ContentId,
    RetainedIntentDisposition Disposition,
    string ManagedRelativePath,
    long VerifiedByteLength,
    string VerifiedSha256Hex);

public sealed record ManagedRootEntry(
    ManagedAssetFamily Family,
    string RelativePath,
    ManagedAssetEntryKind Kind,
    long ByteLength,
    string Sha256Hex);

public sealed record OpaqueExportAssetEntry(
    string OpaqueAssetId,
    string VerifiedSha256Hex,
    long VerifiedByteLength,
    IReadOnlyList<ProfileExportAssetCandidate> References);

public sealed record ProfileExportUnionCensusResult(
    bool PublicationHeld,
    string? HoldReason,
    int UnknownManagedArtifactCount,
    int TotalReferenceCount,
    int UniqueOpaqueAssetCount,
    IReadOnlyList<OpaqueExportAssetEntry> Assets);

/// <summary>
/// P3 SQL + managed-root asset union census across all 17 profile routes (15 SQL tables),
/// assigning opaque export IDs, deduplicating strictly on verified (length, SHA-256), and
/// holding publication when unknown managed artifacts or disallowed paths exist.
/// </summary>
public static class ProfileExportAssetUnionCensus
{
    public const int CanonicalRouteCount = 17;
    public const int CanonicalTableCount = 15;

    public static readonly IReadOnlyList<(int Ordinal, string RouteId, string TableName)> CanonicalRoutes =
    [
        (1, "route-01-message-blobs", "messages"),
        (2, "route-02-message-prev-blobs", "messages"),
        (3, "route-03-attachments-content", "attachments"),
        (4, "route-04-attachments-thumb", "attachments"),
        (5, "route-05-draft-queued-blobs", "draft_publications"),
        (6, "route-06-generic-blob-targets", "generic_blob_target_admissions"),
        (7, "route-07-local-import-sources", "local_import_sources"),
        (8, "route-08-deferred-attachments", "deferred_attachments"),
        (9, "route-09-retired-attachments", "retired_attachments"),
        (10, "route-10-contact-photo-uri", "contacts"),
        (11, "route-11-contact-cache-photo", "contact_photo_cache"),
        (12, "route-12-sender-avatar", "sender_identities"),
        (13, "route-13-calendar-invite-ics", "calendar_attachments"),
        (14, "route-14-task-linked-files", "todo_attachments"),
        (15, "route-15-cleaning-samples", "cleaning_sample_blobs"),
        (16, "route-16-recovery-orphans", "recovery_asset_orphans"),
        (17, "route-17-custom-sounds", "custom_sound_assets")
    ];

    public static ProfileExportUnionCensusResult BuildUnionCensus(
        IReadOnlyList<ProfileExportAssetCandidate> candidates,
        IReadOnlyList<ManagedRootEntry> observedManagedEntries)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(observedManagedEntries);

        var unknownCount = 0;
        foreach (var entry in observedManagedEntries)
        {
            ValidateRelativeSafePath(entry.RelativePath);
            if (entry.Kind is ManagedAssetEntryKind.UnknownManagedArtifact or ManagedAssetEntryKind.SymlinkRefused)
                unknownCount++;
        }

        if (unknownCount > 0)
        {
            return new ProfileExportUnionCensusResult(
                PublicationHeld: true,
                HoldReason: $"Profile export held: {unknownCount} unknown or unsafe managed artifact(s) require inspection.",
                UnknownManagedArtifactCount: unknownCount,
                TotalReferenceCount: candidates.Count,
                UniqueOpaqueAssetCount: 0,
                Assets: []);
        }

        var groups = new Dictionary<(long Length, string Sha256), List<ProfileExportAssetCandidate>>();
        foreach (var c in candidates)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(c.TableRouteId);
            ArgumentException.ThrowIfNullOrWhiteSpace(c.OwnerId);
            ValidateRelativeSafePath(c.ManagedRelativePath);

            if (c.VerifiedByteLength < 0 || string.IsNullOrWhiteSpace(c.VerifiedSha256Hex) || c.VerifiedSha256Hex.Length != 64)
                throw new InvalidDataException($"Candidate asset {c.OwnerId} lacks verified length or SHA-256 identity.");

            var normalizedSha = c.VerifiedSha256Hex.ToLowerInvariant();
            var key = (c.VerifiedByteLength, normalizedSha);
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
            }
            list.Add(c with { VerifiedSha256Hex = normalizedSha });
        }

        var assets = new List<OpaqueExportAssetEntry>(groups.Count);
        var ordinal = 1;
        foreach (var pair in groups.OrderBy(static g => g.Key.Sha256, StringComparer.Ordinal).ThenBy(static g => g.Key.Length))
        {
            var opaqueId = string.Create(CultureInfo.InvariantCulture, $"asset-{ordinal++:D4}");
            assets.Add(new OpaqueExportAssetEntry(
                opaqueId,
                pair.Key.Sha256,
                pair.Key.Length,
                pair.Value));
        }

        return new ProfileExportUnionCensusResult(
            PublicationHeld: false,
            HoldReason: null,
            UnknownManagedArtifactCount: 0,
            TotalReferenceCount: candidates.Count,
            UniqueOpaqueAssetCount: assets.Count,
            Assets: assets);
    }

    private static void ValidateRelativeSafePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            Path.IsPathRooted(relativePath) ||
            relativePath.Contains("..", StringComparison.Ordinal) ||
            relativePath.Contains('\0') ||
            relativePath.Contains("model-weight", StringComparison.OrdinalIgnoreCase) ||
            relativePath.Contains(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Asset path rejected by profile export policy: {relativePath}");
        }
    }
}

public enum ManagedRootScanStatus
{
    Completed = 0,
    MissingRootHeld = 1,
    SymlinkRefused = 2,
    EntryBudgetExceeded = 3
}

public sealed record ManagedRootScanResult(
    ManagedRootScanStatus Status,
    IReadOnlyList<ManagedRootEntry> Entries,
    string? RefusalReason = null);

public static class ProfileExportManagedRootScanner
{
    public static ManagedRootScanResult ScanExistingRoot(
        string rootPath,
        ManagedAssetFamily family,
        IReadOnlySet<string> referencedRelativePaths,
        int maxEntries = 10_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        ArgumentNullException.ThrowIfNull(referencedRelativePaths);
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));

        var fullRoot = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullRoot))
            return new(ManagedRootScanStatus.MissingRootHeld, [], "Managed root directory does not exist (non-creating scan).");

        var rootAttr = File.GetAttributes(fullRoot);
        if ((rootAttr & FileAttributes.ReparsePoint) != 0)
            return new(ManagedRootScanStatus.SymlinkRefused, [], "Managed root symlink/reparse point refused.");

        var entries = new List<ManagedRootEntry>();
        var queue = new Queue<DirectoryInfo>();
        queue.Enqueue(new DirectoryInfo(fullRoot));

        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            foreach (var sub in dir.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return new(ManagedRootScanStatus.SymlinkRefused, [], $"Symlink directory refused: {sub.Name}");
                }
                queue.Enqueue(sub);
            }

            foreach (var file in dir.EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    return new(ManagedRootScanStatus.SymlinkRefused, [], $"Symlink file refused: {file.Name}");
                }

                if (entries.Count >= maxEntries)
                {
                    return new(ManagedRootScanStatus.EntryBudgetExceeded, [], $"Managed root scan exceeded {maxEntries}-entry limit.");
                }

                var rel = Path.GetRelativePath(fullRoot, file.FullName).Replace('\\', '/');
                ManagedAssetEntryKind kind;
                if (referencedRelativePaths.Contains(rel))
                    kind = ManagedAssetEntryKind.Referenced;
                else if (rel.Contains(".stage", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    kind = ManagedAssetEntryKind.Staging;
                else if (rel.Contains("legacy", StringComparison.OrdinalIgnoreCase))
                    kind = ManagedAssetEntryKind.LegacyAlternate;
                else
                    kind = ManagedAssetEntryKind.UnknownManagedArtifact;

                using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                var sha = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                entries.Add(new ManagedRootEntry(family, rel, kind, file.Length, sha));
            }
        }

        return new(ManagedRootScanStatus.Completed, entries);
    }
}

public enum CustomSoundValidationStatus
{
    Valid = 0,
    UnsupportedPlatformHeld = 1,
    MissingFileHeld = 2,
    InvalidLeafRefused = 3,
    OversizedRefused = 4,
    MalformedWavRefused = 5,
    DurationExceededRefused = 6
}

public sealed record CustomSoundValidationResult(
    CustomSoundValidationStatus Status,
    long ByteLength,
    double DurationSeconds,
    string? Sha256Hex,
    string? RefusalReason);

public static class ProfileExportCustomSoundValidator
{
    public const long MaximumWavBytes = 8 * 1024 * 1024;
    public const double MaximumWavDurationSeconds = 30.0;

    public static CustomSoundValidationResult ValidateExistingWavFile(
        string rootDirectory,
        string leafFileName,
        bool platformSupportsCustomSoundImport)
    {
        if (!platformSupportsCustomSoundImport)
        {
            return new(CustomSoundValidationStatus.UnsupportedPlatformHeld, 0, 0, null,
                "Custom imported sound resolution is currently supported only on platforms with admitted sound import custody.");
        }

        if (string.IsNullOrWhiteSpace(rootDirectory) ||
            string.IsNullOrWhiteSpace(leafFileName) ||
            leafFileName.IndexOfAny(['/', '\\', '\0']) >= 0 ||
            leafFileName.Contains("..", StringComparison.Ordinal) ||
            !leafFileName.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            return new(CustomSoundValidationStatus.InvalidLeafRefused, 0, 0, null, "Invalid custom sound filename.");
        }

        var fullRoot = Path.GetFullPath(rootDirectory);
        var fullFile = Path.Combine(fullRoot, leafFileName);
        if (!File.Exists(fullFile))
            return new(CustomSoundValidationStatus.MissingFileHeld, 0, 0, null, "Referenced custom sound file is missing.");

        var info = new FileInfo(fullFile);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            return new(CustomSoundValidationStatus.InvalidLeafRefused, 0, 0, null, "Custom sound symlink refused.");

        if (info.Length > MaximumWavBytes)
        {
            return new(CustomSoundValidationStatus.OversizedRefused, info.Length, 0, null,
                $"Custom sound exceeds {MaximumWavBytes} bytes.");
        }

        var bytes = File.ReadAllBytes(fullFile);
        if (bytes.Length < 44 ||
            Encoding.ASCII.GetString(bytes, 0, 4) != "RIFF" ||
            Encoding.ASCII.GetString(bytes, 8, 4) != "WAVE")
        {
            return new(CustomSoundValidationStatus.MalformedWavRefused, bytes.Length, 0, null, "Missing RIFF/WAVE header.");
        }

        var offset = 12;
        uint byteRate = 0;
        uint dataSize = 0;
        var hasFmt = false;
        var hasData = false;

        while (offset + 8 <= bytes.Length)
        {
            var chunkId = Encoding.ASCII.GetString(bytes, offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            offset += 8;
            if (chunkSize > (uint)(bytes.Length - offset))
                return new(CustomSoundValidationStatus.MalformedWavRefused, bytes.Length, 0, null, "Truncated WAV chunk.");

            if (chunkId == "fmt " && chunkSize >= 16)
            {
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 8, 4));
                hasFmt = byteRate > 0;
            }
            else if (chunkId == "data")
            {
                dataSize = chunkSize;
                hasData = true;
            }

            offset += checked((int)chunkSize);
            if ((chunkSize & 1) == 1 && offset < bytes.Length)
                offset++;
        }

        if (!hasFmt || !hasData)
            return new(CustomSoundValidationStatus.MalformedWavRefused, bytes.Length, 0, null, "Missing WAV fmt or data chunk.");

        var duration = (double)dataSize / byteRate;
        if (duration > MaximumWavDurationSeconds)
        {
            return new(CustomSoundValidationStatus.DurationExceededRefused, bytes.Length, duration, null,
                $"Custom sound duration {duration:F2}s exceeds {MaximumWavDurationSeconds:F0}s limit.");
        }

        var shaHex = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return new(CustomSoundValidationStatus.Valid, bytes.Length, duration, shaHex, null);
    }
}
