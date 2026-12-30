// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long ComposerRestoreEligibilityInitialBytes = 32768;
    private SupportedRestoreComposerCarrier? composerRestoreCarrier;
    private bool composerRestoreReceiverAdmitted;

    private async Task ObserveComposerRestoreCarrierAsync(CancellationToken token)
    {
        var main = -1;
        for (var i = 0; i < documentFactsCount; i++)
        {
            token.ThrowIfCancellationRequested(); var fact = documentFacts![i]!;
            if (fact.Role != ProfileTransferDocumentRole.Current || fact.SourceOccurrence != 0 ||
                fact.DefinitionOrdinal != 11) continue;
            if (main >= 0) return;
            main = i;
        }
        if (main < 0) return;
        var a = documentFacts![main]!;
        if (!documentFactsSeen![main] || families![a.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document ||
            a.SourceSchema is not { } composerSourceSchema || !ComposerPreservedInputContract.IsSupportedDocumentSchemaVersion(composerSourceSchema) ||
            a.Presence != ProfileTransferDocumentPresence.Present || a.RepairHeld is not null || a.PayloadGroup == 0) return;
        var ag = await ReadGroupAsync(a.PayloadGroup).ConfigureAwait(false);
        var ai = ManifestIndex(ag.ManifestItemId); var am = manifest.Items[ai];
        static bool GroupMatches(ProfileTransferCapturePayloadDeclaration group, ProfileTransferCaptureDocumentFact fact,
            ProfileTransferItem item) => group.SourceId == fact.SourceId &&
            group.GroupKind == ProfileTransferCaptureGroupKind.DocumentPayload && group.SourceRole == fact.Role &&
            group.ManifestKind == item.Kind && group.PayloadSchema == item.PayloadSchemaVersion &&
            group.Selector == ProfileTransferCaptureSelector.WholeItem && group.FirstLogicalOrdinal == 0 && group.LogicalCount == 1 &&
            fact.PortableLogicalLength == item.PlaintextLength && fact.PortableLogicalSha256 == item.PlaintextSha256;
        var preservedMain = a.SourceSchema == ComposerPreservedInputContract.MainDocumentSchemaVersion;
        if (!GroupMatches(ag,a,am) || am.Kind != ProfileTransferPayloadKind.NonRunnableProviderQueueArchive ||
            (preservedMain ? am.PayloadSchemaVersion is not (8 or 9) : am.PayloadSchemaVersion != (a.SourceSchema is 5 or ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion ? 7 : 1)) ||
            am.PayloadSchemaVersion == 9 && !ProfileTransferCaptureArchiveCodec.HasComposerManagedInputSyntax(
                observationSummary?.Header.SchemaVersion ?? 0)) throw Invalid();
        var archive = -1;
        for (var i = 0; i < documentFactsCount; i++)
        {
            token.ThrowIfCancellationRequested(); var fact = documentFacts![i]!;
            if (fact.DefinitionOrdinal != ProfileTransferDocumentArchiveCodec.ComposerPreservedInputDocumentOrdinal || fact.SourceId != a.SourceId) continue;
            if (!preservedMain)
            {
                // A legacy main is not permission to omit a present archive,
                // including a prepared/retired/repair-held companion. Older
                // rosters may genuinely predate this document definition.
                if (fact.Presence != ProfileTransferDocumentPresence.Absent || fact.RepairHeld is not null) return;
            }
            else if (fact.Role == ProfileTransferDocumentRole.Current && fact.SourceOccurrence == 0)
            {
                if (archive >= 0) return;
                archive = i;
            }
        }
        if (!preservedMain)
        {
            var receiver = checked(32L * am.PlaintextLength + 128L * 1024 * 1024);
            composerRestoreCarrier = new(ai,main,am.ItemId,am.PlaintextSha256,-1,-1,
                string.Empty,string.Empty,a.SourceId,receiver);
            return;
        }
        // Main6 always requires its real active archive path; missing/retired
        // archive cannot fall back to the ordinary legacy branch above.
        if (!ProfileTransferCaptureArchiveCodec.HasComposerPreservedInputSyntax(
                observationSummary?.Header.SchemaVersion ?? 0) || archive < 0) return;
        var b = documentFacts![archive]!;
        if (!documentFactsSeen![archive] || b.SourceSchema != ComposerPreservedInputContract.ArchiveDocumentSchemaVersion ||
            b.Presence != ProfileTransferDocumentPresence.Present || b.RepairHeld is not null || b.PayloadGroup == 0) return;
        var bg = await ReadGroupAsync(b.PayloadGroup).ConfigureAwait(false);
        var bi = ManifestIndex(bg.ManifestItemId); var bm = manifest.Items[bi];
        if (ai == bi || !GroupMatches(bg,b,bm) || bm.Kind != ProfileTransferPayloadKind.PrivateDocumentArchive ||
            (am.PayloadSchemaVersion == 9 ? bm.PayloadSchemaVersion is not (1 or 3) : bm.PayloadSchemaVersion != 1)) throw Invalid();
        // Finite conservative target/model credit; never a write grant.
        // Large individual inputs may refuse before any target publication.
        var pairedReceiver = checked(32L * checked(am.PlaintextLength + bm.PlaintextLength) + 128L * 1024 * 1024);
        composerRestoreCarrier = new(ai,main,am.ItemId,am.PlaintextSha256,
            bi,archive,bm.ItemId,bm.PlaintextSha256,a.SourceId,pairedReceiver);
    }

    internal SupportedRestoreComposerCarrier RequireComposerRestoreCarrier()
    {
        RequireSettledRetainedValidation();
        return composerRestoreCarrier ?? throw new InvalidDataException(
            "This input has no supported singular current unprepared Composer input; originals remain unchanged.");
    }

    internal Task StartComposerRestoreConsumption(SupportedRestoreComposerCarrier carrier,
        Func<ProfileTransferQueuedArchiveEntry,CancellationToken,Task> main,
        Func<ProfileTransferDocumentArchiveEntry,CancellationToken,Task> archive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(main); ArgumentNullException.ThrowIfNull(archive);
        token.ThrowIfCancellationRequested(); RequireSettledRetainedValidation();
        lock (ConsumptionGate)
        {
            if (!ReferenceEquals(composerRestoreCarrier, carrier) || composerRestoreReceiverAdmitted || consumption is not null ||
                !carrier.HasPreservedInput && (carrier.ArchiveManifestOrdinal != -1 || carrier.ArchiveFactOrdinal != -1 ||
                    carrier.ArchiveItemId.Length != 0 || carrier.ArchivePlaintextSha256.Length != 0))
                throw Invalid();
            AdmitMemory(carrier.ReceiverBytes);
            composerRestoreReceiverAdmitted = true; // retained until the exact input closes AFTER target settlement
            return StartOwnedConsumption(async (borrowed, ct) =>
            {
                var item = borrowed.Item;
                if (item.ItemId == carrier.MainItemId || carrier.HasPreservedInput && item.ItemId == carrier.ArchiveItemId)
                    await borrowed.ReadOriginalComposerPartAsync(carrier, main, archive, ct).ConfigureAwait(false);
                // Other items were authenticated by the original envelope. This
                // explicit partial feature neither imports nor marks them ready.
            }, token);
        }
    }

    internal sealed partial class OwnedConsumptionItem
    {
        private bool composerRestoreStarted;
        private Task? actualComposerRestoreRead;
        private void RequireOriginalComposerPart(SupportedRestoreComposerCarrier carrier)
        {
            RequireCurrent(); var actual = session ?? throw Invalid();
            if (!ReferenceEquals(actual.composerRestoreCarrier, carrier) || !actual.composerRestoreReceiverAdmitted ||
                (actual.currentItem != carrier.MainManifestOrdinal &&
                    (!carrier.HasPreservedInput || actual.currentItem != carrier.ArchiveManifestOrdinal)))
                throw Invalid();
            var main = actual.currentItem == carrier.MainManifestOrdinal;
            var selected = actual.manifest.Items[actual.currentItem];
            var fact = actual.documentFacts![main ? carrier.MainFactOrdinal : carrier.ArchiveFactOrdinal] ?? throw Invalid();
            if (!ReferenceEquals(item, selected) || selected.ItemId != (main ? carrier.MainItemId : carrier.ArchiveItemId) ||
                selected.PlaintextSha256 != (main ? carrier.MainPlaintextSha256 : carrier.ArchivePlaintextSha256) ||
                fact.SourceId != carrier.SourceId || !actual.documentFactsSeen![main ? carrier.MainFactOrdinal : carrier.ArchiveFactOrdinal] ||
                fact.DefinitionOrdinal != (main ? 11 : ProfileTransferDocumentArchiveCodec.ComposerPreservedInputDocumentOrdinal) || fact.Role != ProfileTransferDocumentRole.Current ||
                fact.SourceOccurrence != 0 || fact.Presence != ProfileTransferDocumentPresence.Present || fact.RepairHeld is not null)
                throw Invalid();
        }
        internal Task ReadOriginalComposerPartAsync(SupportedRestoreComposerCarrier carrier,
            Func<ProfileTransferQueuedArchiveEntry,CancellationToken,Task> consumeMain,
            Func<ProfileTransferDocumentArchiveEntry,CancellationToken,Task> consumeArchive, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RequireOriginalComposerPart(carrier);
            lock (gate)
            {
                if (composerRestoreStarted || appearanceStarted || taskStarted || peerTableStarted || mailAssetStarted ||
                    busy || closing || actualRead is not null) throw Invalid();
                composerRestoreStarted = true;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                actualComposerRestoreRead = ReadOriginalComposerPartAfterStartAsync(start.Task, carrier, consumeMain, consumeArchive, token);
                start.TrySetResult(); return actualComposerRestoreRead;
            }
        }
        private async Task ReadOriginalComposerPartAfterStartAsync(Task start, SupportedRestoreComposerCarrier carrier,
            Func<ProfileTransferQueuedArchiveEntry,CancellationToken,Task> consumeMain,
            Func<ProfileTransferDocumentArchiveEntry,CancellationToken,Task> consumeArchive, CancellationToken token)
        {
            await start.ConfigureAwait(false); var actual = session ?? throw Invalid();
            try
            {
                RequireOriginalComposerPart(carrier);
                if (actual.currentItem == carrier.MainManifestOrdinal)
                {
                    actual.BeginComposerItem();
                    await actual.ReadComposerAsync(actual.currentItem, carrier.MainFactOrdinal, token, async (model, ct) =>
                    {
                        RequireOriginalComposerPart(carrier);
                        if (!ReferenceEquals(actual.composerModel, model) || actual.composerProjection is null) throw Invalid();
                        await consumeMain(model,ct).ConfigureAwait(false);
                        RequireOriginalComposerPart(carrier);
                    }).ConfigureAwait(false);
                }
                else
                {
                    actual.documentProjectionClose = null;
                    await actual.ReadDocumentAsync(actual.currentItem, token, async (model, ct) =>
                    {
                        RequireOriginalComposerPart(carrier);
                        var fact = actual.documentFacts![carrier.ArchiveFactOrdinal]!;
                        if (!ReferenceEquals(actual.documentModel, model) || actual.documentProjection is null ||
                            model.SourceSlot.DefinitionOrdinal != fact.DefinitionOrdinal || model.SourceSlot.Role != fact.Role ||
                            model.SourceSlot.SourceOccurrence != fact.SourceOccurrence || model.SourceSchemaVersion != fact.SourceSchema ||
                            model.SourceForm != fact.SourceForm || model.SourceEncoding != fact.Encoding ||
                            model.SourceFileLength != fact.SourceFileLength || model.ObservedRepairHeldSlot is not null) throw Invalid();
                        await consumeArchive(model,ct).ConfigureAwait(false);
                        RequireOriginalComposerPart(carrier);
                    }, admitOriginalSourceModel: true).ConfigureAwait(false);
                }
                RequireOriginalComposerPart(carrier);
            }
            catch (Exception error)
            {
                actual.ConsumptionBody(error);
                if (actual.FirstBodyFailure is { } first) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                throw;
            }
        }
    }
}
