namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string QueueRetainedInsertGuardMigrationId = "0074_queue_retained_insert_guard";

    // A conflict-replace writer can delete an earlier row without invoking its
    // DELETE trigger when recursive_triggers is disabled. Ignore an existing ID
    // before SQLite reaches that replacement path. Every managed INSERT must
    // check one affected row; a zero result is never an admission.
    public const string QueueRetainedInsertGuardMigrationSql = """
        CREATE TRIGGER queue_retained_id_insert_guard
        BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM operation_queue AS retained
            WHERE retained.id COLLATE BINARY = NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(IGNORE); END;

        CREATE TRIGGER queue_retained_id_update_guard
        BEFORE UPDATE OF id ON operation_queue
        WHEN OLD.id IS NOT NEW.id
        BEGIN SELECT RAISE(ABORT,'A retained queue ID cannot be rebound.'); END;
        """;
}
