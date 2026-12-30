namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GenericBlobWriterBindingsMigrationId = "0097_generic_blob_writer_bindings";

    // A disjoint writer protocol. Existing policy0/1 rows retain every original
    // value and acquire no writer/key/native grant. The actual migration caller
    // runs this complete rebuild inside its retained SQL transaction.
    public const string GenericBlobWriterBindingsMigrationSql = """
        DROP TRIGGER generic_blob_publications_insert_guard;

        DROP TRIGGER generic_blob_publications_update_guard;

        DROP TRIGGER generic_blob_publications_no_delete;

        DROP TRIGGER generic_blob_publication_plans_insert_guard;

        DROP TRIGGER generic_blob_publication_plans_no_update;

        DROP TRIGGER generic_blob_publication_plans_no_delete;

        DROP TRIGGER generic_blob_publication_witnesses_insert_guard;

        DROP TRIGGER generic_blob_publication_witnesses_no_update;

        DROP TRIGGER generic_blob_publication_witnesses_no_delete;

        DROP TRIGGER generic_blob_capture_policy_immutable;

        DROP TRIGGER generic_blob_capture_attempt_insert_guard;

        DROP TRIGGER generic_blob_capture_attempt_no_update;

        DROP TRIGGER generic_blob_capture_attempt_no_delete;

        DROP TRIGGER generic_blob_capture_attempt_plan_guard;

        DROP TRIGGER generic_blob_capture_attempt_seal_guard;

        DROP TRIGGER generic_blob_target_insert_guard;

        DROP TRIGGER generic_blob_target_seal_guard;

        DROP TRIGGER generic_blob_target_terminal;

        DROP TRIGGER generic_blob_target_competing_intent;

        ALTER TABLE generic_blob_publications RENAME TO generic_blob_publications_v97_original;

        ALTER TABLE generic_blob_publication_plans RENAME TO generic_blob_publication_plans_v97_original;

        ALTER TABLE generic_blob_publication_witnesses RENAME TO generic_blob_publication_witnesses_v97_original;

        ALTER TABLE generic_blob_capture_attempts RENAME TO generic_blob_capture_attempts_v97_original;

        CREATE TABLE generic_blob_publications (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            kind TEXT NOT NULL CHECK(typeof(kind)='text' AND kind IN ('RawMime','Attachment')),
            request_version INTEGER NOT NULL CHECK(typeof(request_version)='integer' AND request_version IN (1,2)),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256)='text' AND length(request_sha256)=64 AND instr(request_sha256,char(0))=0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            target_witness_sha256 TEXT NOT NULL CHECK(typeof(target_witness_sha256)='text' AND length(target_witness_sha256)=64 AND instr(target_witness_sha256,char(0))=0 AND target_witness_sha256 NOT GLOB '*[^0-9a-f]*'),
            publication_token TEXT NOT NULL UNIQUE CHECK(typeof(publication_token)='text' AND length(publication_token)=32 AND instr(publication_token,char(0))=0 AND publication_token NOT GLOB '*[^0-9a-f]*'),
            spool_storage_key TEXT NOT NULL UNIQUE CHECK(typeof(spool_storage_key)='text' AND spool_storage_key IS ('.staging/generic-publication-' || publication_token || '.capture')),
            final_storage_key TEXT NOT NULL UNIQUE CHECK(typeof(final_storage_key)='text' AND final_storage_key IS
                CASE WHEN request_version=1 THEN CASE kind WHEN 'RawMime' THEN 'raw/generic-publication-' || publication_token || '.eml'
                    ELSE 'attachments/generic-publication-' || publication_token || '/content.blob' END
                ELSE CASE kind WHEN 'RawMime' THEN 'raw/generic-raw-' || publication_token || '.eml'
                    ELSE 'attachments/generic-attachment-' || publication_token || '/content.blob' END END),
            maximum_plaintext_bytes INTEGER NULL CHECK((request_version=1 AND typeof(maximum_plaintext_bytes)='integer' AND maximum_plaintext_bytes BETWEEN 0 AND 268435456) OR (request_version=2 AND maximum_plaintext_bytes IS NULL)),
            file_name TEXT NULL CHECK(file_name IS NULL OR (typeof(file_name)='text' AND (request_version=2 OR length(CAST(file_name AS BLOB))<=16384))),
            content_type TEXT NULL CHECK(content_type IS NULL OR (typeof(content_type)='text' AND (request_version=2 OR length(CAST(content_type AS BLOB)) BETWEEN 1 AND 16384))),
            prepared_at_utc TEXT NOT NULL CHECK(typeof(prepared_at_utc)='text' AND length(prepared_at_utc) BETWEEN 1 AND 64 AND instr(prepared_at_utc,char(0))=0 AND length(CAST(prepared_at_utc AS BLOB))<=256),
            state TEXT NOT NULL CHECK(typeof(state)='text' AND state IN ('Capturing','Sealed','Committed','Held')),
            terminal_at_utc TEXT NULL CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc)='text' AND length(terminal_at_utc) BETWEEN 1 AND 64 AND instr(terminal_at_utc,char(0))=0 AND length(CAST(terminal_at_utc AS BLOB))<=256)),
            hold_reason TEXT NULL CHECK(hold_reason IS NULL OR (typeof(hold_reason)='text' AND hold_reason IN ('Cancelled','TargetChanged','CaptureIncomplete','PublicationUncertain','EvidenceConflict'))),
            capture_policy_version INTEGER NOT NULL DEFAULT 0 CHECK(typeof(capture_policy_version)='integer' AND capture_policy_version IN (0,1,2)),
            writer_binding_version INTEGER NULL,
            writer_mode INTEGER NULL,
            writer_key_configuration TEXT NULL,
            CHECK((request_version=1 AND capture_policy_version IN (0,1) AND writer_binding_version IS NULL AND writer_mode IS NULL AND writer_key_configuration IS NULL) OR
                (request_version=2 AND capture_policy_version=2 AND typeof(writer_binding_version)='integer' AND writer_binding_version=2 AND typeof(writer_mode)='integer' AND ((writer_mode=0 AND writer_key_configuration IS NULL) OR (writer_mode=2 AND typeof(writer_key_configuration)='text' AND length(writer_key_configuration)>0 AND instr(writer_key_configuration,char(0))=0)))),
            CHECK((kind='RawMime' AND file_name IS NULL AND content_type IS NULL) OR
                (kind='Attachment' AND file_name IS NOT NULL AND content_type IS NOT NULL)),
            CHECK((state IN ('Capturing','Sealed') AND terminal_at_utc IS NULL AND hold_reason IS NULL) OR
                (state='Committed' AND terminal_at_utc IS NOT NULL AND hold_reason IS NULL) OR
                (state='Held' AND terminal_at_utc IS NOT NULL AND hold_reason IS NOT NULL))
        ) WITHOUT ROWID;

        CREATE TABLE generic_blob_publication_plans (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            plaintext_length INTEGER NOT NULL CHECK(typeof(plaintext_length)='integer' AND plaintext_length>=0),
            plaintext_sha256 TEXT NOT NULL CHECK(typeof(plaintext_sha256)='text' AND length(plaintext_sha256)=64 AND instr(plaintext_sha256,char(0))=0 AND plaintext_sha256 NOT GLOB '*[^0-9a-f]*'),
            attachment_id TEXT NULL CHECK(attachment_id IS NULL OR (typeof(attachment_id)='text' AND length(attachment_id) BETWEEN 1 AND 8192 AND instr(attachment_id,char(0))=0 AND length(CAST(attachment_id AS BLOB))<=32768)),
            sealed_at_utc TEXT NOT NULL CHECK(typeof(sealed_at_utc)='text' AND length(sealed_at_utc) BETWEEN 1 AND 64 AND instr(sealed_at_utc,char(0))=0 AND length(CAST(sealed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        CREATE TABLE generic_blob_publication_witnesses (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            witness_version INTEGER NOT NULL CHECK(typeof(witness_version)='integer' AND witness_version IN (1,2)),
            storage_binding_sha256 TEXT NOT NULL CHECK(typeof(storage_binding_sha256)='text' AND length(storage_binding_sha256)=64 AND instr(storage_binding_sha256,char(0))=0 AND storage_binding_sha256 NOT GLOB '*[^0-9a-f]*'),
            native_object_sha256 TEXT NOT NULL CHECK(typeof(native_object_sha256)='text' AND length(native_object_sha256)=64 AND instr(native_object_sha256,char(0))=0 AND native_object_sha256 NOT GLOB '*[^0-9a-f]*'),
            observed_at_utc TEXT NOT NULL CHECK(typeof(observed_at_utc)='text' AND length(observed_at_utc) BETWEEN 1 AND 64 AND instr(observed_at_utc,char(0))=0 AND length(CAST(observed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        CREATE TABLE generic_blob_capture_attempts (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256)='text' AND length(request_sha256)=64 AND instr(request_sha256,char(0))=0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            publication_token TEXT NOT NULL CHECK(typeof(publication_token)='text' AND length(publication_token)=32 AND instr(publication_token,char(0))=0 AND publication_token NOT GLOB '*[^0-9a-f]*'),
            target_witness_sha256 TEXT NOT NULL CHECK(typeof(target_witness_sha256)='text' AND length(target_witness_sha256)=64 AND instr(target_witness_sha256,char(0))=0 AND target_witness_sha256 NOT GLOB '*[^0-9a-f]*'),
            capture_policy_version INTEGER NOT NULL CHECK(typeof(capture_policy_version)='integer' AND capture_policy_version IN (1,2)),
            attempt_token TEXT NOT NULL UNIQUE CHECK(typeof(attempt_token)='text' AND length(attempt_token)=32 AND instr(attempt_token,char(0))=0 AND attempt_token NOT GLOB '*[^0-9a-f]*' AND attempt_token IS NOT '00000000000000000000000000000000'),
            claimed_at_utc TEXT NOT NULL CHECK(typeof(claimed_at_utc)='text' AND length(claimed_at_utc) BETWEEN 1 AND 64 AND instr(claimed_at_utc,char(0))=0 AND length(CAST(claimed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;

        INSERT INTO generic_blob_publications SELECT *,NULL,NULL,NULL FROM generic_blob_publications_v97_original;

        INSERT INTO generic_blob_publication_plans SELECT * FROM generic_blob_publication_plans_v97_original;

        INSERT INTO generic_blob_publication_witnesses SELECT * FROM generic_blob_publication_witnesses_v97_original;

        INSERT INTO generic_blob_capture_attempts SELECT * FROM generic_blob_capture_attempts_v97_original;

        DROP TABLE generic_blob_capture_attempts_v97_original;

        DROP TABLE generic_blob_publication_witnesses_v97_original;

        DROP TABLE generic_blob_publication_plans_v97_original;

        DROP TABLE generic_blob_publications_v97_original;

        CREATE INDEX ix_generic_blob_publications_account_operation ON generic_blob_publications(account_id,operation_id);

        CREATE INDEX ix_generic_blob_publications_message ON generic_blob_publications(message_id);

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
            OR NEW.writer_binding_version IS NOT OLD.writer_binding_version OR NEW.writer_mode IS NOT OLD.writer_mode
            OR NEW.writer_key_configuration IS NOT OLD.writer_key_configuration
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
                AND h.state='Capturing' AND (h.request_version=2 OR NEW.plaintext_length<=h.maximum_plaintext_bytes)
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
                ON p.operation_id=h.operation_id WHERE h.operation_id IS NEW.operation_id AND h.state='Sealed' AND NEW.witness_version=h.request_version)
        BEGIN SELECT RAISE(ABORT,'Generic blob witness requires its complete original sealed plan.'); END;

        CREATE TRIGGER generic_blob_publication_witnesses_no_update BEFORE UPDATE ON generic_blob_publication_witnesses
        BEGIN SELECT RAISE(ABORT,'Generic blob witness assertions are immutable.'); END;

        CREATE TRIGGER generic_blob_publication_witnesses_no_delete BEFORE DELETE ON generic_blob_publication_witnesses
        BEGIN SELECT RAISE(ABORT,'Generic blob witness assertions must be retained.'); END;

        CREATE TRIGGER generic_blob_capture_policy_immutable BEFORE UPDATE OF capture_policy_version ON generic_blob_publications
        WHEN NEW.capture_policy_version IS NOT OLD.capture_policy_version
        BEGIN SELECT RAISE(ABORT,'Generic blob capture policy cannot be upgraded or rewritten.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_insert_guard BEFORE INSERT ON generic_blob_capture_attempts
        WHEN EXISTS(SELECT 1 FROM generic_blob_capture_attempts WHERE operation_id IS NEW.operation_id OR attempt_token IS NEW.attempt_token)
            OR NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN generic_blob_target_admissions a
                ON a.operation_id=h.operation_id AND a.account_id=h.account_id AND a.message_id=h.message_id
                    AND a.target_witness_sha256=h.target_witness_sha256 AND a.admitted_at_utc=h.prepared_at_utc
                WHERE h.operation_id IS NEW.operation_id AND h.account_id IS NEW.account_id AND h.message_id IS NEW.message_id
                    AND h.request_sha256 IS NEW.request_sha256 AND h.publication_token IS NEW.publication_token
                    AND h.target_witness_sha256 IS NEW.target_witness_sha256
                    AND h.capture_policy_version IN (1,2) AND NEW.capture_policy_version=h.capture_policy_version AND h.state='Capturing' AND a.is_current=1)
            OR EXISTS(SELECT 1 FROM generic_blob_publication_plans WHERE operation_id IS NEW.operation_id)
            OR EXISTS(SELECT 1 FROM generic_blob_publication_witnesses WHERE operation_id IS NEW.operation_id)
        BEGIN SELECT RAISE(ABORT,'Generic blob capture requires its unclaimed supported current original intent.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_no_update BEFORE UPDATE ON generic_blob_capture_attempts
        BEGIN SELECT RAISE(ABORT,'Generic blob capture attempts cannot be rewritten or renewed.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_no_delete BEFORE DELETE ON generic_blob_capture_attempts
        BEGIN SELECT RAISE(ABORT,'Generic blob capture attempt history must be retained.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_plan_guard BEFORE INSERT ON generic_blob_publication_plans
        WHEN EXISTS(SELECT 1 FROM generic_blob_publications h WHERE h.operation_id IS NEW.operation_id
                AND h.capture_policy_version IN (1,2))
            AND NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN generic_blob_capture_attempts a
                ON a.operation_id=h.operation_id AND a.account_id=h.account_id AND a.message_id=h.message_id
                    AND a.request_sha256=h.request_sha256 AND a.publication_token=h.publication_token
                    AND a.target_witness_sha256=h.target_witness_sha256 AND a.capture_policy_version=h.capture_policy_version
                WHERE h.operation_id IS NEW.operation_id AND h.capture_policy_version IN (1,2))
        BEGIN SELECT RAISE(ABORT,'Generic blob plan requires its original capture attempt.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_seal_guard BEFORE UPDATE OF state ON generic_blob_publications
        WHEN NEW.state='Sealed' AND NEW.capture_policy_version IN (1,2) AND NOT EXISTS(
            SELECT 1 FROM generic_blob_capture_attempts a WHERE a.operation_id IS OLD.operation_id
                AND a.account_id IS OLD.account_id AND a.message_id IS OLD.message_id
                AND a.request_sha256 IS OLD.request_sha256 AND a.publication_token IS OLD.publication_token
                AND a.target_witness_sha256 IS OLD.target_witness_sha256 AND a.capture_policy_version=OLD.capture_policy_version)
        BEGIN SELECT RAISE(ABORT,'Generic blob sealing requires its original capture attempt.'); END;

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
        """;
}
