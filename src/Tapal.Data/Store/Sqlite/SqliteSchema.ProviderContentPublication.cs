namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ProviderContentPublicationMigrationId = "0036_provider_content_publication_journal";

    // Immutable plans and before-images complement the future command. These
    // constraints do not enforce its 64MiB encoded archive budget or prove file
    // ownership, MIME fidelity, source freshness, or power-loss durability.
    public const string ProviderContentPublicationMigrationSql = """
        ALTER TABLE messages ADD COLUMN content_projection_status INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(content_projection_status) = 'integer' AND content_projection_status IN (0, 1, 2));
        ALTER TABLE messages ADD COLUMN content_diagnostic_codes_json TEXT NOT NULL DEFAULT '[]'
            CHECK(typeof(content_diagnostic_codes_json) = 'text' AND length(content_diagnostic_codes_json) <= 256
                AND json_valid(content_diagnostic_codes_json) AND json_type(content_diagnostic_codes_json) = 'array');
        ALTER TABLE messages ADD COLUMN content_publication_token TEXT NULL
            CHECK(content_publication_token IS NULL OR (typeof(content_publication_token) = 'text'
                AND length(content_publication_token) = 32 AND content_publication_token NOT GLOB '*[^0-9a-f]*'))
            CHECK(content_projection_status = 0 OR content_publication_token IS NOT NULL)
            CHECK((content_projection_status IN (0, 1) AND content_diagnostic_codes_json = '[]')
                OR (content_projection_status = 2 AND json_array_length(content_diagnostic_codes_json) BETWEEN 1 AND 11));

        CREATE TABLE provider_content_publications (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*') PRIMARY KEY,
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            route TEXT NOT NULL CHECK(route IN ('Gmail', 'Graph', 'Imap')),
            provider_message_id TEXT NOT NULL CHECK(typeof(provider_message_id) = 'text'),
            imap_mailbox_path TEXT NULL CHECK(imap_mailbox_path IS NULL OR typeof(imap_mailbox_path) = 'text'),
            imap_uid_validity INTEGER NULL CHECK(imap_uid_validity IS NULL OR (typeof(imap_uid_validity) = 'integer' AND imap_uid_validity >= 1 AND imap_uid_validity <= 4294967295)),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc) = 'text'),
            payload_version INTEGER NOT NULL CHECK(typeof(payload_version) = 'integer' AND payload_version >= 1 AND payload_version <= 1),
            payload_sha256 TEXT NOT NULL CHECK(typeof(payload_sha256) = 'text' AND length(payload_sha256) = 64 AND payload_sha256 NOT GLOB '*[^0-9a-f]*'),
            projection_status INTEGER NOT NULL CHECK(typeof(projection_status) = 'integer' AND projection_status >= 1 AND projection_status <= 2),
            diagnostic_codes_json TEXT NOT NULL CHECK(typeof(diagnostic_codes_json) = 'text' AND length(diagnostic_codes_json) <= 256 AND json_valid(diagnostic_codes_json) AND json_type(diagnostic_codes_json) = 'array'),
            planned_blob_count INTEGER NOT NULL CHECK(typeof(planned_blob_count) = 'integer' AND planned_blob_count >= 1 AND planned_blob_count <= 4097),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = 'integer' AND attachment_count >= 0 AND attachment_count <= 4096),
            state TEXT NOT NULL CHECK(state IN ('Planned', 'Committed', 'Held')),
            completed_at_utc TEXT NULL CHECK(completed_at_utc IS NULL OR typeof(completed_at_utc) = 'text'),
            hold_code TEXT NULL CHECK(hold_code IS NULL OR typeof(hold_code) = 'text'),
            CHECK(planned_blob_count = attachment_count + 1),
            CHECK((projection_status = 1 AND diagnostic_codes_json = '[]') OR (projection_status = 2 AND attachment_count = 0 AND json_array_length(diagnostic_codes_json) BETWEEN 1 AND 11)),
            CHECK((route = 'Imap' AND imap_mailbox_path IS NOT NULL AND imap_uid_validity IS NOT NULL) OR (route IN ('Gmail', 'Graph') AND imap_mailbox_path IS NULL AND imap_uid_validity IS NULL)),
            CHECK((state = 'Planned' AND completed_at_utc IS NULL AND hold_code IS NULL) OR (state = 'Committed' AND completed_at_utc IS NOT NULL AND hold_code IS NULL) OR (state = 'Held' AND completed_at_utc IS NOT NULL AND hold_code IS NOT NULL AND hold_code IN ('TicketStale','Cancelled','ScopeMismatch','TargetMissing','LocationUncertain','PendingLocalOperation','PlanMismatch','PublicationUnavailable','ArchiveInvalid','ArchiveLimit','InvalidContent','ResourceLimit')))
        );

        CREATE INDEX ix_provider_content_publications_message ON provider_content_publications(message_id, account_id, state, fetch_token);

        CREATE TRIGGER provider_content_publication_admission
        BEFORE INSERT ON provider_content_publications
        WHEN NEW.state IS NOT 'Planned' OR NOT EXISTS(
            SELECT 1 FROM provider_content_fetch_tickets t WHERE t.token = NEW.fetch_token
                AND t.is_current = 1 AND t.is_cancelled = 0
                AND t.account_id IS NEW.account_id AND t.message_id IS NEW.message_id
                AND t.folder_id IS NEW.folder_id AND t.route IS NEW.route
                AND t.provider_message_id IS NEW.provider_message_id
                AND t.imap_mailbox_path IS NEW.imap_mailbox_path
                AND t.imap_uid_validity IS NEW.imap_uid_validity)
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication requires its current exact fetch ticket.');
        END;

        CREATE TRIGGER provider_content_publication_diagnostics
        BEFORE INSERT ON provider_content_publications
        WHEN EXISTS(SELECT 1 FROM json_each(NEW.diagnostic_codes_json) WHERE type IS NOT 'integer' OR value NOT BETWEEN 1 AND 11)
            OR (SELECT COUNT(*) FROM json_each(NEW.diagnostic_codes_json)) !=
               (SELECT COUNT(DISTINCT value) FROM json_each(NEW.diagnostic_codes_json))
            OR NEW.diagnostic_codes_json IS NOT (
                SELECT '[' || COALESCE(group_concat(value, ','), '') || ']'
                FROM (SELECT value FROM json_each(NEW.diagnostic_codes_json) ORDER BY value))
        BEGIN
            SELECT RAISE(ABORT, 'Provider projection diagnostics must be canonical sorted distinct known codes.');
        END;

        CREATE TRIGGER provider_content_publication_no_replace
        BEFORE INSERT ON provider_content_publications
        WHEN EXISTS(SELECT 1 FROM provider_content_publications WHERE fetch_token = NEW.fetch_token)
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication outcome cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_publication_no_delete
        BEFORE DELETE ON provider_content_publications
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication outcomes are retained.');
        END;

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
            NEW.attachment_count IS NOT OLD.attachment_count OR OLD.state IS NOT 'Planned' OR NEW.state NOT IN ('Committed', 'Held')
        BEGIN
            SELECT RAISE(ABORT, 'A provider publication can only finish once without rebinding.');
        END;

        CREATE TABLE provider_content_publication_blobs (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*'),
            ordinal INTEGER NOT NULL CHECK(typeof(ordinal) = 'integer' AND ordinal >= 0 AND ordinal <= 4096),
            kind TEXT NOT NULL CHECK(kind IN ('RawMime','Attachment')),
            storage_key TEXT NOT NULL CHECK(typeof(storage_key) = 'text') UNIQUE,
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length) = 'integer' AND plaintext_length >= 0 AND plaintext_length <= 67108864),
            sha256 TEXT NOT NULL CHECK(typeof(sha256) = 'text' AND length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9a-f]*'),
            attachment_id TEXT NULL CHECK(attachment_id IS NULL OR typeof(attachment_id) = 'text') UNIQUE,
            file_name TEXT NULL CHECK(file_name IS NULL OR typeof(file_name) = 'text'),
            content_type TEXT NULL CHECK(content_type IS NULL OR typeof(content_type) = 'text'),
            mime_metadata_known INTEGER NULL CHECK(mime_metadata_known IS NULL OR (typeof(mime_metadata_known) = 'integer' AND mime_metadata_known >= 1 AND mime_metadata_known <= 1)),
            content_id TEXT NULL CHECK(content_id IS NULL OR typeof(content_id) = 'text'),
            disposition TEXT NULL CHECK(disposition IS NULL OR typeof(disposition) = 'text'),
            PRIMARY KEY(fetch_token, ordinal),
            CHECK((kind = 'RawMime' AND ordinal = 0 AND attachment_id IS NULL AND file_name IS NULL AND content_type IS NULL AND mime_metadata_known IS NULL AND content_id IS NULL AND disposition IS NULL) OR (kind = 'Attachment' AND ordinal > 0 AND attachment_id IS NOT NULL AND file_name IS NOT NULL AND content_type IS NOT NULL AND mime_metadata_known IS NOT NULL))
        );

        CREATE TRIGGER provider_content_publication_blobs_no_replace
        BEFORE INSERT ON provider_content_publication_blobs
        WHEN EXISTS(SELECT 1 FROM provider_content_publication_blobs WHERE fetch_token IS NEW.fetch_token AND ordinal IS NEW.ordinal) OR EXISTS(SELECT 1 FROM provider_content_publication_blobs WHERE storage_key = NEW.storage_key OR (NEW.attachment_id IS NOT NULL AND attachment_id = NEW.attachment_id))
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_publication_blobs_no_update
        BEFORE UPDATE ON provider_content_publication_blobs
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is immutable.');
        END;

        CREATE TRIGGER provider_content_publication_blobs_no_delete
        BEFORE DELETE ON provider_content_publication_blobs
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is retained.');
        END;

        CREATE TRIGGER provider_content_blob_plan_admission
        BEFORE INSERT ON provider_content_publication_blobs
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned'
            AND NEW.ordinal < p.planned_blob_count AND (NEW.kind = 'RawMime' OR (p.projection_status = 1 AND NEW.ordinal <= p.attachment_count)))
            OR (NEW.kind = 'Attachment' AND NEW.plaintext_length +
                (SELECT COALESCE(SUM(plaintext_length), 0) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'Attachment') > 268435456)
        BEGIN
            SELECT RAISE(ABORT, 'A provider blob plan does not match its planned publication.');
        END;

        CREATE TABLE provider_content_previous_messages (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*') PRIMARY KEY,
            snapshot_version INTEGER NOT NULL CHECK(typeof(snapshot_version) = 'integer' AND snapshot_version >= 1 AND snapshot_version <= 1),
            captured_at_utc TEXT NOT NULL CHECK(typeof(captured_at_utc) = 'text'),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = 'integer' AND attachment_count >= 0 AND attachment_count <= 4096),
            part_count INTEGER NOT NULL CHECK(typeof(part_count) = 'integer' AND part_count >= 0 AND part_count <= 4097),
            label_count INTEGER NOT NULL CHECK(typeof(label_count) = 'integer' AND label_count >= 0 AND label_count <= 4096),
            id TEXT NOT NULL CHECK(typeof(id) = 'text'),
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text'),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text'),
            thread_id TEXT NULL CHECK(thread_id IS NULL OR typeof(thread_id) = 'text'),
            from_address TEXT NOT NULL CHECK(typeof(from_address) = 'text'),
            to_json TEXT NOT NULL CHECK(typeof(to_json) = 'text'),
            cc_json TEXT NOT NULL CHECK(typeof(cc_json) = 'text'),
            subject TEXT NOT NULL CHECK(typeof(subject) = 'text'),
            body_preview TEXT NOT NULL CHECK(typeof(body_preview) = 'text'),
            date_utc TEXT NOT NULL CHECK(typeof(date_utc) = 'text'),
            has_known_date INTEGER NOT NULL CHECK(typeof(has_known_date) = 'integer' AND has_known_date >= 0 AND has_known_date <= 1),
            is_read INTEGER NOT NULL CHECK(typeof(is_read) = 'integer' AND is_read >= 0 AND is_read <= 1),
            is_flagged INTEGER NOT NULL CHECK(typeof(is_flagged) = 'integer' AND is_flagged >= 0 AND is_flagged <= 1),
            has_attachments INTEGER NOT NULL CHECK(typeof(has_attachments) = 'integer' AND has_attachments >= 0 AND has_attachments <= 1),
            raw_mime_storage_key TEXT NULL CHECK(raw_mime_storage_key IS NULL OR typeof(raw_mime_storage_key) = 'text'),
            plain_text_body TEXT NULL CHECK(plain_text_body IS NULL OR typeof(plain_text_body) = 'text'),
            html_body TEXT NULL CHECK(html_body IS NULL OR typeof(html_body) = 'text'),
            is_body_truncated INTEGER NOT NULL CHECK(typeof(is_body_truncated) = 'integer' AND is_body_truncated >= 0 AND is_body_truncated <= 1),
            provider_message_id TEXT NULL CHECK(provider_message_id IS NULL OR typeof(provider_message_id) = 'text'),
            bcc_json TEXT NOT NULL CHECK(typeof(bcc_json) = 'text'),
            content_projection_status INTEGER NOT NULL CHECK(typeof(content_projection_status) = 'integer' AND content_projection_status >= 0 AND content_projection_status <= 2),
            content_diagnostic_codes_json TEXT NOT NULL CHECK(typeof(content_diagnostic_codes_json) = 'text'),
            content_publication_token TEXT NULL CHECK(content_publication_token IS NULL OR typeof(content_publication_token) = 'text'),
            had_import_creation INTEGER NOT NULL CHECK(typeof(had_import_creation) = 'integer' AND had_import_creation >= 0 AND had_import_creation <= 1),
            creation_token TEXT NULL CHECK(creation_token IS NULL OR typeof(creation_token) = 'text'),
            creation_account_id TEXT NULL CHECK(creation_account_id IS NULL OR typeof(creation_account_id) = 'text'),
            creation_folder_id TEXT NULL CHECK(creation_folder_id IS NULL OR typeof(creation_folder_id) = 'text'),
            creation_content_fingerprint TEXT NULL CHECK(creation_content_fingerprint IS NULL OR typeof(creation_content_fingerprint) = 'text'),
            creation_raw_storage_key TEXT NULL CHECK(creation_raw_storage_key IS NULL OR typeof(creation_raw_storage_key) = 'text'),
            creation_is_pristine INTEGER NULL CHECK(creation_is_pristine IS NULL OR (typeof(creation_is_pristine) = 'integer' AND creation_is_pristine >= 0 AND creation_is_pristine <= 1)),
            CHECK((had_import_creation = 0 AND creation_token IS NULL AND creation_account_id IS NULL AND creation_folder_id IS NULL AND creation_content_fingerprint IS NULL AND creation_raw_storage_key IS NULL AND creation_is_pristine IS NULL) OR (had_import_creation = 1 AND creation_token IS NOT NULL AND creation_account_id IS NOT NULL AND creation_folder_id IS NOT NULL AND creation_content_fingerprint IS NOT NULL AND creation_raw_storage_key IS NOT NULL AND creation_is_pristine IS NOT NULL))
        );

        CREATE TRIGGER provider_content_previous_messages_no_replace
        BEFORE INSERT ON provider_content_previous_messages
        WHEN EXISTS(SELECT 1 FROM provider_content_previous_messages WHERE fetch_token IS NEW.fetch_token)
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_previous_messages_no_update
        BEFORE UPDATE ON provider_content_previous_messages
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is immutable.');
        END;

        CREATE TRIGGER provider_content_previous_messages_no_delete
        BEFORE DELETE ON provider_content_previous_messages
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is retained.');
        END;

        CREATE TRIGGER provider_content_previous_message_admission
        BEFORE INSERT ON provider_content_previous_messages
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id AND p.folder_id IS NEW.folder_id)
        BEGIN
            SELECT RAISE(ABORT, 'The prior aggregate must match its planned provider target.');
        END;

        CREATE TABLE provider_content_previous_attachments (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*'),
            id TEXT NOT NULL CHECK(typeof(id) = 'text'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            file_name TEXT NOT NULL CHECK(typeof(file_name) = 'text'),
            content_type TEXT NOT NULL CHECK(typeof(content_type) = 'text'),
            size_bytes INTEGER NOT NULL CHECK(typeof(size_bytes) = 'integer' AND size_bytes >= 0),
            content_hash TEXT NOT NULL CHECK(typeof(content_hash) = 'text'),
            storage_key TEXT NOT NULL CHECK(typeof(storage_key) = 'text'),
            mime_metadata_known INTEGER NOT NULL CHECK(typeof(mime_metadata_known) = 'integer' AND mime_metadata_known >= 0 AND mime_metadata_known <= 1),
            content_id TEXT NULL CHECK(content_id IS NULL OR typeof(content_id) = 'text'),
            disposition TEXT NULL CHECK(disposition IS NULL OR typeof(disposition) = 'text'),
            PRIMARY KEY(fetch_token,id)
        );

        CREATE TRIGGER provider_content_previous_attachments_no_replace
        BEFORE INSERT ON provider_content_previous_attachments
        WHEN EXISTS(SELECT 1 FROM provider_content_previous_attachments WHERE fetch_token IS NEW.fetch_token AND id IS NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_previous_attachments_no_update
        BEFORE UPDATE ON provider_content_previous_attachments
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is immutable.');
        END;

        CREATE TRIGGER provider_content_previous_attachments_no_delete
        BEFORE DELETE ON provider_content_previous_attachments
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is retained.');
        END;

        CREATE TABLE provider_content_previous_parts (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*'),
            id INTEGER NOT NULL CHECK(typeof(id) = 'integer'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            content_type TEXT NOT NULL CHECK(typeof(content_type) = 'text'),
            file_name TEXT NULL CHECK(file_name IS NULL OR typeof(file_name) = 'text'),
            size_bytes INTEGER NOT NULL CHECK(typeof(size_bytes) = 'integer' AND size_bytes >= 0),
            storage_key TEXT NOT NULL CHECK(typeof(storage_key) = 'text'),
            PRIMARY KEY(fetch_token,id)
        );

        CREATE TRIGGER provider_content_previous_parts_no_replace
        BEFORE INSERT ON provider_content_previous_parts
        WHEN EXISTS(SELECT 1 FROM provider_content_previous_parts WHERE fetch_token IS NEW.fetch_token AND id IS NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_previous_parts_no_update
        BEFORE UPDATE ON provider_content_previous_parts
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is immutable.');
        END;

        CREATE TRIGGER provider_content_previous_parts_no_delete
        BEFORE DELETE ON provider_content_previous_parts
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is retained.');
        END;

        CREATE TABLE provider_content_previous_labels (
            fetch_token TEXT NOT NULL CHECK(typeof(fetch_token) = 'text' AND length(fetch_token) = 32 AND fetch_token NOT GLOB '*[^0-9a-f]*'),
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text'),
            label_id TEXT NOT NULL CHECK(typeof(label_id) = 'text'),
            label_account_id TEXT NOT NULL CHECK(typeof(label_account_id) = 'text'),
            label_name TEXT NOT NULL CHECK(typeof(label_name) = 'text'),
            label_color TEXT NULL CHECK(label_color IS NULL OR typeof(label_color) = 'text'),
            label_provider_path TEXT NULL CHECK(label_provider_path IS NULL OR typeof(label_provider_path) = 'text'),
            PRIMARY KEY(fetch_token,message_id,label_id)
        );

        CREATE TRIGGER provider_content_previous_labels_no_replace
        BEFORE INSERT ON provider_content_previous_labels
        WHEN EXISTS(SELECT 1 FROM provider_content_previous_labels WHERE fetch_token IS NEW.fetch_token AND message_id IS NEW.message_id AND label_id IS NEW.label_id)
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence cannot be replaced.');
        END;

        CREATE TRIGGER provider_content_previous_labels_no_update
        BEFORE UPDATE ON provider_content_previous_labels
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is immutable.');
        END;

        CREATE TRIGGER provider_content_previous_labels_no_delete
        BEFORE DELETE ON provider_content_previous_labels
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication evidence is retained.');
        END;

        CREATE TRIGGER provider_content_previous_attachments_admission
        BEFORE INSERT ON provider_content_previous_attachments
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id
              AND (SELECT COUNT(*) FROM provider_content_previous_attachments WHERE fetch_token = NEW.fetch_token) < h.attachment_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_previous_parts_admission
        BEFORE INSERT ON provider_content_previous_parts
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id
              AND (SELECT COUNT(*) FROM provider_content_previous_parts WHERE fetch_token = NEW.fetch_token) < h.part_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_previous_labels_admission
        BEFORE INSERT ON provider_content_previous_labels
        WHEN NOT EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_previous_messages h ON h.fetch_token = p.fetch_token
            WHERE p.fetch_token = NEW.fetch_token AND p.state = 'Planned' AND h.id IS NEW.message_id AND p.account_id IS NEW.label_account_id
              AND (SELECT COUNT(*) FROM provider_content_previous_labels WHERE fetch_token = NEW.fetch_token) < h.label_count)
        BEGIN
            SELECT RAISE(ABORT, 'Prior aggregate children require their exact bounded header.');
        END;

        CREATE TRIGGER provider_content_publication_terminal_plan_complete
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.state IN ('Committed', 'Held') AND (
            (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token) != NEW.planned_blob_count
            OR (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'RawMime' AND ordinal = 0) != 1
            OR (SELECT COUNT(*) FROM provider_content_publication_blobs WHERE fetch_token = NEW.fetch_token AND kind = 'Attachment') != NEW.attachment_count)
        BEGIN
            SELECT RAISE(ABORT, 'A terminal provider publication requires its complete immutable blob plan.');
        END;

        CREATE TRIGGER provider_content_publication_commit_complete
        BEFORE UPDATE ON provider_content_publications
        WHEN NEW.state = 'Committed' AND (
            NOT EXISTS(SELECT 1 FROM provider_content_previous_messages h WHERE h.fetch_token = NEW.fetch_token
                AND h.id IS NEW.message_id AND h.account_id IS NEW.account_id AND h.folder_id IS NEW.folder_id
                AND h.attachment_count = (SELECT COUNT(*) FROM provider_content_previous_attachments WHERE fetch_token = NEW.fetch_token)
                AND h.part_count = (SELECT COUNT(*) FROM provider_content_previous_parts WHERE fetch_token = NEW.fetch_token)
                AND h.label_count = (SELECT COUNT(*) FROM provider_content_previous_labels WHERE fetch_token = NEW.fetch_token))
            OR NOT EXISTS(SELECT 1 FROM messages m JOIN provider_content_publication_blobs b ON b.fetch_token = NEW.fetch_token AND b.ordinal = 0
                WHERE m.id IS NEW.message_id AND m.account_id IS NEW.account_id AND m.folder_id IS NEW.folder_id
                  AND m.raw_mime_storage_key IS b.storage_key AND m.content_publication_token IS NEW.fetch_token
                  AND m.content_projection_status IS NEW.projection_status
                  AND m.content_diagnostic_codes_json IS NEW.diagnostic_codes_json))
        BEGIN
            SELECT RAISE(ABORT, 'Provider publication acknowledgement requires a complete archive and live selection.');
        END;

        CREATE TRIGGER provider_content_message_initial_projection
        BEFORE INSERT ON messages
        WHEN NEW.content_projection_status IS NOT 0 OR NEW.content_diagnostic_codes_json IS NOT '[]' OR NEW.content_publication_token IS NOT NULL
        BEGIN
            SELECT RAISE(ABORT, 'New message rows start without a provider projection observation.');
        END;

        CREATE TRIGGER provider_content_message_projection_assignment
        BEFORE UPDATE OF content_projection_status, content_diagnostic_codes_json, content_publication_token ON messages
        WHEN NOT (
            (NEW.content_projection_status = 0 AND NEW.content_diagnostic_codes_json = '[]'
                AND (NEW.content_publication_token IS OLD.content_publication_token
                    OR (OLD.content_publication_token IS NULL AND EXISTS(SELECT 1 FROM provider_content_publications p
                        WHERE p.fetch_token IS NEW.content_publication_token AND p.state = 'Committed'
                          AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id))))
            OR EXISTS(SELECT 1 FROM provider_content_publications p JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
                WHERE p.fetch_token IS NEW.content_publication_token AND p.state = 'Planned'
                  AND p.message_id IS NEW.id AND p.account_id IS NEW.account_id AND p.folder_id IS NEW.folder_id
                  AND b.storage_key IS NEW.raw_mime_storage_key
                  AND p.projection_status IS NEW.content_projection_status
                  AND p.diagnostic_codes_json IS NEW.content_diagnostic_codes_json))
        BEGIN
            SELECT RAISE(ABORT, 'Provider projection assignment requires its planned exact publication.');
        END;

        CREATE TRIGGER provider_content_message_historical_lineage
        AFTER INSERT ON messages
        BEGIN
            UPDATE messages SET content_publication_token = (
                SELECT fetch_token FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id
                    AND state = 'Committed' ORDER BY fetch_token LIMIT 1)
            WHERE id = NEW.id AND content_projection_status = 0 AND content_publication_token IS NULL
                AND EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id AND state = 'Committed');
        END;

        CREATE TRIGGER provider_content_message_invalidation
        AFTER UPDATE OF id, account_id, from_address, to_json, cc_json, subject, body_preview, has_attachments, raw_mime_storage_key, plain_text_body, html_body, is_body_truncated, bcc_json ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id OR NEW.from_address IS NOT OLD.from_address OR NEW.to_json IS NOT OLD.to_json OR NEW.cc_json IS NOT OLD.cc_json OR NEW.subject IS NOT OLD.subject OR NEW.body_preview IS NOT OLD.body_preview OR NEW.has_attachments IS NOT OLD.has_attachments OR NEW.raw_mime_storage_key IS NOT OLD.raw_mime_storage_key OR NEW.plain_text_body IS NOT OLD.plain_text_body OR NEW.html_body IS NOT OLD.html_body OR NEW.is_body_truncated IS NOT OLD.is_body_truncated OR NEW.bcc_json IS NOT OLD.bcc_json
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = NEW.id;
        END;

        CREATE TRIGGER provider_content_message_historical_lineage_update
        AFTER UPDATE OF id, account_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
        BEGIN
            UPDATE messages SET content_publication_token = (
                SELECT fetch_token FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id
                    AND state = 'Committed' ORDER BY fetch_token LIMIT 1)
            WHERE id = NEW.id AND content_projection_status = 0 AND content_publication_token IS NULL
                AND EXISTS(SELECT 1 FROM provider_content_publications WHERE message_id = NEW.id AND account_id = NEW.account_id AND state = 'Committed');
        END;

        CREATE TRIGGER provider_content_attachments_insert
        AFTER INSERT ON attachments
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = NEW.message_id;
        END;

        CREATE TRIGGER provider_content_attachments_update
        AFTER UPDATE ON attachments
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = OLD.message_id OR id = NEW.message_id;
        END;

        CREATE TRIGGER provider_content_attachments_delete
        AFTER DELETE ON attachments
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = OLD.message_id;
        END;

        CREATE TRIGGER provider_content_attachments_replacement_insert
        BEFORE INSERT ON attachments
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id IN (SELECT message_id FROM attachments WHERE id = NEW.id);
        END;

        CREATE TRIGGER provider_content_attachments_replacement_update
        BEFORE UPDATE ON attachments
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id IN (SELECT message_id FROM attachments WHERE id = NEW.id);
        END;

        CREATE TRIGGER provider_content_mime_parts_insert
        AFTER INSERT ON mime_parts
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = NEW.message_id;
        END;

        CREATE TRIGGER provider_content_mime_parts_update
        AFTER UPDATE ON mime_parts
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = OLD.message_id OR id = NEW.message_id;
        END;

        CREATE TRIGGER provider_content_mime_parts_delete
        AFTER DELETE ON mime_parts
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id = OLD.message_id;
        END;

        CREATE TRIGGER provider_content_mime_parts_replacement_insert
        BEFORE INSERT ON mime_parts
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id IN (SELECT message_id FROM mime_parts WHERE id = NEW.id);
        END;

        CREATE TRIGGER provider_content_mime_parts_replacement_update
        BEFORE UPDATE ON mime_parts
        BEGIN
            UPDATE messages SET content_projection_status = 0, content_diagnostic_codes_json = '[]' WHERE id IN (SELECT message_id FROM mime_parts WHERE id = NEW.id);
        END;
        """;
}
