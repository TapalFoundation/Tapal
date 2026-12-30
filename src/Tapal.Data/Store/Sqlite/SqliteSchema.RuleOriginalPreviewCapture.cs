namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Root reserved this append-only slot after the frozen 0095 catalog.
    // Never edit 0095 or replace an old execution/roster/receipt to add v2 data.
    public const string RuleOriginalPreviewCaptureMigrationId = "0096_rule_original_preview_capture";
    public const string RuleOriginalPreviewCaptureMigrationSql = """
        CREATE TABLE rule_original_preview_captures (
            execution_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(
                typeof(execution_id) = 'text' AND length(execution_id) = 32 AND
                length(CAST(execution_id AS BLOB)) = 32 AND instr(execution_id, char(0)) = 0 AND
                execution_id NOT GLOB '*[^0-9a-f]*'),
            database_epoch TEXT NOT NULL COLLATE BINARY REFERENCES
                rule_original_journal_identity(database_epoch) ON DELETE RESTRICT CHECK(
                typeof(database_epoch) = 'text' AND length(database_epoch) = 32 AND
                length(CAST(database_epoch AS BLOB)) = 32 AND instr(database_epoch, char(0)) = 0 AND
                database_epoch NOT GLOB '*[^0-9a-f]*'),
            profile_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(profile_fingerprint) = 'text' AND length(profile_fingerprint) = 64 AND
                length(CAST(profile_fingerprint AS BLOB)) = 64 AND instr(profile_fingerprint, char(0)) = 0 AND
                profile_fingerprint NOT GLOB '*[^0-9a-f]*'),
            request_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(request_fingerprint) = 'text' AND length(request_fingerprint) = 64 AND
                length(CAST(request_fingerprint AS BLOB)) = 64 AND instr(request_fingerprint, char(0)) = 0 AND
                request_fingerprint NOT GLOB '*[^0-9a-f]*'),
            format_version INTEGER NOT NULL CHECK(typeof(format_version) = 'integer' AND format_version = 2),
            capture_sha256 TEXT NOT NULL COLLATE BINARY CHECK(
                typeof(capture_sha256) = 'text' AND length(capture_sha256) = 64 AND
                length(CAST(capture_sha256 AS BLOB)) = 64 AND instr(capture_sha256, char(0)) = 0 AND
                capture_sha256 NOT GLOB '*[^0-9a-f]*'),
            capture_bytes BLOB NOT NULL CHECK(typeof(capture_bytes) = 'blob' AND
                length(capture_bytes) BETWEEN 1 AND 1048576),
            group_count INTEGER NOT NULL CHECK(typeof(group_count) = 'integer' AND group_count BETWEEN 0 AND 256),
            action_count INTEGER NOT NULL CHECK(typeof(action_count) = 'integer' AND action_count BETWEEN 0 AND 4096),
            disposition INTEGER NOT NULL CHECK(typeof(disposition) = 'integer' AND disposition IN (0, 1)),
            state TEXT NOT NULL COLLATE BINARY CHECK(typeof(state) = 'text' AND state IN ('pending', 'held')),
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc) = 'text' AND
                length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64 AND instr(created_at_utc, char(0)) = 0),
            terminal_at_utc TEXT CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc) = 'text' AND
                length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND instr(terminal_at_utc, char(0)) = 0)),
            CHECK((state = 'pending' AND terminal_at_utc IS NULL) OR
                (state = 'held' AND terminal_at_utc IS NOT NULL))
        ) WITHOUT ROWID;

        -- IDs and the 1024 history maximum are common to both formats. The old
        -- table/SQL/triggers remain byte-exact; these additional guards cover it.
        CREATE TRIGGER rule_original_capture_guard_legacy_insert
        BEFORE INSERT ON rule_original_executions
        WHEN EXISTS(SELECT 1 FROM rule_original_preview_captures WHERE execution_id = NEW.execution_id) OR
            ((SELECT COUNT(*) FROM rule_original_executions) +
             (SELECT COUNT(*) FROM rule_original_preview_captures)) >= 1024
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules identity or complete history capacity is held.');
        END;
        CREATE TRIGGER rule_original_capture_guard_insert
        BEFORE INSERT ON rule_original_preview_captures
        WHEN EXISTS(SELECT 1 FROM rule_original_executions WHERE execution_id = NEW.execution_id) OR
            EXISTS(SELECT 1 FROM rule_original_preview_captures WHERE execution_id = NEW.execution_id) OR
            ((SELECT COUNT(*) FROM rule_original_executions) +
             (SELECT COUNT(*) FROM rule_original_preview_captures)) >= 1024
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules identity or complete history capacity is held.');
        END;
        CREATE TRIGGER rule_original_capture_immutable
        BEFORE UPDATE ON rule_original_preview_captures
        WHEN OLD.state <> 'pending' OR NEW.state <> 'held' OR
            NEW.execution_id IS NOT OLD.execution_id OR NEW.database_epoch IS NOT OLD.database_epoch OR
            NEW.profile_fingerprint IS NOT OLD.profile_fingerprint OR
            NEW.request_fingerprint IS NOT OLD.request_fingerprint OR NEW.format_version IS NOT OLD.format_version OR
            NEW.capture_sha256 IS NOT OLD.capture_sha256 OR NEW.capture_bytes IS NOT OLD.capture_bytes OR
            NEW.group_count IS NOT OLD.group_count OR NEW.action_count IS NOT OLD.action_count OR
            NEW.disposition IS NOT OLD.disposition OR NEW.created_at_utc IS NOT OLD.created_at_utc
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules capture is immutable.');
        END;
        CREATE TRIGGER rule_original_capture_no_delete
        BEFORE DELETE ON rule_original_preview_captures
        BEGIN
            SELECT RAISE(ABORT, 'Original Rules capture history cannot be silently deleted.');
        END;
        CREATE TRIGGER rule_original_capture_head_insert
        AFTER INSERT ON rule_original_preview_captures
        BEGIN
            UPDATE rule_original_journal_identity SET head_revision = head_revision + 1 WHERE singleton = 1;
        END;
        CREATE TRIGGER rule_original_capture_head_terminal
        AFTER UPDATE OF state ON rule_original_preview_captures
        BEGIN
            UPDATE rule_original_journal_identity SET head_revision = head_revision + 1 WHERE singleton = 1;
        END;
        """;
}
