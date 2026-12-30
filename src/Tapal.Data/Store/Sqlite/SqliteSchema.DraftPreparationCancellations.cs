namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string DraftPreparationCancellationsMigrationId = "0044_draft_preparation_cancellations";

    // A cancellation before the first publication plan has no private blob
    // namespace or live-scope witness. This table permanently reserves the
    // original operation/message identity without pretending a plan existed.
    // The command must compare the complete original request before inserting
    // or acknowledging a row. No row is a filesystem-reclamation authority.
    public const string DraftPreparationCancellationsMigrationSql = """
        CREATE TABLE draft_preparation_cancellations (
            operation_id TEXT NOT NULL CHECK(typeof(operation_id) = 'text' AND length(operation_id) BETWEEN 1 AND 4096 AND instr(operation_id, char(0)) = 0 AND length(CAST(operation_id AS BLOB)) <= 16384) PRIMARY KEY,
            message_id TEXT NOT NULL CHECK(typeof(message_id) = 'text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id, char(0)) = 0 AND length(CAST(message_id AS BLOB)) <= 16384) UNIQUE,
            account_id TEXT NOT NULL CHECK(typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id, char(0)) = 0 AND length(CAST(account_id AS BLOB)) <= 16384),
            folder_id TEXT NOT NULL CHECK(typeof(folder_id) = 'text' AND length(folder_id) BETWEEN 1 AND 4096 AND instr(folder_id, char(0)) = 0 AND length(CAST(folder_id AS BLOB)) <= 16384),
            request_version INTEGER NOT NULL CHECK(typeof(request_version) = 'integer' AND request_version = 1),
            request_sha256 TEXT NOT NULL CHECK(typeof(request_sha256) = 'text' AND length(request_sha256) = 64 AND instr(request_sha256, char(0)) = 0 AND request_sha256 NOT GLOB '*[^0-9a-f]*'),
            serialized_payload_bytes INTEGER NOT NULL CHECK(typeof(serialized_payload_bytes) = 'integer' AND serialized_payload_bytes BETWEEN 1 AND 67108864),
            drafts_provider_path TEXT NOT NULL CHECK(typeof(drafts_provider_path) = 'text' AND length(CAST(drafts_provider_path AS BLOB)) BETWEEN 1 AND 16384),
            attachment_count INTEGER NOT NULL CHECK(typeof(attachment_count) = 'integer' AND attachment_count BETWEEN 0 AND 256),
            created_at TEXT NOT NULL CHECK(typeof(created_at) = 'text' AND length(created_at) BETWEEN 1 AND 64 AND instr(created_at, char(0)) = 0 AND length(CAST(created_at AS BLOB)) <= 256),
            available_at TEXT NULL CHECK(available_at IS NULL OR (typeof(available_at) = 'text' AND length(available_at) BETWEEN 1 AND 64 AND instr(available_at, char(0)) = 0 AND length(CAST(available_at AS BLOB)) <= 256)),
            cancelled_at_utc TEXT NOT NULL CHECK(typeof(cancelled_at_utc) = 'text' AND length(cancelled_at_utc) BETWEEN 1 AND 64 AND instr(cancelled_at_utc, char(0)) = 0 AND length(CAST(cancelled_at_utc AS BLOB)) <= 256)
        ) WITHOUT ROWID;

        CREATE INDEX ix_draft_preparation_cancellations_account_operation
            ON draft_preparation_cancellations(account_id, operation_id);

        CREATE TRIGGER draft_preparation_cancellations_insert_guard
        BEFORE INSERT ON draft_preparation_cancellations
        WHEN EXISTS(SELECT 1 FROM draft_preparation_cancellations c
                WHERE c.operation_id IS NEW.operation_id OR c.message_id IS NEW.message_id)
            OR EXISTS(SELECT 1 FROM draft_publications p
                WHERE p.operation_id IS NEW.operation_id OR p.message_id IS NEW.message_id)
            OR EXISTS(SELECT 1 FROM messages m WHERE m.id IS NEW.message_id)
            OR EXISTS(SELECT 1 FROM operation_queue q
                WHERE q.id IS NEW.operation_id OR q.message_id IS NEW.message_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft cancellation identity is already occupied.');
        END;

        CREATE TRIGGER draft_preparation_cancellations_no_update
        BEFORE UPDATE ON draft_preparation_cancellations
        BEGIN
            SELECT RAISE(ABORT, 'Draft cancellation evidence is immutable.');
        END;

        CREATE TRIGGER draft_preparation_cancellations_no_delete
        BEFORE DELETE ON draft_preparation_cancellations
        BEGIN
            SELECT RAISE(ABORT, 'Draft cancellation evidence must be retained.');
        END;

        CREATE TRIGGER draft_cancel_publications_insert
        BEFORE INSERT ON draft_publications
        WHEN EXISTS(SELECT 1 FROM draft_preparation_cancellations c
            WHERE c.operation_id IS NEW.operation_id OR c.message_id IS NEW.message_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft preparation was already cancelled.');
        END;

        -- Older supported local save paths may finish file I/O before inserting
        -- metadata. These guards keep such a writer from resurrecting a fenced
        -- identity. They neither delete already written files nor stop a worker.
        CREATE TRIGGER draft_cancel_messages_insert
        BEFORE INSERT ON messages
        WHEN EXISTS(SELECT 1 FROM draft_preparation_cancellations c WHERE c.message_id IS NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft message identity was cancelled.');
        END;

        CREATE TRIGGER draft_cancel_messages_update_identity
        BEFORE UPDATE OF id ON messages
        WHEN NEW.id IS NOT OLD.id AND
            EXISTS(SELECT 1 FROM draft_preparation_cancellations c WHERE c.message_id IS NEW.id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft message identity was cancelled.');
        END;

        CREATE TRIGGER draft_cancel_queue_insert
        BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM draft_preparation_cancellations c
            WHERE c.operation_id IS NEW.id OR c.message_id IS NEW.message_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft queue identity was cancelled.');
        END;

        CREATE TRIGGER draft_cancel_queue_update_identity
        BEFORE UPDATE OF id, message_id ON operation_queue
        WHEN (NEW.id IS NOT OLD.id OR NEW.message_id IS NOT OLD.message_id) AND
            EXISTS(SELECT 1 FROM draft_preparation_cancellations c
                WHERE c.operation_id IS NEW.id OR c.message_id IS NEW.message_id)
        BEGIN
            SELECT RAISE(ABORT, 'Draft queue identity was cancelled.');
        END;
        """;
}
