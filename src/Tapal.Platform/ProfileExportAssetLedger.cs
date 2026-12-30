using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

/// <summary>Four registry-issued private tapes and their real serial borrowers.
/// Closed root/key/locator data never supplies a source read, pack or Prepared.</summary>
public sealed partial class ProfileExportAssetLedger : IAsyncDisposable
{
    // LocalModelDependency remains historical reference data only; matched
    // model content is unsupported under the server/OS-model policy.
    public enum RootKind : byte { ManagedMailboxBlob = 1, ContactPhotoCache, LocalModelDependency, ImportedNotificationSounds, HistoricalRecovery }
    public enum AssetType : byte { Attachment = 1, RawMime, GenericContent, PublicationOrHistoricalBlob, PhotoImage, AuthenticatedPhotoSidecar, RemovalOrHistoricalPhoto, ModelContent, RegistrationFolderDependency, ImportedWave, RecoveryDatabase, RecoveryWal, RecoveryShm, HistoricalBlob, RecoveryMetadata }
    public enum CarrierKind : byte { Sql = 1, Document, Task, Sound }
    public enum Presence : byte { Null = 1, Empty, Value }
    public enum KeyEncoding : byte { None = 0, Utf8, Utf16LittleEndian, Utf16BigEndian, SqlInteger, SqlReal, Blob }
    public enum ParentFamily : byte { Account = 1, Message, Attachment, Contact, Journal, Publication, HistoricalEpisode }
    public readonly record struct SourceSlot(int Ordinal, RootKind Root, CarrierKind Carrier);
    public readonly record struct OccurrenceLayout(SourceSlot Source, AssetType Type, Presence Presence,
        KeyEncoding Encoding, long CarrierOrdinal, int FieldOrdinal, int ElementOrdinal,
        long ExistingAliasOrdinal, long KeyLength, long TupleLength);
    public readonly record struct ParentEdgeData(ParentFamily Family, long ChildLocator, long ParentLocator);

    // Defaults derive from unchanged 10M SQL rows / one 1GiB document source.
    // 11GiB is variable key/typed tuple credit, not a source byte/heap grant.
    public sealed record AssetLedgerBudget(long MaximumSqlRows = 10_000_000,
        long MaximumDocumentLogicalBytes = 1L << 30, long MaximumVariableBytes = 11L << 30,
        long MaximumTypedEdges = 70_000_000)
    {
        internal long SqlOccurrences => checked(2 * MaximumSqlRows);
        internal long MaximumOccurrences => checked(SqlOccurrences + MaximumDocumentLogicalBytes / 2);
        internal long MaximumNonempty => checked(SqlOccurrences + MaximumDocumentLogicalBytes / 3);
        internal long SourceTapeCeiling => checked(48 * MaximumOccurrences + MaximumVariableBytes + 16 * MaximumTypedEdges + 96 * MaximumSqlRows + (4L << 20));
        internal long ReceiptTapeCeiling => checked(32 * MaximumNonempty);
        internal long IndexTapeCeiling => checked(32 * MaximumNonempty);
        internal long SourceScratchCeiling => checked(SourceTapeCeiling + 32 * MaximumNonempty + 8 * MaximumSqlRows);
        // Correlated document presence/nonempty maxima, not their blind sum.
        internal long NativeScratchCeiling => checked(144 * SqlOccurrences + 48 * MaximumDocumentLogicalBytes +
            MaximumVariableBytes + 16 * MaximumTypedEdges + 104 * MaximumSqlRows + (4L << 20));
        internal void Validate()
        {
            if (MaximumSqlRows is < 0 or > 10_000_000 || MaximumDocumentLogicalBytes is < 0 or > (1L << 30) ||
                MaximumVariableBytes is < 0 or > (11L << 30) || MaximumTypedEdges < 0 ||
                MaximumTypedEdges > checked(7 * MaximumSqlRows) || SourceTapeCeiling > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                ReceiptTapeCeiling > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || IndexTapeCeiling > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
                throw Held();
        }
    }

    public readonly struct OccurrenceLocator
    {
        internal readonly ProfileExportAssetLedger? Owner;
        internal readonly long Offset;
        internal OccurrenceLocator(ProfileExportAssetLedger owner, long offset) { Owner = owner; Offset = offset; }
        public long TapeOffset => Offset; // Data only; default/arbitrary owner cannot bind a command.
    }
    public readonly record struct MatchedReceipt(OccurrenceLocator Source, long PackRecordLocator,
        long ObservedPlaintextLength, long MetadataLocator);
    public readonly record struct TapeRecord(OccurrenceLocator Location, OccurrenceLayout? Occurrence, ParentEdgeData? Parent)
    {
        // Additive data member preserves the original constructor/Deconstruct.
        public CapturedParentObservation? Observation { get; init; }
        public CapturedSqlNamespace? SqlNamespace { get; init; }
        public CapturedWriterObservation? Writer { get; init; }
    }
    public readonly record struct CapturedParentObservation(SourceSlot Source, ParentFamily Family,
        long GlobalRow, int TableOrdinal, long SourceRowOrdinal, uint Flags, long ExpectedLength,
        ulong Digest0, ulong Digest1, ulong Digest2, ulong Digest3, int InertState);

    // Closed copied comparison data. Only the genuine Data issuer recognizes
    // its private receiver/copy; these fields grant no Store/key/source access.
    public readonly record struct CapturedWriterObservation(int Catalog,int TableOrdinal,long GlobalRow,long SourceRowOrdinal,
        OccurrenceLocator Spool,OccurrenceLocator Final,int Mode,int Match,int Material);
    private long capturedWriterRecords;
    public readonly record struct SortedRecord(ulong Accelerator, OccurrenceLocator Source, MatchedReceipt? Receipt);
    // Portable relation data only, copied under the real live ledger reader.
    public sealed record PortableMatchedRelation(OccurrenceLayout Occurrence,
        ProfileTransferAssetRecordReference Record, long ObservedPlaintextLength, long MetadataLocator);

    // A source-issued canonical WAV is a separate existing E7 kind9 item. It
    // does not acquire a TPAP root/type or alter any pack-relation constructor.
    public sealed record SoundItemReference(string ItemId, ProfileTransferPayloadKind Kind,
        int PayloadSchemaVersion, long PlaintextLength, string PlaintextSha256, int ItemOrdinal);
    public sealed record PortableSoundMatchedRelation(OccurrenceLayout Occurrence,
        SoundItemReference Item, long MetadataLocator);
    private const byte SoundItemTag = 126;
    private NotificationSoundAssets.ProfileSoundArchiveGroup? soundGroup;
    private readonly NotificationSoundAssets.ProfileSoundCapture.SoundOutput?[] soundOutputs = new NotificationSoundAssets.ProfileSoundCapture.SoundOutput?[8];
    private long physicalSoundReceipts;

    internal void RegisterSoundArchiveGroup(NotificationSoundAssets.ProfileSoundArchiveGroup actual)
    {
        ArgumentNullException.ThrowIfNull(actual); actual.RequireRegistration(this, registry);
        lock (gate)
        {
            if (closing || close is not null || matchesSealed || sealMatches is not null || soundGroup is not null) throw Held();
            soundGroup = actual; // Memory-only, before this group's Stage/native factories.
        }
    }
    internal void RequireSoundNativeAdmission(NotificationSoundAssets.ProfileSoundArchiveGroup actual)
    {
        RequireOutputRegistry(actual.Registry);
        lock (gate)
            if (!ReferenceEquals(soundGroup, actual) || closing || firstBody is not null || firstRetirement is not null ||
                !referencesSealed || !nativePhase || beginNative is not { IsCompletedSuccessfully: true } || matchesSealed ||
                sealMatches is not null || selectedFinal) throw Held();
    }
    /// <summary>Only the exact registered configured Source group's live output
    /// use can bind an occurrence to this same Registry's closed canonical item.</summary>
    public Task AppendSoundMatchedReceiptAsync(OccurrenceLocator source,
        NotificationSoundAssets.ProfileSoundCapture.SoundOutput actualOutput,
        long metadataLocator, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualOutput);
        var group = soundGroup ?? throw Held(); group.RequireCurrentUse(); group.RequireOutput(actualOutput);
        if (!ReferenceEquals(actualOutput.Group, group)) throw Held();
        return group.RunRetainedOutputCommandAsync(
            () => AppendSoundMatchedReceiptCoreAsync(source, actualOutput, metadataLocator, token), token);
    }
    private Task AppendSoundMatchedReceiptCoreAsync(OccurrenceLocator source,
        NotificationSoundAssets.ProfileSoundCapture.SoundOutput actualOutput,
        long metadataLocator, CancellationToken token) => RunCommandAsync(null, null, async frame =>
    {
        ArgumentNullException.ThrowIfNull(actualOutput);
        var group = soundGroup ?? throw Held();
        group.RequireCurrentUse(); group.RequireOutput(actualOutput);
        if (!ReferenceEquals(actualOutput.Group, group) || !nativePhase || matchesSealed || selectedFinal || sealMatches is not null ||
            !ReferenceEquals(source.Owner, this) || source.Offset < 0 || metadataLocator < 0 || receipts >= nonempty) throw Held();
        var known = actualOutput.RequireClosedKnown(registry);
        var layout = await ReadHeaderAsync(source.Offset, headerA.Bytes, token).ConfigureAwait(false);
        if (layout.Presence != Presence.Value || layout.Source.Root != RootKind.ImportedNotificationSounds ||
            layout.Type != AssetType.ImportedWave || layout.Encoding is not (KeyEncoding.Utf8 or KeyEncoding.Utf16LittleEndian or KeyEncoding.Utf16BigEndian)) throw Held();
        if (documentSoundAliases is not null && (layout.Source.Carrier != CarrierKind.Document || layout.ExistingAliasOrdinal != 0 ||
            layout.TupleLength != 64 || metadataLocator != checked(source.Offset + 48 + layout.KeyLength))) throw Held();
        await RequireSoundKeyAsync(source.Offset, layout, actualOutput.ActualSourceLeafName, token).ConfigureAwait(false);
        if (known.ItemOrdinal < 0 || (ulong)known.ItemOrdinal > 0x00ffffffffffffffUL) throw Held();
        var bytes = receiptBuffer.Bytes;
        BinaryPrimitives.WriteInt64LittleEndian(bytes, source.Offset);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), (ulong)SoundItemTag << 56 | ((ulong)known.ItemOrdinal & 0x00ffffffffffffffUL));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), known.PlaintextLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), metadataLocator);
        lock (gate)
        {
            var previous = soundOutputs[actualOutput.Index];
            if (previous is not null && !ReferenceEquals(previous, actualOutput)) throw Held();
            soundOutputs[actualOutput.Index] = actualOutput; // Exact output held before tape effects.
        }
        var actual = PhysicalSpool.AppendAssetTapeAsync(this, selectedPreparation is null ? 1 : selectedReceiptTape, bytes, token);
        frame.Child = actual; await actual.ConfigureAwait(false);
        lock (gate)
        {
            receipts++; physicalSoundReceipts++;
            // A positive DocumentAsset alias exists only after this real receipt
            // append succeeds. Later close B never manufactures another alias.
            documentSoundAliases?.NoteSettled(actualOutput);
        }
        return true;
    }, token);
    private async Task RequireSoundKeyAsync(long source, OccurrenceLayout layout, string exactName, CancellationToken token)
    {
        if (exactName.Length != 51) throw Held();
        var cursor = canonicalA ??= new CanonicalCursor(this, keyA.Bytes);
        cursor.Reset(source, layout); // No Root1 legacy separator normalization.
        for (var i = 0; i < exactName.Length; i++)
            if (await cursor.NextAsync(token).ConfigureAwait(false) != exactName[i]) throw Held();
        if (await cursor.NextAsync(token).ConfigureAwait(false) != -1) throw Held();
    }
    private SoundItemReference RequireSoundItem(int actualItemOrdinal)
    {
        for (var i = 0; i < soundOutputs.Length; i++)
            if (soundOutputs[i] is { } output)
            {
                var actual = output.RequireClosedKnown(registry);
                if (actual.ItemOrdinal == actualItemOrdinal) return actual;
            }
        throw Held();
    }
    private const int Chunk = ProfileTransferEnvelopeLimits.PlaintextChunkBytes, RunRecords = Chunk / 16;
    private readonly object gate = new();
    private readonly ProfileExportOutputRegistry registry;
    private readonly AssetLedgerBudget budget;
    internal ProfileExportReferenceSpool PhysicalSpool { get; }
    private readonly SourceReceiver?[] receivers = new SourceReceiver?[256];
    private int receiverCount;
    private long occurrences, nonempty, sqlOccurrences, documentMinimumBytes, variableBytes, typedEdges, receipts;
    private long capturedParentObservations;
    private long physicalPackReceipts;
    private OccurrenceProducer? activeOccurrence, failedOccurrence;
    private Frame? command, consumer, failedFrame;
    private Task? create, sealReferences, beginNative, sealMatches, close;
    private bool created, referencesSealed, nativePhase, matchesSealed, closing;
    private int sortedTape = 2;
    private Exception? firstBody, firstRetirement;
    private readonly BufferSlot runA = new(Chunk), runB = new(Chunk), readCopy = new(Chunk), writeCopy = new(Chunk);
    private readonly BufferSlot compareA = new(Chunk), compareB = new(Chunk), keyA = new(Chunk), keyB = new(Chunk);
    private readonly BufferSlot headerA = new(48), headerB = new(48), control = new(48), indexA = new(16), indexB = new(16), receiptBuffer = new(32);
    private static readonly AsyncLocal<Frame?> current = new();
    internal sealed class Frame(ProfileExportAssetLedger owner, Frame? parent, bool consumer,
        SourceReceiver? receiver, OccurrenceProducer? occurrence)
    {
        internal readonly ProfileExportAssetLedger Owner = owner;
        internal readonly Frame? Parent = parent;
        internal readonly bool Consumer = consumer;
        internal readonly SourceReceiver? Receiver = receiver;
        internal readonly OccurrenceProducer? Occurrence = occurrence;
        internal bool Active, Retirement, BindSpoolConsumer, SelectedPhase;
        internal Task? Actual, Body, Child;
    }
    private sealed record Admission<T>(Frame Frame, TaskCompletionSource Start, Task<T> Actual);
    internal ProfileExportAssetLedger(ProfileExportOutputRegistry registry, AssetLedgerBudget budget)
    {
        budget.Validate(); this.registry = registry; this.budget = budget;
        PhysicalSpool = new(registry, this, budget); // All four concrete file slots, no factory.
    }

    public Task CreateAsync(CancellationToken token)
    {
        RequireNotCurrentUse();
        try
        {
            Admission<bool> admitted;
            lock (gate)
            {
                if (create is not null) return create;
                admitted = ReserveLocked(false, null, null, async frame =>
                {
                    AllocateBuffers(); var actual = PhysicalSpool.CreateAsync(token); frame.Child = actual;
                    await actual.ConfigureAwait(false); lock (gate) created = true; return true;
                }, token, needsCreated: false); create = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public void RequireOutputRegistry(ProfileExportOutputRegistry actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (!ReferenceEquals(registry, actual)) throw Held();
        registry.RequireExactAssetLedger(this);
    }

    public SourceReceiver ReserveSourceReceiver(ProfileExportOutputRegistry exactOutputRegistry, SourceSlot slot)
    {
        ArgumentNullException.ThrowIfNull(exactOutputRegistry);
        RequireNotCurrentUse();
        if (!ReferenceEquals(registry, exactOutputRegistry)) throw Held();
        registry.RequireAssetLedgerSpool(this, PhysicalSpool);
        return ReserveSourceReceiver(slot);
    }
    public SourceReceiver ReserveSourceReceiver(SourceSlot slot)
    {
        RequireNotCurrentUse();
        try
        {
            ValidateSlot(slot);
            lock (gate)
            {
                if (closing || referencesSealed || sealReferences is not null || firstBody is not null || firstRetirement is not null ||
                    receiverCount >= receivers.Length) throw Held();
                for (var i = 0; i < receiverCount; i++) if (receivers[i]!.Slot.Ordinal == slot.Ordinal) throw Held();
                var actual = new SourceReceiver(this, slot); receivers[receiverCount++] = actual; return actual;
            }
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public sealed class SourceReceiver : IAsyncDisposable
    {
        internal readonly ProfileExportAssetLedger Owner;
        internal readonly SourceSlot Slot;
        internal CapturedSqlNamespace? SqlNamespace;
        public long CapturedSqlRowBase => (SqlNamespace ?? throw Held()).RowBase;
        public long CapturedSqlRowCount => (SqlNamespace ?? throw Held()).Rows; // Copied coordinate only, no source grant.
        public SourceSlot Source => Slot; // Copied coordinate only; no source ownership grant.
        internal OccurrenceProducer? Last;
        internal Exception? Retirement;
        private Task? close;
        private bool closing;
        internal SourceReceiver(ProfileExportAssetLedger owner, SourceSlot slot) { Owner = owner; Slot = slot; }
        public OccurrenceProducer ReserveOccurrence(OccurrenceLayout layout) => Owner.ReserveOccurrence(this, layout);
        public void RequireCapturedWriterDestination(ProfileExportAssetLedger exactLedger,ProfileExportOutputRegistry exactRegistry)
        {
            Owner.RequireOutputRegistry(exactRegistry);
            if (!ReferenceEquals(Owner,exactLedger) || SqlNamespace is not { } actual || actual.MailboxSource != Slot ||
                !Owner.referencesSealed || Owner.firstRetirement is not null) throw Held();
            RequireClosed();
        }
        public Task AppendCapturedSqlNamespaceAsync(SourceReceiver actualPhotoReceiver, ReadOnlyMemory<byte> exactPrefix,
            long capturedRows, long actualAliasGroups, CancellationToken token) =>
            AppendSqlNamespaceAsync(actualPhotoReceiver, exactPrefix, capturedRows, actualAliasGroups, null, token);
        public Task AppendCapturedHistoricalSqlNamespaceAsync(SourceReceiver actualPhotoReceiver, ReadOnlyMemory<byte> exactPrefix,
            long capturedRows, long actualAliasGroups, string exactEpisode, CancellationToken token) =>
            AppendSqlNamespaceAsync(actualPhotoReceiver, exactPrefix, capturedRows, actualAliasGroups, exactEpisode, token);
        private Task AppendSqlNamespaceAsync(SourceReceiver actualPhotoReceiver, ReadOnlyMemory<byte> exactPrefix,
            long capturedRows, long actualAliasGroups, string? episode, CancellationToken token) => Owner.RunCommandAsync(this, null, async _ =>
        {
            Owner.RequireReceiver(actualPhotoReceiver); actualPhotoReceiver.RequireOpen();
            var historical = episode is not null;
            if (SqlNamespace is not null || actualPhotoReceiver.SqlNamespace is not null || Last is not null || actualPhotoReceiver.Last is not null ||
                capturedRows < 0 || capturedRows > Owner.budget.MaximumSqlRows - Owner.capturedSqlRows ||
                actualAliasGroups < 0 || actualAliasGroups > checked(5 * capturedRows) || exactPrefix.Length != 67 ||
                (historical ? Slot.Ordinal < 4 || Slot.Ordinal > 254 || (Slot.Ordinal & 1) != 0 ||
                    Slot.Root != RootKind.HistoricalRecovery || Slot.Carrier != CarrierKind.Sql ||
                    actualPhotoReceiver.Slot != new SourceSlot(Slot.Ordinal + 1, RootKind.ContactPhotoCache, CarrierKind.Sql) ||
                    Owner.capturedSqlNamespace is null : Slot != new SourceSlot(0, RootKind.ManagedMailboxBlob, CarrierKind.Sql) ||
                    actualPhotoReceiver.Slot != new SourceSlot(1, RootKind.ContactPhotoCache, CarrierKind.Sql) ||
                    Owner.capturedSqlNamespace is not null || Owner.capturedSqlRows != 0)) throw Held();
            if (historical)
            {
                // Data's retained metadata issuer validates the authentic name.
                // This closed transport accepts only its bounded ASCII component.
                if (episode!.Length != 60) throw Held();
                foreach (var value in episode) if (value > 127 || value is '/' or '\\' or '\0') throw Held();
                for (var i = 0; i < Owner.receiverCount; i++)
                    if (Owner.receivers[i]!.SqlNamespace?.Episode == episode) throw Held();
            }
            // The added namespace fields/control copies are charged before the
            // original char/string/record factories, including the current route.
            Owner.registry.ReserveCopiedDocumentOwnership(historical ? checked(8192L + 2L * episode!.Length) : 256, historical ? 128 : 8);
            var source = exactPrefix.Span;
            if (source[0] != 'a' || source[1] != '_' || source[66] != '_') throw Held();
            for (var i = 2; i < 66; i++) if (source[i] is not (>= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) throw Held();
            var bytes = Owner.writeCopy.Bytes; Array.Clear(bytes, 0, historical ? 176 : 96);
            bytes[0] = 0xfe; bytes[1] = historical ? (byte)2 : (byte)1;
            bytes[2] = (byte)Slot.Ordinal; bytes[3] = (byte)actualPhotoReceiver.Slot.Ordinal;
            bytes[4] = (byte)Slot.Root; bytes[5] = (byte)actualPhotoReceiver.Slot.Root; bytes[6] = 67;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), capturedRows); BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), actualAliasGroups);
            source.CopyTo(bytes.AsSpan(24, 67));
            var rowBase = Owner.capturedSqlRows;
            if (historical)
            {
                bytes[7] = 60; BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(96), rowBase);
                for (var i = 0; i < 60; i++) bytes[104 + i] = checked((byte)episode![i]);
            }
            // Immutable copied metadata only; the original source retains authority.
            var chars = new char[67]; for (var i = 0; i < 67; i++) chars[i] = (char)source[i];
            var copied = new CapturedSqlNamespace(capturedRows, actualAliasGroups, new string(chars))
            { RowBase = rowBase, Episode = historical ? new string(episode!.AsSpan()) : null,
                MailboxSource = Slot, PhotoSource = actualPhotoReceiver.Slot };
            SqlNamespace = actualPhotoReceiver.SqlNamespace = copied;
            Owner.capturedSqlRows = checked(rowBase + capturedRows);
            if (!historical) { Owner.namespaceMailbox = this; Owner.namespacePhotos = actualPhotoReceiver; Owner.capturedSqlNamespace = copied; }
            await Owner.AppendAsync(0, bytes.AsMemory(0, historical ? 176 : 96), token).ConfigureAwait(false); return true;
        }, token);

        public Task AppendTypedParentAsync(ParentEdgeData edge, CancellationToken token) =>
            Owner.RunCommandAsync(this, null, async frame =>
            {
                lock (Owner.gate)
                {
                    if (closing || Owner.referencesSealed || Owner.sealReferences is not null || Owner.activeOccurrence is not null ||
                        !Enum.IsDefined(edge.Family) || edge.ChildLocator < 0 || edge.ChildLocator >= (1L << 56) ||
                        edge.ParentLocator < 0 || Owner.typedEdges >= Owner.budget.MaximumTypedEdges) throw Held();
                    Owner.typedEdges++;
                }
                var bytes = Owner.control.Bytes;
                bytes[0] = (byte)(0x80 | (byte)edge.Family);
                var child = (ulong)edge.ChildLocator;
                for (var i = 1; i < 8; i++) { bytes[i] = (byte)child; child >>= 8; }
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), edge.ParentLocator);
                var actual = Owner.PhysicalSpool.AppendAssetTapeAsync(Owner, 0, bytes.AsMemory(0, 16), token);
                frame.Child = actual; await actual.ConfigureAwait(false); return true;
            }, token);
        public Task AppendCapturedParentObservationAsync(CapturedParentObservation observation, CancellationToken token) =>
            Owner.RunCommandAsync(this, null, async frame =>
            {
                ValidateObservation(observation);
                lock (Owner.gate)
                {
                    if (closing || Owner.referencesSealed || Owner.sealReferences is not null || Owner.activeOccurrence is not null ||
                        observation.Source != Slot || Owner.capturedParentObservations >= Owner.budget.MaximumSqlRows ||
                        Owner.typedEdges > Owner.budget.MaximumTypedEdges - 5) throw Held();
                    Owner.capturedParentObservations++; Owner.typedEdges = checked(Owner.typedEdges + 5);
                }
                var bytes = Owner.writeCopy.Bytes; bytes.AsSpan(0, 80).Clear();
                bytes[0] = 0xff; bytes[1] = 1; bytes[2] = (byte)Slot.Ordinal;
                bytes[3] = (byte)Slot.Root; bytes[4] = (byte)Slot.Carrier; bytes[5] = (byte)observation.Family;
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), observation.GlobalRow);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), observation.TableOrdinal);
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(20), observation.SourceRowOrdinal);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), observation.Flags);
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(32), observation.ExpectedLength);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40), observation.Digest0);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(48), observation.Digest1);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(56), observation.Digest2);
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(64), observation.Digest3);
                BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(72), observation.InertState);
                var actual = Owner.PhysicalSpool.AppendAssetTapeAsync(Owner, 0, bytes.AsMemory(0, 80), token);
                frame.Child = actual; await actual.ConfigureAwait(false); return true;
            }, token);
        public Task AppendCapturedWriterObservationAsync(CapturedWriterObservation value,OccurrenceProducer actualSpool,OccurrenceProducer actualFinal,CancellationToken token) =>
            Owner.RunCommandAsync(this,null,async frame =>
            {
                if (SqlNamespace is not { } actualNamespace || actualNamespace.MailboxSource != Slot ||
                    (value.Catalog < 97 || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(value.Catalog)) ||
                    value.GlobalRow < actualNamespace.RowBase || value.GlobalRow - actualNamespace.RowBase >= actualNamespace.Rows || value.TableOrdinal < 0 || value.TableOrdinal >= ProfileLogicalSqlLimits.MaximumTables ||
                    value.SourceRowOrdinal < 0 || value.Match is < 1 or > 3 || value.Material is < 0 or > 2 ||
                    value.Match == 1 && (value.Mode is not (0 or 2) || value.Material == 0) ||
                    !ReferenceEquals(value.Spool.Owner,Owner) || !ReferenceEquals(value.Final.Owner,Owner) || value.Spool.Offset == value.Final.Offset) throw Held();
                actualSpool.RequireClosed(); actualFinal.RequireClosed();
                if (!ReferenceEquals(actualSpool.Receiver,this) || !ReferenceEquals(actualFinal.Receiver,this) ||
                    actualSpool.Known is not { } spoolKnown || actualFinal.Known is not { } finalKnown ||
                    spoolKnown.Offset!=value.Spool.Offset || finalKnown.Offset!=value.Final.Offset) throw Held();
                var spool = actualSpool.Layout; var final = actualFinal.Layout;
                var expectedType = actualNamespace.Episode is null ? AssetType.GenericContent : AssetType.HistoricalBlob;
                if (spool.Source != Slot || final.Source != Slot || spool.Type != expectedType || final.Type != expectedType ||
                    spool.CarrierOrdinal != value.GlobalRow || final.CarrierOrdinal != value.GlobalRow || spool.TupleLength != 256 || final.TupleLength != 256) throw Held();
                lock(Owner.gate)
                {
                    if (closing || Owner.referencesSealed || Owner.sealReferences is not null || Owner.activeOccurrence is not null ||
                        Owner.capturedWriterRecords >= Owner.budget.MaximumSqlRows) throw Held();
                    Owner.capturedWriterRecords++;
                }
                var b=Owner.writeCopy.Bytes; b.AsSpan(0,96).Clear(); b[0]=0xfd; b[1]=actualNamespace.Episode is null ? (byte)2 : (byte)3;
                if (actualNamespace.Episode is not null) { b[2]=(byte)Slot.Ordinal; b[3]=(byte)Slot.Root; b[4]=(byte)Slot.Carrier; }
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8),value.Catalog);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12),value.TableOrdinal);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16),value.GlobalRow);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(24),value.SourceRowOrdinal);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(32),value.Spool.Offset);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(40),value.Final.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(48),value.Mode);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(52),value.Match);
                BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(56),value.Material);
                var actual=Owner.PhysicalSpool.AppendAssetTapeAsync(Owner,0,b.AsMemory(0,96),token);
                frame.Child=actual; await actual.ConfigureAwait(false); return true;
            },token);
        public ValueTask DisposeAsync()
        { Owner.RequireNotCurrentUse(); return new(StartClose()); }
        internal Task CloseFromOwner(Frame exact)
        { Owner.RequireActualCloseFrame(exact); return StartClose(); }
        private Task StartClose()
        {
            TaskCompletionSource start; Task actual;
            lock (Owner.gate)
            {
                if (close is not null) return close;
                var child = Last;
                var frame = new Frame(Owner, current.Value, false, this, child) { Retirement = true };
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = Owner.CloseChildActualAsync(frame, start.Task, async () =>
                {
                    if (child is not null)
                    {
                        var retirement = child.CloseFromReceiver(this, frame); frame.Child = retirement;
                        await retirement.ConfigureAwait(false);
                    }
                    if (Retirement is { } error) ExceptionDispatchInfo.Capture(error).Throw();
                });
                frame.Actual = actual; frame.Active = true; closing = true; close = actual;
            }
            start.TrySetResult(); return actual;
        }
        internal void RequireOpen() { if (closing) throw Held(); }
        internal void RequireClosed() { if (close is not { IsCompletedSuccessfully: true } || Retirement is not null) throw Held(); }
    }
    private OccurrenceProducer ReserveOccurrence(SourceReceiver receiver, OccurrenceLayout layout)
    {
        RequireNotCurrentUse();
        try
        {
            ValidateLayout(layout);
            lock (gate)
            {
                RequireReceiver(receiver); receiver.RequireOpen();
                receiver.Last?.RequireClosed();
                if (!created || closing || referencesSealed || sealReferences is not null || firstBody is not null || firstRetirement is not null ||
                    activeOccurrence is not null || command?.Actual is { IsCompleted: false } || consumer?.Actual is { IsCompleted: false } ||
                    layout.Source != receiver.Slot || occurrences >= budget.MaximumOccurrences) throw Held();
                var nextVariable = checked(variableBytes + layout.KeyLength + layout.TupleLength);
                var nextSql = checked(sqlOccurrences + (layout.Source.Carrier == CarrierKind.Sql ? 1 : 0));
                var nextDocument = checked(documentMinimumBytes + (layout.Source.Carrier == CarrierKind.Sql ? 0 : layout.Presence == Presence.Value ? 3 : 2));
                var nextNonempty = checked(nonempty + (layout.Presence == Presence.Value ? 1 : 0));
                if (nextVariable > budget.MaximumVariableBytes || nextSql > budget.SqlOccurrences ||
                    nextDocument > budget.MaximumDocumentLogicalBytes || nextNonempty > budget.MaximumNonempty) throw Held();
                var actual = new OccurrenceProducer(receiver, layout, PhysicalSpool.AssetTapeLength(this, 0));
                // Exact fixed slot before any header/key write; no retained object per successful occurrence.
                activeOccurrence = actual; receiver.Last = actual; occurrences++;
                variableBytes = nextVariable; sqlOccurrences = nextSql; documentMinimumBytes = nextDocument; nonempty = nextNonempty;
                return actual;
            }
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public sealed class OccurrenceProducer : IAsyncDisposable
    {
        internal readonly SourceReceiver Receiver;
        internal readonly OccurrenceLayout Layout;
        internal readonly long Offset;
        internal long KeyWritten, TupleWritten;
        internal ulong Accelerator;
        internal Task? LastActual;
        internal OccurrenceLocator? Known;
        internal Exception? Retirement;
        private Task? header, seal, close;
        private bool closing;
        internal OccurrenceProducer(SourceReceiver receiver, OccurrenceLayout layout, long offset)
        { Receiver = receiver; Layout = layout; Offset = offset; Accelerator = StartAccelerator(layout); }
        public Task CreateAsync(CancellationToken token)
        {
            var owner = Receiver.Owner; owner.RequireNotCurrentUse();
            try
            {
                Admission<bool> admitted;
                lock (owner.gate)
                {
                    if (header is not null) return header;
                    RequireOpen(); admitted = owner.ReserveLocked(false, Receiver, this, async frame =>
                    {
                        EncodeHeader(Layout, owner.control.Bytes);
                        var actual = owner.PhysicalSpool.AppendAssetTapeAsync(owner, 0, owner.control.Bytes.AsMemory(0, 48), token);
                        frame.Child = actual; await actual.ConfigureAwait(false); return true;
                    }, token); LastActual = header = admitted.Actual;
                }
                admitted.Start.TrySetResult(); return admitted.Actual;
            }
            catch (Exception error) { owner.RecordBodyFailure(error); throw; }
        }
        public Task WriteKeyChunkAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token) => WriteAsync(borrowed, false, token);
        public Task WriteTupleChunkAsync(ReadOnlyMemory<byte> borrowed, CancellationToken token) => WriteAsync(borrowed, true, token);
        private Task WriteAsync(ReadOnlyMemory<byte> borrowed, bool tuple, CancellationToken token)
        {
            var owner = Receiver.Owner; owner.RequireNotCurrentUse();
            try
            {
                Admission<bool> admitted;
                lock (owner.gate)
                {
                    RequireOpen(); if (seal is not null || header is not { IsCompletedSuccessfully: true } || borrowed.Length > Chunk ||
                        (tuple ? KeyWritten != Layout.KeyLength || borrowed.Length > Layout.TupleLength - TupleWritten :
                            TupleWritten != 0 || borrowed.Length > Layout.KeyLength - KeyWritten)) throw Held();
                    admitted = owner.ReserveLocked(false, Receiver, this, async frame =>
                    {
                        // Ledger copy then Stage copy: caller memory never reaches SDK.
                        borrowed.Span.CopyTo(owner.writeCopy.Bytes);
                        var actual = owner.PhysicalSpool.AppendAssetTapeAsync(owner, 0, owner.writeCopy.Bytes.AsMemory(0, borrowed.Length), token);
                        frame.Child = actual; await actual.ConfigureAwait(false);
                        lock (owner.gate)
                        {
                            Accelerator = AppendAccelerator(Accelerator, owner.writeCopy.Bytes.AsSpan(0, borrowed.Length));
                            if (tuple) TupleWritten = checked(TupleWritten + borrowed.Length); else KeyWritten = checked(KeyWritten + borrowed.Length);
                        }
                        return true;
                    }, token); LastActual = admitted.Actual;
                }
                admitted.Start.TrySetResult(); return admitted.Actual;
            }
            catch (Exception error) { owner.RecordBodyFailure(error); throw; }
        }
        public Task<OccurrenceLocator> SealAsync(CancellationToken token)
        {
            var owner = Receiver.Owner; owner.RequireNotCurrentUse();
            try
            {
                Admission<OccurrenceLocator> admitted;
                lock (owner.gate)
                {
                    if (seal is Task<OccurrenceLocator> existing) return existing;
                    RequireOpen(); if (header is not { IsCompletedSuccessfully: true } || KeyWritten != Layout.KeyLength || TupleWritten != Layout.TupleLength) throw Held();
                    admitted = owner.ReserveLocked(false, Receiver, this, async frame =>
                    {
                        if (owner.PhysicalSpool.AssetTapeLength(owner, 0) != checked(Offset + 48 + KeyWritten + TupleWritten)) throw Held();
                        if (Layout.Presence == Presence.Value)
                        {
                            EncodeIndex(owner.indexA.Bytes, Accelerator, (ulong)Offset);
                            var actual = owner.PhysicalSpool.AppendAssetTapeAsync(owner, 2, owner.indexA.Bytes, token);
                            frame.Child = actual; await actual.ConfigureAwait(false);
                        }
                        var known = new OccurrenceLocator(owner, Offset); Known = known; return known;
                    }, token); LastActual = seal = admitted.Actual;
                }
                admitted.Start.TrySetResult(); return admitted.Actual;
            }
            catch (Exception error) { owner.RecordBodyFailure(error); throw; }
        }
        private void RequireOpen()
        {
            var owner = Receiver.Owner; owner.RequireReceiver(Receiver); Receiver.RequireOpen();
            if (closing || !ReferenceEquals(owner.activeOccurrence, this) || owner.referencesSealed) throw Held();
        }
        public ValueTask DisposeAsync()
        { Receiver.Owner.RequireNotCurrentUse(); return new(StartClose()); }
        internal Task CloseFromReceiver(SourceReceiver exactReceiver, Frame exactFrame)
        {
            var owner = Receiver.Owner; owner.RequireActualCloseFrame(exactFrame);
            if (!ReferenceEquals(Receiver, exactReceiver) || !ReferenceEquals(exactFrame.Receiver, exactReceiver)) throw Held();
            return StartClose();
        }
        private Task StartClose()
        {
            var owner = Receiver.Owner; TaskCompletionSource start; Task actual;
            lock (owner.gate)
            {
                if (close is not null) return close;
                var last = LastActual;
                var frame = new Frame(owner, current.Value, false, Receiver, this) { Retirement = true };
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = owner.CloseChildActualAsync(frame, start.Task, async () =>
                {
                    if (last is not null) try { await last.ConfigureAwait(false); } catch { /* Stored A is not physical B. */ }
                    if (Retirement is { } error) ExceptionDispatchInfo.Capture(error).Throw();
                    if (Known is null) owner.RecordBodyFailure(Held()); // Incomplete bytes never become a completed record.
                    lock (owner.gate)
                    {
                        if (ReferenceEquals(owner.activeOccurrence, this)) owner.activeOccurrence = null;
                        if (Known is null) owner.failedOccurrence ??= this;
                    }
                });
                frame.Actual = actual; frame.Active = true; closing = true; close = actual;
            }
            start.TrySetResult(); return actual;
        }
        internal void RequireClosed() { if (close is not { IsCompletedSuccessfully: true } || Retirement is not null) throw Held(); }

    }

    private GlobalCapturePhase? globalCapturePhase;

    /// <summary>One retained phase driver for this exact registry and ledger.
    /// It is a coordination lifetime, not source, native, or Prepared authority.</summary>
    public GlobalCapturePhase ReserveGlobalCapturePhase(ProfileExportOutputRegistry actualRegistry)
    {
        RequireNotCurrentUse(); RequireOutputRegistry(actualRegistry);
        lock (gate)
        {
            if (globalCapturePhase is not null || closing || sealReferences is not null || beginNative is not null)
                throw Held();
            return globalCapturePhase = new GlobalCapturePhase(this);
        }
    }

    public sealed class GlobalCapturePhase : IAsyncDisposable
    {
        private readonly ProfileExportAssetLedger owner;
        private readonly object phaseGate = new();
        private Task? references, native, merge, active, close;
        private Task? referenceRunner, materialRunner, mergeRunner, closeRunner;
        private bool closing;
        private ProfileExportOutputRegistry.AssetPackProducer? historicalPack;
        private Exception? firstBody, retirement;
        internal bool HasOwnedHistoricalPack => historicalPack is not null;
        private static readonly AsyncLocal<GlobalCapturePhase?> currentPhase = new();
        internal GlobalCapturePhase(ProfileExportAssetLedger owner) { this.owner = owner; }
        public void RequireLedger(ProfileExportAssetLedger actual, ProfileExportOutputRegistry actualRegistry)
        {
            if (!ReferenceEquals(owner, actual) || !ReferenceEquals(owner.globalCapturePhase, this)) throw Held();
            owner.RequireOutputRegistry(actualRegistry);
        }
        // Freeze the actual historical role before reference seal/index
        // construction; comparison semantics never change under a cached index.
        public void RetainHistoricalMaterialPack(ProfileExportOutputRegistry.AssetPackProducer actualPack)
        {
            ArgumentNullException.ThrowIfNull(actualPack);RequireNotCurrent();
            lock(phaseGate)
            {
                if(closing||historicalPack is not null||references is not null||native is not null||active is not null||firstBody is not null||retirement is not null)throw Held();
                RequireHistoricalPack(actualPack);historicalPack=actualPack;
            }
        }
        private void RequireHistoricalPack(ProfileExportOutputRegistry.AssetPackProducer actualPack)
        {
            if(actualPack.header.Root!=ProfileTransferAssetRootKind.HistoricalRecovery)throw Held();
            _=actualPack.RequireCaptureObservationStage(owner.registry);
        }
        public void RequireMaterialPhase(ProfileExportAssetLedger actual)
        {
            lock (phaseGate)
                if (!ReferenceEquals(actual, owner) || closing || native is not { IsCompletedSuccessfully: true } ||
                    merge is not null || firstBody is not null || retirement is not null) throw Held();
        }
        internal void RequireCurrentMaterialReader(ProfileExportAssetLedger actual)
        {
            RequireMaterialPhase(actual);
            if (!ReferenceEquals(currentPhase.Value, this)) throw Held();
        }
        public Task SealReferencesAndEnterMaterialsAsync(CancellationToken token)
        {
            RequireNotCurrent(); token.ThrowIfCancellationRequested();
            TaskCompletionSource start, completion;
            lock (phaseGate)
            {
                if (references is not null) return references;
                if (closing || active is not null || firstBody is not null || retirement is not null) throw Held();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                references = completion.Task;
                referenceRunner = SealCoreAsync(start.Task, completion, token);
            }
            start.TrySetResult(); return completion.Task;
        }
        private async Task SealCoreAsync(Task start, TaskCompletionSource completion, CancellationToken token)
        {
            var previous = currentPhase.Value; Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); currentPhase.Value = this;
                // The ledger checks every exact receiver's cached physical close;
                // the registry independently checks the actual SQL scratch close.
                // Caller task completion or an observation never supplies either.
                var seal = owner.SealReferencesAsync(token);
                lock (phaseGate) active = seal;
                await seal.ConfigureAwait(false);
                var actual = owner.BeginMatchedReceiptsAsync(token);
                lock (phaseGate) { active = actual; native = actual; }
                await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentPhase.Value = previous; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (phaseGate) active = null;
            }
            // Publish only after this runner has retired its current/active
            // scope. An awaiting continuation may run on a different thread.
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        public Task<T> RunMaterialContributionAsync<T>(Func<LedgerReader, Task<T>> actualBorrower, CancellationToken token) =>
            RunMaterialContributionCoreAsync(actualBorrower, null, token);
        public Task<T> RunHistoricalMaterialContributionAsync<T>(ProfileExportOutputRegistry.AssetPackProducer actualPack,
            Func<LedgerReader, Task<T>> actualBorrower, CancellationToken token) =>
            RunMaterialContributionCoreAsync(actualBorrower, actualPack ?? throw Held(), token);
        private Task<T> RunMaterialContributionCoreAsync<T>(Func<LedgerReader, Task<T>> actualBorrower,
            ProfileExportOutputRegistry.AssetPackProducer? actualPack, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualBorrower); RequireNotCurrent();
            TaskCompletionSource start; Task<T> actual;
            lock (phaseGate)
            {
                RequireMaterialPhase(owner);
                if (active is not null) throw Held();
                if (actualPack is not null)
                {
                    if (!ReferenceEquals(historicalPack,actualPack)) throw Held();
                    RequireHistoricalPack(actualPack);
                }
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = RunMaterialCoreAsync(start.Task, actualBorrower, token);
                active = materialRunner = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<T> RunMaterialCoreAsync<T>(Task start, Func<LedgerReader, Task<T>> borrower, CancellationToken token)
        {
            var previous = currentPhase.Value;
            try
            {
                await start.ConfigureAwait(false); currentPhase.Value = this;
                return await owner.RunRetainedUseAsync(borrower, token).ConfigureAwait(false);
            }
            catch (Exception error) { RecordBody(error); throw; }
            finally { currentPhase.Value = previous; lock (phaseGate) active = null; }
        }
        public Task FinishAllReceiptsAsync(CancellationToken token)
        {
            RequireNotCurrent(); token.ThrowIfCancellationRequested();
            TaskCompletionSource start, completion;
            lock (phaseGate)
            {
                if (merge is not null) return merge;
                RequireMaterialPhase(owner);
                if (active is not null || materialRunner is { IsCompleted: false }) throw Held();
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                merge = completion.Task; mergeRunner = FinishCoreAsync(start.Task, completion, token);
            }
            start.TrySetResult(); return completion.Task;
        }
        private async Task FinishCoreAsync(Task start, TaskCompletionSource completion, CancellationToken token)
        {
            var previous = currentPhase.Value; Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); currentPhase.Value = this;
                if (historicalPack is { } actualPack) _ = actualPack.RequireClosedCaptureObservationPack(owner.registry);
                var actual = owner.RunRetainedUseAsync(async reader =>
                {
                    await reader.PrepareCapturedUnionIndexesAsync(token).ConfigureAwait(false);
                    await reader.FinishCapturedUnionReceiptsAsync(token).ConfigureAwait(false);
                    SortedRecord? pending = null;
                    while ((pending ?? await reader.ReadNextSortedAsync(token).ConfigureAwait(false)) is { } item)
                    {
                        pending = null; if (item.Receipt is not null) throw Held();
                        var next = await reader.ReadNextSortedAsync(token).ConfigureAwait(false);
                        var matched = next is { Receipt: not null } candidate && candidate.Source.TapeOffset == item.Source.TapeOffset;
                        if (!matched)
                        {
                            if (await reader.IsCapturedCurrentMailboxRequirementAsync(item.Source, token).ConfigureAwait(false))
                                throw new InvalidDataException("A captured current SQL content pointer has no actual authenticated native content.");
                            pending = next;
                        }
                    }
                    return true;
                }, token);
                lock (phaseGate) active = actual;
                await actual.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { currentPhase.Value = previous; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (phaseGate) active = null;
            }
            // Publish only after this runner has retired its current/active
            // scope. An awaiting continuation may run on a different thread.
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        private void RecordBody(Exception error)
        {
            if (owner.registry.IsRecordedCaptureRetirement(error)) { RecordRetirement(error); return; }
            lock (phaseGate)
            { if (ReferenceEquals(error, retirement)) return; firstBody ??= error; }
            owner.RecordBodyFailure(error);
        }
        private void RecordRetirement(Exception error)
        { lock (phaseGate) retirement ??= error; owner.RecordRetirementFailure(error); }
        private void RequireNotCurrent()
        {
            if (ReferenceEquals(currentPhase.Value, this)) throw Held();
            owner.RequireNotCurrentUse();
        }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(); TaskCompletionSource start, completion;
            lock (phaseGate)
            {
                if (close is not null) return new(close);
                closing = true; start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task; closeRunner = CloseCoreAsync(start.Task, completion);
            }
            start.TrySetResult(); return new(completion.Task);
        }
        private async Task CloseCoreAsync(Task start, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false);
                foreach (var runner in new[] { referenceRunner, materialRunner, mergeRunner })
                    if (runner is not null) try { await runner.ConfigureAwait(false); } catch { /* Actual raw A was retained. */ }
                owner.RequireCapturedUnionCopiedSettlement();
            }
            catch (Exception error) { first = error; lock (phaseGate) retirement ??= error; owner.RecordRetirementFailure(error); }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
            // Ledger/spool/output are separate retained owners; this child never
            // joins its encompassing capture or disposes those dependencies.
        }
    }

    public Task SealReferencesAsync(CancellationToken token)
    {
        RequireNotCurrentUse();
        try
        {
                Admission<bool> admitted;
            lock (gate)
            {
                if (sealReferences is not null) return sealReferences;
                if (activeOccurrence is not null) throw Held();
                for (var i = 0; i < receiverCount; i++) receivers[i]!.RequireClosed();
                admitted = ReserveLocked(false, null, null, async frame =>
                {
                    await BeginReadAsync(0, token).ConfigureAwait(false);
                    sortedTape = await SortIndexesAsync(2, nonempty, token).ConfigureAwait(false);
                    lock (gate) referencesSealed = true; return true;
                }, token); sealReferences = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public Task BeginMatchedReceiptsAsync(CancellationToken token)
    {
        RequireNotCurrentUse();
        try
        {
                Admission<bool> admitted;
            lock (gate)
            {
                if (beginNative is not null) return beginNative;
                if (!referencesSealed || sealReferences is not { IsCompletedSuccessfully: true }) throw Held();
                admitted = ReserveLocked(false, null, null, frame =>
                {
                    registry.EnterAssetNativePhase(this); lock (gate) nativePhase = true; return Task.FromResult(true);
                }, token); beginNative = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public Task AppendMatchedReceiptAsync(MatchedReceipt receipt, CancellationToken token) => RunCommandAsync(null, null, async frame =>
    {
        if (selectedPreparation is not null || registry.HasAssetPacks || !nativePhase || sealMatches is not null || !ReferenceEquals(receipt.Source.Owner, this) ||
            receipt.Source.Offset < 0 || receipt.PackRecordLocator < 0 || receipt.ObservedPlaintextLength < 0 ||
            receipt.MetadataLocator < 0 || receipts >= nonempty) throw Held();
        var layout = await ReadHeaderAsync(receipt.Source.Offset, headerA.Bytes, token).ConfigureAwait(false);
        if (layout.Presence != Presence.Value || layout.Source.Root == RootKind.LocalModelDependency ||
            layout.Type is AssetType.ModelContent or AssetType.RegistrationFolderDependency) throw Held();
        var bytes = receiptBuffer.Bytes;
        BinaryPrimitives.WriteInt64LittleEndian(bytes, receipt.Source.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), receipt.PackRecordLocator);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), receipt.ObservedPlaintextLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), receipt.MetadataLocator);
        var actual = PhysicalSpool.AppendAssetTapeAsync(this, 1, bytes, token); frame.Child = actual;
        await actual.ConfigureAwait(false); lock (gate) receipts++; return true;
    }, token);
    /// <summary>Only this same Registry's actual closed record can supply the
    /// selected receipt. Locators and returned terminals alone cannot bind it.</summary>
    public Task AppendMatchedReceiptAsync(OccurrenceLocator source,
        ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord,
        long metadataLocator, CancellationToken token) => RunCommandAsync(null, null, async frame =>
    {
        ArgumentNullException.ThrowIfNull(actualRecord);
        if (selectedPreparation is not null || !nativePhase || sealMatches is not null || !ReferenceEquals(source.Owner, this) ||
            source.Offset < 0 || metadataLocator < 0 || receipts >= nonempty) throw Held();
        var known = actualRecord.RequireClosedKnown(registry);
        var reference = actualRecord.Reference;
        var layout = await ReadHeaderAsync(source.Offset, headerA.Bytes, token).ConfigureAwait(false);
        if (layout.Presence != Presence.Value || ToPackRoot(layout.Source.Root) != reference.Root ||
            ToPackType(layout.Type) != reference.Type || known.RecordOrdinal != reference.RecordOrdinal ||
            known.ActualPlaintextLength < 0) throw Held();
        var bytes = receiptBuffer.Bytes;
        BinaryPrimitives.WriteInt64LittleEndian(bytes, source.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8), reference.RecordOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), known.ActualPlaintextLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), metadataLocator);
        var actual = PhysicalSpool.AppendAssetTapeAsync(this, 1, bytes, token); frame.Child = actual;
        await actual.ConfigureAwait(false); lock (gate) { receipts++; physicalPackReceipts++; } return true;
    }, token);
    private static ProfileTransferAssetRootKind ToPackRoot(RootKind root) => root switch
    {
        RootKind.ManagedMailboxBlob => ProfileTransferAssetRootKind.ManagedMailboxBlob,
        RootKind.ContactPhotoCache => ProfileTransferAssetRootKind.ContactPhotoCache,
        RootKind.HistoricalRecovery => ProfileTransferAssetRootKind.HistoricalRecovery,
        _ => throw Held() // No model content or sound pack activation.
    };
    private static ProfileTransferAssetType ToPackType(AssetType type) => type switch
    {
        AssetType.Attachment => ProfileTransferAssetType.Attachment,
        AssetType.RawMime => ProfileTransferAssetType.RawMime,
        AssetType.GenericContent => ProfileTransferAssetType.GenericContent,
        AssetType.PublicationOrHistoricalBlob => ProfileTransferAssetType.PublicationOrHistoricalBlob,
        AssetType.PhotoImage => ProfileTransferAssetType.PhotoImage,
        AssetType.AuthenticatedPhotoSidecar => ProfileTransferAssetType.AuthenticatedPhotoSidecar,
        AssetType.RemovalOrHistoricalPhoto => ProfileTransferAssetType.RemovalOrHistoricalPhoto,
        AssetType.RecoveryDatabase => ProfileTransferAssetType.RecoveryDatabase,
        AssetType.RecoveryWal => ProfileTransferAssetType.RecoveryWal,
        AssetType.RecoveryShm => ProfileTransferAssetType.RecoveryShm,
        AssetType.HistoricalBlob => ProfileTransferAssetType.HistoricalBlob,
        AssetType.RecoveryMetadata => ProfileTransferAssetType.RecoveryMetadata,
        _ => throw Held()
    };

    public Task SealMatchedReceiptsAsync(CancellationToken token)
    {
        RequireNotCurrentUse();
        try
        {
                Admission<bool> admitted;
            lock (gate)
            {
                if (selectedPreparation is not null) throw Held();
                if (sealMatches is not null) return sealMatches;
                if (!nativePhase) throw Held();
                admitted = ReserveLocked(false, null, null, async frame =>
                {
                    await BeginReadAsync(1, token).ConfigureAwait(false);
                    var target = 5 - sortedTape;
                    await ResetIndexAsync(target, token).ConfigureAwait(false);
                    var sourceBytes = checked(nonempty * 16);
                    for (long offset = 0; offset < sourceBytes;)
                    {
                        var count = (int)Math.Min(Chunk, sourceBytes - offset);
                        await ReadFullyAsync(sortedTape, offset, readCopy.Bytes.AsMemory(0, count), token).ConfigureAwait(false);
                        await AppendAsync(target, readCopy.Bytes.AsMemory(0, count), token).ConfigureAwait(false); offset += count;
                    }
                    for (long index = 0; index < receipts; index++)
                    {
                        token.ThrowIfCancellationRequested(); var offset = checked(index * 32);
                        await ReadFullyAsync(1, offset, receiptBuffer.Bytes, token).ConfigureAwait(false);
                        var source = BinaryPrimitives.ReadInt64LittleEndian(receiptBuffer.Bytes);
                        var accelerator = await ComputeSourceAcceleratorAsync(source, token).ConfigureAwait(false);
                        EncodeIndex(indexA.Bytes, accelerator, (ulong)offset | (1UL << 63));
                        await AppendAsync(target, indexA.Bytes, token).ConfigureAwait(false);
                    }
                    sortedTape = await SortIndexesAsync(target, checked(nonempty + receipts), token).ConfigureAwait(false);
                    lock (gate) matchesSealed = true; return true;
                }, token); sealMatches = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }

    /// <summary>The actual borrower owns a live frame before observing private data.
    /// No raw stream is returned; caller destinations receive copied bytes only.</summary>
    public Task<T> RunRetainedUseAsync<T>(Func<LedgerReader, Task<T>> actualBorrower, CancellationToken token)
    {
        RequireNotCurrentUse();
        try
        {
            ArgumentNullException.ThrowIfNull(actualBorrower); Admission<T> admitted;
            lock (gate)
            {
                if (!referencesSealed || activeOccurrence is not null) throw Held();
                admitted = ReserveLocked(true, null, null, frame => actualBorrower(new LedgerReader(this, frame)), token);
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    public sealed partial class LedgerReader
    {
        private readonly ProfileExportAssetLedger owner;
        private readonly Frame frame;
        private long sourceOffset, indexOffset;
        internal LedgerReader(ProfileExportAssetLedger owner, Frame frame) { this.owner = owner; this.frame = frame; }
        private void RequireCurrent()
        {
            for (var actual = current.Value; actual is not null; actual = actual.Parent)
                if (ReferenceEquals(actual, frame) && actual.Active && actual.Consumer) return;
            throw Held();
        }
        public Task<TapeRecord?> ReadNextSourceAsync(CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync<TapeRecord?>(null, null, async _ =>
            {
                var length = owner.PhysicalSpool.AssetTapeLength(owner, 0);
                if (sourceOffset == length) { await owner.RequireEofAsync(0, length, token).ConfigureAwait(false); return null; }
                await owner.ReadFullyAsync(0, sourceOffset, owner.control.Bytes.AsMemory(0, 1), token).ConfigureAwait(false);
                if (owner.control.Bytes[0] == 0xfd)
                {
                    var writer = await owner.ReadWriterAsync(sourceOffset,token).ConfigureAwait(false);
                    var copied = new TapeRecord(new(owner,sourceOffset),null,null) { Writer=writer };
                    sourceOffset=checked(sourceOffset+96); return copied;
                }
                if (owner.control.Bytes[0] == 0xfe)
                {
                    var data = await owner.ReadSqlNamespaceAsync(sourceOffset, token).ConfigureAwait(false);
                    var knownNamespace = new TapeRecord(new(owner, sourceOffset), null, null) { SqlNamespace = data };
                    sourceOffset = checked(sourceOffset + (data.Episode is null ? 96 : 176)); return knownNamespace;
                }
                if (owner.control.Bytes[0] == 0xff)
                {
                    await owner.ReadFullyAsync(0, sourceOffset, owner.readCopy.Bytes.AsMemory(0, 80), token).ConfigureAwait(false);
                    var b = owner.readCopy.Bytes;
                    if (b[1] != 1 || b[6] != 0 || b[7] != 0 || BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(76)) != 0) throw Held();
                    var observation = new CapturedParentObservation(new(b[2], (RootKind)b[3], (CarrierKind)b[4]),
                        (ParentFamily)b[5], BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(8)),
                        BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(16)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(20)),
                        BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(28)), BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(32)),
                        BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(40)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(48)),
                        BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(56)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(64)),
                        BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(72)));
                    ValidateObservation(observation);
                    var knownObservation = new TapeRecord(new(owner, sourceOffset), null, null) { Observation = observation };
                    sourceOffset = checked(sourceOffset + 80); return knownObservation;
                }
                if ((owner.control.Bytes[0] & 0x80) != 0)
                {
                    await owner.ReadFullyAsync(0, sourceOffset, owner.control.Bytes.AsMemory(0, 16), token).ConfigureAwait(false);
                    var family = (ParentFamily)(owner.control.Bytes[0] & 0x7f); if (!Enum.IsDefined(family)) throw Held();
                    ulong child = 0; for (var i = 7; i >= 1; i--) child = (child << 8) | owner.control.Bytes[i];
                    var parent = BinaryPrimitives.ReadInt64LittleEndian(owner.control.Bytes.AsSpan(8)); if (parent < 0) throw Held();
                    var result = new TapeRecord(new(owner, sourceOffset), null, new(family, (long)child, parent));
                    sourceOffset = checked(sourceOffset + 16); return result;
                }
                var layout = await owner.ReadHeaderAsync(sourceOffset, owner.headerA.Bytes, token).ConfigureAwait(false);
                var known = new TapeRecord(new(owner, sourceOffset), layout, null);
                sourceOffset = checked(sourceOffset + 48 + layout.KeyLength + layout.TupleLength); return known;
            }, token);
        }
        public Task<int> ReadKeyOrTupleChunkAsync(OccurrenceLocator exact, long offset,
            Memory<byte> retainedDestination, CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, async _ =>
            {
                if (!ReferenceEquals(exact.Owner, owner) || offset < 0 || retainedDestination.Length is <= 0 or > Chunk) throw Held();
                var layout = await owner.ReadHeaderAsync(exact.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                var length = checked(layout.KeyLength + layout.TupleLength); if (offset > length) throw Held();
                var count = (int)Math.Min(retainedDestination.Length, length - offset); if (count == 0) return 0;
                await owner.ReadFullyAsync(0, checked(exact.Offset + 48 + offset), owner.readCopy.Bytes.AsMemory(0, count), token).ConfigureAwait(false);
                owner.readCopy.Bytes.AsSpan(0, count).CopyTo(retainedDestination.Span); return count;
            }, token);
        }
        public Task<SortedRecord?> ReadNextSortedAsync(CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync<SortedRecord?>(null, null, async _ =>
            {
                var count = owner.matchesSealed ? checked(owner.nonempty + owner.receipts) : owner.nonempty;
                var length = checked(count * 16);
                if (indexOffset == length) { await owner.RequireEofAsync(owner.sortedTape, length, token).ConfigureAwait(false); return null; }
                await owner.ReadFullyAsync(owner.sortedTape, indexOffset, owner.indexA.Bytes, token).ConfigureAwait(false);
                var digest = BinaryPrimitives.ReadUInt64LittleEndian(owner.indexA.Bytes);
                var tagged = BinaryPrimitives.ReadUInt64LittleEndian(owner.indexA.Bytes.AsSpan(8)); indexOffset = checked(indexOffset + 16);
                if ((tagged >> 63) == 0) return new SortedRecord(digest, new(owner, checked((long)tagged)), null);
                var offset = checked((long)(tagged & ~(1UL << 63)));
                await owner.ReadFullyAsync(1, offset, owner.receiptBuffer.Bytes, token).ConfigureAwait(false);
                var source = new OccurrenceLocator(owner, BinaryPrimitives.ReadInt64LittleEndian(owner.receiptBuffer.Bytes));
                return new SortedRecord(digest, source, new MatchedReceipt(source,
                    BinaryPrimitives.ReadInt64LittleEndian(owner.receiptBuffer.Bytes.AsSpan(8)),
                    BinaryPrimitives.ReadInt64LittleEndian(owner.receiptBuffer.Bytes.AsSpan(16)),
                    BinaryPrimitives.ReadInt64LittleEndian(owner.receiptBuffer.Bytes.AsSpan(24))));
            }, token);
        }
        public async Task<PortableMatchedRelation?> ReadNextPortableMatchedRelationAsync(CancellationToken token)
        {
            RequireCurrent();
            if (!owner.matchesSealed || owner.physicalPackReceipts != owner.receipts) throw Held();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var sorted = await ReadNextSortedAsync(token).ConfigureAwait(false);
                if (sorted is null) return null;
                if (sorted.Value.Receipt is not { } receipt) continue;
                return await owner.RunCommandAsync<PortableMatchedRelation>(null, null, async _ =>
                {
                    var layout = await owner.ReadHeaderAsync(receipt.Source.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                    if (owner.selectedFinal)
                    {
                        var packed = unchecked((ulong)receipt.PackRecordLocator);
                        var material = (ProfileTransferAssetType)(packed >> 56);
                        var ordinal = (long)(packed & 0x00ffffffffffffffUL);
                        if (material is not (ProfileTransferAssetType.RawMime or ProfileTransferAssetType.Attachment) || layout.Source.Root != RootKind.ManagedMailboxBlob) throw Held();
                        var selectedReference = owner.registry.PackReference(ProfileTransferAssetRootKind.ManagedMailboxBlob, ordinal, material);
                        return new PortableMatchedRelation(layout, selectedReference, receipt.ObservedPlaintextLength, receipt.MetadataLocator);
                    }
                    var root = ToPackRoot(layout.Source.Root); var type = ToPackType(layout.Type);
                    var reference = owner.registry.PackReference(root, receipt.PackRecordLocator, type);
                    return new(layout, reference, receipt.ObservedPlaintextLength, receipt.MetadataLocator);
                }, token).ConfigureAwait(false);
            }
        }
        public async Task<PortableMatchedRelation?> ReadNextGlobalPortableMatchedRelationAsync(CancellationToken token)
        {
            RequireCurrent();
            if (owner.globalCapturePhase is null || !owner.selectedFinal || !owner.matchesSealed ||
                checked(owner.physicalPackReceipts + owner.physicalSoundReceipts) != owner.receipts) throw Held();
            while (true)
            {
                var next = await ReadNextSortedAsync(token).ConfigureAwait(false);
                if (next is null) return null;
                if (next.Value.Receipt is not { } receipt) continue;
                var packed = unchecked((ulong)receipt.PackRecordLocator);
                if ((packed >> 56) == SoundItemTag) continue;
                return await owner.RunCommandAsync<PortableMatchedRelation>(null, null, async _ =>
                {
                    var layout = await owner.ReadHeaderAsync(receipt.Source.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                    var root = ToPackRoot(layout.Source.Root); var type = (ProfileTransferAssetType)(packed >> 56);
                    if (!Tapal.Core.Domain.ProfileTransferAssetPackCodec.TypeAllowed(root, type)) throw Held();
                    var ordinal = (long)(packed & 0x00ffffffffffffffUL);
                    var reference = owner.registry.PackReference(root, ordinal, type);
                    return new(layout, reference, receipt.ObservedPlaintextLength, receipt.MetadataLocator);
                }, token).ConfigureAwait(false);
            }
        }
        /// <summary>Separate SoundItem data transport. The ordinary pack-only
        /// relation reader and its original constructor/deconstruction stay exact.</summary>
        public async Task<PortableSoundMatchedRelation?> ReadNextPortableSoundMatchedRelationAsync(CancellationToken token)
        {
            RequireCurrent();
            if (!owner.matchesSealed || checked(owner.physicalPackReceipts + owner.physicalSoundReceipts) != owner.receipts) throw Held();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var sorted = await ReadNextSortedAsync(token).ConfigureAwait(false);
                if (sorted is null) return null;
                if (sorted.Value.Receipt is not { } receipt) continue;
                var packed = unchecked((ulong)receipt.PackRecordLocator);
                var tag = packed >> 56;
                if (tag != SoundItemTag)
                {
                    // Original ordinary receipts use a plain ordinal; original
                    // selected receipts use only their real material tags.
                    if (owner.selectedFinal ? tag != (byte)ProfileTransferAssetType.RawMime && tag != (byte)ProfileTransferAssetType.Attachment : tag != 0)
                        throw Held();
                    continue;
                }
                return await owner.RunCommandAsync<PortableSoundMatchedRelation>(null, null, async _ =>
                {
                    var layout = await owner.ReadHeaderAsync(receipt.Source.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                    if (layout.Presence != Presence.Value || layout.Source.Root != RootKind.ImportedNotificationSounds || layout.Type != AssetType.ImportedWave ||
                        receipt.MetadataLocator < 0 || (packed & 0x00ffffffffffffffUL) > int.MaxValue) throw Held();
                    var known = owner.RequireSoundItem((int)(packed & 0x00ffffffffffffffUL));
                    if (known.Kind != ProfileTransferPayloadKind.PortableConfigurationArchive || known.PayloadSchemaVersion != 1 ||
                        receipt.ObservedPlaintextLength != known.PlaintextLength) throw Held();
                    return new(layout, known, receipt.MetadataLocator);
                }, token).ConfigureAwait(false);
            }
        }
        /// <summary>Prepares the selected numeric/key indexes under this exact
        /// retained reader. The SQL owner must already have physically retired.</summary>
        public Task PrepareCapturedUnionIndexesAsync(CancellationToken token)
        {
            lock (capturedGate)
            {
                RequireCurrent();
                if (owner.selectedPreparation is not null) return owner.selectedPreparation;
                var actual = owner.RunCommandAsync(null, null, async _ =>
                { await owner.PrepareSelectedIndexesAsync(token).ConfigureAwait(false); return true; }, token);
                owner.selectedPreparation = actual; return actual;
            }
        }
        private readonly object capturedGate = new();
        private CapturedKeyGroup? capturedGroup;
        public CapturedKeyGroup ReserveCapturedMailboxKeyGroup(IReadOnlyList<string> actualNativeComponents)
        {
            lock (capturedGate)
            {
                RequireCurrent(); ArgumentNullException.ThrowIfNull(actualNativeComponents);
                if (owner.selectedPreparation is not { IsCompletedSuccessfully: true } || !owner.selectedIndexed || owner.selectedFinal ||
                    owner.selectedFinish is not null || actualNativeComponents.Count == 0 || owner.firstRetirement is not null) throw Held();
                capturedGroup?.RequireClosed();
                var actual = new CapturedKeyGroup(this, actualNativeComponents, RootKind.ManagedMailboxBlob); capturedGroup = actual; return actual;
            }
        }
        public CapturedKeyGroup ReserveCapturedRootKeyGroup(GlobalCapturePhase actualPhase,
            RootKind root, IReadOnlyList<string> actualNativeComponents)
        {
            actualPhase.RequireMaterialPhase(owner);
            if (root is not (RootKind.ManagedMailboxBlob or RootKind.ContactPhotoCache or RootKind.HistoricalRecovery)) throw Held();
            lock (capturedGate)
            {
                RequireCurrent(); ArgumentNullException.ThrowIfNull(actualNativeComponents);
                if (owner.selectedPreparation is not { IsCompletedSuccessfully: true } || !owner.selectedIndexed ||
                    owner.selectedFinal || owner.selectedFinish is not null || actualNativeComponents.Count == 0 || owner.firstRetirement is not null) throw Held();
                capturedGroup?.RequireClosed();
                var actual = new CapturedKeyGroup(this, actualNativeComponents, root); capturedGroup = actual; return actual;
            }
        }
        // The actual one-pass reader chooses the source. No caller locator,
        // SQL row DTO or raw photo path can issue this private numeric query.
        private CurrentSqlPhotoOccurrence? currentSqlPhotoOccurrence;
        internal sealed class CurrentSqlPhotoOccurrence
        {
            private readonly LedgerReader reader;
            private readonly Frame command;
            private readonly OccurrenceLocator source;
            internal readonly OccurrenceLayout Layout;
            internal readonly int Catalog, Table, Route;
            internal readonly long SourceRow;
            private CurrentSqlPhotoOccurrence(LedgerReader reader, Frame command,
                TapeRecord actual, int catalog, int table, long sourceRow, int route)
            {
                this.reader = reader; this.command = command; source = actual.Location;
                Layout = actual.Occurrence ?? throw Held();
                Catalog = catalog; Table = table; SourceRow = sourceRow; Route = route;
            }
            internal static CurrentSqlPhotoOccurrence Reserve(LedgerReader reader, Frame command,
                TapeRecord actual, int catalog, int table, long sourceRow, int route) =>
                new(reader, command, actual, catalog, table, sourceRow, route);
            internal void Require(ProfileExportOutputRegistry exactRegistry)
            {
                reader.RequireCurrent(); reader.owner.RequireOutputRegistry(exactRegistry);
                reader.owner.globalCapturePhase?.RequireCurrentMaterialReader(reader.owner);
                if (reader.owner.globalCapturePhase is null ||
                    !ReferenceEquals(reader.currentSqlPhotoOccurrence, this) ||
                    !ReferenceEquals(reader.owner.command, command) || !command.Active || command.Consumer ||
                    !ReferenceEquals(source.Owner, reader.owner)) throw Held();
                for (var actual = current.Value; actual is not null; actual = actual.Parent)
                    if (ReferenceEquals(actual, command)) return;
                throw Held();
            }
            internal OccurrenceLocator CopyActualSource(ProfileExportOutputRegistry exactRegistry)
            { Require(exactRegistry); return source; }
        }
        internal async Task<bool> RunNextCurrentSqlPhotoOccurrenceAsync(PhotoContextSpool actualSpool,
            Func<CurrentSqlPhotoOccurrence, CancellationToken, Task> actualBorrower, CancellationToken token)
        {
            RequireCurrent(); ArgumentNullException.ThrowIfNull(actualSpool);
            ArgumentNullException.ThrowIfNull(actualBorrower);
            actualSpool.RequireCurrentOccurrenceLookup(owner.registry);
            owner.globalCapturePhase?.RequireCurrentMaterialReader(owner);
            if (owner.globalCapturePhase is null) throw Held();
            owner.RequireNotCurrentCommand();
            while (true)
            {
                var next = ReadNextSourceAsync(token); frame.Child = next;
                var known = await next.ConfigureAwait(false);
                if (known is null) return false;
                var source = known.Value;
                if (source.Occurrence is not { } layout ||
                    layout.Source.Root != RootKind.ContactPhotoCache || layout.Source.Carrier != CarrierKind.Sql ||
                    layout.Presence != Presence.Value) continue;
                // This iterator is current-only; a registered historical photo
                // namespace is inert here, not a current photo/cache grant.
                if (owner.FindSqlNamespace(layout.Source)?.Episode is not null) continue;
                var copied = owner.RunCommandAsync(null, null, async command =>
                {
                    RequireCurrent(); actualSpool.RequireCurrentOccurrenceLookup(owner.registry);
                    owner.globalCapturePhase.RequireCurrentMaterialReader(owner);
                    if (owner.namespacePhotos is null ||
                        owner.namespacePhotos.Slot != new SourceSlot(1, RootKind.ContactPhotoCache, CarrierKind.Sql) ||
                        !ReferenceEquals(source.Location.Owner, owner) || layout.Source != owner.namespacePhotos.Slot ||
                        layout.TupleLength != 256 || layout.ElementOrdinal != 0 ||
                        layout.Encoding is not (KeyEncoding.Utf8 or KeyEncoding.Utf16LittleEndian or KeyEncoding.Utf16BigEndian)) throw Held();
                    var actualLayout = await owner.ReadHeaderAsync(source.Location.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                    if (actualLayout != layout) throw Held();
                    await owner.ReadFullyAsync(0, checked(source.Location.Offset + 48 + layout.KeyLength),
                        owner.readCopy.Bytes.AsMemory(0, 256), token).ConfigureAwait(false);
                    var tuple = owner.readCopy.Bytes;
                    var globalRow = BinaryPrimitives.ReadInt64LittleEndian(tuple.AsSpan(8));
                    var catalog = BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(16));
                    var table = BinaryPrimitives.ReadInt32LittleEndian(tuple.AsSpan(20));
                    var sourceRow = BinaryPrimitives.ReadInt64LittleEndian(tuple.AsSpan(24));
                    var route = tuple[83];
                    if (!tuple.AsSpan(0, 8).SequenceEqual("TSAC0001"u8) ||
                        owner.capturedSqlNamespace is not { } captured || globalRow != layout.CarrierOrdinal ||
                        globalRow < 0 || globalRow >= captured.Rows || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog) ||
                        table < 0 || table >= ProfileLogicalSqlLimits.MaximumTables || sourceRow < 0 ||
                        sourceRow >= owner.budget.MaximumSqlRows || route is not (0 or 2) ||
                        layout.Type != (route == 0 ? AssetType.RemovalOrHistoricalPhoto : AssetType.PhotoImage)) throw Held();
                    if (currentSqlPhotoOccurrence is not null) throw Held();
                    var query = CurrentSqlPhotoOccurrence.Reserve(this, command, source, catalog, table, sourceRow, route);
                    currentSqlPhotoOccurrence = query;
                    try
                    {
                        var actual = actualBorrower(query, token); command.Child = actual;
                        await actual.ConfigureAwait(false); return true;
                    }
                    finally { currentSqlPhotoOccurrence = null; }
                }, token);
                frame.Child = copied; return await copied.ConfigureAwait(false);
            }
        }

        public Task<OccurrenceLayout> ReadCapturedOccurrenceLayoutAsync(OccurrenceLocator actual, CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, async _ =>
            {
                if (!ReferenceEquals(actual.Owner, owner)) throw Held();
                return await owner.ReadHeaderAsync(actual.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
            }, token);
        }

        internal Task<bool> IsCapturedCurrentMailboxRequirementAsync(OccurrenceLocator source, CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, async _ =>
            {
                if (!ReferenceEquals(source.Owner, owner)) throw Held();
                var layout = await owner.ReadHeaderAsync(source.Offset, owner.headerA.Bytes, token).ConfigureAwait(false);
                var historical = owner.globalCapturePhase?.HasOwnedHistoricalPack == true && layout.Source.Root == RootKind.HistoricalRecovery;
                if ((!historical && layout.Source.Root != RootKind.ManagedMailboxBlob) || layout.Source.Carrier != CarrierKind.Sql) return false;
                // Same immutable SQL contribution protocol. Data classified every
                // valued context before the global dense tape was reset. This
                // pass checks only its three persisted required-content routes.
                if (layout.TupleLength != 256 || (historical ? layout.Source.Ordinal < 4 || (layout.Source.Ordinal & 1) != 0 : layout.Source.Ordinal != 0)) throw Held();
                var tuple = checked(source.Offset + 48 + layout.KeyLength);
                await owner.ReadFullyAsync(0, tuple, owner.control.Bytes.AsMemory(0, 8), token).ConfigureAwait(false);
                if (!(historical ? owner.control.Bytes.AsSpan(0, 8).SequenceEqual("TSAC0002"u8) :
                    owner.control.Bytes.AsSpan(0, 8).SequenceEqual("TSAC0001"u8))) throw Held();
                await owner.ReadFullyAsync(0, checked(tuple + 83), owner.control.Bytes.AsMemory(0, 1), token).ConfigureAwait(false);
                return owner.control.Bytes[0] is 1 or 10 or 11;
            }, token);
        }
        public Task<CapturedRowContext> ReadCapturedRowContextAsync(long capturedRow, CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, _ => owner.ReadRowContextAsync(capturedRow, token), token);
        }
        public Task FinishCapturedUnionReceiptsAsync(CancellationToken token)
        {
            lock (capturedGate)
            {
                RequireCurrent(); capturedGroup?.RequireClosed();
                if (owner.selectedFinish is not null) return owner.selectedFinish;
                var actual = owner.RunCommandAsync(null, null, async _ =>
                { await owner.FinishSelectedReceiptsAsync(token).ConfigureAwait(false); return true; }, token);
                owner.selectedFinish = actual; return actual;
            }
        }
        public sealed class CapturedKeyGroup : IAsyncDisposable
        {
            private readonly LedgerReader reader;
            private readonly IReadOnlyList<string> components;
            private readonly RootKind root;
            private readonly object childGate = new();
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Frame closeFrame;
            private readonly Task closeRunner;
            private Task? actual, preparation, close;
            private Exception? retirement;
            private long first, end, position;
            private TapeRecord? currentOccurrence;
            private bool closing;
            internal CapturedKeyGroup(LedgerReader reader, IReadOnlyList<string> components, RootKind root)
            {
                this.reader = reader; this.components = components; this.root = root;
                closeFrame = new(reader.owner, current.Value, false, null, null) { Retirement = true };
                closeRunner = reader.owner.CloseChildActualAsync(closeFrame, closeStart.Task, CloseBodyAsync);
                closeFrame.Actual = closeRunner; // Genuine cached child before any key/IO operation.
            }
            private void RequireCurrent()
            {
                reader.RequireCurrent();
                if (!ReferenceEquals(reader.capturedGroup, this) || closing || reader.owner.selectedFinal) throw Held();
            }
            public Task PrepareAsync(CancellationToken token)
            {
                lock (childGate)
                {
                    RequireCurrent();
                    if (preparation is not null) return preparation;
                    var issued = reader.owner.RunCommandAsync(null, null, async _ =>
                    {
                        var key = new NativeKeyCursor(components, root == RootKind.ManagedMailboxBlob); var accelerator = Step(14695981039346656037UL, (byte)root);
                        while (key.Next() is var scalar && scalar >= 0) accelerator = ScalarAccelerator(accelerator, scalar);
                        async Task<long> BoundAsync(bool upper)
                        {
                            long low = 0, high = reader.owner.nonempty;
                            while (low < high)
                            {
                                var middle = low + (high - low) / 2;
                                var index = await reader.owner.ReadIndexRecordAsync(reader.owner.sortedTape, middle, reader.owner.indexA.Bytes, token).ConfigureAwait(false);
                                var comparison = index.Accelerator.CompareTo(accelerator);
                                if (comparison == 0) comparison = await reader.owner.CompareNativeAsync(checked((long)index.TaggedOffset), components, token, root).ConfigureAwait(false);
                                if (comparison < 0 || upper && comparison == 0) low = middle + 1; else high = middle;
                            }
                            return low;
                        }
                        first = await BoundAsync(false).ConfigureAwait(false); end = await BoundAsync(true).ConfigureAwait(false);
                        position = first; return true;
                    }, token);
                    actual = preparation = issued; return issued;
                }
            }
            public Task<TapeRecord?> ReadNextAsync(CancellationToken token)
            {
                lock (childGate)
                {
                    RequireCurrent(); if (preparation is not { IsCompletedSuccessfully: true }) throw Held();
                    var issued = reader.owner.RunCommandAsync<TapeRecord?>(null, null, async _ =>
                    {
                        if (position == end) { currentOccurrence = null; return null; }
                        var index = await reader.owner.ReadIndexRecordAsync(reader.owner.sortedTape, position++, reader.owner.indexA.Bytes, token).ConfigureAwait(false);
                        var source = checked((long)index.TaggedOffset);
                        if (await reader.owner.CompareNativeAsync(source, components, token, root).ConfigureAwait(false) != 0) throw Held();
                        var layout = await reader.owner.ReadHeaderAsync(source, reader.owner.headerA.Bytes, token).ConfigureAwait(false);
                        return currentOccurrence = new TapeRecord(new(reader.owner, source), layout, null);
                    }, token); actual = issued; return issued;
                }
            }
            public Task RewindAsync(CancellationToken token)
            {
                lock (childGate)
                {
                    RequireCurrent(); if (preparation is not { IsCompletedSuccessfully: true }) throw Held();
                    var issued = reader.owner.RunCommandAsync(null, null, _ =>
                    { position = first; currentOccurrence = null; return Task.FromResult(true); }, token); actual = issued; return issued;
                }
            }
            /// <summary>Joins only the same Registry's actual finished, cached
            /// closed source-facing record. Source/role/ordinal fields cannot bind it.</summary>
            public Task AppendAssociatedActualRecordAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord,
                CancellationToken token)
            {
                lock (childGate)
                {
                    RequireCurrent(); ArgumentNullException.ThrowIfNull(actualRecord);
                    var issued = reader.owner.RunCommandAsync(null, null, async frame =>
                    {
                        var occurrence = currentOccurrence ?? throw Held(); var layout = occurrence.Occurrence ?? throw Held();
                        if (!reader.owner.nativePhase || layout.Presence != Presence.Value || layout.Source.Root != root ||
                            reader.owner.receipts >= reader.owner.nonempty) throw Held();
                        var known = actualRecord.RequireClosedKnown(reader.owner.registry); var reference = actualRecord.Reference;
                        if (reference.Root != ToPackRoot(root) || reference.RecordOrdinal != known.RecordOrdinal ||
                            reference.RecordOrdinal < 0 || reference.RecordOrdinal > 0x00ffffffffffffffL || known.ActualPlaintextLength < 0 ||
                            (root == RootKind.ManagedMailboxBlob && reference.Type is not (ProfileTransferAssetType.RawMime or ProfileTransferAssetType.Attachment)) ||
                            (root == RootKind.HistoricalRecovery && reader.owner.globalCapturePhase?.HasOwnedHistoricalPack == true &&
                                layout.Source.Carrier == CarrierKind.Sql ?
                                reference.Type != ProfileTransferAssetType.HistoricalBlob || layout.Type != AssetType.HistoricalBlob :
                                layout.Type != AssetType.PublicationOrHistoricalBlob && layout.Type != AssetType.GenericContent &&
                                ToPackType(layout.Type) != reference.Type)) throw Held();
                        var bytes = reader.owner.receiptBuffer.Bytes;
                        BinaryPrimitives.WriteInt64LittleEndian(bytes, occurrence.Location.Offset);
                        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), (ulong)(byte)reference.Type << 56 | (ulong)reference.RecordOrdinal);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), known.ActualPlaintextLength);
                        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24), checked(occurrence.Location.Offset + 48 + layout.KeyLength));
                        var child = reader.owner.PhysicalSpool.AppendAssetTapeAsync(reader.owner, reader.owner.selectedReceiptTape, bytes, token);
                        frame.Child = child; await child.ConfigureAwait(false);
                        reader.owner.receipts++; reader.owner.physicalPackReceipts++; return true;
                    }, token); actual = issued; return issued;
                }
            }
            public ValueTask DisposeAsync()
            {
                reader.owner.RequireNotCurrentCommand(); lock (childGate)
                {
                    if (close is not null) return new(close);
                    closing = true; closeFrame.Active = true; close = closeRunner;
                }
                closeStart.TrySetResult(); return new(closeRunner);
            }
            private async Task CloseBodyAsync()
            {
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* raw A is stored by the actual ledger command */ }
                if (reader.owner.firstRetirement is { } error) { retirement ??= error; ExceptionDispatchInfo.Capture(error).Throw(); }
            }
            internal void RequireClosed()
            { lock (childGate) if (close is not { IsCompletedSuccessfully: true } || retirement is not null || reader.owner.firstRetirement is not null) throw Held(); }
        }

        public Task<int> CompareExactKeysAsync(OccurrenceLocator first, OccurrenceLocator second, CancellationToken token)
        {
            RequireCurrent(); return owner.RunCommandAsync(null, null, _ =>
            {
                if (!ReferenceEquals(first.Owner, owner) || !ReferenceEquals(second.Owner, owner)) throw Held();
                return owner.CompareSourcesAsync(first.Offset, second.Offset, token);
            }, token);
        }
    }

    // The selected indexes are privately driven by the same retained reader.
    // These are copied source data, never a source read or completeness issuer.
    public sealed record CapturedSqlNamespace(long Rows, long AliasGroups, string Prefix)
    {
        // Additive data preserves the original constructor and deconstruction.
        public long RowBase { get; init; }
        public string? Episode { get; init; }
        public SourceSlot MailboxSource { get; init; } = new(0, RootKind.ManagedMailboxBlob, CarrierKind.Sql);
        public SourceSlot PhotoSource { get; init; } = new(1, RootKind.ContactPhotoCache, CarrierKind.Sql);
    }
    private long capturedSqlRows;
    public void RequireHistoricalSqlReceiverCapacity(ProfileExportOutputRegistry exactRegistry, int episodeCount)
    {
        RequireNotCurrentUse(); RequireOutputRegistry(exactRegistry);
        lock (gate)
        {
            if (episodeCount is < 0 or > 126 || closing || referencesSealed || sealReferences is not null ||
                firstBody is not null || firstRetirement is not null || capturedSqlNamespace is null ||
                receiverCount > receivers.Length - checked(2 * episodeCount)) throw Held();
            namespaceMailbox!.RequireClosed(); namespacePhotos!.RequireClosed();
            for (var i = 0; i < receiverCount; i++)
                if (receivers[i]!.Slot.Ordinal is >= 4 && receivers[i]!.Slot.Ordinal < checked(4 + 2 * episodeCount)) throw Held();
        }
    }
    private CapturedSqlNamespace? FindSqlNamespace(SourceSlot source)
    {
        for (var i = 0; i < receiverCount; i++)
            if (receivers[i]!.Slot == source) return receivers[i]!.SqlNamespace;
        return null;
    }
    private CapturedSqlNamespace RequireSqlNamespace(SourceSlot source, long row)
    {
        var actual = FindSqlNamespace(source) ?? throw Held();
        if (row < actual.RowBase || row - actual.RowBase >= actual.Rows) throw Held();
        return actual;
    }
    private CapturedSqlNamespace RequireSqlRowNamespace(long row)
    {
        for (var i = 0; i < receiverCount; i++)
            if (receivers[i]!.SqlNamespace is { } actual && row >= actual.RowBase && row - actual.RowBase < actual.Rows) return actual;
        throw Held();
    }
    private async Task<CapturedSqlNamespace> ReadSqlNamespaceAsync(long offset, CancellationToken token)
    {
        await ReadFullyAsync(0, offset, readCopy.Bytes.AsMemory(0, 96), token).ConfigureAwait(false);
        var b = readCopy.Bytes; var historical = b[1] == 2;
        if (b[0] != 0xfe || b[1] is not (1 or 2) || b[6] != 67 || b.AsSpan(91, 5).IndexOfAnyExcept((byte)0) >= 0) throw Held();
        var data = FindSqlNamespace(new(b[2], (RootKind)b[4], CarrierKind.Sql)) ?? throw Held();
        if (data.MailboxSource.Ordinal != b[2] || data.PhotoSource.Ordinal != b[3] ||
            (byte)data.MailboxSource.Root != b[4] || (byte)data.PhotoSource.Root != b[5] ||
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(8)) != data.Rows || BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(16)) != data.AliasGroups ||
            (historical ? data.Episode is null || b[7] != 60 : data.Episode is not null || b[7] != 0 || data.RowBase != 0)) throw Held();
        for (var i = 0; i < 67; i++) if (b[24 + i] != data.Prefix[i]) throw Held();
        if (historical)
        {
            await ReadFullyAsync(0, offset + 96, b.AsMemory(96, 80), token).ConfigureAwait(false);
            if (BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(96)) != data.RowBase || b.AsSpan(164, 12).IndexOfAnyExcept((byte)0) >= 0) throw Held();
            for (var i = 0; i < 60; i++) if (b[104 + i] != data.Episode![i]) throw Held();
        }
        return data;
    }
    public readonly record struct CapturedRowContext(CapturedParentObservation? Observation,
        ParentEdgeData? FirstParent, ParentEdgeData? SecondParent)
    { public CapturedWriterObservation? Writer { get; init; } }
    private CapturedSqlNamespace? capturedSqlNamespace;
    private SourceReceiver? namespaceMailbox, namespacePhotos;
    private enum SelectedSort : byte { Ordinary, ParentRow, PhysicalKey, SourceLocator }
    private SelectedSort selectedSort;
    private bool selectedIndexed, selectedFinal, selectedReset;
    private long selectedParentRecords, selectedRows;
    private int selectedReceiptTape;
    private Task? selectedPreparation, selectedFinish;
    private CanonicalCursor? canonicalA, canonicalB;

    public void RequireCapturedUnionCopiedSettlement()
    {
        RequireNotCurrentUse();
        lock (gate)
        {
            if (firstRetirement is not null || command is { Active: true } || consumer is { Active: true } ||
                command?.Actual is { IsCompleted: false } || consumer?.Actual is { IsCompleted: false }) throw Held();
        }
        // Caller destinations received memory copies only. No Stage/file is
        // closed here; this joins no enclosing source or output lifetime.
        PhysicalSpool.RequireAssetCopiedSettlement(this);
    }

    internal void RequireSelectedPhaseReset(ProfileExportReferenceSpool exact)
    {
        if (!ReferenceEquals(exact, PhysicalSpool) || !selectedReset || !nativePhase || firstRetirement is not null) throw Held();
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && !frame.Consumer && frame.SelectedPhase) return;
        throw Held();
    }
    private async Task ResetSelectedScratchAsync(CancellationToken token)
    {
        Frame? actualFrame = null;
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && !frame.Consumer) { actualFrame = frame; break; }
        if (actualFrame is null || selectedReset) throw Held();
        selectedReset = true; actualFrame.SelectedPhase = true;
        try
        {
            var actual = PhysicalSpool.ResetAssetSelectedPhaseScratchAsync(this, token); TrackChild(actual);
            await actual.ConfigureAwait(false);
        }
        finally { selectedReset = false; actualFrame.SelectedPhase = false; }
    }
    private async Task<long> SourceRecordLengthAsync(long offset, CancellationToken token)
    {
        await ReadFullyAsync(0, offset, control.Bytes.AsMemory(0, 1), token).ConfigureAwait(false);
        var tag = control.Bytes[0];
        if (tag == 0xfd) return 96;
        if (tag == 0xfe)
        {
            await ReadFullyAsync(0, offset, control.Bytes.AsMemory(0, 2), token).ConfigureAwait(false);
            return control.Bytes[1] switch { 1 => 96, 2 => 176, _ => throw Held() };
        }
        if (tag == 0xff) return 80;
        if ((tag & 0x80) != 0) return 16;
        var header = await ReadHeaderAsync(offset, headerA.Bytes, token).ConfigureAwait(false);
        return checked(48 + header.KeyLength + header.TupleLength);
    }
    private async Task PrepareSelectedIndexesAsync(CancellationToken token)
    {
        if (!nativePhase || !referencesSealed || capturedSqlNamespace is null || selectedIndexed || receipts != 0) throw Held();
        namespaceMailbox!.RequireClosed(); namespacePhotos!.RequireClosed(); selectedRows = capturedSqlRows;
        await ResetIndexAsync(2, token).ConfigureAwait(false); await ResetIndexAsync(3, token).ConfigureAwait(false);
        long offset = 0; var sourceLength = PhysicalSpool.AssetTapeLength(this, 0);
        while (offset < sourceLength)
        {
            token.ThrowIfCancellationRequested(); var length = await SourceRecordLengthAsync(offset, token).ConfigureAwait(false);
            if (offset > sourceLength - length) throw Held();
            var tag = control.Bytes[0];
            if (tag is 0xfd or 0xff || (tag & 0x80) != 0 && tag != 0xfe)
            {
                long row;
                if (tag is 0xfd or 0xff)
                {
                    await ReadFullyAsync(0, offset, readCopy.Bytes.AsMemory(0, 80), token).ConfigureAwait(false);
                    if (tag == 0xfd) row = BinaryPrimitives.ReadInt64LittleEndian(readCopy.Bytes.AsSpan(16));
                    else
                    {
                        row = BinaryPrimitives.ReadInt64LittleEndian(readCopy.Bytes.AsSpan(8));
                        var actual = RequireSqlNamespace(new(readCopy.Bytes[2], (RootKind)readCopy.Bytes[3], (CarrierKind)readCopy.Bytes[4]), row);
                        if (actual.MailboxSource.Ordinal != readCopy.Bytes[2]) throw Held();
                    }
                }
                else
                {
                    await ReadFullyAsync(0, offset, control.Bytes.AsMemory(0, 16), token).ConfigureAwait(false);
                    ulong child = 0; for (var i = 7; i >= 1; i--) child = child << 8 | control.Bytes[i]; row = checked((long)child);
                }
                if (row < 0 || row >= selectedRows || selectedParentRecords >= checked(3 * budget.MaximumSqlRows + capturedWriterRecords)) throw Held();
                EncodeIndex(indexA.Bytes, (ulong)row, (ulong)offset); await AppendAsync(2, indexA.Bytes, token).ConfigureAwait(false);
                selectedParentRecords++;
            }
            offset = checked(offset + length);
        }
        await RequireEofAsync(0, sourceLength, token).ConfigureAwait(false);
        selectedSort = SelectedSort.ParentRow;
        var parentTape = await SortIndexesAsync(2, selectedParentRecords, token).ConfigureAwait(false);
        if (PhysicalSpool.AssetTapeLength(this, 1) != 0) throw Held();
        long input = 0;
        for (long row = 0; row < selectedRows; row++)
        {
            long observation = -1, writer = -1; ulong first = ulong.MaxValue, second = ulong.MaxValue;
            while (input < selectedParentRecords)
            {
                var item = await ReadIndexRecordAsync(parentTape, input, indexA.Bytes, token).ConfigureAwait(false);
                if (item.Accelerator < (ulong)row) throw Held(); if (item.Accelerator != (ulong)row) break;
                var source = checked((long)item.TaggedOffset); input++;
                await ReadFullyAsync(0, source, control.Bytes.AsMemory(0, 16), token).ConfigureAwait(false);
                if (control.Bytes[0] == 0xfd)
                { if (writer != -1) throw Held(); writer=source; }
                else if (control.Bytes[0] == 0xff)
                { if (observation != -1) throw Held(); observation = source; }
                else
                {
                    var family = (ParentFamily)(control.Bytes[0] & 0x7f);
                    var parent = BinaryPrimitives.ReadInt64LittleEndian(control.Bytes.AsSpan(8));
                    if (!Enum.IsDefined(family) || parent < 0 || parent >= selectedRows || parent == row ||
                        !ReferenceEquals(RequireSqlRowNamespace(row), RequireSqlRowNamespace(parent))) throw Held();
                    var packed = (ulong)(byte)family << 56 | (ulong)parent;
                    if (first == ulong.MaxValue) first = packed;
                    else if (first == packed || second != ulong.MaxValue || (first >> 56) == (packed >> 56)) throw Held();
                    else second = packed;
                }
            }
            var target = writeCopy.Bytes;
            BinaryPrimitives.WriteInt64LittleEndian(target, observation);
            BinaryPrimitives.WriteUInt64LittleEndian(target.AsSpan(8), first);
            BinaryPrimitives.WriteUInt64LittleEndian(target.AsSpan(16), second);
            BinaryPrimitives.WriteUInt64LittleEndian(target.AsSpan(24), 0);
            if (capturedWriterRecords != 0) BinaryPrimitives.WriteInt64LittleEndian(target.AsSpan(32),writer);
            else if (writer != -1) throw Held();
            await AppendAsync(1, target.AsMemory(0,capturedWriterRecords == 0 ? 32 : 40), token).ConfigureAwait(false);
        }
        if (input != selectedParentRecords) throw Held();
        await BeginReadAsync(1, token).ConfigureAwait(false); await RequireEofAsync(1, checked(selectedRows * (capturedWriterRecords == 0 ? 32 : 40)), token).ConfigureAwait(false);
        await ResetIndexAsync(2, token).ConfigureAwait(false); await ResetIndexAsync(3, token).ConfigureAwait(false);
        offset = 0; long emitted = 0;
        while (offset < sourceLength)
        {
            token.ThrowIfCancellationRequested(); var length = await SourceRecordLengthAsync(offset, token).ConfigureAwait(false);
            if (control.Bytes[0] < 0x80)
            {
                var layout = await ReadHeaderAsync(offset, headerA.Bytes, token).ConfigureAwait(false);
                if (layout.Presence == Presence.Value)
                {
                    var accelerator = await CanonicalAcceleratorAsync(offset, layout, token).ConfigureAwait(false);
                    EncodeIndex(indexA.Bytes, accelerator, (ulong)offset); await AppendAsync(2, indexA.Bytes, token).ConfigureAwait(false); emitted++;
                }
            }
            offset = checked(offset + length);
        }
        if (emitted != nonempty) throw Held();
        selectedSort = SelectedSort.PhysicalKey; sortedTape = await SortIndexesAsync(2, nonempty, token).ConfigureAwait(false);
        selectedReceiptTape = 5 - sortedTape; await ResetIndexAsync(selectedReceiptTape, token).ConfigureAwait(false);
        selectedIndexed = true;
    }
    private async Task<CapturedRowContext> ReadRowContextAsync(long row, CancellationToken token)
    {
        if (!selectedIndexed || selectedFinal || row < 0 || row >= selectedRows) throw Held();
        await ReadFullyAsync(1, checked(row * (capturedWriterRecords == 0 ? 32 : 40)),readCopy.Bytes.AsMemory(0,capturedWriterRecords == 0 ? 32 : 40), token).ConfigureAwait(false);
        var observation = BinaryPrimitives.ReadInt64LittleEndian(readCopy.Bytes);
        var first = BinaryPrimitives.ReadUInt64LittleEndian(readCopy.Bytes.AsSpan(8));
        var second = BinaryPrimitives.ReadUInt64LittleEndian(readCopy.Bytes.AsSpan(16));
        var writer = capturedWriterRecords == 0 ? -1 : BinaryPrimitives.ReadInt64LittleEndian(readCopy.Bytes.AsSpan(32));
        if (BinaryPrimitives.ReadUInt64LittleEndian(readCopy.Bytes.AsSpan(24)) != 0) throw Held();
        CapturedParentObservation? known = null;
        if (observation != -1)
        {
            await ReadFullyAsync(0, observation, readCopy.Bytes.AsMemory(0, 80), token).ConfigureAwait(false); var b = readCopy.Bytes;
            if (b[0] != 0xff || b[1] != 1 || b[6] != 0 || b[7] != 0 || BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(76)) != 0) throw Held();
            known = new(new(b[2], (RootKind)b[3], (CarrierKind)b[4]), (ParentFamily)b[5],
                BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(8)), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(16)),
                BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(20)), BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(28)),
                BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(32)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(40)),
                BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(48)), BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(56)),
                BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(64)), BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(72)));
            ValidateObservation(known.Value); if (known.Value.GlobalRow != row) throw Held();
            _ = RequireSqlNamespace(known.Value.Source, row);
        }
        ParentEdgeData? DecodeParent(ulong packed)
        {
            if (packed == ulong.MaxValue) return null;
            var family = (ParentFamily)(packed >> 56); var parent = (long)(packed & 0x00ffffffffffffffUL);
            if (!Enum.IsDefined(family) || parent < 0 || parent >= selectedRows || parent == row ||
                !ReferenceEquals(RequireSqlRowNamespace(row), RequireSqlRowNamespace(parent))) throw Held();
            return new(family, row, parent);
        }
        CapturedWriterObservation? binding=null;
        if (writer != -1) { binding=await ReadWriterAsync(writer,token).ConfigureAwait(false); if (binding.Value.GlobalRow!=row) throw Held(); }
        return new(known, DecodeParent(first), DecodeParent(second)) { Writer=binding };
    }
    private async Task<CapturedWriterObservation> ReadWriterAsync(long offset,CancellationToken token)
    {
        await ReadFullyAsync(0,offset,readCopy.Bytes.AsMemory(0,96),token).ConfigureAwait(false); var b=readCopy.Bytes;
        if (b[0]!=0xfd || b[1] is not (2 or 3) || (b[1]==2 ? b.AsSpan(2,6).IndexOfAnyExcept((byte)0)>=0 :
            b[2]<4 || b[3]!=(byte)RootKind.HistoricalRecovery || b[4]!=(byte)CarrierKind.Sql || b.AsSpan(5,3).IndexOfAnyExcept((byte)0)>=0) ||
            b.AsSpan(60,36).IndexOfAnyExcept((byte)0)>=0) throw Held();
        var source = b[1]==2 ? new SourceSlot(0,RootKind.ManagedMailboxBlob,CarrierKind.Sql) : new SourceSlot(b[2],(RootKind)b[3],(CarrierKind)b[4]);
        var value=new CapturedWriterObservation(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(8)),BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(12)),
            BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(16)),BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(24)),
            new(this,BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(32))),new(this,BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(40))),
            BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(48)),BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(52)),BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(56)));
        if ((value.Catalog < 97 || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(value.Catalog)) || value.TableOrdinal<0 || value.TableOrdinal>=ProfileLogicalSqlLimits.MaximumTables ||
            value.GlobalRow<0 || value.GlobalRow>=selectedRows && selectedIndexed || value.SourceRowOrdinal<0 || value.Spool.Offset<0 || value.Final.Offset<0 ||
            value.Match is <1 or >3 || value.Material is <0 or >2 || value.Match==1 && (value.Mode is not (0 or 2) || value.Material==0)) throw Held();
        var actualNamespace = RequireSqlNamespace(source,value.GlobalRow);
        if (actualNamespace.MailboxSource != source || (b[1]==2) != (actualNamespace.Episode is null)) throw Held();
        return value;
    }
    private async Task FinishSelectedReceiptsAsync(CancellationToken token)
    {
        if (!selectedIndexed || selectedFinal || matchesSealed || sealMatches is not null || command is null) throw Held();
        await BeginReadAsync(selectedReceiptTape, token).ConfigureAwait(false);
        await RequireEofAsync(selectedReceiptTape, checked(receipts * 32), token).ConfigureAwait(false);
        await ResetSelectedScratchAsync(token).ConfigureAwait(false);
        for (long offset = 0; offset < checked(receipts * 32);)
        {
            var amount = (int)Math.Min(Chunk, checked(receipts * 32) - offset);
            await ReadFullyAsync(selectedReceiptTape, offset, readCopy.Bytes.AsMemory(0, amount), token).ConfigureAwait(false);
            await AppendAsync(1, readCopy.Bytes.AsMemory(0, amount), token).ConfigureAwait(false); offset += amount;
        }
        await BeginReadAsync(1, token).ConfigureAwait(false); await RequireEofAsync(1, checked(receipts * 32), token).ConfigureAwait(false);
        await ResetIndexAsync(2, token).ConfigureAwait(false); await ResetIndexAsync(3, token).ConfigureAwait(false);
        long source = 0, emitted = 0; var length = PhysicalSpool.AssetTapeLength(this, 0);
        while (source < length)
        {
            var size = await SourceRecordLengthAsync(source, token).ConfigureAwait(false);
            if (control.Bytes[0] < 0x80)
            {
                var layout = await ReadHeaderAsync(source, headerA.Bytes, token).ConfigureAwait(false);
                if (layout.Presence == Presence.Value)
                { EncodeIndex(indexA.Bytes, (ulong)source, (ulong)source); await AppendAsync(2, indexA.Bytes, token).ConfigureAwait(false); emitted++; }
            }
            source = checked(source + size);
        }
        if (emitted != nonempty) throw Held();
        for (long ordinal = 0; ordinal < receipts; ordinal++)
        {
            var offset = checked(ordinal * 32); await ReadFullyAsync(1, offset, receiptBuffer.Bytes, token).ConfigureAwait(false);
            source = BinaryPrimitives.ReadInt64LittleEndian(receiptBuffer.Bytes);
            _ = await ReadHeaderAsync(source, headerA.Bytes, token).ConfigureAwait(false);
            EncodeIndex(indexA.Bytes, (ulong)source, (ulong)offset | 1UL << 63); await AppendAsync(2, indexA.Bytes, token).ConfigureAwait(false);
        }
        selectedSort = SelectedSort.SourceLocator; sortedTape = await SortIndexesAsync(2, checked(nonempty + receipts), token).ConfigureAwait(false);
        long previous = -1, matches = 0;
        for (long ordinal = 0; ordinal < checked(nonempty + receipts); ordinal++)
        {
            var item = await ReadIndexRecordAsync(sortedTape, ordinal, indexA.Bytes, token).ConfigureAwait(false);
            var occurrence = checked((long)item.Accelerator);
            if (occurrence != previous) { previous = occurrence; matches = 0; }
            if ((item.TaggedOffset >> 63) != 0 && ++matches != 1)
                throw new InvalidDataException("More than one actual native content record matches a captured occurrence.");
        }
        selectedFinal = true; matchesSealed = true;
    }
    // Strict copied incremental Unicode cursors. Full scalars/EOF determine key
    // equality; accelerators, source encodings and alias text never do.
    private sealed class CanonicalCursor(ProfileExportAssetLedger owner, byte[] buffer)
    {
        private long start, length, position, cachedOffset = -1; private KeyEncoding encoding; private int available;
        private string? episode; private int prefixPosition;
        internal bool Legacy;
        internal void Reset(long source, OccurrenceLayout layout)
        {
            start = checked(source + 48); length = layout.KeyLength; encoding = layout.Encoding; position = 0; Legacy = false;
            episode = layout.Source.Carrier == CarrierKind.Sql ? owner.FindSqlNamespace(layout.Source)?.Episode : null;
            if (layout.Source.Carrier == CarrierKind.Sql && layout.Source.Root == RootKind.HistoricalRecovery && episode is null) throw Held();
            prefixPosition = 0;
        }
        internal void Invalidate() { cachedOffset = -1; available = 0; }
        private async Task<int> ByteAsync(CancellationToken token)
        {
            if (position == length) return -1;
            var absolute = checked(start + position);
            if (cachedOffset < 0 || absolute < cachedOffset || absolute >= checked(cachedOffset + available))
            {
                var window = absolute / Chunk * Chunk;
                var count = (int)Math.Min(Chunk, owner.PhysicalSpool.AssetTapeLength(owner, 0) - window);
                if (count <= 0) throw Held();
                Invalidate();
                await owner.ReadFullyAsync(0, window, buffer.AsMemory(0, count), token).ConfigureAwait(false);
                cachedOffset = window; available = count;
            }
            position++; return buffer[checked((int)(absolute - cachedOffset))];
        }
        internal async Task<int> NextAsync(CancellationToken token)
        {
            if (episode is not null && prefixPosition < episode.Length + 7)
            {
                var at = prefixPosition++;
                return at < episode.Length ? episode[at] : "/blobs/"[at - episode.Length];
            }
            var first = await ByteAsync(token).ConfigureAwait(false); if (first < 0) return -1;
            int scalar;
            if (encoding == KeyEncoding.Utf8)
            {
                if (first < 128) scalar = first;
                else
                {
                    int count, minimum;
                    if (first is >= 0xc2 and <= 0xdf) { count = 1; minimum = 0x80; scalar = first & 31; }
                    else if (first is >= 0xe0 and <= 0xef) { count = 2; minimum = 0x800; scalar = first & 15; }
                    else if (first is >= 0xf0 and <= 0xf4) { count = 3; minimum = 0x10000; scalar = first & 7; }
                    else throw Held();
                    for (var i = 0; i < count; i++)
                    { var next = await ByteAsync(token).ConfigureAwait(false); if (next is < 0x80 or > 0xbf) throw Held(); scalar = scalar << 6 | next & 63; }
                    if (scalar < minimum || scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff) throw Held();
                }
            }
            else if (encoding is KeyEncoding.Utf16LittleEndian or KeyEncoding.Utf16BigEndian)
            {
                var second = await ByteAsync(token).ConfigureAwait(false); if (second < 0) throw Held();
                scalar = encoding == KeyEncoding.Utf16LittleEndian ? first | second << 8 : first << 8 | second;
                if (scalar is >= 0xdc00 and <= 0xdfff) throw Held();
                if (scalar is >= 0xd800 and <= 0xdbff)
                {
                    var a = await ByteAsync(token).ConfigureAwait(false); var b = await ByteAsync(token).ConfigureAwait(false);
                    if (a < 0 || b < 0) throw Held(); var low = encoding == KeyEncoding.Utf16LittleEndian ? a | b << 8 : a << 8 | b;
                    if (low is < 0xdc00 or > 0xdfff) throw Held(); scalar = 0x10000 + ((scalar - 0xd800) << 10) + low - 0xdc00;
                }
            }
            else throw Held();
            return Legacy && scalar == '\\' ? '/' : scalar;
        }
        internal async Task<bool> IsLegacyAsync(long source, OccurrenceLayout layout, CancellationToken token, bool historicalTail = false)
        {
            Reset(source, layout);
            if (historicalTail)
            {
                if (layout.Source.Root != RootKind.HistoricalRecovery || layout.Source.Carrier != CarrierKind.Sql || episode is null) throw Held();
                prefixPosition = episode.Length + 7; // Validate the stored key, not the genuine virtual namespace prefix.
            }
            long segment = 0, characters = 0, segmentLength = 0; var firstMatchesRaw = true; var firstMatchesAttachment = true;
            var safe = true; var hasBackslash = false; var hasSlashOrColon = false; var dotsOnly = true; uint tail = 0;
            while (await NextAsync(token).ConfigureAwait(false) is var scalar && scalar >= 0)
            {
                characters += scalar > 0xffff ? 2 : 1;
                if (scalar is '/' or ':') hasSlashOrColon = true;
                if (scalar == '\\')
                {
                    hasBackslash = true;
                    if (segment == 0) { firstMatchesRaw &= segmentLength == 3; firstMatchesAttachment &= segmentLength == 11; }
                    else safe &= segmentLength is > 0 and <= 255 && !(dotsOnly && segmentLength <= 2);
                    segment++; segmentLength = 0; dotsOnly = true; tail = 0; continue;
                }
                if (segment == 0)
                {
                    firstMatchesRaw &= segmentLength < 3 && scalar == "raw"[(int)Math.Min(segmentLength, 2)];
                    firstMatchesAttachment &= segmentLength < 11 && scalar == "attachments"[(int)Math.Min(segmentLength, 10)];
                }
                else safe &= scalar <= 0xffff && (char.IsLetterOrDigit((char)scalar) || scalar is '.' or '-' or '_' or ' ');
                segmentLength++; dotsOnly &= scalar == '.'; tail = tail << 8 | (uint)(scalar <= 255 ? scalar : 0xff);
            }
            safe &= segmentLength is > 0 and <= 255 && !(dotsOnly && segmentLength <= 2);
            return hasBackslash && !hasSlashOrColon && characters <= 4096 && safe &&
                (segment == 1 && firstMatchesRaw && tail == 0x2e656d6c || segment == 2 && firstMatchesAttachment);
        }
    }
    private sealed class NativeKeyCursor(IReadOnlyList<string> components, bool allowLegacy = true, int tailOffset = 0)
    {
        private int component, position;
        private readonly bool legacy = allowLegacy && components.Count == tailOffset + 1 &&
            (tailOffset == 0 || tailOffset == 2 && components[0].Length == 60 && components[1] == "blobs") && IsNativeLegacy(components[tailOffset]);
        internal int Next()
        {
            if (component == components.Count) return -1;
            var text = components[component];
            if (position == text.Length)
            { component++; position = 0; return component == components.Count ? -1 : '/'; }
            var value = text[position++]; int scalar = value;
            if (char.IsLowSurrogate(value)) throw Held();
            if (char.IsHighSurrogate(value))
            { if (position == text.Length || !char.IsLowSurrogate(text[position])) throw Held(); scalar = char.ConvertToUtf32(value, text[position++]); }
            return legacy && component >= tailOffset && scalar == '\\' ? '/' : scalar;
        }
        private static bool IsNativeLegacy(string key)
        {
            if (key.Length > 4096 || key.Contains('/') || key.Contains(':')) return false;
            var count = 0; var start = 0; var raw = key.StartsWith("raw\\", StringComparison.Ordinal); var attachment = key.StartsWith("attachments\\", StringComparison.Ordinal);
            for (var at = 0; at <= key.Length; at++)
            {
                if (at != key.Length && key[at] != '\\') continue;
                var length = at - start;
                if (count != 0)
                {
                    if (length is <= 0 or > 255 || length == 1 && key[start] == '.' || length == 2 && key[start] == '.' && key[start + 1] == '.') return false;
                    for (var n = start; n < at; n++) if (!char.IsLetterOrDigit(key[n]) && key[n] is not ('.' or '-' or '_' or ' ')) return false;
                }
                count++; start = at + 1;
            }
            return count == 2 && raw && key.EndsWith(".eml", StringComparison.Ordinal) || count == 3 && attachment;
        }
    }
    private async Task<CanonicalCursor> OpenCanonicalAsync(long source, OccurrenceLayout layout, byte[] slot, CancellationToken token)
    {
        CanonicalCursor cursor;
        if (ReferenceEquals(slot, keyA.Bytes)) cursor = canonicalA ??= new CanonicalCursor(this, slot);
        else if (ReferenceEquals(slot, keyB.Bytes)) cursor = canonicalB ??= new CanonicalCursor(this, slot);
        else throw Held();
        var historicalTail = globalCapturePhase?.HasOwnedHistoricalPack == true && layout.Source.Root == RootKind.HistoricalRecovery && layout.Source.Carrier == CarrierKind.Sql;
        var legacy = (globalCapturePhase is null || layout.Source.Root == RootKind.ManagedMailboxBlob || historicalTail) &&
            await cursor.IsLegacyAsync(source, layout, token, historicalTail).ConfigureAwait(false);
        cursor.Reset(source, layout); cursor.Legacy = legacy; return cursor;
    }
    private static ulong ScalarAccelerator(ulong value, int scalar)
    { value = Step(value, (byte)scalar); value = Step(value, (byte)(scalar >> 8)); value = Step(value, (byte)(scalar >> 16)); return Step(value, (byte)(scalar >> 24)); }
    private bool UsesCapturedNativeKeyOrder(RootKind root) =>
        root == RootKind.ManagedMailboxBlob || globalCapturePhase is not null &&
        root is (RootKind.ContactPhotoCache or RootKind.HistoricalRecovery);
    private async Task<ulong> CanonicalAcceleratorAsync(long source, OccurrenceLayout layout, CancellationToken token)
    {
        // Captured root groups search the same root/full-scalar key order.
        // Other opaque roots retain their ordinary source/tuple index order.
        if (!UsesCapturedNativeKeyOrder(layout.Source.Root))
        { canonicalA?.Invalidate(); return await ComputeSourceAcceleratorAsync(source, token).ConfigureAwait(false); }
        var cursor = await OpenCanonicalAsync(source, layout, keyA.Bytes, token).ConfigureAwait(false);
        var result = Step(14695981039346656037UL, (byte)layout.Source.Root);
        while (await cursor.NextAsync(token).ConfigureAwait(false) is var scalar && scalar >= 0) result = ScalarAccelerator(result, scalar);
        return result;
    }
    private async Task<int> CompareCanonicalSourcesAsync(long first, long second, CancellationToken token)
    {
        var a = await ReadHeaderAsync(first, headerA.Bytes, token).ConfigureAwait(false); var b = await ReadHeaderAsync(second, headerB.Bytes, token).ConfigureAwait(false);
        var comparison = ((byte)a.Source.Root).CompareTo((byte)b.Source.Root); if (comparison != 0) return comparison;
        if (!UsesCapturedNativeKeyOrder(a.Source.Root)) return await CompareSourcesAsync(first, second, token).ConfigureAwait(false);
        var left = await OpenCanonicalAsync(first, a, keyA.Bytes, token).ConfigureAwait(false);
        var right = await OpenCanonicalAsync(second, b, keyB.Bytes, token).ConfigureAwait(false);
        while (true)
        {
            var x = await left.NextAsync(token).ConfigureAwait(false); var y = await right.NextAsync(token).ConfigureAwait(false);
            comparison = x.CompareTo(y); if (comparison != 0 || x < 0) return comparison;
        }
    }
    private async Task<int> CompareNativeAsync(long source, IReadOnlyList<string> components, CancellationToken token, RootKind root = RootKind.ManagedMailboxBlob)
    {
        var layout = await ReadHeaderAsync(source, headerA.Bytes, token).ConfigureAwait(false);
        var comparison = ((byte)layout.Source.Root).CompareTo((byte)root); if (comparison != 0) return comparison;
        var historicalTail = root == RootKind.HistoricalRecovery && globalCapturePhase?.HasOwnedHistoricalPack == true;
        var left = await OpenCanonicalAsync(source, layout, keyA.Bytes, token).ConfigureAwait(false);
        var right = new NativeKeyCursor(components, root == RootKind.ManagedMailboxBlob || historicalTail, historicalTail ? 2 : 0);
        while (true)
        { var x = await left.NextAsync(token).ConfigureAwait(false); var y = right.Next(); comparison = x.CompareTo(y); if (comparison != 0 || x < 0) return comparison; }
    }

    private readonly record struct IndexRecord(ulong Accelerator, ulong TaggedOffset);
    private async Task<int> SortIndexesAsync(int input, long count, CancellationToken token)
    {
        if (PhysicalSpool.AssetTapeLength(this, input) != checked(count * 16)) throw Held();
        await BeginReadAsync(input, token).ConfigureAwait(false);
        var output = 5 - input;
        await ResetIndexAsync(output, token).ConfigureAwait(false);
        // Fixed 4096-record initial runs; two preheld 64KiB destinations only.
        for (long start = 0; start < count; start += RunRecords)
        {
            var amount = (int)Math.Min(RunRecords, count - start);
            await ReadFullyAsync(input, checked(start * 16), runA.Bytes.AsMemory(0, amount * 16), token).ConfigureAwait(false);
            var sorted = await SortMemoryRunAsync(amount, token).ConfigureAwait(false);
            await AppendAsync(output, sorted.AsMemory(0, amount * 16), token).ConfigureAwait(false);
        }
        await BeginReadAsync(output, token).ConfigureAwait(false);
        var source = output;
        for (long width = RunRecords; width < count; width = checked(width * 2))
        {
            var destination = 5 - source;
            await ResetIndexAsync(destination, token).ConfigureAwait(false);
            var buffered = 0;
            for (long start = 0; start < count; start = checked(start + 2 * width))
            {
                var left = start; var middle = Math.Min(count, checked(start + width));
                var right = middle; var end = Math.Min(count, checked(start + 2 * width));
                while (left < middle || right < end)
                {
                    token.ThrowIfCancellationRequested(); IndexRecord chosen;
                    if (left == middle) { chosen = await ReadIndexRecordAsync(source, right++, indexB.Bytes, token).ConfigureAwait(false); }
                    else if (right == end) { chosen = await ReadIndexRecordAsync(source, left++, indexA.Bytes, token).ConfigureAwait(false); }
                    else
                    {
                        var a = await ReadIndexRecordAsync(source, left, indexA.Bytes, token).ConfigureAwait(false);
                        var b = await ReadIndexRecordAsync(source, right, indexB.Bytes, token).ConfigureAwait(false);
                        if (await CompareIndexesAsync(a, b, token).ConfigureAwait(false) <= 0) { chosen = a; left++; }
                        else { chosen = b; right++; }
                    }
                    EncodeIndex(writeCopy.Bytes.AsSpan(buffered, 16), chosen.Accelerator, chosen.TaggedOffset); buffered += 16;
                    if (buffered == Chunk) { await AppendAsync(destination, writeCopy.Bytes, token).ConfigureAwait(false); buffered = 0; }
                }
            }
            if (buffered != 0) await AppendAsync(destination, writeCopy.Bytes.AsMemory(0, buffered), token).ConfigureAwait(false);
            await BeginReadAsync(destination, token).ConfigureAwait(false); source = destination;
        }
        if (PhysicalSpool.AssetTapeLength(this, source) != checked(count * 16)) throw Held();
        await RequireEofAsync(source, checked(count * 16), token).ConfigureAwait(false); return source;
    }
    private async Task<byte[]> SortMemoryRunAsync(int count, CancellationToken token)
    {
        var input = runA.Bytes; var output = runB.Bytes;
        for (var width = 1; width < count; width *= 2)
        {
            for (var start = 0; start < count; start += 2 * width)
            {
                var left = start; var middle = Math.Min(count, start + width); var right = middle;
                var end = Math.Min(count, start + 2 * width); var target = start;
                while (left < middle || right < end)
                {
                    token.ThrowIfCancellationRequested(); IndexRecord chosen;
                    if (left == middle) chosen = DecodeIndex(input.AsSpan(16 * right++, 16));
                    else if (right == end) chosen = DecodeIndex(input.AsSpan(16 * left++, 16));
                    else
                    {
                        var a = DecodeIndex(input.AsSpan(16 * left, 16)); var b = DecodeIndex(input.AsSpan(16 * right, 16));
                        if (await CompareIndexesAsync(a, b, token).ConfigureAwait(false) <= 0) { chosen = a; left++; }
                        else { chosen = b; right++; }
                    }
                    EncodeIndex(output.AsSpan(16 * target++, 16), chosen.Accelerator, chosen.TaggedOffset);
                }
            }
            (input, output) = (output, input);
        }
        return input;
    }
    private async Task<IndexRecord> ReadIndexRecordAsync(int tape, long ordinal, byte[] destination, CancellationToken token)
    {
        await ReadFullyAsync(tape, checked(ordinal * 16), destination, token).ConfigureAwait(false); return DecodeIndex(destination);
    }
    private async Task<int> CompareIndexesAsync(IndexRecord first, IndexRecord second, CancellationToken token)
    {
        if (selectedSort is SelectedSort.ParentRow or SelectedSort.SourceLocator)
        { var selectedComparison = first.Accelerator.CompareTo(second.Accelerator); return selectedComparison != 0 ? selectedComparison : first.TaggedOffset.CompareTo(second.TaggedOffset); }
        if (selectedSort == SelectedSort.PhysicalKey)
        {
            var selectedComparison = first.Accelerator.CompareTo(second.Accelerator); if (selectedComparison != 0) return selectedComparison;
            selectedComparison = await CompareCanonicalSourcesAsync(checked((long)first.TaggedOffset), checked((long)second.TaggedOffset), token).ConfigureAwait(false);
            return selectedComparison != 0 ? selectedComparison : first.TaggedOffset.CompareTo(second.TaggedOffset);
        }
        var comparison = first.Accelerator.CompareTo(second.Accelerator); if (comparison != 0) return comparison;
        var a = await SourceOffsetAsync(first.TaggedOffset, token).ConfigureAwait(false);
        var b = await SourceOffsetAsync(second.TaggedOffset, token).ConfigureAwait(false);
        comparison = await CompareSourcesAsync(a, b, token).ConfigureAwait(false);
        // Accelerator equality is never key equality. Stable exact source order
        // and duplicate receipt records survive for the real later union policy.
        return comparison != 0 ? comparison : first.TaggedOffset.CompareTo(second.TaggedOffset);
    }
    private async Task<long> SourceOffsetAsync(ulong tagged, CancellationToken token)
    {
        if ((tagged >> 63) == 0) return checked((long)tagged);
        var offset = checked((long)(tagged & ~(1UL << 63)));
        if (offset % 32 != 0 || offset >= checked(receipts * 32)) throw Held();
        await ReadFullyAsync(1, offset, receiptBuffer.Bytes, token).ConfigureAwait(false);
        return BinaryPrimitives.ReadInt64LittleEndian(receiptBuffer.Bytes);
    }
    private async Task<int> CompareSourcesAsync(long first, long second, CancellationToken token)
    {
        var a = await ReadHeaderAsync(first, headerA.Bytes, token).ConfigureAwait(false);
        var b = await ReadHeaderAsync(second, headerB.Bytes, token).ConfigureAwait(false);
        var comparison = ((byte)a.Source.Root).CompareTo((byte)b.Source.Root);
        if (comparison == 0) comparison = ((byte)a.Type).CompareTo((byte)b.Type);
        if (comparison == 0) comparison = a.Source.Ordinal.CompareTo(b.Source.Ordinal);
        if (comparison == 0) comparison = ((byte)a.Encoding).CompareTo((byte)b.Encoding);
        if (comparison != 0) return comparison;
        comparison = await CompareRangesAsync(first + 48, a.KeyLength, second + 48, b.KeyLength, token).ConfigureAwait(false);
        if (comparison != 0) return comparison;
        return await CompareRangesAsync(checked(first + 48 + a.KeyLength), a.TupleLength,
            checked(second + 48 + b.KeyLength), b.TupleLength, token).ConfigureAwait(false);
    }
    private async Task<int> CompareRangesAsync(long first, long firstLength, long second, long secondLength, CancellationToken token)
    {
        var common = Math.Min(firstLength, secondLength);
        for (long offset = 0; offset < common;)
        {
            var count = (int)Math.Min(Chunk, common - offset);
            await ReadFullyAsync(0, checked(first + offset), compareA.Bytes.AsMemory(0, count), token).ConfigureAwait(false);
            await ReadFullyAsync(0, checked(second + offset), compareB.Bytes.AsMemory(0, count), token).ConfigureAwait(false);
            var comparison = compareA.Bytes.AsSpan(0, count).SequenceCompareTo(compareB.Bytes.AsSpan(0, count));
            if (comparison != 0) return comparison; offset += count;
        }
        return firstLength.CompareTo(secondLength);
    }
    private async Task<ulong> ComputeSourceAcceleratorAsync(long offset, CancellationToken token)
    {
        var layout = await ReadHeaderAsync(offset, headerA.Bytes, token).ConfigureAwait(false); var result = StartAccelerator(layout);
        var length = checked(layout.KeyLength + layout.TupleLength);
        for (long read = 0; read < length;)
        {
            var count = (int)Math.Min(Chunk, length - read);
            await ReadFullyAsync(0, checked(offset + 48 + read), keyA.Bytes.AsMemory(0, count), token).ConfigureAwait(false);
            result = AppendAccelerator(result, keyA.Bytes.AsSpan(0, count)); read += count;
        }
        return result;
    }
    private async Task<OccurrenceLayout> ReadHeaderAsync(long offset, byte[] destination, CancellationToken token)
    {
        if (offset < 0 || offset > PhysicalSpool.AssetTapeLength(this, 0) - 48) throw Held();
        await ReadFullyAsync(0, offset, destination, token).ConfigureAwait(false);
        var packed = BinaryPrimitives.ReadUInt32LittleEndian(destination.AsSpan(4));
        if ((packed & 0xffff0000) != 0) throw Held();
        var layout = new OccurrenceLayout(new((int)(packed & 0xff), (RootKind)destination[0], (CarrierKind)(packed >> 8)),
            (AssetType)destination[1], (Presence)destination[2], (KeyEncoding)destination[3],
            BinaryPrimitives.ReadInt64LittleEndian(destination.AsSpan(8)),
            BinaryPrimitives.ReadInt32LittleEndian(destination.AsSpan(16)), BinaryPrimitives.ReadInt32LittleEndian(destination.AsSpan(20)),
            BinaryPrimitives.ReadInt64LittleEndian(destination.AsSpan(24)), BinaryPrimitives.ReadInt64LittleEndian(destination.AsSpan(32)),
            BinaryPrimitives.ReadInt64LittleEndian(destination.AsSpan(40)));
        ValidateLayout(layout);
        if (checked(offset + 48 + layout.KeyLength + layout.TupleLength) > PhysicalSpool.AssetTapeLength(this, 0)) throw Held();
        return layout;
    }
    private static void EncodeHeader(OccurrenceLayout value, Span<byte> destination)
    {
        destination[0] = (byte)value.Source.Root; destination[1] = (byte)value.Type;
        destination[2] = (byte)value.Presence; destination[3] = (byte)value.Encoding;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], (uint)value.Source.Ordinal | ((uint)value.Source.Carrier << 8));
        BinaryPrimitives.WriteInt64LittleEndian(destination[8..], value.CarrierOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(destination[16..], value.FieldOrdinal);
        BinaryPrimitives.WriteInt32LittleEndian(destination[20..], value.ElementOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(destination[24..], value.ExistingAliasOrdinal);
        BinaryPrimitives.WriteInt64LittleEndian(destination[32..], value.KeyLength);
        BinaryPrimitives.WriteInt64LittleEndian(destination[40..], value.TupleLength);
    }
    private static void ValidateObservation(CapturedParentObservation value)
    {
        ValidateSlot(value.Source);
        if (value.Source.Carrier != CarrierKind.Sql || !Enum.IsDefined(value.Family) || value.GlobalRow is < 0 or >= 10_000_000 ||
            value.TableOrdinal is < 0 or >= ProfileLogicalSqlLimits.MaximumTables || value.SourceRowOrdinal < 0 || (value.Flags & ~511U) != 0 ||
            ((value.Flags & 7) is not (1 or 2 or 4)) || ((value.Flags & 56) is not (8 or 16 or 32)) ||
            ((value.Flags & 448) is not (64 or 128 or 256)) ||
            ((value.Flags & 1) != 0 ? value.ExpectedLength < 0 : value.ExpectedLength != -1) ||
            ((value.Flags & 8) == 0 && (value.Digest0 | value.Digest1 | value.Digest2 | value.Digest3) != 0) ||
            ((value.Flags & 64) == 0 && value.InertState != 0)) throw Held();
    }
    private static void ValidateSlot(SourceSlot slot)
    { if (slot.Ordinal is < 0 or > 255 || !Enum.IsDefined(slot.Root) || !Enum.IsDefined(slot.Carrier)) throw Held(); }
    private static void ValidateLayout(OccurrenceLayout value)
    {
        ValidateSlot(value.Source);
        if (!Enum.IsDefined(value.Type) || !Enum.IsDefined(value.Presence) || !Enum.IsDefined(value.Encoding) ||
            value.CarrierOrdinal < 0 || value.FieldOrdinal < 0 || value.ElementOrdinal < 0 || value.ExistingAliasOrdinal < 0 ||
            value.KeyLength < 0 || value.TupleLength < 0 || value.KeyLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            value.TupleLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            (value.Presence == Presence.Value ? value.KeyLength == 0 || value.Encoding == KeyEncoding.None : value.KeyLength != 0)) throw Held();
        _ = checked(value.KeyLength + value.TupleLength);
    }
    private static ulong StartAccelerator(OccurrenceLayout value)
    {
        // Pure scalar FNV accelerator: collisions always use exact namespace and
        // full length-delimited key/tuple comparison; no SDK hash/identity grant.
        var result = 14695981039346656037UL;
        result = Step(result, (byte)value.Source.Root); result = Step(result, (byte)value.Type);
        result = Step(result, (byte)value.Source.Ordinal); return Step(result, (byte)value.Encoding);
    }
    private static ulong Step(ulong currentValue, byte next) => unchecked((currentValue ^ next) * 1099511628211UL);
    private static ulong AppendAccelerator(ulong currentValue, ReadOnlySpan<byte> bytes)
    { foreach (var value in bytes) currentValue = Step(currentValue, value); return currentValue; }
    private static void EncodeIndex(Span<byte> destination, ulong accelerator, ulong tagged)
    { BinaryPrimitives.WriteUInt64LittleEndian(destination, accelerator); BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], tagged); }
    private static IndexRecord DecodeIndex(ReadOnlySpan<byte> source) => new(BinaryPrimitives.ReadUInt64LittleEndian(source), BinaryPrimitives.ReadUInt64LittleEndian(source[8..]));

    private Task AppendAsync(int tape, ReadOnlyMemory<byte> bytes, CancellationToken token)
    { var actual = PhysicalSpool.AppendAssetTapeAsync(this, tape, bytes, token); TrackChild(actual); return actual; }
    private Task BeginReadAsync(int tape, CancellationToken token)
    { var actual = PhysicalSpool.BeginAssetReadAsync(this, tape, token); TrackChild(actual); return actual; }
    private Task ResetIndexAsync(int tape, CancellationToken token)
    { var actual = PhysicalSpool.ResetAssetIndexAsync(this, tape, token); TrackChild(actual); return actual; }
    private async Task ReadFullyAsync(int tape, long offset, Memory<byte> destination, CancellationToken token)
    {
        var read = 0;
        while (read < destination.Length)
        {
            token.ThrowIfCancellationRequested(); var actual = PhysicalSpool.ReadAssetTapeAsync(this, tape,
                checked(offset + read), destination[read..], token); TrackChild(actual);
            var amount = await actual.ConfigureAwait(false); if (amount <= 0 || amount > destination.Length - read) throw new EndOfStreamException("The owned asset tape is truncated.");
            read += amount;
        }
    }
    private async Task RequireEofAsync(int tape, long expected, CancellationToken token)
    {
        if (PhysicalSpool.AssetTapeLength(this, tape) != expected) throw Held();
        var actual = PhysicalSpool.ReadAssetTapeAsync(this, tape, expected, readCopy.Bytes.AsMemory(0, 1), token); TrackChild(actual);
        if (await actual.ConfigureAwait(false) != 0) throw Held();
    }
    private void TrackChild(Task actual)
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) { frame.Child = actual; return; }
        throw Held();
    }
    private Task<T> RunCommandAsync<T>(SourceReceiver? receiver, OccurrenceProducer? occurrence,
        Func<Frame, Task<T>> body, CancellationToken token)
    {
        RequireNotCurrentCommand();
        try
        {
            Admission<T> admitted;
            lock (gate)
            {
                admitted = ReserveLocked(false, receiver, occurrence, body, token);
                if (occurrence is not null) occurrence.LastActual = admitted.Actual;
            }
            admitted.Start.TrySetResult(); return admitted.Actual;
        }
        catch (Exception error) { RecordBodyFailure(error); throw; }
    }
    private Admission<T> ReserveLocked<T>(bool isConsumer, SourceReceiver? receiver, OccurrenceProducer? occurrence,
        Func<Frame, Task<T>> body, CancellationToken token, bool needsCreated = true)
    {
        token.ThrowIfCancellationRequested();
        if (closing || firstBody is not null || firstRetirement is not null || needsCreated && !created ||
            command?.Actual is { IsCompleted: false } ||
            consumer?.Actual is { IsCompleted: false } && (isConsumer || !IsCurrentConsumer())) throw Held();
        if (receiver is not null) { RequireReceiver(receiver); receiver.RequireOpen(); }
        var frame = new Frame(this, current.Value, isConsumer, receiver, occurrence)
        { BindSpoolConsumer = needsCreated && (isConsumer || !IsCurrentConsumer()) };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunActualAsync(frame, start.Task, body);
        var admission = new Admission<T>(frame, start, actual);
        frame.Actual = actual; frame.Active = true;
        if (isConsumer) consumer = frame; else command = frame;
        return admission;
    }
    private async Task<T> RunActualAsync<T>(Frame frame, Task start, Func<Frame, Task<T>> body)
    {
        Exception? first = null; T result = default!;
        try
        {
            await start.ConfigureAwait(false); current.Value = frame;
            // Every actual physical command is enclosed by this same spool's
            // preheld consumer before any Stage/file/helper invocation.
            // Creation is the preheld spool's own first factory operation. A
            // command nested in our actual reader reuses its same live spool
            // consumer; it must not open a second enclosing borrower.
            var actual = frame.BindSpoolConsumer
                ? PhysicalSpool.RunRetainedUseAsync(() => body(frame), CancellationToken.None)
                : body(frame);
            frame.Body = actual; result = await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordBodyFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error)
            {
                first ??= error; RecordFrameRetirement(frame, error);
            }
            lock (gate) { frame.Active = false; if (first is not null) failedFrame ??= frame; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
    }
    private async Task CloseChildActualAsync(Frame frame, Task start, Func<Task> body)
    {
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false); current.Value = frame;
            var actual = body(); frame.Body = actual; await actual.ConfigureAwait(false);
        }
        catch (Exception error) { first = error; RecordFrameRetirement(frame, error); }
        finally
        {
            try { current.Value = frame.Parent; }
            catch (Exception error) { first ??= error; RecordFrameRetirement(frame, error); }
            lock (gate) { frame.Active = false; if (first is not null) failedFrame ??= frame; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private void RecordFrameRetirement(Frame frame, Exception error)
    {
        lock (gate)
        {
            if (frame.Receiver is { } receiver) receiver.Retirement ??= error;
            if (frame.Occurrence is { } occurrence) occurrence.Retirement ??= error;
            firstRetirement ??= error;
        }
        registry.RecordRetirementFailure(error);
    }
    private bool IsCurrentConsumer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, consumer) && frame.Active && frame.Consumer) return true;
        return false;
    }
    private void RequireNotCurrentCommand()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && !frame.Consumer) throw Held();
    }
    internal void RequireNotCurrentUse()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw Held();
        PhysicalSpool.RequireNotCurrentUse();
    }
    private void RequireReceiver(SourceReceiver actual)
    {
        if (!ReferenceEquals(actual.Owner, this)) throw Held();
        for (var i = 0; i < receiverCount; i++) if (ReferenceEquals(receivers[i], actual)) return;
        throw Held();
    }
    private void RecordBodyFailure(Exception error)
    {
        // A real nested copied borrower can return its already-recorded B.
        // Preserve its identity instead of relabelling it as source body A.
        if (registry.IsRecordedCaptureRetirement(error)) { RecordRetirementFailure(error); return; }
        lock (gate)
        { if (ReferenceEquals(error, firstRetirement)) return; firstBody ??= error; }
        registry.RecordBodyFailure(error);
    }
    private void RecordRetirementFailure(Exception error)
    { lock (gate) firstRetirement ??= error; registry.RecordRetirementFailure(error); }
    private void AllocateBuffers()
    {
        runA.Allocate(); runB.Allocate(); readCopy.Allocate(); writeCopy.Allocate(); compareA.Allocate(); compareB.Allocate();
        keyA.Allocate(); keyB.Allocate(); headerA.Allocate(); headerB.Allocate(); control.Allocate(); indexA.Allocate(); indexB.Allocate(); receiptBuffer.Allocate();
    }
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentUse(); TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            var children = new SourceReceiver[receiverCount]; for (var i = 0; i < children.Length; i++) children[i] = receivers[i]!;
            var frame = new Frame(this, current.Value, false, null, null) { Retirement = true };
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualAsync(frame, start.Task, command?.Actual, consumer?.Actual, children);
            frame.Actual = actual; frame.Active = true; closing = true; close = actual;
        }
        start.TrySetResult(); return new(actual);
    }
    private async Task CloseActualAsync(Frame frame, Task start, Task? actualCommand, Task? actualConsumer, SourceReceiver[] children)
    {
        Exception? first = null;
        try
        {
            await start.ConfigureAwait(false); current.Value = frame;
            if (actualConsumer is not null) try { await actualConsumer.ConfigureAwait(false); } catch { /* Stored A is not physical B. */ }
            if (actualCommand is not null) try { await actualCommand.ConfigureAwait(false); } catch { }
            foreach (var child in children)
                try { await child.CloseFromOwner(frame).ConfigureAwait(false); }
                catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            // Copied callers never borrow Stage buffers. Still conservatively join
            // every actual file close before clearing any ledger buffer.
            try { await PhysicalSpool.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) first ??= firstRetirement;
            if (first is null)
            {
                PhysicalSpool.RequireConfirmedPhysicalRetirement();
                await runA.RetireAsync().ConfigureAwait(false); await runB.RetireAsync().ConfigureAwait(false);
                await readCopy.RetireAsync().ConfigureAwait(false); await writeCopy.RetireAsync().ConfigureAwait(false);
                await compareA.RetireAsync().ConfigureAwait(false); await compareB.RetireAsync().ConfigureAwait(false);
                await keyA.RetireAsync().ConfigureAwait(false); await keyB.RetireAsync().ConfigureAwait(false);
                await headerA.RetireAsync().ConfigureAwait(false); await headerB.RetireAsync().ConfigureAwait(false);
                await control.RetireAsync().ConfigureAwait(false); await indexA.RetireAsync().ConfigureAwait(false);
                await indexB.RetireAsync().ConfigureAwait(false); await receiptBuffer.RetireAsync().ConfigureAwait(false);
                documentSoundAliases?.Clear(); documentSoundAliases = null;
            }
        }
        catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        finally
        {
            try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private void RequireActualCloseFrame(Frame exact)
    {
        if (!ReferenceEquals(exact.Owner, this) || !exact.Retirement) throw Held();
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, exact) && frame.Active) return;
        throw Held();
    }
    internal void RequireConfirmedPhysicalRetirement()
    {
        RequireNotCurrentUse();
        lock (gate) if (close is not { IsCompletedSuccessfully: true } || firstRetirement is not null) throw Held();
        PhysicalSpool.RequireConfirmedPhysicalRetirement();
    }
    private sealed class BufferSlot(int length)
    {
        private byte[]? bytes; private Task? retirement;
        internal byte[] Bytes => bytes ?? throw Held();
        internal void Allocate() { if (bytes is not null) throw Held(); bytes = new byte[length]; }
        internal Task RetireAsync()
        {
            if (retirement is not null) return retirement;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); retirement = completion.Task;
            try { if (bytes is { } actual) CryptographicOperations.ZeroMemory(actual); bytes = null; completion.TrySetResult(); }
            catch (Exception error) { completion.TrySetException(error); }
            return completion.Task;
        }
    }
    private static InvalidOperationException Held() => new("The actual private asset ledger, serial borrower or finite phase credit is unavailable.");
}
