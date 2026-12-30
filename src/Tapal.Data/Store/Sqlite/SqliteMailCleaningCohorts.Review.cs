// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private Task<MailCleaningCohortResult> RunFrozenCleaningCommandAsync(string cohortId,
        Func<SqliteConnection,SqliteTransaction,string,MailCleaningCohortStorageAdmission,CancellationToken,Task<MailCleaningCohortResult>> body,
        CancellationToken token)
    {
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:32768))throw InvalidFrozenCleaningProjection();
        return Task.Run(()=>RunLocalProfileTransactionAsync(write:true,
            (connection,transaction,epoch,cancellation)=>body(connection,transaction,epoch,admission,cancellation),
            token,configureConnection:null,
            acknowledgedCleanup:(known,failures)=>new MailCleaningCohortAcknowledgedCleanupException(known,failures),
            commitUncertain:error=>new MailCleaningCohortCommitUncertainException(cohortId,error),
            unavailableIdentityMessage:"The original frozen Cleaning database identity is unavailable."),token);
    }

    public Task<MailCleaningCohortResult> BeginOriginalMailingListFrozenReviewAsync(
        string cohortId,long expectedRevision,bool publishedHeaders,CancellationToken cancellationToken) =>
        RunFrozenCleaningCommandAsync(cohortId,async (connection,transaction,epoch,admission,token)=>
        {
            var policy=MailCleaningCohortStorageFormat.SelectedBudget;
            var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false);
            if(parent is null)return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable,null,policy);
            if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.ImportedInert,parent,policy);
            if(parent.Revision!=expectedRevision || parent.Revision==long.MaxValue || parent.ReviewGeneration==long.MaxValue ||
                parent.SourceDatabaseEpoch!=epoch ||
                !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,token).ConfigureAwait(false) ||
                await ScalarAsync<long>(connection,"""
                    SELECT EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches WHERE cohort_id=$id AND
                        phase IN('Reserved','PublicationKnown','Entered','Settling','Held'));
                    """,token,transaction,("$id",cohortId)).ConfigureAwait(false)!=0)
                return FrozenCleaningHeld(MailCleaningCohortDisposition.CurrentnessHeld,parent,policy);
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false);
            var generation=parent.ReviewGeneration+1;
            // Every mode change starts an explicit new generation/root. Existing
            // effect/queue/cleanup facts and old child receipts are NOT reset.
            await ExecuteNonQueryAsync(connection,"""
                UPDATE mail_cleaning_cohort_members SET review_generation=$generation,
                    review_state='Unreviewed',review_sha256=NULL WHERE cohort_id=$id;
                """,token,transaction,("$generation",generation),("$id",cohortId)).ConfigureAwait(false);
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohorts SET revision=revision+1,review_generation=$generation,
                    uses_published_headers=$published,phase='Reviewing',review_sha256=NULL,
                    reviewed_count=0,eligible_count=0,protected_count=0,unknown_count=0,changed_count=0
                WHERE id=$id AND revision=$revision;
                ""","The frozen Cleaning review generation changed.",token,("$generation",generation),
                ("$published",publishedHeaders?1:0),("$id",cohortId),("$revision",expectedRevision)).ConfigureAwait(false);
            if(parent.Counts.Frozen==0)
            {
                var empty=parent with {Revision=parent.Revision+1,ReviewGeneration=generation,
                    UsesPublishedHeaders=publishedHeaders,Phase=MailCleaningCohortPhase.Reviewing};
                var root=await ComputeFrozenCleaningReviewRootAsync(connection,transaction,empty,admission,token).ConfigureAwait(false);
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    UPDATE mail_cleaning_cohorts SET phase='ReviewComplete',review_sha256=$root
                    WHERE id=$id AND review_generation=$generation AND frozen_count=0;
                    ""","The empty complete review changed.",token,("$root",root),("$id",cohortId),("$generation",generation)).ConfigureAwait(false);
            }
            await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,token).ConfigureAwait(false);
            var actualUsage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,token).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(actualUsage,policy);
            var current=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false)
                ?? throw InvalidFrozenCleaningProjection();
            return new(MailCleaningCohortDisposition.Complete,current,FrozenCapacity(policy,actualUsage,0,0,0));
        },cancellationToken);

    private async Task RefreshFrozenCleaningFieldChargesAsync(SqliteConnection connection,
        SqliteTransaction transaction,string cohortId,CancellationToken token)
    {
        var memberCharge=SqliteSubscriptionCurrentActionCharges.MemberSql;
        var parentCharge=SqliteSubscriptionCurrentActionCharges.ParentSql;
        await ExecuteNonQueryAsync(connection,
            "UPDATE mail_cleaning_cohorts AS p SET member_bytes=(SELECT coalesce(sum("+memberCharge+
            "),0) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id),header_bytes=("+parentCharge+") WHERE p.id=$id;",
            token,transaction,("$id",cohortId)).ConfigureAwait(false);
    }

    private static void RequireFrozenCleaningUsageWithinPolicy(FrozenCleaningUsage u,MailCleaningCohortStorageBudget p)
    {
        if(u.Cohorts<0 || u.ParentBytes<0 || u.Members<0 || u.MemberBytes<0 || u.Batches<0 ||
            u.BatchBytes<0 || u.IntentBytes<0 || u.ReceiptBytes<0 || u.Cohorts>p.MaximumCohorts ||
            u.ParentBytes>p.MaximumParentBytes || u.Members>p.MaximumMembers || u.MemberBytes>p.MaximumMemberBytes ||
            u.Batches>p.MaximumBatches || u.BatchBytes>p.MaximumBatchBytes || u.IntentBytes>p.MaximumIntentBytes ||
            u.ReceiptBytes>p.MaximumReceiptBytes || u.StoredBytes>p.MaximumStoredBytes)
            throw new InvalidDataException("The complete frozen Cleaning mutation exceeds its retained field policy.");
    }
}
