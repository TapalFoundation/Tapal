// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ReplyWatchPublicationLineageMigrationId = "0112_reply_watch_publication_lineage";
    // Same-table receipt rebuild: no new final selected table or archived authority.
    public static string BuildReplyWatchRestoreCatalog112Schema() =>
        BuildSupportedRestoreHistoricalHeadersCatalogSchema()
            .Replace("<=111", "<=112", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 111", "BETWEEN 94 AND 112", StringComparison.Ordinal);
    // Historical rows retain version0/unknown. New eligible Inbox completions are issued
    // only by the original final publication transaction, never by later row lookup.
    public static string ReplyWatchPublicationLineageMigrationSql => """
        ALTER TABLE provider_content_publications ADD COLUMN reply_watch_origin_version INTEGER NOT NULL DEFAULT 0 CHECK(typeof(reply_watch_origin_version) = 'integer' AND reply_watch_origin_version BETWEEN 0 AND 2);
        ALTER TABLE provider_content_publications ADD COLUMN reply_watch_message_incarnation TEXT NULL COLLATE BINARY CHECK(reply_watch_message_incarnation IS NULL OR (typeof(reply_watch_message_incarnation) = 'text' AND length(reply_watch_message_incarnation) = 32 AND reply_watch_message_incarnation NOT GLOB '*[^0-9a-f]*' AND reply_watch_message_incarnation <> '00000000000000000000000000000000'));
        ALTER TABLE provider_content_publications ADD COLUMN reply_watch_commit_order INTEGER NULL CHECK(reply_watch_commit_order IS NULL OR (typeof(reply_watch_commit_order) = 'integer' AND reply_watch_commit_order BETWEEN 1 AND 9223372036854775806));

        CREATE UNIQUE INDEX ix_provider_content_publications_reply_watch_order
        ON provider_content_publications(reply_watch_commit_order)
        WHERE reply_watch_origin_version = 1;
        CREATE INDEX ix_provider_content_publications_reply_watch_overflow
        ON provider_content_publications(reply_watch_origin_version)
        WHERE reply_watch_origin_version = 2;

        CREATE TRIGGER provider_content_reply_watch_planned
        BEFORE INSERT ON provider_content_publications
        WHEN NEW.reply_watch_origin_version <> 0 OR NEW.reply_watch_message_incarnation IS NOT NULL
             OR NEW.reply_watch_commit_order IS NOT NULL
        BEGIN
            SELECT RAISE(ABORT, 'A new provider plan cannot claim a completed original.');
        END;

        DROP TRIGGER provider_content_publication_transition;
        CREATE TRIGGER provider_content_publication_transition
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.fetch_token IS NOT OLD.fetch_token OR
            NEW.account_id IS NOT OLD.account_id OR
            NEW.message_id IS NOT OLD.message_id OR
            NEW.folder_id IS NOT OLD.folder_id OR
            NEW.route IS NOT OLD.route OR
            NEW.provider_message_id IS NOT OLD.provider_message_id OR
            NEW.imap_mailbox_path IS NOT OLD.imap_mailbox_path OR
            NEW.imap_uid_validity IS NOT OLD.imap_uid_validity OR
            NEW.prepared_at_utc IS NOT OLD.prepared_at_utc OR
            NEW.payload_version IS NOT OLD.payload_version OR
            NEW.payload_sha256 IS NOT OLD.payload_sha256 OR
            NEW.projection_status IS NOT OLD.projection_status OR
            NEW.diagnostic_codes_json IS NOT OLD.diagnostic_codes_json OR
            NEW.planned_blob_count IS NOT OLD.planned_blob_count OR
            NEW.attachment_count IS NOT OLD.attachment_count OR
            (NEW.reply_watch_origin_version = 0 AND
                (NEW.reply_watch_message_incarnation IS NOT NULL OR NEW.reply_watch_commit_order IS NOT NULL)) OR
            (NEW.reply_watch_origin_version = 1 AND
                (NEW.reply_watch_message_incarnation IS NULL OR NEW.reply_watch_commit_order IS NULL)) OR
            (NEW.reply_watch_origin_version = 2 AND
                (NEW.reply_watch_message_incarnation IS NULL OR NEW.reply_watch_commit_order IS NOT NULL)) OR
            (NEW.state = 'Held' AND NEW.reply_watch_origin_version <> 0) OR
            OLD.reply_watch_origin_version <> 0 OR OLD.reply_watch_message_incarnation IS NOT NULL OR
            OLD.reply_watch_commit_order IS NOT NULL OR OLD.state IS NOT 'Planned' OR NEW.state NOT IN ('Committed', 'Held')
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication can only finish once without rebinding.');
        END;

        CREATE TRIGGER provider_content_reply_watch_commit_proof
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.reply_watch_origin_version IN (1, 2) AND
            (NEW.state <> 'Committed' OR OLD.state <> 'Planned' OR
             NEW.route NOT IN ('Imap', 'Gmail', 'Graph') OR
             NOT EXISTS (
                 SELECT 1 FROM provider_content_fetch_tickets AS ticket
                 JOIN accounts AS account ON account.id COLLATE BINARY = ticket.account_id
                 JOIN messages AS message ON message.id COLLATE BINARY = ticket.message_id
                 JOIN folders AS folder ON folder.id COLLATE BINARY = message.folder_id
                    AND folder.account_id COLLATE BINARY = message.account_id
                 JOIN message_row_incarnations AS incarnation
                    ON incarnation.message_id COLLATE BINARY = message.id
                 JOIN provider_content_publication_blobs AS raw
                    ON raw.fetch_token COLLATE BINARY = ticket.token AND raw.ordinal = 0 AND raw.kind = 'RawMime'
                 WHERE ticket.token COLLATE BINARY = NEW.fetch_token
                   AND ticket.account_id COLLATE BINARY = NEW.account_id
                   AND ticket.message_id COLLATE BINARY = NEW.message_id
                   AND ticket.folder_id COLLATE BINARY = NEW.folder_id
                   AND ticket.route COLLATE BINARY = NEW.route
                   AND typeof(ticket.account_incarnation_id) = 'text'
                   AND account.account_incarnation_id COLLATE BINARY = ticket.account_incarnation_id
                   AND message.account_id COLLATE BINARY = NEW.account_id
                   AND message.folder_id COLLATE BINARY = NEW.folder_id
                   AND message.content_publication_token COLLATE BINARY = NEW.fetch_token
                   AND message.content_projection_status = 1
                   AND message.raw_mime_storage_key COLLATE BINARY = raw.storage_key
                   AND folder.kind COLLATE BINARY = 'Inbox'
                   AND incarnation.incarnation COLLATE BINARY = NEW.reply_watch_message_incarnation)
             OR (NEW.reply_watch_origin_version = 1 AND
                  NEW.reply_watch_commit_order IS NOT
                    COALESCE((SELECT MAX(reply_watch_commit_order)
                              FROM provider_content_publications WHERE reply_watch_origin_version = 1), 0) + 1)
             OR (NEW.reply_watch_origin_version = 2 AND
                  NOT EXISTS (SELECT 1 FROM provider_content_publications
                              WHERE reply_watch_origin_version = 1
                                AND reply_watch_commit_order = 9223372036854775806)))
        BEGIN
            SELECT RAISE(ABORT, 'Received original commit lineage is not exact.');
        END;
        CREATE TEMP TABLE tapal_restore_items_snapshot112 AS SELECT * FROM restore_import_items_v10;
        CREATE TEMP TABLE tapal_restore_quarantine_snapshot112 AS SELECT * FROM restore_import_quarantine_items_v10;
        CREATE TEMP TABLE tapal_restore_observations_snapshot112 AS SELECT * FROM restore_import_item_observations_v10;
        CREATE TEMP TABLE tapal_restore_maps_snapshot112 AS SELECT * FROM restore_import_typed_identity_maps_v10;
        DROP TABLE restore_import_typed_identity_maps_v10;
        DROP TABLE restore_import_item_observations_v10;
        DROP TABLE restore_import_quarantine_items_v10;
        DROP TABLE restore_import_items_v10;

        """ + "\n" + BuildReplyWatchRestoreCatalog112Schema() + "\n" + """

        INSERT INTO restore_import_items_v10 SELECT * FROM tapal_restore_items_snapshot112;
        INSERT INTO restore_import_quarantine_items_v10 SELECT * FROM tapal_restore_quarantine_snapshot112;
        INSERT INTO restore_import_item_observations_v10 SELECT * FROM tapal_restore_observations_snapshot112;
        INSERT INTO restore_import_typed_identity_maps_v10 SELECT * FROM tapal_restore_maps_snapshot112;
        DROP TABLE temp.tapal_restore_maps_snapshot112;
        DROP TABLE temp.tapal_restore_observations_snapshot112;
        DROP TABLE temp.tapal_restore_quarantine_snapshot112;
        DROP TABLE temp.tapal_restore_items_snapshot112;

        """;
}
