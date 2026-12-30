// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Text.RegularExpressions;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class Wave50PureSoftwareBacklogUnitTests
{
    private static string AppRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Tapal.slnx")))
                return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private sealed class CopiedMemorySink : IProfileTransferCaptureArchiveCopiedSink
    {
        private readonly MemoryStream stream = new();
        public byte[] ToArray() => stream.ToArray();

        public Task WriteCopiedAsync(ReadOnlyMemory<byte> borrowedControl, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            stream.Write(borrowedControl.Span);
            return Task.CompletedTask;
        }

        public Task JoinBorrowedMemoryAsync() => Task.CompletedTask;
    }

    [Fact]
    public async Task L3622_photo_archive_codec_accepts_absent_cached_at_rejects_null_empty_and_roundtrips_present()
    {
        var bodyFailures = new List<Exception>();
        var retirementFailures = new List<Exception>();

        IReadOnlyList<ProfileTransferPhotoArchiveField> BuildFields(
            ProfileTransferPhotoPresence cachedPresence,
            DateTimeOffset cachedAt,
            DateTimeOffset expiresAt,
            ProfileTransferPhotoPresence sourceUriPresence = ProfileTransferPhotoPresence.Absent)
        {
            return
            [
                new("AccountId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "acct-1"),
                new("ProviderProfileId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "gmail"),
                new("ContactId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "contact-1"),
                new("ExternalUid", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "people/1"),
                new("ContentType", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "image/png"),
                new("ByteLength", ProfileTransferPhotoFieldKind.Integer, ProfileTransferPhotoPresence.Present, Integer: 128),
                new("CachedAtUtc", ProfileTransferPhotoFieldKind.Timestamp, cachedPresence, Timestamp: cachedAt),
                new("ExpiresAtUtc", ProfileTransferPhotoFieldKind.Timestamp, ProfileTransferPhotoPresence.Present, Timestamp: expiresAt),
                new("ContentSha256", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, new string('a', 64)),
                new("AccountIncarnationId", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
                new("WriterGeneration", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
                new("ProviderPrincipalWitness", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
                new("SourcePhotoUri", ProfileTransferPhotoFieldKind.Excluded, sourceUriPresence)
            ];
        }

        var expires = new DateTimeOffset(2027, 1, 2, 3, 4, 5, TimeSpan.FromMinutes(330));

        // 1. Omitted CachedAtUtc (Absent + default) is valid and round-trips through WriteStreamingAsync + Decode.
        var omittedData = new ProfileTransferPhotoArchiveData(
            BuildFields(ProfileTransferPhotoPresence.Absent, default, expires));
        var omittedMeasured = ProfileTransferPhotoArchiveCodec.Measure(omittedData, CancellationToken.None);
        await using (var proj = new ProfileTransferDocumentProjection(bodyFailures.Add, retirementFailures.Add, retirementFailures.Add))
        {
            var sink = new CopiedMemorySink();
            var written = await ProfileTransferPhotoArchiveCodec.WriteStreamingAsync(
                proj, omittedData, sink.WriteCopiedAsync, CancellationToken.None);
            Assert.Equal(omittedMeasured, written);
            var decoded = ProfileTransferPhotoArchiveCodec.Decode(proj, sink.ToArray(), CancellationToken.None);
            Assert.Equal(ProfileTransferPhotoPresence.Absent, decoded.Fields[6].Presence);
            Assert.Equal(default, decoded.Fields[6].Timestamp);
            Assert.Equal(expires.Ticks, decoded.Fields[7].Timestamp.Ticks);
            Assert.Equal(expires.Offset, decoded.Fields[7].Timestamp.Offset);
        }

        // 2. Present CachedAtUtc preserves exact ticks & offset.
        var presentCached = new DateTimeOffset(2026, 12, 1, 10, 20, 30, TimeSpan.FromMinutes(330));
        var presentData = new ProfileTransferPhotoArchiveData(
            BuildFields(ProfileTransferPhotoPresence.Present, presentCached, expires));
        await using (var proj = new ProfileTransferDocumentProjection(bodyFailures.Add, retirementFailures.Add, retirementFailures.Add))
        {
            var sink = new CopiedMemorySink();
            _ = await ProfileTransferPhotoArchiveCodec.WriteStreamingAsync(
                proj, presentData, sink.WriteCopiedAsync, CancellationToken.None);
            var decoded = ProfileTransferPhotoArchiveCodec.Decode(proj, sink.ToArray(), CancellationToken.None);
            Assert.Equal(ProfileTransferPhotoPresence.Present, decoded.Fields[6].Presence);
            Assert.Equal(presentCached.Ticks, decoded.Fields[6].Timestamp.Ticks);
            Assert.Equal(presentCached.Offset, decoded.Fields[6].Timestamp.Offset);
        }

        // 3. Invalid CachedAtUtc/SourcePhotoUri states fail closed.
        Assert.Throws<InvalidDataException>(() => ProfileTransferPhotoArchiveCodec.Measure(
            new ProfileTransferPhotoArchiveData(BuildFields(ProfileTransferPhotoPresence.Absent, presentCached, expires)),
            CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => ProfileTransferPhotoArchiveCodec.Measure(
            new ProfileTransferPhotoArchiveData(BuildFields(ProfileTransferPhotoPresence.Null, default, expires)),
            CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => ProfileTransferPhotoArchiveCodec.Measure(
            new ProfileTransferPhotoArchiveData(BuildFields(ProfileTransferPhotoPresence.Empty, default, expires)),
            CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => ProfileTransferPhotoArchiveCodec.Measure(
            new ProfileTransferPhotoArchiveData(BuildFields(ProfileTransferPhotoPresence.Present, expires.AddHours(1), expires)),
            CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => ProfileTransferPhotoArchiveCodec.Measure(
            new ProfileTransferPhotoArchiveData(BuildFields(ProfileTransferPhotoPresence.Absent, default, expires, ProfileTransferPhotoPresence.Present)),
            CancellationToken.None));

        Assert.Empty(bodyFailures);
        Assert.Empty(retirementFailures);
    }

    [Fact]
    public async Task L3626_photo_scoped_archive_codec_enforces_sql_row_graph_and_source_uri_redaction_roundtrip()
    {
        var bodyFailures = new List<Exception>();
        var retirementFailures = new List<Exception>();

        var nsHex = new string('1', 64);
        var packHex = new string('2', 64);
        var contactItemId = new string('3', 64);
        var accountItemId = new string('4', 64);
        var docItemId = new string('5', 64);
        var imageShaHex = new string('6', 64);
        var rowShaHex = new string('7', 64);

        var materialRef = new ProfileTransferAssetRecordReference(
            packHex, nsHex, ProfileTransferAssetRootKind.ContactPhotoCache, 1, ProfileTransferAssetType.PhotoImage);
        var selfRef = new ProfileTransferAssetRecordReference(
            packHex, nsHex, ProfileTransferAssetRootKind.ContactPhotoCache, 2, ProfileTransferAssetType.AuthenticatedPhotoSidecar);

        var contactPolicy = ProfileTransferSqlCarrierPolicy.Specification("contacts", 97);
        var accountPolicy = ProfileTransferSqlCarrierPolicy.Specification("accounts", 97);

        static ProfileTransferSqlArchiveRow BuildSyntheticRow(
            ProfileTransferSqlTablePolicy policy, int catalog, long rowOrdinal, long pageOrdinal, long rowId)
        {
            var fields = new List<ProfileTransferSqlField>(policy.Columns.Count);
            foreach (var col in policy.Columns)
            {
                ProfileTransferSqlValue val = col.Disposition switch
                {
                    ProfileTransferSqlDisposition.IntegerObservation =>
                        new(ProfileTransferSqlValueKind.Integer, 1, null, ProfileTransferSqlPresence.Present, col.Disposition),
                    ProfileTransferSqlDisposition.TextObservation =>
                        new(ProfileTransferSqlValueKind.Text, 0, "val-" + col.Name, ProfileTransferSqlPresence.Present, col.Disposition),
                    ProfileTransferSqlDisposition.ClosedStringListJson =>
                        new(ProfileTransferSqlValueKind.ClosedStringListJson, 0, "[\"p@example.com\"]", ProfileTransferSqlPresence.Present, col.Disposition),
                    ProfileTransferSqlDisposition.AuthorityDetailsOmitted or
                    ProfileTransferSqlDisposition.DiagnosticDetailsOmitted or
                    ProfileTransferSqlDisposition.PrivatePathDetailsOmitted =>
                        new(ProfileTransferSqlValueKind.DetailsOmitted, 0, null, ProfileTransferSqlPresence.Present, col.Disposition),
                    ProfileTransferSqlDisposition.AssembledAssetReference or
                    ProfileTransferSqlDisposition.ClassifiedPhotoReference =>
                        new(ProfileTransferSqlValueKind.AssetReference, 0, "asset-photo-01", ProfileTransferSqlPresence.Present, col.Disposition),
                    _ => throw new InvalidOperationException($"Unexpected disposition {col.Disposition} for {col.Name}")
                };
                fields.Add(new ProfileTransferSqlField(col.Name, val));
            }
            return new ProfileTransferSqlArchiveRow(
                policy.Name, policy.SchemaSha256, catalog, pageOrdinal, rowOrdinal, policy.HasSourceRowId ? rowId : null, fields);
        }

        var contactRow = BuildSyntheticRow(contactPolicy, 97, 0, 0, 1);
        var accountRow = BuildSyntheticRow(accountPolicy, 97, 0, 0, 1);

        var contactAnchor = new ProfileTransferPhotoSqlAnchor(contactItemId, 0, 97, 0, 0, 0, contactRow.SourceRowId);
        var accountAnchor = new ProfileTransferPhotoSqlAnchor(accountItemId, 0, 97, 1, 0, 0, accountRow.SourceRowId);
        var docAnchor = new ProfileTransferPhotoDocumentAnchor(
            docItemId, 0, 1, ProfileTransferDocumentRole.Current, 0, ProfileTransferPhotoDocumentCollection.Account, 0);

        var contactNode = new ProfileTransferPhotoSqlRowNode(
            contactAnchor,
            new ProfileTransferItem(contactItemId, ProfileTransferPayloadKind.LogicalMailboxData, 1, 64, rowShaHex),
            contactRow, 1, 1,
            new ProfileTransferPhotoSqlTableDeclaration(contactItemId, 0, 97, 0, "contacts", contactPolicy.SchemaSha256));
        var accountNode = new ProfileTransferPhotoSqlRowNode(
            accountAnchor,
            new ProfileTransferItem(accountItemId, ProfileTransferPayloadKind.LogicalMailboxData, 1, 64, rowShaHex),
            accountRow, 1, 1,
            new ProfileTransferPhotoSqlTableDeclaration(accountItemId, 0, 97, 1, "accounts", accountPolicy.SchemaSha256));
        var docNode = new ProfileTransferPhotoDocumentNode(
            docAnchor,
            new ProfileTransferItem(docItemId, ProfileTransferPayloadKind.PrivateDocumentArchive, 1, 64, rowShaHex),
            ProfileTransferDocumentPresence.Present, 2, ProfileTransferDocumentSourceForm.AuthenticatedEnvelope, 1);

        var materialNode = new ProfileTransferPhotoMaterialNode(
            materialRef,
            new ProfileTransferAssetRecordSummary(
                new ProfileTransferAssetRecordHeader(1, ProfileTransferAssetType.PhotoImage, ProfileTransferAssetReferenceDisposition.Current, 1),
                new ProfileTransferAssetRecordTerminal(1, 256, 1, imageShaHex)),
            ProfileTransferPhotoMaterialKind.AdmittedImage,
            ProfileTransferPhotoObservedMediaType.Png);

        var cached = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var expires = cached.AddDays(90);

        IReadOnlyList<ProfileTransferPhotoArchiveField> fields =
        [
            new("AccountId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "acct-1"),
            new("ProviderProfileId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "gmail"),
            new("ContactId", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "contact-1"),
            new("ExternalUid", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "people/1"),
            new("ContentType", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, "image/png"),
            new("ByteLength", ProfileTransferPhotoFieldKind.Integer, ProfileTransferPhotoPresence.Present, Integer: 256),
            new("CachedAtUtc", ProfileTransferPhotoFieldKind.Timestamp, ProfileTransferPhotoPresence.Present, Timestamp: cached),
            new("ExpiresAtUtc", ProfileTransferPhotoFieldKind.Timestamp, ProfileTransferPhotoPresence.Present, Timestamp: expires),
            new("ContentSha256", ProfileTransferPhotoFieldKind.Text, ProfileTransferPhotoPresence.Present, imageShaHex),
            new("AccountIncarnationId", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
            new("WriterGeneration", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
            new("ProviderPrincipalWitness", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present),
            new("SourcePhotoUri", ProfileTransferPhotoFieldKind.Excluded, ProfileTransferPhotoPresence.Present)
        ];

        var provenance = new ProfileTransferPhotoScopedProvenance(
            ProfileTransferPhotoSourceRole.CurrentPhotoCache,
            ProfileTransferPhotoSourceForm.AuthenticatedEnvelope,
            ProfileTransferPhotoDirectoryForm.CurrentHashedAccount,
            ProfileTransferPhotoResolution.CurrentCachedContact,
            ProfileTransferPhotoAuthentication.AuthenticatedEnvelope,
            ProfileTransferPhotoIntegrity.StoredDigestMatched,
            ProfileTransferPhotoGenerationRelation.ExactObservedWriter,
            ProfileTransferPhotoContextAvailability.CompleteCopiedContext,
            ProfileTransferPhotoSourceUriRedaction.PrivateSourceUriRedacted,
            ProfileTransferPhotoSourceHistoryStatus.NotSourceHistory,
            ProfileTransferPhotoMaterialKind.AdmittedImage,
            ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree,
            selfRef,
            Material: new ProfileTransferPhotoMaterialObservation(materialRef, 256, imageShaHex, ProfileTransferPhotoObservedMediaType.Png),
            ContactSql: contactAnchor,
            AccountSql: accountAnchor,
            AccountDocument: docAnchor);

        var data = new ProfileTransferPhotoScopedArchiveData(ProfileTransferPhotoScopedVariant.PublishedPair, fields, provenance);
        var selfHeader = new ProfileTransferAssetRecordHeader(
            2, ProfileTransferAssetType.AuthenticatedPhotoSidecar, ProfileTransferAssetReferenceDisposition.Historical, 2);
        var graph = new ProfileTransferPhotoArchiveGraph(
            new ProfileTransferPhotoSelfRecordDeclaration(selfRef, selfHeader, ProfileTransferPhotoContentRole.ScopedMetadata),
            material: materialNode,
            sqlRows: [contactNode, accountNode],
            document: docNode);

        await using (var proj = new ProfileTransferDocumentProjection(bodyFailures.Add, retirementFailures.Add, retirementFailures.Add))
        {
            var prep = ProfileTransferPhotoScopedArchiveCodec.PrepareScoped(proj, data, graph, CancellationToken.None, schema: 2);
            var sink = new CopiedMemorySink();
            var written = await ProfileTransferPhotoScopedArchiveCodec.WriteScopedAsync(prep, sink, CancellationToken.None);
            Assert.Equal(prep.MeasuredLength, written);

            var writtenBytes = sink.ToArray();
            var payloadShaHex = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(writtenBytes));
            var chunkCount = (writtenBytes.Length + 65535) / 65536;
            var completedGraph = new ProfileTransferPhotoArchiveGraph(
                graph.Self,
                completedSelf: new ProfileTransferAssetRecordSummary(
                    selfHeader,
                    new ProfileTransferAssetRecordTerminal(selfHeader.RecordOrdinal, writtenBytes.Length, chunkCount, payloadShaHex)),
                material: materialNode,
                sqlRows: [contactNode, accountNode],
                document: docNode);

            var decoded = ProfileTransferPhotoScopedArchiveCodec.DecodeScoped(proj, writtenBytes, completedGraph, CancellationToken.None, schema: 2);
            Assert.Equal(ProfileTransferPhotoPresence.Present, decoded.Fields[12].Presence);
            Assert.Equal(ProfileTransferPhotoSourceUriRedaction.PrivateSourceUriRedacted, decoded.Provenance.SourceUriRedaction);
            Assert.Equal("contacts", completedGraph.SqlRows[0].ProjectedRow.TableName);
            Assert.Equal("accounts", completedGraph.SqlRows[1].ProjectedRow.TableName);

            // Mismatched redaction flag, RootMarker on Scoped, and None MaterialKind with Material must fail closed.
            var badRedaction = new ProfileTransferPhotoScopedArchiveData(
                ProfileTransferPhotoScopedVariant.PublishedPair,
                fields,
                provenance with { SourceUriRedaction = ProfileTransferPhotoSourceUriRedaction.NoNonemptyPrivateUriObserved });
            Assert.Throws<InvalidDataException>(() =>
                ProfileTransferPhotoScopedArchiveCodec.MeasureScoped(badRedaction, graph, CancellationToken.None, schema: 2));

            var badDirectory = new ProfileTransferPhotoScopedArchiveData(
                ProfileTransferPhotoScopedVariant.PublishedPair,
                fields,
                provenance with { DirectoryForm = ProfileTransferPhotoDirectoryForm.RootMarker });
            Assert.Throws<InvalidDataException>(() =>
                ProfileTransferPhotoScopedArchiveCodec.MeasureScoped(badDirectory, graph, CancellationToken.None, schema: 2));

            var badMaterial = new ProfileTransferPhotoScopedArchiveData(
                ProfileTransferPhotoScopedVariant.PublishedPair,
                fields,
                provenance with { MaterialKind = ProfileTransferPhotoMaterialKind.None });
            Assert.Throws<InvalidDataException>(() =>
                ProfileTransferPhotoScopedArchiveCodec.MeasureScoped(badMaterial, graph, CancellationToken.None, schema: 2));
        }

        Assert.Empty(bodyFailures);
        Assert.Empty(retirementFailures);
    }

    [Fact]
    public void L4107_train1_neutral_dark_and_liquid_glass_tokens_have_bounded_neutral_spread_and_no_legacy_blue_slate()
    {
        var themePath = Path.Combine(AppRoot(), "src", "Tapal.UI", "Styles", "TapalTheme.axaml");
        var text = File.ReadAllText(themePath);

        string ExtractHex(string key)
        {
            var m = Regex.Match(text, $@"<SolidColorBrush\s+x:Key=""{Regex.Escape(key)}""\s+Color=""#([0-9A-Fa-f]{{6,8}})""");
            Assert.True(m.Success, $"Missing SolidColorBrush color hex for {key}");
            return m.Groups[1].Value;
        }

        static (int R, int G, int B) ParseRgb(string hex)
        {
            var rgb = hex.Length == 8 ? hex[2..] : hex;
            return (
                int.Parse(rgb[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(rgb.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                int.Parse(rgb.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        string[] neutralDarkKeys =
        [
            "TapalBrushDarkCanvas",
            "TapalBrushDarkSurface",
            "TapalBrushDarkRaised",
            "TapalBrushDarkSubtle",
            "TapalBrushDarkSelected",
            "TapalBrushDarkPressed",
            "TapalBrushLiquidDarkCanvas",
            "TapalBrushLiquidDarkSurface",
            "TapalBrushLiquidDarkRaised",
            "TapalBrushLiquidDarkSubtle"
        ];

        foreach (var key in neutralDarkKeys)
        {
            var (r, g, b) = ParseRgb(ExtractHex(key));
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            Assert.True(max <= 0x45, $"{key} luminance ceiling exceeded: R={r:X2} G={g:X2} B={b:X2}");
            Assert.True(max - min <= 0x16, $"{key} channel spread {max - min} too large for neutral Dark: R={r:X2} G={g:X2} B={b:X2}");
        }

        // White-first Light & HighContrast & Glass structure intact.
        Assert.Equal("FEFEFE", ExtractHex("TapalBrushBrandWhite").ToUpperInvariant());
        Assert.Contains("Grid.AppRoot.DarkTheme", text, StringComparison.Ordinal);
        Assert.Contains("Grid.AppRoot.HighContrast", text, StringComparison.Ordinal);
    }
}
