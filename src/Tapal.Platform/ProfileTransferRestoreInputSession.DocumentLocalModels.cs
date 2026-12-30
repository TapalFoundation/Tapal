using Tapal.Core.Contracts;

namespace Tapal.Platform;

// Same-input historical omission-marker correspondence only. No model path,
// weight/file observer, provisioner/runtime or source/target/import authority.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int DocumentLocalModelIndex = 4;
    private static long DocumentLocalModelInitialOwnedBytes() => checked(16384L + 128L * IntPtr.Size);
    private long documentLocalModelReferencesValidated;
    private bool documentLocalModelBindingsComplete = true;

    private async Task CaptureDocumentLocalModelRecordAsync(ProfileTransferCaptureAssetOccurrence value,
        int schema)
    {
        var fact = RequireDocumentFact(value.Locator);
        if (fact.DefinitionOrdinal != 21 || fact.Presence != ProfileTransferDocumentPresence.Present ||
            value.Locator.Carrier != ProfileTransferCaptureCarrier.Document ||
            families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document) throw Invalid();
        var group = await ReadGroupAsync(value.Locator.PayloadGroup).ConfigureAwait(false);
        if (group.SourceId != fact.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
            group.SourceRole != fact.Role || group.Selector != ProfileTransferCaptureSelector.WholeItem ||
            group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1) throw Invalid();
        var item = ManifestIndex(group.ManifestItemId);
        await WriteSyntaxSlotAsync(documentOccurrencesFile!, documentOccurrenceCount, value, schema).ConfigureAwait(false);
        PutDocumentIndex(new(item, checked((int)fact.FactOrdinal), value.Locator.FieldOrdinal,
            value.Locator.ElementOrdinal, documentOccurrenceCount, DocumentLocalModelIndex), indexControl!);
        await documentIndexesFile!.WriteAsync(checked(documentOccurrenceCount * IndexBytes), indexControl!).ConfigureAwait(false);
        documentOccurrenceCount = checked(documentOccurrenceCount + 1);
    }
    private async Task<ProfileTransferCaptureAssetOccurrence> ReadDocumentLocalModelOccurrenceAsync(DocumentIndex index)
    {
        if (index.Kind != DocumentLocalModelIndex) throw Invalid();
        var record = await ReadSyntaxSlotAsync(documentOccurrencesFile!, index.Occurrence, documentFactControl!).ConfigureAwait(false);
        if (record is not ProfileTransferCaptureAssetOccurrence value ||
            value.Locator.Carrier != ProfileTransferCaptureCarrier.Document || value.Locator.RowOrNodeOrdinal != index.Fact ||
            value.Locator.FieldOrdinal != index.Field || value.Locator.ElementOrdinal != index.Element) throw Invalid();
        var fact = RequireDocumentFact(value.Locator);
        if (fact.DefinitionOrdinal != 21 || fact.Presence != ProfileTransferDocumentPresence.Present ||
            families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document) throw Invalid();
        return value;
    }
    private static ProfileTransferDocumentValue? LocalModelField(ProfileTransferDocumentValue node, string name)
    {
        foreach (var field in node.Fields) if (field.Name == name) return field.Value;
        return null;
    }
    private static bool IsLocalModelMarker(ProfileTransferDocumentValue value) =>
        value.Kind == ProfileTransferDocumentValueKind.Excluded && value.Text == "LocalModelAsset" &&
        value.ExcludedPresence is ProfileTransferDocumentExcludedPresence.Null or
            ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present;
    private static bool IsSupportedLocalModelOccurrence(ProfileTransferCaptureAssetOccurrence value)
    {
        if (value.Locator.FieldOrdinal is < 1 or > 4 || value.AliasSpace != ProfileTransferCaptureAliasSpace.None ||
            value.RelationKind != 0 || value.NamespaceOrdinal != 0 || value.AliasOrdinal != 0) return false;
        return value.Presence switch
        {
            ProfileTransferCaptureAssetPresence.Value => value.Encoding == ProfileTransferCaptureKeyEncoding.Utf8 &&
                value.Resolution == ProfileTransferCaptureResolution.PrivateModelOmitted,
            ProfileTransferCaptureAssetPresence.Null or ProfileTransferCaptureAssetPresence.Empty =>
                value.Encoding == ProfileTransferCaptureKeyEncoding.None && value.Resolution == ProfileTransferCaptureResolution.NoValue,
            _ => false
        };
    }
    private static bool SameLocalModelMapping(ProfileTransferCaptureAssetOccurrence left,
        ProfileTransferCaptureAssetOccurrence right) => left.Locator == right.Locator && left.Presence == right.Presence &&
        left.Encoding == right.Encoding && left.AliasSpace == right.AliasSpace && left.RelationKind == right.RelationKind &&
        left.NamespaceOrdinal == right.NamespaceOrdinal && left.AliasOrdinal == right.AliasOrdinal && left.Resolution == right.Resolution;

    private static ProfileTransferDocumentValue? ResolveLocalModelMarker(ProfileTransferDocumentArchiveEntry entry,
        int field, int element, out bool geometryKnown)
    {
        geometryKnown = true;
        if (entry.Presence == ProfileTransferDocumentPresence.Absent || entry.Content.Kind != ProfileTransferDocumentValueKind.Object)
            return null;
        var imported = LocalModelField(entry.Content, "importedPaths");
        if (field == 1)
        {
            // A preserved list exposes exact extent/order. An older whole
            // UnresolvedAsset container omits that extent, so cannot prove it.
            if (imported is { Kind: ProfileTransferDocumentValueKind.UnresolvedAsset })
            { geometryKnown = false; return null; }
            return imported is { Kind: ProfileTransferDocumentValueKind.List } && imported.Items.Count != 0 &&
                element >= 0 && element < imported.Items.Count ? imported.Items[element] : null;
        }
        if (field is 2 or 3)
        {
            var models = LocalModelField(entry.Content, "models");
            if (models is not { Kind: ProfileTransferDocumentValueKind.List } || element < 0 || element >= models.Items.Count) return null;
            var row = models.Items[element]; // Null rows still occupy their original list index.
            return row.Kind == ProfileTransferDocumentValueKind.Object
                ? LocalModelField(row, field == 2 ? "registrationPath" : "modelPath") : null;
        }
        if (field == 4)
        {
            if (imported is { Kind: ProfileTransferDocumentValueKind.UnresolvedAsset })
            { geometryKnown = false; return null; }
            if (element != 0) return null;
            if (imported is { Kind: ProfileTransferDocumentValueKind.List, Items.Count: 0 }) return imported;
            return imported is { Kind: ProfileTransferDocumentValueKind.Excluded, Text: "LocalModelAsset",
                ExcludedPresence: ProfileTransferDocumentExcludedPresence.Null } ? imported : null;
        }
        geometryKnown = false; return null;
    }
    private bool ValidateLocalModelMapping(ProfileTransferDocumentArchiveEntry entry,
        ProfileTransferCaptureAssetOccurrence value)
    {
        if (!IsSupportedLocalModelOccurrence(value))
        {
            // Opaque source references use base code+8, including10/11/12.
            // Other valid foreign conventions remain data without this proof.
            documentLocalModelBindingsComplete = false; return false;
        }
        var marker = ResolveLocalModelMarker(entry, value.Locator.FieldOrdinal, value.Locator.ElementOrdinal, out var geometryKnown);
        if (geometryKnown && marker is null) throw Invalid();
        if (marker is null || marker.Kind != ProfileTransferDocumentValueKind.List && !IsLocalModelMarker(marker))
        { documentLocalModelBindingsComplete = false; return false; }
        var presence = marker.Kind == ProfileTransferDocumentValueKind.List && marker.Items.Count == 0
            ? ProfileTransferCaptureAssetPresence.Empty
            : marker.ExcludedPresence switch
            {
                ProfileTransferDocumentExcludedPresence.Null => ProfileTransferCaptureAssetPresence.Null,
                ProfileTransferDocumentExcludedPresence.Empty => ProfileTransferCaptureAssetPresence.Empty,
                ProfileTransferDocumentExcludedPresence.Present => ProfileTransferCaptureAssetPresence.Value,
                _ => throw Invalid()
            };
        if (presence != value.Presence) throw Invalid();
        return true;
    }
    private static int CompareLocalModelCoordinate(DocumentIndex value, int field, int element)
    { var order = value.Field.CompareTo(field); return order != 0 ? order : value.Element.CompareTo(element); }
    private async Task ConsumeLocalModelCoordinateAsync(ProfileTransferDocumentArchiveEntry entry, int item, int fact,
        int field, int element, bool sourceConventionSupported, CancellationToken token)
    {
        // At most two bounded scalar occurrence DTOs and the existing live TPDD
        // marker references coexist. No cloned tree/list/dictionary/source read.
        ProfileTransferCaptureAssetOccurrence? firstMatched = null; long matches = 0;
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index &&
            index.Item == item && index.Fact == fact && index.Kind == DocumentLocalModelIndex &&
            CompareLocalModelCoordinate(index, field, element) <= 0)
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadDocumentLocalModelOccurrenceAsync(index).ConfigureAwait(false);
            var matched = ValidateLocalModelMapping(entry, value);
            if (CompareLocalModelCoordinate(index, field, element) < 0)
            {
                // Any supported earlier coordinate had no matching marker in
                // the exact preserved traversal; unknown geometry stays held.
                if (matched) throw Invalid();
            }
            else if (matched)
            {
                if (firstMatched is not null)
                {
                    if (!SameLocalModelMapping(firstMatched, value)) throw Invalid();
                    documentLocalModelBindingsComplete = false; // Equal repetition cannot prove unique coverage.
                }
                else firstMatched = value;
                matches = checked(matches + 1);
                if (matches == 1 && sourceConventionSupported)
                    documentLocalModelReferencesValidated = checked(documentLocalModelReferencesValidated + 1);
            }
            documentIndexPosition++;
        }
        if (matches == 0) documentLocalModelBindingsComplete = false;
    }
    private async Task ValidateDocumentLocalModelsAsync(ProfileTransferDocumentArchiveEntry entry, int item, int fact,
        CancellationToken token)
    {
        if (entry.SourceSlot.DefinitionOrdinal != 21) return;
        var supported = entry.Presence == ProfileTransferDocumentPresence.Present && entry.SourceSchemaVersion is >= 1 and <= 2 &&
            entry.SourceSlot.Role is ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.PreparedTemporary;
        if (entry.Presence == ProfileTransferDocumentPresence.Present && !supported) documentLocalModelBindingsComplete = false;
        if (entry.Presence == ProfileTransferDocumentPresence.Present)
        {
            var imported = LocalModelField(entry.Content, "importedPaths");
            if (imported is { Kind: ProfileTransferDocumentValueKind.List } && imported.Items.Count != 0)
                for (var element = 0; element < imported.Items.Count; element++)
                    await ConsumeLocalModelCoordinateAsync(entry, item, fact, 1, element, supported, token).ConfigureAwait(false);
            else if (imported is not null && imported.Kind == ProfileTransferDocumentValueKind.UnresolvedAsset)
                documentLocalModelBindingsComplete = false;
            var models = LocalModelField(entry.Content, "models");
            for (var field = 2; field <= 3; field++)
                if (models is { Kind: ProfileTransferDocumentValueKind.List })
                    for (var element = 0; element < models.Items.Count; element++)
                        if (models.Items[element].Kind == ProfileTransferDocumentValueKind.Object &&
                            LocalModelField(models.Items[element], field == 2 ? "registrationPath" : "modelPath") is not null)
                            await ConsumeLocalModelCoordinateAsync(entry, item, fact, field, element, supported, token).ConfigureAwait(false);
            if (imported is { Kind: ProfileTransferDocumentValueKind.List, Items.Count: 0 } ||
                imported is { Kind: ProfileTransferDocumentValueKind.Excluded, Text: "LocalModelAsset",
                    ExcludedPresence: ProfileTransferDocumentExcludedPresence.Null })
                await ConsumeLocalModelCoordinateAsync(entry, item, fact, 4, 0, supported, token).ConfigureAwait(false);
        }
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } remaining &&
            remaining.Item == item && remaining.Fact == fact && remaining.Kind == DocumentLocalModelIndex)
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadDocumentLocalModelOccurrenceAsync(remaining).ConfigureAwait(false);
            if (ValidateLocalModelMapping(entry, value)) throw Invalid();
            documentIndexPosition++;
        }
    }
    private void FinishDocumentLocalModelCorrespondence()
    {
        for (var index = 0; index < documentFactsCount; index++)
            if (documentFacts![index] is { DefinitionOrdinal: 21, Presence: ProfileTransferDocumentPresence.Present } &&
                !documentFactsSeen![index]) documentLocalModelBindingsComplete = false;
        if (!documentLocalModelBindingsComplete)
        {
            documentBindingsComplete = false;
            holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented;
        }
    }
}
