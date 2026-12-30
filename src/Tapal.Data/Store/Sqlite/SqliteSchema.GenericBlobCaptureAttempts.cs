namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GenericBlobCaptureAttemptsMigrationId = "0048_generic_blob_capture_attempts";

    // Existing headers remain policy zero, even when Capturing/current. There is
    // no backfill or upgrade. Only new preparation explicitly inserts policy one.
    // No capture method, physical ownership, sealing or cleanup is selected here.
    public const string GenericBlobCaptureAttemptsMigrationSql = """
        ALTER TABLE generic_blob_publications ADD COLUMN capture_policy_version INTEGER NOT NULL DEFAULT 0
            CHECK(typeof(capture_policy_version)='integer' AND capture_policy_version IN (0,1));
        CREATE TRIGGER generic_blob_capture_policy_immutable BEFORE UPDATE OF capture_policy_version ON generic_blob_publications
        WHEN NEW.capture_policy_version IS NOT OLD.capture_policy_version
        BEGIN SELECT RAISE(ABORT,'Generic blob capture policy cannot be upgraded or rewritten.'); END;

        CREATE TABLE generic_blob_capture_attempts (
            operation_id TEXT PRIMARY KEY NOT NULL CHECK(typeof(operation_id)='text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id,char(0))=0 AND length(CAST(operation_id AS BLOB))<=16384),
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256)='text' AND length(request_sha256)=64 AND instr(request_sha256,char(0))=0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            publication_token TEXT NOT NULL CHECK(typeof(publication_token)='text' AND length(publication_token)=32 AND instr(publication_token,char(0))=0 AND publication_token NOT GLOB '*[^0-9a-f]*'),
            target_witness_sha256 TEXT NOT NULL CHECK(typeof(target_witness_sha256)='text' AND length(target_witness_sha256)=64 AND instr(target_witness_sha256,char(0))=0 AND target_witness_sha256 NOT GLOB '*[^0-9a-f]*'),
            capture_policy_version INTEGER NOT NULL CHECK(typeof(capture_policy_version)='integer' AND capture_policy_version=1),
            attempt_token TEXT NOT NULL UNIQUE CHECK(typeof(attempt_token)='text' AND length(attempt_token)=32 AND instr(attempt_token,char(0))=0 AND attempt_token NOT GLOB '*[^0-9a-f]*' AND attempt_token IS NOT '00000000000000000000000000000000'),
            claimed_at_utc TEXT NOT NULL CHECK(typeof(claimed_at_utc)='text' AND length(claimed_at_utc) BETWEEN 1 AND 64 AND instr(claimed_at_utc,char(0))=0 AND length(CAST(claimed_at_utc AS BLOB))<=256)
        ) WITHOUT ROWID;
        CREATE TRIGGER generic_blob_capture_attempt_insert_guard BEFORE INSERT ON generic_blob_capture_attempts
        WHEN EXISTS(SELECT 1 FROM generic_blob_capture_attempts WHERE operation_id IS NEW.operation_id OR attempt_token IS NEW.attempt_token)
            OR NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN generic_blob_target_admissions a
                ON a.operation_id=h.operation_id AND a.account_id=h.account_id AND a.message_id=h.message_id
                    AND a.target_witness_sha256=h.target_witness_sha256 AND a.admitted_at_utc=h.prepared_at_utc
                WHERE h.operation_id IS NEW.operation_id AND h.account_id IS NEW.account_id AND h.message_id IS NEW.message_id
                    AND h.request_sha256 IS NEW.request_sha256 AND h.publication_token IS NEW.publication_token
                    AND h.target_witness_sha256 IS NEW.target_witness_sha256
                    AND h.capture_policy_version=1 AND NEW.capture_policy_version=1 AND h.state='Capturing' AND a.is_current=1)
            OR EXISTS(SELECT 1 FROM generic_blob_publication_plans WHERE operation_id IS NEW.operation_id)
            OR EXISTS(SELECT 1 FROM generic_blob_publication_witnesses WHERE operation_id IS NEW.operation_id)
        BEGIN SELECT RAISE(ABORT,'Generic blob capture requires its unclaimed supported current original intent.'); END;
        CREATE TRIGGER generic_blob_capture_attempt_no_update BEFORE UPDATE ON generic_blob_capture_attempts
        BEGIN SELECT RAISE(ABORT,'Generic blob capture attempts cannot be rewritten or renewed.'); END;
        CREATE TRIGGER generic_blob_capture_attempt_no_delete BEFORE DELETE ON generic_blob_capture_attempts
        BEGIN SELECT RAISE(ABORT,'Generic blob capture attempt history must be retained.'); END;

        CREATE TRIGGER generic_blob_capture_attempt_plan_guard BEFORE INSERT ON generic_blob_publication_plans
        WHEN EXISTS(SELECT 1 FROM generic_blob_publications h WHERE h.operation_id IS NEW.operation_id
                AND h.capture_policy_version=1)
            AND NOT EXISTS(SELECT 1 FROM generic_blob_publications h JOIN generic_blob_capture_attempts a
                ON a.operation_id=h.operation_id AND a.account_id=h.account_id AND a.message_id=h.message_id
                    AND a.request_sha256=h.request_sha256 AND a.publication_token=h.publication_token
                    AND a.target_witness_sha256=h.target_witness_sha256 AND a.capture_policy_version=1
                WHERE h.operation_id IS NEW.operation_id AND h.capture_policy_version=1)
        BEGIN SELECT RAISE(ABORT,'Generic blob plan requires its original capture attempt.'); END;

        -- A future sealer cannot bypass one-shot admission for a supported new
        -- request. This is still only SQL consistency, not byte/native authority.
        CREATE TRIGGER generic_blob_capture_attempt_seal_guard BEFORE UPDATE OF state ON generic_blob_publications
        WHEN NEW.state='Sealed' AND NEW.capture_policy_version=1 AND NOT EXISTS(
            SELECT 1 FROM generic_blob_capture_attempts a WHERE a.operation_id IS OLD.operation_id
                AND a.account_id IS OLD.account_id AND a.message_id IS OLD.message_id
                AND a.request_sha256 IS OLD.request_sha256 AND a.publication_token IS OLD.publication_token
                AND a.target_witness_sha256 IS OLD.target_witness_sha256 AND a.capture_policy_version=1)
        BEGIN SELECT RAISE(ABORT,'Generic blob sealing requires its original capture attempt.'); END;
        """;
}
