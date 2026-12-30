using System.Runtime.ExceptionServices;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int SelectedSchemaSqlBudget = Tapal.Core.Domain.SupportedRestoreStorageFormat.SelectedSchemaMaximumSqlCharacters;
    private const int SelectedSchemaObjectSqlLimit = 128 * 1024;
    private sealed record SelectedSchemaObject(string Name, string Kind, string Table, int CatalogCount, string[] Tokens);

    private static Task<int> ReadExactSelectedCatalogAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken cancellationToken) =>
        ReadExactSelectedCatalogAsync(new MicrosoftProfileSqlQuery(connection, transaction), cancellationToken);

    private static async Task<int> ReadExactSelectedCatalogAsync(ProfileSqlQuery source,
        CancellationToken cancellationToken)
    {
        // Only the immutable cooperative prefixes through the exact reserved0118 target
        // are supported. IDs are catalog positions, not numeric schema versions.
        var catalog = SqliteSchema.Migrations;
        if (catalog.Count != Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SourceCatalog || SqliteSchema.CurrentVersion != Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SourceCatalog ||
            catalog[93].Id != SqliteSchema.RuleOriginalExecutionJournalMigrationId ||
            catalog[94].Id != SqliteSchema.RuleOriginalPreviewCaptureMigrationId ||
            catalog[95].Id != SqliteSchema.RuleOriginalUndoMigrationId ||
            catalog[96].Id != SqliteSchema.GenericBlobWriterBindingsMigrationId ||
            catalog[97].Id != SqliteSchema.LocalJournalMigrationId ||
            catalog[98].Id != SqliteSchema.JournalTaskLinksMigrationId ||
            catalog[99].Id != SqliteSchema.LocalPeerChatMigrationId ||
            catalog[100].Id != SqliteSchema.JournalPeerLinksMigrationId ||
            catalog[101].Id != SqliteSchema.SupportedRestoreAttemptsMigrationId ||
            catalog[102].Id != SqliteSchema.SupportedRestoreTypedJournalMigrationId ||
            catalog[103].Id != SqliteSchema.SupportedRestoreCalendarMigrationId ||
            catalog[104].Id != SqliteSchema.SupportedRestoreContactsMigrationId ||
            catalog[105].Id != SqliteSchema.SupportedRestoreMailRootsMigrationId ||
            catalog[106].Id != SqliteSchema.SupportedRestoreMailMessagesMigrationId ||
            catalog[107].Id != SqliteSchema.SupportedRestoreLegacyMailMigrationId ||
            catalog[108].Id != SqliteSchema.SupportedRestoreManifestIdentityMigrationId ||
            catalog[109].Id != SqliteSchema.FilesSearchDocumentsMigrationId ||
            catalog[110].Id != SqliteSchema.ImapHistoricalHeadersMigrationId ||
            catalog[111].Id != SqliteSchema.ReplyWatchPublicationLineageMigrationId ||
            catalog[112].Id != SqliteSchema.SpecialFolderPolicyMigrationId ||
            catalog[113].Id != SqliteSchema.GraphContactClaimInstancesMigrationId ||
            catalog[114].Id != SqliteSchema.MessageMimeImportanceEvidenceMigrationId ||
            catalog[115].Id != SqliteSchema.MailSubscriptionCatalogueMigrationId ||
            catalog[116].Id != SqliteSchema.MailSubscriptionUserMarksMigrationId ||
            catalog[117].Id != SqliteSchema.MailFutureRoutingMigrationId ||
            catalog[118].Id != SqliteSchema.FutureRuleExecutionMigrationId ||
            catalog[119].Id != SqliteSchema.MimeCleaningProtectionEvidenceMigrationId ||
            catalog[120].Id != SqliteSchema.MailCleaningCohortsMigrationId ||
            catalog[121].Id != SqliteSchema.MailSubscriptionCurrentActionsMigrationId ||
            catalog[122].Id != SqliteSchema.StopRetentionAndVcardOriginMigrationId) throw SelectedMigrationHeld();
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null; var count = 0;
        var previousOrdinal = -1; var maximumOrdinal = -1;
        try
        {
            command = source.CreateCommand("""
                SELECT id, typeof(id), length(CAST(id AS BLOB)), typeof(applied_at_utc),
                    length(CAST(applied_at_utc AS BLOB)), instr(applied_at_utc,char(0))
                FROM schema_migrations ORDER BY id COLLATE BINARY LIMIT $migrationLimit;
                """);
            command.AddParameter("$migrationLimit", checked(catalog.Count + 1));
            rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (count >= catalog.Count || rows.GetString(1) != "text" || (rows.GetInt64(2) < 1 || rows.GetInt64(2) > 128 * source.SourceTextUnitBytes) ||
                    rows.GetString(3) != "text" || (rows.GetInt64(4) < 1 || rows.GetInt64(4) > 128 * source.SourceTextUnitBytes) || rows.GetInt64(5) != 0)
                    throw SelectedMigrationHeld();
                // Immutable receipt names need not sort in catalog order. Reuse
                // the one actual ID and resolve its original compiled position.
                var id = rows.GetString(0); var ordinal = -1;
                for (var index = 0; index < catalog.Count; index++)
                    if (string.Equals(id, catalog[index].Id, StringComparison.Ordinal))
                    { ordinal = index; break; }
                // BINARY order groups duplicate IDs. Distinct known positions
                // with count=max+1 prove exactly the original contiguous prefix.
                if (ordinal < 0 || ordinal == previousOrdinal) throw SelectedMigrationHeld();
                previousOrdinal = ordinal;
                if (ordinal > maximumOrdinal) maximumOrdinal = ordinal;
                count++;
            }
            if (count != maximumOrdinal + 1 || count is not (94 or 95 or 96 or 97 or 98 or 99 or 100 or 101 or 102 or 103 or 104 or 105 or 106 or 107 or 108 or 109 or 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.SourceCatalog or Tapal.Core.Domain.MailCleaningCohortStorageFormat.SourceCatalog or Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.SourceCatalog or Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SourceCatalog)) throw SelectedMigrationHeld();
        }
        catch (Exception error) { first = error; source.RecordBody(error); }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await command.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return count;
    }

    private static Task RequireExactSelectedOriginalSchemaAsync(SqliteConnection connection,
        SqliteTransaction transaction, int prefix, CancellationToken cancellationToken) =>
        RequireExactSelectedOriginalSchemaAsync(new MicrosoftProfileSqlQuery(connection, transaction), prefix, cancellationToken);

    private static async Task RequireExactSelectedOriginalSchemaAsync(ProfileSqlQuery source,
        int prefix, CancellationToken cancellationToken)
    {
        // Exact compiled and observed schema/fingerprint/token/list/text overlap;
        // persistent credit is retained by the genuine historical Registry.
        // V7 adds two object records and at most one token per literal character.
        // Charge their UTF16/token/reference/readback overlap before the factory.
        source.ReserveOwned(checked(2 * 1024L + 64L * Tapal.Core.Domain.SupportedRestoreStorageFormat.LegacyMailSchemaCharacters),
            checked(16 + 8 * Tapal.Core.Domain.SupportedRestoreStorageFormat.LegacyMailSchemaCharacters));
        source.ReserveOwned(checked(4 * 1024L + 64L * Tapal.Core.Domain.SupportedRestoreStorageFormat.ManifestIdentitySchemaCharacters),
            checked(32 + 8 * Tapal.Core.Domain.SupportedRestoreStorageFormat.ManifestIdentitySchemaCharacters));
        source.ReserveOwned(checked(1024L * 1024 + 64L * SelectedSchemaSqlBudget),
            checked(128 + 8 * SelectedSchemaSqlBudget));
        var expected = new List<SelectedSchemaObject>();
        CaptureSelectedSchemaObjects(expected, "CREATE TABLE schema_migrations (id TEXT PRIMARY KEY NOT NULL, applied_at_utc TEXT NOT NULL);", 94);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.RuleOriginalExecutionJournalMigrationSql, 94);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.RuleOriginalPreviewCaptureMigrationSql, 95);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.RuleOriginalUndoMigrationSql, 96);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.LocalJournalMigrationSql, 98);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.JournalTaskLinksMigrationSql, 99);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.LocalPeerChatMigrationSql, 100);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.JournalPeerLinksMigrationSql, 101);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.SupportedRestoreAttemptsMigrationSql, 102);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.SupportedRestoreTypedJournalMigrationSql, 103);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreCalendarSchema(), 104);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreContactsSchema(), 105);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreMailRootsSchema(), 106);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreMailMessagesSchema(), 107);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreLegacyMailSchema(), 108);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildSupportedRestoreManifestIdentitySchema(), 109);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.FilesSearchDocumentsMigrationSql, 110);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.ImapHistoricalHeadersMigrationSql, 111);
        if (prefix is 112 or 113 or 114 or 115)
        {
            expected.RemoveAll(value => value.Name is "restore_import_items_v10" or
                "restore_import_quarantine_items_v10" or "restore_import_item_observations_v10" or
                "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected, prefix == 115 ?
                SqliteSchema.BuildImportanceRestoreCatalog115Schema() : prefix == 114 ?
                SqliteSchema.BuildGraphClaimRestoreCatalog114Schema() : prefix == 113 ?
                SqliteSchema.BuildSpecialFolderPolicyRestoreCatalog113Schema() :
                SqliteSchema.BuildReplyWatchRestoreCatalog112Schema(), prefix);
        }
        // Exact immutable schema members, including all predecessor guards and
        // successor targets. No IF NOT EXISTS adoption, semantic guess or digest
        // from schema_migrations substitutes for the actual definitions.
        CaptureSelectedSchemaObjects(expected, SqliteSchema.GraphContactClaimInstancesTableSql, 114);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.MailSubscriptionCatalogueMigrationSql, 116);
        CaptureSelectedSchemaObjects(expected, SqliteSchema.MailSubscriptionUserMarkIndexSql, 117);
        if (prefix is 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123)
        {
            expected.RemoveAll(value => value.Name.StartsWith("restore_import_", StringComparison.Ordinal));
            CaptureSelectedSchemaObjects(expected, prefix >= 117 ? SqliteSchema.BuildMailSubscriptionUserMarkCapacity117Schema() :
                SqliteSchema.BuildMailSubscriptionRestoreCapacity116Schema(), prefix);
        }
        if (prefix >= 117)
        {
            expected.RemoveAll(value => value.Table == Tapal.Core.Contracts.MailSubscriptionCatalogueStorageFormat.TableName);
            CaptureSelectedSchemaObjects(expected, SqliteSchema.BuildMailSubscriptionUserMark117Schema(), 117);
        }
        if(prefix is 118 or 119 or 120 or 121 or 122 or 123)
        {
            expected.RemoveAll(value => value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10" or "rule_original_preview_captures");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.MailFutureRoutingRestore118SchemaSql,118);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.MailFutureRoutingBusinessSchemaSql,118);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMailFutureRoutingPreview118TableSchema(),118);
        }
        if(prefix is 119 or 120 or 121 or 122 or 123)
        {
            expected.RemoveAll(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildFutureRuleExecution119RestoreSchema(),119);
            expected.RemoveAll(value=>value.Name=="rule_original_executions" && value.Kind=="table");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildFutureRuleExecution119JournalSchema(),119);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.FutureRuleExecutionMigrationSql,119);
        }
        if(Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(prefix) ||
            Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) ||
            Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) ||
            Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
        {
            source.ReserveOwned(checked(64L*Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.MigrationSqlCharacters+65536),
                checked(8*Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.MigrationSqlCharacters+1024));
            expected.RemoveAll(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMimeCleaning120RestoreSchema(),prefix);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMimeCleaning120EvidenceTableSchema(),prefix);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMimeCleaning120PublicationTableSchema(),prefix);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.MimeCleaningProtectionEvidenceMigrationSql,prefix);
        }
        if(Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(prefix))
        {
            source.ReserveOwned(checked(64L*Tapal.Core.Domain.MailCleaningCohortTransferFormat.MigrationSqlCharacters+65536),
                checked(8*Tapal.Core.Domain.MailCleaningCohortTransferFormat.MigrationSqlCharacters+1024));
            expected.RemoveAll(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMailCleaningCohorts121RestoreSchema(),prefix);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMailCleaningCohorts121TableSchema(),prefix);
        }
        if(Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) ||
            Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
        {
            source.ReserveOwned(checked(64L*Tapal.Core.Domain.MailSubscriptionCurrentActionsTransferFormat.MigrationSqlCharacters+65536),
                checked(8*Tapal.Core.Domain.MailSubscriptionCurrentActionsTransferFormat.MigrationSqlCharacters+1024));
            expected.RemoveAll(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMailSubscriptionCurrentActions122RestoreSchema(),prefix);
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildMailSubscriptionCurrentActions122TableSchema(),prefix);
        }
        if(Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix))
        {
            source.ReserveOwned(checked(64L*Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.MigrationSqlCharacters+65536),
                checked(8*Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.MigrationSqlCharacters+1024));
            expected.RemoveAll(value=>value.Name is "restore_import_items_v10" or "restore_import_quarantine_items_v10" or
                "restore_import_item_observations_v10" or "restore_import_typed_identity_maps_v10");
            CaptureSelectedSchemaObjects(expected,SqliteSchema.BuildStopRetentionAndVcardOrigin123RestoreSchema(),prefix);
        }
        var compiledObjectCount=Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix)?Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.SelectedSchemaObjectCount:Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix)?Tapal.Core.Domain.MailSubscriptionCurrentActionsTransferFormat.SelectedSchemaObjectCount:Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(prefix)?Tapal.Core.Domain.MailCleaningCohortTransferFormat.SelectedSchemaObjectCount:Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(prefix)?Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.SelectedSchemaObjectCount:prefix==119?135:prefix==118 ? 131 : 119;
        if (expected.Count != compiledObjectCount || expected.Select(row => row.Name).Distinct(StringComparer.Ordinal).Count() != compiledObjectCount)
            throw SelectedMigrationHeld();
        var expectedCount = expected.Count(row => row.CatalogCount <= prefix);
        var expectedShadowCount = prefix is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123 ? 4 : 0;
        var actualShadowNames = new HashSet<string>(StringComparer.Ordinal);
        var actualNames = new HashSet<string>(StringComparer.Ordinal);
        ProfileSqlQueryCommand? command = null; ProfileSqlQueryReader? rows = null; Exception? first = null; long aggregate = 0;
        try
        {
            command = source.CreateCommand("""
                SELECT name, type, tbl_name, sql, typeof(name), length(CAST(name AS BLOB)),
                    typeof(type), length(CAST(type AS BLOB)), typeof(tbl_name), length(CAST(tbl_name AS BLOB)),
                    typeof(sql), length(CAST(sql AS BLOB)),
                    (SELECT metadata.type FROM pragma_table_list AS metadata WHERE metadata.schema='main' AND metadata.name=sqlite_master.name COLLATE BINARY)
                FROM sqlite_master
                WHERE substr(name,1,7) <> 'sqlite_' AND
                    (name COLLATE NOCASE = 'schema_migrations' OR
                     ($includeFrozenCleaning=1 AND tbl_name COLLATE NOCASE IN('mail_cleaning_cohorts','mail_cleaning_cohort_members','mail_cleaning_cohort_batches')) OR
                     ($includeCurrentActions=1 AND substr(name,1,34) COLLATE NOCASE='mail_subscription_current_actions_') OR
                     ($includeCleaning=1 AND name COLLATE NOCASE IN('message_mime_list_evidence','provider_content_publications',
                         'provider_content_cleaning_new_plan','provider_content_cleaning_immutable')) OR
                     ($includeFutureExecution=1 AND substr(name,1,18) COLLATE NOCASE = 'queue_future_rule_') OR
                     ($includeGraphClaim=1 AND name COLLATE NOCASE = 'graph_contact_link_claims') OR
                     ($includeCatalogue=1 AND tbl_name COLLATE NOCASE = 'mail_subscription_entries') OR
                     ($includeFuture=1 AND (substr(name,1,12) COLLATE NOCASE = 'rule_future_' OR tbl_name COLLATE NOCASE IN('rule_future_activations','rule_future_arrivals'))) OR
                     substr(name,1,14) COLLATE NOCASE = 'rule_original_' OR
                     substr(name,1,8) COLLATE NOCASE = 'journal_' OR
                     substr(name,1,10) COLLATE NOCASE = 'peer_chat_' OR
                     substr(name,1,15) COLLATE NOCASE = 'restore_import_' OR
                     substr(name,1,13) COLLATE NOCASE = 'files_search_' OR
                     substr(name,1,13) COLLATE NOCASE = 'imap_history_' OR
                     name COLLATE NOCASE = 'ix_files_search_documents_message' OR
                     tbl_name COLLATE NOCASE IN ('schema_migrations','rule_original_journal_identity','rule_original_executions',
                         'rule_original_preview_captures','rule_original_undos','journal_entries','journal_links','journal_task_links','journal_peer_links',
                         'peer_chat_store_identity','peer_chat_accounts','peer_chat_conversations','peer_chat_messages',
                         'restore_import_attempts','restore_import_items','restore_import_identity_maps','restore_import_quarantine_items',
                         'restore_import_item_observations_v2','restore_import_typed_identity_maps',
                          'restore_import_typed_identity_maps_v3','restore_import_item_observations_v3',
                          'restore_import_item_observations_v4','restore_import_typed_identity_maps_v4',
                          'restore_import_item_observations_v5','restore_import_typed_identity_maps_v5',
                          'restore_import_item_observations_v6','restore_import_typed_identity_maps_v6',
                          'restore_import_item_observations_v7','restore_import_typed_identity_maps_v7',
                          'restore_import_items_v8','restore_import_quarantine_items_v8',
                          'restore_import_item_observations_v8','restore_import_typed_identity_maps_v8'))
                ORDER BY name COLLATE BINARY LIMIT $schemaLimit;
                """);
            command.AddParameter("$schemaLimit", checked(expectedCount + expectedShadowCount + 1));
            command.AddParameter("$includeGraphClaim", prefix is 114 or 115 or 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123 ? 1 : 0);
            command.AddParameter("$includeFuture", prefix is 118 or 119 or 120 or 121 or 122 or 123 ? 1 : 0);
            command.AddParameter("$includeFutureExecution",prefix is 119 or 120 or 121 or 122 or 123 ? 1 : 0);
            command.AddParameter("$includeCurrentActions", Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) || Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix) ? 1 : 0);
            command.AddParameter("$includeFrozenCleaning", Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) ||
                Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) || Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix) ? 1 : 0);
            command.AddParameter("$includeCleaning", Tapal.Core.Domain.MimeCleaningProtectionEvidenceFormat.IsSourceCatalog(prefix) ||
                Tapal.Core.Domain.MailCleaningCohortStorageFormat.IsSourceCatalog(prefix) || Tapal.Core.Domain.MailSubscriptionCurrentActionsFormat.IsSourceCatalog(prefix) || Tapal.Core.Domain.StopRetentionAndVcardOriginFormat.IsSourceCatalog(prefix) ? 1 : 0);
            command.AddParameter("$includeCatalogue", prefix is 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123 ? 1 : 0);
            rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (actualNames.Count + actualShadowNames.Count >= expectedCount + expectedShadowCount || rows.GetString(4) != "text" || (rows.GetInt64(5) < 1 || rows.GetInt64(5) > 128 * source.SourceTextUnitBytes) ||
                    rows.GetString(6) != "text" || (rows.GetInt64(7) < 1 || rows.GetInt64(7) > 16 * source.SourceTextUnitBytes) ||
                    rows.GetString(8) != "text" || (rows.GetInt64(9) < 1 || rows.GetInt64(9) > 128 * source.SourceTextUnitBytes) || rows.GetString(10) != "text" ||
                    (rows.GetInt64(11) < 1 || rows.GetInt64(11) > SelectedSchemaObjectSqlLimit * source.SourceTextUnitBytes)) throw SelectedMigrationHeld();
                aggregate = checked(aggregate + rows.GetInt64(11));
                if (aggregate > SelectedSchemaSqlBudget * source.SourceTextUnitBytes) throw SelectedMigrationHeld();
                var name = rows.GetString(0);
                if (prefix is 110 or 111 or 112 or 113 or 114 or 115 or 116 or 117 or 118 or 119 or 120 or 121 or 122 or 123 && name is "files_search_fts_data" or "files_search_fts_idx" or "files_search_fts_docsize" or "files_search_fts_config")
                {
                    if (rows.IsDBNull(12) || !IsProfileSqlInternal(name, rows.GetString(1), rows.GetString(2), false, rows.GetString(12), prefix) || !actualShadowNames.Add(name))
                        throw SelectedMigrationHeld();
                    continue;
                }
                var exact = expected.SingleOrDefault(row => row.Name == name);
                var observedTokens = SelectedSqlTokens(rows.GetString(3));
                // Migration 0038 renames provider_content_publications_upgrade38 via ALTER TABLE RENAME TO,
                // which SQLite records in sqlite_master as CREATE TABLE "provider_content_publications".
                if (exact is not null && exact.Name == "provider_content_publications" && exact.Kind == "table" &&
                    observedTokens.Length > 2 && observedTokens[2] == "\"provider_content_publications\"")
                    observedTokens[2] = "provider_content_publications";
                if (exact is null || exact.CatalogCount > prefix || !actualNames.Add(name) ||
                    rows.GetString(1) != exact.Kind || rows.GetString(2) != exact.Table ||
                    !observedTokens.SequenceEqual(exact.Tokens, StringComparer.Ordinal))
                    throw SelectedMigrationHeld();
            }
            if (actualShadowNames.Count != expectedShadowCount || expected.Any(row => row.CatalogCount <= prefix && !actualNames.Contains(row.Name))) throw SelectedMigrationHeld();
        }
        catch (Exception error) { first = error; source.RecordBody(error); }
        finally
        {
            if (rows is not null) try { await rows.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await command.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static void CaptureSelectedSchemaObjects(List<SelectedSchemaObject> output, string fixedSql, int prefix)
    {
        var tokens = SelectedSqlTokens(fixedSql, trimTerminator: false);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] != "create") continue;
            var start = i; var kindIndex = i + 1;
            if (tokens[kindIndex] is "unique" or "virtual") kindIndex++;
            var kind = tokens[kindIndex];
            if (kind is not ("table" or "index" or "trigger")) throw SelectedMigrationHeld();
            var nameIndex = kindIndex + 1; var name = tokens[nameIndex]; var table = name;
            var end = nameIndex;
            if (kind == "trigger")
            {
                var caseDepth = 0;
                while (end < tokens.Length)
                {
                    if (tokens[end] == "case") caseDepth++;
                    else if (tokens[end] == "end")
                    { if (caseDepth == 0) break; caseDepth--; }
                    end++;
                }
                if (caseDepth != 0 || end + 1 >= tokens.Length || tokens[end + 1] != ";") throw SelectedMigrationHeld();
                end++;
            }
            else
            {
                while (end < tokens.Length && tokens[end] != ";") end++;
                if (end >= tokens.Length) throw SelectedMigrationHeld();
            }
            if (kind != "table")
            {
                var on = nameIndex + 1;
                while (on < end && tokens[on] != "on") on++;
                if (on + 1 >= end) throw SelectedMigrationHeld();
                table = tokens[on + 1];
            }
            output.Add(new(name, kind, table, prefix, tokens[start..end]));
            i = end;
        }
    }

    // A finite lexical comparison of the exact reviewed CREATE statements, not
    // a SQL evaluator. Whitespace/comments/keyword case are observational;
    // literals and quoted tokens remain byte-exact. Only trailing ; is omitted.
    private static string[] SelectedSqlTokens(string sql, bool trimTerminator = true)
    {
        if (sql.Length is < 1 or > SelectedSchemaObjectSqlLimit ||
            Encoding.UTF8.GetByteCount(sql) > SelectedSchemaObjectSqlLimit) throw SelectedMigrationHeld();
        var tokens = new List<string>(); var i = 0;
        while (i < sql.Length)
        {
            if (char.IsWhiteSpace(sql[i])) { i++; continue; }
            if (sql[i] == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            { i += 2; while (i < sql.Length && sql[i] != '\n') i++; continue; }
            if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            { var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal); if (end < 0) throw SelectedMigrationHeld(); i = end + 2; continue; }
            var start = i; var value = sql[i++];
            if (value is '\'' or '"' or '`' or '[')
            {
                var terminator = value == '[' ? ']' : value; var closed = false;
                while (i < sql.Length)
                {
                    if (sql[i++] != terminator) continue;
                    if (value != '[' && i < sql.Length && sql[i] == terminator) { i++; continue; }
                    closed = true; break;
                }
                if (!closed) throw SelectedMigrationHeld();
                tokens.Add(sql[start..i]);
            }
            else if (char.IsAsciiLetterOrDigit(value) || value == '_')
            {
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                tokens.Add(sql[start..i].ToLowerInvariant());
            }
            else tokens.Add(value.ToString());
            if (tokens.Count > SelectedSchemaObjectSqlLimit) throw SelectedMigrationHeld();
        }
        while (trimTerminator && tokens.Count > 0 && tokens[^1] == ";") tokens.RemoveAt(tokens.Count - 1);
        return tokens.ToArray();
    }
}
