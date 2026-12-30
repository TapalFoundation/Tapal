// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Only the original generic transaction finally supplies this diagnostic.
    // It releases modeled read working after a clean negative body result;
    // it cannot create provider evidence or certify a different operation.
    private sealed class OriginalReadRetirementObservation
    {
        internal bool Entered,Returned,WorkingRetirementKnown;
        private ProfileOwnedDatabaseLease? lease;
        internal Task? ActualRead;
        internal void Enter()=>Entered=true;
        internal void Bind(ProfileOwnedDatabaseLease actualLease)
        {lease=actualLease;actualLease.PrepareOriginalNotificationReadRetirement();}
        internal Task JoinActualProducerAsync()=>lease is { } actual
            ?actual.JoinOriginalNotificationReadRetirementAsync():Task.CompletedTask;
        internal void Observe(ProfileOwnedDatabaseLease? actualLease,bool outerCleanupKnown)
        {Returned=true;WorkingRetirementKnown=ReferenceEquals(lease,actualLease) && outerCleanupKnown && actualLease?.HasReturnedOriginalReadRetirement==true;}
        internal void Clear(){lease=null;ActualRead=null;}
    }

    private sealed class CompletionEvidenceReadReturn(CompletionEvidenceScope scope)
    {
        internal readonly OriginalReadRetirementObservation Retirement=new();
        internal Task<OriginalSubscriptionProviderFinishedObservation>? Producer;
        internal async Task<OriginalSubscriptionProviderFinishedObservation> ConsumeAsync()
        {
            Task<OriginalSubscriptionProviderFinishedObservation>? actual=Producer ?? throw CompletionHeld();
            OriginalSubscriptionProviderFinishedObservation? result=null;Exception? first=null;
            try{result=await actual.ConfigureAwait(false);}catch(Exception error){first=error;}
            try
            {
                if(!Retirement.Entered || Retirement.Returned && Retirement.WorkingRetirementKnown)
                {
                    // Actual native producer returned. Drop actual large-task/
                    // lease references before retiring only its working loan.
                    actual=null;Producer=null;Retirement.Clear();
                    lock(scope.NativeStore.completionGate)
                    {
                        if(!ReferenceEquals(scope.ReadReturn,this))throw CompletionHeld();
                        scope.ReadReturn=null;
                        scope.NativeStore.completionPayloadCredit-=scope.ReadCredit;
                        scope.NativeStore.completionEvidenceCredit-=scope.ReadCredit;
                        scope.ReadCredit=0;scope.Borrowers--;
                    }
                }
                // Otherwise this SAME scope still owns Producer+ActualRead+
                // exact lease/observer and its real working debt, not a counter.
            }
            catch(Exception later){first=OriginalSubscriptionAccountCaptureContext.AppendFailure(first,later);}
            if(first is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw CompletionHeld();
        }
    }

    private sealed class ProviderFinishedObservation(CompletionEvidenceScope scope,
        OriginalSubscriptionCompletionDisposition disposition,int messages,int queued,int reads,int moves)
        : OriginalSubscriptionProviderFinishedObservation
    {
        public override OriginalSubscriptionCompletionCoverage Coverage=>scope;
        public override OriginalSubscriptionCompletionDisposition Disposition=>disposition;
        public override Guid SourceDatabaseEpoch=>scope.Source.Epoch;
        public override Guid AccountIncarnationId=>scope.Source.AccountIncarnation;
        public override Guid LocalAccountGeneration=>scope.Source.LocalGeneration;
        public override int MessageCount=>messages;
        public override int QueuedLegCount=>queued;
        public override int ClosedReadLegCount=>reads;
        public override int ClosedMoveLegCount=>moves;
    }

    private Task SealCompletionEvidenceScopeAsync(CompletionEvidenceScope scope,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock(completionGate)
        {
            scope.RequireLive();
            if(scope.Sealed)return Task.CompletedTask;
            if(scope.SealingStarted)throw CompletionHeld();
        }
        return StartCompletionEvidenceSnapshot(scope,seal:true,token);
    }

    private ValueTask<OriginalSubscriptionProviderFinishedObservation> ObserveCompletionEvidenceScopeAsync(
        CompletionEvidenceScope scope,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock(completionGate)
        {
            if(scope.Retired || scope.Lost)return new(scope.UnavailableObservation);
            scope.RequireLive();
            if(!scope.Sealed)return new(scope.AwaitingObservation);
            if(scope.ExpectedCount==0)return new(scope.NotApplicableObservation);
            for(var at=0;at<scope.Expected.Length;at++)
                if(scope.Expected[at].Queued && !scope.IsClosed(at))return new(scope.AwaitingObservation);
            if(scope.ValidationStarted)return new(scope.UnavailableObservation);
        }
        return new(StartCompletionEvidenceSnapshot(scope,seal:false,token));
    }

    private Task<OriginalSubscriptionProviderFinishedObservation> StartCompletionEvidenceSnapshot(
        CompletionEvidenceScope scope,bool seal,CancellationToken token)
    {
        lock(sourceSnapshotGate)
        lock(selectedInitializationFlightGate)
        lock(completionGate)
        {
            scope.RequireLive();
            if(sourceStoreClosing || selectedInitializationClosing || completionClosing || scope.ReadCredit!=0 ||
                MaximumQueuedOutboundPayloadBytes>MaximumCompletionPayloadCredit-completionPayloadCredit)throw CompletionHeld();
            if(seal)
            {if(scope.SealingStarted)throw CompletionHeld();scope.SealingStarted=true;}
            else
            {if(scope.ValidationStarted)throw CompletionHeld();scope.ValidationStarted=true;}
            scope.ReadCredit=MaximumQueuedOutboundPayloadBytes;scope.Borrowers++;
            completionPayloadCredit+=scope.ReadCredit;completionEvidenceCredit+=scope.ReadCredit;
        }
        // Real gate loan predates frame/observer/async factories. The SAME
        // scope retains their exact handles through a genuine unknown close.
        CompletionEvidenceReadReturn? returned=null;
        try
        {
            returned=new(scope);
            lock(completionGate)scope.ReadReturn=returned;
            returned.Producer=RunCompletionEvidenceSnapshotAsync(scope,seal,token,returned.Retirement);
            return returned.ConsumeAsync();
        }
        catch
        {
            // Refund only genuine no-entry; an actual/scheduled producer is
            // kept on this exact frame for close/rejection review.
            if(returned is null || returned.Producer is null && !returned.Retirement.Entered && returned.Retirement.ActualRead is null)
                lock(completionGate)
                {
                    scope.ReadReturn=null;completionPayloadCredit-=scope.ReadCredit;completionEvidenceCredit-=scope.ReadCredit;
                    scope.ReadCredit=0;scope.Borrowers--;
                }
            throw;
        }
    }

    private async Task<OriginalSubscriptionProviderFinishedObservation> RunCompletionEvidenceSnapshotAsync(
        CompletionEvidenceScope scope,bool seal,CancellationToken token,OriginalReadRetirementObservation retirement)
    {
        try
        {
            var measured=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget with
                {MaximumWorkingBytes=MaximumQueuedOutboundPayloadBytes});
            var actualRead=RunFrozenCleaningReadAsync(async(connection,transaction,epoch,initial,cancellation)=>
            {
                var cohort=scope.CohortId.ToString("N");var batch=scope.BatchId.ToString("N");
                var shape=(SubscriptionReadCompletionMeasure)await ReadFrozenCleaningBatchVariantAsync(connection,transaction,
                    cohort,batch,initial,MailSubscriptionCurrentActionsFormat.RowActionFormat,cancellation,
                    measureCompletionWorking:true).ConfigureAwait(false);
                if(!MailSubscriptionCurrentActionsFormat.TryMeasureReadCompletionWorking(shape.IntentBytes,shape.IntentTokens,
                    shape.ReceiptBytes,shape.ReceiptTokens,checked((int)shape.Rows),
                    MailSubscriptionCurrentActionsFormat.MaximumReadCompletionPayloadBytes,out var working))throw CompletionHeld();
                lock(completionGate)
                {
                    scope.RequireLive();
                    var retained=Math.Max(scope.ReadCredit,working.RequiredFlightCredit);var extra=retained-scope.ReadCredit;
                    if(extra>MaximumCompletionPayloadCredit-completionPayloadCredit)throw CompletionHeld();
                    completionPayloadCredit+=extra;completionEvidenceCredit+=extra;scope.ReadCredit=retained;
                }
                var funded=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget with
                    {MaximumWorkingBytes=scope.ReadCredit});
                if(!funded.Charge(workingBytes:initial.WorkingBytes+32768))throw CompletionHeld();
                var bound=new SubscriptionReadCompletionWorking(cohort,batch,working);
                var child=(OriginalMailingListFrozenActionBatch)await ReadFrozenCleaningBatchVariantAsync(connection,transaction,
                    cohort,batch,funded,MailSubscriptionCurrentActionsFormat.RowActionFormat,cancellation,bound).ConfigureAwait(false);
                if(!funded.Charge(workingBytes:8192))throw CompletionHeld();
                await MatchCompletionEvidenceSnapshotAsync(scope,child,connection,transaction,epoch,funded,seal,cancellation).ConfigureAwait(false);
                return true;
            },token,measured,requireCleanObservation:true,originalReadRetirement:retirement);
            retirement.ActualRead=actualRead;
            await actualRead.ConfigureAwait(false);
            lock(completionGate)
            {
                scope.RequireLive();
                if(seal){scope.Sealed=true;return scope.AwaitingObservation;}
                var reads=0;var moves=0;
                for(var at=0;at<scope.Expected.Length;at++)
                    if(scope.Expected[at].Queued && scope.IsClosed(at))
                    {if(scope.Expected[at].Leg==MailSubscriptionCurrentActionLeg.Read)reads++;else moves++;}
                if(reads+moves!=scope.ExpectedCount)throw CompletionHeld();
                return scope.Pending=new ProviderFinishedObservation(scope,OriginalSubscriptionCompletionDisposition.ProviderFinished,
                    scope.QueuedRows,scope.ExpectedCount,reads,moves);
            }
        }
        catch
        {
            lock(completionGate)scope.Lost=true;
            throw;
        }
    }

    private async Task MatchCompletionEvidenceSnapshotAsync(CompletionEvidenceScope scope,OriginalMailingListFrozenActionBatch child,
        SqliteConnection connection,SqliteTransaction transaction,string epoch,MailCleaningCohortStorageAdmission admission,
        bool seal,CancellationToken token)
    {
        var plan=child.Intent.CurrentActionsPlan ?? throw CompletionHeld();
        var receipt=child.Receipt ?? throw CompletionHeld();
        var current=receipt.CurrentActionsReceipt ?? throw CompletionHeld();
        if(child.Phase!=MailCleaningCohortBatchPhase.Settled || !child.FilePublicationKnown || !child.FileRetirementKnown ||
            !child.PhysicalSettlementKnown || receipt.CleanupHeld || receipt.UnconfirmedCount!=0 || receipt.FailedCount!=0 ||
            !Guid.TryParseExact(epoch,"N",out var actualEpoch) || actualEpoch!=scope.Source.Epoch ||
            !scope.MatchesProposed(child.Intent) || CompletionEvidenceSha.FromText(child.IntentFingerprint)!=scope.Source.Intent ||
            !await MatchesOriginalCleaningScopeAsync(connection,transaction,plan.Scope,token).ConfigureAwait(false))throw CompletionHeld();
        OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,receipt);
        if(current.Rows.Count!=plan.Rows.Count)throw CompletionHeld();
        var at=0;var queued=0;var queuedRows=0;
        for(var first=plan.Link.FirstOrdinal;first<plan.Link.FirstOrdinal+plan.Link.MemberCount;)
        {
            var count=checked((int)Math.Min(SubscriptionReplayRowsPerPage,plan.Link.FirstOrdinal+plan.Link.MemberCount-first));
            var members=await ReadFrozenCleaningMembersAsync(connection,transaction,plan.Link.CohortId,first,count,admission,token).ConfigureAwait(false);
            if(members.Count!=count)throw CompletionHeld();
            foreach(var member in members)
            {
                if(at>=plan.Rows.Count || plan.Rows[at].Ordinal>member.Ordinal)continue;
                var selected=plan.Rows[at];var result=current.Rows[at];
                if(selected.Ordinal!=member.Ordinal || result.Ordinal!=selected.Ordinal || member.BatchId!=plan.Link.BatchId ||
                    member.MessageId!=selected.MessageId || member.MessageLocalIncarnationToken!=selected.MessageLocalIncarnationToken ||
                    member.ReviewGeneration!=plan.Link.ReviewGeneration || member.ReviewFingerprint!=selected.ReviewFingerprint ||
                    !OriginalCleaningBatchPolicy.ClassifyCurrentActionRow(scope.Actions,result.Read?.LocalOutcome,result.Move?.State).Completed)
                    throw CompletionHeld();
                var source=new MailSubscriptionReplayControlSource(plan.Link,selected.Ordinal,epoch,result.Read?.OriginalWitness,result.Move?.OriginalReplayWitness);
                if(!admission.Charge(workingBytes:checked(2*SubscriptionReplaySourceWorking(source)+
                    4*(SubscriptionReplayTextWorking(selected.MessageId)+SubscriptionReplayTextWorking(selected.MessageLocalIncarnationToken)+
                       SubscriptionReplayTextWorking(plan.Scope.AccountId)+SubscriptionReplayTextWorking(plan.Scope.SourceFolderId)+
                       SubscriptionReplayTextWorking(member.CommittedPlacementGeneration)+SubscriptionReplayTextWorking(selected.Read?.SourcePlacementGeneration)+
                       (selected.Read?.SelectedQueueWriterIdentity is { } rw?SubscriptionReplayWriterWorking(rw):0)+
                       (selected.Move?.SelectedQueueWriterIdentity is { } mw?SubscriptionReplayWriterWorking(mw):0)))))throw CompletionHeld();
                if(!await MatchRecordedSubscriptionRowAsync(connection,transaction,plan,selected,member,token).ConfigureAwait(false))throw CompletionHeld();
                var rowQueued=false;
                if(selected.Read is not null)
                {
                    await FundCompletionEvidenceQueueAsync(connection,transaction,result.Read?.QueueOperationId,admission,token).ConfigureAwait(false);
                    var observed=await ObserveRecordedSubscriptionReadAsync(connection,transaction,source,selected,member,result.Read!,true,token).ConfigureAwait(false);
                    if(!seal && observed.Operation?.QueueStatus!="completed" && observed.QueueObservation!=MailSubscriptionRecordedQueueObservation.KnownNotQueued)
                        throw CompletionHeld();
                    var leg=CompletionExpectedRead(selected,result.Read!,observed);
                    MatchCompletionExpectedLeg(scope,leg,selected.Ordinal,MailSubscriptionCurrentActionLeg.Read,seal);
                    if(leg.Queued){queued++;rowQueued=true;}
                }
                if(selected.Move is not null)
                {
                    await FundCompletionEvidenceQueueAsync(connection,transaction,result.Move?.QueueOperationId,admission,token).ConfigureAwait(false);
                    var observed=await ObserveRecordedSubscriptionMoveAsync(connection,transaction,source,selected,member,result.Move!,true,token).ConfigureAwait(false);
                    if(!seal && observed.Operation?.QueueStatus!="completed" && observed.QueueObservation!=MailSubscriptionRecordedQueueObservation.KnownNotQueued)
                        throw CompletionHeld();
                    var leg=CompletionExpectedMove(selected,result.Move!,observed);
                    MatchCompletionExpectedLeg(scope,leg,selected.Ordinal,MailSubscriptionCurrentActionLeg.Move,seal);
                    if(leg.Queued){queued++;rowQueued=true;}
                }
                if(rowQueued)queuedRows++;at++;
            }
            first+=count;
        }
        if(at!=plan.Rows.Count)throw CompletionHeld();
        lock(completionGate)
        {
            scope.RequireLive();
            if(seal){scope.ExpectedCount=queued;scope.QueuedRows=queuedRows;}
            else if(scope.ExpectedCount!=queued || scope.QueuedRows!=queuedRows)throw CompletionHeld();
        }
    }

    private async Task FundCompletionEvidenceQueueAsync(SqliteConnection connection,SqliteTransaction transaction,string? id,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(id is null)return;
        // The descriptor and original exact/hash row read share this snapshot.
        // Real encoded width replaces a per-leg64KiB worst-case multiplier;
        // the original strict row/payload/hash/writer reader remains the owner.
        var bytes=await ScalarAsync<long>(connection,"""
            SELECT CASE WHEN typeof(payload)='text' AND length(CAST(payload AS BLOB)) BETWEEN 1 AND 65536
                THEN length(CAST(payload AS BLOB)) ELSE 0 END FROM operation_queue WHERE id=$id COLLATE BINARY;
            """,token,transaction,("$id",id)).ConfigureAwait(false);
        if(bytes is <1 or >65536 || !admission.Charge(workingBytes:checked(8*bytes+32768)))throw CompletionHeld();
    }

    private static Guid CompletionOperationGuid(string id)
    {
        var first=id.LastIndexOf('-')+1;
        if(!Guid.TryParseExact(id.AsSpan(first),"N",out var value) || value==Guid.Empty)throw CompletionHeld();
        return value;
    }
    private static CompletionEvidenceLeg CompletionExpectedRead(MailSubscriptionCurrentActionRowIntent selected,
        MailSubscriptionReadActionReceipt receipt,MailSubscriptionRecordedLegObservation observed)
    {
        if(observed.KnownNegative)throw CompletionHeld();
        if(observed.QueueObservation==MailSubscriptionRecordedQueueObservation.KnownNotQueued)return default;
        var witness=receipt.OriginalWitness ?? throw CompletionHeld();
        if(observed.QueueObservation!=MailSubscriptionRecordedQueueObservation.ExactQueued || observed.Operation is not {IdentityAvailable:true} ||
            observed.OriginalQueueOperationId!=witness.QueueOperationId)throw CompletionHeld();
        return new(selected.Ordinal,Guid.ParseExact(selected.MessageLocalIncarnationToken,"N"),
            Guid.ParseExact(witness.SourcePlacementGeneration,"N"),CompletionOperationGuid(selected.Read!.OperationId),
            selected.MoveOperationId is null?Guid.Empty:CompletionOperationGuid(selected.MoveOperationId),
            CompletionEvidenceSha.FromText(witness.PayloadSha256),observed.Operation.CreatedAt,MessageOperationKind.MarkRead,
            selected.Move is null?MailSubscriptionCurrentActions.MarkRead:MailSubscriptionCurrentActions.MarkReadAndMove,
            MailSubscriptionCurrentActionLeg.Read,ClaimedProviderObservation.Unconfirmed,0);
    }
    private static CompletionEvidenceLeg CompletionExpectedMove(MailSubscriptionCurrentActionRowIntent selected,
        CleaningOperationBatchItem receipt,MailSubscriptionRecordedLegObservation observed)
    {
        if(observed.KnownNegative)throw CompletionHeld();
        if(observed.QueueObservation==MailSubscriptionRecordedQueueObservation.KnownNotQueued)return default;
        var witness=receipt.OriginalReplayWitness ?? throw CompletionHeld();
        if(observed.QueueObservation!=MailSubscriptionRecordedQueueObservation.ExactQueued || observed.Operation is not {IdentityAvailable:true} ||
            observed.OriginalQueueOperationId!=witness.QueueOperationId)throw CompletionHeld();
        return new(selected.Ordinal,Guid.ParseExact(selected.MessageLocalIncarnationToken,"N"),
            Guid.ParseExact(witness.CommittedPlacementGeneration,"N"),selected.Read is null?Guid.Empty:CompletionOperationGuid(selected.Read.OperationId),
            CompletionOperationGuid(selected.MoveOperationId!),CompletionEvidenceSha.FromText(witness.PayloadSha256),observed.Operation.CreatedAt,witness.Kind,
            selected.Read is null?MailSubscriptionCurrentActions.Move:MailSubscriptionCurrentActions.MarkReadAndMove,
            MailSubscriptionCurrentActionLeg.Move,ClaimedProviderObservation.Unconfirmed,0);
    }
    private void MatchCompletionExpectedLeg(CompletionEvidenceScope scope,CompletionEvidenceLeg leg,long ordinal,
        MailSubscriptionCurrentActionLeg kind,bool seal)
    {
        lock(completionGate)
        {
            scope.RequireLive();var at=scope.Index(ordinal,kind);
            if(seal)scope.Expected[at]=leg;
            else if(!leg.SameExpected(scope.Expected[at]))throw CompletionHeld();
        }
    }
}
