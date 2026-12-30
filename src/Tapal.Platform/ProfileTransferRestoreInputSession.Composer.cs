using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    // Admit the codec/policy UTF8 objects, two static mail-name arrays and
    // shared invocation AsyncLocal before the first Composer class touch. The
    // model loan separately admits per-owner 4096 invocation backing and all
    // wire/model/validation overlap; neither reserve is a runtime heap bound.
    private const long ComposerInitialOwnedBytes = 65536;
    private byte[]? composerWire;
    private ProfileTransferQueuedProjection? composerProjection;
    private ProfileTransferQueuedArchiveEntry? composerModel;
    private Task? composerProjectionClose;
    private long composerModelCredit, composerArchivesValidated, composerFactsValidated;
    private bool composerBindingsComplete = true;

    private async Task<int> FindDeclaredComposerFactAsync(int item)
    {
        var selected = manifest.Items[item];
        if (selected.Kind != ProfileTransferPayloadKind.NonRunnableProviderQueueArchive) return -1;
        if (manifest.UsesTrackedSendSyntax && sqlTableSlots is not null && sqlTableSlots[item] >= 0)
            return -1; // Already identified by the exact original SQL table/group witness.
        if (selected.PayloadSchemaVersion is not (1 or 7 or 8 or 9)) { composerBindingsComplete = false; return -1; }
        var found = -1; var supported = true;
        for (var index = 0; index < documentFactsCount; index++)
        {
            var fact = documentFacts![index]!;
            if (fact.DefinitionOrdinal != 11 || fact.Presence != ProfileTransferDocumentPresence.Present || fact.PayloadGroup == 0)
                continue;
            var group = await ReadGroupAsync(fact.PayloadGroup).ConfigureAwait(false);
            if (group.ManifestItemId != selected.ItemId) continue;
            if (found >= 0) throw Invalid();
            found = index; // Uniqueness covers supported and unsupported candidates alike.
            if (families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document || group.SourceId != fact.SourceId ||
                group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload || group.SourceRole != fact.Role ||
                group.ManifestKind != selected.Kind || group.PayloadSchema != selected.PayloadSchemaVersion ||
                group.Selector != ProfileTransferCaptureSelector.WholeItem || group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1 ||
                fact.PortableLogicalLength != selected.PlaintextLength || fact.PortableLogicalSha256 != selected.PlaintextSha256)
                throw Invalid();
            // Unsupported historical source forms stay in the existing generic
            // authenticated-item/unsupported path; no second extraction/claim.
            if (fact.SourceSchema is not { } composerSourceSchema || !ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(composerSourceSchema) ||
                (fact.SourceSchema == ComposerPreservedInputContract.MainDocumentSchemaVersion
                    ? selected.PayloadSchemaVersion is not (8 or 9)
                    : (fact.SourceSchema is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion ? selected.PayloadSchemaVersion != 7 : selected.PayloadSchemaVersion != 1)) || fact.Role is not
                (ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.PreparedTemporary))
            { composerBindingsComplete = false; supported = false; }
        }
        if (found < 0) composerBindingsComplete = false;
        return supported ? found : -1;
    }
    private void FinishComposerCorrespondence()
    {
        for (var index = 0; index < documentFactsCount; index++)
            if (documentFacts![index] is { DefinitionOrdinal: 11, Presence: ProfileTransferDocumentPresence.Present } &&
                !documentFactsSeen![index]) composerBindingsComplete = false;
        if (!composerBindingsComplete)
            holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented |
                ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
    }
    private void BeginComposerItem()
    {
        if (composerProjection is not null || composerModel is not null || composerWire is not null || composerModelCredit != 0 ||
            composerProjectionClose is { IsCompletedSuccessfully: false }) throw Invalid();
        // A known completed close permits serial reuse. Cached uncertain B
        // and every actual connected model/input/credit remain irreplaceable.
        composerProjectionClose = null;
    }
    private async Task ReadComposerAsync(int item, int factIndex, CancellationToken token,
        Func<ProfileTransferQueuedArchiveEntry,CancellationToken,Task>? consumeOriginal = null)
    {
        Exception? first = null;
        try
        {
            var length = manifest.Items[item].PlaintextLength;
            if (length > Array.MaxLength)
            {
                composerBindingsComplete = false;
                holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
            }
            else
            {
                AdmitMemory(length); composerModelCredit = length;
                composerWire = new byte[checked((int)length)]; payloadRead!.Reset();
                await ExactPayloadAsync(composerWire, token).ConfigureAwait(false);
                if (await payloadRead.ReadCopiedAsync(control!.AsMemory(0, 1), token).ConfigureAwait(false) != 0) throw Invalid();
                // The exact completed copied bytes are never modified between
                // this no-model extent/capacity pass and the real decoder.
                var footprint = ProfileTransferQueuedArchiveCodec.InspectComposerDecodeFootprint(composerWire, token);
                AdmitMemory(footprint.ModeledBytes); composerModelCredit = checked(composerModelCredit + footprint.ModeledBytes);
                composerProjection = ProfileTransferQueuedProjection.ForComposer(Body, Retirement, Retirement);
                composerModel = ProfileTransferQueuedArchiveCodec.DecodeComposerArchive(composerProjection, composerWire, token);
                var fact = documentFacts![factIndex] ?? throw Invalid();
                var role = fact.Role switch
                {
                    ProfileTransferDocumentRole.Current => "Current",
                    ProfileTransferDocumentRole.PreparedTemporary => "PreparedTemporary",
                    _ => throw Invalid()
                };
                if (manifest.Items[item].PayloadSchemaVersion != ProfileTransferQueuedArchiveCodec.PayloadSchemaForComposer(composerModel) ||
                    manifest.Items[item].PayloadSchemaVersion == 9 &&
                    !ProfileTransferCaptureArchiveCodec.HasComposerManagedInputSyntax(observationSummary?.Header.SchemaVersion ?? 0)) throw Invalid();
                if (consumeOriginal is null && documentFactsSeen![factIndex] || composerModel.Carrier != ProfileTransferQueuedCarrier.ComposerRecovery ||
                    composerModel.SourceRole != role || composerModel.SourceSchemaVersion != fact.SourceSchema ||
                    composerModel.PageOrdinal != 0 || composerModel.RowOrdinal != 0 || composerModel.SourceRowId is not null ||
                    !ProfileTransferQueuedPayloadPolicy.IsComposerSource(composerModel.SourceName, composerModel.SourceRole)) throw Invalid();
                // Finite schema/role/item material correspondence only. TPQA
                // omits fact ordinal/source occurrence/form/encoding/original
                // physical length/repair-held/principal/writer authority; its
                // legal source-name syntax cannot recover those original facts.
                if (consumeOriginal is not null)
                    await consumeOriginal(composerModel, token).ConfigureAwait(false);
                else { documentFactsSeen![factIndex] = true; composerFactsValidated++; composerArchivesValidated++; }
                if (fact.SourceSchema == ComposerPreservedInputContract.MainDocumentSchemaVersion)
                    // Structural TPQA8/9 validation cannot prove the separate
                    // authenticated pair/link or issue a target document writer.
                    holds |= ProfileTransferRestoreInputHold.OtherPayloadSyntaxNotImplemented;
            }
            documentBindingsComplete = false;
            holds |= ProfileTransferRestoreInputHold.DocumentCarrierRelationsNotImplemented;
            // Composer does not encode TPDD Content-preorder sound/projection
            // coordinates. Any such declaration remains unimplemented data.
            if (await CurrentDocumentIndexAsync().ConfigureAwait(false) is { } index && index.Item == item)
                documentSoundBindingsComplete = false;
            await SkipDocumentIndexesAsync(item).ConfigureAwait(false);
        }
        catch (Exception error) { first = error; Body(error); }
        finally
        {
            try { await RetireComposerProjectionAsync().ConfigureAwait(false); }
            catch (Exception error) { Retirement(error); first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
    private Task RetireComposerProjectionAsync() => composerProjectionClose ??= RetireComposerProjectionActualAsync();
    private async Task RetireComposerProjectionActualAsync()
    {
        try
        {
            // Ordinary and retained validation share this close before their
            // plaintext payload tail. Join the actual native copied-read Task,
            // then the real projection's cached model/buffer/frame close; B
            // keeps wire/model/credit/plaintext/read gate/source/key connected.
            if (composerWire is not null && payloadRead is { } read) await JoinActualCopiedReadAsync(read).ConfigureAwait(false);
            if (composerProjection is { } actual) await actual.DisposeAsync().ConfigureAwait(false);
            var remaining = checked(transientMemory - composerModelCredit);
            if (remaining < 0) throw Invalid();
            if (composerWire is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            composerProjection = null; composerModel = null; composerWire = null;
            transientMemory = remaining; composerModelCredit = 0;
        }
        catch (Exception error) { Retirement(error); throw; }
    }
    private void RequireComposerControlsRetired()
    {
        if (composerProjection is not null || composerModel is not null || composerWire is not null || composerModelCredit != 0 ||
            composerProjectionClose is { IsCompletedSuccessfully: false }) throw Invalid();
    }
}
