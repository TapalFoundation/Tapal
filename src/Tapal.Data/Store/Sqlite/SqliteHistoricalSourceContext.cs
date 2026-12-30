// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Blob;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Internally selected same-root mode. This performs no SQL, namespace or
    // native-engine factories; the actual context consumer must close its real
    // native borrower before returning. Caller tasks/DTOs supply no authority.
    internal ProfileRecoveryRootCapture ReserveHistoricalRecoveryRootCapture(
        ProfileMutationReadLease actualRead, ProfileManagedBlobSourceRead.CensusBudget finiteBudget,
        ProfileExportOutputRegistry actualRegistry, int? finiteMaximumEpisodes = null,
        bool consumeConfiguredCensusCapacity = false)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(finiteBudget);
        ArgumentNullException.ThrowIfNull(actualRegistry);
        var participant = ProfileMutationParticipant ?? throw RecoveryHeld();
        actualRead.RequireCurrentOwnership(participant, this);
        if (options.RequiredExistingProfile is null || !options.EncryptAtRest || secretStore is null ||
            string.IsNullOrWhiteSpace(options.EncryptionKeyName)) throw RecoveryHeld();
        // Pure path construction overlap is preheld from the frozen actual
        // configured path before Path.GetDirectoryName/Combine produce strings.
        actualRegistry.ReserveHistoricalSourceOwnership(checked(4096L + 6L * options.DatabasePath.Length), 64);
        var parent = Path.GetDirectoryName(options.DatabasePath) ?? throw RecoveryHeld();
        var maximumEpisodes = finiteMaximumEpisodes ?? checked((int)finiteBudget.MaximumEntries);
        if (consumeConfiguredCensusCapacity && (finiteMaximumEpisodes is null || maximumEpisodes is < 0 or > 126))
            throw RecoveryHeld();
        if (maximumEpisodes < 0 || maximumEpisodes > Array.MaxLength) throw RecoveryHeld();
        // Whole actual source graph + bounded episode roster before any factory.
        actualRegistry.ReserveHistoricalSourceOwnership(32768, checked(512 + maximumEpisodes));
        if (consumeConfiguredCensusCapacity)
            actualRegistry.ReserveConfiguredHistoricalCensus(this, finiteBudget.MaximumWorkingBytes, finiteBudget.MaximumOpenFileDescriptors);
        var actual = new ProfileRecoveryRootCapture(this, participant, actualRead, Path.Combine(parent, "recovery"));
        try
        {
            if (consumeConfiguredCensusCapacity)
            {
                actualRegistry.BindConfiguredHistoricalCensus(this, actual);
                actual.PrepareHistorical(actualRegistry, maximumEpisodes, finiteBudget, configuredCensus: true);
                actualRead.RetainPhysicalOwner(actual);
            }
            else
            {
                actualRead.RetainPhysicalOwner(actual);
                actual.PrepareHistorical(actualRegistry, maximumEpisodes, finiteBudget);
            }
            actual.Prepare(finiteBudget); return actual;
        }
        catch (Exception failure)
        {
            actualRead.RecordBodyFailure(failure); actual.FinishPreparation(); actual.StartClose(); throw;
        }
    }

    public sealed partial class ProfileRecoveryRootCapture
    {
        private HistoricalCollector? historical;
        internal void BindConfiguredCaptureObservationConsumers(
            Func<int, CancellationToken, Task> roster,
            Func<int, string, CancellationToken, Task> episode,
            Func<string, int, ProfileLogicalSqlTextEncoding, CancellationToken, Task> start,
            Func<string, ushort, ProfileExportOutputRegistry.StageProducer, CancellationToken, Task> payload,
            Func<string, ProfileLogicalSqlTableObservation, ushort, bool, ProfileExportOutputRegistry.StageProducer?, CancellationToken, Task> table,
            Func<string, ProfileLogicalSqlSection, CancellationToken, Task> source,
            Func<string, ProfileCaptureSqlRelationObservation, CancellationToken, Task> relation,
            Func<ProfileExportOutputRegistry.AssetPackProducer, CancellationToken, Task> pack,
            Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task> record)
        {
            read.RequireCurrentOwnership(participant, store);
            var actual = historical ?? throw RecoveryHeld();
            lock (gate)
            {
                if (!actual.ConfiguredCensus || outerRunner is not null || sealedBody || actual.configuredRoster is not null)
                    throw RecoveryHeld();
                actual.configuredRoster = roster ?? throw RecoveryHeld();
                actual.configuredEpisode = episode ?? throw RecoveryHeld();
                actual.configuredStart = start ?? throw RecoveryHeld();
                actual.configuredPayload = payload ?? throw RecoveryHeld();
                actual.configuredTable = table ?? throw RecoveryHeld();
                actual.configuredSource = source ?? throw RecoveryHeld();
                actual.configuredRelation = relation ?? throw RecoveryHeld();
                actual.configuredPack = pack ?? throw RecoveryHeld();
                actual.configuredRecord = record ?? throw RecoveryHeld();
            }
        }
        private void RequireActualHistoricalProducer(HistoricalCollector exact)
        {
            read.RequireCurrentOwnership(participant, store);
            if (!ReferenceEquals(historical, exact) || store.options.RequiredExistingProfile is null ||
                !store.options.EncryptAtRest || store.secretStore is null) throw RecoveryHeld();
            var found = false;
            for (var frame = current.Value; frame is not null; frame = frame.Previous)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) { found = true; break; }
            if (!found) throw RecoveryHeld();
        }
        internal void PrepareHistorical(ProfileExportOutputRegistry actualRegistry, int maximumEpisodes, ProfileManagedBlobSourceRead.CensusBudget finiteBudget, bool configuredCensus = false)
        {
            if (historical is not null || census is not null || outerRunner is not null) throw RecoveryHeld();
            historical = new(this, actualRegistry, maximumEpisodes, finiteBudget) { ConfiguredCensus = configuredCensus };
        }
        private Task<ProfileManagedBlobSourceRead.CensusObservation> RunHistoricalAsync(
            Func<HistoricalSourceContext, CancellationToken, Task> actualContextConsumer, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualContextConsumer);
            var actual = historical ?? throw RecoveryHeld();
            actual.BindConsumer(actualContextConsumer);
            return RunAsync(actual.CaptureLeafAsync, token); // Exactly the existing once-only root/Census producer.
        }

        // SQL uses the installed original feed. Material callbacks are supplied
        // only with the exact original ledger/phase, and receive fresh live tuples
        // after that ledger's actual reference seal and both SQL scratch closes.
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunCanonicalHistoricalPortableSqlWithMaterialTraversalAsync(
            HistoricalSqlReadBudget budget,
            Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
            Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
            Func<string, RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> completedConsumer,
            ProfileExportAssetLedger actualLedger, ProfileExportAssetLedger.GlobalCapturePhase actualPhase,
            Func<string, ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                ProfileExportAssetLedger.LedgerReader, CancellationToken, Task> actualMaterialConsumer, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(actualLedger); ArgumentNullException.ThrowIfNull(actualPhase);
            ArgumentNullException.ThrowIfNull(actualMaterialConsumer);
            read.RequireCurrentOwnership(participant, store);
            var actual = historical ?? throw RecoveryHeld();
            actual.BindMaterial(actualLedger, actualPhase, actualMaterialConsumer);
            return RunCanonicalHistoricalPortableSqlAsync(budget, selectPlans, tableConsumer, completedConsumer, token);
        }

        // One real Root5 pack, classifier and phase3 source route. The optional
        // observer runs after the owned driver and supplies no source authority.
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunCanonicalHistoricalPortableSqlWithOwnedBlobMaterialAsync(
            HistoricalSqlReadBudget budget,
            Func<string, int, IReadOnlyList<string>, IReadOnlyList<ProfilePortableMailTablePlan>> selectPlans,
            Func<string, ProfileTransferSqlTableObservation, ProfileExportPrivateStage.StageFact, CancellationToken, Task> tableConsumer,
            Func<string, RuleOriginalSourceSqlSnapshot, ProfileLogicalSqlSection, CancellationToken, Task> completedConsumer,
            ProfileExportAssetLedger actualLedger, ProfileExportAssetLedger.GlobalCapturePhase actualPhase,
            ProfileExportOutputRegistry.CaptureStageDeclaration packDeclaration,string archiveNamespace,
            Func<string, ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                ProfileExportAssetLedger.LedgerReader, CancellationToken, Task>? materialObserver,CancellationToken token)
        {
            read.RequireCurrentOwnership(participant,store);
            var actual=historical??throw RecoveryHeld();
            actual.BindOwnedMaterial(actualLedger,actualPhase,packDeclaration,archiveNamespace,materialObserver);
            return RunCanonicalHistoricalPortableSqlAsync(budget,selectPlans,tableConsumer,completedConsumer,token);
        }
        internal void RequireHistoricalMaterialDriver(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact) =>
            (historical??throw RecoveryHeld()).RequireOwnedMaterialDriver(exact);
        internal void ObserveHistoricalMaterialBody(Exception error)
        { try { ObserveBody(error); } catch(Exception) { /* The actual first body error precedes reporting. */ } }
        internal void ObserveHistoricalMaterialRetirement(Exception error)
        { try { ObserveRetirement(error); } catch(Exception) { /* Actual retirement debt remains held. */ } }
        internal void RequireHistoricalMaterialRetirement()
        { lock(gate) if(firstRetirement is {} failure) ExceptionDispatchInfo.Capture(failure).Throw(); }
        internal int RequireHistoricalMaterialSource(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileExportAssetLedger.SourceSlot source) =>
            (historical??throw RecoveryHeld()).RequireOwnedMaterialSource(exact,source);
        internal void RequireHistoricalMaterialRow(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,
            ProfileExportAssetLedger.SourceSlot source,long localRow,long globalRow) =>
            (historical??throw RecoveryHeld()).RequireOwnedMaterialRow(exact,source,localRow,globalRow);
        internal void RequireHistoricalMaterialWriterDestination(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileExportAssetLedger.SourceSlot source) =>
            (historical??throw RecoveryHeld()).RequireOwnedWriterDestination(exact,source);
        internal ProfileManagedBlobSourceRead.Census.BorrowedLeafRead ReserveHistoricalMaterialPlanningInput(
            ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,
            ProfileManagedBlobSourceRead.Census.LeafResources resources) =>
            (historical??throw RecoveryHeld()).ReserveOwnedPlanningInput(exact,entry,file,resources);

        // Callable only inside the original phase3 material callback. The scalar
        // episode and pack reference never replace its retained native tuple.
        internal AttachmentBlobStore.BorrowedManagedBlobContent ReserveHistoricalBorrowedBlobContent(
            string exactEpisode, ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
            ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            ProfileExportAssetLedger.LedgerReader exactReader, long maximumPlaintextBytes,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord,
            long? expectedPlaintextLength = null, string? expectedPlaintextSha256 = null,
            ProfileManagedAssetCapture.CapturedManagedAssetUnion.LeafAssociation? historicalStagingLeaf = null) =>
            (historical ?? throw RecoveryHeld()).ReserveBorrowedBlobContent(exactEpisode, exactEntry, exactFile,
                exactResources, exactReader, maximumPlaintextBytes, actualRecord, expectedPlaintextLength, expectedPlaintextSha256,historicalStagingLeaf);

        internal void RequireHistoricalBorrowedBlobContent(AttachmentBlobStore.BorrowedManagedBlobContent exactContent,
            ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
            ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord) =>
            (historical ?? throw RecoveryHeld()).RequireBorrowedBlobContent(exactContent, exactEntry, exactFile, exactResources, actualRecord);

        internal Task<byte[]> BorrowHistoricalBlobKeyAsync(AttachmentBlobStore.BorrowedManagedBlobContent exactContent,
            ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
            ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord, CancellationToken token)
        {
            var actual = historical ?? throw RecoveryHeld();
            actual.RequireBorrowedBlobContent(exactContent, exactEntry, exactFile, exactResources, actualRecord);
            return (actual.keyContext ?? throw RecoveryHeld()).ReadActualExistingBlobKeyAsync(exactContent,
                exactEntry, exactFile, exactResources, actualRecord, token);
        }

        private sealed class HistoricalCollector : IAsyncDisposable
        {
            internal readonly ProfileRecoveryRootCapture Root;
            internal readonly ProfileExportOutputRegistry Registry;
            private readonly ProfileManagedBlobSourceRead.CensusBudget rootBudget;
            private readonly Episode?[] episodes;
            private ProfileManagedAssetCapture.CapturedManagedAssetUnion? materialUnion;
            private ProfileExportOutputRegistry.AssetPackProducer? materialPack;
            private ProfileManagedBlobSourceRead.Census.BorrowedLeafRead? materialInput;
            private string? materialWriterKey;
            internal bool ConfiguredCensus;
            internal Func<int, CancellationToken, Task>? configuredRoster;
            internal Func<int, string, CancellationToken, Task>? configuredEpisode;
            internal Func<string, int, ProfileLogicalSqlTextEncoding, CancellationToken, Task>? configuredStart;
            internal Func<string, ushort, ProfileExportOutputRegistry.StageProducer, CancellationToken, Task>? configuredPayload;
            internal Func<string, ProfileLogicalSqlTableObservation, ushort, bool, ProfileExportOutputRegistry.StageProducer?, CancellationToken, Task>? configuredTable;
            internal Func<string, ProfileLogicalSqlSection, CancellationToken, Task>? configuredSource;
            internal Func<string, ProfileCaptureSqlRelationObservation, CancellationToken, Task>? configuredRelation;
            internal Func<ProfileExportOutputRegistry.AssetPackProducer, CancellationToken, Task>? configuredPack;
            internal Func<ProfileExportOutputRegistry.AssetPackProducer.RecordProducer, CancellationToken, Task>? configuredRecord;
            private ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? materialRecord;
            internal bool OwnsBlobMaterial => materialUnion is not null;
            internal string? MaterialWriterKey => materialWriterKey;
            private Task? materialPackCreate,materialPackClose;
            private Task<ProfileExportPrivateStage.StageFact>? materialPackFinish;
            private long materialOrdinal,materialPhysical;
            private Func<HistoricalSourceContext, CancellationToken, Task>? consumer;
            private ProfileExportAssetLedger? materialLedger;
            private ProfileExportAssetLedger.GlobalCapturePhase? materialPhase;
            private ProfileExportAssetLedger.LedgerReader? materialReader;
            private Episode? materialEpisode;
            private ProfileManagedBlobSourceRead.CensusEntry? materialEntry;
            private FileStream? materialFile;
            private ProfileManagedBlobSourceRead.Census.LeafResources? materialResources;
            private AttachmentBlobStore.BorrowedManagedBlobContent? contentAdmission;
            private Func<string, ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                ProfileExportAssetLedger.LedgerReader, CancellationToken, Task>? materialConsumer;
            internal bool Phased => consumer is not null;
            internal int PassCount => materialConsumer is null && materialUnion is null ? 2 : 3;
            private int count, phase, completedPass = -1;
            private bool censusReturned, closing;
            private Task? close;
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private Task? closeProducer;
            private Exception? firstRetirement;
            internal HistoricalSourceContext? currentContext, keyContext;
            internal HistoricalCollector(ProfileRecoveryRootCapture root, ProfileExportOutputRegistry registry,
                int maximumEpisodes, ProfileManagedBlobSourceRead.CensusBudget finiteBudget)
            {
                Root = root; Registry = registry; rootBudget=finiteBudget; episodes = new Episode?[maximumEpisodes];
            }
            internal void BindConsumer(Func<HistoricalSourceContext, CancellationToken, Task> actual)
            {
                if (consumer is not null || closing) throw RecoveryHeld(); consumer = actual;
            }
            internal void BindMaterial(ProfileExportAssetLedger actualLedger, ProfileExportAssetLedger.GlobalCapturePhase actualPhase,
                Func<string, ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                    ProfileExportAssetLedger.LedgerReader, CancellationToken, Task> actualConsumer)
            {
                if (consumer is not null || materialConsumer is not null || closing || completedPass != -1) throw RecoveryHeld();
                actualPhase.RequireLedger(actualLedger, Registry);
                Registry.ReserveHistoricalSourceOwnership(8192, 128);
                materialLedger = actualLedger; materialPhase = actualPhase; materialConsumer = actualConsumer;
            }
            internal void BindOwnedMaterial(ProfileExportAssetLedger actualLedger,ProfileExportAssetLedger.GlobalCapturePhase actualPhase,
                ProfileExportOutputRegistry.CaptureStageDeclaration declaration,string archiveNamespace,
                Func<string,ProfileManagedBlobSourceRead.CensusEntry,FileStream?,ProfileManagedBlobSourceRead.Census.LeafResources,
                    ProfileExportAssetLedger.LedgerReader,CancellationToken,Task>? observer)
            {
                ArgumentNullException.ThrowIfNull(actualLedger);ArgumentNullException.ThrowIfNull(actualPhase);
                ArgumentNullException.ThrowIfNull(declaration);
                if(consumer is not null||materialConsumer is not null||materialUnion is not null||closing||completedPass!=-1)throw RecoveryHeld();
                actualPhase.RequireLedger(actualLedger,Registry);
                var files=rootBudget.MaximumFiles??rootBudget.MaximumEntries;
                var physical=rootBudget.MaximumPhysicalBytes??throw RecoveryHeld();
                var framing=checked(106L+104L*files+physical+5L*(physical/65536+files));
                if(files<0||physical<0||framing>declaration.MaximumPlaintextLength||declaration.MaximumPlaintextLength>ProfileTransferEnvelopeLimits.MaximumPayloadBytes)throw RecoveryHeld();
                var key=Root.store.options.EncryptionKeyName;
                if(string.IsNullOrWhiteSpace(key)||!Root.store.options.EncryptAtRest)throw RecoveryHeld();
                Registry.ReserveHistoricalSourceOwnership(checked(16384L+2L*(key.Length+9)),256);
                materialWriterKey=key+".blobs.v1";
                materialLedger=actualLedger;materialPhase=actualPhase;materialConsumer=observer;
                materialUnion=new(Root,actualLedger,Registry,actualPhase); // Retain the actual shared owner before its destinations.
                materialUnion.ReserveHistoricalWorking();
                materialPack=Registry.ReserveAssetPack(declaration,new(archiveNamespace,ProfileTransferAssetRootKind.HistoricalRecovery));
                actualPhase.RetainHistoricalMaterialPack(materialPack);
            }
            internal void RequireOwnedMaterialDriver(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact)
            {
                RequireMaterialReady();
                if(!ReferenceEquals(materialUnion,exact)||materialPack is null||materialReader is null||phase!=2)throw RecoveryHeld();
                lock(Root.gate) if(Root.sealedBody||Root.firstRetirement is not null)throw RecoveryHeld();
            }
            private HistoricalSourceContext RequireOwnedMaterialContext(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,
                ProfileExportAssetLedger.SourceSlot source)
            {
                RequireOwnedMaterialDriver(exact);
                for(var i=0;i<count;i++)
                    if(episodes[i]!.Context is {} context&&context.MaterialSource==source)
                    {
                        episodes[i]!.RequireRetainedBoundFamily();
                        context.RequireMaterialCopiedAssociation(materialLedger??throw RecoveryHeld());return context;
                    }
                throw RecoveryHeld();
            }
            internal int RequireOwnedMaterialSource(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileExportAssetLedger.SourceSlot source) =>
                RequireOwnedMaterialContext(exact,source).MaterialCatalog;
            internal void RequireOwnedMaterialRow(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileExportAssetLedger.SourceSlot source,
                long localRow,long globalRow) =>
                RequireOwnedMaterialContext(exact,source).RequireMaterialRow(materialLedger??throw RecoveryHeld(),localRow,globalRow);
            internal void RequireOwnedWriterDestination(ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileExportAssetLedger.SourceSlot source) =>
                RequireOwnedMaterialContext(exact,source).RequireMaterialCopiedAssociation(materialLedger??throw RecoveryHeld());
            internal ProfileManagedBlobSourceRead.Census.BorrowedLeafRead ReserveOwnedPlanningInput(
                ProfileManagedAssetCapture.CapturedManagedAssetUnion exact,ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,
                ProfileManagedBlobSourceRead.Census.LeafResources resources)
            {
                RequireOwnedMaterialDriver(exact);RequireMaterialTuple(entry,file,resources);
                if(materialInput is null)
                {
                    materialInput=(Root.census??throw RecoveryHeld()).ReserveBorrowedLeaf(entry,file,resources);
                    resources.Retain(materialInput);
                }
                materialInput.RequireCurrent();return materialInput;
            }
            internal Task RunPassAsync(int pass, Func<CancellationToken, Task> actualTraversal, CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                if (pass != completedPass + 1 || pass < 0 || pass >= PassCount || closing) throw RecoveryHeld();
                if (pass != 2) return pass == 0 && configuredPack is not null
                    ? RunConfiguredInventoryAsync(actualTraversal, token) : actualTraversal(token);
                RequireMaterialReady();
                if(materialUnion is {} actualUnion)
                {
                    var actualPack=materialPack??throw RecoveryHeld();
                    return (materialPhase??throw RecoveryHeld()).RunHistoricalMaterialContributionAsync(actualPack,async reader=>
                    {
                        if(materialReader is not null)throw RecoveryHeld();
                        phase=pass;materialReader=reader;
                        try
                        {
                            RequireMaterialReady();await actualUnion.PrepareHistoricalReaderAsync(reader,token).ConfigureAwait(false);
                            materialPackCreate=actualPack.CreateAsync(token);await materialPackCreate.ConfigureAwait(false);
                            await actualTraversal(token).ConfigureAwait(false);
                            RequireMaterialReady();
                            for(var i=0;i<count;i++)episodes[i]!.RequireFreshPass(pass);
                            await actualUnion.FinishIndexedReaderAsync(reader,token).ConfigureAwait(false);
                            materialPackFinish=actualPack.FinishAsync(token);await materialPackFinish.ConfigureAwait(false);
                            materialPackClose=actualPack.DisposeAsync().AsTask();await materialPackClose.ConfigureAwait(false);
                            return true;
                        }
                        catch(Exception failure){Root.ObserveHistoricalMaterialBody(failure);throw;}
                        finally{materialReader=null;}
                    },token);
                }
                return (materialPhase ?? throw RecoveryHeld()).RunMaterialContributionAsync(async reader =>
                {
                    if (materialReader is not null) throw RecoveryHeld();
                    materialReader = reader;
                    try
                    {
                        RequireMaterialReady();
                        await actualTraversal(token).ConfigureAwait(false);
                        RequireMaterialReady(); return true;
                    }
                    finally { materialReader = null; }
                }, token);
            }
            private async Task RunConfiguredInventoryAsync(Func<CancellationToken, Task> actualTraversal, CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                await configuredPack!(materialPack ?? throw RecoveryHeld(), token).ConfigureAwait(false);
                Root.RequireActualHistoricalProducer(this);
                await actualTraversal(token).ConfigureAwait(false);
            }
            internal Task CapturePhaseLeafAsync(int pass, ProfileManagedBlobSourceRead.CensusEntry entry,
                FileStream? stream, ProfileManagedBlobSourceRead.Census.LeafResources resources, CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                if (pass != completedPass + 1 || pass < 0 || pass >= PassCount || closing) throw RecoveryHeld();
                phase = pass;
                return CaptureLeafAsync(entry, stream, resources, token);
            }
            internal async Task CompletePassAsync(int pass, CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                if (pass != completedPass + 1 || pass < 0 || pass >= PassCount || closing) throw RecoveryHeld();
                phase = pass;
                if (pass == 0)
                {
                    for (var i = 0; i < count; ++i) episodes[i]!.RequireMetadataFamily();
                    if (configuredRoster is { } roster)
                    {
                        // Only this retained traversal's real EOF and every
                        // admitted family fixes the count before SQL factories.
                        await roster(count, token).ConfigureAwait(false);
                        for (var i = 0; i < count; ++i)
                        {
                            Root.RequireActualHistoricalProducer(this);
                            await configuredEpisode!(i, episodes[i]!.Name, token).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    if(pass==2&&materialUnion is not null)
                    {
                        // The actual traversal wrapper performed the mutating
                        // fresh-family check before sealing/closing this pack.
                        if(materialPackFinish is not {IsCompletedSuccessfully:true}||materialPackClose is not {IsCompletedSuccessfully:true})throw RecoveryHeld();
                    }
                    else for (var i = 0; i < count; ++i) episodes[i]!.RequireFreshPass(pass);
                    if (pass == 1)
                    {
                        await FinishActualCensusAsync(token).ConfigureAwait(false);
                        for (var i = 0; i < count; ++i) episodes[i]!.Context!.RequireActualNativeDependencyRetired();
                        if (materialConsumer is not null || materialUnion is not null)
                        {
                            var ledger = materialLedger ?? throw RecoveryHeld();
                            var actual = materialPhase ?? throw RecoveryHeld();
                            actual.RequireLedger(ledger, Registry);
                            await actual.SealReferencesAndEnterMaterialsAsync(token).ConfigureAwait(false);
                            actual.RequireMaterialPhase(ledger);
                        }
                    }
                    else RequireMaterialReady();
                }
                completedPass = pass; // Only the actual awaited phase and physical joins advance this producer.
            }
            private void RequireMaterialReady()
            {
                Root.RequireActualHistoricalProducer(this);
                var ledger = materialLedger ?? throw RecoveryHeld();
                var actual = materialPhase ?? throw RecoveryHeld();
                if (!censusReturned || currentContext is not null || materialConsumer is null && materialUnion is null || closing) throw RecoveryHeld();
                for (var i = 0; i < count; ++i) episodes[i]!.Context!.RequireActualNativeDependencyRetired();
                actual.RequireLedger(ledger, Registry); actual.RequireMaterialPhase(ledger);
            }
            private void RequireMaterialTuple(ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources)
            {
                RequireMaterialReady();
                lock (Root.gate) if (Root.sealedBody || Root.firstRetirement is not null) throw RecoveryHeld();
                if (phase != 2 || materialEpisode is null || materialReader is null ||
                    !ReferenceEquals(materialEntry, exactEntry) || !ReferenceEquals(materialFile, exactFile) ||
                    !ReferenceEquals(materialResources, exactResources) || exactEntry.Directory ||
                    exactEntry.RelativeComponents.Count < 3 || exactEntry.RelativeComponents[1] != "blobs" ||
                    !string.Equals(exactEntry.RelativeComponents[0], materialEpisode.Name, StringComparison.Ordinal)) throw RecoveryHeld();
                materialEpisode.RequireRetainedBoundFamily();
                (materialPhase ?? throw RecoveryHeld()).RequireCurrentMaterialReader(materialLedger ?? throw RecoveryHeld());
            }
            internal AttachmentBlobStore.BorrowedManagedBlobContent ReserveBorrowedBlobContent(
                string exactEpisode, ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
                ProfileExportAssetLedger.LedgerReader exactReader, long maximumPlaintextBytes,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord,
                long? expectedPlaintextLength, string? expectedPlaintextSha256,
                ProfileManagedAssetCapture.CapturedManagedAssetUnion.LeafAssociation? historicalStagingLeaf)
            {
                RequireMaterialTuple(exactEntry, exactFile, exactResources);
                if (!string.Equals(exactEpisode, materialEpisode!.Name, StringComparison.Ordinal) ||
                    !ReferenceEquals(materialReader, exactReader)) throw RecoveryHeld();
                actualRecord.RequireRegistry(Registry);
                if (actualRecord.Reference.Root != ProfileTransferAssetRootKind.HistoricalRecovery ||
                    actualRecord.Reference.Type != ProfileTransferAssetType.HistoricalBlob ||
                    maximumPlaintextBytes < 0 || maximumPlaintextBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                    expectedPlaintextLength is < 0 || expectedPlaintextLength > maximumPlaintextBytes ||
                    expectedPlaintextSha256 is not null && (expectedPlaintextSha256.Length != 64 ||
                        !expectedPlaintextSha256.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))) throw RecoveryHeld();
                contentAdmission?.RequireConfirmedPhysicalRetirement();
                Registry.ReserveHistoricalSourceOwnership(16384, 256);
                var input = materialUnion is {} exactUnion ? ReserveOwnedPlanningInput(exactUnion,exactEntry,exactFile,exactResources) :
                    (Root.census ?? throw RecoveryHeld()).ReserveBorrowedLeaf(exactEntry, exactFile, exactResources);
                historicalStagingLeaf?.RequireHistoricalStagingBinding(Root,exactEntry,exactFile,exactResources,actualRecord,input,
                    expectedPlaintextLength,expectedPlaintextSha256);
                var actual = new AttachmentBlobStore.BorrowedManagedBlobContent(Root.store.blobStore, Root.read,
                    Root.participant, exactEntry, exactFile, input, actualRecord, maximumPlaintextBytes,
                    expectedPlaintextLength, expectedPlaintextSha256, actualResources:exactResources,
                    strictHistoryBody:true, historicalRoot:Root,historicalStagingLeaf:historicalStagingLeaf);
                materialRecord = actualRecord;
                contentAdmission = actual; // Before either fallible retention or any content/provider/record factory.
                exactResources.Retain(actualRecord); exactResources.Retain(actual);
                return actual;
            }
            internal void RequireBorrowedBlobContent(AttachmentBlobStore.BorrowedManagedBlobContent exactContent,
                ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord)
            {
                RequireMaterialTuple(exactEntry, exactFile, exactResources);
                if (!ReferenceEquals(contentAdmission, exactContent)) throw RecoveryHeld();
                actualRecord.RequireRegistry(Registry);
                if (actualRecord.Reference.Root != ProfileTransferAssetRootKind.HistoricalRecovery ||
                    actualRecord.Reference.Type != ProfileTransferAssetType.HistoricalBlob) throw RecoveryHeld();
            }
            internal void RequireBlobKeyDependentsRetired(HistoricalSourceContext exact)
            {
                if (!ReferenceEquals(keyContext, exact)) throw RecoveryHeld();
                lock (Root.gate)
                    if (Root.firstRetirement is { } rootDebt) ExceptionDispatchInfo.Capture(rootDebt).Throw();
                if (firstRetirement is { } collectorDebt) ExceptionDispatchInfo.Capture(collectorDebt).Throw();
                contentAdmission?.RequireConfirmedPhysicalRetirement();
                RequireSharedKeyDependentsRetired(exact);
            }

            private Episode RequireEpisode(string actualName)
            {
                HistoricalRecoveryEvidenceParser.RequireActualEpisodeName(actualName);
                for (var i = 0; i < count; ++i)
                    if (string.Equals(episodes[i]!.Name, actualName, StringComparison.Ordinal)) return episodes[i]!;
                if (phase != 0 || count == episodes.Length) throw RecoveryHeld();
                Registry.ReserveHistoricalSourceOwnership(checked(8192L + 2L * actualName.Length), 128);
                var actual = new Episode(this, actualName); episodes[count++] = actual; return actual;
            }
            internal async Task CaptureLeafAsync(ProfileManagedBlobSourceRead.CensusEntry actualEntry,
                FileStream? actualStream, ProfileManagedBlobSourceRead.Census.LeafResources actualResources,
                CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                if (ConfiguredCensus)
                {
                    long nameBytes = 0;
                    foreach (var component in actualEntry.RelativeComponents)
                        nameBytes = checked(nameBytes + System.Text.Encoding.UTF8.GetByteCount(component) + 1L);
                    Registry.NoteConfiguredHistoricalSource(Root.store, nameBytes);
                }
                var names = actualEntry.RelativeComponents;
                if (names.Count < 1) throw RecoveryHeld();
                var episode = RequireEpisode(names[0]);
                if (actualEntry.Directory)
                {
                    if (names.Count == 1) { episode.ObserveRoot(phase); return; }
                    if (names.Count == 2 && names[1] == "database") { episode.ObserveDatabase(phase); return; }
                    if (names.Count >= 2 && names[1] == "blobs")
                    { if (names.Count == 2) episode.ObserveBlobs(phase); return; }
                    throw RecoveryHeld();
                }
                if (names.Count >= 3 && names[1] == "blobs")
                {
                    if (phase != 2) return; // Metadata/SQL passes never consume material content.
                    RequireMaterialReady(); episode.RequireRetainedBoundFamily();
                    var reader = materialReader ?? throw RecoveryHeld();
                    if (actualStream is null || materialEpisode is not null) throw RecoveryHeld();
                    materialEpisode = episode; materialEntry = actualEntry;
                    materialFile = actualStream; materialResources = actualResources;
                    try
                    {
                        if(materialUnion is {} actualUnion)
                        {
                            materialPhysical=checked(materialPhysical+actualEntry.PhysicalLength);
                            if(materialOrdinal>=(rootBudget.MaximumFiles??rootBudget.MaximumEntries)||materialPhysical>(rootBudget.MaximumPhysicalBytes??throw RecoveryHeld()))throw RecoveryHeld();
                            await actualUnion.CaptureHistoricalLeafAsync(episode.Name,reader,actualEntry,actualStream,actualResources,
                                materialPack??throw RecoveryHeld(),materialOrdinal,token).ConfigureAwait(false);
                            if (configuredRecord is { } recordObserver)
                            {
                                var record = materialRecord ?? throw RecoveryHeld();
                                _ = record.RequireClosedSummary(Registry);
                                await recordObserver(record, token).ConfigureAwait(false);
                            }
                            materialOrdinal=checked(materialOrdinal+1);
                        }
                        if(materialConsumer is {} observer)
                            await observer(episode.Name, actualEntry, actualStream, actualResources, reader, token).ConfigureAwait(false);
                        RequireMaterialReady();
                    }
                    finally
                    { materialEpisode = null; materialEntry = null; materialFile = null; materialResources = null; materialInput=null; materialRecord=null; }
                    return;
                }
                var modern = names.Count == 3 && names[1] == "database";
                var flat = names.Count == 2;
                if (!modern && !flat || actualStream is null) throw RecoveryHeld();
                var leafName = names[names.Count - 1];
                var metadata = flat && leafName == "recovery.json";
                if (phase == 0 && !metadata) { episode.ObserveFamilyName(leafName, modern); return; }
                var kind = metadata ? phase == 0 ? 0 : 4 : episode.SelectFreshFamilyKind(leafName, modern, phase);
                if (kind < 0) throw RecoveryHeld();
                if (phase == 2 && !metadata) return; // Genuine opened/verified SQL evidence; no duplicate SQL body read.
                var slot = episode.Select(kind, modern);
                if (slot is not null) throw RecoveryHeld(); // No alias/count/hash deduplication.
                var borrowed = (Root.census ?? throw RecoveryHeld()).ReserveBorrowedLeaf(actualEntry,
                    actualStream, actualResources); // Private exact current tuple validates source ownership.
                var length = checked((int)borrowed.PhysicalLength);
                if (length < 0 || length >= Array.MaxLength) throw RecoveryHeld();
                Registry.ReserveHistoricalSourceOwnership(checked(8192L + length + 1L), 128);
                var copied = new HistoricalCapturedBytes(this, length);
                episode.Retain(kind, modern, copied); // Strong actual family before byte factory/native IO.
                // Both actual Census strategy and registered root retain the same
                // child. The local loan is never a parent of its own Root producer.
                Exception? first = null;
                try
                {
                    actualResources.Retain(borrowed);
                    copied.Allocate();
                    var offset = 0;
                    while (offset < length)
                    {
                        var read = await borrowed.ReadAsync(copied.Bytes!.AsMemory(offset,
                            Math.Min(65536, length - offset)), token).ConfigureAwait(false);
                        if (read <= 0 || read > length - offset) throw RecoveryHeld(); offset = checked(offset + read);
                    }
                    if (await borrowed.ReadAsync(copied.Bytes!.AsMemory(length, 1), token).ConfigureAwait(false) != 0)
                        throw RecoveryHeld(); // Exact EOF on the same copied source; no reset/reparse.
                    copied.CopiedExactEof = true;
                }
                catch (Exception failure) { first = failure; Root.ObserveBody(failure); }
                try { await borrowed.DisposeAsync().ConfigureAwait(false); copied.SourceReadRetired = true; }
                catch (Exception failure) { Root.ObserveRetirement(failure); first ??= failure; }
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                if (kind == 4) episode.VerifyFreshMetadata(copied, phase);
            }
            internal async Task FinishActualCensusAsync(CancellationToken token)
            {
                Root.RequireActualHistoricalProducer(this);
                if (phase != 1 || censusReturned || closing || consumer is null) throw RecoveryHeld();
                // Called at the second actual EOF after every descendant's
                // verification/close, while the original root/cursor remains live.
                censusReturned = true;
                // Validate every copied family before starting any existing-key
                // provider; missing/contradictory episodes do not cause key IO.
                for (var i = 0; i < count; ++i) episodes[i]!.RequireBoundFamily();
                materialLedger?.RequireHistoricalSqlReceiverCapacity(Registry, count);
                for (var i = 0; i < count; ++i)
                {
                    token.ThrowIfCancellationRequested(); var episode = episodes[i]!;
                    Registry.ReserveHistoricalSourceOwnership(16384, 256);
                    var actual = new HistoricalSourceContext(this, episode);
                    episode.Context = actual; currentContext = actual;
                    try
                    {
                        if (materialLedger is { } actualLedger) actual.ReserveGlobalSqlReceivers(actualLedger, i);
                        if (i == 0)
                        {
                            keyContext = actual;
                            await actual.ReadActualExistingKeyAsync(token).ConfigureAwait(false);
                        }
                        await consumer(actual, token).ConfigureAwait(false);
                    }
                    finally { currentContext = null; }
                    // One actual Data K remains held across all serial episodes.
                    // Root's cached collector close retires contexts in reverse,
                    // leaving the first key receiver last after all real users.

                }
            }
            internal void RequireCurrent(HistoricalSourceContext actual, Episode episode)
            {
                Root.RequireActualHistoricalProducer(this);
                if (!censusReturned || closing || !ReferenceEquals(currentContext, actual) ||
                    !ReferenceEquals(episode.Context, actual) || !ReferenceEquals(episode.Owner, this)) throw RecoveryHeld();
            }
            internal void RequireSharedKeyDependentsRetired(HistoricalSourceContext exact)
            {
                if (!ReferenceEquals(keyContext, exact)) throw RecoveryHeld();
                if (firstRetirement is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                for (var i = count - 1; i >= 0; --i)
                    if (episodes[i]!.Context is { } other && !ReferenceEquals(other, exact))
                        other.RequireActualNativeDependencyRetired();
            }
            public ValueTask DisposeAsync()
            {
                if (currentContext is not null) throw RecoveryHeld();
                if (close is not null) return new(close); closing = true;
                close = closeCompletion.Task; closeProducer = CloseCollectorAsync(); closeStart.TrySetResult();
                return new(close);
            }
            private async Task CloseCollectorAsync()
            {
                try { await closeStart.Task.ConfigureAwait(false); await CloseAsync().ConfigureAwait(false); closeCompletion.TrySetResult(); }
                catch (Exception failure) { firstRetirement ??= failure; closeCompletion.TrySetException(firstRetirement); }
            }
            private async Task CloseAsync()
            {
                if (contentAdmission is { } actualContent)
                    try { await actualContent.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception failure)
                    {
                        firstRetirement ??= failure;
                        try { Root.ObserveRetirement(failure); }
                        catch (Exception) { /* Continue retiring original children while retaining the first debt. */ }
                    }
                if(materialUnion is {} actualUnion)
                    try{await actualUnion.DisposeAsync().ConfigureAwait(false);}
                    catch(Exception failure){firstRetirement??=failure;Root.ObserveHistoricalMaterialRetirement(failure);}
                if(materialPack is {} actualPack)
                    try{materialPackClose??=actualPack.DisposeAsync().AsTask();await materialPackClose.ConfigureAwait(false);}
                    catch(Exception failure){firstRetirement??=failure;Root.ObserveHistoricalMaterialRetirement(failure);}
                for (var i = count - 1; i >= 0; --i)
                {
                    var actual = episodes[i]!;
                    if (actual.Context is { } context)
                    {
                        try { await context.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception failure) { firstRetirement ??= failure; Root.ObserveRetirement(failure); }
                        // Context B keeps its exact file/key/native dependency
                        // graph; never bypass that close to zero its buffers.
                    }
                    else
                    {
                        try { actual.RetireCopiedBuffers(); }
                        catch (Exception failure) { firstRetirement ??= failure; Root.ObserveRetirement(failure); }
                    }
                }
                if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                if (ConfiguredCensus)
                {
                    // Root's original close attempted this exact cached Census
                    // close first. Join it again, never retry a physical effect.
                    if (Root.census is { } actualCensus) await actualCensus.DisposeAsync().ConfigureAwait(false);
                    lock (Root.gate)
                        if (Root.firstRetirement is { } failure) ExceptionDispatchInfo.Capture(failure).Throw();
                    Registry.RetireConfiguredHistoricalCensus(Root.store, Root);
                }
                Array.Clear(episodes); // Actual copied/source aliases retire only after all known joins/zeros.
            }

            internal sealed class Episode(HistoricalCollector owner, string name)
            {
                internal readonly HistoricalCollector Owner = owner;
                internal readonly string Name = name;
                internal bool RootObserved, DatabaseDirectoryObserved, BlobsDirectoryObserved;
                private int rootPass = -1, databasePass = -1, blobsPass = -1, metadataPass = -1, familyMask, expectedMask;
                private readonly HashSet<string> legacyNames = new(StringComparer.Ordinal), modernNames = new(StringComparer.Ordinal);
                private string? databaseFile, walFile, shmFile;
                private bool metadataBound;
                internal HistoricalCapturedBytes? Metadata, MetadataCheck, LegacyMain, LegacyWal, LegacyShm, ModernMain, ModernWal, ModernShm;
                internal HistoricalRecoveryEvidenceParser.Evidence Evidence;
                internal HistoricalSourceContext? Context;
                internal HistoricalCapturedBytes? Main, Wal, Shm;
                private bool familyBound;
                internal HistoricalCapturedBytes? Select(int kind, bool modern) => kind == 0 ? Metadata : kind == 4 ? MetadataCheck
                    : modern ? kind == 1 ? ModernMain : kind == 2 ? ModernWal : ModernShm
                    : kind == 1 ? LegacyMain : kind == 2 ? LegacyWal : LegacyShm;
                internal void Retain(int kind, bool modern, HistoricalCapturedBytes actual)
                {
                    if (kind == 0) Metadata = actual;
                    else if (kind == 4) MetadataCheck = actual;
                    else if (modern)
                    { if (kind == 1) ModernMain = actual; else if (kind == 2) ModernWal = actual; else ModernShm = actual; }
                    else { if (kind == 1) LegacyMain = actual; else if (kind == 2) LegacyWal = actual; else LegacyShm = actual; }
                }
                internal void ObserveRoot(int pass)
                {
                    if (rootPass >= pass || pass > 0 && !RootObserved) throw RecoveryHeld();
                    rootPass = pass; if (pass == 0) RootObserved = true;
                }
                internal void ObserveDatabase(int pass)
                {
                    if (databasePass >= pass || pass > 0 && !DatabaseDirectoryObserved) throw RecoveryHeld();
                    databasePass = pass; if (pass == 0) DatabaseDirectoryObserved = true;
                }
                internal void ObserveBlobs(int pass)
                {
                    if (blobsPass >= pass || pass > 0 && !BlobsDirectoryObserved) throw RecoveryHeld();
                    blobsPass = pass; if (pass == 0) BlobsDirectoryObserved = true;
                }
                internal void ObserveFamilyName(string actual, bool modern)
                {
                    if (metadataBound) throw RecoveryHeld();
                    Owner.Registry.ReserveHistoricalSourceOwnership(checked(256L + 2L * actual.Length), 4);
                    if (!(modern ? modernNames : legacyNames).Add(actual)) throw RecoveryHeld();
                }
                internal void RequireMetadataFamily()
                {
                    if (metadataBound || !RootObserved || Metadata is not { CopiedExactEof: true, SourceReadRetired: true } metadata)
                        throw RecoveryHeld();
                    Owner.Registry.ReserveHistoricalSourceOwnership(checked(4096L + 2L * metadata.Length), 128);
                    Evidence = HistoricalRecoveryEvidenceParser.Parse(metadata.Bytes.AsSpan(0, metadata.Length), Name);
                    if (Evidence.Format == 2)
                    {
                        if (!DatabaseDirectoryObserved || legacyNames.Count != 0) throw RecoveryHeld();
                        databaseFile = Evidence.DatabaseFileName ?? throw RecoveryHeld();
                    }
                    else
                    {
                        if (DatabaseDirectoryObserved || modernNames.Count != 0) throw RecoveryHeld();
                        // Four-field legacy evidence has no basename. Only one
                        // genuine observed main candidate may select its family.
                        foreach (var candidate in legacyNames)
                        {
                            if (candidate is "recovery.json" or "blobs" or "database") throw RecoveryHeld();
                            var matches = true;
                            foreach (var actual in legacyNames)
                            {
                                if (actual == candidate) continue;
                                if (actual.Length != candidate.Length + 4 ||
                                    !actual.StartsWith(candidate, StringComparison.Ordinal))
                                { matches = false; break; }
                                var suffix = actual.AsSpan(candidate.Length);
                                if (!suffix.SequenceEqual("-wal".AsSpan()) && !suffix.SequenceEqual("-shm".AsSpan()))
                                { matches = false; break; }
                            }
                            if (!matches) continue;
                            if (databaseFile is not null) throw RecoveryHeld();
                            databaseFile = candidate; // The main itself may legitimately end in -wal/-shm.
                        }
                        if (databaseFile is null) throw RecoveryHeld();
                        HistoricalRecoveryEvidenceParser.RequireDatabaseFileName(databaseFile);
                    }
                    Owner.Registry.ReserveHistoricalSourceOwnership(checked(1024L + 4L * databaseFile.Length), 16);
                    walFile = databaseFile + "-wal"; shmFile = databaseFile + "-shm";
                    var observed = Evidence.Format == 2 ? modernNames : legacyNames;
                    foreach (var actual in observed)
                    {
                        var kind = actual == databaseFile ? 1 : actual == walFile ? 2 : actual == shmFile ? 3 : -1;
                        if (kind < 0) throw RecoveryHeld(); expectedMask |= 1 << (kind - 1);
                    }
                    if ((expectedMask & 1) == 0 || observed.Count + (BlobsDirectoryObserved ? 1 : 0) != Evidence.ItemCount)
                        throw RecoveryHeld();
                    metadataBound = true;
                }
                internal int SelectFreshFamilyKind(string actual, bool modern, int pass)
                {
                    if (!metadataBound || pass is not (1 or 2) || modern != (Evidence.Format == 2)) throw RecoveryHeld();
                    var kind = actual == databaseFile ? 1 : actual == walFile ? 2 : actual == shmFile ? 3 : -1;
                    if (kind < 0 || (expectedMask & (1 << (kind - 1))) == 0 || (familyMask & (1 << (kind - 1))) != 0)
                        throw RecoveryHeld();
                    familyMask |= 1 << (kind - 1); return kind;
                }
                internal void VerifyFreshMetadata(HistoricalCapturedBytes actual, int pass)
                {
                    if (metadataPass >= pass || !ReferenceEquals(MetadataCheck, actual) ||
                        Metadata is not { Bytes: not null } original || actual.Bytes is null ||
                        actual.Length != original.Length || !actual.Bytes.AsSpan(0, actual.Length).SequenceEqual(original.Bytes.AsSpan(0, original.Length)))
                        throw RecoveryHeld();
                    actual.Retire(); MetadataCheck = null; metadataPass = pass;
                }
                internal void RequireFreshPass(int pass)
                {
                    if (!metadataBound || rootPass != pass || metadataPass != pass || familyMask != expectedMask ||
                        DatabaseDirectoryObserved && databasePass != pass || BlobsDirectoryObserved && blobsPass != pass)
                        throw RecoveryHeld();
                    familyMask = 0;
                }
                internal void RequireBoundFamily()
                {
                    if (familyBound || !metadataBound) throw RecoveryHeld();
                    if (Evidence.Format == 2) { Main = ModernMain; Wal = ModernWal; Shm = ModernShm; }
                    else { Main = LegacyMain; Wal = LegacyWal; Shm = LegacyShm; }
                    var observedItems = (Main is null ? 0 : 1) + (Wal is null ? 0 : 1) +
                        (Shm is null ? 0 : 1) + (BlobsDirectoryObserved ? 1 : 0);
                    if (observedItems != Evidence.ItemCount || Main is not { Length: > 0, CopiedExactEof: true, SourceReadRetired: true } ||
                        Wal is { CopiedExactEof: false } or { SourceReadRetired: false } ||
                        Shm is { CopiedExactEof: false } or { SourceReadRetired: false }) throw RecoveryHeld();
                    familyBound = true;
                }
                internal void RequireRetainedBoundFamily()
                {
                    if (!familyBound || Metadata?.Bytes is null || Main is not { Length: > 0,
                        CopiedExactEof: true, SourceReadRetired: true, Bytes: not null } ||
                        Wal is { CopiedExactEof: false } or { SourceReadRetired: false } or { Bytes: null } ||
                        Shm is { CopiedExactEof: false } or { SourceReadRetired: false } or { Bytes: null }) throw RecoveryHeld();
                    // Private exact same Census family/bytes remain retained; no
                    // metadata reparse/hash/summary replaces real ownership.
                }
                internal void RetireCopiedBuffers()
                {
                    Metadata?.Retire(); MetadataCheck?.Retire(); LegacyMain?.Retire(); LegacyWal?.Retire(); LegacyShm?.Retire();
                    ModernMain?.Retire(); ModernWal?.Retire(); ModernShm?.Retire();
                    Metadata = MetadataCheck = LegacyMain = LegacyWal = LegacyShm = ModernMain = ModernWal = ModernShm = null;
                    Main = Wal = Shm = null; legacyNames.Clear(); modernNames.Clear();
                }
            }
        }

        private sealed class HistoricalCapturedBytes(HistoricalCollector owner, int length)
        {
            internal readonly HistoricalCollector Owner = owner;
            internal byte[]? Bytes;
            internal readonly int Length = length;
            internal bool CopiedExactEof, SourceReadRetired;
            private bool zeroAttempted;
            private Exception? zeroFailure;
            internal void Allocate() => Bytes = new byte[checked(Length + 1)];
            internal void Retire()
            {
                if (zeroAttempted) { if (zeroFailure is not null) ExceptionDispatchInfo.Capture(zeroFailure).Throw(); return; }
                if (Bytes is not null && !SourceReadRetired) throw RecoveryHeld();
                zeroAttempted = true;
                try { if (Bytes is { } actual) CryptographicOperations.ZeroMemory(actual); Bytes = null; }
                catch (Exception failure) { zeroFailure = failure; throw; }
            }
        }

        // Private issuance binds actual Store/read/root/census/episode/copies.
        // It exposes no filename, key span, byte-array or native-handle adoption.
        private sealed partial class HistoricalSourceContext : IAsyncDisposable
        {
            private readonly HistoricalCollector owner;
            private readonly HistoricalCollector.Episode episode;
            private ProfileSecretRead.MutableKeyReceiver? keyReceiver;
            private byte[]? canonicalUtf8Key;
            private ProfileSecretRead.MutableKeyReceiver? blobKeyReceiver;
            private byte[]? decodedBlobKey;
            private Task<byte[]>? blobKeyProducer;
            private bool blobKeyProviderRetired;
            private Exception? blobKeyBody, blobKeyRetirement;
            private Task? keyProducer, close, closeProducer;
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private bool keyIssued, providerRetired, zeroAttempted;
            private Exception? firstBody, firstRetirement, zeroFailure;
            private static readonly AsyncLocal<HistoricalSourceContext?> currentKeyProducer = new();
            private readonly TaskCompletionSource keyStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal HistoricalSourceContext(HistoricalCollector actual, HistoricalCollector.Episode actualEpisode)
            { owner = actual; episode = actualEpisode; }
            internal Task ReadActualExistingKeyAsync(CancellationToken token)
            {
                owner.RequireCurrent(this, episode);
                if (!ReferenceEquals(owner.keyContext, this) || keyIssued || close is not null) throw RecoveryHeld();
                keyIssued = true;
                // Exact helper and its output receiver remain registered before
                // the same provider's memory reservation or any native effects.
                keyProducer = ProduceActualKeyAsync(token);
                keyStart.TrySetResult(); return keyProducer;
            }
            private async Task ProduceActualKeyAsync(CancellationToken token)
            {
                var previous = currentKeyProducer.Value;
                try
                {
                    await keyStart.Task.ConfigureAwait(false); currentKeyProducer.Value = this;
                    owner.RequireCurrent(this, episode);
                    var store = owner.Root.store;
                    var actualStore = store.secretStore ?? throw RecoveryHeld();
                    if (store.options.RequiredExistingProfile is null || !store.options.EncryptAtRest) throw RecoveryHeld();
                    var keyBudget = owner.Registry.ReserveHistoricalKeyInputBudget(actualStore, store.options.EncryptionKeyName);
                    owner.Registry.ReserveHistoricalSourceOwnership(8192, 128);
                    keyReceiver = new(actualStore, store.options.EncryptionKeyName, keyBudget,
                        owner.Root.read.PhysicalResources, owner.Registry.ReserveHistoricalSourceOwnership,
                        owner.Root.ObserveBody, owner.Root.ObserveRetirement);
                    // This context retains the receiver before it starts. Its
                    // cached close stays after all shared native dependents.
                    await keyReceiver.ProduceAsync(token).ConfigureAwait(false);
                    canonicalUtf8Key = keyReceiver.Bytes;
                    providerRetired = keyReceiver.ProviderRetired;
                }
                catch (Exception failure) { firstBody ??= failure; owner.Root.ObserveBody(failure); }
                finally
                {
                    if (keyReceiver is { } actual)
                    { providerRetired = actual.ProviderRetired; firstRetirement ??= actual.FirstRetirementFailure; }
                    try { currentKeyProducer.Value = previous; }
                    catch (Exception failure) { firstRetirement ??= failure; owner.Root.ObserveRetirement(failure); }
                }
                if (firstBody is not null) ExceptionDispatchInfo.Capture(firstBody).Throw();
                if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                if (!providerRetired || canonicalUtf8Key is null) throw RecoveryHeld();
            }
            internal Task<byte[]> ReadActualExistingBlobKeyAsync(AttachmentBlobStore.BorrowedManagedBlobContent exactContent,
                ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord, CancellationToken token)
            {
                owner.RequireBorrowedBlobContent(exactContent, exactEntry, exactFile, exactResources, actualRecord);
                if (!ReferenceEquals(owner.keyContext, this) || close is not null) throw RecoveryHeld();
                if (blobKeyProducer is { } retained) return retained;
                owner.Registry.ReserveHistoricalSourceOwnership(8192, 128);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                blobKeyProducer = ProduceActualBlobKeyAsync(start.Task, exactContent, exactEntry, exactFile,
                    exactResources, actualRecord, token); // Actual producer retained before any provider/decoder factory.
                start.TrySetResult(); return blobKeyProducer;
            }
            private async Task<byte[]> ProduceActualBlobKeyAsync(Task start,
                AttachmentBlobStore.BorrowedManagedBlobContent exactContent,
                ProfileManagedBlobSourceRead.CensusEntry exactEntry, FileStream exactFile,
                ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord, CancellationToken token)
            {
                try
                {
                    await start.ConfigureAwait(false);
                    owner.RequireBorrowedBlobContent(exactContent, exactEntry, exactFile, exactResources, actualRecord);
                    var store = owner.Root.store;
                    var actualStore = store.secretStore ?? throw RecoveryHeld();
                    var nameLength = checked(store.options.EncryptionKeyName.Length + ".blobs.v1".Length);
                    owner.Registry.ReserveHistoricalSourceOwnership(checked(256L + 2L * nameLength), 8);
                    var name = store.options.EncryptionKeyName + ".blobs.v1";
                    var budget = owner.Registry.ReserveHistoricalKeyInputBudget(actualStore, name);
                    blobKeyReceiver = new(actualStore, name, budget, owner.Root.read.PhysicalResources,
                        owner.Registry.ReserveHistoricalSourceOwnership, owner.Root.ObserveBody, owner.Root.ObserveRetirement);
                    await blobKeyReceiver.ProduceAsync(token).ConfigureAwait(false);
                    owner.RequireBorrowedBlobContent(exactContent, exactEntry, exactFile, exactResources, actualRecord);
                    blobKeyProviderRetired = blobKeyReceiver.ProviderRetired;
                    AttachmentBlobStore.DecodeExistingProfileBlobKey(blobKeyReceiver.Bytes, ref decodedBlobKey,
                        owner.Registry.ReserveHistoricalSourceOwnership);
                }
                catch (Exception failure)
                {
                    blobKeyBody ??= failure;
                    try { owner.Root.ObserveBody(failure); }
                    catch (Exception) { /* Reporting cannot replace the retained original body failure. */ }
                }
                finally
                {
                    if (blobKeyReceiver is { } receiver)
                    { blobKeyProviderRetired = receiver.ProviderRetired; blobKeyRetirement ??= receiver.FirstRetirementFailure; }
                }
                if (blobKeyBody is not null) ExceptionDispatchInfo.Capture(blobKeyBody).Throw();
                if (blobKeyRetirement is not null) ExceptionDispatchInfo.Capture(blobKeyRetirement).Throw();
                if (!blobKeyProviderRetired || decodedBlobKey is null) throw RecoveryHeld();
                return decodedBlobKey;
            }
            private async Task RetireActualBlobKeyAsync()
            {
                if (blobKeyProducer is not { } producer) return; // Original SQL-only context close remains unchanged.
                try { await producer.ConfigureAwait(false); } catch (Exception) { /* Original body A remains separate. */ }
                owner.RequireBlobKeyDependentsRetired(this);
                if (blobKeyRetirement is { } held) ExceptionDispatchInfo.Capture(held).Throw();
                if (blobKeyReceiver is { HasProviderOperation:true } && !blobKeyProviderRetired) throw RecoveryHeld();
                if (blobKeyReceiver is { } receiver) await receiver.DisposeAsync().ConfigureAwait(false);
                if (decodedBlobKey is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                decodedBlobKey = null; blobKeyReceiver = null;
            }

            // The selected source-native issuer and callbacks recheck this exact
            // retained context/family and the shared key's actual provider retirement.
            // No DTO/hash/public Task/bool grants native source ownership.
            private void RequireSourceForNativeFactory()
            {
                owner.RequireCurrent(this, episode);
                var actualKey = owner.keyContext ?? throw RecoveryHeld();
                if (!actualKey.providerRetired || actualKey.canonicalUtf8Key is null || actualKey.firstBody is not null ||
                    actualKey.firstRetirement is not null || actualKey.keyProducer is not { IsCompletedSuccessfully: true } ||
                    actualKey.close is not null || close is not null) throw RecoveryHeld();
                episode.RequireRetainedBoundFamily();
            }
            public ValueTask DisposeAsync()
            {
                if (ReferenceEquals(currentKeyProducer.Value, this)) throw RecoveryHeld();
                if (ReferenceEquals(owner.currentContext, this)) throw RecoveryHeld();
                if (close is not null) return new(close);
                close = closeCompletion.Task; closeProducer = CloseContextAsync(); closeStart.TrySetResult();
                return new(close);
            }
            private async Task CloseContextAsync()
            {
                try { await closeStart.Task.ConfigureAwait(false); await CloseAsync().ConfigureAwait(false); closeCompletion.TrySetResult(); }
                catch (Exception failure)
                {
                    if (globalSqlMailbox is not null || globalSqlPhotos is not null) RecordGlobalSqlRetirement(failure);
                    else { firstRetirement ??= failure; owner.Root.ObserveRetirement(failure); }
                    closeCompletion.TrySetException(firstRetirement ?? failure);
                }
            }
            private async Task CloseAsync()
            {
                if (keyProducer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { }
                var ownsGlobalReceivers = globalSqlMailbox is not null || globalSqlPhotos is not null;
                if (!ownsGlobalReceivers)
                {
                    if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                    if (keyReceiver is { HasProviderOperation: true } && !providerRetired) throw RecoveryHeld();
                }
                // Join the same cached native close and independent receiver pair
                // before reporting debt; no unknown pins or key become releasable.
                if (nativeSource is { } exactNative)
                    try { await exactNative.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception failure) when (ownsGlobalReceivers) { RecordGlobalSqlRetirement(failure); }
                if (ownsGlobalReceivers)
                {
                    try { await RetireGlobalSqlReceiversAsync().ConfigureAwait(false); }
                    catch (Exception failure) { RecordGlobalSqlRetirement(failure); }
                    if (firstRetirement is not null) ExceptionDispatchInfo.Capture(firstRetirement).Throw();
                    if (keyReceiver is { HasProviderOperation: true } && !providerRetired) throw RecoveryHeld();
                }
                if (zeroAttempted)
                { if (zeroFailure is not null) ExceptionDispatchInfo.Capture(zeroFailure).Throw(); return; }
                if (ReferenceEquals(owner.keyContext, this))
                {
                    owner.RequireSharedKeyDependentsRetired(this);
                    await RetireActualBlobKeyAsync().ConfigureAwait(false);
                }
                zeroAttempted = true;
                try
                {
                    if (keyReceiver is { } actualKey) await actualKey.DisposeAsync().ConfigureAwait(false);
                    canonicalUtf8Key = null; episode.RetireCopiedBuffers();
                }
                catch (Exception failure)
                { zeroFailure = failure; firstRetirement ??= failure; owner.Root.ObserveRetirement(failure); throw; }
            }
        }
    }
}
