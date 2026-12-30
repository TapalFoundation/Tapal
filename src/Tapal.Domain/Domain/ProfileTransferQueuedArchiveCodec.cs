using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

/// <summary>Canonical version-one data framing. EOF and closed policy are
/// necessary data checks; they never confirm a stage, origin or physical close.</summary>
public static class ProfileTransferQueuedArchiveCodec
{
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private static bool IsPreservedComposer(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier == ProfileTransferQueuedCarrier.ComposerRecovery &&
        entry.SourceSchemaVersion == ComposerPreservedInputContract.MainDocumentSchemaVersion;

    private static bool IsFutureQueue(ProfileTransferQueuedArchiveEntry entry)=>
        entry.Carrier==ProfileTransferQueuedCarrier.OperationQueue && entry.SourceName=="operation_queue" && entry.SourceSchemaVersion==119;
    private static bool IsCleaningSql(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(entry.SourceSchemaVersion);
    private static bool IsStopRetentionSql(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && StopRetentionAndVcardOriginFormat.IsSourceCatalog(entry.SourceSchemaVersion);
    private static bool IsCurrentActionsSql(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && MailSubscriptionCurrentActionsFormat.IsSourceCatalog(entry.SourceSchemaVersion);
    private static bool IsFrozenCleaningSql(ProfileTransferQueuedArchiveEntry entry) =>
        entry.Carrier!=ProfileTransferQueuedCarrier.ComposerRecovery && MailCleaningCohortStorageFormat.IsSourceCatalog(entry.SourceSchemaVersion);
    private static bool HasSqlTrackedFlag(ProfileTransferQueuedArchiveEntry entry) => IsStopRetentionSql(entry) || IsCurrentActionsSql(entry) || IsFrozenCleaningSql(entry) || IsFutureQueue(entry) || IsCleaningSql(entry);
    public static int PayloadSchemaForComposer(ProfileTransferQueuedArchiveEntry entry)
    {
        if (entry.Carrier != ProfileTransferQueuedCarrier.ComposerRecovery) throw ProfileTransferQueuedPayloadPolicy.Invalid();
        return ProfileTransferQueuedPayloadPolicy.HasManagedComposerReference(entry) ? 9 :
            IsPreservedComposer(entry) ? 8 : entry.UsesTrackedSendSyntax ? 7 : 1;
    }
    public static ReadOnlyMemory<byte> Encode(ProfileTransferQueuedProjection owner,
        ProfileTransferQueuedArchiveEntry entry,CancellationToken token)
    {
        return owner.Run(() =>
        {
            token.ThrowIfCancellationRequested(); ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog, !IsStopRetentionSql(entry) && !IsCurrentActionsSql(entry) && !IsFrozenCleaningSql(entry) && ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion),token:token,cleaningEvidenceFrame:IsCleaningSql(entry),frozenCleaningFrame:IsFrozenCleaningSql(entry),currentActionsFrame:IsCurrentActionsSql(entry),stopRetentionFrame:IsStopRetentionSql(entry));
            long size = 8 + (HasSqlTrackedFlag(entry)?1:0) + 1 + TextSize(entry.SourceName) + TextSize(entry.SourceRole) + 4 + 8 + 8 + 1 + (entry.SourceRowId.HasValue ? 8 : 0) + Size(entry.Content,0) + 1;
            foreach (var payload in entry.Payloads) size = checked(size + 3 + Size(payload.Payload.Content,0));
            if (size > ProfileTransferQueuedPayloadPolicy.MaximumWireBytes) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var bytes = owner.AllocateBytes(checked((int)size)); // Adopt before any fill.
            var writer = new Writer(bytes,token);
            writer.Raw(IsStopRetentionSql(entry)?"TPQA0014"u8:IsCurrentActionsSql(entry)?"TPQA0013"u8:IsFrozenCleaningSql(entry)?"TPQA0012"u8:IsCleaningSql(entry)?"TPQA0011"u8:IsFutureQueue(entry)?"TPQA0010"u8:ProfileTransferQueuedPayloadPolicy.HasManagedComposerReference(entry) ? "TPQA0009"u8 : IsPreservedComposer(entry) ? "TPQA0008"u8 : entry.UsesTrackedSendSyntax ? "TPQA0007"u8 : ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion) ? "TPQA0006"u8 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? "TPQA0005"u8 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? "TPQA0004"u8 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? "TPQA0003"u8 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog ? "TPQA0002"u8 : "TPQA0001"u8); if(HasSqlTrackedFlag(entry))writer.Byte(entry.UsesTrackedSendSyntax?(byte)1:(byte)0); writer.Byte((byte)entry.Carrier);
            writer.Text(entry.SourceName); writer.Text(entry.SourceRole); writer.I32(entry.SourceSchemaVersion);
            writer.I64(entry.PageOrdinal); writer.I64(entry.RowOrdinal); writer.Byte(entry.SourceRowId.HasValue ? (byte)1 : (byte)0);
            if (entry.SourceRowId is { } rowId) writer.I64(rowId);
            writer.Value(entry.Content,0); writer.Byte((byte)entry.Payloads.Count);
            foreach (var payload in entry.Payloads)
            { writer.Byte(payload.Slot); writer.Byte((byte)payload.Payload.Kind); writer.Byte((byte)payload.Payload.Family); writer.Value(payload.Payload.Content,0); }
            if (writer.Position != bytes.Length) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            return (ReadOnlyMemory<byte>)bytes;
        });
    }
    public static ProfileTransferQueuedArchiveEntry Decode(ProfileTransferQueuedProjection owner,
        ReadOnlyMemory<byte> borrowedBytes,CancellationToken token)
    {
        return owner.Run(() =>
        {
            if (borrowedBytes.Length > ProfileTransferQueuedPayloadPolicy.MaximumWireBytes) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var reader = new Reader(borrowedBytes.Span,owner,token);
            var futureQueueFrame=borrowedBytes.Span.StartsWith("TPQA0010"u8);
            var cleaningEvidenceFrame=borrowedBytes.Span.StartsWith("TPQA0011"u8);
            var stopRetentionFrame=borrowedBytes.Span.StartsWith("TPQA0014"u8);
            var currentActionsFrame=borrowedBytes.Span.StartsWith("TPQA0013"u8);
            var frozenCleaningFrame=borrowedBytes.Span.StartsWith("TPQA0012"u8);
            var managedInputFrame = borrowedBytes.Span.StartsWith("TPQA0009"u8);
            var preservedInputFrame = managedInputFrame || borrowedBytes.Span.StartsWith("TPQA0008"u8);
            var trackedSendFrame = borrowedBytes.Span.StartsWith("TPQA0007"u8);
            var graphClaimInstancesFrame = borrowedBytes.Span.StartsWith("TPQA0006"u8);
            var specialFolderPolicyFrame = borrowedBytes.Span.StartsWith("TPQA0005"u8);
            var replyWatchFrame = borrowedBytes.Span.StartsWith("TPQA0004"u8);
            var historicalHeadersFrame = borrowedBytes.Span.StartsWith("TPQA0003"u8);
            var filesCatalogFrame = borrowedBytes.Span.StartsWith("TPQA0002"u8);
            reader.Expect(stopRetentionFrame?"TPQA0014"u8:currentActionsFrame?"TPQA0013"u8:frozenCleaningFrame?"TPQA0012"u8:cleaningEvidenceFrame?"TPQA0011"u8:futureQueueFrame?"TPQA0010"u8:managedInputFrame ? "TPQA0009"u8 : preservedInputFrame ? "TPQA0008"u8 : trackedSendFrame ? "TPQA0007"u8 : graphClaimInstancesFrame ? "TPQA0006"u8 : specialFolderPolicyFrame ? "TPQA0005"u8 : replyWatchFrame ? "TPQA0004"u8 : historicalHeadersFrame ? "TPQA0003"u8 : filesCatalogFrame ? "TPQA0002"u8 : "TPQA0001"u8); var futureFlags=(stopRetentionFrame || currentActionsFrame || frozenCleaningFrame || cleaningEvidenceFrame || futureQueueFrame)?reader.Byte():(byte)0; if(futureFlags>1)throw ProfileTransferQueuedPayloadPolicy.Invalid(); var carrier = (ProfileTransferQueuedCarrier)reader.Byte();
            var source = reader.Text(4096); var role = reader.Text(64); var version = reader.I32();
            // The actual outer frame/catalog pair is checked before content or
            // payload model factories. Old frames never inherit new origin cells.
            if(stopRetentionFrame!=(carrier!=ProfileTransferQueuedCarrier.ComposerRecovery &&
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(version)) ||
                currentActionsFrame!=(carrier!=ProfileTransferQueuedCarrier.ComposerRecovery &&
                MailSubscriptionCurrentActionsFormat.IsSourceCatalog(version)))throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var page = reader.I64(); var ordinal = reader.I64(); var hasRow = reader.Byte();
            if (hasRow > 1) throw ProfileTransferQueuedPayloadPolicy.Invalid(); long? rowId = hasRow == 1 ? reader.I64() : null;
            var content = reader.Value(0); var count = reader.Byte(); if (count > 3) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var payloads = new ProfileTransferQueuedPayloadSlot[count]; byte? previous = null;
            for (var index = 0; index < count; index++)
            {
                var slot = reader.Byte(); if (previous is not null && slot <= previous.Value) throw ProfileTransferQueuedPayloadPolicy.Invalid(); previous = slot;
                var kind = (ProfileTransferQueuedKind)reader.Byte(); var family = (ProfileTransferQueuedFamily)reader.Byte();
                payloads[index] = new(slot,new(kind,family,reader.Value(0)));
            }
            reader.End();
            if (preservedInputFrame != (carrier == ProfileTransferQueuedCarrier.ComposerRecovery &&
                version == ComposerPreservedInputContract.MainDocumentSchemaVersion)) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var entry = new ProfileTransferQueuedArchiveEntry(carrier,source,role,version,page,ordinal,rowId,content,payloads,
                preservedInputFrame ? ProfileTransferQueuedPayloadPolicy.ComposerPayloadSchemaVersion(content,token) is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion : (stopRetentionFrame || currentActionsFrame || frozenCleaningFrame || cleaningEvidenceFrame || futureQueueFrame)?futureFlags==1:trackedSendFrame);
            ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry, filesCatalogFrame, historicalHeadersFrame, replyWatchFrame, specialFolderPolicyFrame, graphClaimInstancesFrame || (futureQueueFrame || trackedSendFrame) && carrier != ProfileTransferQueuedCarrier.ComposerRecovery,token:token,cleaningEvidenceFrame:cleaningEvidenceFrame,frozenCleaningFrame:frozenCleaningFrame,currentActionsFrame:currentActionsFrame,stopRetentionFrame:stopRetentionFrame);
            if(stopRetentionFrame!=IsStopRetentionSql(entry) || currentActionsFrame!=IsCurrentActionsSql(entry) || frozenCleaningFrame!=IsFrozenCleaningSql(entry) || futureQueueFrame!=IsFutureQueue(entry) || cleaningEvidenceFrame!=IsCleaningSql(entry))throw ProfileTransferQueuedPayloadPolicy.Invalid();
            RequireComposerReferenceFrame(entry,managedInputFrame); return entry;
        });
    }
    /// <summary>Composer-only whole-input model capacity, inspected from the
    /// exact completed immutable input before any projection/model factory. The
    /// ordinary 64MiB Encode/Decode contract remains separate and unchanged.
    /// These dimensions admit Tapal-owned payload/reference overlap; they are
    /// not a CLR/GC/JIT or encoding-library heap measurement or a source grant.</summary>
    public readonly record struct ComposerDecodeFootprint(long ModeledBytes,
        long Values, long Fields, long ChildReferences, long Utf16Characters,
        long BinaryBytes, int BinaryBuffers);
    public static ComposerDecodeFootprint InspectComposerDecodeFootprint(ReadOnlySpan<byte> bytes,
        CancellationToken token)
    {
        var scan = new ComposerFootprintReader(bytes, token);
        scan.Header(); scan.End(); return scan.Footprint;
    }
    /// <summary>Separately named input decoder for genuine TPQA0001 Composer
    /// streaming output. It preserves the canonical grammar and policy and uses
    /// a fresh per-tree node counter, as ValidateEntry does. The actual input
    /// owner separately admits the wire and inspected model overlap before this
    /// factory; this data-only decoder does not authenticate or select an item.</summary>
    public static ProfileTransferQueuedArchiveEntry DecodeComposerArchive(
        ProfileTransferQueuedProjection owner, ReadOnlyMemory<byte> borrowedBytes, CancellationToken token)
    {
        return owner.Run(() =>
        {
            var reader = new ComposerReader(borrowedBytes.Span, owner, token);
            var managedInputFrame = borrowedBytes.Span.StartsWith("TPQA0009"u8);
            var preservedInputFrame = managedInputFrame || borrowedBytes.Span.StartsWith("TPQA0008"u8);
            var trackedSendFrame = borrowedBytes.Span.StartsWith("TPQA0007"u8);
            reader.Expect(managedInputFrame ? "TPQA0009"u8 : preservedInputFrame ? "TPQA0008"u8 : trackedSendFrame ? "TPQA0007"u8 : "TPQA0001"u8);
            var carrier = (ProfileTransferQueuedCarrier)reader.Byte();
            if (carrier != ProfileTransferQueuedCarrier.ComposerRecovery) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var source = reader.Text(4096); var role = reader.Text(64); var version = reader.I32();
            var page = reader.I64(); var ordinal = reader.I64(); var hasRow = reader.Byte();
            if (hasRow != 0 || page != 0 || ordinal != 0 ||
                (preservedInputFrame ? version != ComposerPreservedInputContract.MainDocumentSchemaVersion :
                    !ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(version) ||
                    (version is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) != trackedSendFrame)) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var content = reader.Tree(preservedInputFrame ? ProfileTransferQueuedPayloadPolicy.MaximumComposerUtf8Bytes :
                ProfileTransferQueuedPayloadPolicy.MaximumWireBytes); var count = reader.Byte();
            if (count > 3) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var payloads = new ProfileTransferQueuedPayloadSlot[count]; byte? previous = null;
            for (var index = 0; index < count; index++)
            {
                var slot = reader.Byte();
                if (slot is < 1 or > 3 || previous is not null && slot <= previous.Value) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                previous = slot;
                var kind = (ProfileTransferQueuedKind)reader.Byte(); var family = (ProfileTransferQueuedFamily)reader.Byte();
                payloads[index] = new(slot, new(kind, family, reader.Tree()));
            }
            reader.End();
            var entry = new ProfileTransferQueuedArchiveEntry(carrier, source, role, version, page, ordinal, null, content, payloads,
                preservedInputFrame ? ProfileTransferQueuedPayloadPolicy.ComposerPayloadSchemaVersion(content,token) is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion : trackedSendFrame);
            ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry,token:token);
            RequireComposerReferenceFrame(entry,managedInputFrame); return entry;
        });
    }
    // A new marker is required for ref2. Neither an old8/ref2 combination nor
    // a new9/ref1 combination can silently acquire the other's meaning.
    private static void RequireComposerReferenceFrame(ProfileTransferQueuedArchiveEntry entry,bool managedInputFrame)
    {
        if (managedInputFrame != ProfileTransferQueuedPayloadPolicy.HasManagedComposerReference(entry))
            throw ProfileTransferQueuedPayloadPolicy.Invalid();
    }
    private ref struct ComposerFootprintReader(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        private ReadOnlySpan<byte> data = bytes;
        private int position, treeNodes, binaryBuffers, maximumTreeText;
        private int expectedPreservedReferenceSchema, observedPreservedReferenceSchema;
        private long values, fields, childReferences, characters, binaryBytes, treeText, treeBytes;
        // Exact current ForComposer payload-array credit, dependency-pinned
        // separately from this input owner's whole wire/model/reference loan.
        private const long ProjectionArrayCapacity = 768L * 1024 * 1024;
        private void RequireProjectionArrayCapacity(int currentCharacters = 0)
        {
            if (checked(binaryBytes + 2L * currentCharacters) > ProjectionArrayCapacity)
                throw new ProfileTransferQueuedCapacityException();
        }
        internal ComposerDecodeFootprint Footprint
        {
            get
            {
                // Includes the eager 4096-entry invocation backing, projection
                // gate/barrier/one real frame/TCS/cached close and policy/LINQ
                // validation scratch. Dynamic terms admit each node and both
                // collection wrappers, field records, provisional/final arrays,
                // OrderBy keys/maps/backing overlap and buffer close snapshots.
                // Character scratch and immutable strings coexist; binary input
                // and output coexist under the separately admitted wire loan.
                var modeled = checked(262144L + 3L * 4096 * IntPtr.Size +
                    256L * values + 192L * fields + 128L * childReferences +
                    4L * characters + binaryBytes + 256L * binaryBuffers +
                    8L * IntPtr.Size * (childReferences + fields + binaryBuffers + 16));
                return new(modeled, values, fields, childReferences, characters, binaryBytes, binaryBuffers);
            }
        }
        private ReadOnlySpan<byte> Take(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count < 0 || count > data.Length - position) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var result = data.Slice(position, count); position += count; return result;
        }
        private byte Byte() => Take(1)[0];
        private int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        private long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        private int Count(int maximum)
        { var count = I32(); if (count < 0 || count > maximum) throw ProfileTransferQueuedPayloadPolicy.Invalid(); return count; }
        private int Text(int maximum, bool fieldName = false)
        {
            var raw = Take(Count(Array.MaxLength)); var count = Utf8.GetCharCount(raw);
            if (count > maximum || fieldName && count == 0) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            RequireProjectionArrayCapacity(count);
            characters = checked(characters + count); return count;
        }
        internal void Header()
        {
            var magic = Take(8);
            var managedInputFrame = magic.SequenceEqual("TPQA0009"u8);
            var preservedInputFrame = managedInputFrame || magic.SequenceEqual("TPQA0008"u8);
            var trackedSendFrame = magic.SequenceEqual("TPQA0007"u8);
            if ((!preservedInputFrame && !trackedSendFrame && !magic.SequenceEqual("TPQA0001"u8)) || Byte() != (byte)ProfileTransferQueuedCarrier.ComposerRecovery)
                throw ProfileTransferQueuedPayloadPolicy.Invalid();
            if (Text(4096) == 0 || Text(64) == 0) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var version = I32();
            if ((preservedInputFrame ? version != ComposerPreservedInputContract.MainDocumentSchemaVersion :
                    !ComposerPreservedInputContract.IsSupportedPayloadSchemaVersion(version) ||
                    (version is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion) != trackedSendFrame) ||
                I64() != 0 || I64() != 0 || Byte() != 0)
                throw ProfileTransferQueuedPayloadPolicy.Invalid();
            expectedPreservedReferenceSchema = managedInputFrame ? ComposerManagedInputReferenceContract.SchemaVersion :
                preservedInputFrame ? ComposerPreservedInputContract.ReferenceSchemaVersion : 0;
            Tree(preservedInputFrame ? ProfileTransferQueuedPayloadPolicy.MaximumComposerUtf8Bytes :
                ProfileTransferQueuedPayloadPolicy.MaximumWireBytes);
            if (expectedPreservedReferenceSchema != 0 && observedPreservedReferenceSchema != expectedPreservedReferenceSchema)
                throw ProfileTransferQueuedPayloadPolicy.Invalid();
            expectedPreservedReferenceSchema = 0;
            var count = Byte(); if (count > 3) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            childReferences = checked(childReferences + 2L * count); byte previous = 0;
            for (var index = 0; index < count; index++)
            {
                var slot = Byte(); var kind = Byte(); var family = Byte();
                if (slot is < 1 or > 3 || slot <= previous || kind > (byte)ProfileTransferQueuedKind.RemoveLabel ||
                    family > (byte)(trackedSendFrame || preservedInputFrame ? ProfileTransferQueuedFamily.TrackedSend : ProfileTransferQueuedFamily.GraphFlag)) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                previous = slot; Tree();
            }
        }
        private void Tree(int maximumText = ProfileTransferQueuedPayloadPolicy.MaximumWireBytes)
        { treeNodes = 0; treeText = treeBytes = 0; maximumTreeText = maximumText; Value(0,expectedPreservedReferenceSchema == 0 ? 0 : 1); }
        private void Value(int depth,int preservedShape = 0)
        {
            if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth || ++treeNodes > ProfileTransferQueuedPayloadPolicy.MaximumNodes)
                throw ProfileTransferQueuedPayloadPolicy.Invalid();
            values++; var kind = (ProfileTransferQueuedValueKind)Byte();
            if (preservedShape is 1 or 2 && kind != ProfileTransferQueuedValueKind.Object ||
                preservedShape == 3 && kind != ProfileTransferQueuedValueKind.Integer) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            switch (kind)
            {
                case ProfileTransferQueuedValueKind.Null: break;
                case ProfileTransferQueuedValueKind.Text:
                    treeText = checked(treeText + Text(maximumTreeText));
                    if (treeText > maximumTreeText) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                    break;
                case ProfileTransferQueuedValueKind.Integer:
                {
                    var number = I64();
                    if (preservedShape == 3)
                    {
                        if (number != expectedPreservedReferenceSchema) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                        observedPreservedReferenceSchema = expectedPreservedReferenceSchema;
                    }
                    break;
                }
                case ProfileTransferQueuedValueKind.Boolean:
                    if (Byte() > 1) throw ProfileTransferQueuedPayloadPolicy.Invalid(); break;
                case ProfileTransferQueuedValueKind.Bytes:
                {
                    var count = Count(DraftRequestCapture.MaximumAggregateAttachmentBytes); _ = Take(count);
                    treeBytes = checked(treeBytes + count); binaryBytes = checked(binaryBytes + count); binaryBuffers++;
                    RequireProjectionArrayCapacity();
                    if (treeBytes > ProfileTransferQueuedProjection.MaximumBytes) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                    // This is the real finite ForComposer owner slot admission,
                    // preserving a slot for current UTF16 scratch. Valid editor
                    // plus one prepared payload needs at most 512 binary slots.
                    if (binaryBuffers > 2 * DraftRequestCapture.MaximumAttachments + 3) throw new ProfileTransferQueuedCapacityException();
                    break;
                }
                case ProfileTransferQueuedValueKind.List:
                {
                    var count = Count(ProfileTransferQueuedPayloadPolicy.MaximumNodes);
                    if (count > data.Length - position || count > ProfileTransferQueuedPayloadPolicy.MaximumNodes - treeNodes)
                        throw ProfileTransferQueuedPayloadPolicy.Invalid();
                    childReferences = checked(childReferences + count);
                    for (var index = 0; index < count; index++) Value(depth + 1);
                    break;
                }
                case ProfileTransferQueuedValueKind.Object:
                {
                    var count = Count(128);
                    if (count > (data.Length - position) / 6 || count > ProfileTransferQueuedPayloadPolicy.MaximumNodes - treeNodes)
                        throw ProfileTransferQueuedPayloadPolicy.Invalid();
                    fields = checked(fields + count); childReferences = checked(childReferences + count);
                    Span<char> previous = stackalloc char[128]; Span<char> currentName = stackalloc char[128]; var previousLength = -1;
                    for (var index = 0; index < count; index++)
                    {
                        var raw = Take(Count(Array.MaxLength)); var nameLength = Utf8.GetCharCount(raw);
                        if (nameLength is < 1 or > 128) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                        var written = Utf8.GetChars(raw, currentName);
                        if (written != nameLength || previousLength >= 0 && previous[..previousLength].SequenceCompareTo(currentName[..nameLength]) >= 0)
                            throw ProfileTransferQueuedPayloadPolicy.Invalid();
                        RequireProjectionArrayCapacity(nameLength);
                        characters = checked(characters + nameLength); currentName[..nameLength].CopyTo(previous); previousLength = nameLength;
                        var childShape = preservedShape == 1 && currentName[..nameLength].SequenceEqual("preservedinput".AsSpan()) ? 2 :
                            preservedShape == 2 && currentName[..nameLength].SequenceEqual("schemaversion".AsSpan()) ? 3 : 0;
                        Value(depth + 1,childShape);
                    }
                    break;
                }
                default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
            }
        }
        internal void End() { if (position != data.Length) throw ProfileTransferQueuedPayloadPolicy.Invalid(); }
    }
    private ref struct ComposerReader(ReadOnlySpan<byte> bytes, ProfileTransferQueuedProjection owner, CancellationToken token)
    {
        private ReadOnlySpan<byte> data = bytes;
        private int position, nodes, maximumTreeText;
        private ReadOnlySpan<byte> Take(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > data.Length - position) throw ProfileTransferQueuedPayloadPolicy.Invalid(); var result = data.Slice(position, count); position += count; return result; }
        internal byte Byte() => Take(1)[0];
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        private int Count(int maximum) { var count = I32(); if (count < 0 || count > maximum) throw ProfileTransferQueuedPayloadPolicy.Invalid(); return count; }
        internal void Expect(ReadOnlySpan<byte> value) { if (!Take(value.Length).SequenceEqual(value)) throw ProfileTransferQueuedPayloadPolicy.Invalid(); }
        internal void End() { if (position != data.Length) throw ProfileTransferQueuedPayloadPolicy.Invalid(); }
        internal string Text(int maximum)
        {
            var raw = Take(Count(Array.MaxLength)); var count = Utf8.GetCharCount(raw);
            if (count > maximum) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var scratch = owner.AllocateCharacters(count); Exception? first = null; string? known = null;
            try { var written = Utf8.GetChars(raw, scratch); known = new string(scratch, 0, written); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
        }
        internal ProfileTransferQueuedValue Tree(int maximumText = ProfileTransferQueuedPayloadPolicy.MaximumWireBytes)
        { nodes = 0; maximumTreeText = maximumText; return Value(0); }
        private ProfileTransferQueuedValue Value(int depth)
        {
            if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth || ++nodes > ProfileTransferQueuedPayloadPolicy.MaximumNodes) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var kind = (ProfileTransferQueuedValueKind)Byte();
            switch (kind)
            {
                case ProfileTransferQueuedValueKind.Null: return ProfileTransferQueuedValue.Null();
                case ProfileTransferQueuedValueKind.Text: return ProfileTransferQueuedValue.String(Text(maximumTreeText));
                case ProfileTransferQueuedValueKind.Integer: return ProfileTransferQueuedValue.Integer(I64());
                case ProfileTransferQueuedValueKind.Boolean:
                    var boolean = Byte(); if (boolean > 1) throw ProfileTransferQueuedPayloadPolicy.Invalid(); return ProfileTransferQueuedValue.Boolean(boolean == 1);
                case ProfileTransferQueuedValueKind.Bytes:
                    return ProfileTransferQueuedValue.Binary(owner.CopyBytes(Take(Count(DraftRequestCapture.MaximumAggregateAttachmentBytes))));
                case ProfileTransferQueuedValueKind.List:
                {
                    var items = new ProfileTransferQueuedValue[Count(ProfileTransferQueuedPayloadPolicy.MaximumNodes)];
                    for (var index = 0; index < items.Length; index++) items[index] = Value(depth + 1);
                    return ProfileTransferQueuedValue.List(items);
                }
                case ProfileTransferQueuedValueKind.Object:
                {
                    var pairs = new ProfileTransferQueuedField[Count(128)]; string? previous = null;
                    for (var index = 0; index < pairs.Length; index++)
                    {
                        var name = Text(128); if (name.Length == 0 || previous is not null && StringComparer.Ordinal.Compare(previous, name) >= 0) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                        previous = name; pairs[index] = new(name, Value(depth + 1));
                    }
                    return ProfileTransferQueuedValue.Object(pairs);
                }
                default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
            }
        }
    }
    /// <summary>Pure canonical production into an awaited copied-stage sink. The
    /// sink must copy each borrowed chunk into its own preowned buffer before any
    /// SDK write, and retain its actual IO/failed-close debt independently. This
    /// codec neither issues a stage nor flushes, transfers or publishes a file.</summary>
    public static async Task<long> WriteStreamingAsync(ProfileTransferQueuedProjection actualOutputOwner,
        ProfileTransferQueuedArchiveEntry entry,
        Func<ReadOnlyMemory<byte>,CancellationToken,Task> actualCopiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualOutputOwner);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(actualCopiedStageSink);
        long knownLength = 0;
        // The real producer/consumer promise is retained by the existing owner
        // before validation, buffer allocation, callback or any continuation.
        await actualOutputOwner.ConsumeAsync(async () =>
        {
            var writer = actualOutputOwner.Run(() =>
            {
                var expected = Measure(entry,token); // Whole strict UTF8 preflight.
                var chunk = actualOutputOwner.AllocateBytes(ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
                return new StreamingWriter(chunk,actualCopiedStageSink,expected,token);
            });
            await writer.HeaderAsync(IsStopRetentionSql(entry)?StopRetentionAndVcardOriginFormat.QueuedSql:IsCurrentActionsSql(entry)?MailSubscriptionCurrentActionsFormat.QueuedSql:IsFrozenCleaningSql(entry)?MailCleaningCohortStorageFormat.QueuedSql:IsCleaningSql(entry)?MimeCleaningProtectionEvidenceFormat.QueuedSql:IsFutureQueue(entry)?10:ProfileTransferQueuedPayloadPolicy.HasManagedComposerReference(entry) ? 9 : IsPreservedComposer(entry) ? 8 : entry.UsesTrackedSendSyntax ? 7 : ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion) ? 6 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog ? 5 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog ? 4 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog ? 3 : entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog ? 2 : 1).ConfigureAwait(false);
            if(HasSqlTrackedFlag(entry))await writer.ByteAsync(entry.UsesTrackedSendSyntax?(byte)1:(byte)0).ConfigureAwait(false);
            await writer.ByteAsync((byte)entry.Carrier).ConfigureAwait(false);
            await writer.TextAsync(entry.SourceName).ConfigureAwait(false);
            await writer.TextAsync(entry.SourceRole).ConfigureAwait(false);
            await writer.I32Async(entry.SourceSchemaVersion).ConfigureAwait(false);
            await writer.I64Async(entry.PageOrdinal).ConfigureAwait(false);
            await writer.I64Async(entry.RowOrdinal).ConfigureAwait(false);
            await writer.ByteAsync(entry.SourceRowId.HasValue ? (byte)1 : (byte)0).ConfigureAwait(false);
            if (entry.SourceRowId is { } row) await writer.I64Async(row).ConfigureAwait(false);
            await writer.ValueAsync(entry.Content,0).ConfigureAwait(false);
            await writer.ByteAsync((byte)entry.Payloads.Count).ConfigureAwait(false);
            foreach (var payload in entry.Payloads)
            {
                await writer.ByteAsync(payload.Slot).ConfigureAwait(false);
                await writer.ByteAsync((byte)payload.Payload.Kind).ConfigureAwait(false);
                await writer.ByteAsync((byte)payload.Payload.Family).ConfigureAwait(false);
                await writer.ValueAsync(payload.Payload.Content,0).ConfigureAwait(false);
            }
            await writer.FinishAsync().ConfigureAwait(false);
            knownLength = writer.OfferedBytes; // Data only, before any later owner retirement.
        }).ConfigureAwait(false);
        return knownLength;
    }
    /// <summary>Validated canonical byte measurement for an already-owned source.
    /// This pure data result does not issue, create or confirm a stage or file.</summary>
    public static long Measure(ProfileTransferQueuedArchiveEntry entry,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(entry);
        token.ThrowIfCancellationRequested();
        ProfileTransferQueuedPayloadPolicy.ValidateEntry(entry, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.FilesSearchSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.HistoricalHeadersSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.ReplyWatchSourceCatalog, entry.SourceSchemaVersion == ProfileTransferSqlCarrierPolicy.SpecialFolderPolicySourceCatalog, !IsStopRetentionSql(entry) && !IsCurrentActionsSql(entry) && !IsFrozenCleaningSql(entry) && ProfileTransferSqlCarrierPolicy.UsesSqlArchiveSchema6(entry.SourceSchemaVersion),token:token,cleaningEvidenceFrame:IsCleaningSql(entry),frozenCleaningFrame:IsFrozenCleaningSql(entry),currentActionsFrame:IsCurrentActionsSql(entry),stopRetentionFrame:IsStopRetentionSql(entry));
        return MeasureStreaming(entry,token);
    }
    private static long MeasureStreaming(ProfileTransferQueuedArchiveEntry entry,CancellationToken token)
    {
        long length = checked(8 + (HasSqlTrackedFlag(entry)?1:0) + 1 + TextSize(entry.SourceName) + TextSize(entry.SourceRole) +
            4 + 8 + 8 + 1 + (entry.SourceRowId.HasValue ? 8 : 0) + StreamingSize(entry.Content,0,token) + 1);
        foreach (var payload in entry.Payloads) length = checked(length + 3 + StreamingSize(payload.Payload.Content,0,token));
        if (length > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw new ProfileTransferQueuedCapacityException();
        return length;
    }
    private static long StreamingSize(ProfileTransferQueuedValue value,int depth,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth) throw ProfileTransferQueuedPayloadPolicy.Invalid();
        long length = 1;
        switch (value.Kind)
        {
            case ProfileTransferQueuedValueKind.Null: break;
            case ProfileTransferQueuedValueKind.Text: length = checked(length + TextSize(value.Text!)); break;
            case ProfileTransferQueuedValueKind.Integer: length += 8; break;
            case ProfileTransferQueuedValueKind.Boolean: length++; break;
            case ProfileTransferQueuedValueKind.Bytes: length = checked(length + 4L + value.Bytes.Length); break;
            case ProfileTransferQueuedValueKind.List:
                length += 4;
                foreach (var item in value.Items) length = checked(length + StreamingSize(item,depth+1,token));
                break;
            case ProfileTransferQueuedValueKind.Object:
                length += 4;
                foreach (var field in value.Fields) length = checked(length + TextSize(field.Name) + StreamingSize(field.Value,depth+1,token));
                break;
            default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
        }
        return length;
    }
    private sealed class StreamingWriter(byte[] chunk,Func<ReadOnlyMemory<byte>,CancellationToken,Task> sink,
        long expected,CancellationToken token)
    {
        private readonly byte[] buffer = chunk; // Also retained by the actual projection Buffer.
        private readonly Func<ReadOnlyMemory<byte>,CancellationToken,Task> actualSink = sink;
        private readonly long expectedLength = expected;
        private readonly CancellationToken cancellationToken = token;
        private Task? actualSinkTask;
        private int position;
        internal long OfferedBytes { get; private set; }
        private async Task EnsureAsync(int count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (count < 0 || count > buffer.Length) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            if (count > buffer.Length-position) await FlushAsync().ConfigureAwait(false);
        }
        private async Task FlushAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (position == 0) return;
            var count = position;
            // Real copied-stage task held before await. The stage owns its own
            // SDK-facing copy; it must never send this borrowed buffer to IO.
            actualSinkTask = actualSink(buffer.AsMemory(0,count),cancellationToken) ??
                throw new InvalidOperationException("The copied-stage sink did not return its actual producer.");
            await actualSinkTask.ConfigureAwait(false);
            OfferedBytes = checked(OfferedBytes + count);
            position = 0; // Reuse only after the genuine awaited copied consumer.
        }
        internal async Task HeaderAsync(int schema = 1)
        { await EnsureAsync(8).ConfigureAwait(false); (schema==StopRetentionAndVcardOriginFormat.QueuedSql?"TPQA0014"u8:schema==MailSubscriptionCurrentActionsFormat.QueuedSql?"TPQA0013"u8:schema==MailCleaningCohortStorageFormat.QueuedSql?"TPQA0012"u8:schema==MimeCleaningProtectionEvidenceFormat.QueuedSql?"TPQA0011"u8:schema==10?"TPQA0010"u8:schema == 9 ? "TPQA0009"u8 : schema == 8 ? "TPQA0008"u8 : schema == 7 ? "TPQA0007"u8 : schema == 6 ? "TPQA0006"u8 : schema == 5 ? "TPQA0005"u8 : schema == 4 ? "TPQA0004"u8 : schema == 3 ? "TPQA0003"u8 : schema == 2 ? "TPQA0002"u8 : "TPQA0001"u8).CopyTo(buffer.AsSpan(position,8)); position += 8; }
        internal async Task ByteAsync(byte value)
        { await EnsureAsync(1).ConfigureAwait(false); buffer[position++] = value; }
        internal async Task I32Async(int value)
        { await EnsureAsync(4).ConfigureAwait(false); BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(position,4),value); position += 4; }
        internal async Task I64Async(long value)
        { await EnsureAsync(8).ConfigureAwait(false); BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(position,8),value); position += 8; }
        internal async Task RawAsync(ReadOnlyMemory<byte> value)
        {
            var offset = 0;
            while (offset < value.Length)
            {
                await EnsureAsync(1).ConfigureAwait(false);
                var count = Math.Min(value.Length-offset,buffer.Length-position);
                value.Span.Slice(offset,count).CopyTo(buffer.AsSpan(position,count));
                position += count; offset += count;
            }
        }
        internal async Task TextAsync(string value)
        {
            var wholeCount = Utf8.GetByteCount(value);
            await I32Async(wholeCount).ConfigureAwait(false);
            var offset = 0;
            while (offset < value.Length)
            {
                // Strict UTF8 has at most three bytes per UTF16 code unit; a
                // valid surrogate pair uses four across its two units. Never
                // split that pair between independent encoder calls.
                var count = Math.Min(buffer.Length/3,value.Length-offset);
                if (offset+count < value.Length && char.IsHighSurrogate(value[offset+count-1])) count--;
                if (count <= 0) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                var encoded = Utf8.GetByteCount(value.AsSpan(offset,count));
                await EnsureAsync(encoded).ConfigureAwait(false);
                var written = Utf8.GetBytes(value.AsSpan(offset,count),buffer.AsSpan(position,encoded));
                if (written != encoded) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                position += written; offset += count;
            }
        }
        internal async Task ValueAsync(ProfileTransferQueuedValue value,int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            await ByteAsync((byte)value.Kind).ConfigureAwait(false);
            switch (value.Kind)
            {
                case ProfileTransferQueuedValueKind.Null: break;
                case ProfileTransferQueuedValueKind.Text: await TextAsync(value.Text!).ConfigureAwait(false); break;
                case ProfileTransferQueuedValueKind.Integer: await I64Async(value.Number).ConfigureAwait(false); break;
                case ProfileTransferQueuedValueKind.Boolean: await ByteAsync((byte)value.Number).ConfigureAwait(false); break;
                case ProfileTransferQueuedValueKind.Bytes:
                    await I32Async(value.Bytes.Length).ConfigureAwait(false);
                    await RawAsync(value.Bytes).ConfigureAwait(false); break;
                case ProfileTransferQueuedValueKind.List:
                    await I32Async(value.Items.Count).ConfigureAwait(false);
                    foreach (var item in value.Items) await ValueAsync(item,depth+1).ConfigureAwait(false);
                    break;
                case ProfileTransferQueuedValueKind.Object:
                    await I32Async(value.Fields.Count).ConfigureAwait(false);
                    foreach (var field in value.Fields)
                    { await TextAsync(field.Name).ConfigureAwait(false); await ValueAsync(field.Value,depth+1).ConfigureAwait(false); }
                    break;
                default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
            }
        }
        internal async Task FinishAsync()
        {
            await FlushAsync().ConfigureAwait(false);
            if (OfferedBytes != expectedLength) throw ProfileTransferQueuedPayloadPolicy.Invalid();
        }
    }
    private static long TextSize(string value) => checked(4L + Utf8.GetByteCount(value));
    private static long Size(ProfileTransferQueuedValue value,int depth)
    {
        if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth) throw ProfileTransferQueuedPayloadPolicy.Invalid();
        long size = 1;
        switch (value.Kind)
        {
            case ProfileTransferQueuedValueKind.Null: break;
            case ProfileTransferQueuedValueKind.Text: size += TextSize(value.Text!); break;
            case ProfileTransferQueuedValueKind.Integer: size += 8; break;
            case ProfileTransferQueuedValueKind.Boolean: size++; break;
            case ProfileTransferQueuedValueKind.Bytes: size += 4L + value.Bytes.Length; break;
            case ProfileTransferQueuedValueKind.List:
                size += 4; foreach (var item in value.Items) size = checked(size + Size(item,depth+1)); break;
            case ProfileTransferQueuedValueKind.Object:
                size += 4; foreach (var field in value.Fields) size = checked(size + TextSize(field.Name) + Size(field.Value,depth+1)); break;
            default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
        }
        return size;
    }
    private ref struct Writer(Span<byte> bytes,CancellationToken token)
    {
        private Span<byte> data = bytes;
        internal int Position;
        private Span<byte> Take(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > data.Length - Position) throw ProfileTransferQueuedPayloadPolicy.Invalid(); var result = data.Slice(Position,count); Position += count; return result; }
        internal void Raw(ReadOnlySpan<byte> value) => value.CopyTo(Take(value.Length));
        internal void Byte(byte value) => Take(1)[0] = value;
        internal void I32(int value) => BinaryPrimitives.WriteInt32LittleEndian(Take(4),value);
        internal void I64(long value) => BinaryPrimitives.WriteInt64LittleEndian(Take(8),value);
        internal void Text(string value) { var count = Utf8.GetByteCount(value); I32(count); Utf8.GetBytes(value,Take(count)); }
        internal void Value(ProfileTransferQueuedValue value,int depth)
        {
            if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            Byte((byte)value.Kind);
            switch (value.Kind)
            {
                case ProfileTransferQueuedValueKind.Null: break;
                case ProfileTransferQueuedValueKind.Text: Text(value.Text!); break;
                case ProfileTransferQueuedValueKind.Integer: I64(value.Number); break;
                case ProfileTransferQueuedValueKind.Boolean: Byte((byte)value.Number); break;
                case ProfileTransferQueuedValueKind.Bytes: I32(value.Bytes.Length); Raw(value.Bytes.Span); break;
                case ProfileTransferQueuedValueKind.List:
                    I32(value.Items.Count); foreach (var item in value.Items) Value(item,depth+1); break;
                case ProfileTransferQueuedValueKind.Object:
                    I32(value.Fields.Count); foreach (var field in value.Fields) { Text(field.Name); Value(field.Value,depth+1); } break;
                default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
            }
        }
    }
    private ref struct Reader(ReadOnlySpan<byte> bytes,ProfileTransferQueuedProjection owner,CancellationToken token)
    {
        private ReadOnlySpan<byte> data = bytes;
        private int position,nodes;
        private ReadOnlySpan<byte> Take(int count)
        { token.ThrowIfCancellationRequested(); if (count < 0 || count > data.Length - position) throw ProfileTransferQueuedPayloadPolicy.Invalid(); var result = data.Slice(position,count); position += count; return result; }
        internal byte Byte() => Take(1)[0];
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        private int Count(int maximum) { var count = I32(); if (count < 0 || count > maximum) throw ProfileTransferQueuedPayloadPolicy.Invalid(); return count; }
        internal void Expect(ReadOnlySpan<byte> value) { if (!Take(value.Length).SequenceEqual(value)) throw ProfileTransferQueuedPayloadPolicy.Invalid(); }
        internal void End() { if (position != data.Length) throw ProfileTransferQueuedPayloadPolicy.Invalid(); }
        internal string Text(int maximum)
        {
            var raw = Take(Count(ProfileTransferQueuedPayloadPolicy.MaximumWireBytes));
            var count = Utf8.GetCharCount(raw); if (count > maximum) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var scratch = owner.AllocateCharacters(count); Exception? first = null; string? known = null;
            try { var written = Utf8.GetChars(raw,scratch); known = new string(scratch,0,written); }
            catch (Exception error) { first = error; owner.RecordBodyFailure(error); }
            finally { try { owner.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
        }
        internal ProfileTransferQueuedValue Value(int depth)
        {
            if (depth > ProfileTransferQueuedPayloadPolicy.MaximumDepth || ++nodes > ProfileTransferQueuedPayloadPolicy.MaximumNodes) throw ProfileTransferQueuedPayloadPolicy.Invalid();
            var kind = (ProfileTransferQueuedValueKind)Byte();
            switch (kind)
            {
                case ProfileTransferQueuedValueKind.Null: return ProfileTransferQueuedValue.Null();
                case ProfileTransferQueuedValueKind.Text: return ProfileTransferQueuedValue.String(Text(ProfileTransferQueuedPayloadPolicy.MaximumWireBytes));
                case ProfileTransferQueuedValueKind.Integer: return ProfileTransferQueuedValue.Integer(I64());
                case ProfileTransferQueuedValueKind.Boolean:
                    var boolean = Byte(); if (boolean > 1) throw ProfileTransferQueuedPayloadPolicy.Invalid(); return ProfileTransferQueuedValue.Boolean(boolean == 1);
                case ProfileTransferQueuedValueKind.Bytes:
                    return ProfileTransferQueuedValue.Binary(owner.CopyBytes(Take(Count(DraftRequestCapture.MaximumAggregateAttachmentBytes))));
                case ProfileTransferQueuedValueKind.List:
                    var items = new ProfileTransferQueuedValue[Count(ProfileTransferQueuedPayloadPolicy.MaximumNodes)];
                    for (var index = 0; index < items.Length; index++) items[index] = Value(depth+1);
                    return ProfileTransferQueuedValue.List(items);
                case ProfileTransferQueuedValueKind.Object:
                    var fields = new ProfileTransferQueuedField[Count(128)]; string? previous = null;
                    for (var index = 0; index < fields.Length; index++)
                    {
                        var name = Text(128); if (previous is not null && StringComparer.Ordinal.Compare(previous,name) >= 0) throw ProfileTransferQueuedPayloadPolicy.Invalid();
                        previous = name; fields[index] = new(name,Value(depth+1));
                    }
                    return ProfileTransferQueuedValue.Object(fields);
                default: throw ProfileTransferQueuedPayloadPolicy.Invalid();
            }
        }
    }
}
