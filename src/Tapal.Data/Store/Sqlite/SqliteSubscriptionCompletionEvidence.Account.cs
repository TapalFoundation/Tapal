// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private struct CompletionEvidenceOrigin(CompletionEvidenceScope scope,CompletionEvidenceLeg leg,object nonce)
    {
        internal readonly CompletionEvidenceScope Scope=scope;
        internal readonly CompletionEvidenceLeg Leg=leg;
        internal readonly object Nonce=nonce;
        internal bool Taken;
    }

    private async Task<bool> DeferUnsealedCompletionEvidenceAsync(SqliteConnection connection,SqliteTransaction transaction,
        CompletionEvidenceAccountContext capture,string accountId)
    {
        for(var i=0;i<capture.Invocation.Binding.Slots.Length;i++)
        {
            CompletionEvidenceScope? scope;
            lock(completionGate)
            {
                scope=capture.Invocation.Binding.Slots[i] as CompletionEvidenceScope;
                if(scope is null || scope.Retired || scope.Lost || scope.Sealed)continue;
            }
            // SAME original claim transaction/64MiB preclaim loan. Read only:
            // defer before ClaimPending can write processing. No waiting here.
            if(await ScalarAsync<long>(connection,"""
                SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohorts
                    WHERE id=$parent COLLATE BINARY AND owner_account_id=$account COLLATE BINARY
                    AND row_action_format=2 AND phase!='ImportedInert');
                """,CancellationToken.None,transaction,("$parent",scope.CohortId.ToString("N")),("$account",accountId)).ConfigureAwait(false)==1)
                return true;
        }
        return false;
    }

    private void CaptureCompletionEvidenceOrigin(CompletionFlight owner,QueuedMailOperation claim)
    {
        if(owner.CompletionCapture is not { } capture || claim.SubscriptionCurrentActions is not { } origin)return;
        CompletionEvidenceScope? matched=null;CompletionEvidenceLeg expected=default;
        lock(completionGate)
        {
            if(!capture.BodyOpen || capture.Owner is null || !ReferenceEquals(capture.Invocation.NativeStore,this))throw CompletionHeld();
            for(var i=0;i<capture.Invocation.Binding.Slots.Length;i++)
                if(capture.Invocation.Binding.Slots[i] is CompletionEvidenceScope scope && !scope.Retired && !scope.Lost &&
                    Guid.TryParseExact(origin.CohortId,"N",out var cohort) && scope.CohortId==cohort &&
                    Guid.TryParseExact(origin.BatchId,"N",out var batch) && scope.BatchId==batch)
                {
                    scope.RequireLive();
                    if(!scope.Sealed)throw CompletionHeld();
                    var at=scope.Index(origin.MemberOrdinal,origin.Leg);expected=scope.Expected[at];
                    if(!expected.Queued || scope.Receipts[at] is not null || scope.IsClosed(at) || expected.Kind!=claim.Kind ||
                        expected.Actions!=origin.Actions || !expected.CreatedAt.EqualsExact(claim.CreatedAt) ||
                        claim.CreationIdentity is not { } writer ||
                        !Guid.TryParseExact(writer.AccountIncarnationId,"N",out var incarnation) || incarnation!=scope.Source.AccountIncarnation)
                        throw CompletionHeld();
                    matched=scope;break;
                }
        }
        if(matched is null)return; // No optional purpose for old independent work.
        // Original claim's preclaim loan still exists and payload<=64KiB was
        // admitted BEFORE these bytes/hash factories; no E/flight refund here.
        var payload=StrictReplayPayloadEncoding.GetBytes(claim.SerializedPayload);
        try
        {
            var hash=SHA256.HashData(payload);
            try{if(CompletionEvidenceSha.FromBytes(hash)!=expected.Payload)throw CompletionHeld();}
            finally{CryptographicOperations.ZeroMemory(hash);}
        }
        finally{CryptographicOperations.ZeroMemory(payload);}
        lock(completionGate)
        {
            matched.RequireLive();
            if(owner.ProviderStarted || owner.CompletionEvidence is not null)throw CompletionHeld();
            matched.Borrowers++;
            owner.CompletionEvidence=new(matched,expected,capture.AccountNonce);
        }
    }

    private void ObserveClosedCompletionEvidence(CompletionEvidenceAccountContext capture,
        ClaimedProviderCompletionOperation operation)
    {
        // Deliberately NOT OwnsClaimedCompletionOperation: its original reaper
        // removes clean owners and subtracts ONLY flight.Credit before Take.
        if(operation is not ReplayCompletionOperation replay || !ReferenceEquals(replay.Owner.Store,this) ||
            !ReferenceEquals(replay.Owner.CompletionCapture,capture))throw CompletionHeld();
        var owner=replay.Owner;
        if(owner.FirstFailure is { } actualFailure)capture.RecordBodyFailure(actualFailure);
        lock(completionGate)
        {
            if(owner.CompletionEvidence is not { } origin)return;
            if(origin.Taken)throw CompletionHeld();
            origin.Taken=true;owner.CompletionEvidence=origin;
            var scope=origin.Scope;
            if(owner.Close is not {IsCompletedSuccessfully:true})
            {scope.Lost=true;return;} // Genuine unresolved Close keeps its E borrow.
            var clean=owner.Producer is {IsCompletedSuccessfully:true} && owner.FirstFailure is null &&
                owner.RetirementFailure is null && !owner.BodyFailed && owner.TerminalCommitted &&
                owner.ActualProvider is {IsCompletedSuccessfully:true} &&
                (owner.ActualCommand is null || owner.ActualCommand.IsCompletedSuccessfully) &&
                (owner.OtherCommand is null || owner.OtherCommand.IsCompletedSuccessfully);
            var read=origin.Leg.Leg==MailSubscriptionCurrentActionLeg.Read;
            clean&=read
                ? owner.TerminalDisposition=="completed" && owner.SubscriptionReadRetirementCommitted &&
                    owner.SubscriptionReadRetirementSettled && owner.SubscriptionReadObservation is
                        MailSubscriptionReadProviderObservation.Acknowledged or MailSubscriptionReadProviderObservation.PresentRead
                : owner.TerminalDisposition is "completed" or "move" && owner.Observation is
                    ClaimedProviderObservation.Acknowledged or ClaimedProviderObservation.RecoveredApplied or ClaimedProviderObservation.MoveResponse;
            if(!clean)
            {scope.Lost=true;if(scope.Borrowers<=0)throw CompletionHeld();scope.Borrowers--;return;}
            scope.RequireLive();
            var at=scope.Index(origin.Leg.Ordinal,origin.Leg.Leg);
            if(scope.Receipts[at] is not null || !origin.Leg.SameExpected(scope.Expected[at]))throw CompletionHeld();
            var observed=origin.Leg with {Observation=owner.Observation,Terminal=owner.TerminalDisposition=="move"?2:1};
            // One opaque object, prepaid in full E before provider entry. It
            // retains primitives+private nonce, never the flight/Task/lease.
            scope.Receipts[at]=new(scope.Source,observed,origin.Nonce);
        }
    }

    public OriginalSubscriptionCompletionInvocation? CreateOriginalSubscriptionCompletionInvocation(
        object actualNotificationOwner,IReadOnlyList<OriginalSubscriptionCompletionCoverage?> scopes)
    {
        ArgumentNullException.ThrowIfNull(actualNotificationOwner);ArgumentNullException.ThrowIfNull(scopes);
        lock(completionGate)
        {
            var binding=completionEvidenceBinding;
            if(binding is null || binding.Closed || !ReferenceEquals(binding.NotificationOwner,actualNotificationOwner) ||
                !ReferenceEquals(binding.Scopes,scopes) || binding.ScopeCount==0)return null;
            // Short-lived invocation may contribute0legs; do not pretend
            // repeated empty attempts are prepaid cumulative E occurrences.
            var price=MailSubscriptionCurrentActionsFormat.CompletionEvidenceInvocationWorkingCredit;
            if(price>MaximumCompletionPayloadCredit-completionPayloadCredit)return null;
            completionPayloadCredit+=price;completionEvidenceCredit+=price;
            try{return new CompletionEvidenceInvocation(this,binding,price);}
            catch{completionPayloadCredit-=price;completionEvidenceCredit-=price;throw;}
        }
    }

    private sealed class CompletionEvidenceInvocation(SqliteLocalMailStore store,CompletionEvidenceBinding binding,long credit)
        : OriginalSubscriptionCompletionInvocation
    {
        internal readonly SqliteLocalMailStore NativeStore=store;
        internal readonly CompletionEvidenceBinding Binding=binding;
        internal CompletionEvidenceAccountBatch? Head;
        // The SAME invocation retains its one sequential account return until
        // actual take/rejection. A genuine failed close cannot orphan its loan
        // or drop the exact failed handle behind a numeric counter.
        internal object? CurrentReturn;
        internal int ActiveAccounts;
        internal bool Closed;
        private bool creditRetired;
        public override OriginalSubscriptionAccountReturn<T> StartAccountReturn<T>(ProviderAccountWriterLease owner,
            string accountId,Func<OriginalSubscriptionAccountCaptureContext,CancellationToken,Task<T>> body,CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(owner);ArgumentNullException.ThrowIfNull(body);
            owner.RequireOwner(NativeStore.AccountWriter,accountId);token.ThrowIfCancellationRequested();
            CompletionEvidenceAccountReturn<T> result;
            lock(NativeStore.completionGate)
            {
                if(Closed || Binding.Closed || ActiveAccounts!=0 || CurrentReturn is not null || NativeStore.completionClosing ||
                    !ReferenceEquals(NativeStore.completionEvidenceBinding,Binding))throw CompletionHeld();
                var price=MailSubscriptionCurrentActionsFormat.CompletionEvidenceAccountWorkingCredit;
                if(price>MaximumCompletionPayloadCredit-NativeStore.completionPayloadCredit)throw CompletionHeld();
                NativeStore.completionPayloadCredit+=price;NativeStore.completionEvidenceCredit+=price;ActiveAccounts++;
                try{result=new CompletionEvidenceAccountReturn<T>(this,owner,accountId,price);CurrentReturn=result;}
                catch{ActiveAccounts--;NativeStore.completionPayloadCredit-=price;NativeStore.completionEvidenceCredit-=price;throw;}
            }
            // Do not invoke original account/user callbacks under any native
            // monitor or invert its source->initialization->completion order.
            try{result.Start(body,token);return result;}
            catch(Exception first)
            {
                // Only an unpublished original body may be abandoned. An
                // entered/uncertain body keeps its actual handle and loan.
                try{result.AbandonUnentered();}
                catch(Exception later)
                {ExceptionDispatchInfo.Capture(OriginalSubscriptionAccountCaptureContext.AppendFailure(first,later)).Throw();}
                throw;
            }
        }
        internal void Append(CompletionEvidenceAccountBatch batch)
        {
            lock(NativeStore.completionGate)
            {
                if(Closed || !ReferenceEquals(batch.NativeStore,NativeStore) || !ReferenceEquals(batch.Binding,Binding))throw CompletionHeld();
                batch.Next=Head;Head=batch;
            }
        }
        public override Task AcceptAsync(object actualNotificationOwner,CancellationToken token)
        {
            if(!ReferenceEquals(Binding.NotificationOwner,actualNotificationOwner))throw CompletionHeld();
            lock(NativeStore.completionGate)
            {
                if(creditRetired)return Task.CompletedTask;
                if(Closed || ActiveAccounts!=0)throw CompletionHeld();
                Closed=true;
            }
            return AcceptCoreAsync(actualNotificationOwner,token);
        }
        private async Task AcceptCoreAsync(object actualNotificationOwner,CancellationToken token)
        {
            // No native/actor await while a completion monitor is held. Nodes
            // remain in this exact invocation if any later acceptance fails.
            while(Head is { } batch)
            {
                await batch.AcceptAsync(actualNotificationOwner,token).ConfigureAwait(false);
                lock(NativeStore.completionGate)
                {
                    if(!ReferenceEquals(Head,batch))throw CompletionHeld();
                    Head=batch.Next;batch.Next=null;batch.RetireAfterUnlink();
                }
            }
            RetireWorking();
        }
        public override Task RejectAsync()
        {
            lock(NativeStore.completionGate)
            {
                if(creditRetired)return Task.CompletedTask;
                if(ActiveAccounts!=0)throw CompletionHeld();Closed=true;
            }
            return RejectCoreAsync();
        }
        private async Task RejectCoreAsync()
        {
            while(Head is { } batch)
            {
                await batch.RejectAsync().ConfigureAwait(false);
                lock(NativeStore.completionGate)
                {
                    if(!ReferenceEquals(Head,batch))throw CompletionHeld();
                    Head=batch.Next;batch.Next=null;batch.RetireAfterUnlink();
                }
            }
            RetireWorking();
        }
        private void RetireWorking()
        {
            lock(NativeStore.completionGate)
            {
                if(creditRetired)return;
                if(ActiveAccounts!=0 || Head is not null)throw CompletionHeld();
                creditRetired=true;NativeStore.completionPayloadCredit-=credit;NativeStore.completionEvidenceCredit-=credit;
            }
        }
    }

    private sealed class CompletionEvidenceAccountReturn<T> : OriginalSubscriptionAccountReturn<T> where T : class
    {
        private readonly CompletionEvidenceInvocation invocation;
        private ProviderAccountWriterLease? owner;
        private readonly string accountId;
        private readonly CompletionEvidenceAccountContext context;
        private Task<T>? producer;
        private readonly TaskCompletionSource begin=new();
        private OriginalNotificationRetirement? prepared;
        private readonly long credit;
        private bool resultTaken,evidenceTaken,bodyOpen,retirementKnown,workingRetirementKnown;
        internal CompletionEvidenceAccountReturn(CompletionEvidenceInvocation invocation,ProviderAccountWriterLease owner,
            string accountId,long credit)
        {
            this.invocation=invocation;this.owner=owner;this.accountId=accountId;this.credit=credit;
            context=new(invocation,owner,accountId);
        }
        internal void Start(Func<OriginalSubscriptionAccountCaptureContext,CancellationToken,Task<T>> body,CancellationToken token)
        {
            prepared=(owner ?? throw CompletionHeld()).PrepareOriginalNotificationRetirement(invocation.NativeStore.AccountWriter,accountId);
            producer=RunAsync(body,token); // Actual task bound BEFORE callback.
            begin.TrySetResult(); // Outside all native monitors; original caller.
        }
        internal void AbandonUnentered()
        {
            if(producer is not null || bodyOpen || begin.Task.IsCompleted)throw CompletionHeld();
            // Never disarm another account's prepared observation, and never
            // call an owner lock beneath the native completion monitor.
            if(prepared is { } original)(owner ?? throw CompletionHeld()).CancelOriginalNotificationPreparation(original);
            lock(invocation.NativeStore.completionGate)
            {
                if(producer is not null || bodyOpen || begin.Task.IsCompleted)throw CompletionHeld();
                evidenceTaken=true;ReleaseWorking();
            }
        }
        private async Task<T> RunAsync(Func<OriginalSubscriptionAccountCaptureContext,CancellationToken,Task<T>> body,CancellationToken token)
        {
            await begin.Task.ConfigureAwait(false);
            T value=default!;Exception? first=null;
            try
            {
                bodyOpen=true;context.BodyOpen=true;
                var actual=body(context,token) ?? throw CompletionHeld();
                value=await actual.ConfigureAwait(false);
            }
            catch(Exception error){first=error;context.RecordBodyFailure(error);}
            finally{bodyOpen=false;context.BodyOpen=false;}
            try
            {
                await (owner ?? throw CompletionHeld()).DisposeOriginalNotificationReturnAsync(
                    invocation.NativeStore.AccountWriter,accountId).ConfigureAwait(false);
                owner.RequireOriginalCompletionRetired(invocation.NativeStore.AccountWriter,accountId);
                retirementKnown=true;
            }
            catch(Exception cleanup)
            {
                context.RecordBodyFailure(cleanup);
                first=OriginalSubscriptionAccountCaptureContext.AppendFailure(first??context.FirstFailure,cleanup);
            }
            finally
            {
                try{workingRetirementKnown=owner?.HasReturnedOriginalCompletionWorkingRetirement(invocation.NativeStore.AccountWriter,accountId)==true;}
                catch(Exception observationFailure)
                {
                    context.RecordBodyFailure(observationFailure);
                    first=OriginalSubscriptionAccountCaptureContext.AppendFailure(first??context.FirstFailure,observationFailure);
                }
                context.Owner=null;
            }
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();
            return value;
        }
        public override Task<T> TakeResultAsync()
        {
            lock(invocation.NativeStore.completionGate)
            {
                if(resultTaken || producer is null)throw CompletionHeld();
                resultTaken=true;return producer;
            }
        }
        public override OriginalSubscriptionClosedAccountBatch? TakeClosedEvidence()
        {
            lock(invocation.NativeStore.completionGate)
            {
                if(!resultTaken || evidenceTaken || bodyOpen || producer is not {IsCompletedSuccessfully:true} ||
                    !retirementKnown)throw CompletionHeld();
                evidenceTaken=true;
                var count=context.ReleaseReturnedBorrowers(positive:context.FirstFailure is null);
                if(context.FirstFailure is not null){ReleaseWorking();return null;}
                CompletionEvidenceAccountBatch? batch=null;
                if(count>0)
                {
                    batch=new(invocation.NativeStore,invocation.Binding,context.AccountNonce,count);
                    invocation.Append(batch); // Original custody BEFORE borrowed return.
                }
                ReleaseWorking();return batch;
            }
        }
        public override Task RejectAsync()
        {
            lock(invocation.NativeStore.completionGate)
            {
                if(evidenceTaken)return Task.CompletedTask;
                if(bodyOpen || producer is not {IsCompleted:true} || !workingRetirementKnown)throw CompletionHeld();
                evidenceTaken=true;context.ReleaseReturnedBorrowers(positive:false);ReleaseWorking();return Task.CompletedTask;
            }
        }
        private void ReleaseWorking()
        {
            // Actual original body+lease full return has been consumed, never
            // an arbitrary supplied successful Task or a garbage collection.
            if(!ReferenceEquals(invocation.CurrentReturn,this))throw CompletionHeld();
            producer=null;owner=null;prepared=null;context.FirstFailure=null;invocation.CurrentReturn=null;invocation.ActiveAccounts--;
            invocation.NativeStore.completionPayloadCredit-=credit;
            invocation.NativeStore.completionEvidenceCredit-=credit;
        }
    }

    private sealed class CompletionEvidenceAccountContext(CompletionEvidenceInvocation invocation,
        ProviderAccountWriterLease owner,string accountId) : OriginalSubscriptionAccountCaptureContext
    {
        internal readonly CompletionEvidenceInvocation Invocation=invocation;
        internal ProviderAccountWriterLease? Owner=owner;
        internal readonly string AccountId=accountId;
        internal readonly object AccountNonce=new();
        internal bool BodyOpen;
        internal Exception? FirstFailure;
        public override void RecordBodyFailure(Exception error)
        {ArgumentNullException.ThrowIfNull(error);lock(Invocation.NativeStore.completionGate)FirstFailure??=error;}
        public override ClaimedProviderCompletionOperation StartNextClaimedReplay(IClaimedProviderCompletionStore actualStore,
            string actualAccount,string leaseOwner,OperationReplayLeaseOptions options,
            IRetainedQueueCreationIdentityIssuer issuer,object accountOwner,
            Func<ClaimedProviderCompletionContext,CancellationToken,Task> body,CancellationToken token)
        {
            if(!BodyOpen || Owner is null || actualAccount!=AccountId || !ReferenceEquals(actualStore,Invocation.NativeStore) ||
                !ReferenceEquals(accountOwner,Owner))throw CompletionHeld();
            Owner.RequireOwner(Invocation.NativeStore.AccountWriter,AccountId);
            return Invocation.NativeStore.StartClaimedReplayCore(actualAccount,leaseOwner,options,issuer,accountOwner,body,token,null,null,this);
        }
        public override void ObserveClosedOperation(ClaimedProviderCompletionOperation operation)=>
            Invocation.NativeStore.ObserveClosedCompletionEvidence(this,operation);
        internal int ReleaseReturnedBorrowers(bool positive)
        {
            var count=0;
            foreach(var value in Invocation.Binding.Slots)
                if(value is CompletionEvidenceScope scope)
                    for(var at=0;at<scope.Receipts.Length;at++)
                        if(scope.Receipts[at] is { } receipt && ReferenceEquals(receipt.AccountNonce,AccountNonce))
                        {
                            if(scope.Borrowers<=0)throw CompletionHeld();
                            count++;
                            if(!positive){scope.Borrowers--;scope.Lost=true;scope.Receipts[at]=null;}
                            // Positive return TRANSFERS this exact E borrow
                            // to its pending AccountBatch until actual settle.
                        }
            return count;
        }
    }

    private sealed class CompletionEvidenceAccountBatch(SqliteLocalMailStore store,CompletionEvidenceBinding binding,
        object nonce,int count) : OriginalSubscriptionClosedAccountBatch
    {
        internal readonly SqliteLocalMailStore NativeStore=store;
        internal readonly CompletionEvidenceBinding Binding=binding;
        private readonly object nonce=nonce;
        internal CompletionEvidenceAccountBatch? Next;
        private readonly int count=count;
        private bool decided,accepted,retired;
        public override int ClosedLegCount=>count;
        internal override Task AcceptAsync(object actualNotificationOwner,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock(NativeStore.completionGate)
            {
                if(decided){if(!accepted)throw CompletionHeld();return Task.CompletedTask;}
                if(Binding.Closed || !ReferenceEquals(Binding.NotificationOwner,actualNotificationOwner))throw CompletionHeld();
                var observed=0;
                foreach(var value in Binding.Slots)
                    if(value is CompletionEvidenceScope scope)
                        for(var at=0;at<scope.Receipts.Length;at++)
                            if(scope.Receipts[at] is { } receipt && ReferenceEquals(receipt.AccountNonce,nonce))
                            {
                                scope.RequireLive();
                                if(!scope.Sealed || !receipt.Source.SameStable(scope.Source) || !receipt.Leg.SameExpected(scope.Expected[at]))throw CompletionHeld();
                                observed++;
                            }
                if(observed!=count)throw CompletionHeld();
                // Validate the whole actual envelope before changing any bit.
                foreach(var value in Binding.Slots)
                    if(value is CompletionEvidenceScope scope)
                        for(var at=0;at<scope.Receipts.Length;at++)
                            if(scope.Receipts[at] is { } receipt && ReferenceEquals(receipt.AccountNonce,nonce))
                            scope.MarkClosed(at);
                decided=true;accepted=true;return Task.CompletedTask;
            }
        }
        internal override Task RejectAsync()
        {
            lock(NativeStore.completionGate)
            {if(!decided){decided=true;accepted=false;}return Task.CompletedTask;}
        }
        internal void RetireAfterUnlink()
        {
            // Caller holds the SAME gate and has removed the actual Head node.
            // The E borrow survives account return AND this decision boundary.
            if(retired)return;
            if(!decided || Next is not null)throw CompletionHeld();
            var observed=0;
            foreach(var value in Binding.Slots)
                if(value is CompletionEvidenceScope scope)
                    for(var at=0;at<scope.Receipts.Length;at++)
                        if(scope.Receipts[at] is { } receipt && ReferenceEquals(receipt.AccountNonce,nonce))
                        {
                            if(scope.Borrowers<=0)throw CompletionHeld();
                            scope.Borrowers--;observed++;
                            if(!accepted){scope.Lost=true;scope.Receipts[at]=null;}
                        }
            if(observed!=count)throw CompletionHeld();
            retired=true;
        }
    }
}
