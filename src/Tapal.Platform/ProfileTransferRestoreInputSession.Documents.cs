using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Foreign grammar admits up to 256 DocumentAsset namespaces, each with
    // eight aliases. This is distinct from this writer's eight native outputs.
    private const int DocumentFactSlots = 128;
    private const int DocumentAliasSlots = ProfileTransferCaptureArchiveCodec.MaximumSources * 8;
    private static long DocumentInitialOwnedBytes => checked(1024 * 1024 +
        DocumentProjectionInitialOwnedBytes() + DocumentPhotoAccountInitialOwnedBytes() +
        DocumentLocalModelInitialOwnedBytes() + AppearanceEligibilityInitialOwnedBytes + ComposerRestoreEligibilityInitialBytes);
    private ProfileTransferCaptureDocumentFact?[]? documentFacts;
    private bool[]? documentFactsSeen;
    private ushort[]? documentNamespaceSources;
    private long[]? documentNamespaceCounts, documentAliasTargets;
    private int[]? documentNamespaceAliases;
    private string?[]? documentAliasLeaves;
    private bool[]? documentAliasesMatched;
    private byte[]? documentFactControl;
    private PrivateFile? documentOccurrencesFile, documentIndexesFile, documentOrderedIndex;
    private long documentOccurrenceCount, documentIndexPosition, documentFactsCount;
    private long documentsValidated, documentSoundRelationsValidated;
    private bool documentBindingsComplete = true, documentSoundBindingsComplete = true;
    private byte[]? documentBytes;
    private ProfileTransferDocumentProjection? documentProjection;
    private ProfileTransferDocumentArchiveEntry? documentModel;
    private Task? documentProjectionClose;
    private long documentModelCredit;

    private void AllocateDocumentControls()
    {
        documentFacts = new ProfileTransferCaptureDocumentFact?[DocumentFactSlots];
        documentFactsSeen = new bool[DocumentFactSlots];
        documentNamespaceSources = new ushort[ProfileTransferCaptureArchiveCodec.MaximumSources];
        Array.Fill(documentNamespaceSources, ushort.MaxValue);
        documentNamespaceCounts = new long[ProfileTransferCaptureArchiveCodec.MaximumSources];
        documentNamespaceAliases = new int[ProfileTransferCaptureArchiveCodec.MaximumSources];
        documentAliasTargets = new long[DocumentAliasSlots]; Array.Fill(documentAliasTargets, -1L);
        documentAliasLeaves = new string?[DocumentAliasSlots]; documentAliasesMatched = new bool[DocumentAliasSlots];
        documentFactControl = new byte[SlotBytes];
    }
    private static int DocumentAliasSlot(ushort space, long ordinal)
    {
        if (space is < 1 or > ProfileTransferCaptureArchiveCodec.MaximumSources || ordinal is < 1 or > 8) throw Invalid();
        return checked((space - 1) * 8 + (int)ordinal - 1);
    }
    private async Task CaptureDocumentRecordAsync(ProfileTransferCaptureRecord record, int schema)
    {
        switch (record)
        {
            case ProfileTransferCaptureDocumentFact fact:
                if (fact.FactOrdinal != documentFactsCount || fact.FactOrdinal >= DocumentFactSlots ||
                    documentFacts![fact.FactOrdinal] is not null) throw Invalid();
                documentFacts[fact.FactOrdinal] = fact; documentFactsCount++; break;
            case ProfileTransferCaptureDocumentAssetNamespace space:
                if (documentNamespaceSources![space.NamespaceOrdinal - 1] != ushort.MaxValue ||
                    space.ActualAliasGroupCount is < 0 or > 8) throw Invalid();
                documentNamespaceSources[space.NamespaceOrdinal - 1] = space.SourceId;
                documentNamespaceCounts![space.NamespaceOrdinal - 1] = space.ActualAliasGroupCount; break;
            case ProfileTransferCaptureAliasDefinition alias when alias.AliasSpace == ProfileTransferCaptureAliasSpace.DocumentAsset:
            {
                var slot = DocumentAliasSlot(alias.NamespaceOrdinal, alias.CanonicalPositiveOrdinal);
                if (documentNamespaceSources![alias.NamespaceOrdinal - 1] == ushort.MaxValue ||
                    documentAliasTargets![slot] != -1) throw Invalid();
                var target = await ReadTargetAsync(alias.TargetOrdinal).ConfigureAwait(false);
                if (target is not ProfileTransferCaptureSoundTarget) throw Invalid();
                documentAliasTargets[slot] = alias.TargetOrdinal; documentAliasLeaves![slot] = alias.ExactImportedSoundLeaf;
                documentNamespaceAliases![alias.NamespaceOrdinal - 1]++;
                if (schema < 3) documentSoundBindingsComplete = false;
                break;
            }
            case ProfileTransferCaptureProjectionObservation projection when projection.Locator.Carrier == ProfileTransferCaptureCarrier.Document:
                await CaptureDocumentProjectionRecordAsync(projection, schema).ConfigureAwait(false); break;
            case ProfileTransferCaptureAssetOccurrence occurrence when occurrence.Locator.Carrier == ProfileTransferCaptureCarrier.Document:
            {
                var fact = RequireDocumentFact(occurrence.Locator);
                // Local-model codes use their real semantic field/list-row
                // coordinates, separately from TDAS Content preorders.
                if (fact.DefinitionOrdinal == 21)
                { await CaptureDocumentLocalModelRecordAsync(occurrence, schema).ConfigureAwait(false); break; }
                if (occurrence.Locator.ElementOrdinal != 0 || occurrence.AliasSpace is not
                    (ProfileTransferCaptureAliasSpace.None or ProfileTransferCaptureAliasSpace.DocumentAsset))
                { documentSoundBindingsComplete = false; break; }
                var group = await ReadGroupAsync(occurrence.Locator.PayloadGroup).ConfigureAwait(false);
                if (group.SourceId != fact.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
                    group.SourceRole != fact.Role || group.Selector != ProfileTransferCaptureSelector.WholeItem ||
                    group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1) throw Invalid();
                var item = ManifestIndex(group.ManifestItemId);
                await WriteSyntaxSlotAsync(documentOccurrencesFile!, documentOccurrenceCount, occurrence, schema).ConfigureAwait(false);
                PutDocumentIndex(new(item, checked((int)fact.FactOrdinal), occurrence.Locator.FieldOrdinal,
                    occurrence.Locator.ElementOrdinal, documentOccurrenceCount), indexControl!);
                await documentIndexesFile!.WriteAsync(checked(documentOccurrenceCount * IndexBytes), indexControl!).ConfigureAwait(false);
                documentOccurrenceCount++;
                break;
            }
        }
    }
    private ProfileTransferCaptureDocumentFact RequireDocumentFact(ProfileTransferCaptureLocator locator)
    {
        if (locator.RowOrNodeOrdinal < 0 || locator.RowOrNodeOrdinal >= documentFactsCount) throw Invalid();
        var fact = documentFacts![checked((int)locator.RowOrNodeOrdinal)] ?? throw Invalid();
        if (fact.SourceId != locator.SourceId || fact.PayloadGroup != locator.PayloadGroup ||
            fact.Role != locator.Role || fact.SourceOccurrence != locator.SourceOccurrence) throw Invalid();
        return fact;
    }
    private readonly record struct DocumentIndex(int Item, int Fact, int Field, int Element, long Occurrence,
        int Kind = DocumentSoundIndex);
    private static void PutDocumentIndex(DocumentIndex value, byte[] bytes)
    {
        Array.Clear(bytes); BinaryPrimitives.WriteInt32LittleEndian(bytes, value.Item);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), value.Fact);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), value.Field);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), value.Element);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16), value.Occurrence);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), value.Kind);
    }
    private DocumentIndex GetDocumentIndex(byte[] bytes)
    {
        var value = new DocumentIndex(BinaryPrimitives.ReadInt32LittleEndian(bytes),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(12)), BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24)));
        if (value.Item < 0 || value.Item >= manifest.Items.Count || value.Fact < 0 || value.Fact >= documentFactsCount ||
            value.Field < 0 || value.Element < 0 || value.Kind != DocumentLocalModelIndex && value.Element != 0 ||
            value.Occurrence < 0 || value.Occurrence >= documentOccurrenceCount ||
            value.Kind is not (DocumentSoundIndex or DocumentProjectionIndex or DocumentPhotoAccountIndex or DocumentLocalModelIndex) ||
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28)) != 0) throw Invalid();
        return value;
    }
    private static int CompareDocumentIndex(DocumentIndex left, DocumentIndex right)
    {
        var comparison = left.Item.CompareTo(right.Item); if (comparison != 0) return comparison;
        comparison = left.Fact.CompareTo(right.Fact); if (comparison != 0) return comparison;
        // Keep Content sound/projection preorders together, then photo account
        // rows, then LocalModel semantic fields. Equal integers across these
        // distinct coordinate families cannot interleave one another.
        static int Category(int kind) => kind == DocumentLocalModelIndex ? 2 : kind == DocumentPhotoAccountIndex ? 1 : 0;
        comparison = Category(left.Kind).CompareTo(Category(right.Kind)); if (comparison != 0) return comparison;
        comparison = left.Field.CompareTo(right.Field); if (comparison != 0) return comparison;
        comparison = left.Element.CompareTo(right.Element); if (comparison != 0) return comparison;
        comparison = left.Kind.CompareTo(right.Kind); if (comparison != 0) return comparison;
        // Sound claims keep their strict duplicate rule. Equal projection and
        // LocalModel facts remain incomplete; real photos may share an account.
        return left.Kind is DocumentProjectionIndex or DocumentPhotoAccountIndex or DocumentLocalModelIndex
            ? left.Occurrence.CompareTo(right.Occurrence) : 0;
    }
    private async Task SortDocumentOccurrencesAsync(CancellationToken token)
    {
        // Target traversal and SQL witness joins are already settled. Only now
        // reuse their scalar scratch files; exact targets remain in targetsFile.
        var input = indexA!; var output = indexB!;
        for (long i = 0; i < documentOccurrenceCount; i++)
        {
            token.ThrowIfCancellationRequested();
            await documentIndexesFile!.ReadAsync(checked(i * IndexBytes), indexControl!).ConfigureAwait(false);
            _ = GetDocumentIndex(indexControl!);
            await input.WriteAsync(checked(i * IndexBytes), indexControl!).ConfigureAwait(false);
        }
        for (long width = 1; width < documentOccurrenceCount; width = checked(width * 2))
        {
            for (long begin = 0; begin < documentOccurrenceCount; begin = checked(begin + 2 * width))
            {
                var left = begin; var leftEnd = Math.Min(begin + width, documentOccurrenceCount);
                var right = leftEnd; var rightEnd = Math.Min(begin + 2 * width, documentOccurrenceCount); var destination = begin;
                while (left < leftEnd || right < rightEnd)
                {
                    token.ThrowIfCancellationRequested(); var chooseLeft = right == rightEnd;
                    if (left < leftEnd && right < rightEnd)
                    {
                        await input.ReadAsync(checked(left * IndexBytes), indexLeft!).ConfigureAwait(false);
                        await input.ReadAsync(checked(right * IndexBytes), indexRight!).ConfigureAwait(false);
                        var comparison = CompareDocumentIndex(GetDocumentIndex(indexLeft!), GetDocumentIndex(indexRight!));
                        if (comparison == 0) throw Invalid(); chooseLeft = comparison < 0;
                    }
                    else if (left == leftEnd) chooseLeft = false;
                    await input.ReadAsync(checked((chooseLeft ? left++ : right++) * IndexBytes), indexControl!).ConfigureAwait(false);
                    await output.WriteAsync(checked(destination++ * IndexBytes), indexControl!).ConfigureAwait(false);
                }
            }
            (input, output) = (output, input);
        }
        documentOrderedIndex = input;
        // Also reject adjacent duplicates when there was no final merge boundary.
        DocumentIndex? previous = null;
        for (long i = 0; i < documentOccurrenceCount; i++)
        {
            await input.ReadAsync(checked(i * IndexBytes), indexControl!).ConfigureAwait(false);
            var value = GetDocumentIndex(indexControl!);
            if (previous is { } prior && CompareDocumentIndex(prior, value) >= 0) throw Invalid(); previous = value;
        }
    }
    private async Task<DocumentIndex?> CurrentDocumentIndexAsync()
    {
        if (documentIndexPosition == documentOccurrenceCount) return null;
        await documentOrderedIndex!.ReadAsync(checked(documentIndexPosition * IndexBytes), indexControl!).ConfigureAwait(false);
        return GetDocumentIndex(indexControl!);
    }
    private async Task<ProfileTransferCaptureAssetOccurrence> ReadDocumentOccurrenceAsync(DocumentIndex index)
    {
        var record = await ReadSyntaxSlotAsync(documentOccurrencesFile!, index.Occurrence, documentFactControl!).ConfigureAwait(false);
        if (index.Kind != DocumentSoundIndex || record is not ProfileTransferCaptureAssetOccurrence value ||
            value.Locator.RowOrNodeOrdinal != index.Fact || value.Locator.FieldOrdinal != index.Field ||
            value.Locator.ElementOrdinal != index.Element) throw Invalid();
        _ = RequireDocumentFact(value.Locator); return value;
    }
    private async Task<int> MatchDocumentFactAsync(ProfileTransferDocumentArchiveEntry entry, int item)
    {
        var found = -1;
        for (var i = 0; i < documentFactsCount; i++)
        {
            var fact = documentFacts![i]!;
            if (fact.DefinitionOrdinal != entry.SourceSlot.DefinitionOrdinal || fact.Role != entry.SourceSlot.Role ||
                fact.SourceOccurrence != entry.SourceSlot.SourceOccurrence) continue;
            if (fact.PayloadGroup != 0)
            {
                var group = await ReadGroupAsync(fact.PayloadGroup).ConfigureAwait(false);
                if (group.ManifestItemId != manifest.Items[item].ItemId) continue;
                if (group.SourceId != fact.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
                    group.SourceRole != fact.Role || group.Selector != ProfileTransferCaptureSelector.WholeItem ||
                    group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1) throw Invalid();
            }
            else if (fact.Presence != entry.Presence ||
                fact.Presence != ProfileTransferDocumentPresence.Absent && fact.DefinitionOrdinal != 16) continue;
            // Group0 absent/grant-only syntax has no item relation. More than
            // one foreign source may contain this same source slot; do not
            // invent an item-to-source association in that ambiguous case.
            if (found != -1) { documentBindingsComplete = false; return -1; }
            found = i;
        }
        if (found < 0) { documentBindingsComplete = false; return -1; }
        if (documentFactsSeen![found]) throw Invalid();
        var observed = documentFacts![found]!;
        if (families![observed.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document ||
            observed.Presence != entry.Presence || observed.SourceSchema != entry.SourceSchemaVersion ||
            observed.SourceForm != entry.SourceForm || observed.Encoding != entry.SourceEncoding ||
            observed.SourceFileLength != entry.SourceFileLength) throw Invalid();
        var held = observed.RepairHeld; var decodedHeld = entry.ObservedRepairHeldSlot;
        if ((held is null) != (decodedHeld is null) || held is not null &&
            (held.DefinitionOrdinal != decodedHeld!.DefinitionOrdinal || held.Role != decodedHeld.Role ||
                held.SourceOccurrence != decodedHeld.SourceOccurrence)) throw Invalid();
        if (held is not null)
        {
            var matched = false;
            for (var i = 0; i < documentFactsCount; i++)
            {
                var candidate = documentFacts![i]!;
                if (candidate.SourceId != observed.SourceId || candidate.DefinitionOrdinal != held.DefinitionOrdinal ||
                    candidate.Role != held.Role || candidate.SourceOccurrence != held.SourceOccurrence) continue;
                if (matched || candidate.Presence != held.Presence) throw Invalid(); matched = true;
            }
            if (!matched) documentBindingsComplete = false; // Omitted counterpart is not inferred.
        }
        if (observed.PayloadGroup == 0)
        {
            if (observed.Presence != ProfileTransferDocumentPresence.Absent && observed.DefinitionOrdinal != 16) throw Invalid();
        }
        else if (observed.PortableLogicalLength != manifest.Items[item].PlaintextLength ||
            observed.PortableLogicalSha256 != manifest.Items[item].PlaintextSha256) throw Invalid();
        return found;
    }
    private async Task ValidateDocumentSoundNodeAsync(int item, int fact, int field,
        ProfileTransferDocumentValue asset, CancellationToken token)
    {
        var next = await CurrentDocumentIndexAsync().ConfigureAwait(false);
        if (next is not { } index || index.Item != item || index.Fact != fact || index.Field != field || index.Element != 0) throw Invalid();
        var occurrence = await ReadDocumentOccurrenceAsync(index).ConfigureAwait(false);
        var presence = asset.Kind switch
        {
            ProfileTransferDocumentValueKind.Null => ProfileTransferCaptureAssetPresence.Null,
            ProfileTransferDocumentValueKind.Text when asset.Text!.Length == 0 => ProfileTransferCaptureAssetPresence.Empty,
            ProfileTransferDocumentValueKind.Text => ProfileTransferCaptureAssetPresence.Value,
            _ => throw Invalid()
        };
        if (occurrence.Presence != presence) throw Invalid();
        if (presence != ProfileTransferCaptureAssetPresence.Value)
        {
            if (occurrence.Encoding != ProfileTransferCaptureKeyEncoding.None || occurrence.AliasSpace != ProfileTransferCaptureAliasSpace.None ||
                occurrence.Resolution != ProfileTransferCaptureResolution.NoValue) throw Invalid();
        }
        else if (occurrence.Resolution == ProfileTransferCaptureResolution.Matched)
        {
            if (occurrence.Encoding is not (ProfileTransferCaptureKeyEncoding.Utf8 or
                    ProfileTransferCaptureKeyEncoding.Utf16LittleEndian or ProfileTransferCaptureKeyEncoding.Utf16BigEndian) ||
                occurrence.AliasSpace != ProfileTransferCaptureAliasSpace.DocumentAsset ||
                occurrence.RelationKind != (byte)ProfileTransferCaptureDocumentAssetKind.ImportedNotificationSound ||
                documentNamespaceSources![occurrence.NamespaceOrdinal - 1] != occurrence.Locator.SourceId) throw Invalid();
            var aliasSlot = DocumentAliasSlot(occurrence.NamespaceOrdinal, occurrence.AliasOrdinal);
            if (documentAliasTargets![aliasSlot] < 0) throw Invalid();
            if (manifest.Items[observationItem].PayloadSchemaVersion >= 3)
            {
                if (!string.Equals(documentAliasLeaves![aliasSlot], asset.Text, StringComparison.Ordinal)) throw Invalid();
            }
            else documentSoundBindingsComplete = false; // Older syntax has no original leaf witness.
            var target = await ReadTargetAsync(documentAliasTargets[aliasSlot]).ConfigureAwait(false);
            if (target is not ProfileTransferCaptureSoundTarget sound ||
                itemKinds![ManifestIndex(sound.ManifestItemId)] != 2) throw Invalid();
            documentAliasesMatched![aliasSlot] = true;
        }
        else
        {
            if (occurrence.AliasSpace != ProfileTransferCaptureAliasSpace.None || occurrence.Resolution != ProfileTransferCaptureResolution.Unresolved) throw Invalid();
            documentSoundBindingsComplete = false;
        }
        token.ThrowIfCancellationRequested(); documentIndexPosition++; documentSoundRelationsValidated++;
    }
    private async Task WalkDocumentSoundNodesAsync(ProfileTransferDocumentArchiveEntry entry, int item, int fact,
        CancellationToken token)
    {
        var preorder = 0;
        async Task Visit(ProfileTransferDocumentValue node)
        {
            token.ThrowIfCancellationRequested(); var field = preorder++;
            if (node.Kind == ProfileTransferDocumentValueKind.Object && node.Fields.Any(value => value.Name == "mode") &&
                node.Fields.FirstOrDefault(value => value.Name == "assetName") is { } asset)
                await ValidateDocumentSoundNodeAsync(item, fact, field, asset.Value, token).ConfigureAwait(false);
            await ValidateDocumentProjectionNodeAsync(item, fact, field, node, token).ConfigureAwait(false);
            // Same immutable TPDD order used by the genuine TDAS issuer. There
            // is intentionally no new rule requiring historical mode==Imported.
            foreach (var child in node.Items) await Visit(child).ConfigureAwait(false);
            foreach (var pair in node.Fields) await Visit(pair.Value).ConfigureAwait(false);
        }
        await Visit(entry.Content).ConfigureAwait(false);
        await FinishDocumentProjectionIndexesForItemAsync(item, token).ConfigureAwait(false);
        await ValidateDocumentPhotoAccountsAsync(entry, item, fact, token).ConfigureAwait(false);
        await ValidateDocumentLocalModelsAsync(entry, item, fact, token).ConfigureAwait(false);
        if (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } remaining && remaining.Item == item) throw Invalid();
    }
    private async Task ReadDocumentAsync(int item, CancellationToken token,
        Func<ProfileTransferDocumentArchiveEntry, CancellationToken, Task>? consumeOriginalAppearance = null,
        bool admitOriginalSourceModel = false)
    {
        Exception? first = null;
        try
        {
            var length = manifest.Items[item].PlaintextLength;
            if (length > Array.MaxLength)
            {
                // The actual envelope item was already authenticated; this
                // whole-input decoder cannot represent its managed input array.
                documentBindingsComplete = documentSoundBindingsComplete = false;
                holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented;
                await SkipDocumentIndexesAsync(item).ConfigureAwait(false);
            }
            else
            {
                if (consumeOriginalAppearance is null || admitOriginalSourceModel) { AdmitMemory(length); documentModelCredit = length; }
                else documentModelCredit = 0; // Exact second-pass peak is already held by peerImportMemory.
                documentBytes = new byte[checked((int)length)]; payloadRead!.Reset();
                await ExactPayloadAsync(documentBytes, token).ConfigureAwait(false);
                if (await payloadRead.ReadCopiedAsync(control!.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw Invalid();
                if (!documentBytes.AsSpan().StartsWith("TPDD0001"u8) && !documentBytes.AsSpan().StartsWith("TPDD0002"u8) &&
                    !documentBytes.AsSpan().StartsWith("TPDD0003"u8))
                {
                    documentBindingsComplete = documentSoundBindingsComplete = false;
                    holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
                    await SkipDocumentIndexesAsync(item).ConfigureAwait(false);
                }
                else
                {
                    var footprint = ProfileTransferDocumentArchiveCodec.InspectDecodeFootprint(documentBytes, token);
                    if (consumeOriginalAppearance is null || admitOriginalSourceModel)
                    { AdmitMemory(footprint.ModeledBytes); documentModelCredit = checked(documentModelCredit + footprint.ModeledBytes);
                        AdmitMemory(AppearanceRestoreProjection.SourceProjectionBytes);
                        documentModelCredit = checked(documentModelCredit + AppearanceRestoreProjection.SourceProjectionBytes); }
                    documentProjection = new(Body, Retirement, Retirement);
                    documentModel = ProfileTransferDocumentArchiveCodec.Decode(documentProjection, documentBytes, token);
                    if (manifest.Items[item].PayloadSchemaVersion !=
                        ProfileTransferDocumentArchiveCodec.PayloadSchemaForDocument(documentModel,token)) throw Invalid();
                    if (consumeOriginalAppearance is not null)
                    { await consumeOriginalAppearance(documentModel, token).ConfigureAwait(false); }
                    else
                    {
                    var fact = await MatchDocumentFactAsync(documentModel, item).ConfigureAwait(false);
                    if (fact >= 0)
                    {
                        documentFactsSeen![fact] = true;
                        await WalkDocumentSoundNodesAsync(documentModel, item, fact, token).ConfigureAwait(false);
                        NoteOriginalAppearanceEligibility(documentModel, item, fact, length, footprint.ModeledBytes);
                    }
                    else
                    {
                        documentSoundBindingsComplete = false;
                        if (documentModel.SourceSlot.DefinitionOrdinal == 21 &&
                            documentModel.Presence == ProfileTransferDocumentPresence.Present)
                            documentLocalModelBindingsComplete = false;
                        await SkipDocumentIndexesAsync(item).ConfigureAwait(false);
                    }
                    documentsValidated++;
                    }
                }
            }
        }
        catch (Exception error) { first = error; Body(error); }
        finally
        {
            try { await RetireDocumentProjectionAsync().ConfigureAwait(false); }
            catch (Exception error) { Retirement(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private async Task SkipDocumentIndexesAsync(int item)
    {
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index && index.Item == item)
        {
            if (index.Kind == DocumentPhotoAccountIndex) documentPhotoAccountBindingsComplete = false;
            if (index.Kind == DocumentLocalModelIndex) documentLocalModelBindingsComplete = false;
            documentIndexPosition++;
        }
    }
    private Task RetireDocumentProjectionAsync() => documentProjectionClose ??= RetireDocumentProjectionActualAsync();
    private async Task RetireDocumentProjectionActualAsync()
    {
        try
        {
            // The exact comparison child retains this TPDD model while its
            // photo decoder/borrow/close is uncertain. Join before any severing.
            await JoinDocumentPhotoAccountBorrowAsync().ConfigureAwait(false);
            if (documentProjection is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
            // Neither decoded strings/arrays nor input are severed on an
            // uncertain projection close. Their real capacity remains charged.
            if (documentBytes is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            documentProjection = null; documentModel = null; documentBytes = null;
            transientMemory = checked(transientMemory - documentModelCredit); documentModelCredit = 0;
        }
        catch (Exception error) { Retirement(error); throw; }
    }
    private async Task ValidateDocumentsAsync(CancellationToken token)
    {
        await CountOriginalAppearanceCandidatesAsync(token).ConfigureAwait(false);
        for (var i = 0; i < documentNamespaceSources!.Length; i++)
            if (documentNamespaceSources[i] != ushort.MaxValue && documentNamespaceAliases![i] != documentNamespaceCounts![i]) throw Invalid();
        await SortDocumentOccurrencesAsync(token).ConfigureAwait(false);
        for (var item = 0; item < manifest.Items.Count; item++)
        {
            if (manifest.Items[item].Kind == ProfileTransferPayloadKind.NonRunnableProviderQueueArchive)
            {
                var composerFact = await FindDeclaredComposerFactAsync(item).ConfigureAwait(false);
                if (composerFact < 0) continue; // Existing generic unsupported item was already claimed once.
                token.ThrowIfCancellationRequested(); BeginComposerItem();
                await ExtractAsync(item).ConfigureAwait(false);
                await ReadComposerAsync(item, composerFact, token).ConfigureAwait(false);
                await CloseCurrentPayloadAsync().ConfigureAwait(false);
                if (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } pendingComposer && pendingComposer.Item <= item) throw Invalid();
                continue;
            }
            if (manifest.Items[item].Kind is not (ProfileTransferPayloadKind.PrivateDocumentArchive or
                    ProfileTransferPayloadKind.PortableConfigurationArchive) ||
                itemKinds![item] == 2 || TaskSourceForItem(item) is not null) continue;
            token.ThrowIfCancellationRequested(); documentProjectionClose = null;
            await ExtractAsync(item).ConfigureAwait(false);
            await ReadDocumentAsync(item, token).ConfigureAwait(false);
            await CloseCurrentPayloadAsync().ConfigureAwait(false);
            if (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } pending && pending.Item <= item) throw Invalid();
        }
        if (documentIndexPosition != documentOccurrenceCount) throw Invalid();
        for (var i = 0; i < documentAliasTargets!.Length; i++)
            if (documentAliasTargets[i] >= 0 && !documentAliasesMatched![i]) documentSoundBindingsComplete = false;
        for (var i = 0; i < documentFactsCount; i++)
            if (!documentFactsSeen![i]) documentBindingsComplete = false;
        if (ProfileTransferCaptureArchiveCodec.HasCurrentDocumentRosterSyntax(observationSummary?.Header.SchemaVersion))
        {
            // Missing contributors are not declared absence or permission to
            // replace entered work. Each framing retains its exact declared roster.
            var definitionCount = ProfileTransferCaptureArchiveCodec.DocumentDefinitionCountForSchema(
                observationSummary!.Header.SchemaVersion);
            for (var ordinal = 0; ordinal < definitionCount; ordinal++)
            {
                var currentFacts = 0;
                for (var index = 0; index < documentFactsCount; index++)
                    if (documentFacts![index] is { } fact && fact.DefinitionOrdinal == ordinal &&
                        fact.Role == ProfileTransferDocumentRole.Current) currentFacts++;
                if (currentFacts != 1) documentBindingsComplete = false;
            }
        }
        FinishComposerCorrespondence();
        await ObserveComposerRestoreCarrierAsync(token).ConfigureAwait(false);
        FinishDocumentProjectionCorrespondence(); FinishDocumentPhotoAccountCorrespondence();
        FinishDocumentLocalModelCorrespondence();
        if (!documentBindingsComplete || !documentSoundBindingsComplete)
            holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented;
    }
    private void RetireDocumentControls()
    {
        RequireComposerControlsRetired();
        if (documentPhotoAccountBorrow is not null || documentProjection is not null || documentBytes is not null ||
            documentModelCredit != 0) throw Invalid();
        if (documentFactControl is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        if (documentFacts is not null) Array.Clear(documentFacts);
        if (documentFactsSeen is not null) Array.Clear(documentFactsSeen);
        if (documentNamespaceSources is not null) Array.Clear(documentNamespaceSources);
        if (documentNamespaceCounts is not null) Array.Clear(documentNamespaceCounts);
        if (documentNamespaceAliases is not null) Array.Clear(documentNamespaceAliases);
        if (documentAliasTargets is not null) Array.Clear(documentAliasTargets);
        if (documentAliasLeaves is not null) Array.Clear(documentAliasLeaves);
        if (documentAliasesMatched is not null) Array.Clear(documentAliasesMatched);
        documentFacts = null; documentFactsSeen = null; documentNamespaceSources = null; documentNamespaceCounts = null;
        documentNamespaceAliases = null; documentAliasTargets = null; documentAliasLeaves = null;
        documentAliasesMatched = null; documentFactControl = null;
        documentOccurrencesFile = documentIndexesFile = documentOrderedIndex = null;
    }
}
