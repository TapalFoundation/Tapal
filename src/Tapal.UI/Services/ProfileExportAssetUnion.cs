using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

// Private receiving data and output ownership. A copied key, namespace, stage
// fact or projected node never grants a source read or whole-profile permission.
internal sealed class ProfileExportAssetUnion : IAsyncDisposable
{
    private const int MaximumDocuments = 128;
    private readonly ProfileExportOutputRegistry registry;
    private readonly ProfileExportAssetLedger ledger;
    private readonly ProfileExportAssetLedger.GlobalCapturePhase phase;
    private readonly ProfilePhysicalResourceLoan output;
    private readonly Action<Exception> body, retirement;
    private readonly CopiedDocument?[] documents = new CopiedDocument?[MaximumDocuments];
    private readonly Arena arena;
    private int count;
    private Task? lastWrite, close;
    private ProfileTransferDocumentProjection? documentWriter;
    private ProfileTransferQueuedProjection? composerWriter;
    private ProfileExportOutputRegistry.StageProducer? stage;
    private bool writing;
    private readonly byte[] soundKey, soundTuple;
    private readonly ProfileExportAssetLedger.SourceReceiver soundReceiver;
    private ProfileExportAssetLedger.OccurrenceProducer? soundOccurrence;
    private Task? soundCopy, soundOccurrenceClose, soundReceiverClose;
    private long soundReferences;
    internal ProfileExportAssetLedger.CapturedSqlNamespace? SqlNamespace { get; private set; }

    private sealed class CopiedDocument(ProfileTransferDocumentArchiveEntry? document,
        ProfileTransferQueuedArchiveEntry? composer, string itemId)
    {
        internal readonly ProfileTransferDocumentArchiveEntry? Document = document;
        internal readonly ProfileTransferQueuedArchiveEntry? Composer = composer;
        internal readonly string ItemId = itemId;
        internal ProfileExportPrivateStage.StageFact? KnownStage;
    }

    private ProfileExportAssetUnion(ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger,
        ProfileExportAssetLedger.GlobalCapturePhase phase, Action<Exception> body, Action<Exception> retirement)
    {
        phase.RequireLedger(ledger, registry);
        this.registry = registry; this.ledger = ledger; this.phase = phase;
        this.body = body; this.retirement = retirement;
        arena = new Arena(registry.ReserveCopiedDocumentOwnership);
        output = new ProfilePhysicalResourceLoan(retirement);
        soundKey = arena.New(83, () => new byte[51]); soundTuple = arena.New(96, () => new byte[64]);
        soundReceiver = ledger.ReserveSourceReceiver(registry,
            new(3, ProfileExportAssetLedger.RootKind.ImportedNotificationSounds, ProfileExportAssetLedger.CarrierKind.Document));
    }
    internal static ProfileExportAssetUnion Reserve(ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger,
        ProfileExportAssetLedger.GlobalCapturePhase phase, Action<Exception> body, Action<Exception> retirement)
    {
        registry.ReserveCopiedDocumentOwnership(16384, 512); // Before fixed array/list/owner factories.
        return new(registry, ledger, phase, body, retirement);
    }
    internal ProfilePhysicalResourceLoan OutputResources => output;
    internal void CopyDocument(ProfileTransferDocumentArchiveEntry actualBorrowed)
    {
        if (close is not null || writing || count == documents.Length) throw Held();
        var index = count++; // Fixed owner slot exists before any copy allocation.
        var entry = arena.New(128, () => actualBorrowed with
        {
            SourceSlot = actualBorrowed.SourceSlot with { },
            FixedDocumentName = arena.Text(actualBorrowed.FixedDocumentName)!,
            Content = CopyDocumentNode(actualBorrowed.Content, 0),
            StructurallyExcludedCategories = Array.AsReadOnly(CopyStrings(actualBorrowed.StructurallyExcludedCategories)),
            ObservedRepairHeldSlot = actualBorrowed.ObservedRepairHeldSlot is { } held ? held with { } : null
        });
        documents[index] = arena.New(32, () => new CopiedDocument(entry, null, arena.Text(NewItemId())!));
    }
    internal Task CopyDocumentAsync(ProfileTransferDocumentArchiveEntry actualBorrowed, CancellationToken token)
    {
        CopyDocument(actualBorrowed);
        var ordinal = count - 1; var copied = documents[ordinal]!.Document!;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        soundCopy = CopySoundCoreAsync(start.Task, copied, ordinal, token); start.TrySetResult(); return soundCopy;
    }
    private async Task CopySoundCoreAsync(Task start, ProfileTransferDocumentArchiveEntry copied, int ordinal, CancellationToken token)
    {
        await start.ConfigureAwait(false);
        try
        {
            await ledger.CreateAsync(token).ConfigureAwait(false); var fieldOrdinal = 0;
            async Task Visit(ProfileTransferDocumentValue node)
            {
                token.ThrowIfCancellationRequested(); var contextOrdinal = fieldOrdinal++;
                if (node.Kind == ProfileTransferDocumentValueKind.Object &&
                    node.Fields.Any(field => field.Name == "mode") &&
                    node.Fields.FirstOrDefault(field => field.Name == "assetName") is { } asset)
                {
                    var presence = asset.Value.Kind switch
                    {
                        ProfileTransferDocumentValueKind.Null => ProfileExportAssetLedger.Presence.Null,
                        ProfileTransferDocumentValueKind.Text when asset.Value.Text!.Length == 0 => ProfileExportAssetLedger.Presence.Empty,
                        ProfileTransferDocumentValueKind.Text => ProfileExportAssetLedger.Presence.Value,
                        _ => throw Held()
                    };
                    var length = presence == ProfileExportAssetLedger.Presence.Value ? Encoding.UTF8.GetByteCount(asset.Value.Text!) : 0;
                    if (length is not (0 or 51)) throw Held();
                    if (length != 0) Encoding.UTF8.GetBytes(asset.Value.Text!.AsSpan(), soundKey);
                    Array.Clear(soundTuple); "TDAS0001"u8.CopyTo(soundTuple);
                    BinaryPrimitives.WriteInt32LittleEndian(soundTuple.AsSpan(8), copied.SourceSlot.DefinitionOrdinal);
                    soundTuple[12] = (byte)copied.SourceSlot.Role;
                    BinaryPrimitives.WriteInt32LittleEndian(soundTuple.AsSpan(16), copied.SourceSlot.SourceOccurrence);
                    BinaryPrimitives.WriteInt32LittleEndian(soundTuple.AsSpan(20), contextOrdinal);
                    soundOccurrence = soundReceiver.ReserveOccurrence(new(new(3, ProfileExportAssetLedger.RootKind.ImportedNotificationSounds, ProfileExportAssetLedger.CarrierKind.Document),
                        ProfileExportAssetLedger.AssetType.ImportedWave, presence,
                        presence == ProfileExportAssetLedger.Presence.Value ? ProfileExportAssetLedger.KeyEncoding.Utf8 : ProfileExportAssetLedger.KeyEncoding.None,
                        ordinal, contextOrdinal, 0, 0, length, soundTuple.Length));
                    await soundOccurrence.CreateAsync(token).ConfigureAwait(false);
                    if (length != 0) await soundOccurrence.WriteKeyChunkAsync(soundKey.AsMemory(0, length), token).ConfigureAwait(false);
                    await soundOccurrence.WriteTupleChunkAsync(soundTuple, token).ConfigureAwait(false);
                    await soundOccurrence.SealAsync(token).ConfigureAwait(false);
                    soundOccurrenceClose = soundOccurrence.DisposeAsync().AsTask(); await soundOccurrenceClose.ConfigureAwait(false);
                    soundOccurrence = null; if (length != 0) soundReferences++;
                }
                foreach (var value in node.Items) await Visit(value).ConfigureAwait(false);
                foreach (var field in node.Fields) await Visit(field.Value).ConfigureAwait(false);
            }
            await Visit(copied.Content).ConfigureAwait(false);
        }
        catch (Exception error) { body(error); throw; }
    }
    internal void RequireActualSoundSource(bool configured)
    {
        if (!configured && soundReferences != 0)
            throw new PlatformNotSupportedException("The actual imported sound source is unavailable for captured sound references.");
    }
    internal async Task CloseReferenceReceiverAsync()
    {
        if (soundCopy is not null) try { await soundCopy.ConfigureAwait(false); } catch { /* Exact raw A retained. */ }
        if (soundOccurrence is not null)
        { soundOccurrenceClose ??= soundOccurrence.DisposeAsync().AsTask(); await soundOccurrenceClose.ConfigureAwait(false); }
        soundReceiverClose ??= soundReceiver.DisposeAsync().AsTask(); await soundReceiverClose.ConfigureAwait(false);
    }
    internal void CopyComposer(ProfileTransferQueuedArchiveEntry actualBorrowed)
    {
        if (close is not null || writing || count == documents.Length) throw Held();
        var index = count++;
        var slots = arena.Vector<ProfileTransferQueuedPayloadSlot>(actualBorrowed.Payloads.Count);
        for (var i = 0; i < slots.Length; i++)
        {
            var value = actualBorrowed.Payloads[i];
            slots[i] = arena.New(64, () => new ProfileTransferQueuedPayloadSlot(value.Slot,
                new(value.Payload.Kind, value.Payload.Family, CopyQueuedNode(value.Payload.Content, 0))));
        }
        // Constructor copies its payload array; that second vector is charged too.
        var entry = arena.New(160L + 16L * slots.Length, () => new ProfileTransferQueuedArchiveEntry(actualBorrowed.Carrier,
            arena.Text(actualBorrowed.SourceName)!, arena.Text(actualBorrowed.SourceRole)!, actualBorrowed.SourceSchemaVersion,
            actualBorrowed.PageOrdinal, actualBorrowed.RowOrdinal, actualBorrowed.SourceRowId,
            CopyQueuedNode(actualBorrowed.Content, 0), slots,actualBorrowed.UsesTrackedSendSyntax));
        documents[index] = arena.New(32, () => new CopiedDocument(null, entry, arena.Text(NewItemId())!));
    }
    internal void CopySqlNamespace(ProfileExportAssetLedger.CapturedSqlNamespace actualCopied)
    {
        if (SqlNamespace is not null || actualCopied.Prefix.Length != 67 || actualCopied.Rows < 0 || actualCopied.AliasGroups < 0) throw Held();
        SqlNamespace = arena.New(64, () => new ProfileExportAssetLedger.CapturedSqlNamespace(actualCopied.Rows, actualCopied.AliasGroups, arena.Text(actualCopied.Prefix)!));
    }
    internal ProfileTransferTaskSqlMetadata CopyTaskMetadata(ProfileTransferTaskSqlMetadata borrowed)
    {
        var schema = arena.Vector<ProfileTransferTaskSqlSchemaObject>(borrowed.Schema.Count);
        for (var i = 0; i < schema.Length; i++)
        {
            var value = borrowed.Schema[i];
            schema[i] = arena.New(96, () => value with
            { Name = arena.Text(value.Name)!, Kind = arena.Text(value.Kind)!, Table = arena.Text(value.Table)!, HistoricalSql = arena.Text(value.HistoricalSql) });
        }
        var tables = arena.Vector<ProfileTransferTaskSqlTableObservation>(borrowed.Tables.Count);
        for (var i = 0; i < tables.Length; i++)
        {
            var value = borrowed.Tables[i]; var columns = arena.Vector<ProfileTransferTaskSqlColumn>(value.Columns.Count);
            for (var j = 0; j < columns.Length; j++)
            {
                var column = value.Columns[j];
                columns[j] = arena.New(96, () => column with
                { Name = arena.Text(column.Name)!, DeclaredType = arena.Text(column.DeclaredType)!, DefaultSql = arena.Text(column.DefaultSql) });
            }
            tables[i] = arena.New(192, () => value with
            {
                Name = arena.Text(value.Name)!, PhysicalKind = arena.Text(value.PhysicalKind)!,
                SourceSchemaSha256 = arena.Text(value.SourceSchemaSha256)!, Columns = Array.AsReadOnly(columns),
                SourceDeliveredPageSequenceSha256 = arena.Text(value.SourceDeliveredPageSequenceSha256)
            });
        }
        return arena.New(128, () => borrowed with { Schema = Array.AsReadOnly(schema), Tables = Array.AsReadOnly(tables) });
    }
    private string[] CopyStrings(IReadOnlyList<string> source)
    {
        var result = arena.Vector<string>(source.Count);
        for (var i = 0; i < result.Length; i++) result[i] = arena.Text(source[i])!;
        return result;
    }
    private ProfileTransferDocumentRelationshipKey CopyRelation(ProfileTransferDocumentRelationshipKey value) =>
        arena.New(128, () => new ProfileTransferDocumentRelationshipKey(value.Kind, arena.Text(value.RawSourceKey)!, arena.Text(value.CapturedRelativeName)!,
            value.SourceRole, arena.Text(value.JsonPath)!, arena.Text(value.ActualAccountContext), arena.Text(value.ActualRunContext)));
    private ProfileTransferDocumentValue CopyDocumentNode(ProfileTransferDocumentValue value, int depth)
    {
        if (depth > ProfileTransferDocumentArchiveCodec.MaximumDepth) throw Held();
        switch (value.Kind)
        {
            case ProfileTransferDocumentValueKind.Null: return arena.New(80, ProfileTransferDocumentValue.Null);
            case ProfileTransferDocumentValueKind.Text: return arena.New(80, () => ProfileTransferDocumentValue.String(arena.Text(value.Text)!));
            case ProfileTransferDocumentValueKind.Number: return arena.New(80, () => ProfileTransferDocumentValue.Number(arena.Text(value.Text)!));
            case ProfileTransferDocumentValueKind.Boolean: return arena.New(80, () => ProfileTransferDocumentValue.BooleanValue(value.Boolean));
            case ProfileTransferDocumentValueKind.Excluded: return arena.New(80, () => ProfileTransferDocumentValue.Excluded(arena.Text(value.Text)!, value.ExcludedPresence));
            case ProfileTransferDocumentValueKind.UnresolvedAsset: return arena.New(80, () => ProfileTransferDocumentValue.UnresolvedAsset(arena.Text(value.Text)!, value.ExcludedPresence));
            case ProfileTransferDocumentValueKind.HistoricalRelationship:
                return arena.New(80, () => ProfileTransferDocumentValue.HistoricalRelation(CopyRelation(value.Relationship ?? throw Held())));
            case ProfileTransferDocumentValueKind.UnresolvedHistoryLookup:
                return arena.New(80, () => ProfileTransferDocumentValue.UnresolvedHistory(arena.Text(value.Text)!, value.ExcludedPresence,
                    value.Relationship is { } relation ? CopyRelation(relation) : null));
            case ProfileTransferDocumentValueKind.ArchiveHistoricalReference:
                return arena.New(80, () => ProfileTransferDocumentValue.ArchiveHistoricalReference(value.HistoricalKind ?? throw Held(), arena.Text(value.Text)!));
            case ProfileTransferDocumentValueKind.List:
            {
                var items = arena.Vector<ProfileTransferDocumentValue>(value.Items.Count);
                for (var i = 0; i < items.Length; i++) items[i] = CopyDocumentNode(value.Items[i], depth + 1);
                return arena.New(80L + 16L * items.Length, () => ProfileTransferDocumentValue.List(items));
            }
            case ProfileTransferDocumentValueKind.Object:
            {
                var fields = arena.Vector<ProfileTransferDocumentField>(value.Fields.Count);
                for (var i = 0; i < fields.Length; i++)
                {
                    var field = value.Fields[i];
                    fields[i] = arena.New(64, () => new ProfileTransferDocumentField(arena.Text(field.Name)!, CopyDocumentNode(field.Value, depth + 1)));
                }
                // Object makes its own sorted array; budget that before factory.
                return arena.New(80L + 24L * fields.Length, () => ProfileTransferDocumentValue.Object(fields));
            }
            default: throw Held();
        }
    }
    private ProfileTransferQueuedValue CopyQueuedNode(ProfileTransferQueuedValue value, int depth)
    {
        if (depth > ProfileTransferDocumentArchiveCodec.MaximumDepth) throw Held();
        switch (value.Kind)
        {
            case ProfileTransferQueuedValueKind.Null: return arena.New(64, ProfileTransferQueuedValue.Null);
            case ProfileTransferQueuedValueKind.Text: return arena.New(64, () => ProfileTransferQueuedValue.String(arena.Text(value.Text)!));
            case ProfileTransferQueuedValueKind.Integer: return arena.New(64, () => ProfileTransferQueuedValue.Integer(value.Number));
            case ProfileTransferQueuedValueKind.Boolean: return arena.New(64, () => ProfileTransferQueuedValue.Boolean(value.Number != 0));
            case ProfileTransferQueuedValueKind.Bytes:
            {
                var bytes = arena.New(32L + value.Bytes.Length, () => value.Bytes.ToArray());
                return arena.New(64, () => ProfileTransferQueuedValue.Binary(bytes));
            }
            case ProfileTransferQueuedValueKind.List:
            {
                var items = arena.Vector<ProfileTransferQueuedValue>(value.Items.Count);
                for (var i = 0; i < items.Length; i++) items[i] = CopyQueuedNode(value.Items[i], depth + 1);
                return arena.New(64L + 16L * items.Length, () => ProfileTransferQueuedValue.List(items));
            }
            case ProfileTransferQueuedValueKind.Object:
            {
                var fields = arena.Vector<ProfileTransferQueuedField>(value.Fields.Count);
                for (var i = 0; i < fields.Length; i++)
                {
                    var field = value.Fields[i]; fields[i] = arena.New(64,
                        () => new ProfileTransferQueuedField(arena.Text(field.Name)!, CopyQueuedNode(field.Value, depth + 1)));
                }
                return arena.New(64L + 24L * fields.Length, () => ProfileTransferQueuedValue.Object(fields));
            }
            default: throw Held();
        }
    }
    // Exact copied context is retained. Current source has no independently
    // issued complete historical lookup child yet. Refuse required relations
    // rather than manufacture an alias from a raw key or SQL namespace string.
    private static void RequireNoUnresolvedHistoricalRelation(ProfileTransferDocumentValue node)
    {
        if (node.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship ||
            node.Kind == ProfileTransferDocumentValueKind.UnresolvedHistoryLookup &&
            node.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Present)
            throw new NotSupportedException("A captured historical relationship requires the same-source indexed lookup receiver.");
        foreach (var child in node.Items) RequireNoUnresolvedHistoricalRelation(child);
        foreach (var field in node.Fields) RequireNoUnresolvedHistoricalRelation(field.Value);
    }
    private Func<ProfileTransferDocumentArchiveEntry?, ProfileTransferQueuedArchiveEntry?,
        ProfileExportOutputRegistry.StageProducer, ProfileExportPrivateStage.StageFact, CancellationToken, Task>? actualCopiedPayloadObserver;
    internal void BindCopiedPayloadObserver(Func<ProfileTransferDocumentArchiveEntry?, ProfileTransferQueuedArchiveEntry?,
        ProfileExportOutputRegistry.StageProducer, ProfileExportPrivateStage.StageFact, CancellationToken, Task> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        if (close is not null || writing || lastWrite is not null || actualCopiedPayloadObserver is not null) throw Held();
        actualCopiedPayloadObserver = observer;
    }
    private Task? actualCopiedPayloadObservation;
    private long copiedWriterPayload;
    private int copiedWriterReferences;
    private void ReserveCopiedWriterPeak(int categoryCount)
    {
        if (categoryCount < 0) throw Held();
        // This is distinct from retained Arena models and the native Stage's
        // own chunk. Both codec routes own4096 invocation backing references
        // and a64KiB copied writer chunk. Document Measure/Write snapshots can
        // retain two finite category vectors and their small control models.
        var payload = checked(64L * 1024 + 16384 + 64L * categoryCount);
        var references = checked(4096 + 256 + 2 * categoryCount);
        var highPayload = Math.Max(copiedWriterPayload, payload);
        var highReferences = Math.Max(copiedWriterReferences, references);
        registry.ReserveCopiedDocumentOwnership(highPayload - copiedWriterPayload, highReferences - copiedWriterReferences);
        copiedWriterPayload = highPayload; copiedWriterReferences = highReferences;
        // Conservative Registry-lifetime credit never returns while a real
        // output projection/unknown close may still retain these destinations.
    }
    internal Task WriteCopiedDocumentsAsync(CancellationToken token)
    {
        if (close is not null || writing || lastWrite is not null || SqlNamespace is null) throw Held();
        writing = true;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lastWrite = WriteCoreAsync(start.Task, token); start.TrySetResult(); return lastWrite;
    }
    private async Task WriteCoreAsync(Task start, CancellationToken token)
    {
        try
        {
            await start.ConfigureAwait(false);
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested(); var item = documents[index] ?? throw Held();
                if (item.Document is { } entry)
                {
                    RequireNoUnresolvedHistoricalRelation(entry.Content);
                    ReserveCopiedWriterPeak(entry.StructurallyExcludedCategories.Count);
                    documentWriter = new ProfileTransferDocumentProjection(body, retirement, retirement);
                    output.Retain(documentWriter);
                    var length = ProfileTransferDocumentArchiveCodec.Measure(entry, token);
                    stage = registry.ReserveCaptureItem(new(item.ItemId, ProfileTransferPayloadKind.PrivateDocumentArchive, ProfileTransferDocumentArchiveCodec.PayloadSchemaForDocument(entry,token), length));
                    await stage.CreateAsync(token).ConfigureAwait(false);
                    await ProfileTransferDocumentArchiveCodec.WriteStreamingAsync(documentWriter, entry, stage.WriteAsync, token).ConfigureAwait(false);
                    item.KnownStage = await stage.SealAsync(token).ConfigureAwait(false);
                    if (actualCopiedPayloadObserver is { } observer)
                    { actualCopiedPayloadObservation = observer(entry, null, stage, item.KnownStage, token);
                        await actualCopiedPayloadObservation.ConfigureAwait(false); }
                    await output.RetireAsync(documentWriter).ConfigureAwait(false); documentWriter = null;
                }
                else if (item.Composer is { } composer)
                {
                    ReserveCopiedWriterPeak(0);
                    composerWriter = new ProfileTransferQueuedProjection(body, retirement, retirement);
                    output.Retain(composerWriter);
                    var length = ProfileTransferQueuedArchiveCodec.Measure(composer, token);
                    stage = registry.ReserveCaptureItem(new(item.ItemId, ProfileTransferPayloadKind.NonRunnableProviderQueueArchive, ProfileTransferQueuedArchiveCodec.PayloadSchemaForComposer(composer), length));
                    await stage.CreateAsync(token).ConfigureAwait(false);
                    await ProfileTransferQueuedArchiveCodec.WriteStreamingAsync(composerWriter, composer, stage.WriteAsync, token).ConfigureAwait(false);
                    item.KnownStage = await stage.SealAsync(token).ConfigureAwait(false);
                    if (actualCopiedPayloadObserver is { } observer)
                    { actualCopiedPayloadObservation = observer(null, composer, stage, item.KnownStage, token);
                        await actualCopiedPayloadObservation.ConfigureAwait(false); }
                    await output.RetireAsync(composerWriter).ConfigureAwait(false); composerWriter = null;
                }
                else throw Held();
            }
        }
        catch (Exception error)
        { if (registry.IsRecordedCaptureRetirement(error)) retirement(error); else body(error); throw; }
    }
    // Source-issued copied anchor only after the real write/seal completed.
    // Raw document fact ordinal is intentionally not substituted for Definition1.
    internal ProfileTransferPhotoDocumentNode CurrentPhotoAccountDocument(int arrayOrdinal, string accountId)
    {
        if (close is not null || lastWrite is not { IsCompletedSuccessfully: true } || arrayOrdinal < 0) throw Held();
        CopiedDocument? selected = null;
        foreach (var item in documents)
            if (item?.Document is { SourceSlot.DefinitionOrdinal: 1, SourceSlot.Role: ProfileTransferDocumentRole.Current,
                SourceSlot.SourceOccurrence: 0, FixedDocumentName: "mail-accounts.json", Presence: ProfileTransferDocumentPresence.Present })
            { if (selected is not null) throw Held(); selected = item; }
        var actual = selected ?? throw Held(); var entry = actual.Document!; var seal = actual.KnownStage ?? throw Held();
        var collection = entry.SourceSchemaVersion is null ? entry.Content :
            entry.Content.Fields.SingleOrDefault(field => field.Name == "accounts")?.Value ?? throw Held();
        if (collection.Kind != ProfileTransferDocumentValueKind.List || collection.Items.Count > 4096 || arrayOrdinal >= collection.Items.Count)
            throw Held();
        var row = collection.Items[arrayOrdinal];
        if (row.Kind != ProfileTransferDocumentValueKind.Object ||
            row.Fields.SingleOrDefault(field => field.Name == "accountId")?.Value is not { Kind: ProfileTransferDocumentValueKind.Text } id ||
            id.Text != accountId || entry.SourceSchemaVersion is not (null or 2) || entry.SourceForm is null) throw Held();
        var anchor = new ProfileTransferPhotoDocumentAnchor(actual.ItemId, 0, 1, ProfileTransferDocumentRole.Current,
            0, ProfileTransferPhotoDocumentCollection.Account, arrayOrdinal);
        return new(anchor, new(actual.ItemId, ProfileTransferPayloadKind.PrivateDocumentArchive, 1,
            seal.PlaintextLength, seal.PlaintextSha256), entry.Presence, entry.SourceSchemaVersion,
            entry.SourceForm.Value, collection.Items.Count);
    }
    internal static string NewItemId() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    public ValueTask DisposeAsync()
    {
        if (close is not null) return new(close);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        close = CloseCoreAsync(start.Task); start.TrySetResult(); return new(close);
    }
    private async Task CloseCoreAsync(Task start)
    {
        await start.ConfigureAwait(false);
        if (lastWrite is not null) try { await lastWrite.ConfigureAwait(false); } catch { /* Original A retained by operation. */ }
        await CloseReferenceReceiverAsync().ConfigureAwait(false);
        await output.DisposeAsync().ConfigureAwait(false);
        arena.Retire(); Array.Clear(documents); SqlNamespace = null;
    }
    private sealed class Arena(Action<long, int> reserveGlobal)
    {
        // Logical copied ownership credit, not a claim about total CLR/native
        // heap use. The aggregate source/Ready capacity gate remains separate.
        private const long MaximumOwnedBytes = 4L * 1024 * 1024 * 1024;
        private const int MaximumObjects = 20_000_000;
        private readonly List<object> held = new();
        private readonly object reserved = new();
        private long bytes;
        private bool retired;
        internal T New<T>(long charge, Func<T> producer, int destinations = 16) where T : class
        {
            if (retired || charge < 0 || held.Count >= MaximumObjects) throw Held();
            var needed = checked(held.Count + 1);
            if (needed > held.Capacity)
            {
                var capacity = Math.Min(MaximumObjects, Math.Max(4, checked(held.Capacity * 2)));
                Charge(checked(32L + (long)IntPtr.Size * capacity), checked(capacity + 1)); held.EnsureCapacity(capacity);
            }
            Charge(charge, destinations);
            // A nested copy can allocate many more owned objects. Reserve this
            // exact slot before invoking its factory so nested copies cannot
            // consume our precharged vector capacity or lose a partial tree.
            var slot = held.Count; held.Add(reserved);
            var actual = producer(); held[slot] = actual; return actual;
        }
        private void Charge(long value, int destinations)
        { var next = checked(bytes + value); if (next > MaximumOwnedBytes) throw Held();
            reserveGlobal(value, destinations); bytes = next; }
        internal T[] Vector<T>(int count) => count < 0 ? throw Held() : New(checked(32L + 16L * count), () => new T[count], checked(2 * count + 16));
        internal string? Text(string? value) => value is null ? null : New(checked(32L + 2L * value.Length), () => value, 1);
        internal void Retire()
        {
            if (retired) return;
            foreach (var value in held) if (value is byte[] owned) CryptographicOperations.ZeroMemory(owned);
            held.Clear(); retired = true;
        }
    }
    private static InvalidOperationException Held() => new("The copied capture scope, finite output memory or same-source relationship is unavailable.");
}
