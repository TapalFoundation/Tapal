using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    /// <summary>Reserves this configured Store's noncreating root census under its actual pause read.</summary>
    /// <remarks>The returned owner is retained before native factories. Observed names,
    /// missing/empty state and lengths are source data; portable asset/schema/AAD,
    /// stage/global budgets, aliases and whole Prepared issuance remain separate.</remarks>
    public ConfiguredManagedRootCensus ReserveManagedRootCensus(ProfileMutationReadLease actualRead,
        ProfileManagedBlobSourceRead.CensusBudget budget)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(budget);
        IProfileMutationParticipant participant;
        lock (profileBindingGate) participant = profileParticipant ??
            throw new InvalidOperationException("Managed root census requires this actual configured Store.");
        actualRead.RequireCurrentOwnership(participant, this);
        var retained = new ConfiguredManagedRootCensus(this, actualRead, participant, budget);
        actualRead.RetainPhysicalOwner(retained); // No root open, cursor, stream or callback has started.
        return retained;
    }

    internal ProfileMutationReadLease RetainManagedAssetRead(ProfileMutationDomain domain, IProfileMutationPause pause)
    {
        IProfileMutationParticipant participant;
        lock (profileBindingGate) participant = profileParticipant ?? throw new InvalidOperationException("The actual Blob Store is not configured.");
        return domain.RetainCaptureRead(pause, participant, this);
    }

    public ConfiguredManagedRootCensus ReserveManagedRootCensus(ProfileMutationReadLease actualRead,
        ProfileManagedBlobSourceRead.CensusBudget budget, ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(registry); ArgumentNullException.ThrowIfNull(ledger);
        ledger.RequireOutputRegistry(registry);
        var actual = ReserveManagedRootCensus(actualRead, budget);
        actual.BindContentOutput(registry, ledger); return actual;
    }

    public sealed class ConfiguredManagedRootCensus : IAsyncDisposable
    {
        private readonly AttachmentBlobStore store;
        private readonly ProfileMutationReadLease read;
        private readonly IProfileMutationParticipant participant;
        private readonly ProfileManagedBlobSourceRead.Census physical;
        private readonly object gate = new();
        private Task<ProfileManagedBlobSourceRead.CensusObservation>? producer;
        private ProfileExportOutputRegistry? contentRegistry;
        private ProfileExportAssetLedger? contentLedger;
        private BorrowedManagedBlobContent? contentAdmission;
        private Sqlite.SqliteLocalMailStore.ProfileMailOutcomeHistoryCapture? bodyHistory;
        private ProfilePhysicalResourceLoan? bodyLoan;
        private ProfileSecretRead.MutableKeyReceiver? bodyReceiver;
        private byte[]? bodyKey;
        private Task? bodyKeyProducer, bodyClose;
        private TaskCompletionSource? bodyCloseStart;
        private long bodyKeyRemaining, bodyKeyReferences;
        internal bool UsesSharedBodyKey => bodyHistory is not null;
        internal bool SharedBodyKeyRetired => bodyClose is { IsCompletedSuccessfully:true } && bodyKey is null;
        internal void BindBodyHistory(Sqlite.SqliteLocalMailStore.ProfileMailOutcomeHistoryCapture actual)
        {
            read.RequireCurrentOwnership(participant,store); actual.RequireConfiguredBodyStore(store,read,contentRegistry??throw new InvalidOperationException("The actual output is unbound."));
            lock(gate)
            {
                if(producer is not null||bodyHistory is not null||store.secretStore is null)throw new InvalidOperationException("The actual body receiver cannot be rebound.");
                bodyHistory=actual; bodyKeyRemaining=actual.BodyCredits.KeyBytes;bodyKeyReferences=actual.BodyCredits.KeyReferences;
                bodyCloseStart=new(TaskCreationOptions.RunContinuationsAsynchronously);
                bodyClose=CloseBodyAsync(); // Blocked cached actual key/physical retirement before provider/native factories.
                bodyLoan=new(read.RecordRetirementFailure);bodyLoan.Retain(physical);
                bodyReceiver=SupportedRestoreMailAssetOutcomeResource.CreateKeyReceiver(store.secretStore,store.encryptionKeyName,bodyLoan,ReserveBodyKey,read.RecordBodyFailure,read.RecordRetirementFailure);
                bodyLoan.Retain(bodyReceiver);
            }
        }
        private void ReserveBodyKey(long bytes,int references)
        {
            var charge=checked(bytes+(long)references*IntPtr.Size);
            lock(gate){if(bytes<0||references<0||charge>bodyKeyRemaining||references>bodyKeyReferences)throw new InvalidDataException("The prepaid body key slice is exhausted.");bodyKeyRemaining-=charge;bodyKeyReferences-=references;}
        }
        private async Task PrepareBodyKeyAsync(CancellationToken token)
        {
            var actual=bodyReceiver??throw new InvalidOperationException("The actual body receiver is absent.");
            await actual.ProduceAsync(token).ConfigureAwait(false);
            ReserveBodyKey(32,1);bodyKey=SupportedRestoreMailAssetOutcomeResource.DecodeActualKey(actual.Bytes);
            await bodyLoan!.RetireAsync(actual).ConfigureAwait(false);
        }
        internal byte[] BorrowBodyKey()
        {
            read.RequireCurrentOwnership(participant,store);
            if(bodyHistory is null||bodyKeyProducer is not { IsCompletedSuccessfully:true }||bodyCloseStart?.Task.IsCompleted==true||bodyKey is not { Length:32 })throw new InvalidOperationException("The actual body key is held.");
            return bodyKey;
        }
        private async Task CloseBodyAsync()
        {
            await bodyCloseStart!.Task.ConfigureAwait(false);Exception? first=null;
            try{await physical.DisposeAsync().ConfigureAwait(false);}catch(Exception error){first=error;read.RecordRetirementFailure(error);}
            if(bodyKeyProducer is not null)try{await bodyKeyProducer.ConfigureAwait(false);}catch{ /* Raw producer A is already held by the actual census read. */ }
            try{if(bodyLoan is not null)await bodyLoan.DisposeAsync().ConfigureAwait(false);}catch(Exception error){first??=error;read.RecordRetirementFailure(error);}
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
            if(bodyKey is not null)System.Security.Cryptography.CryptographicOperations.ZeroMemory(bodyKey);bodyKey=null;
        }
        internal ConfiguredManagedRootCensus(AttachmentBlobStore store, ProfileMutationReadLease read,
            IProfileMutationParticipant participant, ProfileManagedBlobSourceRead.CensusBudget budget)
        {
            this.store = store; this.read = read; this.participant = participant;
            physical = ProfileManagedBlobSourceRead.ReserveCensus(Path.GetFullPath(store.blobRoot), budget,
                read.RecordBodyFailure, read.RecordRetirementFailure);
        }

        internal void BindContentOutput(ProfileExportOutputRegistry registry, ProfileExportAssetLedger ledger)
        {
            read.RequireCurrentOwnership(participant, store); ledger.RequireOutputRegistry(registry);
            lock (gate)
            {
                if (producer is not null || contentRegistry is not null) throw new InvalidOperationException("Content admission is already bound or started.");
                contentRegistry = registry; contentLedger = ledger;
            }
        }
        public BorrowedManagedBlobContent ReserveBorrowedContent(ProfileManagedBlobSourceRead.CensusEntry exactEntry,
            FileStream exactFile, ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            long maximumPlaintextBytes, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actualRecord,
            long? expectedPlaintextLength = null, string? expectedPlaintextSha256 = null,bool requireHistoryCurrentFormat=false)
        {
            read.RequireCurrentOwnership(participant, store);
            var registry = contentRegistry ?? throw new InvalidOperationException("This census has no actual output binding.");
            (contentLedger ?? throw new InvalidOperationException("This census has no actual ledger binding.")).RequireOutputRegistry(registry);
            actualRecord.RequireRegistry(registry);
            if (actualRecord.Reference.Root != ProfileTransferAssetRootKind.ManagedMailboxBlob ||
                maximumPlaintextBytes < 0 || maximumPlaintextBytes > ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                expectedPlaintextLength is < 0 || expectedPlaintextLength > maximumPlaintextBytes ||
                expectedPlaintextSha256 is not null && (expectedPlaintextSha256.Length != 64 ||
                    !expectedPlaintextSha256.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
                throw new InvalidDataException("The actual Blob content comparison or output budget is invalid.");
            var actualInput = physical.ReserveBorrowedLeaf(exactEntry, exactFile, exactResources);
            var actual = new BorrowedManagedBlobContent(store, read, participant, exactEntry, exactFile, actualInput,
                actualRecord, maximumPlaintextBytes, expectedPlaintextLength, expectedPlaintextSha256,actualCensus:UsesSharedBodyKey?this:null,strictHistoryBody:requireHistoryCurrentFormat);
            lock (gate) contentAdmission = actual; // Strong exact receiver before fallible transitive retention.
            exactResources.Retain(actualRecord); exactResources.Retain(actual); // Before any content/record effect.
            return actual;
        }

        internal ProfileManagedBlobSourceRead.Census.BorrowedLeafRead ReserveStagingPlanningInput(
            ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources)
        {
            read.RequireCurrentOwnership(participant,store);
            (contentLedger ?? throw new InvalidOperationException("The actual census ledger is unbound.")).RequireOutputRegistry(
                contentRegistry ?? throw new InvalidOperationException("The actual census output is unbound."));
            return physical.ReserveBorrowedLeaf(entry,file,resources); // Exact live tuple, no pathname factory.
        }
        internal BorrowedManagedBlobContent ReserveBorrowedStagingContent(ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,
            ProfileManagedBlobSourceRead.Census.LeafResources resources,long maximum,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,CapturedStagingSourceBinding binding,long? expected,string? sha,bool requireHistoryCurrentFormat=false)
        {
            read.RequireCurrentOwnership(participant,store); binding.RequireActual(this,store,read,entry,file,resources,record);
            var registry=contentRegistry ?? throw new InvalidOperationException("The actual census output is unbound.");
            (contentLedger ?? throw new InvalidOperationException("The actual census ledger is unbound.")).RequireOutputRegistry(registry);
            record.RequireRegistry(registry);
            if (record.Reference.Root!=ProfileTransferAssetRootKind.ManagedMailboxBlob || maximum<0 || maximum>ProfileTransferEnvelopeLimits.MaximumPayloadBytes ||
                expected is <0 || expected>maximum || sha is not null && (sha.Length!=64 || !sha.All(static c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))) throw new InvalidDataException("Invalid actual staging comparison.");
            var input=binding.Input; input.RequireCurrent();
            var actual=new BorrowedManagedBlobContent(store,read,participant,entry,file,input,record,maximum,expected,sha,binding,this,resources,requireHistoryCurrentFormat);
            lock(gate) contentAdmission=actual; resources.Retain(record); resources.Retain(actual); return actual;
        }
        public Task<ProfileManagedBlobSourceRead.CensusObservation> RunAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> actualConsumer, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(actualConsumer); physical.RequireNotCurrentProducer();
            read.RequireCurrentOwnership(participant, store);
            lock (gate)
            {
                if (producer is not null) throw new InvalidOperationException("The configured census is single-use.");
                producer = read.RunRetainedAsync(participant, store,
                    () => RunActualAsync(actualConsumer, cancellationToken), cancellationToken);
                return producer;
            }
        }
        private async Task<ProfileManagedBlobSourceRead.CensusObservation> RunActualAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry, FileStream?, ProfileManagedBlobSourceRead.Census.LeafResources,
                CancellationToken, Task> actualConsumer, CancellationToken token)
        {
            Exception? first = null; ProfileManagedBlobSourceRead.CensusObservation? observed = null;
            try
            {
                if(bodyHistory is not null){bodyKeyProducer=PrepareBodyKeyAsync(token);await bodyKeyProducer.ConfigureAwait(false);}
                observed = await physical.RunAsync(actualConsumer, token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; read.RecordBodyFailure(error); }
            try { await physical.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) { read.RecordRetirementFailure(error); first ??= error; }
            if(bodyHistory is not null)try{await DisposeAsync().ConfigureAwait(false);}catch(Exception error){first??=error;read.RecordRetirementFailure(error);}
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return observed!;
        }
        // Joins only the concrete source's cached physical retirement. It never
        // disposes/joins the encompassing read, mutation domain or output registry.
        public void RequireNotCurrentProducer() => physical.RequireNotCurrentProducer();
        public ValueTask DisposeAsync()
        {
            if(bodyHistory is null||bodyCloseStart is null)return physical.DisposeAsync();
            physical.RequireNotCurrentProducer();lock(gate){bodyCloseStart.TrySetResult();return new(bodyClose!);}
        }
    }
}
