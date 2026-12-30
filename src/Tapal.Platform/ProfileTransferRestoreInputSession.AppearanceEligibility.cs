using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Platform;

internal sealed partial class ProfileTransferRestoreInputSession
{
    private const long AppearanceEligibilityInitialOwnedBytes = 32768;
    private int appearanceItem = -1, appearanceFact = -1;
    private long appearanceSourcePeak;
    private bool appearanceAmbiguous;
    private int appearanceCandidates, appearanceCandidateFact = -1, appearanceCandidateItem = -1;
    private async Task CountOriginalAppearanceCandidatesAsync(CancellationToken token)
    {
        // The original observation reader has completed. These retained facts
        // and groups are authenticated original declarations, independent of
        // any future document decoder/header/schema/size support.
        for (var index = 0; index < documentFactsCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var fact = documentFacts![index]!;
            if (fact is not { DefinitionOrdinal: 3, Role: ProfileTransferDocumentRole.Current,
                    SourceOccurrence: 0, Presence: ProfileTransferDocumentPresence.Present }) continue;
            if (fact.PayloadGroup == 0) { appearanceAmbiguous = true; continue; }
            var group = await ReadGroupAsync(fact.PayloadGroup).ConfigureAwait(false);
            var item = ManifestIndex(group.ManifestItemId); var selected = manifest.Items[item];
            if (families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document || group.SourceId != fact.SourceId ||
                group.GroupKind != ProfileTransferCaptureGroupKind.DocumentPayload || group.SourceRole != fact.Role ||
                group.ManifestKind != selected.Kind || group.PayloadSchema != selected.PayloadSchemaVersion ||
                group.Selector != ProfileTransferCaptureSelector.WholeItem || group.FirstLogicalOrdinal != 0 || group.LogicalCount != 1 ||
                fact.PortableLogicalLength != selected.PlaintextLength || fact.PortableLogicalSha256 != selected.PlaintextSha256)
                throw Invalid();
            appearanceCandidates = checked(appearanceCandidates + 1);
            if (appearanceCandidates == 1) { appearanceCandidateFact = index; appearanceCandidateItem = item; }
            else appearanceAmbiguous = true;
        }
    }
    private void NoteOriginalAppearanceEligibility(ProfileTransferDocumentArchiveEntry entry,
        int item, int fact, long wire, long model)
    {
        // Strict projection may only refine the already counted original
        // singular fact/item; decoder success cannot erase an unsupported peer.
        if (appearanceAmbiguous || appearanceCandidates != 1 ||
            fact != appearanceCandidateFact || item != appearanceCandidateItem ||
            !AppearanceRestoreProjection.TryProject(entry, out _)) return;
        appearanceItem = item; appearanceFact = fact;
        appearanceSourcePeak = checked(wire + model + AppearanceRestoreProjection.SourceProjectionBytes);
    }
    private bool LocalAppearanceEligible(int item) => !appearanceAmbiguous && item == appearanceItem &&
        appearanceFact >= 0 && documentFactsSeen![appearanceFact] && documentFacts![appearanceFact] is
            { DefinitionOrdinal: 3, Role: ProfileTransferDocumentRole.Current, SourceOccurrence: 0,
                Presence: ProfileTransferDocumentPresence.Present, SourceSchema: 3, RepairHeld: null };
    private SupportedRestoreAppearanceCarrier? CreateAppearanceRestoreCarrier(int item)
    {
        if (!LocalAppearanceEligible(item)) return null;
        var fact = documentFacts![appearanceFact]!; var source = manifest.Items[item];
        return new(item, fact.SourceId, appearanceFact, source.ItemId, source.PlaintextSha256,
            appearanceSourcePeak, AppearanceRestoreProjection.ReceiverBytes);
    }
    private SupportedRestoreAppearanceValues RequireOriginalAppearanceModel(
        SupportedRestoreAppearanceCarrier carrier, ProfileTransferDocumentArchiveEntry entry)
    {
        var fact = documentFacts![carrier.FactOrdinal] ?? throw Invalid();
        if (!LocalAppearanceEligible(carrier.ManifestOrdinal) || carrier.FactOrdinal != appearanceFact ||
            fact.SourceId != carrier.SourceId || families![fact.SourceId] != (byte)ProfileTransferCaptureSourceFamily.Document ||
            fact.SourceSchema != entry.SourceSchemaVersion || fact.SourceForm != entry.SourceForm || fact.Encoding != entry.SourceEncoding ||
            fact.SourceFileLength != entry.SourceFileLength || entry.SourceSlot.DefinitionOrdinal != fact.DefinitionOrdinal ||
            entry.SourceSlot.Role != fact.Role || entry.SourceSlot.SourceOccurrence != fact.SourceOccurrence ||
            carrier.SourcePeakBytes != appearanceSourcePeak || carrier.ReceiverBytes != AppearanceRestoreProjection.ReceiverBytes ||
            !AppearanceRestoreProjection.TryProject(entry, out var projected)) throw Invalid();
        return projected!;
    }
}
