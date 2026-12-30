// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Both components are part of completionPayloadCredit, under its ORIGINAL
    // gate/cap. Flight retirement subtracts flight.Credit only. These loans
    // cannot be refunded by that reaper or by releasing an object reference.
    private CompletionEvidenceBinding? completionEvidenceBinding;
    private long completionEvidenceCredit;

    private readonly record struct CompletionEvidenceSha(ulong A,ulong B,ulong C,ulong D)
    {
        internal static CompletionEvidenceSha FromBytes(ReadOnlySpan<byte> value)
        {
            if(value.Length!=32)throw CompletionHeld();
            return new(BinaryPrimitives.ReadUInt64LittleEndian(value),BinaryPrimitives.ReadUInt64LittleEndian(value[8..]),
                BinaryPrimitives.ReadUInt64LittleEndian(value[16..]),BinaryPrimitives.ReadUInt64LittleEndian(value[24..]));
        }
        internal static CompletionEvidenceSha FromText(string value)
        {
            if(!MailCleaningCohortStorageFormat.IsHash(value))throw CompletionHeld();
            var bytes=Convert.FromHexString(value);
            try{return FromBytes(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
        }
    }

    // Stable128 DATA excludes an account-attempt nonce. A separately issued
    // nonce contributes8 to receipt source136 and is checked independently.
    private readonly record struct CompletionEvidenceSource(object Store,object Initialization,
        Guid Epoch,Guid Cohort,Guid Batch,Guid AccountIncarnation,Guid LocalGeneration,
        CompletionEvidenceSha Intent)
    {
        internal bool SameStable(CompletionEvidenceSource other)=>ReferenceEquals(Store,other.Store) &&
            ReferenceEquals(Initialization,other.Initialization) && Epoch==other.Epoch && Cohort==other.Cohort && Batch==other.Batch &&
            AccountIncarnation==other.AccountIncarnation && LocalGeneration==other.LocalGeneration && Intent==other.Intent;
    }
    private readonly record struct CompletionEvidenceLeg(long Ordinal,Guid MessageIncarnation,
        Guid Placement,Guid ReadId,Guid MoveId,CompletionEvidenceSha Payload,DateTimeOffset CreatedAt,
        MessageOperationKind Kind,MailSubscriptionCurrentActions Actions,MailSubscriptionCurrentActionLeg Leg,
        ClaimedProviderObservation Observation,int Terminal)
    {
        internal bool Queued=>ReadId!=Guid.Empty || MoveId!=Guid.Empty;
        internal bool SameExpected(CompletionEvidenceLeg other)=>Ordinal==other.Ordinal &&
            MessageIncarnation==other.MessageIncarnation && Placement==other.Placement &&
            ReadId==other.ReadId && MoveId==other.MoveId && Payload==other.Payload && CreatedAt.EqualsExact(other.CreatedAt) &&
            Kind==other.Kind && Actions==other.Actions && Leg==other.Leg;
    }

    private sealed class CompletionEvidenceObservation(CompletionEvidenceSource source,
        CompletionEvidenceLeg leg,object accountNonce)
    {
        internal readonly CompletionEvidenceSource Source=source;
        internal readonly CompletionEvidenceLeg Leg=leg;
        internal readonly object AccountNonce=accountNonce;
    }

    public OriginalSubscriptionCompletionNotificationBinding? TryBindOriginalSubscriptionCompletionNotifications(
        object actualNotificationOwner)
    {
        ArgumentNullException.ThrowIfNull(actualNotificationOwner);
        lock(sourceSnapshotGate)
        lock(selectedInitializationFlightGate)
        lock(completionGate)
        {
            if(completionEvidenceBinding is { } existing)
                return !existing.Closed && ReferenceEquals(existing.NotificationOwner,actualNotificationOwner)?existing:null;
            if(!RequiresOwnedClaimedCompletion || ProfileMutationParticipant is null || sourceStoreClosing || selectedInitializationClosing || completionClosing ||
                !initializedBacking || selectedInitializationFlight?.Producer is not {IsCompletedSuccessfully:true})return null;
            var price=MailSubscriptionCurrentActionsFormat.CompletionEvidenceOwnerWorkingCredit;
            if(price>MaximumCompletionPayloadCredit-completionPayloadCredit)return null;
            // The binding, sole128-slot array and readonly view are ALL below
            // this debit. No duplicate UI array or nominal support flag.
            completionPayloadCredit+=price;completionEvidenceCredit+=price;
            try{return completionEvidenceBinding=new(this,actualNotificationOwner,price);}
            catch{completionPayloadCredit-=price;completionEvidenceCredit-=price;throw;}
        }
    }

    private sealed class CompletionEvidenceBinding : OriginalSubscriptionCompletionNotificationBinding
    {
        internal readonly SqliteLocalMailStore NativeStore;
        internal readonly object NotificationOwner;
        private OriginalSubscriptionCompletionCoverage?[]? slots;
        private IReadOnlyList<OriginalSubscriptionCompletionCoverage?>? view;
        internal OriginalSubscriptionCompletionCoverage?[] Slots=>slots ?? throw CompletionHeld();
        internal readonly long OwnerCredit;
        internal bool Closed;
        internal int ScopeCount;
        internal CompletionEvidenceBinding(SqliteLocalMailStore store,object owner,long credit)
        {
            NativeStore=store;NotificationOwner=owner;OwnerCredit=credit;
            slots=new OriginalSubscriptionCompletionCoverage?[MailSubscriptionCurrentActionsFormat.MaximumCompletionEvidenceScopes];
            view=Array.AsReadOnly(slots);
        }
        public override IClaimedProviderCompletionStore Store=>NativeStore;
        public override IReadOnlyList<OriginalSubscriptionCompletionCoverage?> Scopes=>view ?? throw CompletionHeld();
        public override Task CloseAsync()
        {
            lock(NativeStore.completionGate)
            {
                if(Closed)return Task.CompletedTask;
                // This is pure optional-data retirement, not a provider Close
                // or a surrogate for an actual native/account task.
                if(ScopeCount!=0 || Slots.Any(static value=>value is not null) ||
                    NativeStore.completionEvidenceCredit!=OwnerCredit)throw CompletionHeld();
                Closed=true;Array.Clear(Slots);slots=null;view=null;
                NativeStore.completionPayloadCredit-=OwnerCredit;
                NativeStore.completionEvidenceCredit-=OwnerCredit;
                return Task.CompletedTask;
            }
        }
    }

    public OriginalSubscriptionCompletionCoverage? TryReserveOriginalSubscriptionCompletionCoverage(
        CleaningOperationBatchActiveIntent proposed,object actualNotificationOwner)
    {
        ArgumentNullException.ThrowIfNull(proposed);ArgumentNullException.ThrowIfNull(actualNotificationOwner);
        if(proposed.CurrentActionsPlan is not { } plan || plan.Link.MemberCount is <1 or >MailSubscriptionCurrentActionsFormat.MaximumRows ||
            !MailSubscriptionCurrentActionsFormat.IsActions(plan.Link.Actions))return null;
        var evidence=MailSubscriptionCurrentActionsFormat.CompletionEvidenceWorkingCredit(plan.Link.MemberCount,plan.Link.Actions);
        var measurement=MaximumQueuedOutboundPayloadBytes;
        CompletionEvidenceBinding binding;
        SelectedInitializationFlight initialization;
        lock(sourceSnapshotGate)
        lock(selectedInitializationFlightGate)
        lock(completionGate)
        {
            binding=completionEvidenceBinding ?? throw CompletionHeld();
            if(binding.Closed || !ReferenceEquals(binding.NotificationOwner,actualNotificationOwner) ||
                sourceStoreClosing || selectedInitializationClosing || completionClosing || !initializedBacking ||
                selectedInitializationFlight?.Producer is not {IsCompletedSuccessfully:true} ||
                binding.ScopeCount>=binding.Slots.Length || evidence+measurement>MaximumCompletionPayloadCredit-completionPayloadCredit)
                return null;
            initialization=selectedInitializationFlight;
            completionPayloadCredit+=evidence+measurement;completionEvidenceCredit+=evidence+measurement;
        }
        byte[]? encoded=null;CompletionEvidenceScope? result=null;
        try
        {
            // The original64MiB measurement loan predates its original model,
            // serializer/byte/SHA factories. The scope retains primitives only.
            var intent=OriginalCleaningBatchPolicy.SnapshotAndValidateCurrentActions(proposed);
            encoded=OriginalCleaningBatchJson.EncodeRetainedCurrentActionsIntent(intent);
            plan=intent.CurrentActionsPlan!;
            if(!MailSubscriptionCurrentActionsFormat.TryMeasureReadCompletionAndEvidenceFromIntent(
                encoded.Length,plan,out var guaranteedRead))return null;
            var hash=SHA256.HashData(encoded);
            try
            {
                var source=new CompletionEvidenceSource(this,initialization,
                    Guid.ParseExact(plan.SourceDatabaseEpoch,"N"),Guid.ParseExact(plan.Link.CohortId,"N"),
                    Guid.ParseExact(plan.Link.BatchId,"N"),Guid.ParseExact(plan.Scope.ExpectedAccountIncarnationId,"N"),
                    Guid.ParseExact(plan.Scope.ExpectedLocalAccountGeneration,"N"),CompletionEvidenceSha.FromBytes(hash));
                lock(completionGate)
                {
                    if(binding.Closed || !ReferenceEquals(initialization,selectedInitializationFlight))throw CompletionHeld();
                    // Optional E must not strand any already accepted scope's
                    // later original read. Keep the largest DERIVED future F
                    // plus all actual retained gate credit and exact temporary
                    // holders. Only THIS call's measurement is about to retire;
                    // never subtract another flight/read or a hypothetical loan.
                    var largestRead=guaranteedRead.RequiredFlightCredit;
                    for(var i=0;i<binding.Slots.Length;i++)
                        if(binding.Slots[i] is CompletionEvidenceScope live && !live.Retired && !live.Lost)
                            largestRead=Math.Max(largestRead,live.RequiredReadWorking);
                    var afterMeasurement=completionPayloadCredit-measurement;
                    var temporary=MailSubscriptionCurrentActionsFormat.CompletionEvidenceInvocationWorkingCredit+
                        MailSubscriptionCurrentActionsFormat.CompletionEvidenceAccountWorkingCredit;
                    if(afterMeasurement<0 || largestRead>MaximumCompletionPayloadCredit-afterMeasurement-temporary)
                        return null; // No optional scope; original mail remains available.
                    for(var i=0;i<binding.Slots.Length;i++)
                        if(binding.Slots[i] is CompletionEvidenceScope previous && previous.Source.Cohort==source.Cohort && previous.Source.Batch==source.Batch)
                            throw CompletionHeld();
                    var slot=Array.FindIndex(binding.Slots,static value=>value is null);
                    if(slot<0)throw CompletionHeld();
                    result=new CompletionEvidenceScope(this,binding,source,plan.Link.FirstOrdinal,plan.Link.MemberCount,
                        plan.Link.Actions,evidence,slot,guaranteedRead.RequiredFlightCredit);
                    binding.Slots[slot]=result;binding.ScopeCount++;
                }
            }
            finally{CryptographicOperations.ZeroMemory(hash);}
            return result;
        }
        finally
        {
            if(encoded is not null)CryptographicOperations.ZeroMemory(encoded);
            lock(completionGate)
            {
                var retired=measurement+(result is null?evidence:0);
                completionPayloadCredit-=retired;completionEvidenceCredit-=retired;
            }
        }
    }

    private sealed class CompletionEvidenceScope : OriginalSubscriptionCompletionCoverage
    {
        internal readonly SqliteLocalMailStore NativeStore;
        internal readonly CompletionEvidenceBinding Binding;
        internal readonly CompletionEvidenceSource Source;
        private CompletionEvidenceLeg[]? expected;
        private CompletionEvidenceObservation?[]? receipts;
        private byte[]? closedBits;
        internal CompletionEvidenceLeg[] Expected=>expected ?? throw CompletionHeld();
        internal CompletionEvidenceObservation?[] Receipts=>receipts ?? throw CompletionHeld();
        internal byte[] ClosedBits=>closedBits ?? throw CompletionHeld();
        internal readonly ProviderFinishedObservation AwaitingObservation,UnavailableObservation,NotApplicableObservation;
        internal readonly long FirstOrdinal,Credit,RequiredReadWorking;
        internal readonly int Rows,Slot,LegsPerRow;
        internal readonly MailSubscriptionCurrentActions Actions;
        internal int ExpectedCount,QueuedRows,Borrowers;
        internal long ReadCredit;
        internal CompletionEvidenceReadReturn? ReadReturn;
        internal ProviderFinishedObservation? Pending;
        internal bool SealingStarted,Sealed,Lost,Retired,ValidationStarted;
        internal CompletionEvidenceScope(SqliteLocalMailStore store,CompletionEvidenceBinding binding,
            CompletionEvidenceSource source,long first,int rows,MailSubscriptionCurrentActions actions,long credit,int slot,
            long requiredReadWorking)
        {
            NativeStore=store;Binding=binding;Source=source;FirstOrdinal=first;Rows=rows;Actions=actions;Credit=credit;Slot=slot;
            RequiredReadWorking=requiredReadWorking;
            LegsPerRow=MailSubscriptionCurrentActionsFormat.HasRead(actions)&&MailSubscriptionCurrentActionsFormat.HasMove(actions)?2:1;
            var count=checked(rows*LegsPerRow);
            expected=new CompletionEvidenceLeg[count];receipts=new CompletionEvidenceObservation?[count];closedBits=new byte[(count+7)/8];
            AwaitingObservation=new(this,OriginalSubscriptionCompletionDisposition.AwaitingOriginalClose,0,0,0,0);
            UnavailableObservation=new(this,OriginalSubscriptionCompletionDisposition.SourceUnavailable,0,0,0,0);
            NotApplicableObservation=new(this,OriginalSubscriptionCompletionDisposition.NotApplicable,0,0,0,0);
        }
        public override Guid CohortId=>Source.Cohort;
        public override Guid BatchId=>Source.Batch;
        public override int PlannedRows=>Rows;
        public override int PlannedLegs=>checked(Rows*LegsPerRow);
        public override bool MatchesProposed(CleaningOperationBatchActiveIntent proposed)=>proposed.CurrentActionsPlan is { } p &&
            Guid.TryParseExact(p.Link.CohortId,"N",out var cohort) && cohort==CohortId &&
            Guid.TryParseExact(p.Link.BatchId,"N",out var batch) && batch==BatchId && p.Link.FirstOrdinal==FirstOrdinal &&
            p.Link.MemberCount==Rows && p.Link.Actions==Actions;
        internal int Index(long ordinal,MailSubscriptionCurrentActionLeg leg)
        {
            if(ordinal<FirstOrdinal || ordinal-FirstOrdinal>=Rows ||
                leg==MailSubscriptionCurrentActionLeg.Read && !MailSubscriptionCurrentActionsFormat.HasRead(Actions) ||
                leg==MailSubscriptionCurrentActionLeg.Move && !MailSubscriptionCurrentActionsFormat.HasMove(Actions))throw CompletionHeld();
            return checked((int)(ordinal-FirstOrdinal)*LegsPerRow+(LegsPerRow==2 && leg==MailSubscriptionCurrentActionLeg.Move?1:0));
        }
        internal void RequireLive()
        {
            if(Retired || Lost || Binding.Closed || !ReferenceEquals(NativeStore.completionEvidenceBinding,Binding) ||
                !ReferenceEquals(Source.Initialization,NativeStore.selectedInitializationFlight))throw CompletionHeld();
        }
        internal bool IsClosed(int at)=>(ClosedBits[at/8]&(1<<(at%8)))!=0;
        internal void MarkClosed(int at)=>ClosedBits[at/8]|=checked((byte)(1<<(at%8)));
        public override Task SealExpectedSetAsync(CancellationToken token)=>NativeStore.SealCompletionEvidenceScopeAsync(this,token);
        public override OriginalSubscriptionProviderFinishedObservation? PendingObservation
        {get{lock(NativeStore.completionGate)return !Retired && !Lost && ReadReturn is null?Pending:null;}}
        public override ValueTask<OriginalSubscriptionProviderFinishedObservation> ObserveProviderFinishedAsync(CancellationToken token)=>
            NativeStore.ObserveCompletionEvidenceScopeAsync(this,token);
        public override Task RejectAsync()
        {
            lock(NativeStore.completionGate)
            {
                if(Retired)return Task.CompletedTask;
                if(Borrowers!=0 || ReadCredit!=0 || ReadReturn is not null)throw CompletionHeld();
                if(!ReferenceEquals(Binding.Slots[Slot],this))throw CompletionHeld();
                // No observable mail/queue/file/native outcome is modified.
                Retired=true;Array.Clear(Expected);Array.Clear(Receipts);Array.Clear(ClosedBits);
                expected=null;receipts=null;closedBits=null;Pending=null;
                Binding.Slots[Slot]=null;Binding.ScopeCount--;
                NativeStore.completionPayloadCredit-=Credit;NativeStore.completionEvidenceCredit-=Credit;
                return Task.CompletedTask;
            }
        }
    }

    private void RequireCompletionCoverageIntent(CompletionEvidenceScope scope,CleaningOperationBatchActiveIntent intent,ReadOnlySpan<byte> encoded)
    {
        lock(completionGate)
        {
            scope.RequireLive();
            if(!ReferenceEquals(scope.NativeStore,this) || !scope.MatchesProposed(intent))throw CompletionHeld();
        }
        var hash=SHA256.HashData(encoded);
        try{if(CompletionEvidenceSha.FromBytes(hash)!=scope.Source.Intent)throw CompletionHeld();}
        finally{CryptographicOperations.ZeroMemory(hash);}
    }
}
