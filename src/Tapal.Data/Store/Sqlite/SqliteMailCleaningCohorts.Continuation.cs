// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<MailCleaningCohortContinuationObservation> InspectOriginalMailingListFrozenContinuationAsync(
        IRetainedOriginalCleaningCohortInspection inspection,CancellationToken token) =>
        InspectOriginalCleaningContinuationCoreAsync(inspection,1,token);

    public async Task<MailSubscriptionCurrentActionContinuationObservation> InspectOriginalMailingListCurrentActionContinuationAsync(
        IRetainedOriginalCleaningCohortInspection inspection,CancellationToken token)
    {
        var observed=await InspectOriginalCleaningContinuationCoreAsync(inspection,2,token).ConfigureAwait(false);
        return new(observed.Cohort,observed.Disposition,observed.RemainingCount,observed.Cohort?.CurrentActionCounts)
            {RecoveryBatchId=observed.RecoveryBatchId};
    }

    private Task<MailCleaningCohortContinuationObservation> InspectOriginalCleaningContinuationCoreAsync(
        IRetainedOriginalCleaningCohortInspection inspection,int requiredFormat,CancellationToken token)
    {
        var retained=(originalCleaningBatchIssuer ?? throw new InvalidOperationException("The original Cleaning publisher is unavailable."))
            .RetainOriginalCleaningInspection(inspection,this);
        return RunAsync();
        async Task<MailCleaningCohortContinuationObservation> RunAsync()
        {
            using(retained)
                return await RunFrozenCleaningReadAsync<MailCleaningCohortContinuationObservation>(async (connection,transaction,epoch,admission,cancellation)=>
                {
                    var proposed=retained.Parent;
                    var parent=await ReadFrozenCleaningParentAsync(connection,transaction,proposed.Id,admission,cancellation).ConfigureAwait(false);
                    if(parent is null)return new(null,MailCleaningCohortContinuationDisposition.Unavailable,null);
                    if(parent.RowActionFormat!=requiredFormat)return new(parent,MailCleaningCohortContinuationDisposition.Unavailable,null);
                    var remaining=await ScalarAsync<long>(connection,"""
                        SELECT count(*) FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                        WHERE m.cohort_id=$id AND m.review_state='Eligible' AND m.review_generation=$generation AND
                            m.cleanup_held=0 AND m.read_cleanup_held=0 AND
                            ((p.row_action_format=1 AND m.outcome='Unentered' AND m.operation_id IS NULL) OR
                             (p.row_action_format=2 AND
                                (((p.requested_actions & 1)!=0 AND m.read_local_outcome='Unentered' AND m.read_operation_id IS NULL) OR
                                 ((p.requested_actions & 2)!=0 AND m.outcome='Unentered' AND m.operation_id IS NULL))));
                        """,cancellation,transaction,("$id",parent.Id),("$generation",parent.ReviewGeneration)).ConfigureAwait(false);
                    if(remaining<0 || remaining>parent.Counts.Frozen)throw InvalidFrozenCleaningProjection();
                    if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                        return new(parent,MailCleaningCohortContinuationDisposition.ImportedInert,remaining);
                    if(parent.RowActionFormat!=proposed.RowActionFormat || parent.CurrentActions!=proposed.CurrentActions ||
                        parent.Revision!=proposed.Revision || parent.ReviewGeneration!=proposed.ReviewGeneration ||
                        parent.MembershipFingerprint!=proposed.MembershipFingerprint || parent.ReviewFingerprint!=proposed.ReviewFingerprint ||
                        parent.SourceDatabaseEpoch!=epoch || parent.SourceScope!=proposed.SourceScope ||
                        !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,cancellation).ConfigureAwait(false))
                        return new(parent,MailCleaningCohortContinuationDisposition.SourceChanged,remaining);
                    var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false);
                    RequireFrozenCleaningUsageWithinPolicy(usage,MailCleaningCohortStorageFormat.SelectedBudget);
                    if(parent.Phase==MailCleaningCohortPhase.ReviewComplete && parent.Counts.Reviewed==parent.Counts.Frozen && parent.Counts.Eligible==0)
                        return new(parent,MailCleaningCohortContinuationDisposition.NoRemaining,0);
                    if(parent.Phase is not (MailCleaningCohortPhase.Approved or MailCleaningCohortPhase.Paused or MailCleaningCohortPhase.Terminal) ||
                        parent.ReviewFingerprint is null)
                        return new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                    if(await FrozenCleaningHasUnsettledChildrenAsync(connection,transaction,parent.Id,cancellation).ConfigureAwait(false))
                    {
                        var recoverable=await ObserveFrozenCleaningRecordingRecoveryAsync(connection,transaction,parent,retained,
                            remaining,admission,cancellation).ConfigureAwait(false);
                        return recoverable ?? new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                    }
                    // The original complete encrypted intent snapshot remains
                    // retained under the SAME file/account owners. A sender-only
                    // unresolved action conservatively holds this new workflow.
                    foreach(var intent in retained.ActualFileIntents)
                    {
                        if((intent.CurrentActionsPlan?.Link.CohortId??intent.CohortLink?.CohortId)==parent.Id || intent.SenderAddresses.Count!=0)
                            return new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                        foreach(var row in CleaningIntentSourceRows(intent))
                            if(row.AccountId==parent.SourceScope.AccountId && await ScalarAsync<long>(connection,"""
                                SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND message_id=$message COLLATE BINARY);
                                """,cancellation,transaction,("$parent",parent.Id),("$message",row.MessageId)).ConfigureAwait(false)!=0)
                                return new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                    }
                    // Validate every retained child's exact same-Domain intent,
                    // receipt and roots in bounded keyset pages of this SAME
                    // snapshot. No rolling50 file history is parent authority.
                    string? after=null;long visited=0;
                    while(true)
                    {
                        if(!admission.Charge(workingBytes:256*128L+8192))throw InvalidFrozenCleaningProjection();
                        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,cancellation).ConfigureAwait(false);
                        var ids=await ReadLocalProfileRowsAsync(connection,transaction,"""
                            SELECT typeof(id),length(CAST(id AS BLOB)),CAST(id AS BLOB) FROM mail_cleaning_cohort_batches
                            WHERE cohort_id=$parent AND ($after IS NULL OR id>$after COLLATE BINARY)
                            ORDER BY id COLLATE BINARY LIMIT 256;
                            """,reader=>FrozenCleaningStoredText(reader,0,32,encoding,admission)!,256,cancellation,
                            ("$parent",parent.Id),("$after",after)).ConfigureAwait(false);
                        if(ids.Count==0)break;
                        foreach(var id in ids)
                        {
                            if(++visited>MailCleaningCohortStorageFormat.SelectedBudget.MaximumBatches)throw InvalidFrozenCleaningProjection();
                            var child=await ReadCleaningContinuationChildAsync(connection,transaction,parent,id,admission,cancellation).ConfigureAwait(false);
                            if(child.Phase!=MailCleaningCohortBatchPhase.Settled || !child.FileRetirementKnown || !child.PhysicalSettlementKnown ||
                                child.Intent is null || child.Receipt is not {CleanupHeld:false,UnconfirmedCount:0})
                                return new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                            OriginalCleaningBatchPolicy.RequireFinalScope(child.Intent,child.Receipt);
                            if(child.MembershipFingerprint!=parent.MembershipFingerprint)
                                throw InvalidFrozenCleaningProjection();
                        }
                        after=ids[^1];
                    }
                    if(remaining==0)return new(parent,MailCleaningCohortContinuationDisposition.NoRemaining,0);
                    if(parent.Phase==MailCleaningCohortPhase.Terminal)
                        return new(parent,MailCleaningCohortContinuationDisposition.Held,remaining);
                    return new(parent,MailCleaningCohortContinuationDisposition.Ready,remaining);
                },token,requireCleanObservation:requiredFormat==2).ConfigureAwait(false);
        }
    }
    private async Task<MailCleaningCohortContinuationObservation?> ObserveFrozenCleaningRecordingRecoveryAsync(
        SqliteConnection connection,SqliteTransaction transaction,OriginalMailingListFrozenCohort parent,
        IRetainedOriginalCleaningCohortInspectionOperation inspection,long remaining,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(!admission.Charge(workingBytes:8192))throw InvalidFrozenCleaningProjection();
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var ids=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(id),length(CAST(id AS BLOB)),CAST(id AS BLOB) FROM mail_cleaning_cohort_batches
            WHERE cohort_id=$parent AND phase!='Settled' ORDER BY id COLLATE BINARY LIMIT 2;
            """,reader=>FrozenCleaningStoredText(reader,0,32,encoding,admission)!,2,token,("$parent",parent.Id)).ConfigureAwait(false);
        if(ids.Count!=1)return null;
        var child=await ReadCleaningContinuationChildAsync(connection,transaction,parent,ids[0],admission,token).ConfigureAwait(false);
        if(child.Phase!=MailCleaningCohortBatchPhase.Settling || !child.FilePublicationKnown ||
            child.Intent is null || child.Receipt is not {CleanupHeld:false,UnconfirmedCount:0} receipt ||
            await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND
                    (cleanup_held!=0 OR outcome='EffectUnconfirmed' OR read_cleanup_held!=0 OR read_provider_cleanup_held!=0 OR
                        read_local_outcome='Unconfirmed' OR (operation_id IS NOT NULL AND physical_settlement_known!=1) OR
                        (read_operation_id IS NOT NULL AND read_physical_settlement_known!=1));
                """,token,transaction,("$parent",parent.Id)).ConfigureAwait(false)!=0)return null;
        OriginalCleaningBatchPolicy.RequireFinalScope(child.Intent,receipt);
        var own=inspection.ActualFileIntents.SingleOrDefault(intent=>intent.Id==child.BatchId);
        var history=inspection.ActualFileHistory.SingleOrDefault(batch=>batch.Id==child.BatchId);
        if(own is not null && !OriginalCleaningBatchPolicy.SameIntent(own,child.Intent) ||
            history is not null && !CleaningHistoryCoversCurrent(child.Intent,history,receipt,parent.RowActionFormat) || own is null && history is null)return null;
        foreach(var intent in inspection.ActualFileIntents)
        {
            if(intent.Id==child.BatchId)continue;
            if((intent.CurrentActionsPlan?.Link.CohortId??intent.CohortLink?.CohortId)==parent.Id || intent.SenderAddresses.Count!=0)return null;
            foreach(var row in CleaningIntentSourceRows(intent))
                if(row.AccountId==parent.SourceScope.AccountId && await ScalarAsync<long>(connection,"""
                    SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND message_id=$message COLLATE BINARY);
                    """,token,transaction,("$parent",parent.Id),("$message",row.MessageId)).ConfigureAwait(false)!=0)return null;
        }
        return new(parent,MailCleaningCohortContinuationDisposition.RecoveryAvailable,remaining)
            {RecoveryBatchId=child.BatchId};
    }

    private static IEnumerable<(string AccountId,string MessageId)> CleaningIntentSourceRows(CleaningOperationBatchActiveIntent intent) =>
        intent.CurrentActionsPlan is { } plan?plan.Rows.Select(row=>(row.AccountId,row.MessageId)):
            intent.Items.Select(row=>(row.AccountId,row.MessageId));

    private sealed record CleaningContinuationChild(string CohortId,string BatchId,string MembershipFingerprint,
        MailCleaningCohortBatchPhase Phase,bool FilePublicationKnown,bool FileRetirementKnown,bool PhysicalSettlementKnown,
        CleaningOperationBatchActiveIntent Intent,CleaningOperationBatchRecord? Receipt);

    private async Task<CleaningContinuationChild> ReadCleaningContinuationChildAsync(SqliteConnection connection,
        SqliteTransaction transaction,OriginalMailingListFrozenCohort parent,string id,MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        if(parent.RowActionFormat==2)
        {
            var child=await ReadSubscriptionActionBatchAsync(connection,transaction,parent.Id,id,admission,token).ConfigureAwait(false);
            return new(child.Link.CohortId,child.Link.BatchId,child.Link.MembershipFingerprint,child.Phase,child.FilePublicationKnown,
                child.FileRetirementKnown,child.PhysicalSettlementKnown,child.Intent,child.Receipt);
        }
        var legacy=await ReadFrozenCleaningBatchAsync(connection,transaction,parent.Id,id,admission,token).ConfigureAwait(false);
        return new(legacy.Link.CohortId,legacy.Link.BatchId,legacy.Link.MembershipFingerprint,legacy.Phase,legacy.FilePublicationKnown,
            legacy.FileRetirementKnown,legacy.PhysicalSettlementKnown,legacy.Intent ?? throw InvalidFrozenCleaningProjection(),legacy.Receipt);
    }

    private static bool CleaningHistoryCoversCurrent(CleaningOperationBatchActiveIntent intent,CleaningOperationBatchRecord history,
        CleaningOperationBatchRecord current,int rowActionFormat)
    {
        if(rowActionFormat==1)return OriginalCleaningBatchPolicy.SameBatch(history,current);
        try
        {
            OriginalCleaningBatchPolicy.RequireCurrentActionsFinalScope(intent,history);
            OriginalCleaningBatchPolicy.RequireMonotonicCurrentActionsReceipt(history,current);
            return true;
        }
        catch(InvalidDataException){return false;}
    }

}
