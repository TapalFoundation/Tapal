// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<OriginalMailingListFrozenBatch> RetainOriginalMailingListFrozenReceiptAsync(
        IRetainedOriginalCleaningBatchPublication publication,CleaningOperationBatchRecord proposed,CancellationToken token)
    {
        var operation=RetainFrozenCleaningPublication(publication);
        return RunAsync();
        async Task<OriginalMailingListFrozenBatch> RunAsync()
        {
            using(operation)
            {
                var receipt=operation.ActualReceipt ?? throw InvalidFrozenCleaningProjection();
                if(!OriginalCleaningBatchPolicy.SameBatch(receipt,proposed) ||
                    !MailCleaningCohortStorageFormat.SameLink(receipt.CohortLink,operation.Link))throw InvalidFrozenCleaningProjection();
                OriginalCleaningBatchPolicy.RequireFinalScope(operation.Intent,receipt);
                return await RunFrozenCleaningBatchCommandAsync(operation.Link.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
                {
                    var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                    if(child.Receipt is not null)
                    {
                        if(child.Phase is MailCleaningCohortBatchPhase.Settling or MailCleaningCohortBatchPhase.Settled or MailCleaningCohortBatchPhase.Held)
                        {
                            if(!OriginalCleaningBatchPolicy.SameBatch(child.Receipt,receipt))throw InvalidFrozenCleaningProjection();
                            return child;
                        }
                        OriginalCleaningBatchPolicy.RequireMonotonicLinkedReceipt(child.Receipt,receipt);
                    }
                    // Exactly the original typed receipt is retained. No empty
                    // item stub and no portable TPDD reconstruction is accepted.
                    if(!admission.Charge(workingBytes:256L*1024*1024))throw InvalidFrozenCleaningProjection();
                    var bytes=OriginalCleaningBatchJson.EncodeRetainedLinkedReceipt(receipt);
                    try
                    {
                        var fingerprint=Convert.ToHexStringLower(SHA256.HashData(bytes));
                        var members=await ReadFrozenCleaningMembersAsync(connection,transaction,child.Link.CohortId,
                            child.Link.FirstOrdinal,child.Link.MemberCount,admission,cancellation).ConfigureAwait(false);
                        foreach(var attempt in child.Link.Attempts)
                        {
                            var member=members[checked((int)(attempt.Ordinal-child.Link.FirstOrdinal))];
                            var item=receipt.Items.SingleOrDefault(row=>row.AccountId==attempt.AccountId && row.MessageId==attempt.MessageId)
                                ?? throw InvalidFrozenCleaningProjection();
                            if(member.BatchId!=child.Link.BatchId || member.OperationId is not null && member.OperationId!=attempt.OperationId ||
                                item.State==CleaningOperationItemState.CompletedLocalOnly && member.Outcome!=MailCleaningMemberOutcome.LocalCommitted ||
                                item.State==CleaningOperationItemState.QueuedForProviderReplay &&
                                    (member.Outcome!=MailCleaningMemberOutcome.ProviderQueued || member.QueueOperationId!=item.QueueOperationId) ||
                                item.State==CleaningOperationItemState.EffectUnconfirmed && member.Outcome is not
                                    (MailCleaningMemberOutcome.EffectUnconfirmed or MailCleaningMemberOutcome.LocalCommitted or MailCleaningMemberOutcome.ProviderQueued) ||
                                item.State==CleaningOperationItemState.Skipped && member.Outcome is not
                                    (MailCleaningMemberOutcome.Unentered or MailCleaningMemberOutcome.NoEffect))
                                throw InvalidFrozenCleaningProjection();
                        }
                        var held=operation.HasUnsettledBookkeeping || receipt.CleanupHeld || receipt.UnconfirmedCount!=0 ||
                            members.Any(row=>row.CleanupHeld || row.Outcome==MailCleaningMemberOutcome.EffectUnconfirmed);
                        await WriteLocalProfileRowAsync(connection,transaction,"""
                            UPDATE mail_cleaning_cohort_batches SET receipt_json=$receipt,receipt_sha256=$hash,
                                phase=$phase,revision=revision+1 WHERE cohort_id=$parent AND id=$batch AND phase IN('PublicationKnown','Entered');
                            ""","The exact original linked receipt changed.",cancellation,("$receipt",bytes),("$hash",fingerprint),
                            ("$phase",held?"Held":"Settling"),("$parent",child.Link.CohortId),("$batch",child.Link.BatchId)).ConfigureAwait(false);
                        await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,cancellation).ConfigureAwait(false);
                        RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                            MailCleaningCohortStorageFormat.SelectedBudget);
                        return await ReadFrozenCleaningBatchAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,admission,cancellation).ConfigureAwait(false);
                    }
                    finally {CryptographicOperations.ZeroMemory(bytes);}
                },token).ConfigureAwait(false);
            }
        }
    }

    public Task<OriginalMailingListFrozenBatch> AcknowledgeOriginalMailingListFrozenRetirementAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken token)
    {
        var operation=RetainFrozenCleaningPublication(publication);
        return RunAsync();
        async Task<OriginalMailingListFrozenBatch> RunAsync()
        {
            using(operation)
            {
                // This is a post-full-original-task observation of file retirement,
                // not permission to enter any further row effect.
                if(operation.AllowsEffects || !operation.FileRetirementKnown || !operation.PhysicalSettlementKnown ||
                    operation.ActualReceipt is not {CleanupHeld:false,UnconfirmedCount:0})throw InvalidFrozenCleaningProjection();
                return await RunFrozenCleaningBatchCommandAsync(operation.Link.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
                {
                    var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                    if(child.Phase!=MailCleaningCohortBatchPhase.Settling || child.Receipt is null ||
                        !OriginalCleaningBatchPolicy.SameBatch(child.Receipt,operation.ActualReceipt))throw InvalidFrozenCleaningProjection();
                    var debt=await ScalarAsync<long>(connection,"""
                        SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND batch_id=$batch AND
                            (cleanup_held!=0 OR outcome='EffectUnconfirmed' OR
                                (outcome IN('LocalCommitted','ProviderQueued','NoEffect') AND physical_settlement_known!=1));
                        """,cancellation,transaction,("$parent",child.Link.CohortId),("$batch",child.Link.BatchId)).ConfigureAwait(false);
                    if(debt!=0)throw new InvalidOperationException("The original row-task settlement is still held.");
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_batches SET phase='Settled',file_retirement_known=1,
                            physical_settlement_known=1,revision=revision+1 WHERE cohort_id=$parent AND id=$batch AND phase='Settling';
                        ""","The original linked file retirement changed.",cancellation,("$parent",child.Link.CohortId),
                        ("$batch",child.Link.BatchId)).ConfigureAwait(false);
                    await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,cancellation).ConfigureAwait(false);
                    RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                        MailCleaningCohortStorageFormat.SelectedBudget);
                    return await ReadFrozenCleaningBatchAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,admission,cancellation).ConfigureAwait(false);
                },token).ConfigureAwait(false);
            }
        }
    }

    public Task<MailCleaningCohortResult> ResumeOriginalMailingListFrozenCohortAsync(string cohortId,long expectedRevision,
        CancellationToken token) => RunFrozenCleaningCommandAsync(cohortId,async (connection,transaction,epoch,admission,cancellation)=>
    {
        var policy=MailCleaningCohortStorageFormat.SelectedBudget;
        var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation).ConfigureAwait(false);
        if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
        if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
            return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
        if(parent.Phase!=MailCleaningCohortPhase.Paused || parent.Revision!=expectedRevision || parent.Revision==long.MaxValue ||
            parent.SourceDatabaseEpoch!=epoch || parent.ReviewFingerprint is null ||
            !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,cancellation).ConfigureAwait(false) ||
            await FrozenCleaningHasUnsettledChildrenAsync(connection,transaction,cohortId,cancellation).ConfigureAwait(false))
            return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE mail_cleaning_cohorts SET phase='Approved',revision=revision+1 WHERE id=$id AND revision=$revision AND phase='Paused';
            ""","The original explicit Cleaning continuation changed.",cancellation,("$id",cohortId),("$revision",expectedRevision)).ConfigureAwait(false);
        await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,cancellation).ConfigureAwait(false);
        var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false);
        RequireFrozenCleaningUsageWithinPolicy(usage,policy);
        var current=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation).ConfigureAwait(false)
            ?? throw InvalidFrozenCleaningProjection();
        return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,usage,0,0,0));
    },token);

    public Task<MailCleaningCohortResult> CompleteOriginalMailingListFrozenCohortAsync(string cohortId,long expectedRevision,CancellationToken token) =>
        RunFrozenCleaningCommandAsync(cohortId,async (connection,transaction,epoch,admission,cancellation)=>
        {
            var policy=MailCleaningCohortStorageFormat.SelectedBudget;
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation).ConfigureAwait(false);
            if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
            if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
            if(parent.Phase!=MailCleaningCohortPhase.Approved || parent.Revision!=expectedRevision || parent.Revision==long.MaxValue ||
                await FrozenCleaningHasUnsettledChildrenAsync(connection,transaction,cohortId,cancellation).ConfigureAwait(false) ||
                await ScalarAsync<long>(connection,"""
                    SELECT count(*) FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                    WHERE m.cohort_id=$id AND m.review_state='Eligible' AND
                        ((p.row_action_format=1 AND m.outcome='Unentered') OR
                         (p.row_action_format=2 AND (((p.requested_actions & 1)!=0 AND m.read_local_outcome='Unentered') OR
                                                   ((p.requested_actions & 2)!=0 AND m.outcome='Unentered'))));
                    """,cancellation,transaction,("$id",cohortId)).ConfigureAwait(false)!=0)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            await WriteLocalProfileRowAsync(connection,transaction,"UPDATE mail_cleaning_cohorts SET phase='Terminal',revision=revision+1 WHERE id=$id AND revision=$revision;",
                "The complete original Cleaning settlement changed.",cancellation,("$id",cohortId),("$revision",expectedRevision)).ConfigureAwait(false);
            await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,cancellation).ConfigureAwait(false);
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,policy);
            var current=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,cancellation).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,usage,0,0,0));
        },token);

    public Task<bool> HasUnfinishedOriginalCleaningFrozenOverlapAsync(CleaningOperationBatchActiveIntent proposed,CancellationToken token)
    {
        // Reuse the original admission snapshot. This inspection cannot clear a
        // missing child or replace the actual file publication/effect owner.
        var loan=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!loan.Charge(workingBytes:64L*1024*1024))throw InvalidFrozenCleaningProjection();
        var intent=proposed.CurrentActionsPlan is null?OriginalCleaningBatchPolicy.SnapshotAndValidate(proposed,fullWidth:true,allowLinked:true):
            OriginalCleaningBatchPolicy.SnapshotAndValidateCurrentActions(proposed);
        return RunFrozenCleaningReadAsync(async (connection,transaction,epoch,admission,cancellation)=>
        {
            if(!admission.Charge(workingBytes:checked((intent.CurrentActionsPlan?.Rows.Count??intent.Items.Count)*128L+32768)))throw InvalidFrozenCleaningProjection();
            if(intent.SenderAddresses.Count!=0 && await ScalarAsync<long>(connection,
                "SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches WHERE phase NOT IN('Settled','ImportedInert'));",
                cancellation,transaction).ConfigureAwait(false)!=0)return true;
            var rows=intent.CurrentActionsPlan is { } current?current.Rows.Select(row=>(row.AccountId,row.MessageId)):
                intent.Items.Select(row=>(row.AccountId,row.MessageId));
            foreach(var row in rows)
                if(await ScalarAsync<long>(connection,"""
                    SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                        LEFT JOIN mail_cleaning_cohort_batches b ON b.cohort_id=m.cohort_id AND b.id=m.batch_id
                        WHERE p.source_account_id=$account COLLATE BINARY AND m.message_id=$message COLLATE BINARY
                            AND m.batch_id IS NOT NULL AND (b.id IS NULL OR b.phase NOT IN('Settled','ImportedInert') OR
                                (p.row_action_format=2 AND p.phase!='ImportedInert' AND
                                    (m.read_local_outcome='Unconfirmed' OR m.read_cleanup_held=1 OR m.read_provider_cleanup_held=1 OR
                                     m.read_provider_observation IN('Held','Unconfirmed')))));
                    """,cancellation,transaction,("$account",row.AccountId),("$message",row.MessageId)).ConfigureAwait(false)!=0)return true;
            return false;
        },token,loan);
    }

    // SAME compiled member debt in continuation and account removal. No
    // parameters, caller SQL, row factories or native working grant. The
    // intentionally narrower overlap predicate remains separate.
    private const string OriginalCleaningReadMemberDebtSql =
        "read_cleanup_held!=0 OR read_provider_cleanup_held!=0 OR read_local_outcome='Unconfirmed' OR " +
        "(read_operation_id IS NOT NULL AND read_physical_settlement_known!=1) OR " +
        "read_provider_observation IN('Held','Unconfirmed')";

    private async Task<bool> FrozenCleaningHasUnsettledChildrenAsync(SqliteConnection connection,SqliteTransaction transaction,
        string cohortId,CancellationToken token) => await ScalarAsync<long>(connection,$$"""
            SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND
                (phase!='Settled' OR file_retirement_known!=1 OR physical_settlement_known!=1 OR
                    receipt_json IS NULL OR receipt_sha256 IS NULL)) OR
                EXISTS(SELECT 1 FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND
                    (cleanup_held!=0 OR outcome='EffectUnconfirmed' OR
                        (operation_id IS NOT NULL AND physical_settlement_known!=1) OR
                        {{OriginalCleaningReadMemberDebtSql}}));
            """,token,transaction,("$parent",cohortId)).ConfigureAwait(false)!=0;
}
