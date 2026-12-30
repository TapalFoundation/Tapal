using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// Registry-issued private data custody only. No source path, DB, provider,
// consent, public stage fact or archive writer is exposed by this owner.
internal sealed partial class PhotoContextSpool : IAsyncDisposable
{
    internal sealed record Budget(long MaximumContextTapeBytes, long MaximumContextIndexes,
        long MaximumMaterialTapeBytes, long MaximumMaterialIndexes, int MaximumIngresses);
    internal enum FactKind : ushort
    {
        SqlAccount = 1, SqlContact = 2, SqlRemovalPointer = 3, SqlRemovalPreimage = 4,
        SqlRemovalIntent = 5, SqlOccurrenceBinding = 6, DocumentAccount = 7,
        DocumentTerminalReceipt = 8, DocumentGooglePrincipal = 9, DocumentMicrosoftPrincipal = 10,
        ClosedImageMaterial = 32, DeferredSidecarMaterial = 33, PhotoControlMaterial = 34,
        UnpublishedBinaryMaterial = 35, UnpublishedOrOrphanMetadataMaterial = 36
    }
    private const int HeaderBytes = 160, DescriptorBytes = 24, IndexBytes = 96, Chunk = 65536, RunRecords = 682;
    private const uint HasRowId = 1, HasOccurrence = 2, HasImage = 4, HasSidecar = 8, HasImageLength = 16,
        PrincipalParentTerminal = 32;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, false, true), Utf16Be = new(true, false, true);
    private readonly ProfileExportOutputRegistry registry;
    private readonly ProfileExportOutputRegistry.CaptureResourceSchedule schedule;
    private readonly object photoOwner, gate = new();
    private readonly string archiveNamespace;
    private readonly Budget budget;
    private ProfileExportPrivateStage?[]? tapes = new ProfileExportPrivateStage?[6];
    private ProfileExportOutputRegistry.SlotReservation?[]? slots = new ProfileExportOutputRegistry.SlotReservation?[6];
    private Task?[]? tapeClose = new Task?[6];
    private ProfileExportPrivateStage?[] Tapes => tapes ?? throw Held();
    private ProfileExportOutputRegistry.SlotReservation?[] Slots => slots ?? throw Held();
    private Task?[] TapeClose => tapeClose ?? throw Held();
    private byte[]? nonce = new byte[16];
    private byte[] Nonce => nonce ?? throw Held();
    private bool fixedArraysRetired;
    private long modeledPayloadHighWater, sourceFrameHighWater;
    private int modeledReferenceHighWater, sourceFrameReferenceHighWater;
    // Fixed logical scalar/reference destinations, not a runtime heap proof.
    private const long ClosedImageSummaryPayloadBytes = 64L * sizeof(char) + 4L * sizeof(long) + 2 + sizeof(int);
    private const int ClosedImageSummaryReferenceDestinations = 10;
    private long closedImageSummaryPayloadHighWater;
    private int closedImageSummaryReferenceHighWater;
    private List<Ingress>? ingresses;
    private List<Ingress> Ingresses => ingresses ?? throw Held();
    private byte[]? headerA, headerB, indexA, indexB, runA, runB, compareA, compareB;
    private static readonly AsyncLocal<Frame?> current = new();
    private Frame? command, consumer, failedCommand, failedConsumer;
    private Task? create, close;
    private Exception? bodyFailure, retirementFailure;
    private bool created, closing, contextFrozen, materialFrozen;
    private long contextFacts, materialFacts, contextIndexes, materialIndexes, readGeneration;

    private PhotoContextSpool(ProfileExportOutputRegistry registry, object photoOwner, string archiveNamespace,
        ProfileExportOutputRegistry.CaptureResourceSchedule schedule, Budget budget)
    {
        this.registry = registry; this.photoOwner = photoOwner; this.archiveNamespace = archiveNamespace;
        this.schedule = schedule; this.budget = budget;
        ingresses = new List<Ingress>(budget.MaximumIngresses);
    }
    internal static PhotoContextSpool Reserve(ProfileExportOutputRegistry registry, object photoOwner,
        string fullArchiveOperationNamespace, ProfileExportOutputRegistry.CaptureResourceSchedule schedule, Budget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (fullArchiveOperationNamespace is not { Length: 64 } ||
            !fullArchiveOperationNamespace.All(static value => value is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            budget.MaximumContextTapeBytes < 0 || budget.MaximumMaterialTapeBytes < 0 ||
            budget.MaximumContextTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            budget.MaximumMaterialTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            budget.MaximumContextIndexes < 0 || budget.MaximumMaterialIndexes < 0 || budget.MaximumIngresses < 1 ||
            checked(IndexBytes * Math.Max(budget.MaximumContextIndexes, budget.MaximumMaterialIndexes)) >
                ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Held();
        schedule.RequireExactRegistry(registry);
        schedule.ReservePhotoFixedArrays(budget.MaximumIngresses);
        var actual = new PhotoContextSpool(registry, photoOwner, fullArchiveOperationNamespace, schedule, budget);
        schedule.BindPhotoFixedOwner(actual);
        return actual;
    }
    internal void ReserveSlots()
    {
        registry.RequirePhotoContextSpool(this);
        var maxIndex = checked(IndexBytes * Math.Max(budget.MaximumContextIndexes, budget.MaximumMaterialIndexes));
        for (var tape = 0; tape < 6; tape++)
        {
            var kind = tape switch
            {
                0 => ProfileExportOutputRegistry.SlotKind.PhotoContextData,
                1 => ProfileExportOutputRegistry.SlotKind.PhotoContextDirectory,
                2 => ProfileExportOutputRegistry.SlotKind.PhotoScratchFirst,
                3 => ProfileExportOutputRegistry.SlotKind.PhotoScratchSecond,
                4 => ProfileExportOutputRegistry.SlotKind.PhotoMaterialData,
                5 => ProfileExportOutputRegistry.SlotKind.PhotoMaterialDirectory,
                _ => throw Held()
            };
            var ceiling = tape == 0 ? budget.MaximumContextTapeBytes : tape == 4 ? budget.MaximumMaterialTapeBytes :
                tape == 1 ? checked(IndexBytes * budget.MaximumContextIndexes) : tape == 5 ? checked(IndexBytes * budget.MaximumMaterialIndexes) : maxIndex;
            Slots[tape] = schedule.RegisterSlot(this, kind, ceiling, 1);
            Tapes[tape] = ProfileExportPrivateStage.ReservePrivateContextTape(this, tape, ceiling, RecordBody, RecordRetirement);
            schedule.BindStage(Slots[tape]!, Tapes[tape]!);
        }
    }
    private ProfileExportPrivateStage Tape(int index) => Tapes[index] ?? throw Held();
    private ProfileExportOutputRegistry.SlotReservation Slot(int index) => Slots[index] ?? throw Held();
    internal void RequireCurrentStageCommand(int tape, ProfileExportPrivateStage actual)
    {
        registry.RequirePhotoContextSpool(this);
        if ((uint)tape >= 6 || !ReferenceEquals(Tapes[tape], actual)) throw Held();
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && frame.Command && (frame.Tape == -1 || frame.Tape == tape)) return;
        throw Held();
    }
    internal void RequireStageFactory(int tape, ProfileExportPrivateStage actual)
    {
        RequireCurrentStageCommand(tape, actual);
        schedule.RequireMemoryDestination(Slot(tape), Chunk + 1L, 2);
        schedule.RequireDescriptorFactory(Slot(tape), actual);
    }
    internal void ReserveStageGrowth(int tape, ProfileExportPrivateStage actual, long requestedEnd)
    { RequireCurrentStageCommand(tape, actual); schedule.ReserveSlotGrowth(Slot(tape), requestedEnd); }
    internal void NoteScratchReset(int tape, ProfileExportPrivateStage actual)
    {
        RequireCurrentStageCommand(tape, actual);
        if (tape is not (2 or 3)) throw Held();
        schedule.NoteActualScratchReset(Slot(tape), actual);
    }
    internal Task CreateAsync(CancellationToken token)
    {
        RequireNotCurrentUse(); registry.RequirePhotoContextSpool(this);
        Admission<bool> admitted;
        lock (gate)
        {
            if (create is not null) return create;
            admitted = ReserveCommandLocked(-1, async frame =>
            {
                // Known owned arrays are charged before allocation. Provider,
                // runtime and SDK allocation failures stay explicit dependencies.
                schedule.RequireMemoryDestination(Slot(0), SlotZeroFixedBytes, 10);
                headerA = new byte[544]; headerB = new byte[544]; indexA = new byte[IndexBytes]; indexB = new byte[IndexBytes];
                runA = new byte[RunRecords * IndexBytes]; runB = new byte[RunRecords * IndexBytes];
                compareA = new byte[Chunk]; compareB = new byte[Chunk];
                RandomNumberGenerator.Fill(Nonce); // The registered owner and all slots already exist.
                for (var tape = 0; tape < 6; tape++)
                { var actual = Tape(tape).CreateAsync(token); frame.Child = actual; await actual.ConfigureAwait(false); }
                lock (gate) created = true;
                return true;
            }, token);
            create = admitted.Actual;
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }

    private abstract class Ingress(PhotoContextSpool spool, object sourceOwner, long sourceNamespace)
    {
        internal readonly PhotoContextSpool Spool = spool;
        internal readonly object SourceOwner = sourceOwner;
        internal readonly long SourceNamespace = sourceNamespace;
        internal Frame? Consumer;
        internal Task? Close;
        internal bool Complete;
        internal void CopyNonce(Span<byte> destination)
        {
            Spool.RequireIngress(this); if (destination.Length != 16) throw Held(); Spool.Nonce.CopyTo(destination);
        }
    }
    internal sealed class SqlIngress : IAsyncDisposable
    {
        private sealed class State(PhotoContextSpool spool, object owner, long ns, uint role) : Ingress(spool, owner, ns)
        { internal readonly uint Role = role; }
        private readonly State state;
        private SqlIngress(State state) => this.state = state;
        internal static SqlIngress Bind(PhotoContextSpool spool, object owner, long ns, bool historical)
        { var state = new State(spool, owner, ns, historical ? 2u : 1u); spool.RegisterIngress(state); return new(state); }
        internal void CopyCaptureNonce(Span<byte> destination) => state.CopyNonce(destination);
        internal long NextFactOrdinal => state.Spool.ObserveNextContextFactOrdinal(state);
        internal void ReserveOwnedFrameDestinations(long bytes, int references) =>
            state.Spool.ReserveOwnedSourceFrameDestinations(state, bytes, references);
        internal Task RunAsync(Func<SqlIngress, CancellationToken, Task> actualProducer, CancellationToken token) =>
            state.Spool.RunIngressAsync(state, () => actualProducer(this, token), token);
        internal Task AppendAsync(ReadOnlyMemory<byte> borrowedFrame, CancellationToken token)
        {
            state.Spool.RequireIngress(state);
            var h = ValidateFrame(borrowedFrame.Span, state.Spool.Nonce, false);
            if ((ushort)h.Kind is < 1 or > 6 ||
                h.SourceRole != state.Role || h.SourceNamespace != state.SourceNamespace) throw Held();
            return state.Spool.AppendFactAsync(0, borrowedFrame, h, token);
        }
        public ValueTask DisposeAsync() => state.Spool.CloseIngress(state);
    }
    internal sealed class AccountIngress : IAsyncDisposable
    {
        private sealed class State(PhotoContextSpool spool, object owner, long ns, int ordinal, PhotoContextDocumentRole role, bool historical)
            : Ingress(spool, owner, ns)
        { internal readonly int Ordinal = ordinal; internal readonly PhotoContextDocumentRole Role = role; internal readonly uint SourceRole = historical ? 4u : 3u; }
        private readonly State state;
        private AccountIngress(State state) => this.state = state;
        internal static AccountIngress Bind(PhotoContextSpool spool, object owner, long ns, int ordinal,
            PhotoContextDocumentRole role, bool historical)
        { var state = new State(spool, owner, ns, ordinal, role, historical); spool.RegisterIngress(state); return new(state); }
        internal void CopyCaptureNonce(Span<byte> destination) => state.CopyNonce(destination);
        internal long NextFactOrdinal => state.Spool.ObserveNextContextFactOrdinal(state);
        internal void ReserveOwnedFrameDestinations(long bytes, int references) =>
            state.Spool.ReserveOwnedSourceFrameDestinations(state, bytes, references);
        // The genuine source producer is serial: it must zero/sever prior
        // normalization/DTO destinations before a subsequent document capture
        // or consumer settlement. This high-water admission does not authorize
        // overlapping retained document payloads or substitute for source custody.
        internal void ReserveModeledPayloadDestinations(long bytes, int references)
        {
            state.Spool.RequireIngress(state);
            if (bytes < 0 || references < 0) throw Held();
            var spool = state.Spool;
            var highBytes = Math.Max(spool.modeledPayloadHighWater, bytes);
            var highReferences = Math.Max(spool.modeledReferenceHighWater, references);
            spool.schedule.RequireMemoryDestination(spool.Slot(0),
                checked(SlotZeroFixedBytes + spool.borrowedFactHighWater + spool.sourceFrameHighWater + highBytes + spool.closedImageSummaryPayloadHighWater),
                checked(11 + spool.sourceFrameReferenceHighWater + highReferences + spool.closedImageSummaryReferenceHighWater));
            spool.modeledPayloadHighWater = highBytes; spool.modeledReferenceHighWater = highReferences;
        }
        internal Task RunAsync(Func<AccountIngress, CancellationToken, Task> actualProducer, CancellationToken token) =>
            state.Spool.RunIngressAsync(state, () => actualProducer(this, token), token);
        internal Task AppendAsync(ReadOnlyMemory<byte> borrowedFrame, CancellationToken token)
        {
            state.Spool.RequireIngress(state);
            var h = ValidateFrame(borrowedFrame.Span, state.Spool.Nonce, false);
            if ((ushort)h.Kind is < 7 or > 10 ||
                h.SourceRole != state.SourceRole || h.SourceNamespace != state.SourceNamespace ||
                h.DocumentOrdinal != state.Ordinal || h.DocumentRole != (uint)state.Role) throw Held();
            return state.Spool.AppendFactAsync(0, borrowedFrame, h, token);
        }
        public ValueTask DisposeAsync() => state.Spool.CloseIngress(state);
    }
    internal SqlIngress BindSqlIngress(object exactSourceOwner, long sourceNamespace, bool historical)
    {
        ArgumentNullException.ThrowIfNull(exactSourceOwner); if (sourceNamespace < 0) throw Held();
        return SqlIngress.Bind(this, exactSourceOwner, sourceNamespace, historical);
    }
    internal AccountIngress BindAccountIngress(object exactSourceOwner, long sourceNamespace, int ordinal,
        PhotoContextDocumentRole role, bool historical)
    {
        ArgumentNullException.ThrowIfNull(exactSourceOwner);
        if (sourceNamespace < 0 || ordinal < 0 || !Enum.IsDefined(role)) throw Held();
        return AccountIngress.Bind(this, exactSourceOwner, sourceNamespace, ordinal, role, historical);
    }
    private void RegisterIngress(Ingress state)
    {
        registry.RequirePhotoContextSpool(this);
        lock (gate)
        {
            RequireAdmission(CancellationToken.None);
            if (contextFrozen || Ingresses.Count >= budget.MaximumIngresses) throw Held();
            foreach (var existing in Ingresses) if (ReferenceEquals(existing.SourceOwner, state.SourceOwner)) throw Held();
            Ingresses.Add(state);
        }
    }
    private void RequireIngress(Ingress state)
    {
        lock (gate)
        {
            if (!created || contextFrozen || state.Complete || !Ingresses.Contains(state) ||
                !ReferenceEquals(state.Consumer, consumer) || !IsCurrentConsumer()) throw Held();
        }
    }
    private long ObserveNextContextFactOrdinal(Ingress state)
    {
        RequireIngress(state);
        lock (gate)
        {
            if (command is { Active: true } || command?.Actual is { IsCompleted: false }) throw Held();
            return contextFacts;
        }
    }
    private void ReserveOwnedSourceFrameDestinations(Ingress state, long bytes, int references)
    {
        RequireIngress(state);
        if (bytes < 0 || references < 0) throw Held();
        lock (gate)
        {
            if (command is { Active: true } || command?.Actual is { IsCompleted: false }) throw Held();
            var highBytes = Math.Max(sourceFrameHighWater, bytes);
            var highReferences = Math.Max(sourceFrameReferenceHighWater, references);
            schedule.RequireMemoryDestination(Slot(0),
                checked(SlotZeroFixedBytes + borrowedFactHighWater + modeledPayloadHighWater + highBytes + closedImageSummaryPayloadHighWater),
                checked(11 + modeledReferenceHighWater + highReferences + closedImageSummaryReferenceHighWater));
            sourceFrameHighWater = highBytes; sourceFrameReferenceHighWater = highReferences;
        }
    }
    private Task RunIngressAsync(Ingress state, Func<Task> actualProducer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualProducer);
        return RunConsumerAsync(async frame =>
        {
            lock (gate)
            { if (!Ingresses.Contains(state) || state.Complete || state.Close is not null || contextFrozen) throw Held(); state.Consumer = frame; }
            var actual = actualProducer(); frame.Child = actual; await actual.ConfigureAwait(false);
        }, token);
    }
    private ValueTask CloseIngress(Ingress state)
    {
        RequireNotCurrentUse();
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (state.Close is not null) return new(state.Close);
            if (!Ingresses.Contains(state)) throw Held();
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseIngressActualAsync(state, start.Task, state.Consumer?.Actual);
            state.Close = actual;
        }
        start.TrySetResult(); return new(actual);
    }
    private async Task CloseIngressActualAsync(Ingress state, Task start, Task? producer)
    {
        await start.ConfigureAwait(false);
        if (producer is not null) try { await producer.ConfigureAwait(false); } catch { /* Body A was retained by its actual copy frame. */ }
        lock (gate) state.Complete = true; // Actual copy join only, never a SQL/document close grant.
    }

    private readonly record struct Header(FactKind Kind, uint Flags, long Length, long Ordinal,
        long SourceNamespace, uint SourceRole, int SourceSlot, int Catalog, int Table, long SourceRow,
        long SourceRowId, long Occurrence, int DocumentOrdinal, uint DocumentRole, long DocumentRow,
        long ImageOrdinal, long SidecarOrdinal, long ImageLength, int Fields, ushort PairClass,
        ushort Integrity, uint PresenceBits, byte Authentication, byte Generation);
    private static Header ReadHeader(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> nonce)
    {
        if (bytes.Length < HeaderBytes || !bytes[..8].SequenceEqual("TPPCTX01"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]) != 1 || !bytes.Slice(32, 16).SequenceEqual(nonce) ||
            bytes.Slice(150, 10).IndexOfAnyExcept((byte)0) >= 0) throw Held();
        var h = new Header((FactKind)U16(bytes, 10), U32(bytes, 12), I64(bytes, 16), I64(bytes, 24),
            I64(bytes, 48), U32(bytes, 56), I32(bytes, 60), I32(bytes, 64), I32(bytes, 68), I64(bytes, 72),
            I64(bytes, 80), I64(bytes, 88), I32(bytes, 96), U32(bytes, 100), I64(bytes, 104), I64(bytes, 112),
            I64(bytes, 120), I64(bytes, 128), checked((int)U32(bytes, 136)), U16(bytes, 140), U16(bytes, 142),
            U32(bytes, 144), bytes[148], bytes[149]);
        if (!Enum.IsDefined(h.Kind) || h.Fields != FieldCount(h.Kind) || h.Length < HeaderBytes + DescriptorBytes * h.Fields ||
            h.Ordinal < 0 || h.SourceNamespace < 0 || h.PairClass > 9 || h.Integrity > 4 || h.Authentication > 2 ||
            h.Generation > 4 || (h.PresenceBits & 0xfc000000) != 0) throw Held();
        var sql = (ushort)h.Kind is >= 1 and <= 6;
        var document = (ushort)h.Kind is >= 7 and <= 10;
        var flags = sql ? HasRowId | (h.Kind == FactKind.SqlOccurrenceBinding ? HasOccurrence : 0) :
            document ? h.Kind is (FactKind.DocumentGooglePrincipal or FactKind.DocumentMicrosoftPrincipal) ? PrincipalParentTerminal : 0 :
            h.Kind is (FactKind.ClosedImageMaterial or FactKind.UnpublishedBinaryMaterial) ? HasImage | HasImageLength : 0;
        if ((h.Flags & ~flags) != 0) throw Held();
        Optional(h.Flags, HasRowId, h.SourceRowId, signed: true);
        Optional(h.Flags, HasOccurrence, h.Occurrence); Optional(h.Flags, HasImage, h.ImageOrdinal);
        Optional(h.Flags, HasSidecar, h.SidecarOrdinal); Optional(h.Flags, HasImageLength, h.ImageLength);
        if (sql)
        {
            if (h.SourceRole is not (1 or 2) || h.SourceSlot < 0 || h.Catalog < 0 || h.Table < 0 || h.SourceRow < 0 ||
                h.DocumentOrdinal != -1 || h.DocumentRole != 0 || h.DocumentRow != -1 ||
                h.Kind == FactKind.SqlOccurrenceBinding && (h.Flags & HasOccurrence) == 0) throw Held();
        }
        else if (document)
        {
            if (h.SourceRole is not (3 or 4) || h.SourceSlot != -1 || h.Catalog != -1 || h.Table != -1 || h.SourceRow != -1 ||
                h.DocumentOrdinal < 0 || h.DocumentRole is < 1 or > 6 || h.DocumentRow < 0) throw Held();
        }
        else if (h.SourceRole != 5 || h.SourceSlot != -1 || h.Catalog != -1 || h.Table != -1 || h.SourceRow != -1 ||
            h.DocumentOrdinal != -1 || h.DocumentRole != 0 || h.DocumentRow != -1) throw Held();
        if (h.Kind is not (FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial) && h.PresenceBits != 0) throw Held();
        if (sql || document)
        { if (h.PairClass != 0 || h.Integrity != 0 || h.Authentication != 0 || h.Generation != 0) throw Held(); }
        else if (h.Kind is (FactKind.ClosedImageMaterial or FactKind.UnpublishedBinaryMaterial) &&
            (h.Flags & (HasImage | HasImageLength)) != (HasImage | HasImageLength)) throw Held();
        if (h.ImageOrdinal > 0x00ffffffffffffff || h.SidecarOrdinal > 0x00ffffffffffffff) throw Held();
        return h;
    }
    private static void Optional(uint flags, uint bit, long value, bool signed = false)
    { if ((flags & bit) == 0 ? value != -1 : !signed && value < 0) throw Held(); }
    private static int FieldCount(FactKind kind) => kind switch
    {
        FactKind.SqlAccount => 4, FactKind.SqlContact => 11, FactKind.SqlRemovalPointer => 4,
        FactKind.SqlRemovalPreimage => 8, FactKind.SqlRemovalIntent => 6, FactKind.SqlOccurrenceBinding => 0,
        FactKind.DocumentAccount => 8, FactKind.DocumentTerminalReceipt => 10, FactKind.DocumentGooglePrincipal => 2,
        FactKind.DocumentMicrosoftPrincipal => 4, FactKind.ClosedImageMaterial => 6,
        FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial => 14,
        FactKind.PhotoControlMaterial or FactKind.UnpublishedBinaryMaterial => 2, _ => throw Held()
    };
    private readonly record struct Field(byte Kind, byte Presence, byte Encoding, long Numeric, long Length, long Offset);
    private static Field FieldAt(ReadOnlySpan<byte> prefix, Header h, int ordinal)
    {
        if ((uint)ordinal >= (uint)h.Fields || prefix.Length < HeaderBytes + DescriptorBytes * h.Fields) throw Held();
        long offset = HeaderBytes + DescriptorBytes * h.Fields;
        for (var index = 0; index < ordinal; index++) offset = checked(offset + I64(prefix, HeaderBytes + index * DescriptorBytes + 16));
        var d = prefix.Slice(HeaderBytes + ordinal * DescriptorBytes, DescriptorBytes);
        return new(d[2], d[3], d[4], I64(d, 8), I64(d, 16), offset);
    }
    private static Header ValidateFrame(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> nonce, bool material)
    {
        var h = ReadHeader(bytes, nonce);
        if (h.Length != bytes.Length || material != ((ushort)h.Kind >= 32)) throw Held();
        long end = HeaderBytes + DescriptorBytes * h.Fields;
        for (var ordinal = 0; ordinal < h.Fields; ordinal++)
        {
            var d = bytes.Slice(HeaderBytes + ordinal * DescriptorBytes, DescriptorBytes);
            var field = FieldAt(bytes, h, ordinal);
            if (U16(d, 0) != ordinal || d[5] != 0 || U16(d, 6) != 0 || field.Kind > 7 || field.Presence > 3 ||
                field.Encoding > 3 || field.Length < 0 || field.Length > int.MaxValue) throw Held();
            end = checked(end + field.Length); if (end > bytes.Length) throw Held();
            var payload = bytes.Slice(checked((int)field.Offset), checked((int)field.Length));
            ValidateField(h, ordinal, field, payload);
        }
        if (end != bytes.Length) throw Held();
        if (h.Kind == FactKind.ClosedImageMaterial)
        {
            var chunks = FieldAt(bytes, h, 5).Numeric;
            if (h.ImageLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                (h.ImageLength == 0) != (chunks == 0) || chunks > h.ImageLength ||
                h.ImageLength > checked(chunks * Chunk)) throw Held();
        }
        return h;
    }
    private static void ValidateField(Header h, int ordinal, Field f, ReadOnlySpan<byte> payload)
    {
        var sql = (ushort)h.Kind <= 6;
        var metadata = h.Kind is (FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial);
        var expected = ExpectedKind(h.Kind, ordinal);
        var optional = OptionalField(h.Kind, ordinal);
        if (metadata && ordinal == 6 && f.Presence == 1) throw Held(); // CachedAtUtc is nonnullable.
        if (f.Presence is 0 or 1)
        {
            if (!optional || sql && f.Presence == 0 || f.Kind != (expected == 6 ? 6 : 0) ||
                f.Encoding != 0 || f.Numeric != 0 || f.Length != 0) throw Held();
        }
        else
        {
            if (f.Kind != expected) throw Held();
            if (f.Kind == 1)
            { if (f.Presence != 3 || f.Encoding != 0 || f.Length != 0) throw Held(); }
            else if (f.Kind == 3)
            {
                if (f.Numeric != 0 || f.Encoding == 0 || (f.Presence == 2 ? f.Length != 0 : f.Length == 0)) throw Held();
                if (!sql && f.Encoding != 1) throw Held();
                _ = f.Encoding == 1 ? Utf8.GetCharCount(payload) : f.Encoding == 2 ? Utf16Le.GetCharCount(payload) : Utf16Be.GetCharCount(payload);
            }
            else if (f.Kind == 4)
            {
                if (f.Numeric != 0 || f.Encoding != 0 || f.Presence != 3 || payload.Length != 32) throw Held();
            }
            else if (f.Kind == 5)
            {
                if (f.Numeric != 0 || f.Encoding != 0 || f.Presence != 3 || payload.Length != 10) throw Held();
                var ticks = I64(payload, 0); var minutes = BinaryPrimitives.ReadInt16LittleEndian(payload[8..]);
                if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks || minutes is < -840 or > 840) throw Held();
                var utc = checked(ticks - minutes * TimeSpan.TicksPerMinute);
                if (utc < DateTime.MinValue.Ticks || utc > DateTime.MaxValue.Ticks) throw Held();
            }
            else if (f.Kind == 6)
            { if (f.Encoding != 0 || f.Numeric != 0 || f.Length != 0) throw Held(); }
            else if (f.Kind == 7)
            { if (f.Presence != 3 || f.Encoding != 0 || f.Numeric != 0) throw Held(); ValidateNative(payload); }
            else throw Held();
        }
        if (metadata && ordinal < 13 && f.Presence != ((h.PresenceBits >> (2 * ordinal)) & 3)) throw Held();
        if (f.Kind == 1 && f.Presence == 3)
        {
            if (h.Kind == FactKind.SqlAccount && ordinal == 3 && f.Numeric is not (0 or 1) ||
                h.Kind == FactKind.SqlRemovalIntent && ordinal == 5 && f.Numeric is not (0 or 1) ||
                h.Kind == FactKind.DocumentAccount && ordinal == 4 && f.Numeric is not (0 or 1) ||
                h.Kind == FactKind.DocumentAccount && ordinal is >= 5 and <= 7 && f.Numeric is < 0 or > 3 ||
                h.Kind == FactKind.DocumentTerminalReceipt && ordinal == 9 && f.Numeric is < 0 or > 3 ||
                h.Kind == FactKind.SqlRemovalPreimage && ordinal >= 5 && f.Numeric < 0 ||
                metadata && ordinal == 5 && f.Numeric < 0 ||
                h.Kind == FactKind.ClosedImageMaterial && ordinal == 3 && f.Numeric is < 1 or > 4 ||
                h.Kind == FactKind.ClosedImageMaterial && ordinal == 4 && f.Numeric != 1 ||
                h.Kind == FactKind.ClosedImageMaterial && ordinal == 5 &&
                    (f.Numeric < 0 || f.Numeric > ProfileTransferEnvelopeLimits.MaximumChunks)) throw Held();
        }
    }
    private static byte ExpectedKind(FactKind kind, int ordinal) => kind switch
    {
        FactKind.SqlAccount => ordinal == 3 ? (byte)1 : (byte)3,
        FactKind.SqlContact => ordinal == 10 ? (byte)7 : (byte)3,
        FactKind.SqlRemovalPointer => ordinal == 3 ? (byte)7 : (byte)3,
        FactKind.SqlRemovalPreimage => ordinal >= 5 ? (byte)1 : (byte)3,
        FactKind.SqlRemovalIntent => ordinal == 5 ? (byte)1 : (byte)3,
        FactKind.DocumentAccount => ordinal >= 4 ? (byte)1 : (byte)3,
        FactKind.DocumentTerminalReceipt => ordinal is 3 or 8 or 9 ? (byte)1 : (byte)3,
        FactKind.DocumentGooglePrincipal or FactKind.DocumentMicrosoftPrincipal => 3,
        FactKind.ClosedImageMaterial => ordinal switch
        { 0 => 7, 1 => 3, 2 => 4, _ => 1 },
        FactKind.UnpublishedBinaryMaterial => ordinal == 0 ? (byte)7 : (byte)4,
        FactKind.PhotoControlMaterial => ordinal == 0 ? (byte)7 : (byte)3,
        FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial => ordinal switch
        { 5 => 1, 6 or 7 => 5, 8 => 3, >= 9 and <= 12 => 6, 13 => 7, _ => 3 },
        _ => throw Held()
    };
    private static bool OptionalField(FactKind kind, int ordinal) => kind switch
    {
        FactKind.SqlAccount => ordinal == 2,
        FactKind.SqlContact => ordinal is 1 or 2 or >= 4 and <= 9,
        FactKind.DocumentAccount => ordinal is 2 or 3,
        FactKind.DocumentTerminalReceipt => ordinal is 4 or 8,
        FactKind.DocumentMicrosoftPrincipal => ordinal == 3,
        FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial => ordinal is 3 or 6 or 7 or 8 or >= 9 and <= 12,
        _ => false
    };
    private static void ValidateNative(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 2) throw Held(); var count = U16(payload, 0); if (count == 0) throw Held(); var at = 2;
        for (var component = 0; component < count; component++)
        {
            if (payload.Length - at < 4) throw Held(); var length = checked((int)U32(payload, at)); at += 4;
            if (length <= 0 || length > payload.Length - at) throw Held();
            var text = payload.Slice(at, length); _ = Utf8.GetCharCount(text);
            if (text.IndexOf((byte)0) >= 0 || text.IndexOf((byte)'/') >= 0) throw Held();
            at = checked(at + length);
        }
        if (at != payload.Length) throw Held();
    }
    private Task AppendFactAsync(int tape, ReadOnlyMemory<byte> bytes, Header h, CancellationToken token) =>
        RunCommandAsync(tape, async frame =>
        {
            if (tape == 0 ? contextFrozen : materialFrozen) throw Held();
            if (tape == 4 && h.Kind == FactKind.ClosedImageMaterial && liveClosedImageCheckpointStarted) throw Held();
            var ordinal = tape == 0 ? contextFacts : materialFacts;
            if (h.Ordinal != ordinal) throw Held();
            var multiplicity = h.Kind is (FactKind.SqlContact or FactKind.SqlRemovalPointer) ? 2 : 1;
            var nextIndexes = checked((tape == 0 ? contextIndexes : materialIndexes) + multiplicity);
            if (nextIndexes > (tape == 0 ? budget.MaximumContextIndexes : budget.MaximumMaterialIndexes)) throw Held();
            schedule.ReserveSlotGrowth(Slot(tape), checked(Tape(tape).PrivateContextLength(this) + bytes.Length));
            for (var at = 0; at < bytes.Length;)
            {
                var amount = Math.Min(Chunk, bytes.Length - at);
                var actual = Tape(tape).WriteAsync(bytes.Slice(at, amount), token); frame.Child = actual;
                await actual.ConfigureAwait(false); at += amount;
            }
            if (tape == 0) { contextFacts++; contextIndexes = nextIndexes; }
            else { materialFacts++; materialIndexes = nextIndexes; }
            return true;
        }, token);

    internal Task RunMaterialCaptureAsync(object exactPhotoOwner, Func<CancellationToken, Task> actualProducer, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); ArgumentNullException.ThrowIfNull(actualProducer);
        if (!contextFrozen || materialFrozen) throw Held();
        RequireNotCurrentUse();
        schedule.ReservePhotoMaterialContextReadOwner(this); // Before added serial join/control factories.
        return RunConsumerAsync(async frame =>
        {
            frame.MaterialCapture = true;
            await RunMaterialProducerAsync(frame, actualProducer, token).ConfigureAwait(false);
        }, token);
    }
    // Read-only material numbering and pre-effect source-frame overlap admission.
    // Neither method grants a path, source read or completed image certificate.
    internal long ObserveNextMaterialFactOrdinal(object exactPhotoOwner)
    {
        RequirePhotoOwner(exactPhotoOwner);
        lock (gate)
        {
            RequireCurrentMaterialCapture();
            return materialFacts;
        }
    }
    internal void ReserveMaterialSourceFrameDestinations(object exactPhotoOwner, long bytes, int references)
    {
        RequirePhotoOwner(exactPhotoOwner);
        if (bytes < 0 || references < 0) throw Held();
        lock (gate)
        {
            RequireCurrentMaterialCapture();
            var highBytes = Math.Max(sourceFrameHighWater, bytes);
            var highReferences = Math.Max(sourceFrameReferenceHighWater, references);
            schedule.RequireMemoryDestination(Slot(0),
                checked(SlotZeroFixedBytes + borrowedFactHighWater + modeledPayloadHighWater + highBytes + closedImageSummaryPayloadHighWater),
                checked(11 + modeledReferenceHighWater + highReferences + closedImageSummaryReferenceHighWater));
            sourceFrameHighWater = highBytes; sourceFrameReferenceHighWater = highReferences;
        }
    }
    private void RequireCurrentMaterialCapture()
    {
        if (!created || !contextFrozen || materialFrozen || closing || !IsCurrentConsumer() ||
            consumer is not { MaterialCapture: true } || command is { Active: true } ||
            command?.Actual is { IsCompleted: false } || consumer.MaterialContextReadAdmissionClosed) throw Held();
        RequireMaterialContextReadIdle();
    }
    internal void CopyMaterialCaptureNonce(object exactPhotoOwner, Span<byte> destination)
    { RequirePhotoOwner(exactPhotoOwner); if (!IsCurrentConsumer() || destination.Length != 16) throw Held(); Nonce.CopyTo(destination); }
    internal Task AppendClosedImageAsync(object exactPhotoOwner,
        ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualClosedImage,
        ReadOnlyMemory<byte> independentlyModeledFact, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); if (!IsCurrentConsumer()) throw Held();
        var terminal = actualClosedImage.RequireClosedKnown(registry); var reference = actualClosedImage.Reference;
        var h = ValidateFrame(independentlyModeledFact.Span, Nonce, true);
        if (h.Kind is not (FactKind.ClosedImageMaterial or FactKind.UnpublishedBinaryMaterial) ||
            reference.Root != ProfileTransferAssetRootKind.ContactPhotoCache || reference.ArchiveOperationNamespace != archiveNamespace ||
            h.ImageOrdinal != reference.RecordOrdinal || h.ImageLength != terminal.ActualPlaintextLength ||
            (h.Kind == FactKind.ClosedImageMaterial ? reference.Type != ProfileTransferAssetType.PhotoImage : reference.Type != ProfileTransferAssetType.RemovalOrHistoricalPhoto)) throw Held();
        if (h.Kind == FactKind.ClosedImageMaterial)
        {
            ReserveClosedImageSummaryDestinations(); // Before the actual summary wrapper factory.
            var actualSummary = actualClosedImage.RequireClosedSummary(registry);
            if (actualSummary.Header.RecordOrdinal != h.ImageOrdinal || actualSummary.Header.Type != reference.Type ||
                actualSummary.Terminal.RecordOrdinal != h.ImageOrdinal ||
                FieldAt(independentlyModeledFact.Span, h, 3).Numeric != (byte)actualSummary.Header.ReferenceDisposition ||
                FieldAt(independentlyModeledFact.Span, h, 4).Numeric != actualSummary.Header.PortableContentSchemaVersion ||
                FieldAt(independentlyModeledFact.Span, h, 5).Numeric != actualSummary.Terminal.ActualContentChunkCount) throw Held();
        }
        // Kind32 keeps its digest at ordinal2; appended integers are not digests.
        var digest = FieldAt(independentlyModeledFact.Span, h,
            h.Kind == FactKind.ClosedImageMaterial ? 2 : h.Fields - 1);
        var rawDigest = independentlyModeledFact.Span.Slice(checked((int)digest.Offset), 32);
        if (terminal.PlaintextSha256.Length != 64) throw Held();
        for (var index = 0; index < rawDigest.Length; index++)
            if (rawDigest[index] != (Hex(terminal.PlaintextSha256[2 * index]) << 4 | Hex(terminal.PlaintextSha256[2 * index + 1]))) throw Held();
        return AppendFactAsync(4, independentlyModeledFact, h, token);
    }
    internal Task AppendDeferredSidecarAsync(object exactPhotoOwner, ReadOnlyMemory<byte> independentlyModeledFact, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); if (!IsCurrentConsumer()) throw Held();
        var h = ValidateFrame(independentlyModeledFact.Span, Nonce, true);
        if (h.Kind is not (FactKind.DeferredSidecarMaterial or FactKind.PhotoControlMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial)) throw Held();
        return AppendFactAsync(4, independentlyModeledFact, h, token);
    }
    private static int Hex(char value) => value is >= '0' and <= '9' ? value - '0' : value is >= 'a' and <= 'f' ? value - 'a' + 10 : throw Held();

    internal Task FreezeContextsAndPrepareDirectoryAsync(CancellationToken token) =>
        RunCommandAsync(-1, async frame =>
        {
            lock (gate)
            {
                if (contextFrozen || materialFrozen) throw Held();
                foreach (var ingress in Ingresses)
                    if (!ingress.Complete || ingress.Close is not { IsCompletedSuccessfully: true }) throw Held();
            }
            await FreezeTapeAsync(frame, 0, token).ConfigureAwait(false);
            await BuildDirectoryAsync(frame, 0, 1, contextFacts, contextIndexes, token).ConfigureAwait(false);
            lock (gate) contextFrozen = true;
            return true;
        }, token);
    internal Task FreezeMaterialsAndPrepareDirectoryAsync(CancellationToken token) =>
        RunCommandAsync(-1, async frame =>
        {
            if (!contextFrozen || materialFrozen) throw Held();
            await FreezeTapeAsync(frame, 4, token).ConfigureAwait(false);
            await ResetScratchAsync(frame, 2, token).ConfigureAwait(false);
            await ResetScratchAsync(frame, 3, token).ConfigureAwait(false);
            await BuildDirectoryAsync(frame, 4, 5, materialFacts, materialIndexes, token).ConfigureAwait(false);
            lock (gate) materialFrozen = true;
            return true;
        }, token);
    private async Task FreezeTapeAsync(Frame frame, int tape, CancellationToken token)
    {
        var actual = Tape(tape).FreezePrivateContextReadAsync(this, token); frame.Child = actual;
        await actual.ConfigureAwait(false);
        var eof = Tape(tape).ReadPrivateContextChunkAsync(this, Tape(tape).PrivateContextLength(this), indexA!.AsMemory(0, 1), token);
        frame.Child = eof; if (await eof.ConfigureAwait(false) != 0) throw Held();
    }
    private async Task ResetScratchAsync(Frame frame, int tape, CancellationToken token)
    {
        if (tape is not (2 or 3)) throw Held();
        var actual = Tape(tape).ResetPrivateContextScratchAsync(this, token); frame.Child = actual;
        await actual.ConfigureAwait(false); schedule.NoteActualScratchReset(Slot(tape), Tape(tape));
    }
    private async Task WriteTapeAsync(Frame frame, int tape, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        schedule.ReserveSlotGrowth(Slot(tape), checked(Tape(tape).PrivateContextLength(this) + bytes.Length));
        for (var at = 0; at < bytes.Length;)
        {
            var amount = Math.Min(Chunk, bytes.Length - at);
            var actual = Tape(tape).WriteAsync(bytes.Slice(at, amount), token); frame.Child = actual;
            await actual.ConfigureAwait(false); at += amount;
        }
    }
    private async Task ReadFullyAsync(Frame frame, int tape, long offset, Memory<byte> destination, CancellationToken token)
    {
        for (var at = 0; at < destination.Length;)
        {
            var amount = Math.Min(Chunk, destination.Length - at);
            var actual = tape == 4 && !materialFrozen && liveClosedImageCommand is not null
                ? Tape(tape).ReadAppendablePhotoMaterialChunkAsync(this, liveClosedImagePrefixEnd,
                    checked(offset + at), destination.Slice(at, amount), token)
                : Tape(tape).ReadPrivateContextChunkAsync(this, checked(offset + at), destination.Slice(at, amount), token);
            frame.Child = actual; var read = await actual.ConfigureAwait(false);
            if (read <= 0 || read > amount) throw Held(); at += read;
        }
    }
    private async Task<Header> ReadPrefixAsync(Frame frame, int tape, long offset, byte[] buffer, CancellationToken token)
    {
        await ReadFullyAsync(frame, tape, offset, buffer.AsMemory(0, HeaderBytes), token).ConfigureAwait(false);
        var h = ReadHeader(buffer, Nonce);
        if (offset < 0 || h.Length > Tape(tape).PrivateContextLength(this) - offset) throw Held();
        if (h.Fields != 0)
            await ReadFullyAsync(frame, tape, checked(offset + HeaderBytes), buffer.AsMemory(HeaderBytes, h.Fields * DescriptorBytes), token).ConfigureAwait(false);
        return h;
    }
    private readonly record struct Index(ushort Kind, ushort Flags, uint KeyCount, long Namespace, long Ordinal,
        long Offset, long Length, long Occurrence, long NativeOffset, long NativeLength,
        long AccountOffset, int AccountLength, int ContactLength, long ContactOffset);
    private static void EncodeIndex(Span<byte> bytes, Index index)
    {
        bytes.Clear(); BinaryPrimitives.WriteUInt16LittleEndian(bytes, index.Kind);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[2..], index.Flags); BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], index.KeyCount);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], index.Namespace); BinaryPrimitives.WriteInt64LittleEndian(bytes[16..], index.Ordinal);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[24..], index.Offset); BinaryPrimitives.WriteInt64LittleEndian(bytes[32..], index.Length);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[40..], index.Occurrence); BinaryPrimitives.WriteInt64LittleEndian(bytes[48..], index.NativeOffset);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[56..], index.NativeLength); BinaryPrimitives.WriteInt64LittleEndian(bytes[64..], index.AccountOffset);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[72..], index.AccountLength); BinaryPrimitives.WriteInt32LittleEndian(bytes[76..], index.ContactLength);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[80..], index.ContactOffset);
    }
    private static Index DecodeIndex(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != IndexBytes || bytes[88..].IndexOfAnyExcept((byte)0) >= 0) throw Held();
        var index = new Index(U16(bytes, 0), U16(bytes, 2), U32(bytes, 4), I64(bytes, 8), I64(bytes, 16), I64(bytes, 24),
            I64(bytes, 32), I64(bytes, 40), I64(bytes, 48), I64(bytes, 56), I64(bytes, 64), I32(bytes, 72), I32(bytes, 76), I64(bytes, 80));
        if (index.Namespace < 0 || index.Ordinal < 0 || index.Offset < 0 || index.Length < HeaderBytes ||
            index.KeyCount > 3 || (index.Flags & ~0x1ff) != 0 || index.Occurrence < -1 ||
            index.NativeLength < 0 || index.AccountLength < 0 || index.ContactLength < 0) throw Held();
        if ((index.Flags & 256) == 0 ? index.NativeOffset != -1 || index.NativeLength != 0 : index.NativeOffset < 0 || index.NativeLength < 2) throw Held();
        ValidateIndexText(index.Flags, 0, 4, index.AccountOffset, index.AccountLength);
        ValidateIndexText(index.Flags, 2, 6, index.ContactOffset, index.ContactLength);
        return index;
    }
    private static void ValidateIndexText(ushort flags, int encodingShift, int presenceShift, long offset, int length)
    {
        var presence = (flags >> presenceShift) & 3; var encoding = (flags >> encodingShift) & 3;
        if (presence is 0 or 1 ? offset != -1 || length != 0 || encoding != 0 :
            offset < 0 || encoding == 0 || (presence == 2 ? length != 0 : length == 0)) throw Held();
    }
    private static Index MakeIndex(Header h, ReadOnlySpan<byte> prefix, long offset, ushort keyKind, bool nativeOnly)
    {
        var accountOrdinal = h.Kind switch
        { FactKind.SqlAccount or FactKind.SqlRemovalPreimage or FactKind.SqlRemovalIntent or FactKind.SqlRemovalPointer or FactKind.DocumentAccount or FactKind.DocumentTerminalReceipt => 0,
            FactKind.SqlContact => 1, _ => -1 };
        var contactOrdinal = h.Kind is (FactKind.SqlContact or FactKind.SqlRemovalPointer) ? h.Kind == FactKind.SqlContact ? 0 : 1 : -1;
        var nativeOrdinal = h.Kind switch
        { FactKind.SqlContact => 10, FactKind.SqlRemovalPointer => 3, FactKind.ClosedImageMaterial or FactKind.UnpublishedBinaryMaterial or FactKind.PhotoControlMaterial => 0,
            FactKind.DeferredSidecarMaterial or FactKind.UnpublishedOrOrphanMetadataMaterial => 13, _ => -1 };
        if (nativeOnly) { accountOrdinal = -1; contactOrdinal = -1; }
        else if ((ushort)h.Kind <= 10) nativeOrdinal = -1;
        Field account = accountOrdinal < 0 ? default : FieldAt(prefix, h, accountOrdinal);
        Field contact = contactOrdinal < 0 ? default : FieldAt(prefix, h, contactOrdinal);
        Field native = nativeOrdinal < 0 ? default : FieldAt(prefix, h, nativeOrdinal);
        var flags = (ushort)(account.Encoding | contact.Encoding << 2 | account.Presence << 4 | contact.Presence << 6 | (nativeOrdinal < 0 ? 0 : 256));
        return new(keyKind, flags, (uint)((account.Presence >= 2 ? 1 : 0) + (contact.Presence >= 2 ? 1 : 0) + (nativeOrdinal < 0 ? 0 : 1)),
            h.SourceNamespace, h.Ordinal, offset, h.Length, h.Occurrence,
            nativeOrdinal < 0 ? -1 : checked(offset + native.Offset), nativeOrdinal < 0 ? 0 : native.Length,
            account.Presence < 2 ? -1 : checked(offset + account.Offset), checked((int)account.Length), checked((int)contact.Length),
            contact.Presence < 2 ? -1 : checked(offset + contact.Offset));
    }
    private async Task BuildDirectoryAsync(Frame frame, int dataTape, int finalTape, long facts, long indexes, CancellationToken token)
    {
        long offset = 0, ordinal = 0, emitted = 0;
        while (offset < Tape(dataTape).PrivateContextLength(this))
        {
            var h = await ReadPrefixAsync(frame, dataTape, offset, headerA!, token).ConfigureAwait(false);
            if (h.Ordinal != ordinal++ || dataTape == 0 != ((ushort)h.Kind < 32)) throw Held();
            var keyKind = h.Kind == FactKind.SqlRemovalPointer ? (ushort)2 : (ushort)h.Kind;
            EncodeIndex(indexA!, MakeIndex(h, headerA!, offset, keyKind, false));
            await WriteTapeAsync(frame, 2, indexA!, token).ConfigureAwait(false); emitted++;
            if (h.Kind is (FactKind.SqlContact or FactKind.SqlRemovalPointer))
            {
                EncodeIndex(indexA!, MakeIndex(h, headerA!, offset, 3, true));
                await WriteTapeAsync(frame, 2, indexA!, token).ConfigureAwait(false); emitted++;
            }
            offset = checked(offset + h.Length);
        }
        if (offset != Tape(dataTape).PrivateContextLength(this) || ordinal != facts || emitted != indexes) throw Held();
        await FreezeTapeAsync(frame, 2, token).ConfigureAwait(false);
        var sorted = await SortDirectoryAsync(frame, dataTape, indexes, token).ConfigureAwait(false);
        for (long at = 0; at < checked(indexes * IndexBytes);)
        {
            var amount = (int)Math.Min(Chunk, checked(indexes * IndexBytes) - at);
            await ReadFullyAsync(frame, sorted, at, compareA!.AsMemory(0, amount), token).ConfigureAwait(false);
            await WriteTapeAsync(frame, finalTape, compareA.AsMemory(0, amount), token).ConfigureAwait(false); at += amount;
        }
        await FreezeTapeAsync(frame, finalTape, token).ConfigureAwait(false);
        if (Tape(finalTape).PrivateContextLength(this) != checked(indexes * IndexBytes)) throw Held();
        // Verify sorted adjacency with the exact same full-scalar comparator.
        for (long at = 1; at < indexes; at++)
        {
            await ReadFullyAsync(frame, finalTape, checked((at - 1) * IndexBytes), indexA!, token).ConfigureAwait(false);
            await ReadFullyAsync(frame, finalTape, checked(at * IndexBytes), indexB!, token).ConfigureAwait(false);
            var first = DecodeIndex(indexA!); var second = DecodeIndex(indexB!);
            if (await CompareIndexAsync(frame, dataTape, first, second, token).ConfigureAwait(false) >= 0) throw Held();
        }
    }
    private async Task<int> SortDirectoryAsync(Frame frame, int dataTape, long count, CancellationToken token)
    {
        await ResetScratchAsync(frame, 3, token).ConfigureAwait(false);
        for (long start = 0; start < count; start += RunRecords)
        {
            var amount = (int)Math.Min(RunRecords, count - start);
            await ReadFullyAsync(frame, 2, checked(start * IndexBytes), runA!.AsMemory(0, amount * IndexBytes), token).ConfigureAwait(false);
            byte[] source = runA!, destination = runB!;
            for (var width = 1; width < amount; width *= 2)
            {
                for (var left = 0; left < amount; left += 2 * width)
                {
                    var middle = Math.Min(left + width, amount); var end = Math.Min(left + 2 * width, amount);
                    var a = left; var b = middle;
                    for (var target = left; target < end; target++)
                    {
                        var takeFirst = b == end || a < middle && await CompareIndexAsync(frame, dataTape,
                            DecodeIndex(source.AsSpan(a * IndexBytes, IndexBytes)), DecodeIndex(source.AsSpan(b * IndexBytes, IndexBytes)), token).ConfigureAwait(false) <= 0;
                        source.AsMemory((takeFirst ? a++ : b++) * IndexBytes, IndexBytes).CopyTo(destination.AsMemory(target * IndexBytes, IndexBytes));
                    }
                }
                (source, destination) = (destination, source);
            }
            await WriteTapeAsync(frame, 3, source.AsMemory(0, amount * IndexBytes), token).ConfigureAwait(false);
        }
        await FreezeTapeAsync(frame, 3, token).ConfigureAwait(false);
        var input = 3;
        for (long width = RunRecords; width < count; width = checked(width * 2))
        {
            var output = 5 - input; await ResetScratchAsync(frame, output, token).ConfigureAwait(false);
            for (long left = 0; left < count; left = checked(left + 2 * width))
            {
                var middle = Math.Min(checked(left + width), count); var end = Math.Min(checked(left + 2 * width), count);
                var a = left; var b = middle; var aLoaded = false; var bLoaded = false;
                while (a < middle || b < end)
                {
                    if (a < middle && !aLoaded) { await ReadFullyAsync(frame, input, checked(a * IndexBytes), indexA!, token).ConfigureAwait(false); aLoaded = true; }
                    if (b < end && !bLoaded) { await ReadFullyAsync(frame, input, checked(b * IndexBytes), indexB!, token).ConfigureAwait(false); bLoaded = true; }
                    var takeFirst = b == end || a < middle && await CompareIndexAsync(frame, dataTape, DecodeIndex(indexA!), DecodeIndex(indexB!), token).ConfigureAwait(false) <= 0;
                    await WriteTapeAsync(frame, output, takeFirst ? indexA! : indexB!, token).ConfigureAwait(false);
                    if (takeFirst) { a++; aLoaded = false; } else { b++; bLoaded = false; }
                }
            }
            await FreezeTapeAsync(frame, output, token).ConfigureAwait(false); input = output;
        }
        if (Tape(input).PrivateContextLength(this) != checked(count * IndexBytes)) throw Held();
        return input;
    }
    private async Task<int> CompareIndexAsync(Frame frame, int tape, Index a, Index b, CancellationToken token)
    {
        var result = a.Namespace.CompareTo(b.Namespace); if (result != 0) return result;
        result = a.Kind.CompareTo(b.Kind); if (result != 0) return result;
        result = ((a.Flags >> 8) & 1).CompareTo((b.Flags >> 8) & 1); if (result != 0) return result;
        if ((a.Flags & 256) != 0)
        { result = await CompareNativeAsync(frame, tape, a.NativeOffset, a.NativeLength, b.NativeOffset, b.NativeLength, token).ConfigureAwait(false); if (result != 0) return result; }
        result = ((a.Flags >> 4) & 3).CompareTo((b.Flags >> 4) & 3); if (result != 0) return result;
        if (((a.Flags >> 4) & 3) >= 2)
        { result = await CompareTextAsync(frame, tape, a.AccountOffset, a.AccountLength, a.Flags & 3, b.AccountOffset, b.AccountLength, b.Flags & 3, token).ConfigureAwait(false); if (result != 0) return result; }
        result = ((a.Flags >> 6) & 3).CompareTo((b.Flags >> 6) & 3); if (result != 0) return result;
        if (((a.Flags >> 6) & 3) >= 2)
        { result = await CompareTextAsync(frame, tape, a.ContactOffset, a.ContactLength, (a.Flags >> 2) & 3, b.ContactOffset, b.ContactLength, (b.Flags >> 2) & 3, token).ConfigureAwait(false); if (result != 0) return result; }
        var ha = await ReadPrefixAsync(frame, tape, a.Offset, headerA!, token).ConfigureAwait(false);
        var hb = await ReadPrefixAsync(frame, tape, b.Offset, headerB!, token).ConfigureAwait(false);
        result = ha.SourceSlot.CompareTo(hb.SourceSlot); if (result != 0) return result;
        result = ha.Catalog.CompareTo(hb.Catalog); if (result != 0) return result;
        result = ha.Table.CompareTo(hb.Table); if (result != 0) return result;
        result = ha.SourceRow.CompareTo(hb.SourceRow); if (result != 0) return result;
        result = ha.DocumentOrdinal.CompareTo(hb.DocumentOrdinal); if (result != 0) return result;
        result = ha.DocumentRole.CompareTo(hb.DocumentRole); if (result != 0) return result;
        result = ha.DocumentRow.CompareTo(hb.DocumentRow); if (result != 0) return result;
        result = (ha.Flags & PrincipalParentTerminal).CompareTo(hb.Flags & PrincipalParentTerminal); if (result != 0) return result;
        return a.Ordinal.CompareTo(b.Ordinal);
    }
    private async Task<int> CompareTextAsync(Frame frame, int tape, long aOffset, long aLength, int aEncoding,
        long bOffset, long bLength, int bEncoding, CancellationToken token)
    {
        var a = new ScalarCursor(this, frame, tape, compareA!, aOffset, aLength, aEncoding);
        var b = new ScalarCursor(this, frame, tape, compareB!, bOffset, bLength, bEncoding);
        while (true)
        { var x = await a.NextAsync(token).ConfigureAwait(false); var y = await b.NextAsync(token).ConfigureAwait(false); var result = x.CompareTo(y); if (result != 0 || x < 0) return result; }
    }
    private async Task<int> CompareNativeAsync(Frame frame, int tape, long aOffset, long aLength, long bOffset, long bLength, CancellationToken token)
    {
        var a = new NativeCursor(this, frame, tape, compareA!, aOffset, aLength);
        var b = new NativeCursor(this, frame, tape, compareB!, bOffset, bLength);
        while (true)
        { var x = await a.NextAsync(token).ConfigureAwait(false); var y = await b.NextAsync(token).ConfigureAwait(false); var result = x.CompareTo(y); if (result != 0 || x < 0) return result; }
    }
    private sealed class ScalarCursor(PhotoContextSpool owner, Frame frame, int tape, byte[] buffer, long start, long length, int encoding)
    {
        private long position, cacheOffset = -1;
        private int cached;
        internal async Task<int> ByteAsync(CancellationToken token)
        {
            if (position == length) return -1;
            var absolute = checked(start + position);
            if (cacheOffset < 0 || absolute < cacheOffset || absolute >= checked(cacheOffset + cached))
            {
                var amount = (int)Math.Min(Chunk, length - position);
                await owner.ReadFullyAsync(frame, tape, absolute, buffer.AsMemory(0, amount), token).ConfigureAwait(false);
                cacheOffset = absolute; cached = amount;
            }
            position++; return buffer[checked((int)(absolute - cacheOffset))];
        }
        internal async Task<int> NextAsync(CancellationToken token)
        {
            var first = await ByteAsync(token).ConfigureAwait(false); if (first < 0) return -1;
            if (encoding == 1)
            {
                if (first < 128) return first;
                int count, scalar, minimum;
                if (first is >= 0xc2 and <= 0xdf) { count = 1; scalar = first & 31; minimum = 0x80; }
                else if (first is >= 0xe0 and <= 0xef) { count = 2; scalar = first & 15; minimum = 0x800; }
                else if (first is >= 0xf0 and <= 0xf4) { count = 3; scalar = first & 7; minimum = 0x10000; }
                else throw Held();
                for (var index = 0; index < count; index++)
                { var next = await ByteAsync(token).ConfigureAwait(false); if (next is < 0x80 or > 0xbf) throw Held(); scalar = scalar << 6 | next & 63; }
                if (scalar < minimum || scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff) throw Held();
                return scalar;
            }
            if (encoding is not (2 or 3)) throw Held();
            var second = await ByteAsync(token).ConfigureAwait(false); if (second < 0) throw Held();
            var value = encoding == 2 ? first | second << 8 : first << 8 | second;
            if (value is >= 0xdc00 and <= 0xdfff) throw Held();
            if (value is not (>= 0xd800 and <= 0xdbff)) return value;
            var lowA = await ByteAsync(token).ConfigureAwait(false); var lowB = await ByteAsync(token).ConfigureAwait(false);
            if (lowA < 0 || lowB < 0) throw Held(); var low = encoding == 2 ? lowA | lowB << 8 : lowA << 8 | lowB;
            if (low is < 0xdc00 or > 0xdfff) throw Held(); return 0x10000 + ((value - 0xd800) << 10) + low - 0xdc00;
        }
    }
    private sealed class NativeCursor(PhotoContextSpool owner, Frame frame, int tape, byte[] buffer, long start, long length)
    {
        private readonly ScalarCursor raw = new(owner, frame, tape, buffer, start, length, 1);
        private int remaining = -1;
        private long componentBytes;
        private bool separator;
        internal async Task<int> NextAsync(CancellationToken token)
        {
            if (remaining == -1)
            {
                var a = await raw.ByteAsync(token).ConfigureAwait(false); var b = await raw.ByteAsync(token).ConfigureAwait(false);
                if (a < 0 || b < 0 || (remaining = a | b << 8) == 0) throw Held();
            }
            if (separator) { separator = false; return '/'; }
            if (componentBytes == 0)
            {
                if (remaining == 0) { if (await raw.ByteAsync(token).ConfigureAwait(false) != -1) throw Held(); return -1; }
                long count = 0;
                for (var index = 0; index < 4; index++) { var value = await raw.ByteAsync(token).ConfigureAwait(false); if (value < 0) throw Held(); count |= (long)value << (8 * index); }
                if (count <= 0) throw Held(); componentBytes = count; remaining--;
            }
            var first = await raw.ByteAsync(token).ConfigureAwait(false); if (first < 0) throw Held();
            componentBytes--; int countBytes, scalar, minimum;
            if (first < 128) { countBytes = 0; scalar = first; minimum = 0; }
            else if (first is >= 0xc2 and <= 0xdf) { countBytes = 1; scalar = first & 31; minimum = 0x80; }
            else if (first is >= 0xe0 and <= 0xef) { countBytes = 2; scalar = first & 15; minimum = 0x800; }
            else if (first is >= 0xf0 and <= 0xf4) { countBytes = 3; scalar = first & 7; minimum = 0x10000; }
            else throw Held();
            if (countBytes > componentBytes) throw Held();
            for (var index = 0; index < countBytes; index++) { var next = await raw.ByteAsync(token).ConfigureAwait(false); if (next is < 0x80 or > 0xbf) throw Held(); scalar = scalar << 6 | next & 63; componentBytes--; }
            if (scalar < minimum || scalar > 0x10ffff || scalar is >= 0xd800 and <= 0xdfff) throw Held();
            if (componentBytes == 0 && remaining > 0) separator = true;
            return scalar;
        }
    }

    private byte[]? borrowedFact;
    private long borrowedFactHighWater;
    private const long SlotZeroFixedBytes = Chunk + 1L + 16 + 2 * 544 + 2 * IndexBytes + 2L * RunRecords * IndexBytes + 2L * Chunk;
    internal readonly record struct LookupKey(ushort Kind, long SourceNamespace, byte AccountPresence,
        ReadOnlyMemory<byte> AccountUtf8, byte ContactPresence, ReadOnlyMemory<byte> ContactUtf8,
        ReadOnlyMemory<byte> NativeComponents);
    internal sealed partial class ContextRead
    {
        private readonly PhotoContextSpool spool;
        private readonly Frame frame;
        private readonly long generation;
        private ContextRead(PhotoContextSpool spool, Frame frame, long generation)
        { this.spool = spool; this.frame = frame; this.generation = generation; }
        internal static ContextRead Reserve(PhotoContextSpool spool, Frame frame, long generation) => new(spool, frame, generation);
        private void Require()
        { spool.RequireReadFrame(frame, generation, material: false); RequireMaterialScope(); }
        internal Task ReadNextMatchingContextAsync(LookupKey key,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> scopedBorrower, CancellationToken token)
        {
            Require(); ArgumentNullException.ThrowIfNull(scopedBorrower); ValidateLookup(key);
            return RunContextCommandAsync(-1, async command =>
            {
                Require(); long low = 0, high = spool.contextIndexes;
                while (low < high)
                {
                    var middle = low + (high - low) / 2;
                    await spool.ReadFullyAsync(command, 1, checked(middle * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                    var candidate = DecodeIndex(spool.indexA!);
                    if (await spool.CompareLookupAsync(command, 0, candidate, key, token).ConfigureAwait(false) < 0) low = middle + 1;
                    else high = middle;
                }
                for (var ordinal = low; ordinal < spool.contextIndexes; ordinal++)
                {
                    await spool.ReadFullyAsync(command, 1, checked(ordinal * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                    var candidate = DecodeIndex(spool.indexA!);
                    if (await spool.CompareLookupAsync(command, 0, candidate, key, token).ConfigureAwait(false) != 0) break;
                    await spool.BorrowFactAsync(command, 0, candidate, scopedBorrower, token).ConfigureAwait(false);
                }
                return true;
            }, token);
        }
    }
    internal Task RunCopiedReadAsync(object exactPhotoOwner,
        Func<ContextRead, CancellationToken, Task> actualConsumer, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); ArgumentNullException.ThrowIfNull(actualConsumer);
        if (!contextFrozen) throw Held();
        return RunConsumerAsync(async frame =>
        {
            var generation = checked(++readGeneration);
            var read = ContextRead.Reserve(this, frame, generation);
            var actual = actualConsumer(read, token); frame.Child = actual; await actual.ConfigureAwait(false);
        }, token);
    }
    private void RequireReadFrame(Frame frame, long generation, bool material)
    {
        lock (gate)
            if (!ReferenceEquals(consumer, frame) || !frame.Active || frame.Command || generation != readGeneration ||
                !IsCurrentConsumer() || (material ? !materialFrozen : !contextFrozen)) throw Held();
    }
    private static void ValidateLookup(LookupKey key)
    {
        if (key.Kind is < 1 or > 10 || key.SourceNamespace < 0 || key.AccountPresence > 3 || key.ContactPresence > 3 ||
            (key.AccountPresence is 0 or 1 ? !key.AccountUtf8.IsEmpty : key.AccountPresence == 2 != key.AccountUtf8.IsEmpty) ||
            (key.ContactPresence is 0 or 1 ? !key.ContactUtf8.IsEmpty : key.ContactPresence == 2 != key.ContactUtf8.IsEmpty)) throw Held();
        _ = Utf8.GetCharCount(key.AccountUtf8.Span); _ = Utf8.GetCharCount(key.ContactUtf8.Span);
        if (!key.NativeComponents.IsEmpty) ValidateNative(key.NativeComponents.Span);
    }
    private async Task<int> CompareLookupAsync(Frame frame, int tape, Index index, LookupKey key, CancellationToken token)
    {
        var comparison = index.Namespace.CompareTo(key.SourceNamespace); if (comparison != 0) return comparison;
        comparison = index.Kind.CompareTo(key.Kind); if (comparison != 0) return comparison;
        comparison = ((index.Flags & 256) != 0).CompareTo(!key.NativeComponents.IsEmpty); if (comparison != 0) return comparison;
        if ((index.Flags & 256) != 0)
        {
            var left = new NativeCursor(this, frame, tape, compareA!, index.NativeOffset, index.NativeLength);
            var right = new MemoryNativeCursor(key.NativeComponents);
            while (true)
            { var x = await left.NextAsync(token).ConfigureAwait(false); var y = right.Next(); comparison = x.CompareTo(y); if (comparison != 0) return comparison; if (x < 0) break; }
        }
        comparison = ((index.Flags >> 4) & 3).CompareTo(key.AccountPresence); if (comparison != 0) return comparison;
        if (key.AccountPresence >= 2)
        { comparison = await CompareUtf8LookupAsync(frame, tape, index.AccountOffset, index.AccountLength, index.Flags & 3, key.AccountUtf8, token).ConfigureAwait(false); if (comparison != 0) return comparison; }
        comparison = ((index.Flags >> 6) & 3).CompareTo(key.ContactPresence); if (comparison != 0) return comparison;
        return key.ContactPresence < 2 ? 0 : await CompareUtf8LookupAsync(frame, tape, index.ContactOffset, index.ContactLength, (index.Flags >> 2) & 3, key.ContactUtf8, token).ConfigureAwait(false);
    }
    private async Task<int> CompareUtf8LookupAsync(Frame frame, int tape, long offset, long length, int encoding,
        ReadOnlyMemory<byte> key, CancellationToken token)
    {
        var left = new ScalarCursor(this, frame, tape, compareA!, offset, length, encoding);
        var right = new MemoryScalarCursor(key);
        while (true)
        { var x = await left.NextAsync(token).ConfigureAwait(false); var y = right.Next(); var result = x.CompareTo(y); if (result != 0 || x < 0) return result; }
    }
    private sealed class MemoryScalarCursor(ReadOnlyMemory<byte> input)
    {
        private int at;
        internal int Next()
        {
            if (at == input.Length) return -1;
            var status = Rune.DecodeFromUtf8(input.Span[at..], out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) throw Held(); at += consumed; return rune.Value;
        }
    }
    private sealed class MemoryNativeCursor(ReadOnlyMemory<byte> input)
    {
        private int remaining = -1, at, end;
        private bool separator;
        internal int Next()
        {
            if (remaining < 0) { remaining = U16(input.Span, 0); at = 2; }
            if (separator) { separator = false; return '/'; }
            if (at == end || end == 0)
            {
                if (remaining == 0) { if (at != input.Length) throw Held(); return -1; }
                var length = checked((int)U32(input.Span, at)); at += 4; end = checked(at + length); remaining--;
            }
            var status = Rune.DecodeFromUtf8(input.Span.Slice(at, end - at), out var rune, out var consumed);
            if (status != System.Buffers.OperationStatus.Done) throw Held(); at += consumed;
            if (at == end && remaining > 0) separator = true;
            return rune.Value;
        }
    }
    private async Task BorrowFactAsync(Frame frame, int tape, Index index,
        Func<ReadOnlyMemory<byte>, CancellationToken, Task> scopedBorrower, CancellationToken token)
    {
        if (index.Length > int.MaxValue) throw Held();
        var length = checked((int)index.Length);
        if (borrowedFact is null || borrowedFact.Length < length)
        {
            var highWater = Math.Max(borrowedFactHighWater, length);
            schedule.RequireMemoryDestination(Slot(0), checked(SlotZeroFixedBytes + highWater + modeledPayloadHighWater + sourceFrameHighWater + closedImageSummaryPayloadHighWater),
                checked(11 + modeledReferenceHighWater + sourceFrameReferenceHighWater + closedImageSummaryReferenceHighWater));
            // The preceding callback is settled; release its mutable destination
            // before replacement allocation. No GC collection is required.
            if (borrowedFact is { } old) CryptographicOperations.ZeroMemory(old);
            borrowedFact = null; borrowedFactHighWater = highWater; borrowedFact = new byte[length];
        }
        await ReadFullyAsync(frame, tape, index.Offset, borrowedFact.AsMemory(0, length), token).ConfigureAwait(false);
        var h = ValidateFrame(borrowedFact.AsSpan(0, length), Nonce, tape == 4);
        if (h.Ordinal != index.Ordinal || h.SourceNamespace != index.Namespace) throw Held();
        try
        {
            var actual = scopedBorrower(borrowedFact.AsMemory(0, length), token); frame.Child = actual;
            await actual.ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(borrowedFact); }
    }

    private void ReserveClosedImageSummaryDestinations()
    {
        var highBytes = Math.Max(closedImageSummaryPayloadHighWater, ClosedImageSummaryPayloadBytes);
        var highReferences = Math.Max(closedImageSummaryReferenceHighWater, ClosedImageSummaryReferenceDestinations);
        schedule.RequireMemoryDestination(Slot(0),
            checked(SlotZeroFixedBytes + borrowedFactHighWater + modeledPayloadHighWater + sourceFrameHighWater + highBytes),
            checked(11 + modeledReferenceHighWater + sourceFrameReferenceHighWater + highReferences));
        closedImageSummaryPayloadHighWater = highBytes; closedImageSummaryReferenceHighWater = highReferences;
    }
    private async Task<ProfileTransferAssetRecordSummary> ReadClosedImageSummaryAsync(Frame command, Index image,
        CancellationToken token, Action<ProfileTransferPhotoObservedMediaType>? actualMediaObserver = null)
    {
        ReserveClosedImageSummaryDestinations(); // Before the borrowed decoder/DTO factories.
        ProfileTransferAssetRecordSummary? observed = null;
        await BorrowFactAsync(command, 4, image, (bytes, _) =>
        {
            // BorrowFactAsync validated the entire frame and exact index identity.
            var h = ReadHeader(bytes.Span, Nonce);
            if (h.Kind != FactKind.ClosedImageMaterial) throw Held();
            if (actualMediaObserver is not null)
            {
                var mediaField = FieldAt(bytes.Span, h, 1);
                var media = bytes.Span.Slice(checked((int)mediaField.Offset), checked((int)mediaField.Length));
                var observedMedia = media.SequenceEqual("image/jpeg"u8) ? ProfileTransferPhotoObservedMediaType.Jpeg :
                    media.SequenceEqual("image/png"u8) ? ProfileTransferPhotoObservedMediaType.Png :
                    media.SequenceEqual("image/gif"u8) ? ProfileTransferPhotoObservedMediaType.Gif :
                    media.SequenceEqual("image/webp"u8) ? ProfileTransferPhotoObservedMediaType.Webp :
                    media.SequenceEqual("image/bmp"u8) ? ProfileTransferPhotoObservedMediaType.Bmp : throw Held();
                actualMediaObserver(observedMedia); // Scalar only under this genuine full-frame loan.
            }
            var digest = FieldAt(bytes.Span, h, 2);
            var header = new ProfileTransferAssetRecordHeader(h.ImageOrdinal, ProfileTransferAssetType.PhotoImage,
                (ProfileTransferAssetReferenceDisposition)checked((byte)FieldAt(bytes.Span, h, 3).Numeric),
                checked((int)FieldAt(bytes.Span, h, 4).Numeric));
            ProfileTransferAssetPackCodec.ValidateRecord(ProfileTransferAssetRootKind.ContactPhotoCache, header);
            var terminal = new ProfileTransferAssetRecordTerminal(h.ImageOrdinal, h.ImageLength,
                FieldAt(bytes.Span, h, 5).Numeric,
                Convert.ToHexStringLower(bytes.Span.Slice(checked((int)digest.Offset), 32)));
            observed = new(header, terminal); // Exact stored scalars; no count/length/header inference.
            return Task.CompletedTask;
        }, token).ConfigureAwait(false);
        return observed ?? throw Held();
    }

    internal sealed class ClosedPair
    {
        private ClosedPair(MaterialRead read, long generation, long imageOffset, long sidecarOffset,
            ProfileTransferAssetRecordReference imageReference, ProfileTransferAssetRecordSummary completedImage)
        { Read = read; Generation = generation; ImageFactOffset = imageOffset; SidecarFactOffset = sidecarOffset; ImageReference = imageReference; imageSummary = completedImage; }
        private readonly MaterialRead Read;
        private readonly long Generation;
        private readonly ProfileTransferAssetRecordSummary imageSummary;
        internal long ImageFactOffset { get; }
        internal long SidecarFactOffset { get; }
        internal ProfileTransferAssetRecordReference ImageReference { get; }
        internal long ActualImageLength => imageSummary.Terminal.ActualPlaintextLength;
        internal ProfileTransferAssetRecordSummary CopyClosedImageSummary()
        { Read.RequireCurrentPair(this); return imageSummary; } // Inert archive syntax, never a source grant.
        internal static ClosedPair Reserve(MaterialRead read, long generation, long imageOffset,
            long sidecarOffset, ProfileTransferAssetRecordReference reference, ProfileTransferAssetRecordSummary completedImage) =>
            new(read, generation, imageOffset, sidecarOffset, reference, completedImage);
        internal void RequireExact(MaterialRead read, long generation)
        { if (!ReferenceEquals(Read, read) || Generation != generation) throw Held(); }
    }
    internal sealed class MaterialRead
    {
        private readonly PhotoContextSpool spool;
        private readonly Frame frame;
        private readonly long generation;
        private long ordinal;
        private ClosedPair? currentPair;
        private MaterialRead(PhotoContextSpool spool, Frame frame, long generation)
        { this.spool = spool; this.frame = frame; this.generation = generation; }
        internal static MaterialRead Reserve(PhotoContextSpool spool, Frame frame, long generation) => new(spool, frame, generation);
        private void Require() => spool.RequireReadFrame(frame, generation, material: true);
        internal void RequireCurrentPair(ClosedPair exact)
        { Require(); if (!ReferenceEquals(currentPair, exact)) throw Held(); exact.RequireExact(this, generation); }
        internal ProfileTransferAssetRecordSummary CopyClosedImageSummary(ClosedPair exact)
        { RequireCurrentPair(exact); return exact.CopyClosedImageSummary(); }
        internal Task<ClosedPair?> ReadNextPairAsync(CancellationToken token)
        {
            Require();
            return spool.RunCommandAsync<ClosedPair?>(-1, async command =>
            {
                Require(); currentPair = null;
                while (ordinal < spool.materialIndexes)
                {
                    await spool.ReadFullyAsync(command, 5, checked(ordinal++ * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                    var sidecar = DecodeIndex(spool.indexA!); if (sidecar.Kind != 33) continue;
                    var image = await spool.FindImageAsync(command, sidecar, token).ConfigureAwait(false);
                    var summaryRead = spool.ReadClosedImageSummaryAsync(command, image, token); command.Child = summaryRead;
                    var completedImage = await summaryRead.ConfigureAwait(false);
                    var reference = spool.registry.PackReference(ProfileTransferAssetRootKind.ContactPhotoCache,
                        completedImage.Header.RecordOrdinal, completedImage.Header.Type);
                    if (reference.ArchiveOperationNamespace != spool.archiveNamespace) throw Held();
                    currentPair = ClosedPair.Reserve(this, generation, image.Offset, sidecar.Offset, reference, completedImage);
                    return currentPair;
                }
                return null;
            }, token);
        }
        internal Task ReadPairFactAsync(ClosedPair exactPair, bool sidecar,
            Func<ReadOnlyMemory<byte>, CancellationToken, Task> scopedBorrower, CancellationToken token)
        {
            RequireCurrentPair(exactPair); ArgumentNullException.ThrowIfNull(scopedBorrower);
            var factOffset = sidecar ? exactPair.SidecarFactOffset : exactPair.ImageFactOffset;
            return spool.RunCommandAsync(-1, async command =>
            {
                RequireCurrentPair(exactPair);
                var h = await spool.ReadPrefixAsync(command, 4, factOffset, spool.headerA!, token).ConfigureAwait(false);
                var index = MakeIndex(h, spool.headerA!, factOffset, (ushort)h.Kind, false);
                await spool.BorrowFactAsync(command, 4, index, scopedBorrower, token).ConfigureAwait(false); return true;
            }, token);
        }
    }
    internal Task RunMaterialPairsAsync(object exactPhotoOwner,
        Func<MaterialRead, CancellationToken, Task> actualConsumer, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); ArgumentNullException.ThrowIfNull(actualConsumer);
        if (!materialFrozen) throw Held();
        return RunConsumerAsync(async frame =>
        { var read = MaterialRead.Reserve(this, frame, checked(++readGeneration)); var actual = actualConsumer(read, token); frame.Child = actual; await actual.ConfigureAwait(false); }, token);
    }
    private async Task<Index> FindImageAsync(Frame frame, Index sidecar, CancellationToken token)
    {
        long low = 0, high = materialIndexes;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            await ReadFullyAsync(frame, 5, checked(middle * IndexBytes), indexB!, token).ConfigureAwait(false);
            var candidate = DecodeIndex(indexB!); var comparison = candidate.Namespace.CompareTo(sidecar.Namespace);
            if (comparison == 0) comparison = candidate.Kind.CompareTo((ushort)32);
            if (comparison == 0) comparison = await CompareNativeAsync(frame, 4, candidate.NativeOffset, candidate.NativeLength, sidecar.NativeOffset, sidecar.NativeLength, token).ConfigureAwait(false);
            if (comparison < 0) low = middle + 1; else high = middle;
        }
        if (low == materialIndexes) throw Held();
        await ReadFullyAsync(frame, 5, checked(low * IndexBytes), indexB!, token).ConfigureAwait(false);
        var image = DecodeIndex(indexB!);
        if (image.Kind != 32 || image.Namespace != sidecar.Namespace ||
            await CompareNativeAsync(frame, 4, image.NativeOffset, image.NativeLength, sidecar.NativeOffset, sidecar.NativeLength, token).ConfigureAwait(false) != 0) throw Held();
        if (low + 1 < materialIndexes)
        {
            await ReadFullyAsync(frame, 5, checked((low + 1) * IndexBytes), indexB!, token).ConfigureAwait(false);
            var next = DecodeIndex(indexB!);
            if (next.Kind == 32 && next.Namespace == image.Namespace &&
                await CompareNativeAsync(frame, 4, image.NativeOffset, image.NativeLength, next.NativeOffset, next.NativeLength, token).ConfigureAwait(false) == 0) throw Held();
        }
        return image;
    }
    private void RequirePhotoOwner(object exact)
    { registry.RequirePhotoContextSpool(this); if (!ReferenceEquals(photoOwner, exact)) throw Held(); }

    internal sealed class Frame(PhotoContextSpool owner, Frame? parent, int tape, bool command)
    {
        internal readonly PhotoContextSpool Owner = owner;
        internal readonly Frame? Parent = parent;
        internal readonly int Tape = tape;
        internal readonly bool Command = command;
        internal bool Active, MaterialCapture, MaterialContextReadAdmissionClosed;
        internal Task? Actual, Body, Child;
    }
    private sealed record Admission<T>(Frame Frame, TaskCompletionSource Start, Task<T> Actual);
    private Admission<T> ReserveLocked<T>(int tape, bool isCommand, Func<Frame, Task<T>> body)
    {
        var frame = new Frame(this, current.Value, tape, isCommand);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunActualAsync(frame, start.Task, body);
        frame.Actual = actual; frame.Active = true;
        return new(frame, start, actual);
    }
    private Admission<T> ReserveCommandLocked<T>(int tape, Func<Frame, Task<T>> body, CancellationToken token)
    {
        RequireAdmission(token); RequireMaterialContextCommandAdmission();
        if (command is { Active: true } || command?.Actual is { IsCompleted: false }) throw Held();
        var admitted = ReserveLocked(tape, true, body); command = admitted.Frame; return admitted;
    }
    private Task<T> RunCommandAsync<T>(int tape, Func<Frame, Task<T>> body, CancellationToken token)
    {
        RequireNotCurrentCommand(); registry.RequirePhotoContextSpool(this);
        Admission<T> admitted;
        lock (gate)
        {
            if (!created || (consumer is { Active: true } || consumer?.Actual is { IsCompleted: false }) && !IsCurrentConsumer()) throw Held();
            admitted = ReserveCommandLocked(tape, body, token);
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    private Task RunConsumerAsync(Func<Frame, Task> body, CancellationToken token)
    {
        RequireNotCurrentUse(); registry.RequirePhotoContextSpool(this);
        Admission<bool> admitted;
        lock (gate)
        {
            RequireAdmission(token);
            if (!created || command is { Active: true } || consumer is { Active: true } ||
                command?.Actual is { IsCompleted: false } || consumer?.Actual is { IsCompleted: false }) throw Held();
            admitted = ReserveLocked(-1, false, async frame => { await body(frame).ConfigureAwait(false); return true; });
            consumer = admitted.Frame;
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }
    private async Task<T> RunActualAsync<T>(Frame frame, Task start, Func<Frame, Task<T>> body)
    {
        await start.ConfigureAwait(false); Exception? first = null; T? known = default;
        try { current.Value = frame; var actual = body(frame); frame.Body = actual; known = await actual.ConfigureAwait(false); }
        catch (Exception error) { first = error; RecordBody(error); }
        finally
        {
            try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
            lock (gate)
            { frame.Active = false; if (first is not null) { if (frame.Command) failedCommand ??= frame; else failedConsumer ??= frame; } }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
    }
    private void RequireAdmission(CancellationToken token)
    { token.ThrowIfCancellationRequested(); if (closing || bodyFailure is not null || retirementFailure is not null) throw Held(); }
    private bool IsCurrentConsumer()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame, consumer) && frame.Active && !frame.Command) return true;
        return false;
    }
    private void RequireNotCurrentCommand()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active && frame.Command) throw Held();
    }
    internal void RequireNotCurrentUse()
    {
        for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (ReferenceEquals(frame.Owner, this) && frame.Active) throw Held();
    }
    private void RecordBody(Exception error)
    {
        if (registry.IsRecordedCaptureRetirement(error)) { RecordRetirement(error); return; }
        lock (gate)
        { if (ReferenceEquals(error, retirementFailure)) return; bodyFailure ??= error; }
        registry.RecordBodyFailure(error);
    }
    private void RecordRetirement(Exception error) { lock (gate) retirementFailure ??= error; registry.RecordRetirementFailure(error); }
    public ValueTask DisposeAsync()
    {
        RequireNotCurrentUse(); registry.RequirePhotoContextSpool(this);
        TaskCompletionSource start; Task actual;
        lock (gate)
        {
            if (close is not null) return new(close);
            var frame = new Frame(this, current.Value, -1, true);
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            actual = CloseActualAsync(frame, start.Task, command?.Actual, consumer?.Actual);
            frame.Actual = actual; frame.Active = true; closing = true; close = actual;
        }
        start.TrySetResult(); return new(actual);
    }
    private async Task CloseActualAsync(Frame frame, Task start, Task? actualCommand, Task? actualConsumer)
    {
        await start.ConfigureAwait(false); Exception? first = null;
        try
        {
            current.Value = frame;
            if (actualConsumer is not null) try { await actualConsumer.ConfigureAwait(false); } catch { /* Exact body A retained. */ }
            if (actualCommand is not null) try { await actualCommand.ConfigureAwait(false); } catch { /* Exact body A retained. */ }
            foreach (var ingress in Ingresses)
                if (ingress.Close is { } actualIngress) try { await actualIngress.ConfigureAwait(false); } catch { /* Copy A is not physical B. */ }
            for (var tape = 5; tape >= 0; tape--)
            {
                if (Tapes[tape] is not { } actualStage) continue;
                try
                {
                    var actual = actualStage.DisposeAsync().AsTask(); TapeClose[tape] = actual;
                    await actual.ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
            }
            // No scoped borrower remains. Sever owned mutable destinations after
            // zeroing; logical release is independent of runtime GC residency.
            ZeroRelease(ref borrowedFact); ZeroRelease(ref headerA); ZeroRelease(ref headerB);
            ZeroRelease(ref indexA); ZeroRelease(ref indexB); ZeroRelease(ref runA); ZeroRelease(ref runB);
            ZeroRelease(ref compareA); ZeroRelease(ref compareB); ZeroRelease(ref nonce);
            for (var tape = 5; tape >= 0; tape--)
                if (Slots[tape] is { } slot)
                {
                    try
                    {
                        if (Tapes[tape] is { } stage && TapeClose[tape] is { IsCompletedSuccessfully: true })
                            schedule.NoteActualSlotPhysicalClose(slot, stage);
                        else if (Tapes[tape] is null) schedule.ReleaseUnactivatedSlot(slot);
                    }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                }
            Ingresses.Clear();
            if (first is null && retirementFailure is null)
            {
                // Every actual file and borrower has retired. Clear and sever
                // the complete owned capacities before returning their credit.
                Array.Clear(Tapes); Array.Clear(Slots); Array.Clear(TapeClose);
                tapes = null; slots = null; tapeClose = null; ingresses = null;
                fixedArraysRetired = true; schedule.NotePhotoFixedArraysRetired(this);
            }
            lock (gate) first ??= retirementFailure;
        }
        catch (Exception error) { first ??= error; RecordRetirement(error); }
        finally
        {
            try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
            lock (gate) frame.Active = false;
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private static void ZeroRelease(ref byte[]? bytes)
    { if (bytes is { } actual) CryptographicOperations.ZeroMemory(actual); bytes = null; }
    internal void RequireFixedArraysRetired()
    {
        lock (gate)
            if (!fixedArraysRetired || tapes is not null || slots is not null ||
                tapeClose is not null || ingresses is not null || nonce is not null) throw Held();
    }
    internal void RequireConfirmedPhysicalRetirement()
    {
        RequireNotCurrentUse();
        lock (gate)
        {
            if (close is not { IsCompletedSuccessfully: true } || retirementFailure is not null ||
                !fixedArraysRetired || tapes is not null || slots is not null || tapeClose is not null ||
                ingresses is not null || nonce is not null) throw Held();
        }
    }
    private static ushort U16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static int I32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
    private static long I64(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt64LittleEndian(bytes[offset..]);
    private static InvalidOperationException Held() => new("The registered private photo context, frame or finite resource slot is unavailable.");
}
