namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GenericBlobTargetAdmissionsMigrationId = "0047_generic_blob_target_admissions";

    // Local database lifecycle evidence only. No native file/root ownership is
    // issued. Old schema46 headers receive no guessed admission or renewal.
    public const string GenericBlobTargetAdmissionsMigrationSql = """
        CREATE TABLE generic_blob_target_admissions (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id)='text' AND length(folder_id) BETWEEN 1 AND 4096 AND instr(folder_id,char(0))=0 AND length(CAST(folder_id AS BLOB))<=16384),
            target_witness_sha256 TEXT NOT NULL UNIQUE CHECK(typeof(target_witness_sha256)='text' AND length(target_witness_sha256)=64 AND instr(target_witness_sha256,char(0))=0 AND target_witness_sha256 NOT GLOB '*[^0-9a-f]*'),
            admitted_at_utc TEXT NOT NULL CHECK(typeof(admitted_at_utc)='text' AND length(admitted_at_utc) BETWEEN 1 AND 64 AND instr(admitted_at_utc,char(0))=0 AND length(CAST(admitted_at_utc AS BLOB))<=256),
            is_current INTEGER NOT NULL CHECK(typeof(is_current)='integer' AND is_current IN (0,1))
        ) WITHOUT ROWID;
        CREATE INDEX ix_generic_blob_target_current_message ON generic_blob_target_admissions(message_id) WHERE is_current=1;
        CREATE INDEX ix_generic_blob_target_current_account ON generic_blob_target_admissions(account_id) WHERE is_current=1;
        CREATE INDEX ix_generic_blob_target_current_folder ON generic_blob_target_admissions(folder_id) WHERE is_current=1;

        CREATE TRIGGER generic_blob_target_insert_guard BEFORE INSERT ON generic_blob_target_admissions
        WHEN NEW.is_current IS NOT 1 OR EXISTS(SELECT 1 FROM generic_blob_target_admissions
                WHERE operation_id IS NEW.operation_id OR target_witness_sha256 IS NEW.target_witness_sha256)
            OR NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN messages m ON m.id=h.message_id
                JOIN accounts a ON a.id=m.account_id JOIN folders f ON f.id=m.folder_id AND f.account_id=a.id
                WHERE h.operation_id IS NEW.operation_id AND h.account_id IS NEW.account_id
                    AND h.message_id IS NEW.message_id AND h.target_witness_sha256 IS NEW.target_witness_sha256
                    AND h.prepared_at_utc IS NEW.admitted_at_utc AND h.state='Capturing'
                    AND m.account_id IS NEW.account_id AND m.folder_id IS NEW.folder_id)
        BEGIN SELECT RAISE(ABORT,'Generic blob target admission is unavailable or already retained.'); END;
        CREATE TRIGGER generic_blob_target_update_guard BEFORE UPDATE ON generic_blob_target_admissions
        WHEN NEW.operation_id IS NOT OLD.operation_id OR NEW.account_id IS NOT OLD.account_id
            OR NEW.message_id IS NOT OLD.message_id OR NEW.folder_id IS NOT OLD.folder_id
            OR NEW.target_witness_sha256 IS NOT OLD.target_witness_sha256 OR NEW.admitted_at_utc IS NOT OLD.admitted_at_utc
            OR OLD.is_current IS NOT 1 OR NEW.is_current IS NOT 0
        BEGIN SELECT RAISE(ABORT,'Generic blob target admission cannot be rewritten or renewed.'); END;
        CREATE TRIGGER generic_blob_target_no_delete BEFORE DELETE ON generic_blob_target_admissions
        BEGIN SELECT RAISE(ABORT,'Generic blob target history must be retained.'); END;
        CREATE TRIGGER generic_blob_target_seal_guard BEFORE UPDATE OF state ON generic_blob_publications
        WHEN NEW.state='Sealed' AND NOT EXISTS(SELECT 1 FROM generic_blob_target_admissions a
            WHERE a.operation_id IS OLD.operation_id AND a.account_id IS OLD.account_id
                AND a.message_id IS OLD.message_id AND a.target_witness_sha256 IS OLD.target_witness_sha256 AND a.is_current=1)
        BEGIN SELECT RAISE(ABORT,'Generic blob sealing requires its original current local target admission.'); END;
        CREATE TRIGGER generic_blob_target_terminal AFTER UPDATE OF state ON generic_blob_publications
        WHEN NEW.state IN ('Held','Committed')
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND operation_id IS NEW.operation_id; END;
        CREATE TRIGGER generic_blob_target_competing_intent AFTER INSERT ON generic_blob_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0
            WHERE is_current=1 AND message_id IS NEW.message_id AND operation_id IS NOT NEW.operation_id; END;

        -- accounts: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_accounts_insert AFTER INSERT ON accounts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS NEW.id); END;
        CREATE TRIGGER generic_target_accounts_delete BEFORE DELETE ON accounts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS OLD.id); END;
        CREATE TRIGGER generic_target_accounts_update BEFORE UPDATE ON accounts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((account_id IS OLD.id OR account_id IS NEW.id)); END;
        CREATE TRIGGER generic_target_accounts_insert_victim BEFORE INSERT ON accounts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM accounts victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.account_id IS victim.id)); END;
        CREATE TRIGGER generic_target_accounts_update_victim BEFORE UPDATE ON accounts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM accounts victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.account_id IS victim.id)); END;

        -- folders: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_folders_insert AFTER INSERT ON folders
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (folder_id IS NEW.id); END;
        CREATE TRIGGER generic_target_folders_delete BEFORE DELETE ON folders
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (folder_id IS OLD.id); END;
        CREATE TRIGGER generic_target_folders_update BEFORE UPDATE ON folders
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((folder_id IS OLD.id OR folder_id IS NEW.id)); END;
        CREATE TRIGGER generic_target_folders_insert_victim BEFORE INSERT ON folders
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM folders victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.folder_id IS victim.id)); END;
        CREATE TRIGGER generic_target_folders_update_victim BEFORE UPDATE ON folders
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM folders victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.folder_id IS victim.id)); END;

        -- messages: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_messages_insert AFTER INSERT ON messages
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS NEW.id); END;
        CREATE TRIGGER generic_target_messages_delete BEFORE DELETE ON messages
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS OLD.id); END;
        CREATE TRIGGER generic_target_messages_update BEFORE UPDATE ON messages
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.id OR message_id IS NEW.id)); END;
        CREATE TRIGGER generic_target_messages_insert_victim BEFORE INSERT ON messages
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM messages victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.id)); END;
        CREATE TRIGGER generic_target_messages_update_victim BEFORE UPDATE ON messages
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM messages victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.id)); END;

        -- attachments: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_attachments_insert AFTER INSERT ON attachments
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS NEW.message_id); END;
        CREATE TRIGGER generic_target_attachments_delete BEFORE DELETE ON attachments
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS OLD.message_id); END;
        CREATE TRIGGER generic_target_attachments_update BEFORE UPDATE ON attachments
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_attachments_insert_victim BEFORE INSERT ON attachments
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM attachments victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;
        CREATE TRIGGER generic_target_attachments_update_victim BEFORE UPDATE ON attachments
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM attachments victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;

        -- mime_parts: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_mime_parts_insert AFTER INSERT ON mime_parts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS NEW.message_id); END;
        CREATE TRIGGER generic_target_mime_parts_delete BEFORE DELETE ON mime_parts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS OLD.message_id); END;
        CREATE TRIGGER generic_target_mime_parts_update BEFORE UPDATE ON mime_parts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_mime_parts_insert_victim BEFORE INSERT ON mime_parts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM mime_parts victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;
        CREATE TRIGGER generic_target_mime_parts_update_victim BEFORE UPDATE ON mime_parts
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM mime_parts victim WHERE victim.id IS NEW.id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;

        -- message_labels: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_message_labels_insert AFTER INSERT ON message_labels
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS NEW.message_id); END;
        CREATE TRIGGER generic_target_message_labels_delete BEFORE DELETE ON message_labels
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (message_id IS OLD.message_id); END;
        CREATE TRIGGER generic_target_message_labels_update BEFORE UPDATE ON message_labels
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_message_labels_insert_victim BEFORE INSERT ON message_labels
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM message_labels victim WHERE victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;
        CREATE TRIGGER generic_target_message_labels_update_victim BEFORE UPDATE ON message_labels
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM message_labels victim WHERE victim.message_id IS NEW.message_id AND victim.label_id IS NEW.label_id AND (generic_blob_target_admissions.message_id IS victim.message_id)); END;

        -- operation_queue: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_operation_queue_insert AFTER INSERT ON operation_queue
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS NEW.id OR message_id IS NEW.message_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_operation_queue_delete BEFORE DELETE ON operation_queue
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS OLD.id OR message_id IS OLD.message_id OR account_id IS OLD.account_id)); END;
        CREATE TRIGGER generic_target_operation_queue_update BEFORE UPDATE ON operation_queue
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((operation_id IS OLD.id OR message_id IS OLD.message_id OR account_id IS OLD.account_id) OR (operation_id IS NEW.id OR message_id IS NEW.message_id OR account_id IS NEW.account_id))); END;
        CREATE TRIGGER generic_target_operation_queue_insert_victim BEFORE INSERT ON operation_queue
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM operation_queue victim WHERE victim.id IS NEW.id AND ((generic_blob_target_admissions.operation_id IS victim.id OR generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;
        CREATE TRIGGER generic_target_operation_queue_update_victim BEFORE UPDATE ON operation_queue
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM operation_queue victim WHERE victim.id IS NEW.id AND ((generic_blob_target_admissions.operation_id IS victim.id OR generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;

        -- provider_message_locations: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_provider_message_locations_insert AFTER INSERT ON provider_message_locations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS NEW.message_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_provider_message_locations_delete BEFORE DELETE ON provider_message_locations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR account_id IS OLD.account_id)); END;
        CREATE TRIGGER generic_target_provider_message_locations_update BEFORE UPDATE ON provider_message_locations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((message_id IS OLD.message_id OR account_id IS OLD.account_id) OR (message_id IS NEW.message_id OR account_id IS NEW.account_id))); END;
        CREATE TRIGGER generic_target_provider_message_locations_insert_victim BEFORE INSERT ON provider_message_locations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_message_locations victim WHERE victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;
        CREATE TRIGGER generic_target_provider_message_locations_update_victim BEFORE UPDATE ON provider_message_locations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_message_locations victim WHERE victim.account_id IS NEW.account_id AND victim.message_id IS NEW.message_id AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;

        -- provider_message_aliases: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_provider_message_aliases_insert AFTER INSERT ON provider_message_aliases
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS NEW.message_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_provider_message_aliases_delete BEFORE DELETE ON provider_message_aliases
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR account_id IS OLD.account_id)); END;
        CREATE TRIGGER generic_target_provider_message_aliases_update BEFORE UPDATE ON provider_message_aliases
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((message_id IS OLD.message_id OR account_id IS OLD.account_id) OR (message_id IS NEW.message_id OR account_id IS NEW.account_id))); END;
        CREATE TRIGGER generic_target_provider_message_aliases_insert_victim BEFORE INSERT ON provider_message_aliases
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_message_aliases victim WHERE victim.account_id IS NEW.account_id AND victim.folder_provider_path IS NEW.folder_provider_path AND victim.provider_message_id IS NEW.provider_message_id AND victim.uid_validity IS NEW.uid_validity AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;
        CREATE TRIGGER generic_target_provider_message_aliases_update_victim BEFORE UPDATE ON provider_message_aliases
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_message_aliases victim WHERE victim.account_id IS NEW.account_id AND victim.folder_provider_path IS NEW.folder_provider_path AND victim.provider_message_id IS NEW.provider_message_id AND victim.uid_validity IS NEW.uid_validity AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;

        -- provider_content_fetch_tickets: local admission only; conservative mutation invalidation.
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

        -- provider_content_publications: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_provider_content_publications_insert AFTER INSERT ON provider_content_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS NEW.fetch_token OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_provider_content_publications_delete BEFORE DELETE ON provider_content_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS OLD.fetch_token OR message_id IS OLD.message_id)); END;
        CREATE TRIGGER generic_target_provider_content_publications_update BEFORE UPDATE ON provider_content_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((operation_id IS OLD.fetch_token OR message_id IS OLD.message_id) OR (operation_id IS NEW.fetch_token OR message_id IS NEW.message_id))); END;
        CREATE TRIGGER generic_target_provider_content_publications_insert_victim BEFORE INSERT ON provider_content_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_content_publications victim WHERE victim.fetch_token IS NEW.fetch_token AND ((generic_blob_target_admissions.operation_id IS victim.fetch_token OR generic_blob_target_admissions.message_id IS victim.message_id))); END;
        CREATE TRIGGER generic_target_provider_content_publications_update_victim BEFORE UPDATE ON provider_content_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM provider_content_publications victim WHERE victim.fetch_token IS NEW.fetch_token AND ((generic_blob_target_admissions.operation_id IS victim.fetch_token OR generic_blob_target_admissions.message_id IS victim.message_id))); END;

        -- draft_publications: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_draft_publications_insert AFTER INSERT ON draft_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS NEW.operation_id OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_draft_publications_delete BEFORE DELETE ON draft_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS OLD.operation_id OR message_id IS OLD.message_id)); END;
        CREATE TRIGGER generic_target_draft_publications_update BEFORE UPDATE ON draft_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((operation_id IS OLD.operation_id OR message_id IS OLD.message_id) OR (operation_id IS NEW.operation_id OR message_id IS NEW.message_id))); END;
        CREATE TRIGGER generic_target_draft_publications_insert_victim BEFORE INSERT ON draft_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM draft_publications victim WHERE victim.operation_id IS NEW.operation_id AND ((generic_blob_target_admissions.operation_id IS victim.operation_id OR generic_blob_target_admissions.message_id IS victim.message_id))); END;
        CREATE TRIGGER generic_target_draft_publications_update_victim BEFORE UPDATE ON draft_publications
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM draft_publications victim WHERE victim.operation_id IS NEW.operation_id AND ((generic_blob_target_admissions.operation_id IS victim.operation_id OR generic_blob_target_admissions.message_id IS victim.message_id))); END;

        -- draft_preparation_cancellations: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_draft_preparation_cancellations_insert AFTER INSERT ON draft_preparation_cancellations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS NEW.operation_id OR message_id IS NEW.message_id)); END;
        CREATE TRIGGER generic_target_draft_preparation_cancellations_delete BEFORE DELETE ON draft_preparation_cancellations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((operation_id IS OLD.operation_id OR message_id IS OLD.message_id)); END;
        CREATE TRIGGER generic_target_draft_preparation_cancellations_update BEFORE UPDATE ON draft_preparation_cancellations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((operation_id IS OLD.operation_id OR message_id IS OLD.message_id) OR (operation_id IS NEW.operation_id OR message_id IS NEW.message_id))); END;
        CREATE TRIGGER generic_target_draft_preparation_cancellations_insert_victim BEFORE INSERT ON draft_preparation_cancellations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM draft_preparation_cancellations victim WHERE victim.operation_id IS NEW.operation_id AND ((generic_blob_target_admissions.operation_id IS victim.operation_id OR generic_blob_target_admissions.message_id IS victim.message_id))); END;
        CREATE TRIGGER generic_target_draft_preparation_cancellations_update_victim BEFORE UPDATE ON draft_preparation_cancellations
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM draft_preparation_cancellations victim WHERE victim.operation_id IS NEW.operation_id AND ((generic_blob_target_admissions.operation_id IS victim.operation_id OR generic_blob_target_admissions.message_id IS victim.message_id))); END;

        -- pop3_account_scope_anchors: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_pop3_account_scope_anchors_insert AFTER INSERT ON pop3_account_scope_anchors
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS NEW.account_id); END;
        CREATE TRIGGER generic_target_pop3_account_scope_anchors_delete BEFORE DELETE ON pop3_account_scope_anchors
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS OLD.account_id); END;
        CREATE TRIGGER generic_target_pop3_account_scope_anchors_update BEFORE UPDATE ON pop3_account_scope_anchors
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((account_id IS OLD.account_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_pop3_account_scope_anchors_insert_victim BEFORE INSERT ON pop3_account_scope_anchors
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_account_scope_anchors victim WHERE victim.account_id IS NEW.account_id AND (generic_blob_target_admissions.account_id IS victim.account_id)); END;
        CREATE TRIGGER generic_target_pop3_account_scope_anchors_update_victim BEFORE UPDATE ON pop3_account_scope_anchors
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_account_scope_anchors victim WHERE victim.account_id IS NEW.account_id AND (generic_blob_target_admissions.account_id IS victim.account_id)); END;

        -- pop3_maildrop_scopes: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_pop3_maildrop_scopes_insert AFTER INSERT ON pop3_maildrop_scopes
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS NEW.account_id); END;
        CREATE TRIGGER generic_target_pop3_maildrop_scopes_delete BEFORE DELETE ON pop3_maildrop_scopes
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (account_id IS OLD.account_id); END;
        CREATE TRIGGER generic_target_pop3_maildrop_scopes_update BEFORE UPDATE ON pop3_maildrop_scopes
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((account_id IS OLD.account_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_pop3_maildrop_scopes_insert_victim BEFORE INSERT ON pop3_maildrop_scopes
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_maildrop_scopes victim WHERE victim.scope_token IS NEW.scope_token AND (generic_blob_target_admissions.account_id IS victim.account_id)); END;
        CREATE TRIGGER generic_target_pop3_maildrop_scopes_update_victim BEFORE UPDATE ON pop3_maildrop_scopes
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_maildrop_scopes victim WHERE victim.scope_token IS NEW.scope_token AND (generic_blob_target_admissions.account_id IS victim.account_id)); END;

        -- pop3_uidl_targets: local admission only; conservative mutation invalidation.
        CREATE TRIGGER generic_target_pop3_uidl_targets_insert AFTER INSERT ON pop3_uidl_targets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS NEW.message_id OR account_id IS NEW.account_id)); END;
        CREATE TRIGGER generic_target_pop3_uidl_targets_delete BEFORE DELETE ON pop3_uidl_targets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND ((message_id IS OLD.message_id OR account_id IS OLD.account_id)); END;
        CREATE TRIGGER generic_target_pop3_uidl_targets_update BEFORE UPDATE ON pop3_uidl_targets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1 AND (((message_id IS OLD.message_id OR account_id IS OLD.account_id) OR (message_id IS NEW.message_id OR account_id IS NEW.account_id))); END;
        CREATE TRIGGER generic_target_pop3_uidl_targets_insert_victim BEFORE INSERT ON pop3_uidl_targets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_uidl_targets victim WHERE victim.message_id IS NEW.message_id AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;
        CREATE TRIGGER generic_target_pop3_uidl_targets_update_victim BEFORE UPDATE ON pop3_uidl_targets
        BEGIN UPDATE generic_blob_target_admissions SET is_current=0 WHERE is_current=1
            AND EXISTS(SELECT 1 FROM pop3_uidl_targets victim WHERE victim.message_id IS NEW.message_id AND ((generic_blob_target_admissions.message_id IS victim.message_id OR generic_blob_target_admissions.account_id IS victim.account_id))); END;
        """;
}
