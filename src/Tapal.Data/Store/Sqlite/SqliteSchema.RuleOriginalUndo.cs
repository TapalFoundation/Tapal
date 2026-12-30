namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Root reserved this append-only slot. The old 0095/0096 bodies stay exact.
    public const string RuleOriginalUndoMigrationId = "0097_rule_original_undo";
    public const string RuleOriginalUndoMigrationSql = """
        CREATE TABLE rule_original_undos (
            undo_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(undo_id) = 'text' AND
                length(undo_id) = 32 AND length(CAST(undo_id AS BLOB)) = 32 AND undo_id NOT GLOB '*[^0-9a-f]*'),
            source_execution_id TEXT NOT NULL COLLATE BINARY REFERENCES rule_original_executions(execution_id) ON DELETE RESTRICT
                CHECK(typeof(source_execution_id) = 'text' AND length(CAST(source_execution_id AS BLOB)) = 32 AND source_execution_id NOT GLOB '*[^0-9a-f]*'),
            prior_held_undo_id TEXT COLLATE BINARY UNIQUE REFERENCES rule_original_undos(undo_id) ON DELETE RESTRICT
                CHECK(prior_held_undo_id IS NULL OR (typeof(prior_held_undo_id) = 'text' AND length(CAST(prior_held_undo_id AS BLOB)) = 32 AND prior_held_undo_id NOT GLOB '*[^0-9a-f]*')),
            database_epoch TEXT NOT NULL COLLATE BINARY REFERENCES rule_original_journal_identity(database_epoch) ON DELETE RESTRICT
                CHECK(typeof(database_epoch) = 'text' AND length(CAST(database_epoch AS BLOB)) = 32 AND database_epoch NOT GLOB '*[^0-9a-f]*'),
            profile_fingerprint TEXT NOT NULL COLLATE BINARY CHECK(typeof(profile_fingerprint) = 'text' AND
                length(CAST(profile_fingerprint AS BLOB)) = 64 AND profile_fingerprint NOT GLOB '*[^0-9a-f]*'),
            undo_sha256 TEXT NOT NULL COLLATE BINARY CHECK(typeof(undo_sha256) = 'text' AND
                length(CAST(undo_sha256 AS BLOB)) = 64 AND undo_sha256 NOT GLOB '*[^0-9a-f]*'),
            undo_bytes BLOB NOT NULL CHECK(typeof(undo_bytes) = 'blob' AND length(undo_bytes) BETWEEN 1 AND 1048576),
            move_group_count INTEGER NOT NULL CHECK(typeof(move_group_count) = 'integer' AND move_group_count BETWEEN 1 AND 256),
            reservation_revision INTEGER NOT NULL UNIQUE CHECK(typeof(reservation_revision) = 'integer' AND reservation_revision > 0),
            terminal_revision INTEGER UNIQUE CHECK(terminal_revision IS NULL OR (typeof(terminal_revision) = 'integer' AND terminal_revision > reservation_revision)),
            state TEXT NOT NULL COLLATE BINARY CHECK(typeof(state) = 'text' AND state IN ('pending','held','acknowledged')),
            receipt_sha256 TEXT COLLATE BINARY CHECK(receipt_sha256 IS NULL OR (typeof(receipt_sha256) = 'text' AND
                length(CAST(receipt_sha256 AS BLOB)) = 64 AND receipt_sha256 NOT GLOB '*[^0-9a-f]*')),
            receipt_bytes BLOB CHECK(receipt_bytes IS NULL OR (typeof(receipt_bytes) = 'blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)),
            held_reason TEXT CHECK(held_reason IS NULL OR (typeof(held_reason) = 'text' AND length(CAST(held_reason AS BLOB)) BETWEEN 1 AND 8192 AND instr(held_reason,char(0)) = 0)),
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc) = 'text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64 AND instr(created_at_utc,char(0)) = 0),
            terminal_at_utc TEXT CHECK(terminal_at_utc IS NULL OR (typeof(terminal_at_utc) = 'text' AND length(CAST(terminal_at_utc AS BLOB)) BETWEEN 1 AND 64 AND instr(terminal_at_utc,char(0)) = 0)),
            CHECK(undo_id <> source_execution_id AND (prior_held_undo_id IS NULL OR prior_held_undo_id <> undo_id)),
            CHECK((state = 'pending' AND terminal_revision IS NULL AND terminal_at_utc IS NULL AND receipt_bytes IS NULL AND receipt_sha256 IS NULL AND held_reason IS NULL) OR
                (state = 'held' AND terminal_revision IS NOT NULL AND terminal_at_utc IS NOT NULL AND receipt_bytes IS NULL AND receipt_sha256 IS NULL AND held_reason IS NOT NULL) OR
                (state = 'acknowledged' AND terminal_revision IS NOT NULL AND terminal_at_utc IS NOT NULL AND receipt_bytes IS NOT NULL AND receipt_sha256 IS NOT NULL AND held_reason IS NULL))
        ) WITHOUT ROWID;
        -- Known Held retries are separate explicit append-only attempts. All
        -- unresolved or acknowledged attempts fence the source against replay.
        CREATE UNIQUE INDEX rule_original_undo_source_fence ON rule_original_undos(source_execution_id)
            WHERE state IN ('pending','acknowledged');
        CREATE TRIGGER rule_original_undo_insert_guard BEFORE INSERT ON rule_original_undos
        WHEN EXISTS(SELECT 1 FROM rule_original_executions WHERE execution_id = NEW.undo_id) OR
             EXISTS(SELECT 1 FROM rule_original_preview_captures WHERE execution_id = NEW.undo_id) OR
             ((SELECT COUNT(*) FROM rule_original_executions) + (SELECT COUNT(*) FROM rule_original_preview_captures) + (SELECT COUNT(*) FROM rule_original_undos)) >= 1024 OR
             NOT EXISTS(SELECT 1 FROM rule_original_executions WHERE execution_id = NEW.source_execution_id AND state = 'acknowledged' AND database_epoch = NEW.database_epoch AND profile_fingerprint = NEW.profile_fingerprint) OR
             NEW.reservation_revision <> (SELECT head_revision + 1 FROM rule_original_journal_identity WHERE singleton = 1) OR
             (NEW.prior_held_undo_id IS NULL AND EXISTS(SELECT 1 FROM rule_original_undos WHERE source_execution_id = NEW.source_execution_id)) OR
             (NEW.prior_held_undo_id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM rule_original_undos AS prior WHERE prior.undo_id = NEW.prior_held_undo_id AND prior.source_execution_id = NEW.source_execution_id AND prior.state = 'held' AND prior.terminal_revision = (SELECT MAX(terminal_revision) FROM rule_original_undos WHERE source_execution_id = NEW.source_execution_id)))
        BEGIN SELECT RAISE(ABORT,'Original Rules Undo identity, source or complete history is held.'); END;
        CREATE TRIGGER rule_original_undo_immutable BEFORE UPDATE ON rule_original_undos
        WHEN OLD.state <> 'pending' OR NEW.state NOT IN ('held','acknowledged') OR
            NEW.undo_id IS NOT OLD.undo_id OR NEW.source_execution_id IS NOT OLD.source_execution_id OR
            NEW.prior_held_undo_id IS NOT OLD.prior_held_undo_id OR NEW.database_epoch IS NOT OLD.database_epoch OR
            NEW.profile_fingerprint IS NOT OLD.profile_fingerprint OR NEW.undo_sha256 IS NOT OLD.undo_sha256 OR
            NEW.undo_bytes IS NOT OLD.undo_bytes OR NEW.move_group_count IS NOT OLD.move_group_count OR
            NEW.reservation_revision IS NOT OLD.reservation_revision OR NEW.created_at_utc IS NOT OLD.created_at_utc OR
            NEW.terminal_revision <> (SELECT head_revision + 1 FROM rule_original_journal_identity WHERE singleton = 1)
        BEGIN SELECT RAISE(ABORT,'Original Rules Undo history is immutable.'); END;
        CREATE TRIGGER rule_original_undo_no_delete BEFORE DELETE ON rule_original_undos
        BEGIN SELECT RAISE(ABORT,'Original Rules Undo history cannot be silently deleted.'); END;
        CREATE TRIGGER rule_original_undo_head_insert AFTER INSERT ON rule_original_undos
        BEGIN UPDATE rule_original_journal_identity SET head_revision = head_revision + 1 WHERE singleton = 1; END;
        CREATE TRIGGER rule_original_undo_head_terminal AFTER UPDATE OF state ON rule_original_undos
        BEGIN UPDATE rule_original_journal_identity SET head_revision = head_revision + 1 WHERE singleton = 1; END;
        CREATE TRIGGER rule_original_undo_guard_legacy BEFORE INSERT ON rule_original_executions
        WHEN EXISTS(SELECT 1 FROM rule_original_undos WHERE undo_id = NEW.execution_id) OR
            ((SELECT COUNT(*) FROM rule_original_executions) + (SELECT COUNT(*) FROM rule_original_preview_captures) + (SELECT COUNT(*) FROM rule_original_undos)) >= 1024
        BEGIN SELECT RAISE(ABORT,'Original Rules complete history capacity is held.'); END;
        CREATE TRIGGER rule_original_undo_guard_capture BEFORE INSERT ON rule_original_preview_captures
        WHEN EXISTS(SELECT 1 FROM rule_original_undos WHERE undo_id = NEW.execution_id) OR
            ((SELECT COUNT(*) FROM rule_original_executions) + (SELECT COUNT(*) FROM rule_original_preview_captures) + (SELECT COUNT(*) FROM rule_original_undos)) >= 1024
        BEGIN SELECT RAISE(ABORT,'Original Rules complete history capacity is held.'); END;
        """;
}
