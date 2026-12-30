// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Requested leg counts cover the complete reviewed Eligible relation.
    // Protected/Unknown/Changed remain the parent's separate full review counts.
    private async Task<MailSubscriptionCurrentActionCounts> ReadSubscriptionActionCountsAsync(
        SqliteConnection connection,SqliteTransaction transaction,OriginalMailingListFrozenCohort parent,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(!admission.Charge(workingBytes:4096))throw InvalidFrozenCleaningProjection();
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT coalesce(sum(review_state='Eligible' OR read_operation_id IS NOT NULL),0),
                coalesce(sum(review_state='Eligible' AND read_local_outcome='Unentered'),0),
                coalesce(sum(read_local_outcome='AlreadyRead'),0),
                coalesce(sum(read_local_outcome='Committed'),0),
                coalesce(sum(read_local_outcome='NoEffect'),0),
                coalesce(sum(read_local_outcome='Unconfirmed'),0),
                coalesce(sum(read_cleanup_held=1),0),
                coalesce(sum(read_queue_operation_id IS NOT NULL),0),
                coalesce(sum(read_provider_observation IN('Acknowledged','PresentRead') AND
                    read_provider_terminal_known=1 AND read_provider_retirement_known=1 AND read_provider_cleanup_held=0),0),
                coalesce(sum(read_provider_cleanup_held=1 OR read_provider_observation IN('Held','Unconfirmed')),0),
                coalesce(sum(review_state='Eligible' AND outcome='Unentered'),0),
                coalesce(sum(outcome='LocalCommitted'),0),
                coalesce(sum(outcome='ProviderQueued'),0),
                coalesce(sum(outcome='NoEffect'),0),
                coalesce(sum(outcome='EffectUnconfirmed'),0),
                coalesce(sum(cleanup_held=1),0),
                coalesce(sum(review_state='Eligible' OR operation_id IS NOT NULL),0)
            FROM mail_cleaning_cohort_members WHERE cohort_id=$parent;
            """,r=>
            {
                for(var i=0;i<17;i++)if(r.GetFieldType(i)!=typeof(long) || r.GetInt64(i)<0 || r.GetInt64(i)>parent.Counts.Frozen)
                    throw InvalidFrozenCleaningProjection();
                var read=MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions);
                var move=MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions);
                return new MailSubscriptionCurrentActionCounts(read?r.GetInt64(0):0,
                    read?r.GetInt64(1):0,read?r.GetInt64(2):0,read?r.GetInt64(3):0,read?r.GetInt64(4):0,
                    read?r.GetInt64(5):0,read?r.GetInt64(6):0,read?r.GetInt64(7):0,read?r.GetInt64(8):0,read?r.GetInt64(9):0,
                    move?r.GetInt64(16):0,move?r.GetInt64(10):0,move?r.GetInt64(11):0,move?r.GetInt64(12):0,
                    move?r.GetInt64(13):0,move?r.GetInt64(14):0,move?r.GetInt64(15):0);
            },1,token,("$parent",parent.Id)).ConfigureAwait(false);
        return rows.Count==1?rows[0]:throw InvalidFrozenCleaningProjection();
    }

    // Called inside the ORIGINAL state/Move transaction, after its actual local
    // projection and optional queue insert, before that transaction's commit.
    // Neither this row nor this progress image certifies physical retirement.
    private async Task LinkSubscriptionCurrentActionCommitAsync(SqliteConnection connection,SqliteTransaction transaction,
        SubscriptionActionTransaction context,string? placement,QueuedMailOperation? moveOperation,
        MessageMoveExpectedRoute? route,string? accountGeneration,RemoteMessageLocation? sourceLocation,CancellationToken token)
    {
        if(!context.Prepared || !context.Operation.AllowsEffects || !context.Operation.FilePublicationKnown)
            throw InvalidFrozenCleaningProjection();
        var plan=context.Operation.Plan;var row=context.Row;var readOperation=context.EffectiveReadOperation;
        if(row.Read is { } read)
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohort_members SET read_local_outcome=$outcome,read_before_is_read=$before,
                    read_source_placement_generation=$placement,read_queue_operation_id=$queue,
                    read_provider_observation=CASE WHEN $queue IS NULL THEN 'NotQueued' ELSE 'Pending' END
                WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND read_operation_id=$operation
                    AND read_local_outcome='Unconfirmed' AND read_cleanup_held=0;
                ""","The exact original Read commit changed.",token,
                ("$outcome",context.BeforeIsRead?"AlreadyRead":"Committed"),("$before",context.BeforeIsRead?1:0),
                ("$placement",read.SourcePlacementGeneration),("$queue",readOperation?.Id),
                ("$parent",plan.Link.CohortId),("$ordinal",row.Ordinal),("$batch",plan.Link.BatchId),("$operation",read.OperationId)).ConfigureAwait(false);
        if(row.Move is not null)
        {
            if(!IsValidMessageIncarnation(placement) || (moveOperation is null)!=(context.Request.MoveOperation is null))
                throw InvalidFrozenCleaningProjection();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohort_members SET outcome=$outcome,queue_operation_id=$queue,committed_placement_generation=$placement
                WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND operation_id=$operation
                    AND outcome='EffectUnconfirmed' AND cleanup_held=0;
                ""","The exact original Move commit changed.",token,
                ("$outcome",moveOperation is null?"LocalCommitted":"ProviderQueued"),("$queue",moveOperation?.Id),("$placement",placement),
                ("$parent",plan.Link.CohortId),("$ordinal",row.Ordinal),("$batch",plan.Link.BatchId),("$operation",row.MoveOperationId)).ConfigureAwait(false);
        }
        await RetainSubscriptionActionReceiptProgressAsync(connection,transaction,context,placement,moveOperation,route,
            accountGeneration,sourceLocation,token).ConfigureAwait(false);
        await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,token).ConfigureAwait(false);
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false),
            MailCleaningCohortStorageFormat.SelectedBudget);
    }

    private async Task RetainSubscriptionActionReceiptProgressAsync(SqliteConnection connection,SqliteTransaction transaction,
        SubscriptionActionTransaction context,string? placement,QueuedMailOperation? moveOperation,
        MessageMoveExpectedRoute? route,string? accountGeneration,RemoteMessageLocation? sourceLocation,CancellationToken token)
    {
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:128L*1024*1024))throw InvalidFrozenCleaningProjection();
        var plan=context.Operation.Plan;var row=context.Row;
        var child=await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,admission,token).ConfigureAwait(false);
        if(child.Phase!=MailCleaningCohortBatchPhase.Entered || !child.FilePublicationKnown ||
            child.IntentFingerprint!=context.Operation.IntentFingerprint || !OriginalCleaningBatchPolicy.SameIntent(child.Intent,context.Operation.Intent))
            throw InvalidFrozenCleaningProjection();
        MailSubscriptionReadReplayWitness? readWitness=null;
        if(context.EffectiveReadOperation is { } readOperation)
        {
            var selected=row.Read ?? throw InvalidFrozenCleaningProjection();
            if(readOperation.SerializedPayload is not {Length:>0 and <=65536} payload || Encoding.UTF8.GetByteCount(payload)>65536 ||
                !admission.Charge(workingBytes:checked(8L*payload.Length+16384)))throw InvalidFrozenCleaningProjection();
            var encoded=Encoding.UTF8.GetBytes(payload);string digest;
            try{digest=Convert.ToHexStringLower(SHA256.HashData(encoded));}finally{CryptographicOperations.ZeroMemory(encoded);}
            readWitness=new(MailSubscriptionCurrentActionsFormat.StateWitnessVersion,readOperation.Id,readOperation.CreatedAt,digest,
                readOperation.CreationIdentity ?? throw InvalidFrozenCleaningProjection(),selected.Request.Source,
                selected.Request.SourceFolderId,ProviderNeutralMailOperationPayloads.Deserialize<MarkReadMailOperation>(readOperation).Message,
                selected.SourcePlacementGeneration,row.ReviewFingerprint);
            if(!MailSubscriptionCurrentActionsFormat.IsReadWitness(readWitness))throw InvalidFrozenCleaningProjection();
        }
        OriginalCleaningReplayWitness? moveWitness=null;
        if(moveOperation is not null)
        {
            if(route is null || accountGeneration is null || placement is null ||
                !admission.Charge(workingBytes:checked(8L*(moveOperation.SerializedPayload?.Length??0)+16384)))throw InvalidFrozenCleaningProjection();
            moveWitness=OriginalCleaningBatchPolicy.CreateReplayWitness(moveOperation,route,plan.Link.DestinationFolderId!,
                row.MessageLocalIncarnationToken,accountGeneration,placement,sourceLocation) ?? throw InvalidFrozenCleaningProjection();
        }
        var rows=new MailSubscriptionCurrentActionRowReceipt[plan.Rows.Count];
        for(var at=0;at<rows.Length;at++)
        {
            var selected=plan.Rows[at];
            var old=child.Receipt?.CurrentActionsReceipt?.Rows[at];
            if(old is not null && (old.Ordinal!=selected.Ordinal || old.AccountId!=selected.AccountId || old.MessageId!=selected.MessageId))
                throw InvalidFrozenCleaningProjection();
            MailSubscriptionReadActionReceipt? read=old?.Read;
            CleaningOperationBatchItem? move=old?.Move;
            if(selected.Ordinal==row.Ordinal)
            {
                if(selected.Read is not null)
                    read=new(selected.Read.OperationId,context.BeforeIsRead?MailSubscriptionReadLocalOutcome.AlreadyRead:MailSubscriptionReadLocalOutcome.Committed,
                        context.BeforeIsRead,context.Request.ReadOperation?.Id,readWitness,false,false,
                        readWitness is null?MailSubscriptionReadProviderObservation.NotQueued:MailSubscriptionReadProviderObservation.Pending,
                        null,false,false,false);
                if(selected.Move is not null)
                    move=new(selected.MessageId,selected.AccountId,selected.Move.OperationKind,
                        moveOperation is null?CleaningOperationItemState.CompletedLocalOnly:CleaningOperationItemState.QueuedForProviderReplay,
                        "The original local transaction committed; provider and physical settlement are separate.",moveOperation?.Id)
                        {OriginalReplayWitness=moveWitness};
            }
            else
            {
                if(selected.Read is not null && read is null)
                    read=new(selected.Read.OperationId,MailSubscriptionReadLocalOutcome.Unentered,null,null,null,false,false,
                        MailSubscriptionReadProviderObservation.NotQueued,null,false,false,false);
                if(selected.Move is not null && move is null)
                    move=new(selected.MessageId,selected.AccountId,selected.Move.OperationKind,CleaningOperationItemState.Skipped,
                        "Not entered; no effect was requested for this coordinate.",null);
            }
            rows[at]=new(selected.Ordinal,selected.AccountId,selected.MessageId,read,move);
        }
        var image=SubscriptionReceiptImage(child,rows,child.Receipt?.CleanupHeld==true ||
            rows.Any(value=>value.Read is {CleanupHeld:true} or {ProviderCleanupHeld:true}));
        await WriteSubscriptionActionReceiptImageAsync(connection,transaction,child,image,token).ConfigureAwait(false);
    }

    private async Task WriteSubscriptionActionReceiptImageAsync(SqliteConnection connection,SqliteTransaction transaction,
        OriginalMailingListFrozenActionBatch child,CleaningOperationBatchRecord image,CancellationToken token)
    {
        OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(child.Intent,image);
        if(child.Receipt is not null)OriginalCleaningBatchPolicy.RequireMonotonicCurrentActionsReceipt(child.Receipt,image);
        var bytes=OriginalCleaningBatchJson.EncodeRetainedCurrentActionsReceipt(image);
        try
        {
            RequireReceiptWithinLiveSubscriptionReadWorking(child,bytes);
            var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohort_batches SET receipt_json=$receipt,receipt_sha256=$digest,revision=revision+1
                WHERE cohort_id=$parent AND id=$batch AND row_action_format=2 AND phase IN('PublicationKnown','Entered','Held','Settling','Settled')
                    AND (receipt_sha256 IS $oldDigest OR receipt_sha256=$oldDigest);
                ""","The exact subscription receipt progress changed.",token,("$receipt",bytes),("$digest",digest),
                ("$parent",child.Link.CohortId),("$batch",child.Link.BatchId),("$oldDigest",child.ReceiptFingerprint)).ConfigureAwait(false);
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}

    }
}
