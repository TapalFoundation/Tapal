using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

// A same-input portable Excluded-node/fact correspondence. This does not recover
// original private values, current principal rights, reset intent or history.
internal sealed partial class ProfileTransferRestoreInputSession
{
    private const int DocumentSoundIndex = 1;
    private const int DocumentProjectionIndex = 2;
    private const long DocumentProjectionControlBytes = 16 * 1024;
    private const long DocumentProjectionControlReferences = 128;
    private long documentProjectionsValidated;
    private bool documentProjectionBindingsComplete = true;

    private static long DocumentProjectionInitialOwnedBytes() => checked(
        DocumentProjectionControlBytes + DocumentProjectionControlReferences * IntPtr.Size);

    private static bool IsSupportedDocumentProjection(ProfileTransferCaptureProjectionObservation value) =>
        value.Disposition is ProfileTransferCaptureDisposition.AuthorityOmitted or
            ProfileTransferCaptureDisposition.PrivatePathOmitted;

    private async Task CaptureDocumentProjectionRecordAsync(ProfileTransferCaptureProjectionObservation value,
        int schema)
    {
        var fact = RequireDocumentFact(value.Locator);
        if (value.SourceId != fact.SourceId ||
            families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document) throw Invalid();
        var group = await ReadGroupAsync(value.Locator.PayloadGroup).ConfigureAwait(false);
        if (group.SourceId != fact.SourceId || group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload ||
            group.SourceRole != fact.Role || group.Selector != ProfileTransferCaptureSelector.WholeItem ||
            group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1) throw Invalid();
        if (value.Locator.ElementOrdinal != 0)
        {
            // Other producers may have a different semantic element convention.
            // Its bare syntax does not establish this copied Content preorder.
            documentProjectionBindingsComplete = false; return;
        }
        var item = ManifestIndex(group.ManifestItemId);
        await WriteSyntaxSlotAsync(documentOccurrencesFile!, documentOccurrenceCount, value, schema).ConfigureAwait(false);
        PutDocumentIndex(new(item, checked((int)fact.FactOrdinal), value.Locator.FieldOrdinal,
            value.Locator.ElementOrdinal, documentOccurrenceCount, DocumentProjectionIndex), indexControl!);
        await documentIndexesFile!.WriteAsync(checked(documentOccurrenceCount * IndexBytes), indexControl!).ConfigureAwait(false);
        documentOccurrenceCount = checked(documentOccurrenceCount + 1);
    }

    private async Task<ProfileTransferCaptureProjectionObservation> ReadDocumentProjectionAsync(DocumentIndex index)
    {
        if (index.Kind != DocumentProjectionIndex) throw Invalid();
        // The existing copied bare decoder constructs one bounded scalar DTO.
        // Its serial control/reference peak was admitted before Session factories.
        var record = await ReadSyntaxSlotAsync(documentOccurrencesFile!, index.Occurrence, documentFactControl!).ConfigureAwait(false);
        if (record is not ProfileTransferCaptureProjectionObservation value ||
            value.Locator.Carrier != ProfileTransferCaptureCarrier.Document ||
            value.SourceId != value.Locator.SourceId || value.Locator.RowOrNodeOrdinal != index.Fact ||
            value.Locator.FieldOrdinal != index.Field || value.Locator.ElementOrdinal != index.Element) throw Invalid();
        _ = RequireDocumentFact(value.Locator); return value;
    }

    private async Task ValidateDocumentProjectionNodeAsync(int item, int fact, int field,
        ProfileTransferDocumentValue node, CancellationToken token)
    {
        var supportedMatches = 0;
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index &&
            index.Item == item && index.Fact == fact && index.Field == field &&
            index.Element == 0 && index.Kind == DocumentProjectionIndex)
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadDocumentProjectionAsync(index).ConfigureAwait(false);
            if (!IsSupportedDocumentProjection(value))
            {
                // A valid foreign disposition is not silently interpreted as
                // this source's AuthorityOmitted/PrivatePathOmitted convention.
                documentProjectionBindingsComplete = false;
            }
            else
            {
                if (node.Kind != ProfileTransferDocumentValueKind.Excluded ||
                    node.ExcludedPresence != value.OriginalPresence) throw Invalid();
                var expected = node.Text is "SourceRepairStoragePath" ?
                    ProfileTransferCaptureDisposition.PrivatePathOmitted : ProfileTransferCaptureDisposition.AuthorityOmitted;
                if (value.Disposition != expected) throw Invalid();
                supportedMatches++;
                if (supportedMatches > 1)
                {
                    // Repeated equal bare facts are permitted. They do not
                    // establish unique or exhaustive foreign source coverage.
                    documentProjectionBindingsComplete = false;
                }
                else documentProjectionsValidated = checked(documentProjectionsValidated + 1);
            }
            documentIndexPosition++;
        }
        // Older producers may omit this relation section. Missing data is an
        // incomplete finite subset, never proof that original authority was absent.
        if (node.Kind == ProfileTransferDocumentValueKind.Excluded && supportedMatches == 0)
            documentProjectionBindingsComplete = false;
    }

    private async Task FinishDocumentProjectionIndexesForItemAsync(int item, CancellationToken token)
    {
        while (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index &&
            index.Item == item && index.Kind == DocumentProjectionIndex)
        {
            token.ThrowIfCancellationRequested();
            var value = await ReadDocumentProjectionAsync(index).ConfigureAwait(false);
            if (IsSupportedDocumentProjection(value)) throw Invalid();
            // An unsupported foreign convention beyond this copied tree cannot
            // be promoted into a matched path. Preserve its explicit incomplete hold.
            documentProjectionBindingsComplete = false; documentIndexPosition++;
        }
    }

    private void FinishDocumentProjectionCorrespondence()
    {
        // The existing inert archive binding aggregate now names both metadata
        // and this finite projection subset. Full document/history holds remain.
        if (!documentProjectionBindingsComplete) documentBindingsComplete = false;
    }
}
