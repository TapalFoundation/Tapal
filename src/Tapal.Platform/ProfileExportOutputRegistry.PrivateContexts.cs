using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    private CaptureResourceSchedule? scopedSchedule;
    private PhotoContextSpool? photoContextSpool;
    private ProfileExportReferenceSpool? historicalReferenceSpool;
    private readonly Dictionary<ProfileExportReferenceSpool, SlotReservation[]> scopedReferenceSlots = new();
    private readonly Dictionary<StageEntry, SlotReservation> scopedPayloadSlots = new();

    // This memory-only overload retains individual old ceilings and enables
    // observed slot high-water accounting. It does not activate any source.
    internal static ProfileExportOutputRegistry ReserveScopedCapture(int maximumItems,
        int maximumOpenFileDescriptors, long maximumStagedPlaintextBytes, long maximumWorkingDiskBytes,
        long maximumManagedPayloadBytes, ReferenceSpoolBudget referenceBudget,
        ProfileExportAssetLedger.AssetLedgerBudget assetBudget, IReadOnlyList<ScopedSourceBudget> finiteSources,
        Action<Exception> recordBodyFailure, Action<Exception> recordPhysicalRetirementFailure)
    {
        ArgumentNullException.ThrowIfNull(referenceBudget); ArgumentNullException.ThrowIfNull(assetBudget);
        assetBudget.Validate();
        if (referenceBudget.MaximumRowTapeBytes < 0 ||
            referenceBudget.MaximumRowTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
            referenceBudget.MaximumIndexTapeBytes < 0 ||
            referenceBudget.MaximumIndexTapeBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes) throw Invalid();
        ValidateCaptureReservation(maximumItems, maximumOpenFileDescriptors,
            maximumStagedPlaintextBytes, maximumWorkingDiskBytes, recordBodyFailure, recordPhysicalRetirementFailure);
        ArgumentNullException.ThrowIfNull(finiteSources);
        var actual = new ProfileExportOutputRegistry(maximumItems, maximumStagedPlaintextBytes,
            maximumWorkingDiskBytes, recordBodyFailure, recordPhysicalRetirementFailure,
            finiteSources, maximumOpenFileDescriptors, maximumManagedPayloadBytes);
        actual.referenceSpoolBudget = referenceBudget with { };
        actual.assetLedgerBudget = assetBudget with { };
        actual.sharedCaptureCredits = true;
        return actual;
    }

    internal PhotoContextSpool ReservePhotoContextSpool(object exactPhotoOutputOwner,
        string fullArchiveOperationNamespace, PhotoContextSpool.Budget finiteBudget)
    {
        RequireNotCurrentProducer(); ArgumentNullException.ThrowIfNull(exactPhotoOutputOwner);
        lock (gate)
        {
            if (scopedSchedule is not { } schedule || photoContextSpool is not null || closing ||
                captureFrozen || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null)
                throw Invalid();
            var actual = PhotoContextSpool.Reserve(this, exactPhotoOutputOwner, fullArchiveOperationNamespace,
                schedule, finiteBudget);
            photoContextSpool = actual;
            actual.ReserveSlots();
            return actual; // Registry owns files; Data/UI retain this IAsyncDisposable externally.
        }
    }
    internal void RequirePhotoContextSpool(PhotoContextSpool exact)
    { lock (gate) if (!ReferenceEquals(photoContextSpool, exact)) throw Invalid(); }

    internal PhotoContextSpool.SqlIngress BindPhotoSqlIngress(PhotoContextSpool exactSpool,
        object exactDataCopiedOwner, long sourceNamespaceOrdinal, bool historical)
    {
        RequirePhotoContextSpool(exactSpool);
        return exactSpool.BindSqlIngress(exactDataCopiedOwner, sourceNamespaceOrdinal, historical);
    }
    internal PhotoContextSpool.AccountIngress BindPhotoAccountIngress(PhotoContextSpool exactSpool,
        object exactDocumentIngress, long sourceNamespaceOrdinal, int documentSourceOrdinal,
        PhotoContextDocumentRole documentRole, bool historical)
    {
        RequirePhotoContextSpool(exactSpool);
        return exactSpool.BindAccountIngress(exactDocumentIngress, sourceNamespaceOrdinal,
            documentSourceOrdinal, documentRole, historical);
    }

    internal void RegisterReferenceTapes(ProfileExportReferenceSpool actual,
        ProfileExportAssetLedger? ledger, long[] ceilings, ProfileExportPrivateStage[] stagesToBind)
    {
        if (scopedSchedule is not { } schedule) return;
        lock (gate)
        {
            if (closing || scopedReferenceSlots.ContainsKey(actual) || ceilings.Length != stagesToBind.Length ||
                (ledger is null ? ceilings.Length != 3 : ceilings.Length != 4)) throw Invalid();
            var slots = new SlotReservation[ceilings.Length];
            scopedReferenceSlots.Add(actual, slots); // Retain partial reservations before the next allocation.
            for (var index = 0; index < slots.Length; index++)
            {
                var kind = ledger is null
                    ? index == 0 ? SlotKind.SqlRows : index == 1 ? SlotKind.SqlSortFirst : SlotKind.SqlSortSecond
                    : index == 0 ? SlotKind.AssetSource : index == 1 ? SlotKind.AssetReceipt :
                        index == 2 ? SlotKind.AssetSortFirst : SlotKind.AssetSortSecond;
                slots[index] = schedule.RegisterSlot(actual, kind, ceilings[index], 1);
                schedule.BindStage(slots[index], stagesToBind[index]);
            }
        }
    }
    private SlotReservation? ScopedReferenceSlot(ProfileExportReferenceSpool actual, int tape)
    {
        if (scopedSchedule is null) return null;
        lock (gate)
        {
            if (!scopedReferenceSlots.TryGetValue(actual, out var slots) || (uint)tape >= (uint)slots.Length ||
                slots[tape] is not { } slot) throw Invalid();
            return slot;
        }
    }
    internal void RequireReferenceTapeFactory(ProfileExportReferenceSpool actual, int tape,
        ProfileExportPrivateStage exactStage)
    {
        if (ScopedReferenceSlot(actual, tape) is not { } slot) return;
        slot.Schedule.RequireMemoryDestination(slot, ProfileTransferEnvelopeLimits.PlaintextChunkBytes + 33L, 3);
        slot.Schedule.RequireDescriptorFactory(slot, exactStage);
    }
    // Same original SQL-row slot and registry high-water. The caller derives
    // the real retained page's modeled destinations before parser/map factories;
    // this issues no source, file, Prepared, effect or runtime allocation proof.
    internal void RequireReferenceModelDestination(ProfileExportReferenceSpool actual, long bytes, long references)
    {
        if (bytes < 0 || references < 0 || references > int.MaxValue - 3L ||
            ScopedReferenceSlot(actual, 0) is not { } slot) throw Invalid();
        slot.Schedule.RequireMemoryDestination(slot,
            checked(bytes + ProfileTransferEnvelopeLimits.PlaintextChunkBytes + 33L),checked((int)references + 3));
        // No refund/reset here: the original exact slot's confirmed physical
        // close remains the only release of this conservative high-water.
    }
    internal void ReserveReferenceTapeGrowth(ProfileExportReferenceSpool actual, int tape, long requestedEnd)
    {
        if (ScopedReferenceSlot(actual, tape) is { } slot) slot.Schedule.ReserveSlotGrowth(slot, requestedEnd);
    }
    internal void NoteReferenceScratchReset(ProfileExportReferenceSpool actual, int tape,
        ProfileExportPrivateStage exactStage)
    {
        if (ScopedReferenceSlot(actual, tape) is { } slot) slot.Schedule.NoteActualScratchReset(slot, exactStage);
    }
    internal void NoteReferenceTapePhysicalClose(ProfileExportReferenceSpool actual, int tape,
        ProfileExportPrivateStage exactStage)
    {
        if (scopedSchedule is null) return;
        lock (gate)
        {
            if (!scopedReferenceSlots.TryGetValue(actual, out var slots) || (uint)tape >= (uint)slots.Length) throw Invalid();
            if (slots[tape] is { } slot && !slot.Retired) slot.Schedule.NoteActualSlotPhysicalClose(slot, exactStage);
        }
    }

    // Historical SQL scratch is a new generation, never an immutable row tape
    // reset. A predecessor's own confirmed three-stage close precedes issuance.
    internal ProfileExportReferenceSpool ReserveHistoricalReferenceSpool()
    {
        RequireNotCurrentProducer();
        lock (gate)
        {
            if (scopedSchedule is null || referenceSpoolBudget is not { } budget || referenceSpool is not { } currentSql ||
                closing || captureFrozen || envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null)
                throw Invalid();
            var predecessor = historicalReferenceSpool ?? currentSql;
            predecessor.RequireConfirmedPhysicalRetirement();
            scopedReferenceSlots.Remove(predecessor);
            var actual = new ProfileExportReferenceSpool(this, budget, scopedHistoricalGeneration: true);
            historicalReferenceSpool = actual;
            return actual;
        }
    }
    internal void RequireHistoricalReferenceSpool(ProfileExportReferenceSpool exact)
    { lock (gate) if (!ReferenceEquals(historicalReferenceSpool, exact) && !exact.IsConfirmedClosedHistoricalGeneration(this)) throw Invalid(); }

    internal bool HasScopedReferenceRegistration(ProfileExportReferenceSpool exact)
    { lock (gate) return scopedSchedule is not null && scopedReferenceSlots.ContainsKey(exact); }

    private async Task CloseScopedOrphanReferencesAsync()
    {
        if (scopedSchedule is null) return;
        // All of these fully constructed memory owners were retained before
        // their slot registration; a constructor failure cannot lose a child.
        ProfileExportReferenceSpool[] held;
        lock (gate) held = scopedReferenceSlots.Keys.ToArray();
        Exception? first = null;
        foreach (var actual in held)
            try { await actual.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; RecordRetirementFailure(error); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void RegisterScopedPayload(StageEntry entry)
    {
        if (scopedSchedule is not { } schedule) return;
        var slot = schedule.RegisterSlot(entry, SlotKind.Payload, entry.Declaration.ExpectedPlaintextLength, 1);
        scopedPayloadSlots.Add(entry, slot); schedule.BindStage(slot, entry.Stage);
    }
    private void RequireScopedPayloadFactory(StageEntry entry)
    {
        if (scopedSchedule is null) return;
        if (!scopedPayloadSlots.TryGetValue(entry, out var slot)) throw Invalid();
        slot.Schedule.RequireMemoryDestination(slot, ProfileTransferEnvelopeLimits.PlaintextChunkBytes + 33L, 3);
        slot.Schedule.RequireDescriptorFactory(slot, entry.Stage);
    }
    private void ReserveScopedPayloadGrowth(StageEntry entry, long requestedEnd)
    {
        if (scopedSchedule is null) return;
        if (!scopedPayloadSlots.TryGetValue(entry, out var slot)) throw Invalid();
        slot.Schedule.ReserveSlotGrowth(slot, requestedEnd);
    }
    private void NoteScopedPayloadPhysicalClose(StageEntry entry)
    {
        if (scopedPayloadSlots.TryGetValue(entry, out var slot) && !slot.Retired)
            slot.Schedule.NoteActualSlotPhysicalClose(slot, entry.Stage);
    }
    private void RequirePrivateContextsRetiredForEnvelope()
    {
        if (scopedSchedule is null) return;
        photoContextSpool?.RequireConfirmedPhysicalRetirement();
        historicalReferenceSpool?.RequireConfirmedPhysicalRetirement();
        scopedSchedule.RequireOnlyPayloadSlots();
    }
}

// These values are private frame data, not source access. The later trusted UI
// ingress maps Current0->1, LegacyBackup1->2, PreparedTemporary2->3, ResetHeld3->4,
// ResetNew4->5 and ResetJournal5->6 explicitly; no UI assembly reference is used.
internal enum PhotoContextDocumentRole : uint
{ Current = 1, LegacyBackup = 2, PreparedTemporary = 3, ResetHeld = 4, ResetNew = 5, ResetJournal = 6 }
