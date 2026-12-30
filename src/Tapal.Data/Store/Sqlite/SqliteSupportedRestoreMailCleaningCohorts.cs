// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record RestoredCleaningParent(MailCleaningCohortRestoreParent Original, string Id, string Owner);
    private sealed class InertCleaningRestoreRows(SqliteConnection connection, SqliteTransaction transaction,
        Encoding encoding)
    {
        internal readonly SqliteConnection Connection = connection;
        internal readonly SqliteTransaction Transaction = transaction;
        internal readonly Encoding Encoding = encoding;
        internal readonly MailCleaningCohortStorageAdmission Stored = new(MailCleaningCohortStorageFormat.SelectedBudget);
        internal readonly Dictionary<string, RestoredCleaningParent> Parents = new(StringComparer.Ordinal);
        internal long ParentRows, MemberRows, BatchRows;
    }

    private async Task<InertCleaningRestoreRows> BeginInertMailCleaningRestoreAsync(SqliteConnection connection,
        SqliteTransaction transaction, ProfileTransferRestoreInputSession.PeerImportPlan plan, CancellationToken token)
    {
        if (!plan.HasMailCleaningCohorts || !MailCleaningCohortRestorePolicy.IsSourceCatalog(plan.SourceCatalog) ||
            plan.CleaningCohortParentRows > MailCleaningCohortStorageFormat.SelectedBudget.MaximumCohorts ||
            plan.CleaningCohortMemberRows > MailCleaningCohortStorageFormat.SelectedBudget.MaximumMembers ||
            plan.CleaningCohortBatchRows > MailCleaningCohortStorageFormat.SelectedBudget.MaximumBatches ||
            MailRestoreWorkingCharge(plan) > plan.MaximumTargetReceiverBytes) throw InvalidPeerRestore();
        if (await ScalarAsync<long>(connection,"""
            SELECT (SELECT count(*) FROM mail_cleaning_cohorts) +
                   (SELECT count(*) FROM mail_cleaning_cohort_members) +
                   (SELECT count(*) FROM mail_cleaning_cohort_batches);
            """,token,transaction).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
        // Original plan receiver credit precedes this fixed <=64-parent map,
        // target encoding read and every row/model/native factory below.
        return new(connection,transaction,await ReadProviderFetchEncodingAsync(connection,transaction,token).ConfigureAwait(false));
    }

    private static long InertCleaningFieldCharge(ProfileTransferSqlArchiveRow row, Encoding encoding,
        int integers, int columns, IReadOnlyDictionary<string,object?> overrides)
    {
        return InertCleaningFieldCharge(row, encoding, checked(integers*8L+columns*5L), overrides);
    }
    private static long InertCleaningFieldCharge(ProfileTransferSqlArchiveRow row, Encoding encoding,
        long framing, IReadOnlyDictionary<string,object?> overrides)
    {
        long charge = framing;
        foreach (var field in row.Fields)
        {
            object? value = overrides.TryGetValue(field.Name,out var changed) ? changed : field.Value.Text;
            if (value is string text) charge = checked(charge + encoding.GetByteCount(text));
        }
        return charge;
    }
    // Closed original role/column definitions, shared with the source schema
    // policy. No caller identifier/SQL or additional row writer is accepted.
    private static string InertCleaningInsertSql(ProfileTransferSqlArchiveRow row)
    {
        var columns = MailCleaningCohortRestorePolicy.ColumnsForSourceCatalog(row.TableName,row.SourceCatalog);
        return "INSERT INTO " + row.TableName + "(" + string.Join(",",columns.Select(column=>column.Name)) + ") VALUES(" +
            string.Join(",",columns.Select(column=>"$"+column.Name)) + ");";
    }
    private static string InertCleaningReadbackSql(ProfileTransferSqlArchiveRow row)
    {
        var columns = MailCleaningCohortRestorePolicy.ColumnsForSourceCatalog(row.TableName,row.SourceCatalog);
        return "SELECT count(*) FROM " + row.TableName + " WHERE " +
            string.Join(" AND ",columns.Select(column=>column.Name+" IS $"+column.Name)) + ";";
    }

    private static (string Name,object? Value)[] InertCleaningScalarParameters(ProfileTransferSqlArchiveRow row,
        IReadOnlyDictionary<string,object?> overrides)
    {
        var parameters = new (string Name,object? Value)[row.Fields.Count];
        for (var at=0;at<row.Fields.Count;at++)
        {
            var field=row.Fields[at];
            var value = overrides.TryGetValue(field.Name,out var changed) ? changed : field.Value.Kind switch
            {
                ProfileTransferSqlValueKind.Null => null,
                ProfileTransferSqlValueKind.Integer => (object)field.Value.NumberBits,
                ProfileTransferSqlValueKind.Text => field.Value.Text,
                _ => throw InvalidPeerRestore()
            };
            parameters[at] = ("$"+field.Name,value);
        }
        return parameters;
    }
    private async Task ImportSupportedMailCleaningCohortRowAsync(SqliteConnection connection,SqliteTransaction transaction,
        RestoreAttemptWrite exact,ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row,Dictionary<ProfileTransferRestoreInputSession.MailRestoreRoot,RestoredMailRoot> roots,
        InertCleaningRestoreRows receiving,Action requireCurrent,CancellationToken token)
    {
        var entry=borrowed.RequireCurrentImportRow(exact.Plan,row);var table=entry.Table??throw InvalidPeerRestore();
        if (!ReferenceEquals(receiving.Connection,connection) || !ReferenceEquals(receiving.Transaction,transaction) || entry.Quarantine ||
            !MailCleaningCohortRestorePolicy.IsSourceCatalog(row.SourceCatalog) || !MailCleaningCohortRestorePolicy.IsSourceCatalog(exact.Plan.SourceCatalog) ||
            row.SourceCatalog != exact.Plan.SourceCatalog ||
            row.SourceRowId is not null || !(entry.CleaningCohortParents || entry.CleaningCohortMembers || entry.CleaningCohortBatches)) throw InvalidPeerRestore();
        MailCleaningCohortRestorePolicy.RequireRow(row);
        if (row.TableName != MailCleaningCohortStorageFormat.MembersTable)
            _ = MailCleaningCohortRestorePolicy.RowActionFormat(row);
        var charge=MailCleaningCohortRestorePolicy.RequiredReceiverBytes(row,table.Encoding,token);
        if (charge<0 || charge>entry.CleaningCohortReceiverAdmitted-entry.CleaningCohortReceiverClaimed) throw InvalidPeerRestore();
        entry.CleaningCohortReceiverClaimed=checked(entry.CleaningCohortReceiverClaimed+charge);
        borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
        if(entry.CleaningCohortParents)
        {
            var original=MailCleaningCohortRestorePolicy.CaptureParent(row);
            RestoredMailRoot? owner=null;
            foreach(var root in roots.Values)
                if(root.Original.Source==table.SourceId && root.Original.Account is { } account && account.Id==original.OwnerAccountId)
                {if(owner is not null)throw InvalidPeerRestore();owner=root;}
            if(owner is not {Written:true,Original.Account:{ } sourceAccount} ||
                await ReadExactRestoredArchiveAccountAsync(connection,transaction,sourceAccount with {Id=owner.Id},token).ConfigureAwait(false)!=1)
                throw InvalidPeerRestore();
            var id=NewPeerIdentity();if(id==original.Id)throw InvalidPeerRestore();
            var values=new Dictionary<string,object?>(StringComparer.Ordinal)
            {
                ["id"]=id,["owner_account_id"]=owner.Id,["revision"]=1L,["phase"]="ImportedInert",
                ["original_cohort_id"]=original.OriginalCohortId??original.Id,
                ["original_database_epoch"]=original.OriginalDatabaseEpoch??original.SourceEpoch,
                ["original_revision"]=original.OriginalRevision??original.Revision,
                ["original_phase"]=(original.OriginalPhase??original.Phase).ToString(),
                ["member_bytes"]=0L,["intent_bytes"]=0L,["receipt_bytes"]=0L
            };
            var header=InertCleaningFieldCharge(row,receiving.Encoding,SqliteSubscriptionCurrentActionCharges.ParentFramingBytes,values);values["header_bytes"]=header;
            if(!receiving.Stored.Charge(cohorts:1,parentBytes:header))throw InvalidPeerRestore();
            await WriteLocalProfileRowAsync(connection,transaction,InertCleaningInsertSql(row),"The inert frozen-list parent was not retained.",token,InertCleaningScalarParameters(row,values)).ConfigureAwait(false);
            if(await ScalarAsync<long>(connection,InertCleaningReadbackSql(row),token,transaction,
                InertCleaningScalarParameters(row,values)).ConfigureAwait(false)!=1)throw InvalidPeerRestore();
            borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
            // Parent-only insertion is not a complete live parent observation.
            // Mapping and per-row ACK stay inside the same original transaction;
            // full membership/readback waits until all three siblings are written.
            await RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,
                MailCleaningCohortStorageFormat.ParentIdentityMapKind,original.Id,null,null,original.OwnerAccountId,false,null,id,null,token,owner.Id).ConfigureAwait(false);
            if(!receiving.Parents.TryAdd(original.Id,new(original,id,owner.Id)))throw InvalidPeerRestore();
            receiving.ParentRows++;
        }
        else if(entry.CleaningCohortMembers)
        {
            var original=MailCleaningCohortRestorePolicy.CaptureMember(row);
            if(!receiving.Parents.TryGetValue(original.CohortId,out var parent) || original.Value.Ordinal>=parent.Original.FrozenCount) throw InvalidPeerRestore();
            MailCleaningCohortRestorePolicy.RequireMemberActionShape(parent.Original,original);
            var values=new Dictionary<string,object?>(StringComparer.Ordinal){["cohort_id"]=parent.Id};
            var stored=MailSubscriptionCurrentActionsFormat.IsSourceCatalog(row.SourceCatalog) ||
                StopRetentionAndVcardOriginFormat.IsSourceCatalog(row.SourceCatalog)
                ? InertCleaningFieldCharge(row,receiving.Encoding,SqliteSubscriptionCurrentActionCharges.MemberFramingBytes,values)
                : checked(InertCleaningFieldCharge(row,receiving.Encoding,4,14,values)+
                    SqliteSubscriptionCurrentActionCharges.LegacyMemberAdditionalLogicalBytes(receiving.Encoding));
            if(!receiving.Stored.Charge(members:1,memberBytes:stored))throw InvalidPeerRestore();
            await WriteLocalProfileRowAsync(connection,transaction,InertCleaningInsertSql(row),"The inert frozen-list member was not retained.",token,InertCleaningScalarParameters(row,values)).ConfigureAwait(false);
            if(await ScalarAsync<long>(connection,InertCleaningReadbackSql(row),token,transaction,
                InertCleaningScalarParameters(row,values)).ConfigureAwait(false)!=1)throw InvalidPeerRestore();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE mail_cleaning_cohorts SET member_bytes=member_bytes+$bytes WHERE id=$id AND phase='ImportedInert';
                ""","The inert frozen-list member charge was not retained.",token,("$bytes",stored),("$id",parent.Id)).ConfigureAwait(false);
            receiving.MemberRows++;
        }
        else
        {
            await ImportSupportedInertCleaningBatchAsync(connection,transaction,exact,borrowed,row,receiving,requireCurrent,token).ConfigureAwait(false);
            receiving.BatchRows++;
        }
        borrowed.RequireCurrentImportRow(exact.Plan,row);requireCurrent();
    }
    private sealed record InertCleaningBatchValues(string CohortId, string BatchId,
        ProfileTransferDocumentValue Intent, ProfileTransferDocumentValue? Receipt)
    {
        public override string ToString() => "Imported frozen-list batch values; identities omitted.";
    }

    private async Task ImportSupportedInertCleaningBatchAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, InertCleaningRestoreRows receiving, Action requireCurrent, CancellationToken token)
    {
        var original = MailCleaningCohortRestorePolicy.CaptureBatchMetadata(row);
        if (!receiving.Parents.TryGetValue(original.CohortId, out var parent) ||
            original.SourceCatalog != parent.Original.SourceCatalog || original.RowActionFormat != parent.Original.RowActionFormat ||
            original.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat &&
                (original.DestinationFolderId is null) != !MailSubscriptionCurrentActionsFormat.HasMove(parent.Original.Actions) ||
            original.FirstOrdinal > parent.Original.FrozenCount - original.MemberCount ||
            original.ParentRevision > parent.Original.SourceRevision || original.ReviewGeneration > parent.Original.ReviewGeneration ||
            original.MembershipFingerprint != parent.Original.MembershipFingerprint ||
            original.ReviewGeneration == parent.Original.ReviewGeneration &&
                (original.ReviewFingerprint != parent.Original.ReviewFingerprint || original.UsesPublishedHeaders != parent.Original.UsesPublishedHeaders))
            throw InvalidPeerRestore();
        var memory = borrowed.RequireCurrentCleaningSqlMemory(exact.Plan, row);
        ReadOnlyMemory<byte> inputIntent = default, inputReceipt = default;
        foreach (var field in row.Fields)
            if (field.Name == "intent_json") inputIntent = field.Value.Bytes;
            else if (field.Name == "receipt_json") inputReceipt = field.Value.Bytes;
        // Exact receiver credit was claimed before this decoder, member model,
        // copied/native parameter destinations or their immutable graph arrays.
        var members = await ReadFrozenCleaningMembersAsync(connection, transaction, parent.Id,
            original.FirstOrdinal, original.MemberCount, receiving.Stored, token).ConfigureAwait(false);
        var intent = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(memory, "intent_json", inputIntent, token, original.SourceCatalog, original.RowActionFormat);
        MailCleaningCohortRestorePolicy.RequirePortableBatchValue("intent_json", intent, original, parent.Original, members, token);
        ProfileTransferDocumentValue? receipt = null;
        if (!inputReceipt.IsEmpty)
        {
            receipt = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(memory, "receipt_json", inputReceipt, token, original.SourceCatalog, original.RowActionFormat);
            MailCleaningCohortRestorePolicy.RequirePortableBatchValue("receipt_json", receipt, original, parent.Original, members, token, intent);
        }
        var intentBytes = memory.RunCapture(() => memory.CopyBytes(inputIntent.Span));
        var receiptBytes = inputReceipt.IsEmpty ? null : memory.RunCapture(() => memory.CopyBytes(inputReceipt.Span));
        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["cohort_id"] = parent.Id, ["phase"] = "ImportedInert",
            ["original_phase"] = (original.OriginalPhase ?? original.Phase).ToString(),
            ["intent_json"] = intentBytes, ["receipt_json"] = receiptBytes
        };
        var header = InertCleaningFieldCharge(row, receiving.Encoding, SqliteSubscriptionCurrentActionCharges.BatchFramingBytes, values);
        values["header_bytes"] = header;
        if (!receiving.Stored.Charge(batches: 1, batchBytes: header,
            intentBytes: intentBytes.Length, receiptBytes: receiptBytes?.Length ?? 0)) throw InvalidPeerRestore();
        var parameters = InertCleaningScalarParameters(row, values);
        await WriteLocalProfileRowAsync(connection, transaction, InertCleaningInsertSql(row), "The inert frozen-list batch was not retained.", token, parameters).ConfigureAwait(false);
        borrowed.RequireCurrentCleaningSqlMemory(exact.Plan, row); requireCurrent();
        if (await ScalarAsync<long>(connection, InertCleaningReadbackSql(row), token, transaction, parameters).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
        // The private target reader has an inert return type. It cannot expose
        // OriginalCleaningBatch intent/link/writer DTOs or hash portable bytes
        // against the separately retained historical source digest.
        var actual = await ReadImportedCleaningBatchValuesAsync(connection, transaction, parent.Id, original.Id,
            memory, intentBytes, receiptBytes, original.RowActionFormat, token).ConfigureAwait(false);
        MailCleaningCohortRestorePolicy.RequirePortableBatchValue("intent_json", actual.Intent, original, parent.Original, members, token);
        if (actual.Receipt is { } actualReceipt)
            MailCleaningCohortRestorePolicy.RequirePortableBatchValue("receipt_json", actualReceipt, original, parent.Original, members, token, actual.Intent);
        await WriteLocalProfileRowAsync(connection, transaction, """
            UPDATE mail_cleaning_cohorts SET intent_bytes=intent_bytes+$intent, receipt_bytes=receipt_bytes+$receipt
            WHERE id=$id AND phase='ImportedInert';
            """, "The inert frozen-list byte charges were not retained.", token,
            ("$intent", intentBytes.Length), ("$receipt", receiptBytes?.Length ?? 0), ("$id", parent.Id)).ConfigureAwait(false);
        borrowed.RequireCurrentCleaningSqlMemory(exact.Plan, row); requireCurrent();
        // The SAME original SQL projection owns both input copies and actual
        // readback bytes until its joined close after this complete callback.
    }

    private async Task<InertCleaningBatchValues> ReadImportedCleaningBatchValuesAsync(SqliteConnection connection,
        SqliteTransaction transaction, string cohortId, string batchId, ProfileTransferQueuedProjection actualMemory,
        ReadOnlyMemory<byte> expectedIntent, byte[]? expectedReceipt, int rowActionFormat, CancellationToken token)
    {
        var receiptLength = expectedReceipt?.Length ?? 0;
        if (await ScalarAsync<long>(connection, """
            SELECT count(*) FROM mail_cleaning_cohort_batches b JOIN mail_cleaning_cohorts p ON p.id=b.cohort_id
            WHERE b.cohort_id=$parent AND b.id=$batch AND b.phase='ImportedInert' AND p.phase='ImportedInert'
                AND b.row_action_format=$format AND p.row_action_format=$format
                AND typeof(b.intent_json)='blob' AND length(b.intent_json)=$intent AND
                ((typeof(b.receipt_json)='null' AND $receipt=0) OR
                 (typeof(b.receipt_json)='blob' AND $receipt>0 AND length(b.receipt_json)=$receipt));
            """, token, transaction, ("$parent", cohortId), ("$batch", batchId),
            ("$intent", expectedIntent.Length), ("$receipt", receiptLength), ("$format",rowActionFormat)).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
        var rows = await ReadLocalProfileRowsAsync(connection, transaction, """
            SELECT intent_json, receipt_json FROM mail_cleaning_cohort_batches
            WHERE cohort_id=$parent AND id=$batch AND phase='ImportedInert' AND row_action_format=$format LIMIT 2;
            """, reader =>
            {
                var intent = actualMemory.RunCapture(() => actualMemory.AllocateBytes(expectedIntent.Length));
                if (reader.GetBytes(0, 0, intent, 0, intent.Length) != intent.Length || !intent.AsSpan().SequenceEqual(expectedIntent.Span))
                    throw InvalidPeerRestore();
                byte[]? receipt = null;
                if (receiptLength > 0)
                {
                    receipt = actualMemory.RunCapture(() => actualMemory.AllocateBytes(receiptLength));
                    if (reader.GetBytes(1, 0, receipt, 0, receipt.Length) != receipt.Length || !receipt.AsSpan().SequenceEqual(expectedReceipt))
                        throw InvalidPeerRestore();
                }
                var intentGraph = ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(actualMemory, "intent_json", intent, token, MailSubscriptionCurrentActionsFormat.SourceCatalog, rowActionFormat);
                var receiptGraph = receipt is null ? null : ProfileTransferDocumentArchiveCodec.DecodeCleaningSqlValue(actualMemory, "receipt_json", receipt, token, MailSubscriptionCurrentActionsFormat.SourceCatalog, rowActionFormat);
                return new InertCleaningBatchValues(cohortId, batchId, intentGraph, receiptGraph);
            }, 2, token, [("$parent", cohortId), ("$batch", batchId), ("$format",rowActionFormat)]).ConfigureAwait(false);
        return rows.Count == 1 ? rows[0] : throw InvalidPeerRestore();
    }

    private async Task CompleteInertMailCleaningRestoreAsync(SqliteConnection connection, SqliteTransaction transaction,
        ProfileTransferRestoreInputSession.PeerImportPlan plan, InertCleaningRestoreRows receiving,
        Action requireCurrent, CancellationToken token)
    {
        requireCurrent();
        if (!ReferenceEquals(receiving.Connection, connection) || !ReferenceEquals(receiving.Transaction, transaction) ||
            receiving.ParentRows != plan.CleaningCohortParentRows || receiving.MemberRows != plan.CleaningCohortMemberRows ||
            receiving.BatchRows != plan.CleaningCohortBatchRows || receiving.Parents.Count != receiving.ParentRows) throw InvalidPeerRestore();
        if (await ScalarAsync<long>(connection, """
            SELECT (SELECT count(*) FROM mail_cleaning_cohorts WHERE phase!='ImportedInert' OR original_cohort_id IS NULL OR
                    original_database_epoch IS NULL OR original_phase IS NULL OR original_revision IS NULL OR revision!=1) +
                (SELECT count(*) FROM mail_cleaning_cohort_members m LEFT JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                    WHERE p.id IS NULL OR m.ordinal<0 OR m.ordinal>=p.frozen_count OR m.review_generation!=p.review_generation OR
                    (m.batch_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM mail_cleaning_cohort_batches b
                        WHERE b.cohort_id=m.cohort_id AND b.id=m.batch_id AND m.ordinal>=b.first_ordinal AND m.ordinal-b.first_ordinal<b.member_count))) +
                (SELECT count(*) FROM mail_cleaning_cohort_batches b LEFT JOIN mail_cleaning_cohorts p ON p.id=b.cohort_id
                    WHERE p.id IS NULL OR b.phase!='ImportedInert' OR b.original_phase IS NULL OR
                        b.row_action_format!=p.row_action_format OR
                        (b.row_action_format=2 AND ((p.requested_actions=1 AND b.destination_folder_id IS NOT NULL) OR
                            (p.requested_actions IN(2,3) AND b.destination_folder_id IS NULL))) OR
                        b.member_count<1 OR b.member_count>256 OR b.first_ordinal<0 OR b.first_ordinal>p.frozen_count-b.member_count OR
                        b.parent_revision>p.original_revision OR b.review_generation>p.review_generation OR b.membership_sha256!=p.membership_sha256 OR
                        (b.review_generation=p.review_generation AND (b.review_sha256 IS NOT p.review_sha256 OR b.uses_published_headers!=p.uses_published_headers))) +
                (SELECT count(*) FROM mail_cleaning_cohort_members m JOIN mail_cleaning_cohorts p ON p.id=m.cohort_id
                    WHERE p.requested_actions=2 AND (m.read_operation_id IS NOT NULL OR m.read_local_outcome!='NotRequested' OR
                        m.read_before_is_read IS NOT NULL OR m.read_source_placement_generation IS NOT NULL OR
                        m.read_queue_operation_id IS NOT NULL OR m.read_physical_settlement_known!=0 OR m.read_cleanup_held!=0 OR
                        m.read_provider_observation!='NotQueued' OR m.read_provider_terminal_known!=0 OR
                        m.read_provider_retirement_known!=0 OR m.read_provider_cleanup_held!=0 OR
                        m.read_provider_folder_path IS NOT NULL OR m.read_provider_message_id IS NOT NULL OR m.read_provider_uid_validity IS NOT NULL)) +
                (SELECT count(*) FROM mail_cleaning_cohorts p WHERE
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id)!=p.frozen_count OR
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND m.review_state!='Unreviewed')!=p.reviewed_count OR
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND m.review_state='Eligible')!=p.eligible_count OR
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND m.review_state='Protected')!=p.protected_count OR
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND m.review_state='Unknown')!=p.unknown_count OR
                    (SELECT count(*) FROM mail_cleaning_cohort_members m WHERE m.cohort_id=p.id AND m.review_state='ChangedMissing')!=p.changed_count OR
                    p.intent_bytes!=(SELECT coalesce(sum(length(intent_json)),0) FROM mail_cleaning_cohort_batches b WHERE b.cohort_id=p.id) OR
                    p.receipt_bytes!=(SELECT coalesce(sum(length(receipt_json)),0) FROM mail_cleaning_cohort_batches b WHERE b.cohort_id=p.id));
            """, token, transaction).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
        // Recompute the actual target encoding/field/BLOB sums under the same
        // transaction and independent product/global caps. Cached source
        // counters never fund a target model or native allocation.
        var usage = await ReadFrozenCleaningUsageAsync(connection, transaction, receiving.Stored, token).ConfigureAwait(false);
        RequireFrozenCleaningUsageWithinPolicy(usage, MailCleaningCohortStorageFormat.SelectedBudget);
        foreach (var parent in receiving.Parents.Values)
        {
            token.ThrowIfCancellationRequested(); requireCurrent();
            // Only HERE are all complete member and child siblings present.
            var actual = await ReadFrozenCleaningParentAsync(connection, transaction, parent.Id, receiving.Stored, token).ConfigureAwait(false)
                ?? throw InvalidPeerRestore();
            var old = parent.Original;
            if (actual.OwnerAccountId != parent.Owner || actual.Phase != MailCleaningCohortPhase.ImportedInert || actual.Revision != 1 ||
                actual.SourceScope != old.Scope || actual.SourceDatabaseEpoch != old.SourceEpoch ||
                actual.MembershipFingerprint != old.MembershipFingerprint || actual.FolderRowCount != old.FolderCount ||
                actual.UnknownListRowCount != old.UnknownListCount || actual.DestinationFolderId != old.DestinationFolderId ||
                actual.DestinationProviderPath != old.DestinationProviderPath || actual.DestinationDisplayName != old.DestinationDisplayName ||
                actual.UsesPublishedHeaders != old.UsesPublishedHeaders || actual.Counts.Frozen != old.FrozenCount ||
                actual.Counts.Reviewed != old.ReviewedCount || actual.Counts.Eligible != old.EligibleCount ||
                actual.Counts.Protected != old.ProtectedCount || actual.Counts.Unknown != old.UnknownCount || actual.Counts.ChangedMissing != old.ChangedCount ||
                actual.ReviewGeneration != old.ReviewGeneration || actual.ReviewFingerprint != old.ReviewFingerprint ||
                actual.OriginalCohortId != old.SourceLinkedCohortId || actual.OriginalDatabaseEpoch != (old.OriginalDatabaseEpoch ?? old.SourceEpoch) ||
                actual.OriginalRevision != old.SourceRevision || actual.OriginalPhase != (old.OriginalPhase ?? old.Phase) ||
                actual.RowActionFormat != old.RowActionFormat || actual.CurrentActions != old.Actions) throw InvalidPeerRestore();
        }
        requireCurrent();
    }

}
