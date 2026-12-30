namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // 0094 is the separately reserved message-placement migration. This
    // append-only slot is dormant until a reviewed whole-Apply producer exists.
    public const string RuleOriginalExecutionJournalMigrationId =
        "0095_rule_original_execution_journal";

    public const string RuleOriginalExecutionJournalMigrationSql = """
        CREATE TABLE rule_original_journal_identity (
            singleton INTEGER NOT NULL PRIMARY KEY CHECK(singleton = 1),
            database_epoch TEXT NOT NULL UNIQUE CHECK(
                typeof(database_epoch) = 'text' AND length(database_epoch) = 32 AND
                length(CAST(database_epoch AS BLOB)) = 32 AND
                instr(database_epoch, char(0)) = 0 AND
                database_epoch NOT GLOB '*[^0-9a-f]*'),
            head_revision INTEGER NOT NULL CHECK(
                typeof(head_revision) = 'integer' AND head_revision >= 0)
        ) WITHOUT ROWID;
        INSERT INTO rule_original_journal_identity(singleton, database_epoch, head_revision)
        VALUES(1, lower(hex(randomblob(16))), 0);

        -- One row contains the complete immutable original roster as a bounded
        -- canonical private blob. A pending reservation commits before any
        -- effect; the later whole-Apply effect transaction changes only its
        -- terminal fields while atomically applying all local/queue changes.
        CREATE TABLE rule_original_executions (
            execution_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(
                typeof(execution_id) = 'text' AND length(execution_id) = 32 AND
                length(CAST(execution_id AS BLOB)) = 32 AND
                instr(execution_id, char(0)) = 0 AND
                execution_id NOT GLOB '*[^0-9a-f]*'),
            database_epoch TEXT NOT NULL COLLATE BINARY REFERENCES
                rule_original_journal_identity(database_epoch) ON DELETE RESTRICT CHECK(
                typeof(database_epoch) = 'text' AND length(database_epoch) = 32 AND
                length(CAST(database_epoch AS BLOB)) = 32 AND
                instr(database_epoch, char(0)) = 0 AND
                database_epoch NOT GLOB '*[^0-9a-f]*'),
            profile_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(profile_fingerprint) = 'text' AND length(profile_fingerprint) = 64 AND
                length(CAST(profile_fingerprint AS BLOB)) = 64 AND
                instr(profile_fingerprint, char(0)) = 0 AND
                profile_fingerprint NOT GLOB '*[^0-9a-f]*'),
            request_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(request_fingerprint) = 'text' AND length(request_fingerprint) = 64 AND
                length(CAST(request_fingerprint AS BLOB)) = 64 AND
                instr(request_fingerprint, char(0)) = 0 AND
                request_fingerprint NOT GLOB '*[^0-9a-f]*'),
            roster_sha256 TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(roster_sha256) = 'text' AND length(roster_sha256) = 64 AND
                length(CAST(roster_sha256 AS BLOB)) = 64 AND
                instr(roster_sha256, char(0)) = 0 AND
                roster_sha256 NOT GLOB '*[^0-9a-f]*'),
            roster_bytes BLOB NOT NULL CHECK(
                typeof(roster_bytes) = 'blob' AND length(roster_bytes) BETWEEN 1 AND 1048576),
            group_count INTEGER NOT NULL CHECK(
                typeof(group_count) = 'integer' AND group_count BETWEEN 1 AND 256),
            action_count INTEGER NOT NULL CHECK(
                typeof(action_count) = 'integer' AND action_count BETWEEN 1 AND 4096),
            state TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(state) = 'text' AND
                length(CAST(state AS BLOB)) BETWEEN 4 AND 12 AND
                instr(state, char(0)) = 0 AND
                state IN ('pending', 'acknowledged', 'held')),
            receipt_sha256 TEXT COLLATE BINARY CHECK(
                receipt_sha256 IS NULL OR
                (typeof(receipt_sha256) = 'text' AND length(receipt_sha256) = 64 AND
                 length(CAST(receipt_sha256 AS BLOB)) = 64 AND
                 instr(receipt_sha256, char(0)) = 0 AND
                 receipt_sha256 NOT GLOB '*[^0-9a-f]*')),
            receipt_bytes BLOB CHECK(
                receipt_bytes IS NULL OR
                (typeof(receipt_bytes) = 'blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)),
            created_at_utc TEXT NOT NULL CHECK(
                typeof(created_at_utc) = 'text' AND
                length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64 AND
                instr(created_at_utc, char(0)) = 0),
            terminal_at_utc TEXT CHECK(
                terminal_at_utc IS NULL OR
                (typeof(terminal_at_utc) = 'text' AND
                 length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND
                 instr(terminal_at_utc, char(0)) = 0)),
            CHECK(
                (state = 'pending' AND receipt_sha256 IS NULL AND receipt_bytes IS NULL
                    AND terminal_at_utc IS NULL) OR
                (state = 'held' AND receipt_sha256 IS NULL AND receipt_bytes IS NULL
                    AND terminal_at_utc IS NOT NULL) OR
                (state = 'acknowledged' AND receipt_sha256 IS NOT NULL
                    AND receipt_bytes IS NOT NULL AND terminal_at_utc IS NOT NULL))
        ) WITHOUT ROWID;

        -- REPLACE may remove a conflicting row without firing DELETE triggers
        -- when recursive triggers are disabled. Refuse the duplicate before
        -- conflict handling so an original execution ID cannot be replaced.
        CREATE TRIGGER rule_original_execution_no_replace
        BEFORE INSERT ON rule_original_executions
        WHEN EXISTS(SELECT 1 FROM rule_original_executions
                    WHERE execution_id = NEW.execution_id)
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules execution ID already exists.');
        END;

        -- No implicit eviction. A full journal refuses another execution;
        -- retention/backup policy must be reviewed before any explicit removal.
        CREATE TRIGGER rule_original_execution_capacity
        BEFORE INSERT ON rule_original_executions
        WHEN (SELECT COUNT(*) FROM rule_original_executions) >= 1024
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules execution journal is full.');
        END;
        CREATE TRIGGER rule_original_execution_immutable
        BEFORE UPDATE ON rule_original_executions
        WHEN OLD.state <> 'pending' OR NEW.state NOT IN ('acknowledged', 'held') OR
             NEW.execution_id IS NOT OLD.execution_id OR
             NEW.database_epoch IS NOT OLD.database_epoch OR
             NEW.profile_fingerprint IS NOT OLD.profile_fingerprint OR
             NEW.request_fingerprint IS NOT OLD.request_fingerprint OR
             NEW.roster_sha256 IS NOT OLD.roster_sha256 OR
             NEW.roster_bytes IS NOT OLD.roster_bytes OR
             NEW.group_count IS NOT OLD.group_count OR
             NEW.action_count IS NOT OLD.action_count OR
             NEW.created_at_utc IS NOT OLD.created_at_utc
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules execution roster is immutable.');
        END;
        CREATE TRIGGER rule_original_execution_no_delete
        BEFORE DELETE ON rule_original_executions
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules execution history cannot be silently deleted.');
        END;
        CREATE TRIGGER rule_original_execution_head_insert
        AFTER INSERT ON rule_original_executions
        BEGIN
            UPDATE rule_original_journal_identity
            SET head_revision = head_revision + 1 WHERE singleton = 1;
        END;
        CREATE TRIGGER rule_original_execution_head_terminal
        AFTER UPDATE OF state ON rule_original_executions
        BEGIN
            UPDATE rule_original_journal_identity
            SET head_revision = head_revision + 1 WHERE singleton = 1;
        END;
        """;
}
