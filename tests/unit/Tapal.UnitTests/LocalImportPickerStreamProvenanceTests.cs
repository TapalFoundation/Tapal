// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class LocalImportPickerStreamProvenanceTests
{
    private static readonly string ValidSourceId = "0123456789abcdef0123456789abcdef";
    private static readonly string ValidSha256 = new('a', 64);

    [Fact]
    public void Accepts_valid_picker_stream_for_mbox_eml_and_vcard_with_null_private_path()
    {
        foreach (var (container, fileName, length) in new[]
        {
            (LocalImportPickerContainerKind.Eml, "message.eml", 1024L),
            (LocalImportPickerContainerKind.Mbox, "archive.mbox", LocalImportPickerStreamProvenanceValidator.MaximumMboxOrEmlBytes),
            (LocalImportPickerContainerKind.VCard, "contacts.vcf", LocalImportPickerStreamProvenanceValidator.MaximumVCardBytes)
        })
        {
            var provenance = new LocalImportPickerStreamProvenance(
                SourceId: ValidSourceId,
                OriginKind: LocalImportOriginKind.PickerStream,
                ContainerKind: container,
                DisplayFileName: fileName,
                ContentSha256Hex: ValidSha256,
                ByteLength: length,
                PrivateAbsolutePath: null,
                CapturedAtUtc: DateTimeOffset.UtcNow);

            var result = LocalImportPickerStreamProvenanceValidator.Validate(provenance);
            Assert.True(result.IsValid, result.Detail);
            Assert.Null(result.FailureCode);
        }
    }

    [Fact]
    public void Rejects_picker_stream_carrying_non_null_private_path_or_typed_path_missing_root()
    {
        var leakedPath = new LocalImportPickerStreamProvenance(
            SourceId: ValidSourceId,
            OriginKind: LocalImportOriginKind.PickerStream,
            ContainerKind: LocalImportPickerContainerKind.Mbox,
            DisplayFileName: "picked.mbox",
            ContentSha256Hex: ValidSha256,
            ByteLength: 512,
            PrivateAbsolutePath: "/var/tmp/picked.mbox");
        var leakedResult = LocalImportPickerStreamProvenanceValidator.Validate(leakedPath);
        Assert.False(leakedResult.IsValid);
        Assert.Equal("picker_stream_must_have_null_path", leakedResult.FailureCode);

        var relativeTyped = leakedPath with
        {
            OriginKind = LocalImportOriginKind.TypedLocalPath,
            PrivateAbsolutePath = "relative/picked.mbox"
        };
        var typedResult = LocalImportPickerStreamProvenanceValidator.Validate(relativeTyped);
        Assert.False(typedResult.IsValid);
        Assert.Equal("typed_path_requires_qualified_path", typedResult.FailureCode);
    }

    [Theory]
    [InlineData("../escape.mbox", "invalid_display_name")]
    [InlineData("sub/archive.mbox", "invalid_display_name")]
    [InlineData("sub\\archive.mbox", "invalid_display_name")]
    [InlineData(" archive.mbox ", "invalid_display_name")]
    public void Rejects_traversal_and_separator_display_names(string displayName, string expectedCode)
    {
        var record = new LocalImportPickerStreamProvenance(
            SourceId: ValidSourceId,
            OriginKind: LocalImportOriginKind.PickerStream,
            ContainerKind: LocalImportPickerContainerKind.Mbox,
            DisplayFileName: displayName,
            ContentSha256Hex: ValidSha256,
            ByteLength: 100,
            PrivateAbsolutePath: null);

        var result = LocalImportPickerStreamProvenanceValidator.Validate(record);
        Assert.False(result.IsValid);
        Assert.Equal(expectedCode, result.FailureCode);
    }

    [Fact]
    public void Rejects_wrong_schema_bad_digest_and_oversized_vcard_or_mbox()
    {
        var baseline = new LocalImportPickerStreamProvenance(
            SourceId: ValidSourceId,
            OriginKind: LocalImportOriginKind.PickerStream,
            ContainerKind: LocalImportPickerContainerKind.VCard,
            DisplayFileName: "card.vcf",
            ContentSha256Hex: ValidSha256,
            ByteLength: 64,
            PrivateAbsolutePath: null);

        Assert.Equal("unsupported_schema_version",
            LocalImportPickerStreamProvenanceValidator.Validate(baseline with { SchemaVersion = 123 }).FailureCode);
        Assert.Equal("invalid_content_sha256",
            LocalImportPickerStreamProvenanceValidator.Validate(baseline with { ContentSha256Hex = ValidSha256.ToUpperInvariant() }).FailureCode);
        Assert.Equal("byte_length_out_of_bounds",
            LocalImportPickerStreamProvenanceValidator.Validate(
                baseline with { ByteLength = LocalImportPickerStreamProvenanceValidator.MaximumVCardBytes + 1 }).FailureCode);
        Assert.Equal("byte_length_out_of_bounds",
            LocalImportPickerStreamProvenanceValidator.Validate(
                baseline with { ContainerKind = LocalImportPickerContainerKind.Eml, ByteLength = 0 }).FailureCode);
    }
}
