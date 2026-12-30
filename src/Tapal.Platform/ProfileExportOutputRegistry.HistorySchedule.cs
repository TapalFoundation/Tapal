using Tapal.Core.Contracts;

namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    // Error identity only; this does not supply a source or close certificate.
    internal bool IsRecordedCaptureRetirement(Exception actualError)
    { lock (gate) return ReferenceEquals(firstRetirementFailure, actualError); }
    // Closed resource data. Registration is physical output custody only; the
    // real source owner must qualify its target debts before source activation.
    internal sealed record ScopedSourceBudget(object RegisteredSourceOwner, uint SourceRole,
        long MaximumEntries, long MaximumSourceNameBytes, long MaximumCensusPayloadBytes,
        int MaximumCensusDescriptors);

    internal void ReserveConfiguredHistoricalCensus(object registeredSource, long bytes, int descriptors)
    {
        lock (gate)
        {
            if (closing || captureFrozen || envelope is not null || firstRetirementFailure is not null) throw Invalid();
            (scopedSchedule ?? throw Invalid()).ReserveConfiguredHistoricalCensus(registeredSource, bytes, descriptors);
        }
    }
    internal void BindConfiguredHistoricalCensus(object registeredSource, object actualRoot)
    { lock (gate) (scopedSchedule ?? throw Invalid()).BindConfiguredHistoricalCensus(registeredSource, actualRoot); }
    internal void RetireConfiguredHistoricalCensus(object registeredSource, object actualRoot)
    { lock (gate) (scopedSchedule ?? throw Invalid()).RetireConfiguredHistoricalCensus(registeredSource, actualRoot); }
    internal void NoteConfiguredHistoricalSource(object registeredSource, long nameBytes)
    { lock (gate) (scopedSchedule ?? throw Invalid()).NoteSourceObservation(registeredSource, nameBytes); }

    internal enum SlotKind
    {
        Payload, SqlRows, SqlSortFirst, SqlSortSecond, AssetSource, AssetReceipt,
        AssetSortFirst, AssetSortSecond, PhotoContextData, PhotoContextDirectory,
        PhotoScratchFirst, PhotoScratchSecond, PhotoMaterialData, PhotoMaterialDirectory,
        HistoryInventory, HistoryDirectory, HistoryScratchFirst, HistoryScratchSecond,
        CopiedDatabase, CopiedWal, NamespaceAnchor, EngineShm, EngineTemp,
        CaptureObservationFacts, CaptureObservationTargets, CaptureObservationAliasFirst, CaptureObservationAliasSecond
    }

    internal sealed class SlotReservation
    {
        private SlotReservation(CaptureResourceSchedule schedule, object owner, SlotKind kind,
            long maximum, int descriptors)
        { Schedule = schedule; Owner = owner; Kind = kind; Maximum = maximum; Descriptors = descriptors; }
        internal readonly CaptureResourceSchedule Schedule;
        internal readonly object Owner;
        internal readonly SlotKind Kind;
        internal readonly long Maximum;
        internal readonly int Descriptors;
        internal long HighWater, CurrentLength, BufferBytes, ReferenceDestinations;
        internal ProfileExportPrivateStage? Stage;
        internal bool FactoryAdmitted, Retired;
        internal static SlotReservation Reserve(CaptureResourceSchedule schedule, object owner,
            SlotKind kind, long maximum, int descriptors) => new(schedule, owner, kind, maximum, descriptors);
    }

    internal sealed partial class CaptureResourceSchedule
    {
        private readonly object resourceGate = new();
        private readonly ProfileExportOutputRegistry registry;
        private readonly long maximumDisk, maximumMemory;
        private readonly int maximumDescriptors;
        private readonly SlotReservation?[] slots;
        private int slotCount;
        private long references;
        private long photoFixedBytes, photoFixedReferences;
        private PhotoContextSpool? photoFixedOwner, photoOccurrenceReadOwner, photoMaterialContextReadOwner, photoDocumentPrincipalReadOwner;
        private PhotoContextSpool? photoLiveClosedImageReadOwner;
        private long photoLiveClosedImageKeyBytes, photoLiveClosedImageKeyReferences;
        private long photoMaterialComparisonBytes, photoMaterialComparisonReferences;
        private ProjectedSqlTableRead? projectedReadOwner;
        private long projectedReadBytes, projectedReadReferences;
        private bool photoFixedReserved, photoFixedRetired;
        private readonly ScopedSourceBudget[] sources;
        private readonly long[] sourceCounts, sourceNames;
        private long disk, memory, observations, observedNameBytes;
        private int descriptors;
        private object? historicalCensusSource, historicalCensusRoot;
        private long historicalCensusBytes;
        private int historicalCensusDescriptors;
        private bool historicalCensusReserved, historicalCensusRetired;
        internal readonly long MaximumPassObservations, MaximumPassNameBytes;

        private CaptureResourceSchedule(ProfileExportOutputRegistry registry,
            IReadOnlyList<ScopedSourceBudget> finiteSources, int maximumDescriptors,
            long maximumMemory, long maximumDisk, int maximumCaptureItems)
        {
            this.registry = registry; this.maximumDescriptors = maximumDescriptors;
            this.maximumMemory = maximumMemory; this.maximumDisk = maximumDisk;
            // .NET 10 prime-rounded capacity is bounded by 2*N+1 through
            // MaximumItems. HashSet randomization can overlap two bucket/entry
            // vectors; the payload dictionary is pre-sized and cannot grow.
            var collectionCapacity = checked(2L * maximumCaptureItems + 1);
            // Capture entries and the actual close producer snapshot coexist.
            var backingReferences = checked(2L * maximumCaptureItems + 4L * collectionCapacity + 32);
            var stageReferences = checked(64L * maximumCaptureItems);
            // Per stage: scalar fields, the retained 64-character item ID,
            // thirteen aligned controls (including callbacks), and reference
            // destinations. Lazy chunk/hash/EOF buffers are charged separately.
            var stageScalars = checked((32L * sizeof(long) + 2L * 64 +
                13L * 4 * IntPtr.Size) * maximumCaptureItems);
            var backingScalars = checked(36L * collectionCapacity + 16L * 4 * IntPtr.Size);
            var initialReferences = checked((long)maximumDescriptors + finiteSources.Count +
                backingReferences + stageReferences);
            var initialBytes = checked(initialReferences * IntPtr.Size + 16L * finiteSources.Count +
                backingScalars + stageScalars);
            if (initialBytes > maximumMemory) throw Invalid();
            references = initialReferences; memory = initialBytes;
            slots = new SlotReservation?[maximumDescriptors];
            sources = new ScopedSourceBudget[finiteSources.Count];
            sourceCounts = new long[finiteSources.Count]; sourceNames = new long[finiteSources.Count];
            long entries = 0, names = 0;
            for (var index = 0; index < sources.Length; index++)
            {
                var source = finiteSources[index] ?? throw Invalid();
                if (source.RegisteredSourceOwner is null || source.SourceRole is < 1 or > 5 ||
                    source.MaximumEntries < 0 || source.MaximumSourceNameBytes < 0 ||
                    source.MaximumCensusPayloadBytes < 0 || source.MaximumCensusDescriptors < 0)
                    throw Invalid();
                for (var prior = 0; prior < index; prior++)
                    if (ReferenceEquals(sources[prior].RegisteredSourceOwner, source.RegisteredSourceOwner)) throw Invalid();
                sources[index] = source with { };
                entries = checked(entries + checked(3 * source.MaximumEntries));
                names = checked(names + checked(3 * source.MaximumSourceNameBytes));
            }
            MaximumPassObservations = entries; MaximumPassNameBytes = names;
        }
        internal static CaptureResourceSchedule Reserve(ProfileExportOutputRegistry registry,
            IReadOnlyList<ScopedSourceBudget> finiteSources, int maximumDescriptors,
            long maximumMemory, long maximumDisk, int maximumCaptureItems)
        {
            ArgumentNullException.ThrowIfNull(finiteSources);
            if (maximumDescriptors < 2 || maximumMemory <= 0 || maximumDisk < 0 ||
                maximumDisk > checked(2 * ProfileTransferEnvelopeLimits.MaximumBundleBytes) ||
                maximumCaptureItems < 1 || maximumCaptureItems > ProfileTransferEnvelopeLimits.MaximumItems) throw Invalid();
            return new(registry, finiteSources, maximumDescriptors, maximumMemory, maximumDisk, maximumCaptureItems);
        }
        internal void ReserveConfiguredHistoricalCensus(object registeredSource, long bytes, int count)
        {
            ArgumentNullException.ThrowIfNull(registeredSource);
            lock (resourceGate)
            {
                var source = sources.SingleOrDefault(value => ReferenceEquals(value.RegisteredSourceOwner, registeredSource));
                if (source is null || source.SourceRole != 1 || historicalCensusReserved ||
                    bytes != source.MaximumCensusPayloadBytes || count != source.MaximumCensusDescriptors ||
                    bytes < 0 || count <= 0 || checked(memory + bytes) > maximumMemory ||
                    checked(descriptors + count) > maximumDescriptors) throw Invalid();
                historicalCensusReserved = true; historicalCensusSource = registeredSource;
                historicalCensusBytes = bytes; historicalCensusDescriptors = count;
                memory += bytes; descriptors += count;
            }
        }
        internal void BindConfiguredHistoricalCensus(object registeredSource, object actualRoot)
        {
            ArgumentNullException.ThrowIfNull(actualRoot);
            lock (resourceGate)
            {
                if (!historicalCensusReserved || historicalCensusRetired || historicalCensusRoot is not null ||
                    !ReferenceEquals(historicalCensusSource, registeredSource)) throw Invalid();
                historicalCensusRoot = actualRoot;
            }
        }
        internal void RetireConfiguredHistoricalCensus(object registeredSource, object actualRoot)
        {
            // Called only by the original Root collector after awaiting its
            // actual cached Census close and every retained dependent child.
            lock (resourceGate)
            {
                if (!historicalCensusReserved || historicalCensusRetired ||
                    !ReferenceEquals(historicalCensusSource, registeredSource) ||
                    !ReferenceEquals(historicalCensusRoot, actualRoot)) throw Invalid();
                memory -= historicalCensusBytes; descriptors -= historicalCensusDescriptors;
                historicalCensusRetired = true;
            }
        }
        internal SlotReservation RegisterSlot(object exactOwner, SlotKind kind, long individualMaximum,
            int descriptorCount)
        {
            ArgumentNullException.ThrowIfNull(exactOwner);
            if (!Enum.IsDefined(kind) || individualMaximum < 0 ||
                individualMaximum > ProfileTransferEnvelopeLimits.MaximumPayloadBytes || descriptorCount != 1) throw Invalid();
            lock (resourceGate)
            {
                if (slotCount >= maximumDescriptors || checked(descriptors + descriptorCount) > maximumDescriptors) throw Invalid();
                foreach (var registered in slots)
                    if (registered is not null && ReferenceEquals(registered.Owner, exactOwner) && registered.Kind == kind) throw Invalid();
                var slot = SlotReservation.Reserve(this, exactOwner, kind, individualMaximum, descriptorCount);
                slots[slotCount++] = slot; descriptors += descriptorCount;
                return slot;
            }
        }
        private void RequireSlot(SlotReservation actual)
        {
            if (!ReferenceEquals(actual.Schedule, this) || actual.Retired || Array.IndexOf(slots, actual, 0, slotCount) < 0) throw Invalid();
        }
        internal void BindStage(SlotReservation actual, ProfileExportPrivateStage exactStage)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (actual.Stage is not null || actual.FactoryAdmitted) throw Invalid();
                actual.Stage = exactStage;
            }
        }
        internal void ReserveSlotGrowth(SlotReservation actual, long requestedEnd)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (requestedEnd < 0 || requestedEnd > actual.Maximum) throw Invalid();
                var high = Math.Max(actual.HighWater, requestedEnd);
                var next = checked(disk + high - actual.HighWater);
                if (next > maximumDisk) throw Invalid();
                disk = next; actual.HighWater = high; actual.CurrentLength = Math.Max(actual.CurrentLength, requestedEnd);
            }
        }
        internal void RequireMemoryDestination(SlotReservation actual, long bytes, int referenceDestinations)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (bytes < 0 || referenceDestinations < 0) throw Invalid();
                var high = Math.Max(actual.BufferBytes, bytes);
                var highReferences = Math.Max(actual.ReferenceDestinations, referenceDestinations);
                var nextReferences = checked(references + highReferences - actual.ReferenceDestinations);
                var next = checked(memory + high - actual.BufferBytes +
                    IntPtr.Size * (highReferences - actual.ReferenceDestinations));
                if (next > maximumMemory || nextReferences > maximumMemory / IntPtr.Size) throw Invalid();
                memory = next; references = nextReferences; actual.BufferBytes = high;
                actual.ReferenceDestinations = highReferences;
            }
        }
        internal void RequireDescriptorFactory(SlotReservation actual, ProfileExportPrivateStage exactStage)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (!ReferenceEquals(actual.Stage, exactStage)) throw Invalid();
                actual.FactoryAdmitted = true; // Held before the one attempted file factory.
            }
        }
        internal void NoteActualScratchReset(SlotReservation actual, ProfileExportPrivateStage exactStage)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (!ReferenceEquals(actual.Stage, exactStage) || !actual.FactoryAdmitted ||
                    actual.Kind is not (SlotKind.SqlSortFirst or SlotKind.SqlSortSecond or SlotKind.AssetSortFirst or
                        SlotKind.AssetSortSecond or SlotKind.AssetReceipt or SlotKind.PhotoScratchFirst or SlotKind.PhotoScratchSecond or
                        SlotKind.HistoryScratchFirst or SlotKind.HistoryScratchSecond)) throw Invalid();
                actual.CurrentLength = 0; // High-water disk arena remains held.
            }
        }
        internal void NoteActualSlotPhysicalClose(SlotReservation actual, ProfileExportPrivateStage exactStage)
        {
            exactStage.RequireConfirmedPhysicalRetirement();
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (!ReferenceEquals(actual.Stage, exactStage)) throw Invalid();
                disk -= actual.HighWater; memory -= checked(actual.BufferBytes + actual.ReferenceDestinations * IntPtr.Size);
                references -= actual.ReferenceDestinations; descriptors -= actual.Descriptors;
                actual.Retired = true; actual.Stage = null; RemoveSlot(actual);
            }
        }
        internal void ReleaseUnactivatedSlot(SlotReservation actual)
        {
            lock (resourceGate)
            {
                RequireSlot(actual);
                if (actual.FactoryAdmitted || actual.Stage is not null || actual.BufferBytes != 0 || actual.HighWater != 0) throw Invalid();
                descriptors -= actual.Descriptors; actual.Retired = true; RemoveSlot(actual);
            }
        }
        private void RemoveSlot(SlotReservation exact)
        {
            var index = Array.IndexOf(slots, exact, 0, slotCount);
            if (index < 0) throw Invalid();
            slotCount--; slots[index] = slots[slotCount]; slots[slotCount] = null;
        }
        // Persistent owner credit is deliberately retained with this real
        // StageEntry for the Registry/read-owner lifetime. A decoded-row peak
        // return or a payload FD close does not return these surviving actors.
        internal void ReserveProjectedSqlReadOwner(StageEntry actual, long bytes, int destinations)
        {
            registry.RequireStage(actual);
            if (bytes < 0 || destinations < 0) throw Invalid();
            lock (resourceGate)
            {
                if (actual.ProjectedOwnerAdmitted) throw Invalid();
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations;
                actual.ProjectedOwnerAdmitted = true;
            }
        }
        // No new descriptor or disk credit is needed: the exact payload's
        // original FD and native chunk remain registered through this borrower.
        // The one-record peak can be reused only after the actual prior reader
        // has settled all callbacks and severed its owned model/buffer aliases.
        internal void ReserveProjectedSqlReadMemory(ProjectedSqlTableRead actual, long bytes, int destinations)
        {
            actual.RequireExactRegistry(registry);
            if (bytes < 0 || destinations < 0) throw Invalid();
            lock (resourceGate)
            {
                if (projectedReadOwner is not null) throw Invalid();
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations;
                projectedReadOwner = actual; projectedReadBytes = credit; projectedReadReferences = destinations;
            }
        }
        internal void RetireProjectedSqlReadMemory(ProjectedSqlTableRead actual)
        {
            actual.RequireExactRegistry(registry); actual.RequireMemoryDestinationsRetired();
            lock (resourceGate)
            {
                if (!ReferenceEquals(projectedReadOwner, actual)) throw Invalid();
                memory -= projectedReadBytes; references -= projectedReadReferences;
                projectedReadOwner = null; projectedReadBytes = 0; projectedReadReferences = 0;
            }
        }
        internal void ReserveCopiedDocumentOwnership(long bytes, int destinations)
        {
            if (bytes < 0 || destinations < 0) throw Invalid();
            lock (resourceGate)
            {
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations;
                // Copied document arena credit stays conservative through the
                // actual Registry lifetime, including old/replacement vectors.
            }
        }
        // A single actual table's finite scalar index is held independently of
        // the reusable decoded-row peak. Credit stays conservative for this real
        // owner/Registry lifetime; no completed row task returns an owned array.
        internal void ReserveProjectedSqlRowIndex(ProjectedSqlTableRead actual, long rows)
        {
            actual.RequireExactRegistry(registry);
            if (rows < 0 || rows > ProfileLogicalSqlLimits.MaximumRows || rows > Array.MaxLength) throw Invalid();
            lock (resourceGate)
            {
                const int destinations = 256;
                var credit = checked(48L * rows + 16384 + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations;
            }
        }
        // One bounded serial occurrence lookup owner per genuine Spool. Its
        // surviving scalar/frame/promise/delegate destinations stay charged
        // for this owner/Registry lifetime, including overlap with material IO.
        internal void ReservePhotoOccurrenceReadOwner(PhotoContextSpool actual)
        {
            registry.RequirePhotoContextSpool(actual);
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoFixedOwner, actual) || photoFixedRetired) throw Invalid();
                if (photoOccurrenceReadOwner is not null)
                { if (!ReferenceEquals(photoOccurrenceReadOwner, actual)) throw Invalid(); return; }
                const long bytes = 16384;
                const int destinations = 256;
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations; photoOccurrenceReadOwner = actual;
            }
        }
        internal void RequirePhotoOccurrenceReadOwner(PhotoContextSpool actual)
        {
            lock (resourceGate)
                if (!ReferenceEquals(photoOccurrenceReadOwner, actual) || photoFixedRetired) throw Invalid();
        }
        // Separate from the occurrence-query actor: both may overlap during
        // one genuine material callback. Fixed scalar/reference control credit
        // remains held for the Spool/Registry lifetime, including uncertain B.
        // Actual copied-fact bytes retain their independent Slot0 admission.
        internal void ReservePhotoMaterialContextReadOwner(PhotoContextSpool actual)
        {
            registry.RequirePhotoContextSpool(actual);
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoFixedOwner, actual) || photoFixedRetired) throw Invalid();
                if (photoMaterialContextReadOwner is not null)
                { if (!ReferenceEquals(photoMaterialContextReadOwner, actual)) throw Invalid(); return; }
                const long bytes = 16384;
                const int destinations = 256;
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations; photoMaterialContextReadOwner = actual;
            }
        }
        internal void RequirePhotoMaterialContextReadOwner(PhotoContextSpool actual)
        {
            lock (resourceGate)
                if (!ReferenceEquals(photoMaterialContextReadOwner, actual) || photoFixedRetired) throw Invalid();
        }
        internal void ReservePhotoMaterialComparisonDestinations(PhotoContextSpool actual, long bytes, int destinations)
        {
            if (bytes < 0 || destinations < 0) throw Invalid();
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoMaterialContextReadOwner, actual) || photoFixedRetired) throw Invalid();
                var highBytes = Math.Max(photoMaterialComparisonBytes, bytes);
                var highReferences = Math.Max(photoMaterialComparisonReferences, destinations);
                var nextReferences = checked(references + highReferences - photoMaterialComparisonReferences);
                var nextMemory = checked(memory + highBytes - photoMaterialComparisonBytes +
                    (highReferences - photoMaterialComparisonReferences) * IntPtr.Size);
                if (nextMemory > maximumMemory || nextReferences > maximumMemory / IntPtr.Size) throw Invalid();
                memory = nextMemory; references = nextReferences;
                photoMaterialComparisonBytes = highBytes; photoMaterialComparisonReferences = highReferences;
                // Distinct high-water credit stays held for this owner lifetime.
                // It cannot stand in for still-held material or copied-fact bytes.
            }
        }
        // One serial document parent/principal query actor. No new payload
        // buffer is created; parent/child loans use the existing copied-fact
        // destination sequentially. This control credit is independent of
        // reader/numeric/comparison pools and remains held for this owner life.
        internal void ReservePhotoDocumentPrincipalReadOwner(PhotoContextSpool actual)
        {
            registry.RequirePhotoContextSpool(actual);
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoFixedOwner, actual) || photoFixedRetired) throw Invalid();
                if (photoDocumentPrincipalReadOwner is not null)
                { if (!ReferenceEquals(photoDocumentPrincipalReadOwner, actual)) throw Invalid(); return; }
                const long bytes = 16384;
                const int destinations = 256;
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations; photoDocumentPrincipalReadOwner = actual;
            }
        }
        internal void RequirePhotoDocumentPrincipalReadOwner(PhotoContextSpool actual)
        {
            lock (resourceGate)
                if (!ReferenceEquals(photoDocumentPrincipalReadOwner, actual) || photoFixedRetired) throw Invalid();
        }
        // Distinct persistent checkpoint and serial live-image query controls.
        // Their logical scalar/reference credits include actual Stage read and
        // comparator actors, survive the completed checkpoint, and cannot stand
        // in for material-reader, numeric, principal or comparison destinations.
        internal void ReservePhotoLiveClosedImageReadOwner(PhotoContextSpool actual)
        {
            registry.RequirePhotoContextSpool(actual);
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoFixedOwner, actual) || photoFixedRetired) throw Invalid();
                if (photoLiveClosedImageReadOwner is not null)
                { if (!ReferenceEquals(photoLiveClosedImageReadOwner, actual)) throw Invalid(); return; }
                const long bytes = 32768;
                const int destinations = 512;
                var credit = checked(bytes + (long)destinations * IntPtr.Size);
                if (checked(memory + credit) > maximumMemory ||
                    checked(references + destinations) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += credit; references += destinations; photoLiveClosedImageReadOwner = actual;
            }
        }
        internal void RequirePhotoLiveClosedImageReadOwner(PhotoContextSpool actual)
        {
            lock (resourceGate)
                if (!ReferenceEquals(photoLiveClosedImageReadOwner, actual) || photoFixedRetired) throw Invalid();
        }
        internal void ReservePhotoLiveClosedImageLookupDestinations(PhotoContextSpool actual, long bytes, int destinations)
        {
            if (bytes < 0 || destinations < 0) throw Invalid();
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoLiveClosedImageReadOwner, actual) || photoFixedRetired) throw Invalid();
                var highBytes = Math.Max(photoLiveClosedImageKeyBytes, bytes);
                var highReferences = Math.Max(photoLiveClosedImageKeyReferences, destinations);
                var nextReferences = checked(references + highReferences - photoLiveClosedImageKeyReferences);
                var nextMemory = checked(memory + highBytes - photoLiveClosedImageKeyBytes +
                    (highReferences - photoLiveClosedImageKeyReferences) * IntPtr.Size);
                if (nextMemory > maximumMemory || nextReferences > maximumMemory / IntPtr.Size) throw Invalid();
                memory = nextMemory; references = nextReferences;
                photoLiveClosedImageKeyBytes = highBytes; photoLiveClosedImageKeyReferences = highReferences;
                // The exact serial copied key is zeroed after its true command
                // settles. This conservative high-water remains owner-held.
            }
        }
        internal void ReservePhotoFixedArrays(int maximumIngresses)
        {
            lock (resourceGate)
            {
                if (photoFixedReserved || maximumIngresses < 1) throw Invalid();
                var count = checked(18L + maximumIngresses);
                var bytes = checked(16 + count * IntPtr.Size);
                if (checked(memory + bytes) > maximumMemory || checked(references + count) > maximumMemory / IntPtr.Size) throw Invalid();
                memory += bytes; references += count;
                photoFixedReferences = count; photoFixedBytes = bytes; photoFixedReserved = true;
            }
        }
        internal void BindPhotoFixedOwner(PhotoContextSpool actual)
        {
            lock (resourceGate)
            { if (!photoFixedReserved || photoFixedOwner is not null) throw Invalid(); photoFixedOwner = actual; }
        }
        internal void NotePhotoFixedArraysRetired(PhotoContextSpool actual)
        {
            actual.RequireFixedArraysRetired();
            lock (resourceGate)
            {
                if (!ReferenceEquals(photoFixedOwner, actual) || photoFixedRetired) throw Invalid();
                memory -= photoFixedBytes; references -= photoFixedReferences;
                photoFixedRetired = true;
            }
        }
        internal async Task CloseUnactivatedSlotsAsync()
        {
            int start; lock (resourceGate) start = slotCount - 1;
            Exception? first = null;
            // Descending swap removal needs no extra cleanup snapshot array.
            for (var index = start; index >= 0; index--)
            {
                SlotReservation? slot; lock (resourceGate) slot = index < slotCount ? slots[index] : null;
                if (slot is null || slot.FactoryAdmitted) continue;
                try
                {
                    if (slot.Stage is { } stage)
                    { await stage.DisposeAsync().ConfigureAwait(false); NoteActualSlotPhysicalClose(slot, stage); }
                    else ReleaseUnactivatedSlot(slot);
                }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal void NoteSourceObservation(object exactSource, long nameBytes)
        {
            lock (resourceGate)
            {
                var found = -1;
                for (var index = 0; index < sources.Length; index++)
                    if (ReferenceEquals(sources[index].RegisteredSourceOwner, exactSource)) { found = index; break; }
                if (found < 0 || nameBytes < 0) throw Invalid();
                var sourceCount = checked(sourceCounts[found] + 1); var sourceNameBytes = checked(sourceNames[found] + nameBytes);
                if (sourceCount > checked(3 * sources[found].MaximumEntries) ||
                    sourceNameBytes > checked(3 * sources[found].MaximumSourceNameBytes)) throw Invalid();
                var nextCount = checked(observations + 1); var nextNames = checked(observedNameBytes + nameBytes);
                if (nextCount > MaximumPassObservations || nextNames > MaximumPassNameBytes) throw Invalid();
                observations = nextCount; observedNameBytes = nextNames;
                sourceCounts[found] = sourceCount; sourceNames[found] = sourceNameBytes;
            }
        }
        internal void RequireOnlyPayloadSlots()
        {
            lock (resourceGate)
            {
                if (historicalCensusReserved && !historicalCensusRetired) throw Invalid();
                foreach (var slot in slots) if (slot is not null && slot.Kind != SlotKind.Payload) throw Invalid();
            }
        }
        internal void RequireExactRegistry(ProfileExportOutputRegistry exact)
        { if (!ReferenceEquals(registry, exact)) throw Invalid(); }
    }
}
