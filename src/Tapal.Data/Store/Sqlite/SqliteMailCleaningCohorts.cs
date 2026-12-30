// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IOriginalMailingListFrozenCohortStore, IOriginalMailSubscriptionCurrentActionsStore
{
    private IOriginalCleaningBatchPublicationIssuer? originalCleaningBatchIssuer;

    public void BindOriginalCleaningBatchPublicationIssuer(IOriginalCleaningBatchPublicationIssuer issuer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        var old = Interlocked.CompareExchange(ref originalCleaningBatchIssuer, issuer, null);
        if (old is not null && !ReferenceEquals(old, issuer))
            throw new InvalidOperationException("A different original Cleaning publisher is already bound.");
    }

    // SAME relation used by the legacy complete<=256 read and the frozen write.
    // This adds no matcher, mailbox scanner or independent List-ID parser.
    private static MailSqlRelation ExactOriginalCleaningRelation(MailSqlRelation relation, string listId) =>
        relation with
        {
            WhereClause = relation.WhereClause + " AND EXISTS(SELECT 1 FROM selected_message_mime_list_evidence e " +
                "WHERE e.message_id COLLATE BINARY=m.id AND e.observed_list_id COLLATE NOCASE=$cleaningList)",
            Parameters = [.. relation.Parameters, new SqlParameter("$cleaningList", listId)]
        };

    public Task<MailCleaningCohortResult> FreezeOriginalMailingListAsync(
        OriginalMailingListCleaningScope scope, CancellationToken cancellationToken) =>
        FreezeOriginalMailingListCoreAsync(scope,MailSubscriptionCurrentActions.Move,false,cancellationToken);

    public Task<MailCleaningCohortResult> FreezeOriginalMailingListCurrentActionsAsync(
        OriginalMailingListCleaningScope scope,MailSubscriptionCurrentActions actions,CancellationToken cancellationToken)
    {
        if(!MailSubscriptionCurrentActionsFormat.IsActions(actions))throw new ArgumentException("Choose a current-mail action.",nameof(actions));
        return FreezeOriginalMailingListCoreAsync(scope,actions,true,cancellationToken);
    }

    private Task<MailCleaningCohortResult> FreezeOriginalMailingListCoreAsync(
        OriginalMailingListCleaningScope scope,MailSubscriptionCurrentActions actions,bool currentActions,CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var captured = scope with { };
        var read=currentActions && MailSubscriptionCurrentActionsFormat.HasRead(actions);
        var move=MailSubscriptionCurrentActionsFormat.HasMove(actions);
        var rowFormat=currentActions?MailSubscriptionCurrentActionsFormat.RowActionFormat:MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat;
        var policy = MailCleaningCohortStorageFormat.SelectedBudget;
        var admission = new MailCleaningCohortStorageAdmission(policy);
        // Fixed command/hash/result/parameter destinations precede factories.
        if (!admission.Charge(workingBytes: 32768))
            throw new InvalidOperationException("The frozen Cleaning command allowance is unavailable.");
        var id = Guid.NewGuid().ToString("N");
        return Task.Run(() => RunLocalProfileTransactionAsync(write: true,
            async (connection, transaction, epoch, token) =>
            {
                if (!ValidOriginalCleaningScope(captured) ||
                    !await MatchesOriginalCleaningScopeAsync(connection, transaction, captured, token).ConfigureAwait(false))
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.SourceChanged, null, policy);
                var folder = BuildMailWindowRelation(new FolderMailQueryWindowScope(captured.AccountId, captured.SourceFolderId));
                var exact = ExactOriginalCleaningRelation(folder, captured.ObservedListId);
                var args = exact.Parameters.Select(p => (p.Name, p.Value)).ToArray();
                var count = await ScalarAsync<long>(connection,
                    $"SELECT count(*) {exact.FromClause} {exact.WhereClause};", token, transaction, args).ConfigureAwait(false);
                var folderCount = await ScalarAsync<long>(connection,
                    $"SELECT count(*) {folder.FromClause} {folder.WhereClause};", token, transaction,
                    folder.Parameters.Select(p => (p.Name, p.Value)).ToArray()).ConfigureAwait(false);
                var unknownCount = await ScalarAsync<long>(connection,
                    $"SELECT count(*) {folder.FromClause} {folder.WhereClause} AND NOT EXISTS(" +
                    "SELECT 1 FROM selected_message_mime_list_evidence e WHERE e.message_id COLLATE BINARY=m.id);",
                    token, transaction, folder.Parameters.Select(p => (p.Name, p.Value)).ToArray()).ConfigureAwait(false);
                if (count < 0 || folderCount < count || unknownCount < 0 || unknownCount > folderCount-count)
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable, null, policy);
                var usage = await ReadFrozenCleaningUsageAsync(connection, transaction, admission, token).ConfigureAwait(false);
                if (usage.Cohorts >= policy.MaximumCohorts || count > policy.MaximumMembers-usage.Members)
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld, null, policy, usage, count);

                using var fingerprint = new MailCleaningCohortStorageFormat.Fingerprint("tapal:frozen-cleaning-membership:v1");
                fingerprint.Text(epoch); fingerprint.Text(captured.AccountId);
                fingerprint.Text(captured.ExpectedAccountIncarnationId); fingerprint.Text(captured.ExpectedLocalAccountGeneration);
                fingerprint.Number((int)captured.ExpectedProviderKind); fingerprint.Text(captured.SourceFolderId);
                fingerprint.Text(captured.ObservedListId); fingerprint.Number(count);
                long ordinal = 0, memberBytes = 0;
                var encoding=await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false);
                var command = CreateCommand(connection,
                    "SELECT typeof(m.id),length(CAST(m.id AS BLOB)),CAST(m.id AS BLOB)," +
                    "typeof(v.incarnation),length(CAST(v.incarnation AS BLOB)),CAST(v.incarnation AS BLOB) " +
                    exact.FromClause + " LEFT JOIN message_row_incarnations v ON v.message_id COLLATE BINARY=m.id " +
                    exact.WhereClause + " ORDER BY m.date_utc DESC,m.id;", transaction);
                await using (var physicalCommand = RetainProfileSqlResource(command))
                {
                    try
                    {
                        foreach (var arg in args) AddParameter(command, arg.Name, arg.Value);
                        var reader = await AcquireProfileSqlPhysicalResourceAsync(() => command.ExecuteReaderAsync(token)).ConfigureAwait(false);
                        await using var physicalReader = RetainProfileSqlResource(reader);
                        try
                        {
                            while (await reader.ReadAsync(token).ConfigureAwait(false))
                            {
                                if (ordinal >= count || reader.GetString(0) != "text" || reader.GetString(3) != "text" ||
                                    reader.IsDBNull(1) || reader.IsDBNull(4))
                                    return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable, null, policy);
                                var idBytes = reader.GetInt64(1); var incarnationBytes = reader.GetInt64(4);
                                if (idBytes is < 1 or > 16384 || incarnationBytes is < 1 or > 128 ||
                                    !admission.Charge(workingBytes: checked((encoding.CodePage==65001?3:2)*(idBytes+incarnationBytes)+512)))
                                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld, null, policy, usage, count);
                                // Native type/encoded lengths and cumulative working
                                // charge precede both string destinations.
                                var messageId = ReadProviderFetchText(reader,2,encoding,16384,checked((int)idBytes));
                                var incarnation = ReadProviderFetchText(reader,5,encoding,128,checked((int)incarnationBytes));
                                if (!IsExactMailSourceLifetimeId(messageId) || !IsValidMessageIncarnation(incarnation))
                                    return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable, null, policy);
                                var rowBytes = FrozenMemberLogicalCharge(id, messageId!, incarnation!,encoding,read,move);
                                if (rowBytes > policy.MaximumMemberBytes-usage.MemberBytes-memberBytes ||
                                    rowBytes > policy.MaximumStoredBytes-usage.StoredBytes-memberBytes ||
                                    !admission.Charge(members:1, memberBytes:rowBytes))
                                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld, null, policy, usage, count);
                                memberBytes += rowBytes;
                                fingerprint.Number(ordinal++); fingerprint.Text(messageId); fingerprint.Text(incarnation);
                            }
                        }
                        catch (Exception error)
                        { physicalReader.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                    }
                    catch (Exception error)
                    { physicalCommand.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                }
                if (ordinal != count)
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.Unavailable, null, policy);
                var root = fingerprint.Complete();
                var parentBytes = FrozenParentLogicalCharge(id, captured, epoch, root,encoding);
                if (parentBytes > policy.MaximumParentBytes-usage.ParentBytes ||
                    parentBytes > policy.MaximumStoredBytes-usage.StoredBytes-memberBytes ||
                    !admission.Charge(cohorts:1,parentBytes:parentBytes))
                    return FrozenCleaningHeld(MailCleaningCohortDisposition.CapacityHeld, null, policy, usage, count);
                await WriteLocalProfileRowAsync(connection, transaction, """
                    INSERT INTO mail_cleaning_cohorts(id,owner_account_id,source_epoch,source_account_id,
                        source_account_incarnation,source_account_generation,source_provider_kind,source_folder_id,
                        observed_list_id,membership_sha256,frozen_count,folder_count,unknown_list_count,
                        revision,review_generation,uses_published_headers,phase,member_bytes,header_bytes,row_action_format,requested_actions)
                    VALUES($id,$account,$epoch,$account,$incarnation,$generation,$provider,$folder,$list,
                        $root,$count,$folderCount,$unknown,1,0,0,'Frozen',$memberBytes,$headerBytes,$rowFormat,$actions);
                    """, "The complete frozen Cleaning parent was not inserted.", token,
                    ("$id",id),("$account",captured.AccountId),("$epoch",epoch),
                    ("$incarnation",captured.ExpectedAccountIncarnationId),("$generation",captured.ExpectedLocalAccountGeneration),
                    ("$provider",captured.ExpectedProviderKind.ToString()),("$folder",captured.SourceFolderId),
                    ("$list",captured.ObservedListId),("$root",root),("$count",count),
                    ("$folderCount",folderCount),("$unknown",unknownCount),("$memberBytes",memberBytes),
                    ("$headerBytes",parentBytes),("$rowFormat",rowFormat),("$actions",(int)actions)).ConfigureAwait(false);
                // The second SQL pass is in the SAME immediate snapshot after
                // every coordinate/root/capacity was qualified. No managed all-ID
                // List or externally visible executable prefix is produced.
                await ExecuteNonQueryAsync(connection,
                    "INSERT INTO mail_cleaning_cohort_members(cohort_id,ordinal,message_id,message_incarnation,read_local_outcome,outcome) " +
                    "SELECT $cohort,row_number() OVER(ORDER BY m.date_utc DESC,m.id)-1,m.id,v.incarnation,$readOutcome,$moveOutcome " +
                    exact.FromClause + " LEFT JOIN message_row_incarnations v ON v.message_id COLLATE BINARY=m.id " +
                    exact.WhereClause + ";", token, transaction, [..args,("$cohort",id),
                        ("$readOutcome",read?"Unentered":"NotRequested"),("$moveOutcome",move?"Unentered":"Excluded")]).ConfigureAwait(false);
                if (await ScalarAsync<long>(connection,"SELECT changes();",token,transaction).ConfigureAwait(false)!=count)
                    throw new InvalidDataException("Frozen Cleaning membership was not completely inserted.");
                var parent = new OriginalMailingListFrozenCohort(id,captured.AccountId,captured,epoch,root,
                    folderCount,unknownCount,new(count,0,0,0,0,0,count,0,0,0,0,0,0),1,0,null,
                    null,null,null,false,MailCleaningCohortPhase.Frozen) {RowActionFormat=rowFormat,CurrentActions=actions};
                if(currentActions)parent=await ReadFrozenCleaningParentAsync(connection,transaction,id,admission,token).ConfigureAwait(false)
                    ?? throw InvalidFrozenCleaningProjection();
                return new MailCleaningCohortResult(MailCleaningCohortDisposition.Complete,parent,
                    FrozenCapacity(policy,usage,count,memberBytes,parentBytes));
            }, cancellationToken, configureConnection:null,
            acknowledgedCleanup: (known, failures) => new MailCleaningCohortAcknowledgedCleanupException(known,failures),
            commitUncertain: error => new MailCleaningCohortCommitUncertainException(id,error),
            unavailableIdentityMessage:"The original frozen Cleaning database identity is unavailable."), cancellationToken);
    }

    private sealed record FrozenCleaningUsage(long Cohorts,long ParentBytes,long Members,long MemberBytes,
        long Batches,long BatchBytes,long IntentBytes,long ReceiptBytes)
    {
        public long StoredBytes => checked(ParentBytes+MemberBytes+BatchBytes+IntentBytes+ReceiptBytes);
    }

    private static readonly string[] FrozenParentTextColumns = SqliteSubscriptionCurrentActionCharges.ParentTextColumns;
    private static readonly string[] FrozenMemberTextColumns = SqliteSubscriptionCurrentActionCharges.MemberTextColumns;
    private static readonly string[] FrozenBatchTextColumns = SqliteSubscriptionCurrentActionCharges.BatchTextColumns;

    private static string FrozenFieldTypesInvalidSql(string prefix,string[] columns) =>
        string.Join(" OR ",columns.Select(name=>"typeof("+prefix+name+") NOT IN('null','text')"));

    private async Task<FrozenCleaningUsage> ReadFrozenCleaningUsageAsync(SqliteConnection connection,
        SqliteTransaction transaction,MailCleaningCohortStorageAdmission admission,CancellationToken token)
    {
        // Three fixed compiled projections/type predicates and their aggregate
        // statements total <32Ki UTF16 characters including intermediate joins;
        // prehold their payload plus bounded iterator/reference destinations.
        if(!admission.Charge(workingBytes:128*1024))throw InvalidFrozenCleaningProjection();
        // Native aggregate scalars only. Imported/inert/held rows are included;
        // they cannot disappear from cumulative admission to fund new work.
        var parents = await ScalarAsync<long>(connection,"SELECT count(*) FROM mail_cleaning_cohorts;",token,transaction).ConfigureAwait(false);
        var members = await ScalarAsync<long>(connection,"SELECT count(*) FROM mail_cleaning_cohort_members;",token,transaction).ConfigureAwait(false);
        var batches = await ScalarAsync<long>(connection,"SELECT count(*) FROM mail_cleaning_cohort_batches;",token,transaction).ConfigureAwait(false);
        var parentCharge=SqliteSubscriptionCurrentActionCharges.ParentSql;
        var memberCharge=SqliteSubscriptionCurrentActionCharges.MemberSql;
        var batchCharge=SqliteSubscriptionCurrentActionCharges.BatchSql;
        var invalidParents=await ScalarAsync<long>(connection,
            "SELECT count(*) FROM mail_cleaning_cohorts p WHERE "+FrozenFieldTypesInvalidSql("p.",FrozenParentTextColumns)+
            " OR typeof(p.header_bytes)!='integer' OR p.header_bytes!=("+parentCharge+") OR typeof(p.member_bytes)!='integer' OR "+
            "p.member_bytes!=(SELECT coalesce(sum("+memberCharge+"),0) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id COLLATE BINARY);",
            token,transaction).ConfigureAwait(false);
        var invalidMembers=await ScalarAsync<long>(connection,
            "SELECT count(*) FROM mail_cleaning_cohort_members m WHERE "+FrozenFieldTypesInvalidSql("m.",FrozenMemberTextColumns)+";",
            token,transaction).ConfigureAwait(false);
        var invalidBatches=await ScalarAsync<long>(connection,
            "SELECT count(*) FROM mail_cleaning_cohort_batches b WHERE "+FrozenFieldTypesInvalidSql("b.",FrozenBatchTextColumns)+
            " OR typeof(b.header_bytes)!='integer' OR b.header_bytes!=("+batchCharge+") OR "+
            "typeof(b.intent_json) NOT IN('null','blob') OR typeof(b.receipt_json) NOT IN('null','blob');",
            token,transaction).ConfigureAwait(false);
        if(invalidParents!=0 || invalidMembers!=0 || invalidBatches!=0)throw InvalidFrozenCleaningProjection();
        // Recomputed actual native-field bytes, not mutable cached counters,
        // are admission authority. Cached per-parent totals are crosschecked above.
        var parentBytes=await ScalarAsync<long>(connection,"SELECT coalesce(sum("+parentCharge+"),0) FROM mail_cleaning_cohorts p;",token,transaction).ConfigureAwait(false);
        var memberBytes=await ScalarAsync<long>(connection,"SELECT coalesce(sum("+memberCharge+"),0) FROM mail_cleaning_cohort_members m;",token,transaction).ConfigureAwait(false);
        var batchBytes=await ScalarAsync<long>(connection,"SELECT coalesce(sum("+batchCharge+"),0) FROM mail_cleaning_cohort_batches b;",token,transaction).ConfigureAwait(false);
        var intentBytes = await ScalarAsync<long>(connection,"SELECT coalesce(sum(length(intent_json)),0) FROM mail_cleaning_cohort_batches;",token,transaction).ConfigureAwait(false);
        var receiptBytes = await ScalarAsync<long>(connection,"SELECT coalesce(sum(length(receipt_json)),0) FROM mail_cleaning_cohort_batches;",token,transaction).ConfigureAwait(false);
        return new(parents,parentBytes,members,memberBytes,batches,batchBytes,intentBytes,receiptBytes);
    }

    private static long FrozenMemberLogicalCharge(string parent,string message,string incarnation,System.Text.Encoding encoding,
        bool read=false,bool move=true) =>
        SqliteSubscriptionCurrentActionCharges.InitialMemberLogicalBytes(parent,message,incarnation,encoding,read,move);
    private static long FrozenParentLogicalCharge(string id,OriginalMailingListCleaningScope scope,string epoch,string root,System.Text.Encoding encoding) =>
        checked(SqliteSubscriptionCurrentActionCharges.ParentFramingBytes+encoding.GetByteCount(id)+encoding.GetByteCount(scope.AccountId)*2+encoding.GetByteCount(epoch)+
            encoding.GetByteCount(scope.ExpectedAccountIncarnationId)+encoding.GetByteCount(scope.ExpectedLocalAccountGeneration)+
            encoding.GetByteCount(scope.ExpectedProviderKind.ToString())+encoding.GetByteCount(scope.SourceFolderId)+
            encoding.GetByteCount(scope.ObservedListId)+encoding.GetByteCount(root)+encoding.GetByteCount("Frozen"));

    private static MailCleaningCohortResult FrozenCleaningHeld(MailCleaningCohortDisposition disposition,
        OriginalMailingListFrozenCohort? parent,MailCleaningCohortStorageBudget policy,
        FrozenCleaningUsage? usage=null,long requiredMembers=0) => new(disposition,parent,
            usage is null ? null : FrozenCapacity(policy,usage,requiredMembers,null,null));

    private static MailCleaningCohortCapacity FrozenCapacity(MailCleaningCohortStorageBudget policy,
        FrozenCleaningUsage usage,long requiredMembers,long? requiredMemberBytes,long? requiredParentBytes) => new(
            usage.Cohorts,1,policy.MaximumCohorts,usage.ParentBytes,requiredParentBytes,policy.MaximumParentBytes,
            usage.Members,requiredMembers,policy.MaximumMembers,usage.MemberBytes,requiredMemberBytes,policy.MaximumMemberBytes,
            usage.Batches,0,policy.MaximumBatches,usage.BatchBytes,0,policy.MaximumBatchBytes,
            usage.IntentBytes,0,policy.MaximumIntentBytes,usage.ReceiptBytes,0,policy.MaximumReceiptBytes,
            checked(usage.ParentBytes+usage.MemberBytes+usage.BatchBytes+usage.IntentBytes+usage.ReceiptBytes),
            requiredMemberBytes is null || requiredParentBytes is null ? null : checked(requiredMemberBytes.Value+requiredParentBytes.Value),
            policy.MaximumStoredBytes,null,null,policy.MaximumWorkingBytes);
}
