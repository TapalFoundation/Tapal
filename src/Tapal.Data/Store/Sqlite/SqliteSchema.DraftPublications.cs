namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string DraftPublicationsMigrationId = "0043_draft_publications";

    // This prerequisite is not selected by the legacy saver. The future command
    // must commit a complete plan before publication, check the sticky witness
    // before its own aggregate writes, and observe uncertain commit by original ID.
    // Existing rowid tables are covered through declared App conflict identities;
    // arbitrary hidden-rowid tampering is outside this maintained-schema contract.
    public const string DraftPublicationsMigrationSql = """
        -- Retained local draft publication evidence. No foreign keys, cascade, filesystem ownership or deletion authority.

        CREATE TABLE draft_publications (
            operation_id TEXT NOT NULL CHECK(typeof(operation_id) = 'text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id, char(0)) = 0 AND length(CAST(operation_id AS BLOB)) <= 16384) PRIMARY KEY,
            publication_token TEXT NOT NULL CHECK(typeof(publication_token) = 'text' AND length(publication_token) = 32 AND instr(publication_token, char(0)) = 0 AND publication_token NOT GLOB '*[^0-9a-f]*') UNIQUE,
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id, char(0)) = 0 AND length(CAST(message_id AS BLOB)) <= 16384) UNIQUE,
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id, char(0)) = 0 AND length(CAST(account_id AS BLOB)) <= 16384),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text' AND length(folder_id) BETWEEN 1 AND 4096 AND instr(folder_id, char(0)) = 0 AND length(CAST(folder_id AS BLOB)) <= 16384),
            request_version INTEGER NOT NULL CHECK(typeof(request_version) = 'integer' AND request_version = 1),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256) = 'text' AND length(request_sha256) = 64 AND instr(request_sha256, char(0)) = 0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            serialized_payload_bytes INTEGER NOT NULL CHECK(typeof(serialized_payload_bytes) = 'integer' AND serialized_payload_bytes BETWEEN 1 AND 67108864),
            account_provider_kind TEXT NOT NULL CHECK(typeof(account_provider_kind) = 'text' AND length(account_provider_kind) BETWEEN 1 AND 4096 AND instr(account_provider_kind, char(0)) = 0 AND length(CAST(account_provider_kind AS BLOB)) <= 16384),
            account_primary_address TEXT NOT NULL CHECK(typeof(account_primary_address) = 'text' AND length(CAST(account_primary_address AS BLOB)) BETWEEN 0 AND 16384),
            account_is_enabled INTEGER NOT NULL CHECK(typeof(account_is_enabled) = 'integer' AND account_is_enabled IN (0, 1)),
            drafts_provider_path TEXT NOT NULL CHECK(typeof(drafts_provider_path) = 'text' AND length(CAST(drafts_provider_path AS BLOB)) BETWEEN 1 AND 16384),
            created_at TEXT NOT NULL CHECK(typeof(created_at) = 'text' AND length(created_at) BETWEEN 1 AND 64 AND instr(created_at, char(0)) = 0 AND length(CAST(created_at AS BLOB)) <= 256),
            available_at TEXT NULL CHECK(available_at IS NULL OR (typeof(available_at) = 'text' AND length(available_at) BETWEEN 1 AND 64 AND instr(available_at, char(0)) = 0 AND length(CAST(available_at AS BLOB)) <= 256)),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = 'integer' AND attachment_count BETWEEN 0 AND 256),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc) = 'text' AND length(prepared_at_utc) BETWEEN 1 AND 64 AND instr(prepared_at_utc, char(0)) = 0 AND length(CAST(prepared_at_utc AS BLOB)) <= 256),
            is_current INTEGER NOT NULL CHECK(typeof(is_current) = 'integer' AND is_current IN (0, 1)),
            state TEXT NOT NULL CHECK(typeof(state) = 'text' AND state IN ('Planned', 'Committed', 'Held')),
            terminal_at_utc TEXT NULL CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc) = 'text' AND length(terminal_at_utc) BETWEEN 1 AND 64 AND instr(terminal_at_utc, char(0)) = 0 AND length(CAST(terminal_at_utc AS BLOB)) <= 256)),
            hold_reason TEXT NULL CHECK(hold_reason IS NULL OR (typeof(hold_reason) = 'text' AND hold_reason IN ('AccountMissing', 'DestinationMissing', 'ScopeMismatch', 'IdentityOccupied', 'ScopeChanged', 'PlanMismatch', 'ResourceLimit', 'Cancelled', 'PublicationFailed'))),
            CHECK((state = 'Planned' AND terminal_at_utc IS NULL AND hold_reason IS NULL) OR (state = 'Committed' AND is_current = 0 AND terminal_at_utc IS NOT NULL AND hold_reason IS NULL) OR (state = 'Held' AND is_current = 0 AND terminal_at_utc IS NOT NULL AND hold_reason IS NOT NULL))
        ) WITHOUT ROWID;

        CREATE INDEX ix_draft_publications_account_operation ON draft_publications(account_id, operation_id);
        CREATE INDEX ix_draft_publications_current_account ON draft_publications(account_id, operation_id) WHERE state = 'Planned' AND is_current = 1;
        CREATE INDEX ix_draft_publications_current_folder ON draft_publications(folder_id, operation_id) WHERE state = 'Planned' AND is_current = 1;

        CREATE TABLE draft_publication_blobs (
            operation_id TEXT NOT NULL CHECK(typeof(operation_id) = 'text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id, char(0)) = 0 AND length(CAST(operation_id AS BLOB)) <= 16384),
            ordinal INTEGER NOT NULL CHECK(typeof(ordinal) = 'integer' AND ordinal BETWEEN 0 AND 255),
            storage_key TEXT NOT NULL CHECK(typeof(storage_key) = 'text' AND length(storage_key) BETWEEN 1 AND 4096 AND instr(storage_key, char(0)) = 0 AND length(CAST(storage_key AS BLOB)) <= 16384) UNIQUE,
            attachment_id TEXT NOT NULL CHECK(typeof(attachment_id) = 'text' AND length(attachment_id) BETWEEN 1 AND 4096 AND instr(attachment_id, char(0)) = 0 AND length(CAST(attachment_id AS BLOB)) <= 16384) UNIQUE,
            file_name TEXT NOT NULL CHECK(typeof(file_name) = 'text' AND length(CAST(file_name AS BLOB)) BETWEEN 0 AND 16384),
            content_type TEXT NOT NULL CHECK(typeof(content_type) = 'text' AND length(CAST(content_type AS BLOB)) BETWEEN 1 AND 16384),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length) = 'integer' AND plaintext_length BETWEEN 0 AND 26214400),
            sha256 TEXT NOT NULL CHECK(typeof(sha256) = 'text' AND length(sha256) = 64 AND instr(sha256, char(0)) = 0 AND sha256 NOT GLOB '*[^0-9a-f]*'),
            PRIMARY KEY(operation_id, ordinal)
        ) WITHOUT ROWID;

        CREATE TRIGGER draft_publications_no_replace BEFORE INSERT ON draft_publications
        WHEN EXISTS(SELECT 1 FROM draft_publications WHERE operation_id IS NEW.operation_id
            OR publication_token IS NEW.publication_token OR message_id IS NEW.message_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft publication identity is permanently reserved.');
        END;

        CREATE TRIGGER draft_publications_insert_admission BEFORE INSERT ON draft_publications
        WHEN NEW.state IS NOT 'Planned'
            OR NEW.is_current IS NOT 1
            OR NEW.terminal_at_utc IS NOT NULL
            OR NEW.hold_reason IS NOT NULL
            OR NOT EXISTS(SELECT 1 FROM accounts a JOIN folders f ON f.account_id = a.id WHERE a.id IS NEW.account_id AND f.id IS NEW.folder_id AND f.kind = 'Drafts' AND a.provider_kind IS NEW.account_provider_kind AND a.primary_address IS NEW.account_primary_address AND typeof(a.is_enabled) = 'integer' AND a.is_enabled IS NEW.account_is_enabled AND COALESCE(f.provider_path, f.name) IS NEW.drafts_provider_path)
            OR EXISTS(SELECT 1 FROM messages r WHERE (NEW.message_id IS r.id))
            OR EXISTS(SELECT 1 FROM operation_queue r WHERE (NEW.message_id IS r.message_id OR NEW.operation_id IS r.id))
            OR EXISTS(SELECT 1 FROM attachments r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM mime_parts r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM message_labels r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM cleaning_search_candidates r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_message_locations r WHERE (NEW.message_id IS r.message_id OR NEW.operation_id IS r.pending_operation_id))
            OR EXISTS(SELECT 1 FROM provider_message_aliases r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM local_import_owned_items r WHERE ((r.item_kind = 'Message' AND NEW.message_id IS r.local_id)))
            OR EXISTS(SELECT 1 FROM local_import_legacy_aliases r WHERE ((r.item_kind = 'Message' AND (NEW.message_id IS r.canonical_id OR NEW.message_id IS r.legacy_id))))
            OR EXISTS(SELECT 1 FROM local_import_message_creations r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM local_import_blob_publications r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_content_fetch_tickets r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_content_publications r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_content_publication_blobs r WHERE (EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS r.fetch_token AND p.message_id IS NEW.message_id)))
            OR EXISTS(SELECT 1 FROM provider_content_previous_messages r WHERE (NEW.message_id IS r.id))
            OR EXISTS(SELECT 1 FROM provider_content_previous_attachments r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_content_previous_parts r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM provider_content_previous_labels r WHERE (NEW.message_id IS r.message_id))
            OR EXISTS(SELECT 1 FROM pop3_uidl_targets r WHERE (NEW.message_id IS r.message_id))
        BEGIN
            SELECT RAISE(ABORT, 'Draft preparation requires an exact current scope and unused identities.');
        END;

        CREATE TRIGGER draft_publications_update_guard BEFORE UPDATE ON draft_publications
        WHEN NEW.operation_id IS NOT OLD.operation_id
            OR NEW.publication_token IS NOT OLD.publication_token
            OR NEW.message_id IS NOT OLD.message_id
            OR NEW.account_id IS NOT OLD.account_id
            OR NEW.folder_id IS NOT OLD.folder_id
            OR NEW.request_version IS NOT OLD.request_version
            OR NEW.request_sha256 IS NOT OLD.request_sha256
            OR NEW.serialized_payload_bytes IS NOT OLD.serialized_payload_bytes
            OR NEW.account_provider_kind IS NOT OLD.account_provider_kind
            OR NEW.account_primary_address IS NOT OLD.account_primary_address
            OR NEW.account_is_enabled IS NOT OLD.account_is_enabled
            OR NEW.drafts_provider_path IS NOT OLD.drafts_provider_path
            OR NEW.created_at IS NOT OLD.created_at
            OR NEW.available_at IS NOT OLD.available_at
            OR NEW.attachment_count IS NOT OLD.attachment_count
            OR NEW.prepared_at_utc IS NOT OLD.prepared_at_utc
            OR OLD.state IS NOT 'Planned'
            OR NEW.is_current > OLD.is_current
            OR NEW.state NOT IN ('Planned', 'Committed', 'Held')
            OR (NEW.state <> 'Planned' AND (SELECT COUNT(*) FROM draft_publication_blobs WHERE operation_id = OLD.operation_id) <> OLD.attachment_count)
        BEGIN
            SELECT RAISE(ABORT, 'Draft publication binding and terminal evidence are immutable.');
        END;

        CREATE TRIGGER draft_publications_no_delete BEFORE DELETE ON draft_publications
        BEGIN
            SELECT RAISE(ABORT, 'Draft publication history must be retained.');
        END;
        CREATE TRIGGER draft_publication_blobs_no_replace BEFORE INSERT ON draft_publication_blobs
        WHEN EXISTS(SELECT 1 FROM draft_publication_blobs WHERE (operation_id IS NEW.operation_id AND ordinal IS NEW.ordinal)
            OR storage_key IS NEW.storage_key OR attachment_id IS NEW.attachment_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft blob plans cannot replace retained identities.');
        END;

        CREATE TRIGGER draft_publication_blobs_insert_admission BEFORE INSERT ON draft_publication_blobs
        WHEN NOT EXISTS(SELECT 1 FROM draft_publications h WHERE h.operation_id IS NEW.operation_id AND h.state = 'Planned' AND h.is_current = 1 AND NEW.ordinal < h.attachment_count AND NEW.attachment_id IS ('draft-publication-' || h.publication_token || '-' || CAST(NEW.ordinal AS TEXT)) AND NEW.storage_key IS ('attachments/' || NEW.attachment_id || '/content.blob'))
            OR NEW.plaintext_length + (SELECT COALESCE(SUM(plaintext_length), 0) FROM draft_publication_blobs WHERE operation_id = NEW.operation_id) > 33554432
            OR EXISTS(SELECT 1 FROM messages r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.id OR (NEW.storage_key IS r.raw_mime_storage_key AND r.raw_mime_storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM attachments r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.attachment_id IS r.id AND r.id IS NOT NULL) OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM mime_parts r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM local_import_message_creations r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.raw_storage_key AND r.raw_storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM local_import_blob_publications r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL) OR (r.reference_kind = 'Attachment' AND (NEW.attachment_id IS r.reference_id AND r.reference_id IS NOT NULL))))
            OR EXISTS(SELECT 1 FROM generic_blob_retirement_observations r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL) OR (r.reference_kind = 'Attachment' AND (NEW.attachment_id IS r.reference_id AND r.reference_id IS NOT NULL))))
            OR EXISTS(SELECT 1 FROM provider_content_publication_blobs r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE ((NEW.attachment_id IS r.attachment_id AND r.attachment_id IS NOT NULL) OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS r.fetch_token AND p.message_id IS h.message_id)))
            OR EXISTS(SELECT 1 FROM provider_content_previous_messages r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.id OR (NEW.storage_key IS r.raw_mime_storage_key AND r.raw_mime_storage_key IS NOT NULL) OR (NEW.storage_key IS r.creation_raw_storage_key AND r.creation_raw_storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM provider_content_previous_attachments r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.attachment_id IS r.id AND r.id IS NOT NULL) OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL)))
            OR EXISTS(SELECT 1 FROM provider_content_previous_parts r JOIN draft_publications h ON h.operation_id = NEW.operation_id WHERE (h.message_id IS r.message_id OR (NEW.storage_key IS r.storage_key AND r.storage_key IS NOT NULL)))
        BEGIN
            SELECT RAISE(ABORT, 'Draft blob plan is incomplete, occupied or exceeds its admitted bounds.');
        END;

        CREATE TRIGGER draft_publication_blobs_no_update BEFORE UPDATE ON draft_publication_blobs
        BEGIN
            SELECT RAISE(ABORT, 'Draft blob plans are immutable.');
        END;
        CREATE TRIGGER draft_publication_blobs_no_delete BEFORE DELETE ON draft_publication_blobs
        BEGIN
            SELECT RAISE(ABORT, 'Draft blob plans must be retained.');
        END;

        CREATE TRIGGER draft_witness_accounts_insert AFTER INSERT ON accounts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND account_id IS NEW.id;
        END;

        CREATE TRIGGER draft_witness_accounts_delete BEFORE DELETE ON accounts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND account_id IS OLD.id;
        END;

        CREATE TRIGGER draft_witness_accounts_update BEFORE UPDATE ON accounts
        WHEN OLD.id IS NOT NEW.id OR OLD.provider_kind IS NOT NEW.provider_kind OR OLD.primary_address IS NOT NEW.primary_address OR OLD.is_enabled IS NOT NEW.is_enabled
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (account_id IS OLD.id OR account_id IS NEW.id);
        END;

        CREATE TRIGGER draft_witness_folders_insert AFTER INSERT ON folders
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND folder_id IS NEW.id;
        END;

        CREATE TRIGGER draft_witness_folders_delete BEFORE DELETE ON folders
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND folder_id IS OLD.id;
        END;

        CREATE TRIGGER draft_witness_folders_update BEFORE UPDATE ON folders
        WHEN OLD.id IS NOT NEW.id OR OLD.account_id IS NOT NEW.account_id OR OLD.kind IS NOT NEW.kind OR COALESCE(OLD.provider_path, OLD.name) IS NOT COALESCE(NEW.provider_path, NEW.name)
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (folder_id IS OLD.id OR folder_id IS NEW.id);
        END;

        -- messages: declared conflicts (id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_messages_insert AFTER INSERT ON messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_mime_storage_key AND NEW.raw_mime_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_messages_update AFTER UPDATE ON messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_mime_storage_key AND OLD.raw_mime_storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_mime_storage_key AND NEW.raw_mime_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_messages_delete BEFORE DELETE ON messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_mime_storage_key AND OLD.raw_mime_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_messages_insert_victim BEFORE INSERT ON messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM messages victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_mime_storage_key AND victim.raw_mime_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_messages_update_victim BEFORE UPDATE ON messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM messages victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_mime_storage_key AND victim.raw_mime_storage_key IS NOT NULL)));
        END;

        -- operation_queue: declared conflicts (id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_operation_queue_insert AFTER INSERT ON operation_queue
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR draft_publications.operation_id IS NEW.id);
        END;

        CREATE TRIGGER draft_witness_operation_queue_update AFTER UPDATE ON operation_queue
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR draft_publications.operation_id IS OLD.id) OR (draft_publications.message_id IS NEW.message_id OR draft_publications.operation_id IS NEW.id));
        END;

        CREATE TRIGGER draft_witness_operation_queue_delete BEFORE DELETE ON operation_queue
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR draft_publications.operation_id IS OLD.id);
        END;

        CREATE TRIGGER draft_witness_operation_queue_insert_victim BEFORE INSERT ON operation_queue
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM operation_queue victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR draft_publications.operation_id IS victim.id));
        END;

        CREATE TRIGGER draft_witness_operation_queue_update_victim BEFORE UPDATE ON operation_queue
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM operation_queue victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR draft_publications.operation_id IS victim.id));
        END;

        -- attachments: declared conflicts (id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_attachments_insert AFTER INSERT ON attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.id AND NEW.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_attachments_update AFTER UPDATE ON attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.id AND OLD.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.id AND NEW.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_attachments_delete BEFORE DELETE ON attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.id AND OLD.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_attachments_insert_victim BEFORE INSERT ON attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM attachments victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.id AND victim.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_attachments_update_victim BEFORE UPDATE ON attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM attachments victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.id AND victim.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        -- mime_parts: declared conflicts (id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_mime_parts_insert AFTER INSERT ON mime_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_mime_parts_update AFTER UPDATE ON mime_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_mime_parts_delete BEFORE DELETE ON mime_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_mime_parts_insert_victim BEFORE INSERT ON mime_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM mime_parts victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_mime_parts_update_victim BEFORE UPDATE ON mime_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM mime_parts victim WHERE ((victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        -- message_labels: declared conflicts (message_id,label_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_message_labels_insert AFTER INSERT ON message_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_message_labels_update AFTER UPDATE ON message_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_message_labels_delete BEFORE DELETE ON message_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_message_labels_insert_victim BEFORE INSERT ON message_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM message_labels victim WHERE ((victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_message_labels_update_victim BEFORE UPDATE ON message_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM message_labels victim WHERE ((victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- cleaning_search_candidates: declared conflicts (message_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_cleaning_search_candidates_insert AFTER INSERT ON cleaning_search_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_cleaning_search_candidates_update AFTER UPDATE ON cleaning_search_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_cleaning_search_candidates_delete BEFORE DELETE ON cleaning_search_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_cleaning_search_candidates_insert_victim BEFORE INSERT ON cleaning_search_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM cleaning_search_candidates victim WHERE ((victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_cleaning_search_candidates_update_victim BEFORE UPDATE ON cleaning_search_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM cleaning_search_candidates victim WHERE ((victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- provider_message_locations: declared conflicts (account_id,message_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_message_locations_insert AFTER INSERT ON provider_message_locations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR draft_publications.operation_id IS NEW.pending_operation_id);
        END;

        CREATE TRIGGER draft_witness_provider_message_locations_update AFTER UPDATE ON provider_message_locations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR draft_publications.operation_id IS OLD.pending_operation_id) OR (draft_publications.message_id IS NEW.message_id OR draft_publications.operation_id IS NEW.pending_operation_id));
        END;

        CREATE TRIGGER draft_witness_provider_message_locations_delete BEFORE DELETE ON provider_message_locations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR draft_publications.operation_id IS OLD.pending_operation_id);
        END;

        CREATE TRIGGER draft_witness_provider_message_locations_insert_victim BEFORE INSERT ON provider_message_locations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_message_locations victim WHERE ((victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id OR draft_publications.operation_id IS victim.pending_operation_id));
        END;

        CREATE TRIGGER draft_witness_provider_message_locations_update_victim BEFORE UPDATE ON provider_message_locations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_message_locations victim WHERE ((victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id)) AND (draft_publications.message_id IS victim.message_id OR draft_publications.operation_id IS victim.pending_operation_id));
        END;

        -- provider_message_aliases: declared conflicts (account_id,folder_provider_path,provider_message_id,uid_validity). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_message_aliases_insert AFTER INSERT ON provider_message_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_message_aliases_update AFTER UPDATE ON provider_message_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_message_aliases_delete BEFORE DELETE ON provider_message_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_message_aliases_insert_victim BEFORE INSERT ON provider_message_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_message_aliases victim WHERE ((victim.account_id IS NEW.account_id AND victim.folder_provider_path IS NEW.folder_provider_path AND victim.provider_message_id IS NEW.provider_message_id AND victim.uid_validity IS NEW.uid_validity)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_message_aliases_update_victim BEFORE UPDATE ON provider_message_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_message_aliases victim WHERE ((victim.account_id IS NEW.account_id AND victim.folder_provider_path IS NEW.folder_provider_path AND victim.provider_message_id IS NEW.provider_message_id AND victim.uid_validity IS NEW.uid_validity)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- local_import_owned_items: declared conflicts (run_fingerprint,item_kind,local_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_local_import_owned_items_insert AFTER INSERT ON local_import_owned_items
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((NEW.item_kind = 'Message' AND draft_publications.message_id IS NEW.local_id));
        END;

        CREATE TRIGGER draft_witness_local_import_owned_items_update AFTER UPDATE ON local_import_owned_items
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (((OLD.item_kind = 'Message' AND draft_publications.message_id IS OLD.local_id)) OR ((NEW.item_kind = 'Message' AND draft_publications.message_id IS NEW.local_id)));
        END;

        CREATE TRIGGER draft_witness_local_import_owned_items_delete BEFORE DELETE ON local_import_owned_items
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((OLD.item_kind = 'Message' AND draft_publications.message_id IS OLD.local_id));
        END;

        CREATE TRIGGER draft_witness_local_import_owned_items_insert_victim BEFORE INSERT ON local_import_owned_items
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_owned_items victim WHERE ((victim.run_fingerprint IS NEW.run_fingerprint AND victim.item_kind IS NEW.item_kind AND victim.local_id IS NEW.local_id)) AND ((victim.item_kind = 'Message' AND draft_publications.message_id IS victim.local_id)));
        END;

        CREATE TRIGGER draft_witness_local_import_owned_items_update_victim BEFORE UPDATE ON local_import_owned_items
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_owned_items victim WHERE ((victim.run_fingerprint IS NEW.run_fingerprint AND victim.item_kind IS NEW.item_kind AND victim.local_id IS NEW.local_id)) AND ((victim.item_kind = 'Message' AND draft_publications.message_id IS victim.local_id)));
        END;

        -- local_import_legacy_aliases: declared conflicts (item_kind,canonical_id); (item_kind,legacy_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_local_import_legacy_aliases_insert AFTER INSERT ON local_import_legacy_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((NEW.item_kind = 'Message' AND (draft_publications.message_id IS NEW.canonical_id OR draft_publications.message_id IS NEW.legacy_id)));
        END;

        CREATE TRIGGER draft_witness_local_import_legacy_aliases_update AFTER UPDATE ON local_import_legacy_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (((OLD.item_kind = 'Message' AND (draft_publications.message_id IS OLD.canonical_id OR draft_publications.message_id IS OLD.legacy_id))) OR ((NEW.item_kind = 'Message' AND (draft_publications.message_id IS NEW.canonical_id OR draft_publications.message_id IS NEW.legacy_id))));
        END;

        CREATE TRIGGER draft_witness_local_import_legacy_aliases_delete BEFORE DELETE ON local_import_legacy_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((OLD.item_kind = 'Message' AND (draft_publications.message_id IS OLD.canonical_id OR draft_publications.message_id IS OLD.legacy_id)));
        END;

        CREATE TRIGGER draft_witness_local_import_legacy_aliases_insert_victim BEFORE INSERT ON local_import_legacy_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_legacy_aliases victim WHERE ((victim.item_kind IS NEW.item_kind AND victim.canonical_id IS NEW.canonical_id) OR (victim.item_kind IS NEW.item_kind AND victim.legacy_id IS NEW.legacy_id)) AND ((victim.item_kind = 'Message' AND (draft_publications.message_id IS victim.canonical_id OR draft_publications.message_id IS victim.legacy_id))));
        END;

        CREATE TRIGGER draft_witness_local_import_legacy_aliases_update_victim BEFORE UPDATE ON local_import_legacy_aliases
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_legacy_aliases victim WHERE ((victim.item_kind IS NEW.item_kind AND victim.canonical_id IS NEW.canonical_id) OR (victim.item_kind IS NEW.item_kind AND victim.legacy_id IS NEW.legacy_id)) AND ((victim.item_kind = 'Message' AND (draft_publications.message_id IS victim.canonical_id OR draft_publications.message_id IS victim.legacy_id))));
        END;

        -- local_import_message_creations: declared conflicts (message_id); (creation_token). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_local_import_message_creations_insert AFTER INSERT ON local_import_message_creations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_storage_key AND NEW.raw_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_local_import_message_creations_update AFTER UPDATE ON local_import_message_creations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_storage_key AND OLD.raw_storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_storage_key AND NEW.raw_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_local_import_message_creations_delete BEFORE DELETE ON local_import_message_creations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_storage_key AND OLD.raw_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_local_import_message_creations_insert_victim BEFORE INSERT ON local_import_message_creations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_message_creations victim WHERE ((victim.message_id IS NEW.message_id) OR (victim.creation_token IS NEW.creation_token)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_storage_key AND victim.raw_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_local_import_message_creations_update_victim BEFORE UPDATE ON local_import_message_creations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_message_creations victim WHERE ((victim.message_id IS NEW.message_id) OR (victim.creation_token IS NEW.creation_token)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_storage_key AND victim.raw_storage_key IS NOT NULL)));
        END;

        -- local_import_blob_publications: declared conflicts (creation_token,ordinal); (storage_key). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_local_import_blob_publications_insert AFTER INSERT ON local_import_blob_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_publications_update AFTER UPDATE ON local_import_blob_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_publications_delete BEFORE DELETE ON local_import_blob_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_publications_insert_victim BEFORE INSERT ON local_import_blob_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_blob_publications victim WHERE ((victim.creation_token IS NEW.creation_token AND victim.ordinal IS NEW.ordinal) OR (victim.storage_key IS NEW.storage_key)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_publications_update_victim BEFORE UPDATE ON local_import_blob_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_blob_publications victim WHERE ((victim.creation_token IS NEW.creation_token AND victim.ordinal IS NEW.ordinal) OR (victim.storage_key IS NEW.storage_key)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        -- local_import_blob_cleanup_requests: declared conflicts (creation_token). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_local_import_blob_cleanup_requests_insert AFTER INSERT ON local_import_blob_cleanup_requests
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_local_import_blob_cleanup_requests_update AFTER UPDATE ON local_import_blob_cleanup_requests
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_cleanup_requests_delete BEFORE DELETE ON local_import_blob_cleanup_requests
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_local_import_blob_cleanup_requests_insert_victim BEFORE INSERT ON local_import_blob_cleanup_requests
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests victim WHERE ((victim.creation_token IS NEW.creation_token)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_local_import_blob_cleanup_requests_update_victim BEFORE UPDATE ON local_import_blob_cleanup_requests
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM local_import_blob_cleanup_requests victim WHERE ((victim.creation_token IS NEW.creation_token)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- deferred_blob_deletion_candidates: declared conflicts (operation_id,reference_kind,reference_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_deferred_blob_deletion_candidates_insert AFTER INSERT ON deferred_blob_deletion_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR (NEW.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.reference_id AND NEW.reference_id IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_deferred_blob_deletion_candidates_update AFTER UPDATE ON deferred_blob_deletion_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR (OLD.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.reference_id AND OLD.reference_id IS NOT NULL))) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR (NEW.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.reference_id AND NEW.reference_id IS NOT NULL))));
        END;

        CREATE TRIGGER draft_witness_deferred_blob_deletion_candidates_delete BEFORE DELETE ON deferred_blob_deletion_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR (OLD.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.reference_id AND OLD.reference_id IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_deferred_blob_deletion_candidates_insert_victim BEFORE INSERT ON deferred_blob_deletion_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates victim WHERE ((victim.operation_id IS NEW.operation_id AND victim.reference_kind IS NEW.reference_kind AND victim.reference_id IS NEW.reference_id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR (victim.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.reference_id AND victim.reference_id IS NOT NULL))));
        END;

        CREATE TRIGGER draft_witness_deferred_blob_deletion_candidates_update_victim BEFORE UPDATE ON deferred_blob_deletion_candidates
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM deferred_blob_deletion_candidates victim WHERE ((victim.operation_id IS NEW.operation_id AND victim.reference_kind IS NEW.reference_kind AND victim.reference_id IS NEW.reference_id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR (victim.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.reference_id AND victim.reference_id IS NOT NULL))));
        END;

        -- generic_blob_retirement_observations: declared conflicts (operation_id,reference_kind,reference_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_generic_blob_retirement_observations_insert AFTER INSERT ON generic_blob_retirement_observations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR (NEW.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.reference_id AND NEW.reference_id IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_generic_blob_retirement_observations_update AFTER UPDATE ON generic_blob_retirement_observations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR (OLD.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.reference_id AND OLD.reference_id IS NOT NULL))) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR (NEW.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.reference_id AND NEW.reference_id IS NOT NULL))));
        END;

        CREATE TRIGGER draft_witness_generic_blob_retirement_observations_delete BEFORE DELETE ON generic_blob_retirement_observations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR (OLD.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.reference_id AND OLD.reference_id IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_generic_blob_retirement_observations_insert_victim BEFORE INSERT ON generic_blob_retirement_observations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM generic_blob_retirement_observations victim WHERE ((victim.operation_id IS NEW.operation_id AND victim.reference_kind IS NEW.reference_kind AND victim.reference_id IS NEW.reference_id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR (victim.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.reference_id AND victim.reference_id IS NOT NULL))));
        END;

        CREATE TRIGGER draft_witness_generic_blob_retirement_observations_update_victim BEFORE UPDATE ON generic_blob_retirement_observations
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM generic_blob_retirement_observations victim WHERE ((victim.operation_id IS NEW.operation_id AND victim.reference_kind IS NEW.reference_kind AND victim.reference_id IS NEW.reference_id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR (victim.reference_kind = 'Attachment' AND EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.reference_id AND victim.reference_id IS NOT NULL))));
        END;

        -- provider_content_fetch_tickets: declared conflicts (token); (account_id,message_id). Old victim lookup does not rely on recursive DELETE triggers.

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

        -- provider_content_publications: declared conflicts (fetch_token). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_publications_insert AFTER INSERT ON provider_content_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_publications_update AFTER UPDATE ON provider_content_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_publications_delete BEFORE DELETE ON provider_content_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_publications_insert_victim BEFORE INSERT ON provider_content_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_publications victim WHERE ((victim.fetch_token IS NEW.fetch_token)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_publications_update_victim BEFORE UPDATE ON provider_content_publications
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_publications victim WHERE ((victim.fetch_token IS NEW.fetch_token)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- provider_content_publication_blobs: declared conflicts (fetch_token,ordinal); (storage_key); (attachment_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_publication_blobs_insert AFTER INSERT ON provider_content_publication_blobs
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.attachment_id AND NEW.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS NEW.fetch_token AND p.message_id IS draft_publications.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_publication_blobs_update AFTER UPDATE ON provider_content_publication_blobs
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.attachment_id AND OLD.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS OLD.fetch_token AND p.message_id IS draft_publications.message_id)) OR (EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.attachment_id AND NEW.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS NEW.fetch_token AND p.message_id IS draft_publications.message_id)));
        END;

        CREATE TRIGGER draft_witness_provider_content_publication_blobs_delete BEFORE DELETE ON provider_content_publication_blobs
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.attachment_id AND OLD.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS OLD.fetch_token AND p.message_id IS draft_publications.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_publication_blobs_insert_victim BEFORE INSERT ON provider_content_publication_blobs
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_publication_blobs victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.ordinal IS NEW.ordinal) OR (victim.storage_key IS NEW.storage_key) OR (victim.attachment_id IS NEW.attachment_id)) AND (EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.attachment_id AND victim.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS victim.fetch_token AND p.message_id IS draft_publications.message_id)));
        END;

        CREATE TRIGGER draft_witness_provider_content_publication_blobs_update_victim BEFORE UPDATE ON provider_content_publication_blobs
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_publication_blobs victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.ordinal IS NEW.ordinal) OR (victim.storage_key IS NEW.storage_key) OR (victim.attachment_id IS NEW.attachment_id)) AND (EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.attachment_id AND victim.attachment_id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM provider_content_publications p WHERE p.fetch_token IS victim.fetch_token AND p.message_id IS draft_publications.message_id)));
        END;

        -- provider_content_previous_messages: declared conflicts (fetch_token). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_previous_messages_insert AFTER INSERT ON provider_content_previous_messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_mime_storage_key AND NEW.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.creation_raw_storage_key AND NEW.creation_raw_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_messages_update AFTER UPDATE ON provider_content_previous_messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_mime_storage_key AND OLD.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.creation_raw_storage_key AND OLD.creation_raw_storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.raw_mime_storage_key AND NEW.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.creation_raw_storage_key AND NEW.creation_raw_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_messages_delete BEFORE DELETE ON provider_content_previous_messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.raw_mime_storage_key AND OLD.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.creation_raw_storage_key AND OLD.creation_raw_storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_messages_insert_victim BEFORE INSERT ON provider_content_previous_messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_messages victim WHERE ((victim.fetch_token IS NEW.fetch_token)) AND (draft_publications.message_id IS victim.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_mime_storage_key AND victim.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.creation_raw_storage_key AND victim.creation_raw_storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_messages_update_victim BEFORE UPDATE ON provider_content_previous_messages
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_messages victim WHERE ((victim.fetch_token IS NEW.fetch_token)) AND (draft_publications.message_id IS victim.id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.raw_mime_storage_key AND victim.raw_mime_storage_key IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.creation_raw_storage_key AND victim.creation_raw_storage_key IS NOT NULL)));
        END;

        -- provider_content_previous_attachments: declared conflicts (fetch_token,id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_previous_attachments_insert AFTER INSERT ON provider_content_previous_attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.id AND NEW.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_attachments_update AFTER UPDATE ON provider_content_previous_attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.id AND OLD.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS NEW.id AND NEW.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_attachments_delete BEFORE DELETE ON provider_content_previous_attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS OLD.id AND OLD.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_attachments_insert_victim BEFORE INSERT ON provider_content_previous_attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_attachments victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.id AND victim.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_attachments_update_victim BEFORE UPDATE ON provider_content_previous_attachments
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_attachments victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.attachment_id IS victim.id AND victim.id IS NOT NULL) OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        -- provider_content_previous_parts: declared conflicts (fetch_token,id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_previous_parts_insert AFTER INSERT ON provider_content_previous_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_parts_update AFTER UPDATE ON provider_content_previous_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL)) OR (draft_publications.message_id IS NEW.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS NEW.storage_key AND NEW.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_parts_delete BEFORE DELETE ON provider_content_previous_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS OLD.storage_key AND OLD.storage_key IS NOT NULL));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_parts_insert_victim BEFORE INSERT ON provider_content_previous_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_parts victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_parts_update_victim BEFORE UPDATE ON provider_content_previous_parts
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_parts victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.id IS NEW.id)) AND (draft_publications.message_id IS victim.message_id OR EXISTS(SELECT 1 FROM draft_publication_blobs b WHERE b.operation_id = draft_publications.operation_id AND b.storage_key IS victim.storage_key AND victim.storage_key IS NOT NULL)));
        END;

        -- provider_content_previous_labels: declared conflicts (fetch_token,message_id,label_id). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_provider_content_previous_labels_insert AFTER INSERT ON provider_content_previous_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_labels_update AFTER UPDATE ON provider_content_previous_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_labels_delete BEFORE DELETE ON provider_content_previous_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_labels_insert_victim BEFORE INSERT ON provider_content_previous_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_labels victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_provider_content_previous_labels_update_victim BEFORE UPDATE ON provider_content_previous_labels
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM provider_content_previous_labels victim WHERE ((victim.fetch_token IS NEW.fetch_token AND victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id)) AND (draft_publications.message_id IS victim.message_id));
        END;

        -- pop3_uidl_targets: declared conflicts (message_id); (account_id,scope_token,uidl). Old victim lookup does not rely on recursive DELETE triggers.

        CREATE TRIGGER draft_witness_pop3_uidl_targets_insert AFTER INSERT ON pop3_uidl_targets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS NEW.message_id);
        END;

        CREATE TRIGGER draft_witness_pop3_uidl_targets_update AFTER UPDATE ON pop3_uidl_targets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND ((draft_publications.message_id IS OLD.message_id) OR (draft_publications.message_id IS NEW.message_id));
        END;

        CREATE TRIGGER draft_witness_pop3_uidl_targets_delete BEFORE DELETE ON pop3_uidl_targets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND (draft_publications.message_id IS OLD.message_id);
        END;

        CREATE TRIGGER draft_witness_pop3_uidl_targets_insert_victim BEFORE INSERT ON pop3_uidl_targets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM pop3_uidl_targets victim WHERE ((victim.message_id IS NEW.message_id) OR (victim.account_id IS NEW.account_id AND victim.scope_token IS NEW.scope_token AND victim.uidl IS NEW.uidl)) AND (draft_publications.message_id IS victim.message_id));
        END;

        CREATE TRIGGER draft_witness_pop3_uidl_targets_update_victim BEFORE UPDATE ON pop3_uidl_targets
        BEGIN
            UPDATE draft_publications SET is_current = 0
            WHERE state = 'Planned' AND is_current = 1 AND EXISTS(SELECT 1 FROM pop3_uidl_targets victim WHERE ((victim.message_id IS NEW.message_id) OR (victim.account_id IS NEW.account_id AND victim.scope_token IS NEW.scope_token AND victim.uidl IS NEW.uidl)) AND (draft_publications.message_id IS victim.message_id));
        END;
        """;
}
