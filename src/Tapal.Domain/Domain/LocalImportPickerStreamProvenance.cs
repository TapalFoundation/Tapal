// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.Core.Domain;

/// <summary>
/// Distinguishes an explicit user-supplied filesystem path from a one-shot OS picker
/// stream grant whose lifetime ends once bounded ingestion completes.
/// </summary>
public enum LocalImportOriginKind
{
    TypedLocalPath = 1,
    PickerStream = 2
}

/// <summary>
/// Supported container formats for additive migration 0124 picker-stream provenance tracking.
/// </summary>
public enum LocalImportPickerContainerKind
{
    Eml = 1,
    Mbox = 2,
    VCard = 3
}

/// <summary>
/// Versioned domain provenance contract prepared for SQLite migration 0124
/// (<c>L2198</c>–<c>L2200</c>). Picker-stream origins retain a null private path,
/// content-bound SHA-256 digest, and sanitized single-segment display name without
/// re-opening pathnames or holding delete authority over the source file.
/// </summary>
public sealed record LocalImportPickerStreamProvenance(
    string SourceId,
    LocalImportOriginKind OriginKind,
    LocalImportPickerContainerKind ContainerKind,
    string DisplayFileName,
    string ContentSha256Hex,
    long ByteLength,
    string? PrivateAbsolutePath,
    int SchemaVersion = LocalImportPickerStreamProvenanceValidator.TargetMigrationVersion,
    DateTimeOffset CapturedAtUtc = default);

public sealed record LocalImportPickerProvenanceValidationResult(
    bool IsValid,
    string? FailureCode,
    string Detail);

/// <summary>
/// Validates <see cref="LocalImportPickerStreamProvenance"/> invariants before database
/// persistence or import replay admission.
/// </summary>
public static class LocalImportPickerStreamProvenanceValidator
{
    public const int TargetMigrationVersion = 124;
    public const long MaximumMboxOrEmlBytes = 256L * 1024L * 1024L;
    public const long MaximumVCardBytes = 16L * 1024L * 1024L;

    public static LocalImportPickerProvenanceValidationResult Validate(LocalImportPickerStreamProvenance provenance)
    {
        ArgumentNullException.ThrowIfNull(provenance);

        if (provenance.SchemaVersion != TargetMigrationVersion)
        {
            return new(false, "unsupported_schema_version",
                $"Picker-stream provenance requires schema version {TargetMigrationVersion}.");
        }

        if (!IsLowercaseHex(provenance.SourceId, 32))
        {
            return new(false, "invalid_source_id",
                "SourceId must be an opaque 32-character lowercase hexadecimal token.");
        }

        if (!Enum.IsDefined(provenance.OriginKind))
        {
            return new(false, "unsupported_origin_kind",
                "OriginKind must be TypedLocalPath or PickerStream.");
        }

        if (!Enum.IsDefined(provenance.ContainerKind))
        {
            return new(false, "unsupported_container_kind",
                "ContainerKind must be Eml, Mbox, or VCard.");
        }

        if (!IsSafeSingleSegmentName(provenance.DisplayFileName))
        {
            return new(false, "invalid_display_name",
                "DisplayFileName must be a safe single-segment filename without path separators or traversal.");
        }

        if (!IsLowercaseHex(provenance.ContentSha256Hex, 64))
        {
            return new(false, "invalid_content_sha256",
                "ContentSha256Hex must be a 64-character lowercase SHA-256 digest.");
        }

        var maxBytes = provenance.ContainerKind == LocalImportPickerContainerKind.VCard
            ? MaximumVCardBytes
            : MaximumMboxOrEmlBytes;

        if (provenance.ByteLength <= 0 || provenance.ByteLength > maxBytes)
        {
            return new(false, "byte_length_out_of_bounds",
                $"Imported payload byte length must be between 1 and {maxBytes} bytes.");
        }

        if (provenance.OriginKind == LocalImportOriginKind.PickerStream)
        {
            if (provenance.PrivateAbsolutePath is not null)
            {
                return new(false, "picker_stream_must_have_null_path",
                    "PickerStream imports must retain a null PrivateAbsolutePath and never reopen a path later.");
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(provenance.PrivateAbsolutePath) ||
                provenance.PrivateAbsolutePath.Contains('\0') ||
                !Path.IsPathFullyQualified(provenance.PrivateAbsolutePath))
            {
                return new(false, "typed_path_requires_qualified_path",
                    "TypedLocalPath imports require a fully qualified local path without null characters.");
            }
        }

        return new(true, null, "Validated picker-stream provenance for migration 0124 contract.");
    }

    private static bool IsSafeSingleSegmentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255)
            return false;
        if (name is "." or "..")
            return false;
        if (name.Contains('/') || name.Contains('\\') || name.Contains('\0'))
            return false;
        return string.Equals(name, name.Trim(), StringComparison.Ordinal);
    }

    private static bool IsLowercaseHex(string? value, int expectedLength)
    {
        if (value is null || value.Length != expectedLength)
            return false;
        foreach (var ch in value)
        {
            var isDigit = ch is >= '0' and <= '9';
            var isLowerHex = ch is >= 'a' and <= 'f';
            if (!isDigit && !isLowerHex)
                return false;
        }

        return true;
    }
}
