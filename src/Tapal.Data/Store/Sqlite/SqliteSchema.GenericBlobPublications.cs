namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GenericBlobPublicationsMigrationId = "0046_generic_blob_publications";

    // Unselected protocol foundation. No current generic save inserts these rows.
    // A future command commits Capturing before any spool/file effect, commits a
    // complete sealed plan before final publication, then commits pointer/retirement
    // and historical acknowledgement together. This schema does not supply that
    // command, native authority, publisher settlement or physical cleanup.
    public const string GenericBlobPublicationsMigrationSql = """
        CREATE TABLE generic_blob_publications (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            kind TEXT NOT NULL CHECK(typeof(kind)='text' AND kind IN ('RawMime','Attachment')),
            request_version INTEGER NOT NULL CHECK(typeof(request_version)='integer' AND request_version=1),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256)='text' AND length(request_sha256)=64 AND instr(request_sha256,char(0))=0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            target_witness_sha256 TEXT NOT NULL CHECK(typeof(target_witness_sha256)='text' AND length(target_witness_sha256)=64 AND instr(target_witness_sha256,char(0))=0 AND target_witness_sha256 NOT GLOB '*[^0-9a-f]*'),
            publication_token TEXT NOT NULL UNIQUE CHECK(typeof(publication_token)='text' AND length(publication_token)=32 AND instr(publication_token,char(0))=0 AND publication_token NOT GLOB '*[^0-9a-f]*'),
            spool_storage_key TEXT NOT NULL UNIQUE CHECK(typeof(spool_storage_key)='text' AND spool_storage_key IS ('.staging/generic-publication-' || publication_token || '.capture')),
            final_storage_key TEXT NOT NULL UNIQUE CHECK(typeof(final_storage_key)='text' AND final_storage_key IS
                CASE kind WHEN 'RawMime' THEN 'raw/generic-publication-' || publication_token || '.eml'
                ELSE 'attachments/generic-publication-' || publication_token || '/content.blob' END),
            maximum_plaintext_bytes INTEGER NOT NULL CHECK(typeof(maximum_plaintext_bytes)='integer' AND maximum_plaintext_bytes BETWEEN 0 AND 268435456),
            file_name TEXT NULL CHECK(file_name IS NULL OR (typeof(file_name)='text' AND length(CAST(file_name AS BLOB))<=16384)),
            content_type TEXT NULL CHECK(content_type IS NULL OR (typeof(content_type)='text' AND length(CAST(content_type AS BLOB)) BETWEEN 1 AND 16384)),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc)='text' AND length(prepared_at_utc) BETWEEN 1 AND 64 AND instr(prepared_at_utc,char(0))=0 AND length(CAST(prepared_at_utc AS BLOB))<=256),
            state TEXT NOT NULL CHECK(typeof(state)='text' AND state IN ('Capturing','Sealed','Committed','Held')),
            terminal_at_utc TEXT NULL CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc)='text' AND length(terminal_at_utc) BETWEEN 1 AND 64 AND instr(terminal_at_utc,char(0))=0 AND length(CAST(terminal_at_utc AS BLOB))<=256)),
            hold_reason TEXT NULL CHECK(hold_reason IS NULL OR (typeof(hold_reason)='text' AND hold_reason IN ('Cancelled','TargetChanged','CaptureIncomplete','PublicationUncertain','EvidenceConflict'))),
            CHECK((kind='RawMime' AND file_name IS NULL AND content_type IS NULL) OR
                (kind='Attachment' AND file_name IS NOT NULL AND content_type IS NOT NULL)),
            CHECK((state IN ('Capturing','Sealed') AND terminal_at_utc IS NULL AND hold_reason IS NULL) OR
                (state='Committed' AND terminal_at_utc IS NOT NULL AND hold_reason IS NULL) OR
                (state='Held' AND terminal_at_utc IS NOT NULL AND hold_reason IS NOT NULL))
        ) WITHOUT ROWID;
        CREATE INDEX ix_generic_blob_publications_account_operation ON generic_blob_publications(account_id,operation_id);
        CREATE INDEX ix_generic_blob_publications_message ON generic_blob_publications(message_id);

        -- Exactly one final payload per generic request. Capturing may have no
        -- plan; Sealed/Committed requires this complete immutable record. No FK:
        -- evidence survives deletion of live message/account/queue parents.
        CREATE TABLE generic_blob_publication_plans (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length)='integer' AND plaintext_length BETWEEN 0 AND 268435456),
            plaintext_sha256 TEXT NOT NULL CHECK(typeof(plaintext_sha256)='text' AND length(plaintext_sha256)=64 AND instr(plaintext_sha256,char(0))=0 AND plaintext_sha256 NOT GLOB '*[^0-9a-f]*'),
            attachment_id TEXT NULL CHECK(attachment_id IS NULL OR (typeof(attachment_id)='text' AND length(attachment_id) BETWEEN 1 AND 8192 AND instr(attachment_id,char(0))=0 AND length(CAST(attachment_id AS BLOB))<=32768)),
            sealed_at_utc TEXT NOT NULL CHECK(typeof(sealed_at_utc)='text' AND length(sealed_at_utc) BETWEEN 1 AND 64 AND instr(sealed_at_utc,char(0))=0 AND length(CAST(sealed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        -- Retained assertions only. These opaque digests do not prove ownership
        -- merely because SQL accepted them. A future internal native authority
        -- must issue/verify the complete evidence before a command inserts them.
        -- No reader/deletion/recovery capability is activated by this table.
        CREATE TABLE generic_blob_publication_witnesses (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            witness_version INTEGER NOT NULL CHECK(typeof(witness_version)='integer' AND witness_version=1),
            storage_binding_sha256 TEXT NOT NULL CHECK(typeof(storage_binding_sha256)='text' AND length(storage_binding_sha256)=64 AND instr(storage_binding_sha256,char(0))=0 AND storage_binding_sha256 NOT GLOB '*[^0-9a-f]*'),
            native_object_sha256 TEXT NOT NULL CHECK(typeof(native_object_sha256)='text' AND length(native_object_sha256)=64 AND instr(native_object_sha256,char(0))=0 AND native_object_sha256 NOT GLOB '*[^0-9a-f]*'),
            observed_at_utc TEXT NOT NULL CHECK(typeof(observed_at_utc)='text' AND length(observed_at_utc) BETWEEN 1 AND 64 AND instr(observed_at_utc,char(0))=0 AND length(CAST(observed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        CREATE TRIGGER generic_blob_publications_insert_guard BEFORE INSERT ON generic_blob_publications
        WHEN NEW.state IS NOT 'Capturing' OR EXISTS(SELECT 1 FROM generic_blob_publications
            WHERE operation_id IS NEW.operation_id OR publication_token IS NEW.publication_token
                OR spool_storage_key IS NEW.spool_storage_key OR final_storage_key IS NEW.final_storage_key)
        BEGIN SELECT RAISE(ABORT,'Generic blob intent must be new and Capturing.'); END;

        CREATE TRIGGER generic_blob_publications_update_guard BEFORE UPDATE ON generic_blob_publications
        WHEN NEW.operation_id IS NOT OLD.operation_id OR NEW.account_id IS NOT OLD.account_id
            OR NEW.message_id IS NOT OLD.message_id OR NEW.kind IS NOT OLD.kind
            OR NEW.request_version IS NOT OLD.request_version OR NEW.request_sha256 IS NOT OLD.request_sha256
            OR NEW.target_witness_sha256 IS NOT OLD.target_witness_sha256
            OR NEW.publication_token IS NOT OLD.publication_token OR NEW.spool_storage_key IS NOT OLD.spool_storage_key
            OR NEW.final_storage_key IS NOT OLD.final_storage_key OR NEW.maximum_plaintext_bytes IS NOT OLD.maximum_plaintext_bytes
            OR NEW.file_name IS NOT OLD.file_name OR NEW.content_type IS NOT OLD.content_type
            OR NEW.prepared_at_utc IS NOT OLD.prepared_at_utc
            OR NOT ((OLD.state='Capturing' AND NEW.state IN ('Sealed','Held')) OR
                (OLD.state='Sealed' AND NEW.state IN ('Committed','Held')))
            OR (NEW.state IN ('Sealed','Committed') AND NOT EXISTS(
                SELECT 1 FROM generic_blob_publication_plans WHERE operation_id IS OLD.operation_id))
            OR (NEW.state='Committed' AND NOT EXISTS(
                SELECT 1 FROM generic_blob_publication_witnesses WHERE operation_id IS OLD.operation_id))
        BEGIN SELECT RAISE(ABORT,'Generic blob binding or transition is invalid.'); END;

        CREATE TRIGGER generic_blob_publications_no_delete BEFORE DELETE ON generic_blob_publications
        BEGIN SELECT RAISE(ABORT,'Generic blob intent history must be retained.'); END;

        CREATE TRIGGER generic_blob_publication_plans_insert_guard BEFORE INSERT ON generic_blob_publication_plans
        WHEN EXISTS(SELECT 1 FROM generic_blob_publication_plans WHERE operation_id IS NEW.operation_id)
            OR NOT EXISTS(SELECT 1 FROM generic_blob_publications h WHERE h.operation_id IS NEW.operation_id
                AND h.state='Capturing' AND NEW.plaintext_length<=h.maximum_plaintext_bytes
                AND ((h.kind='RawMime' AND NEW.attachment_id IS NULL) OR
                    (h.kind='Attachment' AND NEW.attachment_id IS NOT NULL)))
        BEGIN SELECT RAISE(ABORT,'Generic blob seal requires its original Capturing intent.'); END;
        CREATE TRIGGER generic_blob_publication_plans_no_update BEFORE UPDATE ON generic_blob_publication_plans
        BEGIN SELECT RAISE(ABORT,'Generic blob sealed plans are immutable.'); END;
        CREATE TRIGGER generic_blob_publication_plans_no_delete BEFORE DELETE ON generic_blob_publication_plans
        BEGIN SELECT RAISE(ABORT,'Generic blob sealed plans must be retained.'); END;

        CREATE TRIGGER generic_blob_publication_witnesses_insert_guard BEFORE INSERT ON generic_blob_publication_witnesses
        WHEN EXISTS(SELECT 1 FROM generic_blob_publication_witnesses WHERE operation_id IS NEW.operation_id)
            OR NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN generic_blob_publication_plans p
                ON p.operation_id=h.operation_id WHERE h.operation_id IS NEW.operation_id AND h.state='Sealed')
        BEGIN SELECT RAISE(ABORT,'Generic blob witness requires its complete original sealed plan.'); END;
        CREATE TRIGGER generic_blob_publication_witnesses_no_update BEFORE UPDATE ON generic_blob_publication_witnesses
        BEGIN SELECT RAISE(ABORT,'Generic blob witness assertions are immutable.'); END;
        CREATE TRIGGER generic_blob_publication_witnesses_no_delete BEFORE DELETE ON generic_blob_publication_witnesses
        BEGIN SELECT RAISE(ABORT,'Generic blob witness assertions must be retained.'); END;
        """;
}
