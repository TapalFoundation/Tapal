// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string StopRetentionAndVcardOriginMigrationId = "0123_stop_retention_and_vcard_origin_custody";

    // Restores the four v10 ledger tables with catalog 123 and KnownTableIds 135..137.
    public static string BuildStopRetentionAndVcardOrigin123RestoreSchema()
    {
        var schema = BuildMailSubscriptionCurrentActions122RestoreSchema();
        schema = ReplaceStopRetentionOnce(
            schema,
            "CHECK(source_table_ordinal IS NULL OR source_table_ordinal<=128 OR (source_catalog IN(118,119,120) AND source_table_ordinal<=130) OR source_catalog IN(121,122))",
            "CHECK(source_table_ordinal IS NULL OR source_table_ordinal<=128 OR (source_catalog IN(118,119,120) AND source_table_ordinal<=130) OR (source_catalog IN(121,122) AND source_table_ordinal<=133) OR source_catalog=123)");
        schema = ReplaceStopRetentionOnce(
            schema,
            "OR (source_catalog IN(121,122) AND known_table_id BETWEEN 132 AND 134 AND source_table_ordinal=known_table_id-1)",
            "OR (source_catalog IN(121,122,123) AND known_table_id BETWEEN 132 AND 134 AND source_table_ordinal=known_table_id-1) OR (source_catalog=123 AND known_table_id BETWEEN 135 AND 137 AND source_table_ordinal=known_table_id-1)");
        return schema
            .Replace("source_catalog<=122", "source_catalog<=123", StringComparison.Ordinal)
            .Replace("source_catalog BETWEEN 94 AND 122", "source_catalog BETWEEN 94 AND 123", StringComparison.Ordinal)
            .Replace("source_catalog IN(118,119,120,121,122)", "source_catalog IN(118,119,120,121,122,123)", StringComparison.Ordinal)
            .Replace("source_table_ordinal<=133", "source_table_ordinal<=136", StringComparison.Ordinal)
            .Replace("source_table_ordinal BETWEEN 0 AND 133", "source_table_ordinal BETWEEN 0 AND 136", StringComparison.Ordinal)
            .Replace("known_table_id BETWEEN 0 AND 134", "known_table_id BETWEEN 0 AND 137", StringComparison.Ordinal)
            .Replace("source_catalog IN(121,122)", "source_catalog IN(121,122,123)", StringComparison.Ordinal);
    }

    // Fail-closed restored-account reservation predicate that exempts only proven
    // local-only vCard contact receipts backed by local_import_vcard_origin_witnesses.
    // Pre-0123 unwitnessed NULL-account receipts and any account-bound contact stay held.
    internal const string RestoredAccountHasDataPredicate123Sql = """
        EXISTS(SELECT 1 FROM identities WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM folders WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM labels WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM threads WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM messages WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM operation_queue WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM sync_checkpoints WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM contacts WHERE source_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM calendar_events WHERE source_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_message_locations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_message_aliases WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_legacy_aliases WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_message_creations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_source_runs WHERE target_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_emlx_source_observations WHERE target_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_maildrop_scopes WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM draft_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM draft_preparation_cancellations WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_publications WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_target_admissions WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM generic_blob_capture_attempts WHERE account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM local_import_owned_items item
            WHERE item.account_id IS $accountId
               OR (item.account_id IS NULL AND NOT (
                   item.item_kind = 'Contact'
                   AND item.folder_id IS NULL
                   AND item.creation_token IS NULL
                   AND item.rule_creation_token IS NULL
                   AND item.rule_account_id IS NULL
                   AND NOT EXISTS(SELECT 1 FROM local_import_source_runs run
                       WHERE run.run_fingerprint IS item.run_fingerprint)
                   AND EXISTS(SELECT 1 FROM local_import_vcard_origin_witnesses vcard
                       WHERE vcard.run_fingerprint IS item.run_fingerprint
                         AND vcard.item_kind IS item.item_kind
                         AND vcard.local_id IS item.local_id
                         AND vcard.content_fingerprint IS item.content_fingerprint
                         AND vcard.contact_creation_token IS item.contact_creation_token
                         AND ((item.state = 'Committed'
                               AND vcard.contact_creation_token IS NOT NULL
                               AND EXISTS(SELECT 1 FROM local_import_contact_creations creation
                                   WHERE creation.contact_id IS item.local_id
                                     AND creation.creation_token IS vcard.contact_creation_token
                                     AND creation.run_fingerprint IS item.run_fingerprint
                                     AND creation.content_fingerprint IS item.content_fingerprint)
                               AND EXISTS(SELECT 1 FROM contacts c
                                   WHERE c.id IS item.local_id AND c.source_account_id IS NULL))
                           OR (item.state = 'Preserved'
                               AND vcard.contact_creation_token IS NULL
                               AND NOT EXISTS(SELECT 1 FROM contacts c
                                   WHERE c.id IS item.local_id AND c.source_account_id IS NOT NULL))
                           OR (item.state = 'RolledBack'
                               AND NOT EXISTS(SELECT 1 FROM contacts c
                                   WHERE c.id IS item.local_id)
                               AND NOT EXISTS(SELECT 1 FROM local_import_contact_creations creation
                                   WHERE creation.contact_id IS item.local_id)))))))
        OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates WHERE account_id IS $accountId OR account_id IS NULL)
        OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations WHERE account_id IS $accountId OR account_id IS NULL)
        OR EXISTS(SELECT 1 FROM provider_content_previous_messages WHERE account_id IS $accountId OR creation_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM provider_content_previous_labels WHERE label_account_id IS $accountId)
        OR EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id IS $accountId
            AND (lifecycle_version IS NOT 1 OR is_live IS NOT 1 OR latest_scope_token IS NOT NULL
                OR NOT EXISTS(SELECT 1 FROM accounts WHERE id IS $accountId)))
        OR EXISTS(SELECT 1 FROM attachments child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM mime_parts child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM message_labels child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM message_labels child WHERE NOT EXISTS(SELECT 1 FROM labels parent WHERE parent.id IS child.label_id))
        OR EXISTS(SELECT 1 FROM cleaning_search_candidates child WHERE NOT EXISTS(SELECT 1 FROM messages parent WHERE parent.id IS child.message_id))
        OR EXISTS(SELECT 1 FROM local_import_blob_publications child WHERE NOT EXISTS(SELECT 1 FROM local_import_message_creations parent WHERE parent.creation_token IS child.creation_token))
        OR EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests child WHERE NOT EXISTS(SELECT 1 FROM local_import_message_creations parent WHERE parent.creation_token IS child.creation_token))
        OR EXISTS(SELECT 1 FROM local_import_source_files child WHERE NOT EXISTS(SELECT 1 FROM local_import_source_runs parent WHERE parent.run_fingerprint IS child.run_fingerprint))
        OR EXISTS(SELECT 1 FROM local_import_source_observations child WHERE NOT EXISTS(SELECT 1 FROM local_import_source_runs parent WHERE parent.run_fingerprint IS child.run_fingerprint))
        OR EXISTS(SELECT 1 FROM provider_content_publication_blobs child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_messages child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_attachments child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_parts child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM provider_content_previous_labels child WHERE NOT EXISTS(SELECT 1 FROM provider_content_publications parent WHERE parent.fetch_token IS child.fetch_token))
        OR EXISTS(SELECT 1 FROM draft_publication_blobs child WHERE NOT EXISTS(SELECT 1 FROM draft_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM generic_blob_publication_plans child WHERE NOT EXISTS(SELECT 1 FROM generic_blob_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM generic_blob_publication_witnesses child WHERE NOT EXISTS(SELECT 1 FROM generic_blob_publications parent WHERE parent.operation_id IS child.operation_id))
        OR EXISTS(SELECT 1 FROM local_import_emlx_message_links child WHERE NOT EXISTS(
            SELECT 1 FROM local_import_emlx_source_observations parent
            WHERE parent.run_fingerprint IS child.run_fingerprint AND parent.source_id IS child.source_id))
        """;

    public static string BuildStopRetentionAndVcardOriginMigrationSql()
    {
        var sql = new StringBuilder();
        AppendOriginalRestoreLedgerReplacementSql(sql, BuildStopRetentionAndVcardOrigin123RestoreSchema(), "123");
        sql.AppendLine(StopRetentionAndVcardOriginCoreSql);
        return sql.ToString();
    }

    internal static string StopRetentionAndVcardOriginCoreSql => """
        -- L1181: Rebuild provider_content_fetch_tickets as WITHOUT ROWID with zero
        -- external FK regressions and recreate all 3 indexes and 16 attached triggers.
        CREATE TABLE tapal_provider_content_fetch_tickets_snapshot123 AS
            SELECT token, account_id, message_id, folder_id, route, provider_message_id,
                   imap_mailbox_path, imap_uid_validity, created_at_utc, is_current,
                   is_cancelled, account_incarnation_id
            FROM provider_content_fetch_tickets;

        DROP TABLE provider_content_fetch_tickets;

        CREATE TABLE provider_content_fetch_tickets (
            token TEXT PRIMARY KEY NOT NULL CHECK(typeof(token) = 'text' AND length(token) = 32),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            route TEXT NOT NULL CHECK(route IN ('Gmail', 'Graph', 'Imap', 'Pop3')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = 'text'),
            imap_mailbox_path TEXT NULL,
            imap_uid_validity INTEGER NULL,
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc) = 'text'),
            is_current INTEGER NOT NULL CHECK(typeof(is_current) = 'integer' AND is_current IN (0, 1)),
            is_cancelled INTEGER NOT NULL CHECK(typeof(is_cancelled) = 'integer' AND is_cancelled IN (0, 1)),
            account_incarnation_id TEXT NULL
                CHECK(account_incarnation_id IS NULL OR
                    (typeof(account_incarnation_id) = 'text' AND length(account_incarnation_id) = 32 AND
                     length(CAST(account_incarnation_id AS BLOB)) = 32 AND
                     account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                     account_incarnation_id <> '00000000000000000000000000000000')),
            CHECK(is_cancelled = 0 OR is_current = 0),
            CHECK((route = 'Imap' AND imap_mailbox_path IS NOT NULL AND typeof(imap_mailbox_path) = 'text'
                    AND imap_uid_validity IS NOT NULL AND typeof(imap_uid_validity) = 'integer'
                    AND imap_uid_validity > 0 AND imap_uid_validity <= 4294967295)
                OR (route IN ('Gmail', 'Graph', 'Pop3') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL))
        ) WITHOUT ROWID;

        INSERT INTO provider_content_fetch_tickets
            (token, account_id, message_id, folder_id, route, provider_message_id,
             imap_mailbox_path, imap_uid_validity, created_at_utc, is_current,
             is_cancelled, account_incarnation_id)
        SELECT token, account_id, message_id, folder_id, route, provider_message_id,
               imap_mailbox_path, imap_uid_validity, created_at_utc, is_current,
               is_cancelled, account_incarnation_id
        FROM tapal_provider_content_fetch_tickets_snapshot123;

        CREATE UNIQUE INDEX ix_provider_fetch_current_target
            ON provider_content_fetch_tickets(account_id, message_id) WHERE is_current = 1;

        CREATE INDEX ix_provider_fetch_current_message
            ON provider_content_fetch_tickets(message_id) WHERE is_current = 1;

        CREATE INDEX ix_provider_fetch_current_folder
            ON provider_content_fetch_tickets(folder_id) WHERE is_current = 1;

        CREATE TRIGGER provider_fetch_insert_identity
        BEFORE INSERT ON provider_content_fetch_tickets
        WHEN EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE token = NEW.token)
          OR (NEW.is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets
              WHERE account_id = NEW.account_id AND message_id = NEW.message_id AND is_current = 1))
        BEGIN
            SELECT RAISE(ABORT, 'A provider fetch token cannot be replaced.');
        END;

        CREATE TRIGGER provider_fetch_immutable
        BEFORE UPDATE ON provider_content_fetch_tickets
        WHEN NEW.token IS NOT OLD.token OR NEW.account_id IS NOT OLD.account_id
          OR NEW.message_id IS NOT OLD.message_id OR NEW.folder_id IS NOT OLD.folder_id
          OR NEW.route IS NOT OLD.route OR NEW.provider_message_id IS NOT OLD.provider_message_id
          OR NEW.imap_mailbox_path IS NOT OLD.imap_mailbox_path
          OR NEW.imap_uid_validity IS NOT OLD.imap_uid_validity
          OR NEW.created_at_utc IS NOT OLD.created_at_utc
          OR NEW.is_current > OLD.is_current OR NEW.is_cancelled < OLD.is_cancelled
        BEGIN
            SELECT RAISE(ABORT, 'A provider fetch observation cannot be rebound or renewed.');
        END;

        CREATE TRIGGER provider_fetch_preserve_evidence
        BEFORE DELETE ON provider_content_fetch_tickets
        BEGIN
            SELECT RAISE(ABORT, 'Provider fetch observations are retained evidence.');
        END;

        CREATE TRIGGER provider_fetch_incarnation_insert BEFORE INSERT ON provider_content_fetch_tickets
        WHEN NOT EXISTS(SELECT 1 FROM accounts a WHERE a.id IS NEW.account_id
            AND a.account_incarnation_id IS NEW.account_incarnation_id)
        BEGIN SELECT RAISE(ABORT,'Provider fetch ticket account incarnation does not match the live account.'); END;

        CREATE TRIGGER provider_fetch_incarnation_no_rebind BEFORE UPDATE ON provider_content_fetch_tickets
        WHEN OLD.account_incarnation_id IS NOT NEW.account_incarnation_id
        BEGIN SELECT RAISE(ABORT,'A provider fetch account incarnation cannot be rebound.'); END;

        CREATE TRIGGER pop3_fetch_target_admission BEFORE INSERT ON provider_content_fetch_tickets
        WHEN NEW.route = 'Pop3' AND (NEW.is_current IS NOT 1 OR NEW.is_cancelled IS NOT 0
            OR NOT EXISTS(SELECT 1 FROM pop3_uidl_targets t JOIN pop3_maildrop_scopes s ON s.scope_token = t.scope_token
                JOIN pop3_account_scope_anchors a ON a.account_id = t.account_id
                JOIN accounts live ON live.id = t.account_id
                JOIN messages m ON m.id = t.message_id
                JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                WHERE t.message_id IS NEW.message_id AND t.account_id IS NEW.account_id AND t.uidl IS NEW.provider_message_id
                    AND t.is_message_current = 1 AND s.account_id IS t.account_id AND s.account_lifecycle_version IS t.account_lifecycle_version
                    AND s.state = 'Active' AND a.is_live = 1 AND a.lifecycle_version IS t.account_lifecycle_version AND a.latest_scope_token IS s.scope_token
                    AND live.provider_kind = 'Pop3' AND typeof(live.is_enabled) = 'integer' AND live.is_enabled = 1
                    AND m.account_id IS t.account_id AND m.provider_message_id IS t.uidl AND m.folder_id IS NEW.folder_id
                    AND NEW.imap_mailbox_path IS NULL AND NEW.imap_uid_validity IS NULL))
        BEGIN
            SELECT RAISE(ABORT, 'A POP fetch requires its current exact UIDL source binding.');
        END;

        CREATE TRIGGER draft_witness_provider_content_fetch_tickets_insert AFTER INSERT ON provider_content_fetch_tickets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_fetch_tickets_update AFTER UPDATE ON provider_content_fetch_tickets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_fetch_tickets_delete BEFORE DELETE ON provider_content_fetch_tickets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_fetch_tickets_insert_victim BEFORE INSERT ON provider_content_fetch_tickets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets victim WHERE ((victim.token IS NEW.token) OR (victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_fetch_tickets_update_victim BEFORE UPDATE ON provider_content_fetch_tickets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets victim WHERE ((victim.token IS NEW.token) OR (victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER generic_target_provider_content_fetch_tickets_insert AFTER INSERT ON provider_content_fetch_tickets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS NEW.token OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_provider_content_fetch_tickets_delete BEFORE DELETE ON provider_content_fetch_tickets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS OLD.token OR message_id IS OLD.message_id)); END;
        CREATE TRIGGER generic_target_provider_content_fetch_tickets_update BEFORE UPDATE ON provider_content_fetch_tickets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((operation_id IS OLD.token OR message_id IS OLD.message_id) OR (operation_id IS NEW.token OR message_id IS NEW.message_id))); END;
        CREATE TRIGGER generic_target_provider_content_fetch_tickets_insert_victim BEFORE INSERT ON provider_content_fetch_tickets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets victim WHERE victim.token IS NEW.token AND ((generic_blob_target_admissions.operation_id IS victim.token OR generic_blob_target_admissions.message_id IS victim.message_id))); END;
        CREATE TRIGGER generic_target_provider_content_fetch_tickets_update_victim BEFORE UPDATE ON provider_content_fetch_tickets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_content_fetch_tickets victim WHERE victim.token IS NEW.token AND ((generic_blob_target_admissions.operation_id IS victim.token OR generic_blob_target_admissions.message_id IS victim.message_id))); END;

        CREATE TEMP TABLE tapal_0123_fetch_assert (
            valid INTEGER NOT NULL CHECK(typeof(valid) = 'integer' AND valid = 1)
        );
        INSERT INTO tapal_0123_fetch_assert(valid) VALUES(1);
        UPDATE tapal_0123_fetch_assert SET valid = CASE WHEN
            (SELECT COUNT(*) FROM provider_content_fetch_tickets) =
                (SELECT COUNT(*) FROM tapal_provider_content_fetch_tickets_snapshot123)
            AND NOT EXISTS(SELECT 1 FROM tapal_provider_content_fetch_tickets_snapshot123 o
                LEFT JOIN provider_content_fetch_tickets n ON n.token IS o.token
                    AND n.account_id IS o.account_id AND n.message_id IS o.message_id
                    AND n.folder_id IS o.folder_id AND n.route IS o.route
                    AND n.provider_message_id IS o.provider_message_id
                    AND n.imap_mailbox_path IS o.imap_mailbox_path
                    AND n.imap_uid_validity IS o.imap_uid_validity
                    AND n.created_at_utc IS o.created_at_utc
                    AND n.is_current IS o.is_current
                    AND n.is_cancelled IS o.is_cancelled
                    AND n.account_incarnation_id IS o.account_incarnation_id
                WHERE n.token IS NULL)
            AND NOT EXISTS(SELECT 1 FROM pragma_foreign_key_check)
            THEN 1 ELSE 0 END;
        DROP TABLE tapal_0123_fetch_assert;
        DROP TABLE tapal_provider_content_fetch_tickets_snapshot123;

        -- L1874: Immutable local vCard origin witness table and restored-account
        -- reservation predicate replacement.
        CREATE TABLE local_import_vcard_origin_witnesses (
            run_fingerprint TEXT NOT NULL CHECK(typeof(run_fingerprint)='text' AND length(run_fingerprint) BETWEEN 1 AND 128 AND instr(run_fingerprint,char(0))=0),
            item_kind TEXT NOT NULL CHECK(item_kind='Contact'),
            local_id TEXT NOT NULL CHECK(typeof(local_id)='text' AND length(local_id) BETWEEN 1 AND 256 AND instr(local_id,char(0))=0),
            content_fingerprint TEXT NOT NULL CHECK(typeof(content_fingerprint)='text' AND length(content_fingerprint) BETWEEN 1 AND 256 AND instr(content_fingerprint,char(0))=0),
            contact_creation_token TEXT NULL CHECK(contact_creation_token IS NULL OR
                (typeof(contact_creation_token)='text' AND length(contact_creation_token)=32 AND
                 length(CAST(contact_creation_token AS BLOB))=32 AND
                 contact_creation_token NOT GLOB '*[^0-9a-f]*' AND
                 contact_creation_token<>'00000000000000000000000000000000')),
            recorded_at_utc TEXT NOT NULL CHECK(typeof(recorded_at_utc)='text' AND length(recorded_at_utc) BETWEEN 1 AND 64 AND instr(recorded_at_utc,char(0))=0),
            PRIMARY KEY(run_fingerprint,item_kind,local_id),
            FOREIGN KEY(run_fingerprint,item_kind,local_id)
                REFERENCES local_import_owned_items(run_fingerprint,item_kind,local_id) ON DELETE RESTRICT
        ) WITHOUT ROWID;

        CREATE TRIGGER local_import_vcard_origin_insert
        BEFORE INSERT ON local_import_vcard_origin_witnesses
        WHEN EXISTS(SELECT 1 FROM local_import_vcard_origin_witnesses prior
                WHERE (prior.run_fingerprint IS NEW.run_fingerprint
                       AND prior.item_kind IS NEW.item_kind
                       AND prior.local_id IS NEW.local_id)
                   OR (NEW.contact_creation_token IS NOT NULL
                       AND prior.contact_creation_token IS NEW.contact_creation_token))
          OR EXISTS(SELECT 1 FROM local_import_source_runs run
                WHERE run.run_fingerprint IS NEW.run_fingerprint)
          OR NOT EXISTS(SELECT 1 FROM local_import_owned_items item
                WHERE item.run_fingerprint IS NEW.run_fingerprint
                  AND item.item_kind IS NEW.item_kind
                  AND item.local_id IS NEW.local_id
                  AND item.content_fingerprint IS NEW.content_fingerprint
                  AND item.contact_creation_token IS NEW.contact_creation_token
                  AND item.account_id IS NULL
                  AND item.folder_id IS NULL
                  AND item.creation_token IS NULL
                  AND item.rule_creation_token IS NULL
                  AND item.rule_account_id IS NULL
                  AND ((item.state = 'Committed'
                        AND NEW.contact_creation_token IS NOT NULL
                        AND EXISTS(SELECT 1 FROM local_import_contact_creations creation
                            WHERE creation.contact_id IS NEW.local_id
                              AND creation.creation_token IS NEW.contact_creation_token
                              AND creation.run_fingerprint IS NEW.run_fingerprint
                              AND creation.content_fingerprint IS NEW.content_fingerprint)
                        AND EXISTS(SELECT 1 FROM contacts c
                            WHERE c.id IS NEW.local_id AND c.source_account_id IS NULL))
                    OR (item.state = 'Preserved'
                        AND NEW.contact_creation_token IS NULL
                        AND NOT EXISTS(SELECT 1 FROM contacts c
                            WHERE c.id IS NEW.local_id AND c.source_account_id IS NOT NULL))))
        BEGIN SELECT RAISE(ABORT,'A local vCard origin witness requires an unattributed committed or preserved contact receipt.'); END;

        CREATE TRIGGER local_import_vcard_origin_no_update
        BEFORE UPDATE ON local_import_vcard_origin_witnesses
        BEGIN SELECT RAISE(ABORT,'A local vCard origin witness is immutable.'); END;

        CREATE TRIGGER local_import_vcard_origin_no_delete
        BEFORE DELETE ON local_import_vcard_origin_witnesses
        BEGIN SELECT RAISE(ABORT,'A local vCard origin witness is retained.'); END;

        DROP TRIGGER restored_account_reservation_admit;
        """ + $"""

        CREATE TRIGGER restored_account_reservation_admit BEFORE INSERT ON restored_account_reservations
        WHEN NOT EXISTS(SELECT 1 FROM accounts WHERE id IS NEW.account_id AND display_name IS NEW.display_name
            AND primary_address IS NEW.primary_address AND provider_kind IS NEW.provider_kind
            AND typeof(is_enabled)='integer' AND is_enabled=0)
            OR NOT EXISTS(SELECT 1 FROM pop3_account_scope_anchors WHERE account_id IS NEW.account_id
                AND lifecycle_version=1 AND is_live=1 AND latest_scope_token IS NULL)
            OR ({RestoredAccountHasDataPredicate123Sql.Replace("$accountId", "NEW.account_id", StringComparison.Ordinal)})
        BEGIN SELECT RAISE(ABORT,'A restored account reservation requires an exact disabled empty target.'); END;

        -- D4b/D4c: Token-free Stop removal tombstones, transient whole-account
        -- DeleteLocalData admission, compact capacity guard and replacement delete guards.
        CREATE TABLE provider_content_stop_removal_tombstones (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(
                typeof(operation_id)='text' AND length(operation_id)=32 AND
                length(CAST(operation_id AS BLOB))=32 AND
                operation_id NOT GLOB '*[^0-9a-f]*' AND
                operation_id <> '00000000000000000000000000000000'),
            account_id TEXT NOT NULL CHECK(
                typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND
                length(CAST(account_id AS BLOB))<=16384 AND instr(account_id,char(0))=0),
            account_incarnation_id TEXT NOT NULL CHECK(
                typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                length(CAST(account_incarnation_id AS BLOB))=32 AND
                account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                account_incarnation_id <> '00000000000000000000000000000000'),
            removal_operation_id TEXT NOT NULL CHECK(
                typeof(removal_operation_id)='text' AND length(removal_operation_id)=32 AND
                length(CAST(removal_operation_id AS BLOB))=32 AND
                removal_operation_id NOT GLOB '*[^0-9a-f]*' AND
                removal_operation_id <> '00000000000000000000000000000000'),
            removal_local_generation TEXT NOT NULL CHECK(
                typeof(removal_local_generation)='text' AND length(removal_local_generation)=32 AND
                length(CAST(removal_local_generation AS BLOB))=32 AND
                removal_local_generation NOT GLOB '*[^0-9a-f]*' AND
                removal_local_generation <> '00000000000000000000000000000000'),
            total_tickets INTEGER NOT NULL CHECK(typeof(total_tickets)='integer' AND total_tickets BETWEEN 1 AND 512),
            source_kind TEXT NOT NULL CHECK(source_kind IN ('LiveComplete','CompactRetired')),
            retired_at_utc TEXT NOT NULL CHECK(
                typeof(retired_at_utc)='text' AND length(retired_at_utc) BETWEEN 1 AND 64 AND instr(retired_at_utc,char(0))=0)
        ) WITHOUT ROWID;

        CREATE INDEX ix_provider_stop_removal_tombstones_account
            ON provider_content_stop_removal_tombstones(account_id,removal_operation_id,operation_id);

        CREATE TABLE provider_content_stop_removal_admissions (
            removal_operation_id TEXT PRIMARY KEY NOT NULL CHECK(
                typeof(removal_operation_id)='text' AND length(removal_operation_id)=32 AND
                length(CAST(removal_operation_id AS BLOB))=32 AND
                removal_operation_id NOT GLOB '*[^0-9a-f]*' AND
                removal_operation_id <> '00000000000000000000000000000000'),
            account_id TEXT NOT NULL CHECK(
                typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND
                length(CAST(account_id AS BLOB))<=16384 AND instr(account_id,char(0))=0),
            account_incarnation_id TEXT NOT NULL CHECK(
                typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                length(CAST(account_incarnation_id AS BLOB))=32 AND
                account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                account_incarnation_id <> '00000000000000000000000000000000'),
            removal_local_generation TEXT NOT NULL CHECK(
                typeof(removal_local_generation)='text' AND length(removal_local_generation)=32 AND
                length(CAST(removal_local_generation AS BLOB))=32 AND
                removal_local_generation NOT GLOB '*[^0-9a-f]*' AND
                removal_local_generation <> '00000000000000000000000000000000'),
            expected_live_operations INTEGER NOT NULL CHECK(typeof(expected_live_operations)='integer' AND expected_live_operations BETWEEN 0 AND 1024),
            expected_live_tickets INTEGER NOT NULL CHECK(typeof(expected_live_tickets)='integer' AND expected_live_tickets BETWEEN 0 AND 65536),
            expected_retired_operations INTEGER NOT NULL CHECK(typeof(expected_retired_operations)='integer' AND expected_retired_operations BETWEEN 0 AND 4096),
            expected_retired_tokens INTEGER NOT NULL CHECK(typeof(expected_retired_tokens)='integer' AND expected_retired_tokens BETWEEN 0 AND 65536),
            retired_at_utc TEXT NOT NULL CHECK(
                typeof(retired_at_utc)='text' AND length(retired_at_utc) BETWEEN 1 AND 64 AND instr(retired_at_utc,char(0))=0),
            CHECK(expected_live_operations + expected_retired_operations > 0)
        ) WITHOUT ROWID;

        CREATE TRIGGER provider_stop_removal_tombstone_insert
        BEFORE INSERT ON provider_content_stop_removal_tombstones
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones prior
                WHERE prior.operation_id IS NEW.operation_id)
          OR NOT EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions admission
                WHERE admission.removal_operation_id IS NEW.removal_operation_id
                  AND admission.account_id IS NEW.account_id
                  AND admission.account_incarnation_id IS NEW.account_incarnation_id
                  AND admission.removal_local_generation IS NEW.removal_local_generation
                  AND admission.retired_at_utc IS NEW.retired_at_utc)
          OR (NEW.source_kind = 'LiveComplete' AND NOT EXISTS(SELECT 1 FROM provider_content_stop_operations stop
                WHERE stop.operation_id IS NEW.operation_id
                  AND stop.account_id IS NEW.account_id
                  AND stop.account_incarnation_id IS NEW.account_incarnation_id
                  AND stop.total_tickets IS NEW.total_tickets
                  AND stop.state = 'Ready'))
          OR (NEW.source_kind = 'CompactRetired' AND NOT EXISTS(SELECT 1 FROM provider_content_stop_retired_operations retired
                WHERE retired.operation_id IS NEW.operation_id
                  AND retired.account_id IS NEW.account_id
                  AND retired.account_incarnation_id IS NEW.account_incarnation_id
                  AND retired.total_tickets IS NEW.total_tickets))
        BEGIN SELECT RAISE(ABORT,'A provider Stop removal tombstone requires exact admitted account removal.'); END;

        CREATE TRIGGER provider_stop_removal_tombstone_no_update
        BEFORE UPDATE ON provider_content_stop_removal_tombstones
        BEGIN SELECT RAISE(ABORT,'A provider Stop removal tombstone is immutable.'); END;

        CREATE TRIGGER provider_stop_removal_tombstone_no_delete
        BEFORE DELETE ON provider_content_stop_removal_tombstones
        BEGIN SELECT RAISE(ABORT,'A provider Stop removal tombstone is retained.'); END;

        CREATE TRIGGER provider_stop_removal_tombstone_op_id_fence
        BEFORE INSERT ON provider_content_stop_operations
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones tombstone
                WHERE tombstone.operation_id IS NEW.operation_id)
        BEGIN SELECT RAISE(ABORT,'A removed provider Stop operation ID is reserved.'); END;

        CREATE TRIGGER provider_stop_removal_admission_insert
        BEFORE INSERT ON provider_content_stop_removal_admissions
        WHEN EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions prior
                WHERE prior.removal_operation_id IS NEW.removal_operation_id)
          OR EXISTS(SELECT 1 FROM provider_content_stop_retirement_admissions legacyAdm
                WHERE legacyAdm.account_id IS NEW.account_id)
          OR NOT EXISTS(SELECT 1 FROM accounts a
                JOIN account_removal_intents intent ON intent.account_id IS a.id
                JOIN account_removal_generations generation ON generation.account_id IS a.id
                JOIN account_removal_pop_preimages preimage ON preimage.account_id IS a.id
                JOIN account_removal_pop_outcomes outcome ON outcome.account_id IS a.id
                JOIN pop3_account_scope_anchors anchor ON anchor.account_id IS a.id
                WHERE a.id IS NEW.account_id
                  AND a.account_incarnation_id IS NEW.account_incarnation_id
                  AND intent.operation_id IS NEW.removal_operation_id
                  AND intent.local_generation IS NEW.removal_local_generation
                  AND intent.mode = 'DeleteLocalData'
                  AND intent.stage = 'DeletingLocal'
                  AND intent.is_sealed = 0
                  AND generation.generation IS intent.local_generation
                  AND preimage.operation_id IS intent.operation_id
                  AND preimage.local_generation IS intent.local_generation
                  AND preimage.mode IS intent.mode
                  AND preimage.account_incarnation_id IS NEW.account_incarnation_id
                  AND outcome.operation_id IS intent.operation_id
                  AND outcome.local_generation IS intent.local_generation
                  AND preimage.before_anchor_live = 1 AND outcome.after_anchor_live = 1
                  AND preimage.before_enabled IN (0, 1) AND outcome.after_enabled = 0
                  AND outcome.after_anchor_version = preimage.before_anchor_version + preimage.before_enabled
                  AND outcome.after_anchor_head IS preimage.before_anchor_head
                  AND anchor.is_live = 1
                  AND anchor.lifecycle_version IS outcome.after_anchor_version
                  AND anchor.latest_scope_token IS outcome.after_anchor_head
                  AND a.is_enabled = 0
                  AND a.provider_kind IS preimage.provider_kind
                  AND a.primary_address IS preimage.primary_address
                  AND NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes active
                      WHERE active.account_id IS a.id AND active.state = 'Active'))
          OR (SELECT COUNT(*) FROM provider_content_stop_operations stop
                WHERE stop.account_id IS NEW.account_id) IS NOT NEW.expected_live_operations
          OR (SELECT COUNT(*) FROM provider_content_stop_tickets ticket
                JOIN provider_content_stop_operations stop ON stop.operation_id IS ticket.operation_id
                WHERE stop.account_id IS NEW.account_id) IS NOT NEW.expected_live_tickets
          OR (SELECT COUNT(*) FROM provider_content_stop_retired_operations retired
                WHERE retired.account_id IS NEW.account_id) IS NOT NEW.expected_retired_operations
          OR (SELECT COUNT(*) FROM provider_content_stop_retired_tokens token
                JOIN provider_content_stop_retired_operations retired ON retired.operation_id IS token.operation_id
                WHERE retired.account_id IS NEW.account_id) IS NOT NEW.expected_retired_tokens
          OR EXISTS(SELECT 1 FROM provider_content_stop_operations stop
                WHERE stop.account_id IS NEW.account_id
                  AND (stop.state IS NOT 'Ready'
                       OR stop.account_incarnation_id IS NOT NEW.account_incarnation_id
                       OR (SELECT COUNT(*) FROM provider_content_stop_tickets ticket
                           WHERE ticket.operation_id IS stop.operation_id) IS NOT stop.total_tickets
                       OR EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones tombstone
                           WHERE tombstone.operation_id IS stop.operation_id)
                       OR EXISTS(SELECT 1 FROM provider_content_stop_retired_operations overlap
                           WHERE overlap.operation_id IS stop.operation_id)))
          OR EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                JOIN provider_content_stop_operations stop ON stop.operation_id IS ticket.operation_id
                WHERE stop.account_id IS NEW.account_id
                  AND (ticket.state IS NOT 'Acknowledged'
                       OR ticket.result_kind IN ('Unknown', 'TicketMismatch')
                       OR NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets fetch
                           WHERE fetch.token IS ticket.fetch_token
                             AND fetch.created_at_utc IS ticket.fetch_created_at_utc
                             AND fetch.account_id IS NEW.account_id
                             AND fetch.account_incarnation_id IS NEW.account_incarnation_id)))
          OR EXISTS(SELECT 1 FROM provider_content_stop_retired_operations retired
                WHERE retired.account_id IS NEW.account_id
                  AND (retired.account_incarnation_id IS NOT NEW.account_incarnation_id
                       OR (SELECT COUNT(*) FROM provider_content_stop_retired_tokens token
                           WHERE token.operation_id IS retired.operation_id) IS NOT retired.total_tickets
                       OR EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones tombstone
                           WHERE tombstone.operation_id IS retired.operation_id)))
          OR EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens token
                JOIN provider_content_stop_retired_operations retired ON retired.operation_id IS token.operation_id
                WHERE retired.account_id IS NEW.account_id
                  AND NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets fetch
                      WHERE fetch.token IS token.fetch_token
                        AND fetch.created_at_utc IS token.fetch_created_at_utc
                        AND fetch.account_id IS NEW.account_id
                        AND fetch.account_incarnation_id IS NEW.account_incarnation_id))
          OR (SELECT COUNT(*) FROM provider_content_stop_removal_tombstones)
                + NEW.expected_live_operations + NEW.expected_retired_operations > 65536
        BEGIN SELECT RAISE(ABORT,'Provider Stop removal requires an exact complete acknowledged incarnation match.'); END;

        CREATE TRIGGER provider_stop_removal_admission_consume
        AFTER INSERT ON provider_content_stop_removal_admissions
        BEGIN
            INSERT INTO provider_content_stop_removal_tombstones
                (operation_id, account_id, account_incarnation_id, removal_operation_id,
                 removal_local_generation, total_tickets, source_kind, retired_at_utc)
            SELECT stop.operation_id, NEW.account_id, NEW.account_incarnation_id,
                   NEW.removal_operation_id, NEW.removal_local_generation,
                   stop.total_tickets, 'LiveComplete', NEW.retired_at_utc
            FROM provider_content_stop_operations stop
            WHERE stop.account_id IS NEW.account_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_live_operations
                THEN RAISE(ABORT,'Provider Stop removal live tombstone count changed.') END;

            INSERT INTO provider_content_stop_removal_tombstones
                (operation_id, account_id, account_incarnation_id, removal_operation_id,
                 removal_local_generation, total_tickets, source_kind, retired_at_utc)
            SELECT retired.operation_id, NEW.account_id, NEW.account_incarnation_id,
                   NEW.removal_operation_id, NEW.removal_local_generation,
                   retired.total_tickets, 'CompactRetired', NEW.retired_at_utc
            FROM provider_content_stop_retired_operations retired
            WHERE retired.account_id IS NEW.account_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_retired_operations
                THEN RAISE(ABORT,'Provider Stop removal retired tombstone count changed.') END;

            DELETE FROM provider_content_stop_tickets
            WHERE operation_id IN (SELECT operation_id FROM provider_content_stop_operations
                WHERE account_id IS NEW.account_id);
            SELECT CASE WHEN changes() IS NOT NEW.expected_live_tickets
                THEN RAISE(ABORT,'Provider Stop removal live ticket count changed.') END;

            DELETE FROM provider_content_stop_operations
            WHERE account_id IS NEW.account_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_live_operations
                THEN RAISE(ABORT,'Provider Stop removal live operation count changed.') END;

            DELETE FROM provider_content_stop_retired_tokens
            WHERE operation_id IN (SELECT operation_id FROM provider_content_stop_retired_operations
                WHERE account_id IS NEW.account_id);
            SELECT CASE WHEN changes() IS NOT NEW.expected_retired_tokens
                THEN RAISE(ABORT,'Provider Stop removal retired token count changed.') END;

            DELETE FROM provider_content_stop_retired_operations
            WHERE account_id IS NEW.account_id;
            SELECT CASE WHEN changes() IS NOT NEW.expected_retired_operations
                THEN RAISE(ABORT,'Provider Stop removal retired operation count changed.') END;

            DELETE FROM provider_content_stop_removal_admissions
            WHERE removal_operation_id IS NEW.removal_operation_id;
            SELECT CASE WHEN changes() IS NOT 1
                THEN RAISE(ABORT,'Provider Stop removal admission count changed.') END;
        END;

        CREATE TRIGGER provider_stop_removal_admission_no_update
        BEFORE UPDATE ON provider_content_stop_removal_admissions
        BEGIN SELECT RAISE(ABORT,'A provider Stop removal admission is immutable.'); END;

        CREATE TRIGGER provider_stop_retired_capacity_guard
        BEFORE INSERT ON provider_content_stop_ordinary_retirement_admissions
        WHEN COALESCE((SELECT SUM(total_tickets) FROM provider_content_stop_retired_operations
                WHERE account_id IS NEW.account_id AND account_incarnation_id IS NEW.account_incarnation_id), 0)
                + NEW.expected_ticket_count > 4096
          OR (SELECT COUNT(*) FROM provider_content_stop_retired_operations) + 1 > 16384
          OR (SELECT COUNT(*) FROM provider_content_stop_retired_tokens) + NEW.expected_ticket_count > 65536
        BEGIN SELECT RAISE(ABORT,'Provider Stop compact retirement capacity exceeded.'); END;

        DROP TRIGGER provider_stop_ticket_retirement_delete;
        DROP TRIGGER provider_stop_operation_retirement_delete;
        DROP TRIGGER provider_stop_retired_operation_no_delete;
        DROP TRIGGER provider_stop_retired_token_no_delete;

        CREATE TRIGGER provider_stop_ticket_retirement_delete
        BEFORE DELETE ON provider_content_stop_tickets
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_operations stop
                    ON stop.operation_id IS admission.operation_id
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS admission.operation_id
                JOIN provider_content_stop_retired_tokens token
                    ON token.fetch_token IS OLD.fetch_token
                WHERE admission.operation_id IS OLD.operation_id
                    AND stop.account_id IS admission.account_id
                    AND stop.account_incarnation_id IS admission.account_incarnation_id
                    AND retired.account_id IS stop.account_id
                    AND retired.account_incarnation_id IS stop.account_incarnation_id
                    AND token.operation_id IS OLD.operation_id
                    AND token.fetch_created_at_utc IS OLD.fetch_created_at_utc)
          AND NOT EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions admission
                JOIN provider_content_stop_operations stop
                    ON stop.operation_id IS OLD.operation_id
                JOIN provider_content_stop_removal_tombstones tombstone
                    ON tombstone.operation_id IS OLD.operation_id
                WHERE stop.account_id IS admission.account_id
                    AND stop.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.account_id IS admission.account_id
                    AND tombstone.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.removal_operation_id IS admission.removal_operation_id
                    AND tombstone.removal_local_generation IS admission.removal_local_generation
                    AND tombstone.source_kind = 'LiveComplete')
        BEGIN SELECT RAISE(ABORT,'Provider Stop ticket retirement needs atomic admission.'); END;

        CREATE TRIGGER provider_stop_operation_retirement_delete
        BEFORE DELETE ON provider_content_stop_operations
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_ordinary_retirement_admissions admission
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS admission.operation_id
                WHERE admission.operation_id IS OLD.operation_id
                    AND admission.account_id IS OLD.account_id
                    AND admission.account_incarnation_id IS OLD.account_incarnation_id
                    AND admission.expected_ticket_count IS OLD.total_tickets
                    AND retired.account_id IS OLD.account_id
                    AND retired.account_incarnation_id IS OLD.account_incarnation_id
                    AND retired.total_tickets IS OLD.total_tickets
                    AND (SELECT COUNT(*) FROM provider_content_stop_retired_tokens token
                        WHERE token.operation_id IS OLD.operation_id) IS OLD.total_tickets
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS OLD.operation_id))
          AND NOT EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions admission
                JOIN provider_content_stop_removal_tombstones tombstone
                    ON tombstone.operation_id IS OLD.operation_id
                WHERE OLD.account_id IS admission.account_id
                    AND OLD.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.account_id IS admission.account_id
                    AND tombstone.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.removal_operation_id IS admission.removal_operation_id
                    AND tombstone.removal_local_generation IS admission.removal_local_generation
                    AND tombstone.total_tickets IS OLD.total_tickets
                    AND tombstone.source_kind = 'LiveComplete'
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_tickets ticket
                        WHERE ticket.operation_id IS OLD.operation_id))
        BEGIN SELECT RAISE(ABORT,'Provider Stop operation retirement needs atomic admission.'); END;

        CREATE TRIGGER provider_stop_retired_operation_removal_delete
        BEFORE DELETE ON provider_content_stop_retired_operations
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions admission
                JOIN provider_content_stop_removal_tombstones tombstone
                    ON tombstone.operation_id IS OLD.operation_id
                WHERE OLD.account_id IS admission.account_id
                    AND OLD.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.account_id IS admission.account_id
                    AND tombstone.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.removal_operation_id IS admission.removal_operation_id
                    AND tombstone.removal_local_generation IS admission.removal_local_generation
                    AND tombstone.total_tickets IS OLD.total_tickets
                    AND tombstone.source_kind = 'CompactRetired'
                    AND NOT EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens token
                        WHERE token.operation_id IS OLD.operation_id))
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop operation needs admitted account removal.'); END;

        CREATE TRIGGER provider_stop_retired_token_removal_delete
        BEFORE DELETE ON provider_content_stop_retired_tokens
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_stop_removal_admissions admission
                JOIN provider_content_stop_retired_operations retired
                    ON retired.operation_id IS OLD.operation_id
                JOIN provider_content_stop_removal_tombstones tombstone
                    ON tombstone.operation_id IS OLD.operation_id
                WHERE retired.account_id IS admission.account_id
                    AND retired.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.account_id IS admission.account_id
                    AND tombstone.account_incarnation_id IS admission.account_incarnation_id
                    AND tombstone.removal_operation_id IS admission.removal_operation_id
                    AND tombstone.removal_local_generation IS admission.removal_local_generation
                    AND tombstone.source_kind = 'CompactRetired')
        BEGIN SELECT RAISE(ABORT,'A retired provider Stop token needs admitted account removal.'); END;
        """;

    private static string ReplaceStopRetentionOnce(string source, string before, string after)
    {
        var at = source.IndexOf(before, StringComparison.Ordinal);
        if (at < 0 || source.IndexOf(before, at + before.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("The immutable 122 schema operand changed.");
        return source[..at] + after + source[(at + before.Length)..];
    }
}
