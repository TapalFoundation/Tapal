namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string LocalImportMimeListEvidenceMigrationId = "0086_local_import_mime_list_evidence";

    public const string LocalImportMimeListEvidenceMigrationSql = """
        -- Existing provider evidence remains in the same table with both new
        -- fields null. Historical local messages remain unknown.
        ALTER TABLE message_mime_list_evidence ADD COLUMN local_import_creation_token TEXT NULL
            CHECK(local_import_creation_token IS NULL OR
                (typeof(local_import_creation_token) = 'text' AND
                 length(local_import_creation_token) = 32 AND
                 local_import_creation_token NOT GLOB '*[^0-9a-f]*'));
        ALTER TABLE message_mime_list_evidence ADD COLUMN local_import_raw_sha256 TEXT NULL
            CHECK(local_import_raw_sha256 IS NULL OR
                (typeof(local_import_raw_sha256) = 'text' AND
                 length(local_import_raw_sha256) = 64 AND
                 local_import_raw_sha256 NOT GLOB '*[^0-9a-f]*'));

        DROP VIEW selected_message_mime_list_evidence;
        CREATE VIEW selected_message_mime_list_evidence AS
        SELECT e.message_id, e.observed_list_id
        FROM message_mime_list_evidence e
        JOIN messages m ON m.id = e.message_id
        JOIN provider_content_publications p ON p.fetch_token = m.content_publication_token
        JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token AND b.ordinal = 0
        WHERE e.local_import_creation_token IS NULL AND e.local_import_raw_sha256 IS NULL
          AND m.content_projection_status = 1 AND p.state = 'Committed'
          AND p.message_id IS m.id AND p.account_id IS m.account_id
          AND p.payload_version = 1 AND p.list_evidence_sha256 IS NOT NULL
          AND p.projection_status = 1 AND b.kind = 'RawMime'
          AND b.storage_key IS m.raw_mime_storage_key
        UNION ALL
        SELECT e.message_id, e.observed_list_id
        FROM message_mime_list_evidence e
        JOIN messages m ON m.id = e.message_id
        JOIN local_import_message_creations c ON c.message_id = e.message_id
        WHERE e.local_import_creation_token IS NOT NULL
          AND e.local_import_raw_sha256 IS NOT NULL
          AND c.creation_token IS e.local_import_creation_token
          AND c.account_id IS m.account_id
          AND c.raw_storage_key IS m.raw_mime_storage_key
          AND c.content_fingerprint IS ('mime-bytes-v2:sha256:' || e.local_import_raw_sha256);

        -- Child changes do not change the local message's provider status (zero).
        -- Clear both kinds of evidence on actual or replacement child writes;
        -- provider publication restores verified evidence after its child writes.
        CREATE TRIGGER message_mime_list_evidence_attachment_replacement
        BEFORE INSERT ON attachments
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id IN
                (SELECT message_id FROM attachments WHERE id = NEW.id);
        END;
        CREATE TRIGGER message_mime_list_evidence_attachment_insert
        AFTER INSERT ON attachments
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id = NEW.message_id;
        END;
        CREATE TRIGGER message_mime_list_evidence_attachment_update
        AFTER UPDATE ON attachments
        BEGIN
            DELETE FROM message_mime_list_evidence
            WHERE message_id = OLD.message_id OR message_id = NEW.message_id;
        END;
        CREATE TRIGGER message_mime_list_evidence_attachment_delete
        AFTER DELETE ON attachments
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id = OLD.message_id;
        END;
        CREATE TRIGGER message_mime_list_evidence_part_replacement
        BEFORE INSERT ON mime_parts
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id IN
                (SELECT message_id FROM mime_parts WHERE id = NEW.id);
        END;
        CREATE TRIGGER message_mime_list_evidence_part_insert
        AFTER INSERT ON mime_parts
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id = NEW.message_id;
        END;
        CREATE TRIGGER message_mime_list_evidence_part_update
        AFTER UPDATE ON mime_parts
        BEGIN
            DELETE FROM message_mime_list_evidence
            WHERE message_id = OLD.message_id OR message_id = NEW.message_id;
        END;
        CREATE TRIGGER message_mime_list_evidence_part_delete
        AFTER DELETE ON mime_parts
        BEGIN
            DELETE FROM message_mime_list_evidence WHERE message_id = OLD.message_id;
        END;
        """;
}
