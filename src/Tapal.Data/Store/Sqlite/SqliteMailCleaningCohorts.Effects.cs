// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Called ONLY from the two original Move cores, with their OWN current
    // connection and transaction after the original fresh source/protection
    // comparison. No nested transaction, MIME callback or new effect loop.
    private async Task RequireFrozenCleaningMoveAdmissionAsync(SqliteConnection connection,
        SqliteTransaction transaction,OriginalMailingListFrozenMoveExpectation expected,
        IRetainedOriginalCleaningBatchOperation operation,string accountId,string messageId,
        string operationId,string destinationFolderId,OriginalCleaningOutputAdmission output,CancellationToken token)
    {
        if(!operation.AllowsEffects || !operation.FilePublicationKnown || expected.OperationId!=operationId ||
            operation.Link.DestinationFolderId!=destinationFolderId || expected.CurrentOriginal.Scope.AccountId!=accountId ||
            expected.CurrentOriginal.Row.Source.MessageId!=messageId)throw new StaleMessageMoveRouteException();
        var attempt=operation.Link.Attempts.SingleOrDefault(row=>row.Ordinal==expected.Ordinal && row.OperationId==operationId &&
            row.AccountId==accountId && row.MessageId==messageId);
        if(attempt is null)throw new StaleMessageMoveRouteException();
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:32768) || !output.Charge(8192,4096))throw InvalidFrozenCleaningProjection();
        var parent=await RequireFrozenCleaningCurrentParentAsync(connection,transaction,operation.Link,
            expected.CurrentOriginal.DatabaseEpoch,admission,token).ConfigureAwait(false);
        if(parent.SourceScope!=expected.CurrentOriginal.Scope ||
            expected.CurrentOriginal.Row.Source.MessageLocalIncarnationToken!=attempt.MessageLocalIncarnationToken)
            throw new StaleMessageMoveRouteException();
        var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,token).ConfigureAwait(false);
        if(!child.FilePublicationKnown || child.Phase!=MailCleaningCohortBatchPhase.Entered)
            throw new StaleMessageMoveRouteException();
        var member=(await ReadFrozenCleaningMembersAsync(connection,transaction,parent.Id,expected.Ordinal,1,admission,token).ConfigureAwait(false))[0];
        if(member.BatchId!=child.Link.BatchId || member.OperationId!=operationId || member.CleanupHeld ||
            member.Outcome!=MailCleaningMemberOutcome.EffectUnconfirmed || member.ReviewGeneration!=parent.ReviewGeneration ||
            member.Review!=MailCleaningMemberReview.Eligible || member.MessageId!=messageId ||
            member.MessageLocalIncarnationToken!=attempt.MessageLocalIncarnationToken)
            throw new StaleMessageMoveRouteException();
        var fingerprint=MailCleaningCohortStorageFormat.CreateReviewFingerprint(parent.SourceScope,parent.SourceDatabaseEpoch,
            member.Ordinal,expected.CurrentOriginal.Row,expected.CurrentOriginal.ProtectionHeaders,parent.UsesPublishedHeaders);
        if(fingerprint!=member.ReviewFingerprint)throw new StaleMessageMoveRouteException();
        RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false),
            MailCleaningCohortStorageFormat.SelectedBudget);
    }

    private async Task LinkFrozenCleaningMoveCommitAsync(SqliteConnection connection,SqliteTransaction transaction,
        OriginalMailingListFrozenMoveExpectation expected,IRetainedOriginalCleaningBatchOperation operation,
        string operationId,string placement,string? queueId,CancellationToken token,
        QueuedMailOperation? queuedOperation=null,MessageMoveExpectedRoute? route=null,
        string? accountGeneration=null,RemoteMessageLocation? sourceLocation=null)
    {
        if(!operation.AllowsEffects || expected.OperationId!=operationId ||
            !IsValidMessageIncarnation(placement) || queueId is not null && queueId!=operationId)
            throw InvalidFrozenCleaningProjection();
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE mail_cleaning_cohort_members SET outcome=$outcome,queue_operation_id=$queue,
                committed_placement_generation=$placement
            WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND operation_id=$operation
                AND outcome='EffectUnconfirmed' AND cleanup_held=0 AND
                EXISTS(SELECT 1 FROM mail_cleaning_cohorts p WHERE p.id=$parent AND p.phase='Approved'
                    AND p.revision=$revision AND p.review_generation=$generation AND p.review_sha256=$review);
            ""","The exact frozen member commit changed.",token,("$outcome",queueId is null?"LocalCommitted":"ProviderQueued"),
            ("$queue",queueId),("$placement",placement),("$parent",operation.Link.CohortId),("$ordinal",expected.Ordinal),
            ("$batch",operation.Link.BatchId),("$operation",operationId),("$revision",operation.Link.ParentRevision),
            ("$generation",operation.Link.ReviewGeneration),("$review",operation.Link.ReviewFingerprint)).ConfigureAwait(false);
        await RetainFrozenCleaningReceiptProgressAsync(connection,transaction,expected,operation,placement,queueId,
            queuedOperation,route,accountGeneration,sourceLocation,token).ConfigureAwait(false);
        await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,operation.Link.CohortId,operation.Link.BatchId,token).ConfigureAwait(false);
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false),
            MailCleaningCohortStorageFormat.SelectedBudget);
        // The original caller next commits THIS transaction. No later Data call
        // manufactures this queue/placement link or turns it into provider completion.
    }

    public Task<OriginalMailingListFrozenBatch> SettleOriginalMailingListFrozenEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,CancellationToken token)
    {
        var operation=RetainFrozenCleaningPublication(publication);
        return RunAsync();
        async Task<OriginalMailingListFrozenBatch> RunAsync()
        {
            using(operation)
            {
                var settled=operation.ActualRowSettlements.SingleOrDefault(row=>row.Ordinal==ordinal)
                    ?? throw InvalidFrozenCleaningProjection();
                var attempt=operation.Link.Attempts.SingleOrDefault(row=>row.Ordinal==ordinal && row.OperationId==settled.OperationId)
                    ?? throw InvalidFrozenCleaningProjection();
                var effect=settled.Effect;
                if(effect.AccountId!=attempt.AccountId || effect.MessageId!=attempt.MessageId ||
                    effect.DestinationFolderId!=operation.Link.DestinationFolderId)throw InvalidFrozenCleaningProjection();
                return await RunFrozenCleaningBatchCommandAsync(operation.Link.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
                {
                    var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                    var member=(await ReadFrozenCleaningMembersAsync(connection,transaction,operation.Link.CohortId,ordinal,1,admission,cancellation).ConfigureAwait(false))[0];
                    if(member.BatchId!=child.Link.BatchId || member.OperationId!=settled.OperationId ||
                        child.Phase==MailCleaningCohortBatchPhase.ImportedInert)throw InvalidFrozenCleaningProjection();
                    var known=effect.Disposition==MessageMoveEffectDisposition.Committed && !settled.EffectIdentityHeld;
                    if(known && (member.Outcome is not (MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued) ||
                        member.CommittedPlacementGeneration!=effect.CommittedPlacementGeneration ||
                        member.QueueOperationId!=effect.CommittedQueueOperationId))throw InvalidFrozenCleaningProjection();
                    // Only an actual original fully-returned row task can record
                    // NoEffect. Missing queue/receipt/current-folder equality is
                    // never a substitute for this retained original result.
                    var noEffect=effect.Disposition==MessageMoveEffectDisposition.NoEffect && !settled.EffectIdentityHeld;
                    if(noEffect && member.Outcome!=MailCleaningMemberOutcome.EffectUnconfirmed)throw InvalidFrozenCleaningProjection();
                    var cleanup=effect.CleanupHeld || settled.IssuerCleanupHeld;
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_members SET outcome=CASE WHEN $noEffect=1 THEN 'NoEffect' ELSE outcome END,
                            physical_settlement_known=$settled,cleanup_held=$cleanup
                        WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND operation_id=$operation;
                        ""","The exact original row settlement changed.",cancellation,("$noEffect",noEffect?1:0),
                        ("$settled",!cleanup && (known||noEffect)?1:0),("$cleanup",cleanup?1:0),("$parent",child.Link.CohortId),
                        ("$ordinal",ordinal),("$batch",child.Link.BatchId),("$operation",settled.OperationId)).ConfigureAwait(false);
                    // The actual full receipt closes Entered→Held/Settling.
                    // Until then the durable per-row debt blocks another entry;
                    // receipt progress can still retain the known commit facts.
                    await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,cancellation).ConfigureAwait(false);
                    RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                        MailCleaningCohortStorageFormat.SelectedBudget);
                    return await ReadFrozenCleaningBatchAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,admission,cancellation).ConfigureAwait(false);
                },token).ConfigureAwait(false);
            }
        }
    }
}
