using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int PhotoIndexBytes = 144;
    private const long PhotoFixedOwnedBytes = 5L * 1024 * 1024 + 256 * 1024 + 2L * (PhotoIndexBytes - 128);
    private PrivateFile? photoContentsFile, photoRecordsFile;
    private long[]? photoPackBases, photoPackCounts;
    private byte[]? photoIndexWrite, photoIndexRead, photoReadBuffer, photoImage;
    private long photoRecords, photoContentBytes, photoRecordStart, photoRecordBytes;
    private int photoActiveItem = -1;
    private ProfileTransferAssetRecordHeader? photoActiveHeader;
    private ProfileTransferPhotoObservedMediaType? photoActiveMedia;
    private Task? photoAppendTask, photoDecodeTask, photoProjectionClose;
    private ProfileTransferDocumentProjection? photoProjection;
    private PhotoMetadataRead? photoBorrow;
    private object? photoSyntax;
    private byte[]? photoLegacyWire;
    private long photoModelCharge, photoSyntaxRecords, photoMaterialBindings;
    private bool photoBindingsComplete = true;
    private bool photoCurrentGraphDeclared;
    private CancellationToken photoValidationToken;

    private void AllocatePhotoControls(int count)
    {
        // PhotoFixedOwnedBytes and two per-item long vectors are separately
        // charged by the genuine Session before these factories.
        photoPackBases = new long[count]; Array.Fill(photoPackBases, -1L);
        photoPackCounts = new long[count];
        photoIndexWrite = new byte[PhotoIndexBytes]; photoIndexRead = new byte[PhotoIndexBytes];
        photoReadBuffer = new byte[65536]; photoImage = new byte[ProfileTransferPhotoScopedArchiveCodec.MaximumImageBytes];
    }
    private void RequirePhotoConsumer()
    {
        owner.RequireExactTypedInput(this);
        if (!ReferenceEquals(current.Value, this) || FirstRetirementFailure is not null || retired) throw Invalid();
    }
    private static bool IsPhotoRoot(ProfileTransferAssetRootKind root) => root is
        ProfileTransferAssetRootKind.ContactPhotoCache or ProfileTransferAssetRootKind.HistoricalRecovery;
    private static bool IsScopedPhotoMetadata(ProfileTransferAssetPackHeader pack, ProfileTransferAssetRecordHeader record) =>
        record.PortableContentSchemaVersion is 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope && ProfileTransferAssetPackCodec.ContentSchemaAllowed(
            pack.Root, record.Type, record.ReferenceDisposition, record.PortableContentSchemaVersion);
    private static bool IsStandalonePhotoMetadata(ProfileTransferAssetPackHeader pack, ProfileTransferAssetRecordHeader record) =>
        pack.Root == ProfileTransferAssetRootKind.ContactPhotoCache && record.Type == ProfileTransferAssetType.AuthenticatedPhotoSidecar &&
            record.PortableContentSchemaVersion == 1;
    // The new sidecar belongs only to the actually retained current 122/123
    // capture. A format label or syntax-only result cannot supply this context.
    private void RequireCurrentActionsPhotoContext(int schema)
    {
        if (schema == StopRetentionAndVcardOriginFormat.PhotoScope)
        {
            if (!StopRetentionAndVcardOriginFormat.IsSourceCatalog(manifest.Source.SchemaCatalogVersion) ||
                observationItem < 0 || observationItem >= manifest.Items.Count ||
                observationSummary is not { } stopObserved ||
                stopObserved.Header.SchemaVersion != manifest.Items[observationItem].PayloadSchemaVersion ||
                !StopRetentionAndVcardOriginFormat.IsCapture(stopObserved.Header.SchemaVersion))
                throw Invalid();
            return;
        }
        if (schema != MailSubscriptionCurrentActionsFormat.PhotoScope) return;
        if (!(MailSubscriptionCurrentActionsFormat.IsSourceCatalog(manifest.Source.SchemaCatalogVersion) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(manifest.Source.SchemaCatalogVersion)) ||
            observationItem < 0 || observationItem >= manifest.Items.Count ||
            observationSummary is not { } observed ||
            observed.Header.SchemaVersion != manifest.Items[observationItem].PayloadSchemaVersion ||
            !ProfileTransferCaptureArchiveCodec.HasSubscriptionCurrentActionsSyntax(observed.Header.SchemaVersion))
            throw Invalid();
    }
    private void BeginPhotoRecord(int item, ProfileTransferAssetPackHeader pack, ProfileTransferAssetRecordHeader record)
    {
        RequirePhotoConsumer();
        RequireCurrentActionsPhotoContext(record.PortableContentSchemaVersion);
        if (!IsPhotoRoot(pack.Root)) throw Invalid();
        if (photoActiveHeader is { } active)
        {
            if (photoActiveItem != item || !ReferenceEquals(active, record)) throw Invalid(); return;
        }
        if (item != currentItem || item < 0 || item >= manifest.Items.Count || record.RecordOrdinal != photoPackCounts![item]) throw Invalid();
        if (photoPackBases![item] < 0) photoPackBases[item] = photoRecords;
        photoActiveItem = item; photoActiveHeader = record; photoRecordBytes = 0; photoActiveMedia = null;
        photoRecordStart = IsScopedPhotoMetadata(pack, record) || IsStandalonePhotoMetadata(pack, record) ? photoContentBytes : -1L;
    }
    private async Task CapturePhotoContentAsync(int item, ProfileTransferAssetPackHeader pack,
        ProfileTransferAssetRecordHeader record, ReadOnlyMemory<byte> actualCopiedContent, CancellationToken token)
    {
        if (!IsPhotoRoot(pack.Root)) return;
        token.ThrowIfCancellationRequested(); BeginPhotoRecord(item, pack, record);
        var next = checked(photoRecordBytes + actualCopiedContent.Length);
        if (pack.Root == ProfileTransferAssetRootKind.ContactPhotoCache && record.Type == ProfileTransferAssetType.PhotoImage)
        {
            if (next > photoImage!.Length) throw Invalid();
            actualCopiedContent.Span.CopyTo(photoImage.AsSpan(checked((int)photoRecordBytes), actualCopiedContent.Length));
        }
        if (photoRecordStart >= 0)
        {
            photoAppendTask = photoContentsFile!.WriteAsync(photoContentBytes, actualCopiedContent);
            await photoAppendTask.ConfigureAwait(false); photoAppendTask = null;
            photoContentBytes = checked(photoContentBytes + actualCopiedContent.Length);
        }
        photoRecordBytes = next;
    }
    private async Task CompletePhotoRecordAsync(int item, ProfileTransferAssetPackHeader pack,
        ProfileTransferAssetRecordSummary actualRecord, ProfileTransferCapturePackTarget actualTarget, CancellationToken token)
    {
        if (!IsPhotoRoot(pack.Root)) return;
        BeginPhotoRecord(item, pack, actualRecord.Header);
        if (actualRecord.Terminal.ActualPlaintextLength != photoRecordBytes || actualTarget.ManifestItemId != manifest.Items[item].ItemId ||
            actualTarget.RecordOrdinal != actualRecord.Header.RecordOrdinal || actualTarget.OperationNamespace != pack.ArchiveOperationNamespace ||
            actualTarget.Root != pack.Root || actualTarget.Type != actualRecord.Header.Type ||
            actualTarget.Schema != actualRecord.Header.PortableContentSchemaVersion || actualTarget.Disposition != actualRecord.Header.ReferenceDisposition ||
            actualTarget.PlaintextLength != actualRecord.Terminal.ActualPlaintextLength ||
            actualTarget.PlaintextSha256 != actualRecord.Terminal.PlaintextSha256) throw Invalid();
        if (pack.Root == ProfileTransferAssetRootKind.ContactPhotoCache && actualRecord.Header.Type == ProfileTransferAssetType.PhotoImage)
        {
            var actualType = ContactPhotoImageAdmission.Admit(photoImage!.AsSpan(0, checked((int)photoRecordBytes)), null);
            photoActiveMedia = actualType switch
            {
                "image/jpeg" => ProfileTransferPhotoObservedMediaType.Jpeg, "image/png" => ProfileTransferPhotoObservedMediaType.Png,
                "image/gif" => ProfileTransferPhotoObservedMediaType.Gif, "image/webp" => ProfileTransferPhotoObservedMediaType.Webp,
                "image/bmp" => ProfileTransferPhotoObservedMediaType.Bmp, _ => throw Invalid()
            };
        }
        var entry = new PhotoRecord(item, actualRecord.Header.RecordOrdinal, actualTarget.TargetOrdinal, pack.Root,
            actualRecord.Header.Type, actualRecord.Header.ReferenceDisposition, actualRecord.Header.PortableContentSchemaVersion,
            actualRecord.Terminal.ActualPlaintextLength, actualRecord.Terminal.ActualContentChunkCount,
            pack.ArchiveOperationNamespace, actualRecord.Terminal.PlaintextSha256, photoRecordStart,
            photoRecordStart >= 0 ? photoRecordBytes : 0, photoActiveMedia, 0, 0);
        var actualSlot = photoRecords;
        await WritePhotoRecordAsync(actualSlot, entry).ConfigureAwait(false);
        photoRecords++; photoPackCounts![item]++;
        try
        {
            if (photoRecordStart >= 0) await ReadPhotoMetadataAsync(actualSlot, entry, token).ConfigureAwait(false);
            else if (pack.Root == ProfileTransferAssetRootKind.HistoricalRecovery || actualRecord.Header.Type != ProfileTransferAssetType.PhotoImage)
                photoBindingsComplete = false;
        }
        catch (Exception error) { Body(error); throw; }
        finally
        {
            await RetirePhotoProjectionAsync().ConfigureAwait(false);
            if (photoModelCharge != 0) { transientMemory = checked(transientMemory - photoModelCharge); photoModelCharge = 0; }
            if (photoActiveHeader?.Type == ProfileTransferAssetType.PhotoImage)
                CryptographicOperations.ZeroMemory(photoImage!.AsSpan(0, checked((int)photoRecordBytes)));
            photoActiveHeader = null; photoActiveItem = -1; photoRecordBytes = 0; photoActiveMedia = null;
        }
        if (pack.Root == ProfileTransferAssetRootKind.HistoricalRecovery) holds |= ProfileTransferRestoreInputHold.HistoricalRelationsNotImplemented;
    }
    private void CompletePhotoPack(int item, ProfileTransferAssetPackSummary actualSummary)
    {
        if (!IsPhotoRoot(actualSummary.Header.Root)) return;
        RequirePhotoConsumer();
        if (photoActiveHeader is not null || photoPackCounts![item] != actualSummary.Terminal.RecordCount) throw Invalid();
    }

    private readonly record struct PhotoRecord(int Item, long Ordinal, long Target, ProfileTransferAssetRootKind Root,
        ProfileTransferAssetType Type, ProfileTransferAssetReferenceDisposition Disposition, int Schema,
        long Length, long Chunks, string Namespace, string Digest, long Offset, long ContentLength,
        ProfileTransferPhotoObservedMediaType? Media, byte ControlKind, byte ControlFormat, byte GraphState = 0,
        int GraphPeerItem = -1, long GraphPeerOrdinal = -1);
    private static void PutPhotoHex(string value, Span<byte> target)
    {
        if (value.Length != 64 || target.Length != 32) throw Invalid();
        for (var i = 0; i < 32; i++) target[i] = (byte)((PhotoNibble(value[2 * i]) << 4) | PhotoNibble(value[2 * i + 1]));
    }
    private static int PhotoNibble(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'f' ? c - 'a' + 10 : throw Invalid();
    private async Task WritePhotoRecordAsync(long slot, PhotoRecord value)
    {
        var bytes = photoIndexWrite!; Array.Clear(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value.Item); BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), value.Ordinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12), value.Target); bytes[20] = (byte)value.Root; bytes[21] = (byte)value.Type;
        bytes[22] = (byte)value.Disposition; bytes[23] = (byte)(value.Media ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), value.Schema); BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(28), value.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(36), value.Chunks); PutPhotoHex(value.Namespace, bytes.AsSpan(44, 32));
        PutPhotoHex(value.Digest, bytes.AsSpan(76, 32)); BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(108), value.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(116), value.ContentLength); bytes[124] = value.ControlKind; bytes[125] = value.ControlFormat; bytes[126] = value.GraphState;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(128), value.GraphPeerItem);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(132), value.GraphPeerOrdinal);
        photoAppendTask = photoRecordsFile!.WriteAsync(checked(slot * PhotoIndexBytes), bytes);
        await photoAppendTask.ConfigureAwait(false); photoAppendTask = null;
    }
    private async Task<PhotoRecord> ReadPhotoRecordAsync(int item, long ordinal)
    {
        RequirePhotoConsumer();
        if (item < 0 || item >= manifest.Items.Count || photoPackBases![item] < 0 || ordinal < 0 || ordinal >= photoPackCounts![item]) throw Invalid();
        var slot = checked(photoPackBases[item] + ordinal); if (slot >= photoRecords) throw Invalid();
        await photoRecordsFile!.ReadAsync(checked(slot * PhotoIndexBytes), photoIndexRead!).ConfigureAwait(false);
        var b = photoIndexRead!;
        var result = new PhotoRecord(BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(4)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(12)), (ProfileTransferAssetRootKind)b[20], (ProfileTransferAssetType)b[21],
            (ProfileTransferAssetReferenceDisposition)b[22], BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(24)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(28)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(36)),
            Convert.ToHexStringLower(b.AsSpan(44, 32)), Convert.ToHexStringLower(b.AsSpan(76, 32)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(108)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(116)),
            b[23] == 0 ? null : (ProfileTransferPhotoObservedMediaType)b[23], b[124], b[125], b[126],
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(128)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(132)));
        if (result.Item != item || result.Ordinal != ordinal || result.Target < 0 || result.Target >= targets ||
            !IsPhotoRoot(result.Root) || !ProfileTransferAssetPackCodec.TypeAllowed(result.Root, result.Type) ||
            !ProfileTransferAssetPackCodec.ContentSchemaAllowed(result.Root, result.Type, result.Disposition, result.Schema) ||
            result.Length < 0 || result.Length > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            result.Chunks < 0 || result.Chunks > ProfileTransferEnvelopeLimits.MaximumChunks ||
            (result.Length == 0) != (result.Chunks == 0) || result.Chunks > result.Length ||
            result.Length > checked(result.Chunks * ProfileTransferAssetPackCodec.ChunkBytes) ||
            result.Offset < -1 || result.ContentLength < 0 || result.Offset == -1 && result.ContentLength != 0 ||
            result.Offset >= 0 && (result.ContentLength != result.Length || checked(result.Offset + result.ContentLength) > photoContentBytes) ||
            result.Media is { } media && !Enum.IsDefined(media) ||
            (result.Root == ProfileTransferAssetRootKind.ContactPhotoCache && result.Type == ProfileTransferAssetType.PhotoImage) != result.Media.HasValue ||
            result.ControlKind > (byte)ProfileTransferPhotoControlKind.AccountPendingMarker || result.ControlFormat > 4 ||
            (result.ControlKind == 0) != (result.ControlFormat == 0) || b[127] != 0 || BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(140)) != 0 ||
            result.GraphState != 0 && (result.Root != ProfileTransferAssetRootKind.ContactPhotoCache ||
                (result.Type == ProfileTransferAssetType.PhotoImage ? result.GraphState != 4 :
                    result.Type != ProfileTransferAssetType.AuthenticatedPhotoSidecar || result.Schema is not (2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) || result.GraphState is not (1 or 2))) ||
            (result.GraphState is 2 or 4 ? result.GraphPeerItem != result.Item || result.GraphPeerOrdinal < 0 ||
                result.GraphPeerOrdinal >= photoPackCounts![result.Item] || result.GraphPeerOrdinal == result.Ordinal :
                result.GraphPeerItem != -1 || result.GraphPeerOrdinal != -1)) throw Invalid();
        RequireCurrentActionsPhotoContext(result.Schema);
        return result;
    }
    private ProfileTransferAssetRecordReference ActualPhotoReference(PhotoRecord value) =>
        new(manifest.Items[value.Item].ItemId, value.Namespace, value.Root, value.Ordinal, value.Type);
    private void AdmitPhotoModel(long actualEncodedLength, bool wholeWire)
    {
        if (photoModelCharge != 0 || actualEncodedLength < 0) throw Invalid();
        // Standalone v1 has no scoped aggregate text ceiling. Its real full
        // wire/string overlap is admitted rather than imposing a new valid-input
        // cap or borrowing the v2 parser's unrelated 768MiB allowance.
        var text = wholeWire ? checked(6 * actualEncodedLength) :
            Math.Min(ProfileTransferPhotoScopedArchiveCodec.MaximumConcurrentTextUtf16Bytes, checked(6 * actualEncodedLength));
        var bytes = checked(text + 256 * 1024 + (4096L + 1024) * IntPtr.Size + (wholeWire ? actualEncodedLength : 0));
        if (bytes > budget.MaximumOwnedMemoryBytes - initialMemory - transientMemory)
            throw new NotSupportedException("The photo metadata exceeds the explicit owned-memory capacity.");
        transientMemory = checked(transientMemory + bytes); photoModelCharge = bytes;
    }
    private async Task ReadPhotoMetadataAsync(long actualSlot, PhotoRecord actualRecord, CancellationToken token)
    {
        RequireCurrentActionsPhotoContext(actualRecord.Schema);
        AdmitPhotoModel(actualRecord.ContentLength, actualRecord.Schema == 1);
        photoProjection = new(Body, Retirement, Retirement);
        photoBorrow = new(this, actualSlot, actualRecord.Offset, actualRecord.ContentLength);
        // The admitted index control is idle until the later material lookup.
        // Read only the framing prefix here, copy its three inert comparisons,
        // then clear it before any command reuses the same owned control.
        var prefix = photoIndexRead!.AsMemory(0, 8);
        await ReadPhotoExactAsync(photoBorrow, prefix, token).ConfigureAwait(false);
        var standalone = prefix.Span.SequenceEqual("TPPH0001"u8);
        var scoped = actualRecord.Schema == 2 ? prefix.Span.SequenceEqual("TPPH0002"u8) :
            actualRecord.Schema == 3 ? prefix.Span.SequenceEqual("TPPH0003"u8) :
            actualRecord.Schema == 4 ? prefix.Span.SequenceEqual("TPPH0004"u8) :
            actualRecord.Schema == 5 && prefix.Span.SequenceEqual("TPPH0005"u8) ||
            actualRecord.Schema == 6 && prefix.Span.SequenceEqual("TPPH0006"u8) ||
            actualRecord.Schema == 7 && prefix.Span.SequenceEqual("TPPH0007"u8) ||
            actualRecord.Schema == 8 && prefix.Span.SequenceEqual("TPPH0008"u8) ||
            actualRecord.Schema == 9 && prefix.Span.SequenceEqual("TPPH0009"u8) ||
            actualRecord.Schema == 10 && prefix.Span.SequenceEqual("TPPH0010"u8) ||
            actualRecord.Schema == 11 && prefix.Span.SequenceEqual("TPPH0011"u8) ||
            actualRecord.Schema == MimeCleaningProtectionEvidenceFormat.PhotoScope && prefix.Span.SequenceEqual("TPPH0012"u8) ||
            actualRecord.Schema == MailCleaningCohortStorageFormat.PhotoScope && prefix.Span.SequenceEqual("TPPH0013"u8) ||
            actualRecord.Schema == MailSubscriptionCurrentActionsFormat.PhotoScope && prefix.Span.SequenceEqual("TPPH0014"u8) ||
            actualRecord.Schema == StopRetentionAndVcardOriginFormat.PhotoScope && prefix.Span.SequenceEqual("TPPH0015"u8);
        var controlMetadata = actualRecord.Schema == 2 && prefix.Span.SequenceEqual("TPPM0001"u8);
        CryptographicOperations.ZeroMemory(prefix.Span);
        photoBorrow.ResetAfterSettledPrefix();
        if (actualRecord.Schema == 1)
        {
            if (!standalone || actualRecord.ContentLength > int.MaxValue) throw Invalid();
            photoLegacyWire = new byte[checked((int)actualRecord.ContentLength)];
            await ReadPhotoExactAsync(photoBorrow, photoLegacyWire, token).ConfigureAwait(false);
            var data = ProfileTransferPhotoArchiveCodec.Decode(photoProjection, photoLegacyWire, token); photoSyntax = data;
            photoSyntaxRecords++; photoBindingsComplete = false; return;
        }
        if (scoped)
        {
            var decode = ProfileTransferPhotoScopedArchiveCodec.ReadScopedSyntaxStreamingAsync(photoProjection, photoBorrow, actualRecord.ContentLength, Retirement, token, actualRecord.Schema);
            photoDecodeTask = decode; var parsed = await decode.ConfigureAwait(false); photoSyntax = parsed;
            if (parsed.EncodedLength != actualRecord.ContentLength || parsed.Data.Provenance.SelfReference != ActualPhotoReference(actualRecord)) throw Invalid();
            await ValidatePhotoMaterialAsync(actualRecord, parsed.Data, token).ConfigureAwait(false);
            await CaptureDocumentPhotoAccountAsync(actualSlot, actualRecord, parsed.Data, token).ConfigureAwait(false);
            if (IsSupportedCurrentPhotoGraph(parsed.Data))
            {
                var target = await ReadTargetAsync(actualRecord.Target).ConfigureAwait(false) as ProfileTransferCapturePackTarget ?? throw Invalid();
                var group = await ReadGroupAsync(target.PayloadGroup).ConfigureAwait(false);
                if (group.SourceRole == ProfileTransferDocumentRole.Current &&
                    families![group.SourceId] == (byte)ProfileTransferCaptureSourceFamily.Photo)
                    await WritePhotoRecordAsync(actualSlot, actualRecord with { GraphState = 1 }).ConfigureAwait(false);
            }
            photoSyntaxRecords++;
        }
        else if (controlMetadata)
        {
            if (actualRecord.Type == ProfileTransferAssetType.AuthenticatedPhotoSidecar) throw Invalid();
            var decode = ProfileTransferPhotoScopedArchiveCodec.ReadControlSyntaxStreamingAsync(photoProjection, photoBorrow, actualRecord.ContentLength, Retirement, token);
            photoDecodeTask = decode; var parsed = await decode.ConfigureAwait(false); photoSyntax = parsed;
            if (parsed.EncodedLength != actualRecord.ContentLength || parsed.Data.Provenance.SelfReference != ActualPhotoReference(actualRecord)) throw Invalid();
            if (parsed.Data.Provenance.RelatedRootControl is { } related)
            {
                var actual = await FindPhotoMaterialAsync(actualRecord, related).ConfigureAwait(false);
                if (actual.ControlKind != (byte)ProfileTransferPhotoControlKind.RootRemovalIntent || actual.ControlFormat is < 1 or > 3) throw Invalid();
            }
            var updated = actualRecord with { ControlKind = (byte)parsed.Data.Provenance.Kind, ControlFormat = (byte)parsed.Data.Provenance.SourceFormat };
            await WritePhotoRecordAsync(actualSlot, updated).ConfigureAwait(false);
            photoSyntaxRecords++; photoBindingsComplete = false;
        }
        else throw Invalid();
        // Supported Current nodes are joined later under the actual TPDD borrower.
        // Every unsupported/unpaired record remains held by the final private-tape scan.
    }
    private async Task ValidatePhotoMaterialAsync(PhotoRecord self, ProfileTransferPhotoScopedArchiveData data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); var p = data.Provenance;
        if (p.MaterialKind == ProfileTransferPhotoMaterialKind.None)
        { photoMaterialBindings++; if (p.HistoryEpisode is not null) photoBindingsComplete = false; return; }
        var reference = p.Material ?? throw Invalid(); var actual = await FindPhotoMaterialAsync(self, reference.Reference).ConfigureAwait(false);
        if (actual.Length != reference.ObservedLength || actual.Digest != reference.ComputedSha256) throw Invalid();
        if (p.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage)
        {
            if (actual.Type != (self.Root == ProfileTransferAssetRootKind.ContactPhotoCache ? ProfileTransferAssetType.PhotoImage : ProfileTransferAssetType.HistoricalBlob) ||
                actual.Length != data.Fields[5].Integer) throw Invalid();
            if (actual.Media is null) { photoBindingsComplete = false; return; }
            if (actual.Media != reference.ObservedMediaType) throw Invalid();
        }
        else if (actual.Type != (self.Root == ProfileTransferAssetRootKind.ContactPhotoCache ?
            ProfileTransferAssetType.RemovalOrHistoricalPhoto : ProfileTransferAssetType.HistoricalBlob) ||
            actual.Disposition != ProfileTransferAssetReferenceDisposition.Historical) throw Invalid();
        photoMaterialBindings++;
        if (p.HistoryEpisode is not null || p.ContactSql?.SourceNamespaceOrdinal > 0 ||
            p.AccountSql?.SourceNamespaceOrdinal > 0) photoBindingsComplete = false;
    }
    private async Task<PhotoRecord> FindPhotoMaterialAsync(PhotoRecord self, ProfileTransferAssetRecordReference requested)
    {
        if (requested.PackItemId != manifest.Items[self.Item].ItemId || requested.ArchiveOperationNamespace != self.Namespace ||
            requested.Root != self.Root || requested.RecordOrdinal >= self.Ordinal || requested.RecordOrdinal < 0) throw Invalid();
        var actual = await ReadPhotoRecordAsync(self.Item, requested.RecordOrdinal).ConfigureAwait(false);
        if (actual.Root != requested.Root || actual.Type != requested.Type || actual.Namespace != requested.ArchiveOperationNamespace) throw Invalid();
        return actual;
    }

    private static bool IsSupportedCurrentPhotoGraph(ProfileTransferPhotoScopedArchiveData data) =>
        data.Variant == ProfileTransferPhotoScopedVariant.PublishedPair && data.Fields[1].Text == "gmail" &&
        data.Provenance.SourceRole == ProfileTransferPhotoSourceRole.CurrentPhotoCache &&
        data.Provenance.SourceForm == ProfileTransferPhotoSourceForm.AuthenticatedEnvelope &&
        data.Provenance.DirectoryForm == ProfileTransferPhotoDirectoryForm.CurrentHashedAccount &&
        (data.Provenance.Resolution == ProfileTransferPhotoResolution.CurrentCachedContact ||
            data.Provenance.Resolution == ProfileTransferPhotoResolution.AuthenticatedMetadataWithoutStoredDigest &&
            data.Provenance.Integrity == ProfileTransferPhotoIntegrity.NoStoredImageDigest &&
            data.Fields[8].Presence is ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null &&
            data.Provenance.ContextAvailability == ProfileTransferPhotoContextAvailability.CompleteCopiedContext &&
            data.Provenance.MaterialKind == ProfileTransferPhotoMaterialKind.AdmittedImage &&
            data.Provenance.ImageAgreement == ProfileTransferPhotoImageAgreement.LengthAndKnownTypeAgree &&
            (data.Provenance.GenerationRelation is ProfileTransferPhotoGenerationRelation.ExactObservedWriter or
                ProfileTransferPhotoGenerationRelation.AdvancedObservedSettings) &&
            data.Provenance.ContactSql is { SourceNamespaceOrdinal: 0 } &&
            data.Provenance.AccountSql is { SourceNamespaceOrdinal: 0 } &&
            data.Provenance.AccountDocument is { SourceNamespaceOrdinal: 0, DefinitionOrdinal: 1,
                DocumentRole: ProfileTransferDocumentRole.Current, SourceOccurrence: 0,
                Collection: ProfileTransferPhotoDocumentCollection.Account } &&
            data.Provenance.HistoryEpisode is null && data.Provenance.RemovalPreimageSql is null &&
            data.Provenance.RemovalIntentSql is null);

    private async Task<(long Offset, long Length)> CopyCompletePhotoSqlRowAsync(Task start,
        ProfileTransferSqlArchiveRow actualRow, CancellationToken token)
    {
        await start.ConfigureAwait(false); RequirePhotoConsumer();
        var projection = sqlProjection ?? throw Invalid();
        if (sqlReadTask is not { IsCompletedSuccessfully: true } || !ReferenceEquals(sqlRecord?.SqlRow, actualRow)) throw Invalid();
        var offset = photoContentBytes;
        // Canonical bytes come from the complete genuine decoder row, not the
        // selected relationship witnesses. Reuse the same codec and private tape.
        var length = await ProfileTransferSqlArchiveCodec.WriteStreamingAsync(projection, actualRow, async (chunk, cancellation) =>
        {
            RequirePhotoConsumer(); cancellation.ThrowIfCancellationRequested();
            if (chunk.Length > photoReadBuffer!.Length) throw Invalid();
            chunk.CopyTo(photoReadBuffer);
            photoAppendTask = photoContentsFile!.WriteAsync(photoContentBytes, photoReadBuffer.AsMemory(0, chunk.Length));
            await photoAppendTask.ConfigureAwait(false); photoAppendTask = null;
            photoContentBytes = checked(photoContentBytes + chunk.Length);
        }, token).ConfigureAwait(false);
        if (length <= 0 || length > ProfileTransferQueuedProjection.MaximumSqlRecordWireBytes ||
            photoContentBytes != checked(offset + length)) throw Invalid();
        return (offset, length);
    }

    private readonly record struct PhotoSqlBoundary(SqlWitness Marker, ProfileTransferCaptureTableObservation Table,
        ProfileTransferCapturePayloadDeclaration Group, ProfileTransferSqlTablePolicy Policy);

    private async Task<PhotoSqlBoundary> RequireCurrentPhotoSqlBoundaryAsync(ProfileTransferPhotoSqlAnchor anchor,
        string tableName, CancellationToken token)
    {
        RequirePhotoConsumer(); token.ThrowIfCancellationRequested();
        var item = ManifestIndex(anchor.ManifestItemId);
        if (anchor.SourceNamespaceOrdinal != 0 || anchor.Catalog != manifest.Source.SchemaCatalogVersion ||
            manifest.Items[item].Kind != ProfileTransferPayloadKind.LogicalMailboxData || sqlTableSlots![item] < 0) throw Invalid();
        var table = await ReadSqlTableObservationAsync(sqlTableSlots[item]).ConfigureAwait(false);
        var group = await ReadGroupAsync(table.PayloadGroup).ConfigureAwait(false);
        var outcome = await ReadSqlOutcomeAsync(table.SourceId).ConfigureAwait(false);
        var selected = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, anchor.Catalog);
        if (selected.Policy.Name != tableName || selected.SourceTableOrdinal != anchor.TableOrdinal ||
            table.SourceTableOrdinal != anchor.TableOrdinal || table.SchemaSha256 != selected.Policy.SchemaSha256 ||
            table.Classification != ProfileLogicalSqlTableClass.Persisted || table.HasRowId != selected.Policy.HasSourceRowId ||
            group.SourceId != table.SourceId || group.ManifestItemId != anchor.ManifestItemId ||
            group.SourceRole != ProfileTransferDocumentRole.Current || RequireSqlPayloadRole(group) != 0 ||
            outcome.ObservedCatalog != anchor.Catalog || outcome.OriginalReadState != (byte)ProfileLogicalSqlReadState.Complete ||
            outcome.OriginalFault is not null || outcome.Commit != ProfileTransferCaptureCommit.OriginalCommitKnown ||
            outcome.FirstFailurePresence != ProfileTransferDocumentExcludedPresence.Absent || outcome.RetirementFailureCount != 0 ||
            anchor.SourceRowOrdinal < 0 || anchor.SourceRowOrdinal >= table.DeliveredRows ||
            anchor.SourcePageOrdinal < 0 || anchor.SourcePageOrdinal >= table.DeliveredPages) throw Invalid();
        var currents = 0; ushort? source = null;
        for (var i = 0; i < mainSqlDeclarationCount; i++)
        {
            token.ThrowIfCancellationRequested();
            var declaration = i == 0 ? mainSqlDeclaration :
                await ReadSyntaxSlotAsync(sqlRelationsFile!, i - 1, sqlRelationControl!).ConfigureAwait(false) as ProfileTransferCaptureSourceDeclaration;
            if (declaration is null || declaration.Family != ProfileTransferCaptureSourceFamily.MailSql ||
                declaration.Capability != ProfileTransferCaptureCapability.Supported || declaration.Policy != ProfileTransferCapturePolicy.InertPayload) throw Invalid();
            if (await ReadSqlSourceRoleAsync(declaration.SourceId, token).ConfigureAwait(false) == ProfileTransferDocumentRole.Current)
            { currents++; source = declaration.SourceId; }
        }
        if (currents != 1 || source != table.SourceId) throw Invalid();
        var locator = new ProfileTransferCaptureLocator(table.SourceId, ProfileTransferCaptureCarrier.Sql,
            table.PayloadGroup, anchor.SourceRowOrdinal, 0, 0, ProfileTransferDocumentRole.Current, 0);
        var marker = await LocateSqlWitnessAsync(locator, -1).ConfigureAwait(false);
        if (marker.Item != item || marker.Known != table.KnownTableId || marker.Catalog != anchor.Catalog ||
            marker.Page != anchor.SourcePageOrdinal || marker.RowId != anchor.SourceRowId || marker.PhotoRowLength <= 0) throw Invalid();
        return new(marker, table, group, selected.Policy);
    }

    private static ProfileTransferAssetRecordSummary ActualPhotoSummary(PhotoRecord record) => new(
        new(record.Ordinal, record.Type, record.Disposition, record.Schema),
        new(record.Ordinal, record.Length, record.Chunks, record.Digest));

    private async Task RequireCurrentPhotoImageAliasAsync(PhotoSqlBoundary contact,
        ProfileTransferSqlArchiveRow actualRow, PhotoRecord image, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var field = SqlFieldIndex(contact.Policy, "photo_uri");
        var locator = new ProfileTransferCaptureLocator(contact.Table.SourceId, ProfileTransferCaptureCarrier.Sql,
            contact.Table.PayloadGroup, contact.Marker.Row, field, 0, ProfileTransferDocumentRole.Current, 0);
        var witness = await LocateSqlWitnessAsync(locator).ConfigureAwait(false);
        if (witness.Kind != (byte)ProfileTransferSqlValueKind.AssetReference ||
            actualRow.Fields[field].Value.Kind != ProfileTransferSqlValueKind.AssetReference) throw Invalid();
        var alias = await ReadPortableSqlAliasAsync(witness).ConfigureAwait(false);
        if (alias.Namespace == 0 || sqlNamespaceSources![alias.Namespace - 1] != contact.Table.SourceId) throw Invalid();
        var definition = await FindSqlAliasAsync(alias.Namespace, alias.Ordinal).ConfigureAwait(false) ?? throw Invalid();
        var target = await ReadTargetAsync(definition.TargetOrdinal).ConfigureAwait(false) as ProfileTransferCapturePackTarget ?? throw Invalid();
        var group = await ReadGroupAsync(target.PayloadGroup).ConfigureAwait(false);
        if (definition.TargetOrdinal != image.Target || target.ManifestItemId != manifest.Items[image.Item].ItemId ||
            target.Root != image.Root || target.RecordOrdinal != image.Ordinal || target.OperationNamespace != image.Namespace ||
            target.Type != image.Type || target.Schema != image.Schema || target.Disposition != image.Disposition ||
            target.PlaintextLength != image.Length || target.PlaintextSha256 != image.Digest ||
            group.GroupKind != ProfileTransferCaptureGroupKind.AssetPack || group.SourceRole != ProfileTransferDocumentRole.Current ||
            families![group.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Photo) throw Invalid();
    }

    private async Task FinishCurrentPhotoGraphsAsync(CancellationToken token)
    {
        RequirePhotoConsumer();
        for (var item = 0; item < manifest.Items.Count; item++)
        {
            if (photoPackBases![item] < 0) continue;
            for (long ordinal = 0; ordinal < photoPackCounts![item]; ordinal++)
            {
                token.ThrowIfCancellationRequested(); var record = await ReadPhotoRecordAsync(item, ordinal).ConfigureAwait(false);
                if (record.Root != ProfileTransferAssetRootKind.ContactPhotoCache ||
                    (record.Type == ProfileTransferAssetType.PhotoImage ? record.GraphState != 4 :
                        record.Type != ProfileTransferAssetType.AuthenticatedPhotoSidecar || record.Schema is not (2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) || record.GraphState != 2))
                { holds |= ProfileTransferRestoreInputHold.PhotoMetadataGraphNotImplemented; continue; }
                var peer = await ReadPhotoRecordAsync(record.GraphPeerItem, record.GraphPeerOrdinal).ConfigureAwait(false);
                if (peer.GraphPeerItem != record.Item || peer.GraphPeerOrdinal != record.Ordinal || peer.Namespace != record.Namespace ||
                    (record.Type == ProfileTransferAssetType.PhotoImage ?
                        peer.Type != ProfileTransferAssetType.AuthenticatedPhotoSidecar || peer.Schema is not (2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or MimeCleaningProtectionEvidenceFormat.PhotoScope or MailCleaningCohortStorageFormat.PhotoScope or MailSubscriptionCurrentActionsFormat.PhotoScope or StopRetentionAndVcardOriginFormat.PhotoScope) || peer.GraphState != 2 || peer.Ordinal <= record.Ordinal :
                        peer.Type != ProfileTransferAssetType.PhotoImage || peer.GraphState != 4 || peer.Ordinal >= record.Ordinal)) throw Invalid();
            }
        }
    }

    private static async Task ReadPhotoExactAsync(PhotoMetadataRead actual, Memory<byte> destination, CancellationToken token)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var n = await actual.ReadCopiedAsync(destination[offset..], token).ConfigureAwait(false);
            if (n <= 0) throw Invalid(); offset += n;
        }
    }
    private async Task RetirePhotoProjectionAsync()
    {
        if (photoDecodeTask is { } decode) try { await decode.ConfigureAwait(false); } catch (Exception) { /* retained bodyA */ }
        if (photoBorrow is { } read)
            try { await read.JoinBorrowedMemoryAsync().ConfigureAwait(false); }
            catch (Exception error) { Retirement(error); throw; }
        if (photoProjection is { } projection)
        {
            photoProjectionClose ??= projection.DisposeAsync().AsTask();
            try { await photoProjectionClose.ConfigureAwait(false); } catch (Exception error) { Retirement(error); throw; }
        }
        if (photoLegacyWire is not null) CryptographicOperations.ZeroMemory(photoLegacyWire);
        photoLegacyWire = null; photoProjection = null; photoProjectionClose = null; photoDecodeTask = null; photoBorrow = null; photoSyntax = null;
    }
    private void RetirePhotoControls()
    {
        if (photoModelCharge != 0) transientMemory = checked(transientMemory - photoModelCharge);
        photoModelCharge = 0;
        if (photoPackBases is not null) Array.Clear(photoPackBases); if (photoPackCounts is not null) Array.Clear(photoPackCounts);
        foreach (var bytes in new[] { photoIndexWrite, photoIndexRead, photoReadBuffer, photoImage })
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        photoPackBases = photoPackCounts = null; photoIndexWrite = photoIndexRead = photoReadBuffer = photoImage = null;
        photoContentsFile = photoRecordsFile = null; photoActiveHeader = null; photoActiveItem = -1;
        photoAppendTask = null; photoRecordStart = photoRecordBytes = 0; photoActiveMedia = null;
    }
    private sealed class PhotoMetadataRead(ProfileTransferRestoreInputSession session, long actualSlot, long offset, long length)
        : IProfileTransferCaptureArchiveCopiedSource
    {
        private long position; private Task? actualRead, join; private bool busy, closing;
        private void Require()
        {
            session.RequirePhotoConsumer();
            if (!ReferenceEquals(session.photoBorrow, this) || actualSlot >= session.photoRecords || offset < 0 ||
                checked(offset + length) > session.photoContentBytes) throw Invalid();
        }
        internal void ResetAfterSettledPrefix()
        { Require(); if (closing || busy || actualRead is { IsCompleted: false }) throw Invalid(); position = 0; }
        public async Task<int> ReadCopiedAsync(Memory<byte> destination, CancellationToken token)
        {
            Require(); token.ThrowIfCancellationRequested(); if (busy || closing || destination.Length == 0) throw Invalid(); busy = true;
            try
            {
                var n = (int)Math.Min(Math.Min(destination.Length, session.photoReadBuffer!.Length), length - position);
                if (n < 0) throw Invalid(); if (n == 0) return 0;
                actualRead = session.photoContentsFile!.ReadAsync(checked(offset + position), session.photoReadBuffer.AsMemory(0, n));
                await actualRead.ConfigureAwait(false); session.photoReadBuffer.AsMemory(0, n).CopyTo(destination); position += n; return n;
            }
            finally { busy = false; }
        }
        public Task JoinBorrowedMemoryAsync() => join ??= JoinAsync();
        private async Task JoinAsync()
        {
            closing = true;
            if (actualRead is { } read) try { await read.ConfigureAwait(false); } catch (Exception) { /* actual native read settled */ }
            if (busy)
            {
                var error = new IOException("The actual photo metadata copy borrower has not settled.");
                session.Retirement(error); throw error;
            }
        }
    }
}
