// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private Task<OriginalMailingListFrozenBatch> RunFrozenCleaningBatchCommandAsync(string cohortId,
        Func<SqliteConnection,SqliteTransaction,string,MailCleaningCohortStorageAdmission,CancellationToken,Task<OriginalMailingListFrozenBatch>> body,
        CancellationToken token)
    {
        var admission=new MailCleaningCohortStorageAdmission(MailCleaningCohortStorageFormat.SelectedBudget);
        if(!admission.Charge(workingBytes:32768))throw InvalidFrozenCleaningProjection();
        return Task.Run(()=>RunLocalProfileTransactionAsync(write:true,
            (connection,transaction,epoch,cancellation)=>body(connection,transaction,epoch,admission,cancellation),token,
            configureConnection:null,acknowledgedCleanup:(known,failures)=>new MailCleaningCohortBatchAcknowledgedCleanupException(known,failures),
            commitUncertain:error=>new MailCleaningCohortCommitUncertainException(cohortId,error),
            unavailableIdentityMessage:"The original linked Cleaning database identity is unavailable."),token);
    }

    public Task<OriginalMailingListFrozenBatch> ReserveOriginalMailingListFrozenBatchAsync(
        OriginalCleaningCohortBatchLink link,CleaningOperationBatchActiveIntent proposed,CancellationToken token)
    {
        var intent=OriginalCleaningBatchPolicy.SnapshotAndValidateExactMove(proposed,allowLinked:true);
        var captured=MailCleaningCohortStorageFormat.SnapshotLink(link) ?? throw new ArgumentNullException(nameof(link));
        if(intent.Id!=captured.BatchId || !MailCleaningCohortStorageFormat.SameLink(captured,intent.CohortLink))
            throw new ArgumentException("The exact original child intent is required.");
        return RunFrozenCleaningBatchCommandAsync(captured.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
        {
            var parent=await RequireFrozenCleaningCurrentParentAsync(connection,transaction,captured,epoch,admission,cancellation).ConfigureAwait(false);
            if(await ScalarAsync<long>(connection,"SELECT count(*) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$id;",
                cancellation,transaction,("$parent",parent.Id),("$id",captured.BatchId)).ConfigureAwait(false)!=0)
                throw new InvalidOperationException("The same Cleaning child is already retained. Observe it; do not re-enter its effects.");
            var members=await ReadFrozenCleaningMembersAsync(connection,transaction,parent.Id,captured.FirstOrdinal,captured.MemberCount,
                admission,cancellation).ConfigureAwait(false);
            foreach(var attempt in captured.Attempts)
            {
                var member=members[checked((int)(attempt.Ordinal-captured.FirstOrdinal))];
                if(member.MessageId!=attempt.MessageId || member.MessageLocalIncarnationToken!=attempt.MessageLocalIncarnationToken ||
                    attempt.AccountId!=parent.SourceScope.AccountId || member.ReviewGeneration!=parent.ReviewGeneration ||
                    member.Review!=MailCleaningMemberReview.Eligible || member.Outcome!=MailCleaningMemberOutcome.Unentered ||
                    member.OperationId is not null || member.CleanupHeld ||
                    member.BatchId is not null && await ScalarAsync<long>(connection,"""
                        SELECT count(*) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$id AND
                            phase='Settled' AND file_retirement_known=1 AND physical_settlement_known=1;
                        """,cancellation,transaction,("$parent",parent.Id),("$id",member.BatchId)).ConfigureAwait(false)!=1)
                    throw new InvalidOperationException("A prior coordinate or its file/physical settlement remains held.");
            }
            var usage=await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false);
            RequireFrozenCleaningUsageWithinPolicy(usage,MailCleaningCohortStorageFormat.SelectedBudget);
            if(usage.Batches>=MailCleaningCohortStorageFormat.SelectedBudget.MaximumBatches ||
                !admission.Charge(workingBytes:64L*1024*1024))throw InvalidFrozenCleaningProjection();
            var bytes=OriginalCleaningBatchJson.EncodeRetainedLinkedIntent(intent);
            try
            {
                var fingerprint=Convert.ToHexStringLower(SHA256.HashData(bytes));
                await WriteLocalProfileRowAsync(connection,transaction,"""
                    INSERT INTO mail_cleaning_cohort_batches(cohort_id,id,first_ordinal,member_count,parent_revision,
                        review_generation,membership_sha256,review_sha256,destination_folder_id,destination_provider_path,
                        uses_published_headers,intent_sha256,intent_json,phase,revision,header_bytes)
                    VALUES($parent,$id,$first,$count,$revision,$generation,$membership,$review,$destination,$path,
                        $published,$intentHash,$intent,'Reserved',1,0);
                    ""","The exact linked Cleaning child was not reserved.",cancellation,
                    ("$parent",parent.Id),("$id",captured.BatchId),("$first",captured.FirstOrdinal),("$count",captured.MemberCount),
                    ("$revision",captured.ParentRevision),("$generation",captured.ReviewGeneration),("$membership",captured.MembershipFingerprint),
                    ("$review",captured.ReviewFingerprint),("$destination",captured.DestinationFolderId),("$path",captured.DestinationProviderPath),
                    ("$published",captured.UsesPublishedHeaders?1:0),("$intentHash",fingerprint),("$intent",bytes)).ConfigureAwait(false);
                // Reservation assigns no entry/effect outcome. An original file
                // failure keeps this exact child as a global unfinished hold.
                foreach(var attempt in captured.Attempts)
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_members SET batch_id=$batch WHERE cohort_id=$parent AND ordinal=$ordinal
                            AND outcome='Unentered' AND operation_id IS NULL;
                        ""","The exact frozen child coordinate changed.",cancellation,("$batch",captured.BatchId),
                        ("$parent",parent.Id),("$ordinal",attempt.Ordinal)).ConfigureAwait(false);
                await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,parent.Id,captured.BatchId,cancellation).ConfigureAwait(false);
                RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                    MailCleaningCohortStorageFormat.SelectedBudget);
                return await ReadFrozenCleaningBatchAsync(connection,transaction,parent.Id,captured.BatchId,admission,cancellation).ConfigureAwait(false);
            }
            finally {CryptographicOperations.ZeroMemory(bytes);}
        },token);
    }

    public Task<OriginalMailingListFrozenBatch> ObserveOriginalMailingListFrozenBatchAsync(string cohortId,string batchId,
        CancellationToken token) => RunFrozenCleaningReadAsync((connection,transaction,epoch,admission,cancellation)=>
            ReadFrozenCleaningBatchAsync(connection,transaction,cohortId,batchId,admission,cancellation),token);

    private IRetainedOriginalCleaningBatchOperation RetainFrozenCleaningPublication(IRetainedOriginalCleaningBatchPublication publication) =>
        (originalCleaningBatchIssuer ?? throw new InvalidOperationException("The original Cleaning publisher is unavailable."))
            .RetainOriginalCleaningBatch(publication,this);

    public Task<OriginalMailingListFrozenBatch> AcknowledgeOriginalMailingListFrozenPublicationAsync(
        IRetainedOriginalCleaningBatchPublication publication,CancellationToken token)
    {
        // The retained original private owner remains active for the ENTIRE Task.
        var operation=RetainFrozenCleaningPublication(publication);
        return RunAsync();
        async Task<OriginalMailingListFrozenBatch> RunAsync()
        {
            using(operation)
            {
                if(!operation.FilePublicationKnown || !operation.AllowsEffects)throw InvalidFrozenCleaningProjection();
                return await RunFrozenCleaningBatchCommandAsync(operation.Link.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
                {
                    _=await RequireFrozenCleaningCurrentParentAsync(connection,transaction,operation.Link,epoch,admission,cancellation).ConfigureAwait(false);
                    var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                    if(child.Phase!=MailCleaningCohortBatchPhase.Reserved || child.FilePublicationKnown)
                        throw new InvalidOperationException("The exact child publication already has a retained outcome.");
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_batches SET phase='PublicationKnown',file_publication_known=1,revision=revision+1
                        WHERE cohort_id=$parent AND id=$id AND phase='Reserved' AND revision=$revision;
                        ""","The exact child publication changed.",cancellation,("$parent",child.Link.CohortId),
                        ("$id",child.Link.BatchId),("$revision",child.Revision)).ConfigureAwait(false);
                    await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,cancellation).ConfigureAwait(false);
                    return await ReadFrozenCleaningBatchAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,admission,cancellation).ConfigureAwait(false);
                },token).ConfigureAwait(false);
            }
        }
    }

    public Task<OriginalMailingListFrozenBatch> RegisterOriginalMailingListFrozenEntryAsync(
        IRetainedOriginalCleaningBatchPublication publication,long ordinal,string operationId,CancellationToken token)
    {
        var operation=RetainFrozenCleaningPublication(publication);
        return RunAsync();
        async Task<OriginalMailingListFrozenBatch> RunAsync()
        {
            using(operation)
            {
                if(!operation.AllowsEffects || !operation.FilePublicationKnown)throw InvalidFrozenCleaningProjection();
                var attempt=operation.Link.Attempts.SingleOrDefault(row=>row.Ordinal==ordinal && row.OperationId==operationId)
                    ?? throw InvalidFrozenCleaningProjection();
                return await RunFrozenCleaningBatchCommandAsync(operation.Link.CohortId,async (connection,transaction,epoch,admission,cancellation)=>
                {
                    _=await RequireFrozenCleaningCurrentParentAsync(connection,transaction,operation.Link,epoch,admission,cancellation).ConfigureAwait(false);
                    var child=await RequireFrozenCleaningRetainedChildAsync(connection,transaction,operation,admission,cancellation).ConfigureAwait(false);
                    if(!child.FilePublicationKnown || child.Phase is not (MailCleaningCohortBatchPhase.PublicationKnown or MailCleaningCohortBatchPhase.Entered) ||
                        await ScalarAsync<long>(connection,"""
                            SELECT count(*) FROM mail_cleaning_cohort_members WHERE cohort_id=$parent AND batch_id=$batch AND
                                (cleanup_held!=0 OR outcome='EffectUnconfirmed' OR
                                    (operation_id IS NOT NULL AND physical_settlement_known!=1));
                            """,cancellation,transaction,("$parent",child.Link.CohortId),("$batch",child.Link.BatchId)).ConfigureAwait(false)!=0)
                        throw new InvalidOperationException("The exact child is not available for a new entry.");
                    await WriteLocalProfileRowAsync(connection,transaction,"""
                        UPDATE mail_cleaning_cohort_members SET operation_id=$operation,outcome='EffectUnconfirmed',physical_settlement_known=0
                        WHERE cohort_id=$parent AND ordinal=$ordinal AND batch_id=$batch AND outcome='Unentered'
                            AND operation_id IS NULL AND cleanup_held=0;
                        ""","A prior exact entry is uncertain; no new effect was entered.",cancellation,("$operation",operationId),
                        ("$parent",child.Link.CohortId),("$ordinal",ordinal),("$batch",child.Link.BatchId)).ConfigureAwait(false);
                    await ExecuteNonQueryAsync(connection,"""
                        UPDATE mail_cleaning_cohort_batches SET phase='Entered',revision=revision+1
                        WHERE cohort_id=$parent AND id=$batch;
                        """,cancellation,transaction,("$parent",child.Link.CohortId),("$batch",child.Link.BatchId)).ConfigureAwait(false);
                    await RefreshFrozenCleaningBatchChargesAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,cancellation).ConfigureAwait(false);
                    RequireFrozenCleaningUsageWithinPolicy(await ReadFrozenCleaningUsageAsync(connection,transaction,admission,cancellation).ConfigureAwait(false),
                        MailCleaningCohortStorageFormat.SelectedBudget);
                    return await ReadFrozenCleaningBatchAsync(connection,transaction,child.Link.CohortId,child.Link.BatchId,admission,cancellation).ConfigureAwait(false);
                },token).ConfigureAwait(false);
            }
        }
    }

    private async Task<OriginalMailingListFrozenCohort> RequireFrozenCleaningCurrentParentAsync(SqliteConnection connection,
        SqliteTransaction transaction,OriginalCleaningCohortBatchLink link,string epoch,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        var parent=await ReadFrozenCleaningParentAsync(connection,transaction,link.CohortId,admission,token).ConfigureAwait(false)
            ?? throw InvalidFrozenCleaningProjection();
        if(parent.Phase!=MailCleaningCohortPhase.Approved || parent.SourceDatabaseEpoch!=epoch ||
            parent.Revision!=link.ParentRevision || parent.ReviewGeneration!=link.ReviewGeneration ||
            parent.MembershipFingerprint!=link.MembershipFingerprint || parent.ReviewFingerprint!=link.ReviewFingerprint ||
            parent.UsesPublishedHeaders!=link.UsesPublishedHeaders || parent.DestinationFolderId!=link.DestinationFolderId ||
            parent.DestinationProviderPath!=link.DestinationProviderPath ||
            !await MatchesOriginalCleaningScopeAsync(connection,transaction,parent.SourceScope,token).ConfigureAwait(false))
            throw new InvalidOperationException("The original complete Cleaning consent is unavailable or paused.");
        return parent;
    }

    private async Task<OriginalMailingListFrozenBatch> RequireFrozenCleaningRetainedChildAsync(SqliteConnection connection,
        SqliteTransaction transaction,IRetainedOriginalCleaningBatchOperation operation,
        MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        var child=await ReadFrozenCleaningBatchAsync(connection,transaction,operation.Link.CohortId,operation.Link.BatchId,admission,token).ConfigureAwait(false);
        if(child.Phase==MailCleaningCohortBatchPhase.ImportedInert || !MailCleaningCohortStorageFormat.SameLink(child.Link,operation.Link) ||
            child.IntentFingerprint!=operation.IntentFingerprint || child.Intent is null ||
            !OriginalCleaningBatchPolicy.SameIntent(child.Intent,operation.Intent))throw InvalidFrozenCleaningProjection();
        return child;
    }

    private async Task RefreshFrozenCleaningBatchChargesAsync(SqliteConnection connection,SqliteTransaction transaction,
        string cohortId,string batchId,CancellationToken token)
    {
        var header=SqliteSubscriptionCurrentActionCharges.BatchSql;
        await ExecuteNonQueryAsync(connection,"UPDATE mail_cleaning_cohort_batches AS b SET header_bytes=("+header+") WHERE cohort_id=$parent AND id=$batch;",
            token,transaction,("$parent",cohortId),("$batch",batchId)).ConfigureAwait(false);
        await ExecuteNonQueryAsync(connection,"""
            UPDATE mail_cleaning_cohorts SET
                intent_bytes=(SELECT coalesce(sum(length(intent_json)),0) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent),
                receipt_bytes=(SELECT coalesce(sum(length(receipt_json)),0) FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent)
            WHERE id=$parent;
            """,token,transaction,("$parent",cohortId)).ConfigureAwait(false);
        await RefreshFrozenCleaningFieldChargesAsync(connection,transaction,cohortId,token).ConfigureAwait(false);
    }

    private async Task<OriginalMailingListFrozenBatch> ReadFrozenCleaningBatchAsync(SqliteConnection connection,
        SqliteTransaction transaction,string cohortId,string batchId,MailCleaningCohortStorageAdmission admission,CancellationToken token) =>
        (OriginalMailingListFrozenBatch)await ReadFrozenCleaningBatchVariantAsync(connection,transaction,
            cohortId,batchId,admission,MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat,token).ConfigureAwait(false);

    private async Task<OriginalMailingListFrozenActionBatch> ReadSubscriptionActionBatchAsync(SqliteConnection connection,
        SqliteTransaction transaction,string cohortId,string batchId,MailCleaningCohortStorageAdmission admission,CancellationToken token,
        SubscriptionReadCompletionWorking? completionWorking=null) =>
        (OriginalMailingListFrozenActionBatch)await ReadFrozenCleaningBatchVariantAsync(connection,transaction,
            cohortId,batchId,admission,MailSubscriptionCurrentActionsFormat.RowActionFormat,token,completionWorking).ConfigureAwait(false);

    // ONE original bounded BLOB/hash/native scalar/decoder owner, with exact
    // disjoint legacy/current-action graph selection before typed factories.
    private async Task<object> ReadFrozenCleaningBatchVariantAsync(SqliteConnection connection,
        SqliteTransaction transaction,string cohortId,string batchId,MailCleaningCohortStorageAdmission admission,
        int requiredFormat,CancellationToken token,SubscriptionReadCompletionWorking? completionWorking=null,
        bool measureCompletionWorking=false)
    {
        if(!MailCleaningCohortStorageFormat.IsCanonicalId(cohortId) || !MailCleaningCohortStorageFormat.IsCanonicalId(batchId))
            throw InvalidFrozenCleaningProjection();
        var parent=await ReadFrozenCleaningParentAsync(connection,transaction,cohortId,admission,token).ConfigureAwait(false)
            ?? throw InvalidFrozenCleaningProjection();
        // This original reader is exclusively for a live retained publication.
        // Imported history has a separately validated portable value graph; it
        // must never pass active JSON/witness/hash factories or fake a link.
        if(parent.Phase==MailCleaningCohortPhase.ImportedInert)
            throw new InvalidDataException("Imported Cleaning history requires its inert history reader.");
        if(parent.RowActionFormat!=requiredFormat || requiredFormat is not (1 or 2))throw InvalidFrozenCleaningProjection();
        var readOnly=requiredFormat==2 && !MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions);
        var sourceCohortId=cohortId;
        // Fixed scalar/BLOB preflight before either full byte array, decoder,
        // generated model, snapshot or final immutable array destination.
        var lengths=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT typeof(intent_json),length(intent_json),typeof(receipt_json),length(receipt_json),
                CASE WHEN typeof(first_ordinal)='integer' AND first_ordinal>=0 AND
                    typeof(member_count)='integer' AND member_count BETWEEN 1 AND 256 AND
                    typeof(parent_revision)='integer' AND parent_revision>0 AND
                    typeof(review_generation)='integer' AND review_generation>0 AND
                    typeof(membership_sha256)='text' AND length(CAST(membership_sha256 AS BLOB)) BETWEEN 64 AND 128 AND
                    typeof(review_sha256)='text' AND length(CAST(review_sha256 AS BLOB)) BETWEEN 64 AND 128 AND
                    ((typeof(destination_folder_id)='text' AND length(CAST(destination_folder_id AS BLOB)) BETWEEN 1 AND 16384 AND
                      typeof(destination_provider_path)='text' AND length(CAST(destination_provider_path AS BLOB)) BETWEEN 1 AND 16384 AND $readOnly=0) OR
                     ($readOnly=1 AND typeof(destination_folder_id)='null' AND typeof(destination_provider_path)='null')) AND
                    typeof(row_action_format)='integer' AND row_action_format=$format AND
                    typeof(uses_published_headers)='integer' AND uses_published_headers IN(0,1) AND
                    typeof(phase)='text' AND phase IN('Reserved','PublicationKnown','Entered','Settling','Settled','Held')
                THEN 1 ELSE 0 END
            FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$batch LIMIT 2;
            """,reader=>(IntentType:reader.GetString(0),Intent:reader.IsDBNull(1)?0:reader.GetInt64(1),
                ReceiptType:reader.GetString(2),Receipt:reader.IsDBNull(3)?0:reader.GetInt64(3),ScalarShape:reader.GetInt64(4)==1),2,token,
            ("$parent",cohortId),("$batch",batchId),("$readOnly",readOnly?1:0),("$format",requiredFormat)).ConfigureAwait(false);
        if(lengths.Count!=1 || !lengths[0].ScalarShape || lengths[0].IntentType!="blob" || lengths[0].Intent is <1 or >OriginalCleaningBatchJson.MaximumRetainedIntentBytes ||
            lengths[0].ReceiptType is not ("null" or "blob") || lengths[0].Receipt<0 ||
            lengths[0].ReceiptType=="blob" && lengths[0].Receipt==0 ||
            lengths[0].Receipt>OriginalCleaningBatchJson.MaximumRetainedReceiptBytes ||
            completionWorking is not null && (lengths[0].Intent>completionWorking.IntentBytes ||
                lengths[0].Receipt>completionWorking.ReceiptBytes) ||
            !admission.Charge(workingBytes:checked(2*(lengths[0].Intent+lengths[0].Receipt)+256*1024)))throw InvalidFrozenCleaningProjection();
        var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
        var rows=await ReadLocalProfileRowsAsync(connection,transaction,"""
            SELECT intent_json,receipt_json,typeof(intent_sha256),length(CAST(intent_sha256 AS BLOB)),CAST(intent_sha256 AS BLOB),
                typeof(receipt_sha256),length(CAST(receipt_sha256 AS BLOB)),CAST(receipt_sha256 AS BLOB),
                typeof(phase),length(CAST(phase AS BLOB)),CAST(phase AS BLOB),typeof(revision),revision,
                typeof(file_publication_known),file_publication_known,typeof(physical_settlement_known),physical_settlement_known,
                typeof(file_retirement_known),file_retirement_known,
                typeof(first_ordinal),first_ordinal,typeof(member_count),member_count,
                typeof(parent_revision),parent_revision,typeof(review_generation),review_generation,
                typeof(membership_sha256),length(CAST(membership_sha256 AS BLOB)),CAST(membership_sha256 AS BLOB),
                typeof(review_sha256),length(CAST(review_sha256 AS BLOB)),CAST(review_sha256 AS BLOB),
                typeof(destination_folder_id),length(CAST(destination_folder_id AS BLOB)),CAST(destination_folder_id AS BLOB),
                typeof(destination_provider_path),length(CAST(destination_provider_path AS BLOB)),CAST(destination_provider_path AS BLOB),
                typeof(uses_published_headers),uses_published_headers,
                typeof(original_phase),length(CAST(original_phase AS BLOB)),CAST(original_phase AS BLOB),
                typeof(row_action_format),row_action_format
            FROM mail_cleaning_cohort_batches WHERE cohort_id=$parent AND id=$batch LIMIT 2;
            """,reader=>
            {
                var intentBytes=new byte[checked((int)lengths[0].Intent)];byte[]? receiptBytes=null;
                try
                {
                    if(reader.GetBytes(0,0,intentBytes,0,intentBytes.Length)!=intentBytes.Length)throw InvalidFrozenCleaningProjection();
                    if(lengths[0].Receipt>0)
                    {receiptBytes=new byte[checked((int)lengths[0].Receipt)];if(reader.GetBytes(1,0,receiptBytes,0,receiptBytes.Length)!=receiptBytes.Length)throw InvalidFrozenCleaningProjection();}
                    var intentHash=FrozenCleaningStoredText(reader,2,64,encoding,admission)!;
                    var receiptHash=FrozenCleaningStoredText(reader,5,64,encoding,admission,true);
                    if(!MailCleaningCohortStorageFormat.IsHash(intentHash) || Convert.ToHexStringLower(SHA256.HashData(intentBytes))!=intentHash ||
                        receiptBytes is null && receiptHash is not null || receiptBytes is not null &&
                        (!MailCleaningCohortStorageFormat.IsHash(receiptHash) || Convert.ToHexStringLower(SHA256.HashData(receiptBytes))!=receiptHash))
                        throw InvalidFrozenCleaningProjection();
                    var intentWorking=OriginalCleaningBatchJson.MeasureRetainedLinkedJsonWorkingBytes(intentBytes,
                        OriginalCleaningBatchJson.MaximumRetainedIntentBytes);
                    if(!measureCompletionWorking && (completionWorking is not null &&
                        intentWorking>completionWorking.IntentModelWorkingBytes || !admission.Charge(workingBytes:intentWorking)))
                        throw InvalidFrozenCleaningProjection();
                    var receiptWorking=receiptBytes is null?0:OriginalCleaningBatchJson.MeasureRetainedLinkedJsonWorkingBytes(receiptBytes,
                        OriginalCleaningBatchJson.MaximumRetainedReceiptBytes);
                    if(measureCompletionWorking)
                    {
                        // SAME native/raw/hash/token reader, before any active
                        // decoder/snapshot. These numbers are capacity DATA.
                        if(requiredFormat!=2 || receiptBytes is null ||
                            FrozenCleaningStoredText(reader,8,32,encoding,admission)!="Settled" ||
                            FrozenCleaningStoredInteger(reader,13,0,1)!=1 || FrozenCleaningStoredInteger(reader,15,0,1)!=1 ||
                            FrozenCleaningStoredInteger(reader,17,0,1)!=1)throw CompletionHeld();
                        return (object)new SubscriptionReadCompletionMeasure(intentBytes.Length,receiptBytes.Length,
                            (intentWorking-8L*intentBytes.Length-8192)/128,
                            (receiptWorking-8L*receiptBytes.Length-8192)/128,
                            FrozenCleaningStoredInteger(reader,21,1,MailCleaningCohortStorageFormat.MaximumChildRows));
                    }
                    if(completionWorking is not null && receiptWorking>completionWorking.ReceiptModelWorkingBytes ||
                        receiptBytes is not null && !admission.Charge(workingBytes:receiptWorking))throw InvalidFrozenCleaningProjection();
                    var intent=requiredFormat==2?OriginalCleaningBatchJson.DecodeRetainedCurrentActionsIntent(intentBytes):
                        OriginalCleaningBatchJson.DecodeRetainedLinkedIntent(intentBytes);
                    var receipt=receiptBytes is null?null:requiredFormat==2?OriginalCleaningBatchJson.DecodeRetainedCurrentActionsReceipt(receiptBytes):
                        OriginalCleaningBatchJson.DecodeRetainedLinkedReceipt(receiptBytes);
                    var link=intent.CohortLink;
                    var actionLink=intent.CurrentActionsPlan?.Link;
                    if(requiredFormat==1 && link is null || requiredFormat==2 && (actionLink is null ||
                        actionLink.Actions!=parent.CurrentActions || intent.CurrentActionsPlan!.Scope!=parent.SourceScope ||
                        intent.CurrentActionsPlan.SourceDatabaseEpoch!=parent.SourceDatabaseEpoch))throw InvalidFrozenCleaningProjection();
                    if(receipt is not null)OriginalCleaningBatchPolicy.RequireFinalScope(intent,receipt);
                    // The decoded child must agree with ALL original typed row
                    // coordinates. JSON is never the scalar/type preflight.
                    if((actionLink?.CohortId??link!.CohortId)!=sourceCohortId ||
                        (actionLink?.BatchId??link!.BatchId)!=batchId ||
                        (actionLink?.FirstOrdinal??link!.FirstOrdinal)!=FrozenCleaningStoredInteger(reader,19) ||
                        (actionLink?.MemberCount??link!.MemberCount)!=FrozenCleaningStoredInteger(reader,21,1,256) ||
                        (actionLink?.ParentRevision??link!.ParentRevision)!=FrozenCleaningStoredInteger(reader,23,1) ||
                        (actionLink?.ReviewGeneration??link!.ReviewGeneration)!=FrozenCleaningStoredInteger(reader,25,1) ||
                        (actionLink?.MembershipFingerprint??link!.MembershipFingerprint)!=FrozenCleaningStoredText(reader,27,64,encoding,admission) ||
                        (actionLink?.ReviewFingerprint??link!.ReviewFingerprint)!=FrozenCleaningStoredText(reader,30,64,encoding,admission) ||
                        (actionLink is null?link!.DestinationFolderId:actionLink.DestinationFolderId)!=FrozenCleaningStoredText(reader,33,4096,encoding,admission,readOnly) ||
                        (actionLink is null?link!.DestinationProviderPath:actionLink.DestinationProviderPath)!=FrozenCleaningStoredText(reader,36,4096,encoding,admission,readOnly) ||
                        (actionLink?.UsesPublishedHeaders??link!.UsesPublishedHeaders)!=(FrozenCleaningStoredInteger(reader,39,0,1)==1) ||
                        FrozenCleaningStoredInteger(reader,44,1,2)!=requiredFormat ||
                        receipt is not null && (requiredFormat==1?!MailCleaningCohortStorageFormat.SameLink(link,receipt.CohortLink):
                            !MailSubscriptionCurrentActionsFormat.SameLink(actionLink,receipt.CurrentActionsReceipt?.Link)))throw InvalidFrozenCleaningProjection();
                    var phaseText=FrozenCleaningStoredText(reader,8,32,encoding,admission)!;
                    if(!Enum.TryParse<MailCleaningCohortBatchPhase>(phaseText,out var phase) || phase.ToString()!=phaseText)
                        throw InvalidFrozenCleaningProjection();
                    if(phase==MailCleaningCohortBatchPhase.Settled &&
                        (FrozenCleaningStoredInteger(reader,13,0,1)!=1 || FrozenCleaningStoredInteger(reader,15,0,1)!=1 ||
                            FrozenCleaningStoredInteger(reader,17,0,1)!=1 || receipt is null))throw InvalidFrozenCleaningProjection();
                    var oldPhaseText=FrozenCleaningStoredText(reader,41,32,encoding,admission,true);
                    MailCleaningCohortBatchPhase? originalPhase=null;
                    if(oldPhaseText is not null)
                    {
                        if(!Enum.TryParse<MailCleaningCohortBatchPhase>(oldPhaseText,out var oldPhase) ||
                            !Enum.IsDefined(oldPhase) || oldPhase.ToString()!=oldPhaseText)throw InvalidFrozenCleaningProjection();
                        originalPhase=oldPhase;
                    }
                    if((parent.Phase==MailCleaningCohortPhase.ImportedInert)!=(phase==MailCleaningCohortBatchPhase.ImportedInert) ||
                        (phase==MailCleaningCohortBatchPhase.ImportedInert)!=(originalPhase is not null))throw InvalidFrozenCleaningProjection();
                    return requiredFormat==2?(object)new OriginalMailingListFrozenActionBatch(actionLink!,phase,intentHash,receiptHash,intent,receipt,
                        FrozenCleaningStoredInteger(reader,11,1),FrozenCleaningStoredInteger(reader,13,0,1)==1,
                        FrozenCleaningStoredInteger(reader,15,0,1)==1,FrozenCleaningStoredInteger(reader,17,0,1)==1):
                        new OriginalMailingListFrozenBatch(link!,phase,intentHash,receiptHash,intent,receipt,
                            FrozenCleaningStoredInteger(reader,11,1),FrozenCleaningStoredInteger(reader,13,0,1)==1,
                            FrozenCleaningStoredInteger(reader,15,0,1)==1,FrozenCleaningStoredInteger(reader,17,0,1)==1)
                            {OriginalPhase=originalPhase};
                }
                finally {CryptographicOperations.ZeroMemory(intentBytes);if(receiptBytes is not null)CryptographicOperations.ZeroMemory(receiptBytes);}
            },2,token,("$parent",cohortId),("$batch",batchId)).ConfigureAwait(false);
        return rows.Count==1?rows[0]:throw InvalidFrozenCleaningProjection();
    }
}
