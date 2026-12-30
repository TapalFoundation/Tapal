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
    private Task<OriginalMailingListFrozenActionBatch> RunSubscriptionActionBatchCommandAsync(string cohortId,string batchId,
        Func<SqliteConnection,SqliteTransaction,string,MailCleaningCohortStorageAdmission,CancellationToken,Task<OriginalMailingListFrozenActionBatch>> body,
        CancellationToken token,MailCleaningCohortStorageAdmission? prepaid=null)
    {
        var admission=prepaid ?? new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:32768))throw InvalidFrozenCleaningProjection();
        OriginalMailingListFrozenActionBatch? prepared=null;
        return Task.Run(()=>RunLocalProfileTransactionAsync(write:true,async(connection,transaction,epoch,cancellation)=>
            {
                prepared=await body(connection,transaction,epoch,admission,cancellation).ConfigureAwait(false);
                return prepared;
            },token,configureConnection:null,
            acknowledgedCleanup:(known,failures)=>new MailSubscriptionCurrentActionBatchAcknowledgedCleanupException(known,failures),
            commitUncertain:error=>new MailSubscriptionCurrentActionBatchCommitUncertainException(cohortId,batchId,
                prepared?.IntentFingerprint,prepared?.ReceiptFingerprint,error),
            unavailableIdentityMessage:"The original subscription record database is unavailable."),token);
    }

    private async Task<OriginalMailingListFrozenActionBatch> RunRetainedSubscriptionActionCommandAsync(
        IRetainedOriginalCleaningBatchPublication publication,
        Func<IRetainedOriginalSubscriptionCurrentActionOperation,Task<OriginalMailingListFrozenActionBatch>> body)
    {
        var operation=RetainSubscriptionActionPublication(publication);
        OriginalMailingListFrozenActionBatch? known=null;Exception? first=null;
        // Two actual failure operands are funded before either producer enters.
        var failures=new List<Exception>(2);
        try{known=await body(operation).ConfigureAwait(false);}
        catch(MailSubscriptionCurrentActionBatchAcknowledgedCleanupException acknowledged)
        {known=acknowledged.KnownBatch;first=acknowledged;failures.Add(acknowledged);}
        catch(Exception error){first=error;}
        try{operation.Dispose();}catch(Exception cleanup){first??=cleanup;failures.Add(cleanup);}
        if(first is null)return known ?? throw InvalidFrozenCleaningProjection();
        if(known is not null)throw new MailSubscriptionCurrentActionBatchAcknowledgedCleanupException(known,failures);
        ExceptionDispatchInfo.Capture(first).Throw();throw InvalidFrozenCleaningProjection();
    }

    public Task<OriginalMailingListFrozenActionBatch> ReadOriginalMailingListCurrentActionBatchAsync(
        string cohortId,string batchId,CancellationToken token) =>
        RunFrozenCleaningReadAsync((connection,transaction,epoch,admission,cancellation)=>
            ReadSubscriptionActionBatchAsync(connection,transaction,cohortId,batchId,admission,cancellation),token,requireCleanObservation:true);

    private async Task<OriginalMailingListFrozenActionBatch> RequireSubscriptionRetainedChildAsync(SqliteConnection connection,
        SqliteTransaction transaction,IRetainedOriginalSubscriptionCurrentActionOperation operation,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        // Outcome retention is intentionally allowed after AllowsEffects=false.
        // Only the actual issuer/complete exact intent/fingerprint is consumed.
        var plan=operation.Plan;
        if(!MailSubscriptionCurrentActionsFormat.IsPlan(plan))throw InvalidFrozenCleaningProjection();
        var child=await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,admission,token).ConfigureAwait(false);
        if(child.Phase==MailCleaningCohortBatchPhase.ImportedInert || child.IntentFingerprint!=operation.IntentFingerprint ||
            !MailSubscriptionCurrentActionsFormat.SamePlan(child.Intent.CurrentActionsPlan,plan) ||
            !OriginalCleaningBatchPolicy.SameIntent(child.Intent,operation.Intent))throw InvalidFrozenCleaningProjection();
        return child;
    }

    private async Task<OriginalMailingListFrozenCohort> RequireSubscriptionCurrentParentAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailSubscriptionCurrentActionPlan plan,string epoch,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        var parent=await ReadFrozenCleaningParentAsync(connection,transaction,plan.Link.CohortId,admission,token).ConfigureAwait(false)
            ?? throw InvalidFrozenCleaningProjection();
        if(parent.RowActionFormat!=MailSubscriptionCurrentActionsFormat.RowActionFormat || parent.CurrentActions!=plan.Link.Actions ||
            parent.Phase!=MailCleaningCohortPhase.Approved || parent.SourceDatabaseEpoch!=epoch || plan.SourceDatabaseEpoch!=epoch ||
            parent.SourceScope!=plan.Scope || parent.Revision!=plan.Link.ParentRevision || parent.ReviewGeneration!=plan.Link.ReviewGeneration ||
            parent.MembershipFingerprint!=plan.Link.MembershipFingerprint || parent.ReviewFingerprint!=plan.Link.ReviewFingerprint ||
            parent.DestinationFolderId!=plan.Link.DestinationFolderId || parent.DestinationProviderPath!=plan.Link.DestinationProviderPath ||
            parent.DestinationDisplayName!=plan.Link.DestinationDisplayName || parent.UsesPublishedHeaders!=plan.Link.UsesPublishedHeaders ||
            !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,token).ConfigureAwait(false))
            throw new InvalidOperationException("The original subscription review or choices changed.");
        return parent;
    }

    public Task<OriginalMailingListFrozenActionBatch> ReserveOriginalMailingListCurrentActionBatchAsync(
        CleaningOperationBatchActiveIntent proposed,CancellationToken token)=>
        ReserveSubscriptionActionBatchCoreAsync(proposed,null,token);

    public Task<OriginalMailingListFrozenActionBatch> ReserveOriginalSubscriptionCompletionBatchAsync(
        CleaningOperationBatchActiveIntent proposed,OriginalSubscriptionCompletionCoverage coverage,CancellationToken token)
    {
        if(coverage is not CompletionEvidenceScope scope || !ReferenceEquals(scope.NativeStore,this))throw CompletionHeld();
        return ReserveSubscriptionActionBatchCoreAsync(proposed,scope,token);
    }

    private Task<OriginalMailingListFrozenActionBatch> ReserveSubscriptionActionBatchCoreAsync(
        CleaningOperationBatchActiveIntent proposed,CompletionEvidenceScope? completionCoverage,CancellationToken token)
    {
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:64L*1024*1024))throw InvalidFrozenCleaningProjection();
        var intent=OriginalCleaningBatchPolicy.SnapshotAndValidateCurrentActions(proposed);
        var plan=intent.CurrentActionsPlan!;var link=plan.Link;
        return RunSubscriptionActionBatchCommandAsync(link.CohortId,link.BatchId,async(connection,transaction,epoch,loan,cancellation)=>
        {
            var parent=await RequireSubscriptionCurrentParentAsync(connection,transaction,plan,epoch,loan,cancellation).ConfigureAwait(false);
            if(await ScalarAsync<long>(connection,"SELECT count(*) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$batch;",
                cancellation,transaction,("$parent",link.CohortId),("$batch",link.BatchId)).ConfigureAwait(false)!=0)
                throw new InvalidOperationException("Observe this exact child; do not create a replacement identity.");
            var members=await ReadFrozenCleaningMembersAsync(connection,transaction,parent.Id,link.FirstOrdinal,link.MemberCount,loan,cancellation).ConfigureAwait(false);
            if(members.Count!=link.MemberCount)throw InvalidFrozenCleaningProjection();
            // Every eligible remaining ordinal in this interval must occur once;
            // protected/unknown/changed coordinates remain full parent coverage.
            var remaining=await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND ordinal>=$first AND ordinal<$end
                    AND review_state='Eligible' AND review_generation=$generation
                    AND (($read=1 AND read_local_outcome='Unentered') OR ($read=0 AND outcome='Unentered'));
                """,cancellation,transaction,("$parent",parent.Id),("$first",link.FirstOrdinal),("$end",link.FirstOrdinal+link.MemberCount),
                ("$generation",link.ReviewGeneration),("$read",MailSubscriptionCurrentActionsFormat.HasRead(link.Actions)?1:0)).ConfigureAwait(false);
            if(remaining!=plan.Rows.Count)throw InvalidFrozenCleaningProjection();
            foreach(var row in plan.Rows)
            {
                var member=members[checked((int)(row.Ordinal-link.FirstOrdinal))];
                if(member.MessageId!=row.MessageId || member.MessageLocalIncarnationToken!=row.MessageLocalIncarnationToken ||
                    member.Review!=MailCleaningMemberReview.Eligible || member.ReviewGeneration!=link.ReviewGeneration ||
                    member.ReviewFingerprint!=row.ReviewFingerprint || member.CleanupHeld ||
                    member.Outcome is not (MailCleaningMemberOutcome.Unentered or MailCleaningMemberOutcome.Excluded))throw InvalidFrozenCleaningProjection();
                if(member.BatchId is not null && await ScalarAsync<long>(connection,"""
                    SELECT count(*) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$batch AND phase='Settled'
                        AND physical_settlement_known=1 AND file_retirement_known=1;
                    """,cancellation,transaction,("$parent",parent.Id),("$batch",member.BatchId)).ConfigureAwait(false)!=1)
                    throw new InvalidOperationException("A prior exact child publication or settlement remains held.");
            }
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,loan,cancellation).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,MailCleaningCohortStorageFormat.SelectedBudget);
            if(usage.Batches>=MailCleaningCohortStorageFormat.SelectedBudget.MaximumBatches)throw InvalidFrozenCleaningProjection();
            var bytes=OriginalCleaningBatchJson.EncodeRetainedCurrentActionsIntent(intent);
            try
            {
                if(completionCoverage is not null)RequireCompletionCoverageIntent(completionCoverage,intent,bytes);
                if(!(completionCoverage is null
                    ?MailSubscriptionCurrentActionsFormat.GuaranteesReadCompletionFromIntent(bytes.Length,plan)
                    :MailSubscriptionCurrentActionsFormat.GuaranteesReadCompletionAndEvidenceFromIntent(bytes.Length,plan)))
                    throw new InvalidOperationException("This group needs a smaller batch before it can start.");
                var digest=Convert.ToHexStringLower(SHA256.HashData(bytes));
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    INSERT INTO mail_cleaning_cohort_batches(cohort_id,id,first_ordinal,member_count,parent_revision,
                        review_generation,membership_sha256,review_sha256,destination_folder_id,destination_provider_path,
                        uses_published_headers,intent_sha256,intent_json,phase,revision,header_bytes,row_action_format)
                    VALUES($parent,$batch,$first,$count,$revision,$generation,$membership,$review,$destination,$path,
                        $published,$digest,$intent,'Reserved',1,0,2);
                    ""","The exact original subscription child was not reserved.",cancellation,
                    ("$parent",link.CohortId),("$batch",link.BatchId),("$first",link.FirstOrdinal),("$count",link.MemberCount),
                    ("$revision",link.ParentRevision),("$generation",link.ReviewGeneration),("$membership",link.MembershipFingerprint),
                    ("$review",link.ReviewFingerprint),("$destination",link.DestinationFolderId),("$path",link.DestinationProviderPath),
                    ("$published",link.UsesPublishedHeaders?1:0),("$digest",digest),("$intent",bytes)).ConfigureAwait(false);
                foreach(var row in plan.Rows)
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_members SET batch_id=$batch WHERE cohort_id=$parent AND ordinal=$ordinal
                            AND review_state='Eligible' AND operation_id IS NULL AND read_operation_id IS NULL AND cleanup_held=0 AND read_cleanup_held=0;
                        ""","The exact original subscription coordinate changed.",cancellation,("$batch",link.BatchId),("$parent",link.CohortId),
                        ("$ordinal",row.Ordinal)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,link.CohortId,link.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,loan,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,link.CohortId,link.BatchId,loan,cancellation).ConfigureAwait(false);
            }
            finally{CryptographicOperations.ZeroMemory(bytes);}
        },token,admission);
    }

    public Task<OriginalMailingListFrozenActionBatch> AcknowledgeOriginalMailingListCurrentActionPublicationAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken token) =>
        RunRetainedSubscriptionActionCommandAsync(publication,operation=>
        {
            if(!operation.FilePublicationKnown)throw InvalidFrozenCleaningProjection();
            var link=operation.Plan.Link;
            return RunSubscriptionActionBatchCommandAsync(link.CohortId,link.BatchId,async(connection,transaction,epoch,admission,cancellation)=>
            {
                var child=await RequireSubscriptionRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                if(child.Phase!=MailCleaningCohortBatchPhase.Reserved || child.FilePublicationKnown)throw InvalidFrozenCleaningProjection();
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohort_batches SET phase='PublicationKnown',file_publication_known=1,revision=revision+1
                    WHERE cohort_id=$parent AND id=$batch AND row_action_format=2 AND phase='Reserved' AND revision=$revision;
                    ""","The exact original subscription publication changed.",cancellation,("$parent",link.CohortId),
                    ("$batch",link.BatchId),("$revision",child.Revision)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,link.CohortId,link.BatchId,cancellation).ConfigureAwait(false);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,link.CohortId,link.BatchId,admission,cancellation).ConfigureAwait(false);
            },token);
        });

    public Task<OriginalMailingListFrozenActionBatch> RegisterOriginalMailingListCurrentActionEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,CancellationToken token) =>
        RunRetainedSubscriptionActionCommandAsync(publication,operation=>
        {
            if(!operation.AllowsEffects || !operation.FilePublicationKnown)throw InvalidFrozenCleaningProjection();
            var plan=operation.Plan;var row=plan.Rows.SingleOrDefault(value=>value.Ordinal==ordinal) ?? throw InvalidFrozenCleaningProjection();
            return RunSubscriptionActionBatchCommandAsync(plan.Link.CohortId,plan.Link.BatchId,async(connection,transaction,epoch,admission,cancellation)=>
            {
                _=await RequireSubscriptionCurrentParentAsync(connection,transaction,plan,epoch,admission,cancellation).ConfigureAwait(false);
                var child=await RequireSubscriptionRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                if(!child.FilePublicationKnown || child.Phase is not (MailCleaningCohortBatchPhase.PublicationKnown or MailCleaningCohortBatchPhase.Entered) ||
                    await ScalarAsync<long>(connection,"""
                        SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND batch_id=$batch AND
                            (cleanup_held!=0 OR read_cleanup_held!=0 OR read_provider_cleanup_held!=0 OR outcome='EffectUnconfirmed' OR read_local_outcome='Unconfirmed' OR
                             (operation_id IS NOT NULL AND physical_settlement_known!=1) OR (read_operation_id IS NOT NULL AND read_physical_settlement_known!=1));
                        """,cancellation,transaction,("$parent",plan.Link.CohortId),("$batch",plan.Link.BatchId)).ConfigureAwait(false)!=0)
                    throw new InvalidOperationException("The original prior entry or cleanup is not settled.");
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohort_members SET read_operation_id=$read,operation_id=$move,
                        read_local_outcome=CASE WHEN $read IS NULL THEN 'NotRequested' ELSE 'Unconfirmed' END,
                        outcome=CASE WHEN $move IS NULL THEN 'Excluded' ELSE 'EffectUnconfirmed' END,
                        physical_settlement_known=0,read_physical_settlement_known=0
                    WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND operation_id IS NULL AND read_operation_id IS NULL
                        AND cleanup_held=0 AND read_cleanup_held=0 AND review_state='Eligible';
                    ""","An original subscription entry already exists; do not repeat it.",cancellation,
                    ("$read",row.Read?.OperationId),("$move",row.MoveOperationId),("$parent",plan.Link.CohortId),
                    ("$ordinal",ordinal),("$batch",plan.Link.BatchId)).ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection,"""
                    UPDATE mail_cleaning_cohort_batches SET phase='Entered',revision=revision+1
                    WHERE cohort_id=$parent AND id=$batch AND row_action_format=2;
                    """,cancellation,transaction,("$parent",plan.Link.CohortId),("$batch",plan.Link.BatchId)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadSubscriptionActionBatchAsync(connection,transaction,plan.Link.CohortId,plan.Link.BatchId,admission,cancellation).ConfigureAwait(false);
            },token);
        });
}
