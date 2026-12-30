// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

/// <summary>Exact retained attempt observation only. Even a persisted committed
/// state supplies no retry, imported link rebinding, Prepared or selection.</summary>
public sealed record SupportedRestoreAttemptReconciliation(string AttemptId, string SourceEpoch,
    string TargetEpoch, string State, long Items, long Mappings, long QuarantinedItems)
{
    public bool WholeRestorePrepared => false;
    public bool TargetSelected => false;
    public bool CanRetry => false;
}

public sealed partial class SqliteLocalMailStore
{
    // Sole original target's bounded immutable association metadata. The same
    // transaction helper/parameterized row writer and original peer dispatcher
    // own every effect; this is not a separate importer, plan or journal store.
    internal sealed class RestoreAttemptWrite(OwnedRuleSupportedRestoreTargetLease.RestoreStagingSet target,
        ProfileTransferRestoreInputSession.PeerImportPlan plan, string targetEpoch, string fenceSha)
    {
        internal readonly string AttemptId = Guid.NewGuid().ToString("N");
        internal string SourceEpoch { get; } = plan.SourceEpoch;
        internal string TargetEpoch => targetEpoch;
        internal string FenceSha => fenceSha;
        internal string ManifestSha { get; } = plan.ManifestSha256;
        internal int ItemsExpected { get; } = plan.ManifestCount;
        internal readonly OwnedRuleSupportedRestoreTargetLease.RestoreStagingSet Target = target;
        internal readonly ProfileTransferRestoreInputSession.PeerImportPlan Plan = plan;
        internal bool AdmissionKnown;
        internal int ItemsRecorded;
        internal long MappingsRecorded;
        internal int QuarantinesPublished;
    }
    internal async Task AdmitSupportedRestoreAttemptAsync(SqliteConnection connection,
        ProfileOwnedDatabaseLease lifecycle, RestoreAttemptWrite exact, Action requireCurrentTarget, CancellationToken token)
    {
        await RunLocalProfileTransactionAsync(true, async (actual, transaction, epoch, cancellation) =>
        {
            requireCurrentTarget(); exact.Target.BindActualPhysical();
            if (!ReferenceEquals(actual, connection) || epoch != exact.TargetEpoch || epoch == exact.SourceEpoch ||
                await ReadExactSelectedCatalogAsync(actual, transaction, cancellation).ConfigureAwait(false) != StopRetentionAndVcardOriginFormat.SourceCatalog ||
                await ScalarAsync<long>(actual, "SELECT count(*) FROM restore_import_attempts;", cancellation, transaction).ConfigureAwait(false) != 0)
                throw InvalidPeerRestore();
            await RequireExactSelectedOriginalSchemaAsync(actual, transaction, StopRetentionAndVcardOriginFormat.SourceCatalog, cancellation).ConfigureAwait(false);
            await WriteLocalProfileRowAsync(actual, transaction, """
                INSERT INTO restore_import_attempts(id,target_epoch,target_fence_sha256,source_epoch,
                    manifest_sha256,manifest_items,policy_version,state,admitted_at_utc,terminal_at_utc)
                VALUES($attempt,$target,$fence,$source,$manifest,$items,1,'Admitted',$now,NULL);
                """, "The original target did not admit its one durable restore attempt.", cancellation,
                ("$attempt",exact.AttemptId),("$target",epoch),("$fence",exact.FenceSha),("$source",exact.SourceEpoch),
                ("$manifest",exact.ManifestSha),("$items",exact.ItemsExpected),("$now",FormatInstant(DateTimeOffset.UtcNow))).ConfigureAwait(false);
            // Exhaustive same-manifest intent precedes all native outputs. Even
            // an interrupted attempt retains exact item/token/source mappings;
            // imported historical ledger rows can never resume this issuer.
            for (var ordinal = 0; ordinal < exact.ItemsExpected; ordinal++)
            {
                var item = exact.Plan.ManifestItem(ordinal); var table = exact.Plan.Entry(ordinal).Table;
                await WriteLocalProfileRowAsync(actual, transaction, """
                    INSERT INTO restore_import_items_v10(attempt_id,manifest_ordinal,item_id,payload_kind,payload_schema,
                        plaintext_length,plaintext_sha256,state,source_id,payload_group,source_table_ordinal,source_catalog,delivered_rows)
                    VALUES($attempt,$ordinal,$item,$kind,$schema,$length,$sha,'Planned',$source,$group,$table,$catalog,0);
                    """, "The original target did not retain its exact manifest intent.", cancellation,
                    ("$attempt",exact.AttemptId),("$ordinal",ordinal),("$item",item.ItemId),("$kind",(int)item.Kind),
                    ("$schema",item.PayloadSchemaVersion),("$length",item.PlaintextLength),("$sha",item.PlaintextSha256),
                    ("$source",null),("$group",null),("$table",null),("$catalog",null)).ConfigureAwait(false);
                if (table is not null)
                {
                    var catalog = exact.Plan.Entry(ordinal).ObservedCatalog ?? throw InvalidPeerRestore();
                    var selected = Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.SelectCapturedTable(table.KnownTableId, catalog);
                    if (selected.SourceTableOrdinal != table.SourceTableOrdinal || !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(catalog))
                        throw InvalidPeerRestore();
                    await WriteLocalProfileRowAsync(actual, transaction, """
                        INSERT INTO restore_import_item_observations_v10(attempt_id,manifest_ordinal,evidence_format,
                            source_id,payload_group,source_table_ordinal,known_table_id,source_catalog,text_encoding,
                            schema_sha256,delivered_rows)
                        VALUES($attempt,$ordinal,10,$source,$group,$table,$known,$catalog,$encoding,$schema,$rows);
                        """, "The actual same-item SQL observation was not retained.", cancellation,
                        ("$attempt",exact.AttemptId),("$ordinal",ordinal),("$source",table.SourceId),
                        ("$group",table.PayloadGroup),("$table",table.SourceTableOrdinal),("$known",table.KnownTableId),
                        ("$catalog",catalog),("$encoding",(int)table.Encoding),("$schema",table.SchemaSha256),("$rows",table.DeliveredRows)).ConfigureAwait(false);
                    if (await ScalarAsync<long>(actual,"""
                        SELECT count(*) FROM restore_import_item_observations_v10 v JOIN restore_import_items_v10 i
                            ON i.attempt_id=v.attempt_id AND i.manifest_ordinal=v.manifest_ordinal
                        WHERE v.attempt_id=$attempt AND v.manifest_ordinal=$ordinal AND v.evidence_format=10
                            AND v.source_id=$source AND v.payload_group=$group AND v.source_table_ordinal=$table
                            AND v.known_table_id=$known AND v.source_catalog=$catalog AND v.text_encoding=$encoding
                            AND v.schema_sha256=$schema AND v.delivered_rows=$rows
                            AND i.source_id IS NULL AND i.payload_group IS NULL AND i.source_table_ordinal IS NULL
                            AND i.source_catalog IS NULL AND i.delivered_rows=0 AND i.state='Planned';
                        """,cancellation,transaction,("$attempt",exact.AttemptId),("$ordinal",ordinal),
                        ("$source",table.SourceId),("$group",table.PayloadGroup),("$table",table.SourceTableOrdinal),
                        ("$known",table.KnownTableId),("$catalog",catalog),("$encoding",(int)table.Encoding),
                        ("$schema",table.SchemaSha256),("$rows",table.DeliveredRows)).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
                }
            }
            for (var slot = 0; slot < exact.Target.Count; slot++)
            {
                var ordinal = exact.Target.ManifestOrdinal(slot); var item = exact.Plan.ManifestItem(ordinal);
                await WriteLocalProfileRowAsync(actual, transaction, """
                    INSERT INTO restore_import_quarantine_items_v10(attempt_id,manifest_ordinal,spool_storage_key,storage_key,
                        plaintext_length,plaintext_sha256,publication_token,native_observation_sha256,writer_mode,
                        writer_key_configuration,state)
                    VALUES($attempt,$ordinal,$stage,$final,$length,$sha,$token,NULL,2,$key,'Planned');
                    """, "The exact encrypted quarantine intent was not retained.", cancellation,
                    ("$attempt",exact.AttemptId),("$ordinal",ordinal),("$stage",exact.Target.PlannedStageKey(slot)),
                    ("$final",exact.Target.PlannedFinalKey(slot)),("$length",item.PlaintextLength),("$sha",item.PlaintextSha256),
                    ("$token",exact.Target.PublicationToken(slot)),("$key",exact.Target.KeyConfiguration)).ConfigureAwait(false);
            }
            requireCurrentTarget(); return true;
        }, token, null,
            static (_, failures) => new IOException("The exact restore admission committed but its original SQL cleanup is held; do not replay.",new AggregateException(failures)),
            static failure => new SupportedRestorePeerImportCommitUncertainException(failure),
            "The original target attempt identity is unavailable.", connection, lifecycle,
            _ => exact.AdmissionKnown = true).ConfigureAwait(false);
    }
    private async Task RequireSupportedRestoreAttemptAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, CancellationToken token)
    {
        if (!exact.AdmissionKnown || await ScalarAsync<long>(connection, """
            SELECT count(*) FROM restore_import_attempts WHERE id=$attempt AND target_epoch=$target
                AND target_fence_sha256=$fence AND source_epoch=$source AND manifest_sha256=$manifest
                AND manifest_items=$items AND policy_version=1 AND state='Admitted';
            """,token,transaction,("$attempt",exact.AttemptId),("$target",exact.TargetEpoch),("$fence",exact.FenceSha),
            ("$source",exact.SourceEpoch),("$manifest",exact.ManifestSha),("$items",exact.ItemsExpected)).ConfigureAwait(false) != 1)
            throw InvalidPeerRestore();
    }
    private async Task RecordSupportedRestoreItemAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, int ordinal, string state, CancellationToken token)
    {
        var item = exact.Plan.ManifestItem(ordinal); var entry = exact.Plan.Entry(ordinal);
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE restore_import_items_v10 SET state=$state,delivered_rows=$rows
                WHERE attempt_id=$attempt AND manifest_ordinal=$ordinal AND item_id=$item
                    AND plaintext_sha256=$sha AND plaintext_length=$length AND state='Planned';
            """, "The exact one-shot item acknowledgment is unavailable.",token,
            ("$state",state),("$rows",0),("$attempt",exact.AttemptId),
            ("$ordinal",ordinal),("$item",item.ItemId),("$sha",item.PlaintextSha256),("$length",item.PlaintextLength)).ConfigureAwait(false);
        exact.ItemsRecorded++;
    }
    private Task RecordSupportedRestoreMapAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, ProfileTransferCapturePeerMembershipWitness witness,
        string targetNamespace, string targetId, string targetIncarnation, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        // The original capture witness retains the pre-omission incarnation;
        // the actual portable row deliberately carries only its omission marker.
        var authority = PeerRestoreField(row, witness.Kind == ProfileTransferCapturePeerKind.Store ? "namespace" : "incarnation");
        if (entry.Kind != witness.Kind || entry.Table is not { } table || table.SourceId != witness.SourceId ||
            table.PayloadGroup != witness.PayloadGroup || table.SourceTableOrdinal != witness.SourceTableOrdinal ||
            table.KnownTableId != witness.KnownTableId || row.SourcePageOrdinal != witness.PageOrdinal ||
            row.SourceRowOrdinal != witness.RowOrdinal || row.SourceRowId != witness.SourceRowId ||
            row.SourceCatalog != witness.SourceCatalog ||
            authority.Kind != ProfileTransferSqlValueKind.DetailsOmitted ||
            authority.Disposition != ProfileTransferSqlDisposition.AuthorityDetailsOmitted ||
            authority.Presence != ProfileTransferSqlPresence.Present || authority.Text is not null ||
            authority.NumberBits != 0 || authority.RelationKind is not null)
            throw InvalidPeerRestore();
        RequirePeerRestoreRow(row,witness,Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.Specification(row.TableName,row.SourceCatalog));
        return RecordSupportedRestoreTypedMapAsync(connection,transaction,exact,borrowed,row,(int)witness.Kind,
            witness.OriginalId,witness.Incarnation,PeerRestoreInteger(row,"revision",0,long.MaxValue-1),
            witness.ParentId,witness.Removed,targetNamespace,targetId,targetIncarnation,token);
    }
    private async Task RecordSupportedRestoreTypedMapAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, int kind, string originalId, string? originalIncarnation,
        long? originalRevision, string? parent, bool removed, string? targetNamespace,
        string targetId, string? targetIncarnation, CancellationToken token, string? targetParent = null)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan,row); var table = entry.Table ?? throw InvalidPeerRestore();
        var ordinal = exact.Plan.ManifestOrdinalForSource(table.SourceId,table.PayloadGroup,table.SourceTableOrdinal);
        if (ordinal < 0 || !ReferenceEquals(exact.Plan.Entry(ordinal),entry) || kind is < 1 or > 12 ||
            !ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog) || row.SourceCatalog < 100 &&
                (!exact.Plan.IsLegacyLocalMainSql || kind is not (8 or 9 or 10)) ||
            (kind == 5) != entry.JournalEntries ||
            (kind == 6) != entry.CalendarRoots || (kind == 7) != entry.LocalContacts ||
            (kind == 8) != entry.MailAccounts || (kind == 9) != entry.MailFolders ||
            (kind == 10) != entry.MailMessages || (kind==11)!=entry.FutureRoutingActivation || (kind==12)!=entry.CleaningCohortParents || entry.Quarantine ||
            (kind is 5 or 6 or 7) && (targetNamespace is not null || parent is not null) ||
            (kind is >= 1 and <= 4) && targetNamespace is null ||
            (kind is 8 or 9 or 10 or 11 or 12) && targetNamespace is not null ||
            (kind is 9 or 10 or 11 or 12 ? parent is null || targetParent is null : targetParent is not null) ||
            kind == 8 && parent is not null) throw InvalidPeerRestore();
        var lifetime = kind is 6 or 7 or 8 or 9 or 10 or 11 or 12 ? "Unavailable" : "Captured";
        var targetLifetime = kind is 7 or 8 or 9 or 11 or 12 ? "Unavailable" : "Captured";
        long? targetRevision = kind is 7 or 8 or 9 or 10 or 11 or 12 ? null : 0;
        var expectedName = kind switch { 1 => "peer_chat_store_identity", 2 => "peer_chat_accounts",
            3 => "peer_chat_conversations", 4 => "peer_chat_messages", 5 => "journal_entries", 6 => "calendar_events", 7 => "contacts", 8 => "accounts", 9 => "folders", 10 => "messages", 11=>MailFutureRoutingLedgerStorageFormat.ActivationTable, 12=>MailCleaningCohortStorageFormat.CohortsTable,
            _ => throw InvalidPeerRestore() };
        if (row.TableName != expectedName || table.KnownTableId != ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(expectedName) ||
            kind == 6 && (originalIncarnation is not null || originalRevision is not null || removed || originalId != targetId) ||
            kind == 7 && (originalIncarnation is not null || originalRevision is not null || removed ||
                targetIncarnation is not null || originalId == targetId) ||
            kind is >= 1 and <= 5 && (originalIncarnation is null || originalRevision is null) ||
            kind is 8 or 9 && (originalIncarnation is not null || originalRevision is not null || removed ||
                targetIncarnation is not null || originalId == targetId) ||
            kind == 10 && (originalIncarnation is not null || originalRevision is not null || removed ||
                originalId == targetId || !IsValidMessageIncarnation(targetIncarnation)) ||
            kind is >= 1 and <= 6 && targetIncarnation is null) throw InvalidPeerRestore();
        if(kind==12)
        {
            MailCleaningCohortRestorePolicy.RequireRow(row);
            _ = MailCleaningCohortRestorePolicy.RowActionFormat(row);
            var original=MailCleaningCohortRestorePolicy.CaptureParent(row);
            if(!MailCleaningCohortRestorePolicy.IsSourceCatalog(row.SourceCatalog) ||
                table.KnownTableId!=MailCleaningCohortStorageFormat.CohortsKnownTableId ||
                table.SourceTableOrdinal!=MailCleaningCohortStorageFormat.CohortsSelectedOrdinal || row.SourceRowId is not null ||
                original.Id!=originalId || original.OwnerAccountId!=parent || originalIncarnation is not null || originalRevision is not null ||
                removed || targetIncarnation is not null || !MailCleaningCohortStorageFormat.IsCanonicalId(targetId) ||
                !MailCleaningCohortStorageFormat.IsCanonicalId(targetParent) || targetId==originalId) throw InvalidPeerRestore();
        }
        if(kind==11)
        {
            var original=MailFutureRoutingLedgerStorageFormat.CaptureActivation(row);
            if(!MailFutureRoutingLedgerStorageFormat.IsSourceCatalog(row.SourceCatalog) || table.KnownTableId!=130 || table.SourceTableOrdinal!=129 || row.SourceRowId is not null ||
                original.Id!=originalId || original.OwnerAccountId!=parent || originalIncarnation is not null || originalRevision is not null ||
                removed || targetIncarnation is not null || !MailFutureRoutingLedgerStorageFormat.Identity(targetId) ||
                !MailFutureRoutingLedgerStorageFormat.Identity(targetParent) || targetId==originalId) throw InvalidPeerRestore();
        }
        if (kind is 8 or 9 or 10)
        {
            var original = borrowed.RequireCurrentMailRoot(exact.Plan,row);
            if (original.Id != originalId || (original.Folder?.AccountId ?? original.Message?.FolderId) != parent ||
                !Guid.TryParseExact(targetId,"N",out var fresh) || fresh == Guid.Empty || fresh.ToString("N") != targetId ||
                kind is 9 or 10 && (!Guid.TryParseExact(targetParent,"N",out var freshParent) || freshParent == Guid.Empty || freshParent.ToString("N") != targetParent))
                throw InvalidPeerRestore();
        }
        // Only the live original input-owned row can issue these coordinates.
        // The historical tables, supplied strings and later same-ID lookup cannot.
        // For kinds1–6 target_revision=0 records fresh mapping issuance;
        // message kind10 records only actual row generation with revisionNULL. The original
        // modern whole-input import advances its genuine Store to revision1 before commit; legacy has no source Store. This
        // inert observation does not assert its committed Store version.
        await WriteLocalProfileRowAsync(connection,transaction,"""
            INSERT INTO restore_import_typed_identity_maps_v10(attempt_id,manifest_ordinal,page_ordinal,row_ordinal,
                evidence_format,source_id,payload_group,source_table_ordinal,known_table_id,source_catalog,source_row_id,
                kind,source_lifetime_state,original_id,original_incarnation,original_revision,original_parent_id,original_removed,
                target_epoch,target_namespace,target_id,target_lifetime_state,target_incarnation,target_revision,target_parent_id)
            VALUES($attempt,$ordinal,$page,$row,10,$source,$group,$table,$known,$catalog,$rowid,$kind,$lifetime,$id,$incarnation,
                $revision,$parent,$removed,$epoch,$namespace,$target,$targetLifetime,$targetIncarnation,$targetRevision,$targetParent);
            """, "The actual typed original-to-fresh-row mapping was not retained.",token,
            ("$attempt",exact.AttemptId),("$ordinal",ordinal),("$page",row.SourcePageOrdinal),("$row",row.SourceRowOrdinal),
            ("$source",table.SourceId),("$group",table.PayloadGroup),("$table",table.SourceTableOrdinal),("$known",table.KnownTableId),
            ("$catalog",row.SourceCatalog),("$rowid",row.SourceRowId),("$kind",kind),("$lifetime",lifetime),("$id",originalId),("$incarnation",originalIncarnation),
            ("$revision",originalRevision),("$parent",parent),("$removed",removed?1:0),("$epoch",exact.TargetEpoch),
            ("$namespace",targetNamespace),("$target",targetId),("$targetLifetime",targetLifetime),
            ("$targetIncarnation",targetIncarnation),("$targetRevision",targetRevision),("$targetParent",targetParent)).ConfigureAwait(false);
        borrowed.RequireCurrentImportRow(exact.Plan,row);
        if (await ScalarAsync<long>(connection,"""
            SELECT count(*) FROM restore_import_typed_identity_maps_v10 WHERE attempt_id=$attempt AND manifest_ordinal=$ordinal
                AND page_ordinal=$page AND row_ordinal=$row AND evidence_format=10 AND source_id=$source
                AND payload_group=$group AND source_table_ordinal=$table AND known_table_id=$known AND source_catalog=$catalog
                AND source_row_id IS $rowid AND kind=$kind AND source_lifetime_state=$lifetime COLLATE BINARY AND original_id=$id COLLATE BINARY
                AND original_incarnation IS $incarnation AND original_revision IS $revision
                AND original_parent_id IS $parent AND original_removed=$removed AND target_epoch=$epoch COLLATE BINARY
                AND target_namespace IS $namespace AND target_id=$target COLLATE BINARY
                AND target_lifetime_state=$targetLifetime COLLATE BINARY
                AND target_incarnation IS $targetIncarnation COLLATE BINARY AND target_revision IS $targetRevision
                AND target_parent_id IS $targetParent COLLATE BINARY;
            """,token,transaction,("$attempt",exact.AttemptId),("$ordinal",ordinal),("$page",row.SourcePageOrdinal),
            ("$row",row.SourceRowOrdinal),("$source",table.SourceId),("$group",table.PayloadGroup),
            ("$table",table.SourceTableOrdinal),("$known",table.KnownTableId),("$catalog",row.SourceCatalog),
            ("$rowid",row.SourceRowId),("$kind",kind),("$lifetime",lifetime),("$id",originalId),("$incarnation",originalIncarnation),
            ("$revision",originalRevision),("$parent",parent),("$removed",removed?1:0),("$epoch",exact.TargetEpoch),
            ("$namespace",targetNamespace),("$target",targetId),("$targetLifetime",targetLifetime),
            ("$targetIncarnation",targetIncarnation),("$targetRevision",targetRevision),("$targetParent",targetParent)).ConfigureAwait(false) != 1)
            throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan,row);
        exact.MappingsRecorded++;
    }
    private async Task RequireSupportedRestoreCurrentEvidenceAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, CancellationToken token)
    {
        if (await ScalarAsync<long>(connection,"SELECT (SELECT count(*) FROM restore_import_item_observations_v2 WHERE attempt_id=$attempt) + " +
                "(SELECT count(*) FROM restore_import_typed_identity_maps WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v3 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v3 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v4 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v4 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v5 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v5 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v6 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v6 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v7 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v7 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_items_v8 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_quarantine_items_v8 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_item_observations_v8 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_typed_identity_maps_v8 WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_items WHERE attempt_id=$attempt)+" +
                "(SELECT count(*) FROM restore_import_quarantine_items WHERE attempt_id=$attempt);",
                token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != 0 ||
            await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_identity_maps WHERE attempt_id=$attempt;",
            token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != 0 ||
            await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM restore_import_items_v10 WHERE attempt_id=$attempt AND
                    (source_id IS NOT NULL OR payload_group IS NOT NULL OR source_table_ordinal IS NOT NULL OR
                     source_catalog IS NOT NULL OR delivered_rows<>0);
                """,token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != 0 ||
            await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_item_observations_v10 WHERE attempt_id=$attempt AND evidence_format=10;",
                token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != exact.Plan.SqlItemsExpected)
            throw InvalidPeerRestore();
        for (var ordinal = 0; ordinal < exact.ItemsExpected; ordinal++)
        {
            var item = exact.Plan.ManifestItem(ordinal); var entry = exact.Plan.Entry(ordinal);
            if (await ScalarAsync<long>(connection,"""
                SELECT count(*) FROM restore_import_items_v10 WHERE attempt_id=$attempt AND manifest_ordinal=$ordinal
                    AND item_id=$id COLLATE BINARY AND payload_kind=$kind AND payload_schema=$schema
                    AND plaintext_length=$length AND plaintext_sha256=$sha COLLATE BINARY
                    AND source_id IS NULL AND payload_group IS NULL AND source_table_ordinal IS NULL
                    AND source_catalog IS NULL AND delivered_rows=0;
                """,token,transaction,("$attempt",exact.AttemptId),("$ordinal",ordinal),("$id",item.ItemId),
                ("$kind",(int)item.Kind),("$schema",item.PayloadSchemaVersion),("$length",item.PlaintextLength),
                ("$sha",item.PlaintextSha256)).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
            if (entry.Table is { } table)
            {
                var catalog = entry.ObservedCatalog ?? throw InvalidPeerRestore();
                if (await ScalarAsync<long>(connection,"""
                    SELECT count(*) FROM restore_import_item_observations_v10 WHERE attempt_id=$attempt
                        AND manifest_ordinal=$ordinal AND evidence_format=10 AND source_id=$source AND payload_group=$group
                        AND source_table_ordinal=$table AND known_table_id=$known AND source_catalog=$catalog
                        AND text_encoding=$encoding AND schema_sha256=$schema COLLATE BINARY AND delivered_rows=$rows;
                    """,token,transaction,("$attempt",exact.AttemptId),("$ordinal",ordinal),("$source",table.SourceId),
                    ("$group",table.PayloadGroup),("$table",table.SourceTableOrdinal),("$known",table.KnownTableId),
                    ("$catalog",catalog),("$encoding",(int)table.Encoding),("$schema",table.SchemaSha256),
                    ("$rows",table.DeliveredRows)).ConfigureAwait(false) != 1) throw InvalidPeerRestore();
            }
        }
    }
    private async Task CommitSupportedRestoreAttemptAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, Action requireCurrent, CancellationToken token)
    {
        if (exact.ItemsRecorded != exact.ItemsExpected || exact.MappingsRecorded != exact.Plan.ExpectedMappings) throw InvalidPeerRestore();
        await RequireSupportedRestoreCurrentEvidenceAsync(connection,transaction,exact,token).ConfigureAwait(false);
        if (await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_typed_identity_maps_v10 WHERE attempt_id=$attempt AND evidence_format=10;",
            token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != exact.Plan.ExpectedMappings ||
            await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_items_v10 WHERE attempt_id=$attempt AND state='Planned';",
                token,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false) != 0) throw InvalidPeerRestore();
        for (var slot = 0; slot < exact.Target.Count; slot++)
        {
            requireCurrent(); var writer = exact.Target.Writer(slot);
            await writer.PublishRestoreAsync(token).ConfigureAwait(false);
            requireCurrent(); if (!writer.RestorePublished) throw InvalidPeerRestore();
            await WriteLocalProfileRowAsync(connection,transaction,"""
                UPDATE restore_import_quarantine_items_v10 SET state='Committed',native_observation_sha256=$native
                    WHERE attempt_id=$attempt AND manifest_ordinal=$ordinal AND publication_token=$token
                        AND storage_key=$key AND state='Planned' AND writer_mode=2;
                """, "The actual encrypted quarantine publication was not acknowledged.",token,
                ("$native",writer.RestoreNativeObservation()),("$attempt",exact.AttemptId),
                ("$ordinal",exact.Target.ManifestOrdinal(slot)),("$token",writer.RestorePublicationToken),("$key",writer.RestoreFinalKey)).ConfigureAwait(false);
            exact.QuarantinesPublished++;
        }
        await WriteLocalProfileRowAsync(connection,transaction,"""
            UPDATE restore_import_attempts SET state='Committed',terminal_at_utc=$now
                WHERE id=$attempt AND target_epoch=$target AND source_epoch=$source AND manifest_sha256=$manifest
                    AND state='Admitted' AND manifest_items=$items;
            """, "The exact bounded restore attempt was not acknowledged.",token,
            ("$now",FormatInstant(DateTimeOffset.UtcNow)),("$attempt",exact.AttemptId),("$target",exact.TargetEpoch),
            ("$source",exact.SourceEpoch),("$manifest",exact.ManifestSha),("$items",exact.ItemsExpected)).ConfigureAwait(false);
    }
    internal Task<SupportedRestoreAttemptReconciliation> ReadSupportedRestoreAttemptAsync(SqliteConnection owned,
        ProfileOwnedDatabaseLease lifecycle, RestoreAttemptWrite exact, CancellationToken token) =>
        RunLocalProfileTransactionAsync(false, async (connection,transaction,epoch,cancellation) =>
        {
            if (!ReferenceEquals(connection,owned) || epoch != exact.TargetEpoch ||
                await ReadExactSelectedCatalogAsync(connection,transaction,cancellation).ConfigureAwait(false) != StopRetentionAndVcardOriginFormat.SourceCatalog) throw InvalidPeerRestore();
            await RequireExactSelectedOriginalSchemaAsync(connection,transaction,StopRetentionAndVcardOriginFormat.SourceCatalog,cancellation).ConfigureAwait(false);
            // Closed numeric projection prevents corrupt stored text allocation.
            // Absence/Admitted/Committed are point observations, never retry.
            var code = await ScalarAsync<long>(connection,"""
                SELECT COALESCE((SELECT CASE state WHEN 'Admitted' THEN 1 WHEN 'Committed' THEN 2 WHEN 'Held' THEN 3 ELSE -1 END
                    FROM restore_import_attempts WHERE id=$attempt AND target_epoch=$target AND target_fence_sha256=$fence
                        AND source_epoch=$source AND manifest_sha256=$manifest AND manifest_items=$items AND policy_version=1),0);
                """,cancellation,transaction,("$attempt",exact.AttemptId),("$target",exact.TargetEpoch),
                ("$fence",exact.FenceSha),("$source",exact.SourceEpoch),("$manifest",exact.ManifestSha),("$items",exact.ItemsExpected)).ConfigureAwait(false);
            var sameId = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_attempts WHERE id=$attempt;",
                cancellation,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false);
            if (code is < 0 or > 3 || (code == 0 ? sameId != 0 : sameId != 1)) throw InvalidPeerRestore();
            var items = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_items_v10 WHERE attempt_id=$attempt;",cancellation,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false);
            var maps = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_typed_identity_maps_v10 WHERE attempt_id=$attempt AND evidence_format=10;",cancellation,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false);
            var q = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_quarantine_items_v10 WHERE attempt_id=$attempt AND state='Committed';",cancellation,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false);
            if (code != 0) await RequireSupportedRestoreCurrentEvidenceAsync(connection,transaction,exact,cancellation).ConfigureAwait(false);
            var observations = await ScalarAsync<long>(connection,"SELECT count(*) FROM restore_import_item_observations_v10 WHERE attempt_id=$attempt;",
                cancellation,transaction,("$attempt",exact.AttemptId)).ConfigureAwait(false);
            if (items < 0 || items > exact.ItemsExpected || maps < 0 || maps > exact.Plan.ExpectedMappings || q < 0 || q > exact.Target.Count ||
                code == 0 && (items != 0 || maps != 0 || q != 0 || observations != 0) || code != 0 && items != exact.ItemsExpected ||
                code == 2 && (items != exact.ItemsExpected || maps != exact.Plan.ExpectedMappings || q != exact.Target.Count)) throw InvalidPeerRestore();
            return new SupportedRestoreAttemptReconciliation(exact.AttemptId,exact.SourceEpoch,epoch,
                code switch { 0 => "Absent",1 => "Admitted",2 => "Committed",_ => "Held" },items,maps,q);
        },token,null,static (_,_) => null,static failure => failure,
            "The exact retained restore attempt is unavailable.",owned,lifecycle);
}
