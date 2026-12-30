// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Receipt progress is a FULL original typed image, not a second item codec.
    // Entered phase and Partial state keep it distinct from file-finalized
    // history. The queue/placement and exact original witness become visible
    // together only if THIS original transaction actually commits.
    private async Task RetainFrozenCleaningReceiptProgressAsync(SqliteConnection connection,SqliteTransaction transaction,
        OriginalMailingListFrozenMoveExpectation expected,IRetainedOriginalCleaningBatchOperation operation,
        string placement,string? queueId,QueuedMailOperation? queuedOperation,MessageMoveExpectedRoute? route,
        string? accountGeneration,RemoteMessageLocation? sourceLocation,CancellationToken token)
    {
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:128L*1024*1024))throw InvalidFrozenCleaningProjection();
        var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,token).ConfigureAwait(false);
        if(child.Phase!=MailCleaningCohortBatchPhase.Entered || child.Intent is null)throw InvalidFrozenCleaningProjection();
        var intent=child.Intent;
        if(intent.Items.Count!=child.Link.Attempts.Count)throw InvalidFrozenCleaningProjection();
        var members=await ReadFrozenCleaningMembersAsync(connection,transaction,child.Link.CohortId,
            child.Link.FirstOrdinal,child.Link.MemberCount,admission,token).ConfigureAwait(false);
        OriginalCleaningReplayWitness? currentWitness=null;
        if(queueId is not null)
        {
            if(queuedOperation is null || queuedOperation.Id!=queueId || route is null || accountGeneration is null ||
                queuedOperation.CreationIdentity!=intent.Items.Single(row=>row.AccountId==queuedOperation.AccountId &&
                    row.MessageId==queuedOperation.MessageId).SelectedQueueWriterIdentity)
                throw InvalidFrozenCleaningProjection();
            // Source payload, metadata, encoder/hash and final witness/output
            // destinations are charged before the original pure builder.
            if(!admission.Charge(workingBytes:checked(8L*(queuedOperation.SerializedPayload?.Length??0)+16384)))
                throw InvalidFrozenCleaningProjection();
            currentWitness=OriginalCleaningBatchPolicy.CreateReplayWitness(queuedOperation,route,child.Link.DestinationFolderId,
                expected.CurrentOriginal.Row.Source.MessageLocalIncarnationToken,accountGeneration,placement,sourceLocation)
                ?? throw new InvalidDataException("The complete original replay witness cannot fit its existing purpose.");
        }
        var items=new CleaningOperationBatchItem[intent.Items.Count];
        for(var at=0;at<intent.Items.Count;at++)
        {
            var item=intent.Items[at];
            var attempt=child.Link.Attempts.Single(row=>row.AccountId==item.AccountId && row.MessageId==item.MessageId);
            var member=members[checked((int)(attempt.Ordinal-child.Link.FirstOrdinal))];
            var prior=child.Receipt?.Items.SingleOrDefault(row=>row.AccountId==item.AccountId && row.MessageId==item.MessageId);
            if(member.BatchId!=child.Link.BatchId || member.OperationId is not null && member.OperationId!=attempt.OperationId)
                throw InvalidFrozenCleaningProjection();
            var state=member.Outcome switch
            {
                MailCleaningMemberOutcome.LocalCommitted=>CleaningOperationItemState.CompletedLocalOnly,
                MailCleaningMemberOutcome.ProviderQueued=>CleaningOperationItemState.QueuedForProviderReplay,
                MailCleaningMemberOutcome.Unentered or MailCleaningMemberOutcome.Excluded or MailCleaningMemberOutcome.NoEffect=>CleaningOperationItemState.Skipped,
                _=>CleaningOperationItemState.EffectUnconfirmed
            };
            var witness=attempt.Ordinal==expected.Ordinal?currentWitness:prior?.OriginalReplayWitness;
            if(state==CleaningOperationItemState.QueuedForProviderReplay &&
                (witness is null || witness.QueueOperationId!=member.QueueOperationId ||
                    witness.CommittedPlacementGeneration!=member.CommittedPlacementGeneration))throw InvalidFrozenCleaningProjection();
            var detail=member.Outcome==MailCleaningMemberOutcome.Unentered?"Not entered; no effect was requested for this coordinate.":
                member.Outcome==MailCleaningMemberOutcome.NoEffect?"The original row task returned NoEffect.":
                state==CleaningOperationItemState.EffectUnconfirmed?"The original registered entry remains unconfirmed.":
                "The original SQL placement/queue committed; full task settlement is recorded separately.";
            items[at]=new(item.MessageId,item.AccountId,item.OperationKind,state,detail,
                state==CleaningOperationItemState.QueuedForProviderReplay?member.QueueOperationId:null)
                {OriginalReplayWitness=witness};
        }
        var image=new CleaningOperationBatchRecord(intent.Id,intent.AdmittedAtUtc,DateTimeOffset.UtcNow,
            intent.GroupId,intent.GroupTitle,intent.ActionKey,intent.ActionLabel,CleaningOperationBatchState.Partial,
            intent.Items.Count,items.Count(row=>row.State is CleaningOperationItemState.CompletedLocalOnly or CleaningOperationItemState.QueuedForProviderReplay),
            items.Count(row=>row.State==CleaningOperationItemState.Skipped),0,Array.AsReadOnly(items))
        {
            SourceAccountIds=intent.ApprovedAccountIds?.ToArray(),CohortLink=intent.CohortLink,
            UnconfirmedCount=items.Count(row=>row.State==CleaningOperationItemState.EffectUnconfirmed),
            CleanupHeld=members.Any(row=>row.CleanupHeld)
        };
        OriginalCleaningBatchPolicy.RequireFinalScope(intent,image);
        if(child.Receipt is not null)OriginalCleaningBatchPolicy.RequireMonotonicLinkedReceipt(child.Receipt,image);
        var bytes=OriginalCleaningBatchJson.EncodeRetainedLinkedReceipt(image);
        try
        {
            var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohort_batches SET receipt_json=$receipt,receipt_sha256=$digest,revision=revision+1
                WHERE cohort_id=$parent AND id=$batch AND phase='Entered' AND
                    (receipt_sha256 IS $oldDigest OR receipt_sha256=$oldDigest);
                ""","The exact linked receipt progress changed.",token,("$receipt",bytes),("$digest",digest),
                ("$parent",child.Link.CohortId),("$batch",child.Link.BatchId),("$oldDigest",child.ReceiptFingerprint)).ConfigureAwait(false);
        }
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }
}
