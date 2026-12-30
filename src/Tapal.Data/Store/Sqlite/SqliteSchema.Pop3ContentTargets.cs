namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string Pop3ContentTargetsMigrationId = "0040_pop3_content_targets";

    // UIDL association and first retained raw evidence. No automatic legacy adoption,
    // source enrollment, retrieval, file deletion or provider activation is implied.
    public const string Pop3ContentTargetsMigrationSql = """
        -- No released source path has issued POP tickets. Unknown evidence must not
        -- receive a guessed UIDL binding when this prerequisite is installed.
        CREATE TEMP TABLE pop3_content_targets_upgrade40_assert (valid INTEGER NOT NULL CHECK(valid = 1));
        INSERT INTO pop3_content_targets_upgrade40_assert(valid)
        SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets WHERE route = 'Pop3')
            AND NOT EXISTS(SELECT 1 FROM provider_content_publications WHERE route = 'Pop3') THEN 1 ELSE 0 END;
        DROP TABLE pop3_content_targets_upgrade40_assert;

        CREATE TABLE pop3_uidl_targets (
            message_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(message_id) = 'text' AND length(message_id) = 76
                AND substr(message_id, 1, 12) = 'pop-uidl-v1-' AND substr(message_id, 13) NOT GLOB '*[^0-9a-f]*'),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096 AND length(CAST(account_id AS BLOB)) <= 16384),
            scope_token TEXT NOT NULL CHECK(typeof(scope_token) = 'text' AND length(scope_token) = 32 AND scope_token NOT GLOB '*[^0-9a-f]*'),
            account_lifecycle_version INTEGER NOT NULL CHECK(typeof(account_lifecycle_version) = 'integer' AND account_lifecycle_version >= 1),
            uidl TEXT NOT NULL CHECK(typeof(uidl) = 'text' AND length(uidl) BETWEEN 1 AND 512 AND length(CAST(uidl AS BLOB)) <= 2048),
            initial_folder_id TEXT NOT NULL CHECK(typeof(initial_folder_id) = 'text' AND length(initial_folder_id) BETWEEN 1 AND 4096 AND length(CAST(initial_folder_id AS BLOB)) <= 16384),
            reserved_at_utc TEXT NOT NULL CHECK(typeof(reserved_at_utc) = 'text' AND length(reserved_at_utc) BETWEEN 1 AND 64),
            is_message_current INTEGER NOT NULL CHECK(typeof(is_message_current) = 'integer' AND is_message_current IN (0, 1)),
            first_publication_token TEXT NULL CHECK(first_publication_token IS NULL OR (typeof(first_publication_token) = 'text' AND length(first_publication_token) = 32 AND first_publication_token NOT GLOB '*[^0-9a-f]*')),
            first_raw_sha256 TEXT NULL CHECK(first_raw_sha256 IS NULL OR (typeof(first_raw_sha256) = 'text' AND length(first_raw_sha256) = 64 AND first_raw_sha256 NOT GLOB '*[^0-9a-f]*')),
            first_raw_length INTEGER NULL CHECK(first_raw_length IS NULL OR (typeof(first_raw_length) = 'integer' AND first_raw_length BETWEEN 0 AND 67108864)),
            UNIQUE(account_id, scope_token, uidl),
            CHECK((first_publication_token IS NULL AND first_raw_sha256 IS NULL AND first_raw_length IS NULL)
                OR (first_publication_token IS NOT NULL AND first_raw_sha256 IS NOT NULL AND first_raw_length IS NOT NULL))
        );
        CREATE INDEX ix_pop3_uidl_targets_account_scope ON pop3_uidl_targets(account_id, scope_token, message_id);

        CREATE TRIGGER pop3_target_insert_collision BEFORE INSERT ON pop3_uidl_targets
        WHEN EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE message_id = NEW.message_id)
            OR EXISTS(SELECT 1 FROM pop3_uidl_targets WHERE account_id = NEW.account_id AND scope_token = NEW.scope_token AND uidl = NEW.uidl)
        BEGIN
            SELECT RAISE(ABORT, 'A POP UIDL target cannot replace retained source identity.');
        END;
        CREATE TRIGGER pop3_target_insert_admission BEFORE INSERT ON pop3_uidl_targets
        WHEN NEW.is_message_current IS NOT 1 OR NEW.first_publication_token IS NOT NULL
            OR NEW.first_raw_sha256 IS NOT NULL OR NEW.first_raw_length IS NOT NULL
            OR NOT EXISTS(SELECT 1 FROM pop3_maildrop_scopes s
                JOIN pop3_account_scope_anchors a ON a.account_id = s.account_id
                JOIN accounts live ON live.id = s.account_id
                JOIN messages m ON m.id = NEW.message_id
                JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                WHERE s.scope_token IS NEW.scope_token AND s.account_id IS NEW.account_id
                    AND s.account_lifecycle_version IS NEW.account_lifecycle_version AND s.state = 'Active'
                    AND a.lifecycle_version IS NEW.account_lifecycle_version AND a.is_live = 1 AND a.latest_scope_token IS s.scope_token
                    AND live.provider_kind = 'Pop3' AND typeof(live.is_enabled) = 'integer' AND live.is_enabled = 1
                    AND m.account_id IS NEW.account_id AND m.folder_id IS NEW.initial_folder_id AND m.provider_message_id IS NEW.uidl
                    AND m.thread_id IS NULL AND m.raw_mime_storage_key IS NULL AND m.plain_text_body IS NULL AND m.html_body IS NULL
                    AND m.is_body_truncated IS 1 AND m.has_attachments IS 0 AND m.has_known_date IS 0
                    AND m.date_utc IS '1970-01-01T00:00:00.0000000+00:00'
                    AND m.from_address IS '' AND m.subject IS '' AND m.body_preview IS ''
                    AND m.to_json IS '[]' AND m.cc_json IS '[]' AND m.bcc_json IS '[]'
                    AND m.content_projection_status IS 0 AND m.content_diagnostic_codes_json IS '[]' AND m.content_publication_token IS NULL
                    AND NOT EXISTS(SELECT 1 FROM attachments WHERE message_id = m.id)
                    AND NOT EXISTS(SELECT 1 FROM mime_parts WHERE message_id = m.id))
        BEGIN
            SELECT RAISE(ABORT, 'A POP UIDL target requires its active exact source and unavailable placeholder.');
        END;
        CREATE TRIGGER pop3_target_no_delete BEFORE DELETE ON pop3_uidl_targets
        BEGIN
            SELECT RAISE(ABORT, 'POP UIDL target history is retained.');
        END;
        CREATE TRIGGER pop3_target_update_guard BEFORE UPDATE ON pop3_uidl_targets
        WHEN NEW.message_id IS NOT OLD.message_id OR NEW.account_id IS NOT OLD.account_id
            OR NEW.scope_token IS NOT OLD.scope_token OR NEW.account_lifecycle_version IS NOT OLD.account_lifecycle_version
            OR NEW.uidl IS NOT OLD.uidl OR NEW.initial_folder_id IS NOT OLD.initial_folder_id OR NEW.reserved_at_utc IS NOT OLD.reserved_at_utc
            OR NEW.is_message_current > OLD.is_message_current
            OR NOT ((NEW.first_publication_token IS OLD.first_publication_token AND NEW.first_raw_sha256 IS OLD.first_raw_sha256 AND NEW.first_raw_length IS OLD.first_raw_length)
                OR (OLD.first_publication_token IS NULL AND OLD.first_raw_sha256 IS NULL AND OLD.first_raw_length IS NULL
                    AND EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
                        WHERE p.fetch_token IS NEW.first_publication_token AND p.state = 'Committed' AND p.route = 'Pop3'
                            AND p.account_id IS OLD.account_id AND p.message_id IS OLD.message_id AND p.provider_message_id IS OLD.uidl
                            AND b.kind = 'RawMime' AND b.sha256 IS NEW.first_raw_sha256 AND b.plaintext_length IS NEW.first_raw_length)))
        BEGIN
            SELECT RAISE(ABORT, 'A POP UIDL target cannot be rebound, revived or change first raw evidence.');
        END;
        CREATE TRIGGER pop3_target_revoke_fetch AFTER UPDATE OF is_message_current ON pop3_uidl_targets
        WHEN OLD.is_message_current = 1 AND NEW.is_message_current = 0
        BEGIN
            UPDATE provider_content_fetch_tickets SET is_current = 0
            WHERE route = 'Pop3' AND account_id = NEW.account_id AND message_id = NEW.message_id AND is_current = 1;
        END;
        CREATE TRIGGER pop3_target_message_deleted BEFORE DELETE ON messages
        BEGIN
            UPDATE pop3_uidl_targets SET is_message_current = 0 WHERE message_id = OLD.id AND is_message_current = 1;
        END;
        -- Fresh reservations insert the placeholder BEFORE the target. A later real
        -- INSERT (including REPLACE) must never revive the retained association.
        CREATE TRIGGER pop3_target_message_inserted AFTER INSERT ON messages
        BEGIN
            UPDATE pop3_uidl_targets SET is_message_current = 0 WHERE message_id = NEW.id AND is_message_current = 1;
        END;
        CREATE TRIGGER pop3_target_message_identity_changed AFTER UPDATE OF id, account_id, provider_message_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id OR NEW.provider_message_id IS NOT OLD.provider_message_id
        BEGIN
            UPDATE pop3_uidl_targets SET is_message_current = 0 WHERE (message_id = OLD.id OR message_id = NEW.id) AND is_message_current = 1;
        END;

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
        CREATE TRIGGER pop3_publication_target_admission BEFORE INSERT ON provider_content_publications
        WHEN NEW.route = 'Pop3' AND NOT EXISTS(SELECT 1 FROM pop3_uidl_targets t JOIN pop3_maildrop_scopes s ON s.scope_token = t.scope_token
                JOIN pop3_account_scope_anchors a ON a.account_id = t.account_id
                JOIN accounts live ON live.id = t.account_id
                JOIN messages m ON m.id = t.message_id
                JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                WHERE t.message_id IS NEW.message_id AND t.account_id IS NEW.account_id AND t.uidl IS NEW.provider_message_id
                    AND t.is_message_current = 1 AND s.account_id IS t.account_id AND s.account_lifecycle_version IS t.account_lifecycle_version
                    AND s.state = 'Active' AND a.is_live = 1 AND a.lifecycle_version IS t.account_lifecycle_version AND a.latest_scope_token IS s.scope_token
                    AND live.provider_kind = 'Pop3' AND typeof(live.is_enabled) = 'integer' AND live.is_enabled = 1
                    AND m.account_id IS t.account_id AND m.provider_message_id IS t.uidl AND m.folder_id IS NEW.folder_id
                    AND NEW.imap_mailbox_path IS NULL AND NEW.imap_uid_validity IS NULL)
        BEGIN
            SELECT RAISE(ABORT, 'A POP publication requires its current exact UIDL source binding.');
        END;
        CREATE TRIGGER pop3_raw_plan_matches_first BEFORE INSERT ON provider_content_publication_blobs
        WHEN NEW.kind = 'RawMime' AND NEW.ordinal = 0
            AND EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token = NEW.fetch_token AND p.route = 'Pop3')
            AND NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN pop3_uidl_targets t ON t.message_id = p.message_id AND t.account_id = p.account_id
                WHERE p.fetch_token = NEW.fetch_token AND t.uidl IS p.provider_message_id
                    AND (t.first_publication_token IS NULL OR (t.first_raw_sha256 IS NEW.sha256 AND t.first_raw_length IS NEW.plaintext_length)))
        BEGIN
            SELECT RAISE(ABORT, 'POP UIDL raw bytes differ from retained first publication evidence.');
        END;
        -- Aggregate writes have already invalidated this ticket. Recheck durable
        -- source/target authority, never require or restore ticket currentness here.
        CREATE TRIGGER pop3_publication_commit_admission BEFORE UPDATE OF state ON provider_content_publications
        WHEN NEW.route = 'Pop3' AND NEW.state = 'Committed' AND (
            NOT EXISTS(SELECT 1 FROM pop3_uidl_targets t JOIN pop3_maildrop_scopes s ON s.scope_token = t.scope_token
                JOIN pop3_account_scope_anchors a ON a.account_id = t.account_id
                JOIN accounts live ON live.id = t.account_id
                JOIN messages m ON m.id = t.message_id
                JOIN folders f ON f.id = m.folder_id AND f.account_id = m.account_id
                WHERE t.message_id IS NEW.message_id AND t.account_id IS NEW.account_id AND t.uidl IS NEW.provider_message_id
                    AND t.is_message_current = 1 AND s.account_id IS t.account_id AND s.account_lifecycle_version IS t.account_lifecycle_version
                    AND s.state = 'Active' AND a.is_live = 1 AND a.lifecycle_version IS t.account_lifecycle_version AND a.latest_scope_token IS s.scope_token
                    AND live.provider_kind = 'Pop3' AND typeof(live.is_enabled) = 'integer' AND live.is_enabled = 1
                    AND m.account_id IS t.account_id AND m.provider_message_id IS t.uidl AND m.folder_id IS NEW.folder_id
                    AND NEW.imap_mailbox_path IS NULL AND NEW.imap_uid_validity IS NULL)
            OR NOT EXISTS(SELECT 1 FROM pop3_uidl_targets t JOIN provider_content_publication_blobs b ON b.fetch_token = NEW.fetch_token AND b.ordinal = 0 AND b.kind = 'RawMime'
                WHERE t.message_id IS NEW.message_id AND t.account_id IS NEW.account_id AND t.uidl IS NEW.provider_message_id
                    AND (t.first_publication_token IS NULL OR (t.first_raw_sha256 IS b.sha256 AND t.first_raw_length IS b.plaintext_length))))
        BEGIN
            SELECT RAISE(ABORT, 'POP commit requires its unchanged source and first raw identity.');
        END;
        CREATE TRIGGER pop3_publication_latch_first_raw AFTER UPDATE OF state ON provider_content_publications
        WHEN OLD.state = 'Planned' AND NEW.state = 'Committed' AND NEW.route = 'Pop3'
        BEGIN
            UPDATE pop3_uidl_targets SET first_publication_token = NEW.fetch_token,
                first_raw_sha256 = (SELECT sha256 FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND ordinal = 0),
                first_raw_length = (SELECT plaintext_length FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND ordinal = 0)
            WHERE message_id = NEW.message_id AND account_id = NEW.account_id AND uidl IS NEW.provider_message_id AND first_publication_token IS NULL;
            SELECT CASE WHEN NOT EXISTS(SELECT 1 FROM pop3_uidl_targets t JOIN provider_content_publication_blobs b ON b.fetch_token = NEW.fetch_token AND b.ordinal = 0 AND b.kind = 'RawMime'
                WHERE t.message_id = NEW.message_id AND t.account_id = NEW.account_id AND t.uidl IS NEW.provider_message_id AND t.first_publication_token IS NOT NULL
                    AND t.first_raw_sha256 IS b.sha256 AND t.first_raw_length IS b.plaintext_length)
                THEN RAISE(ABORT, 'POP first raw identity could not be retained.') END;
        END;
        """;
}
