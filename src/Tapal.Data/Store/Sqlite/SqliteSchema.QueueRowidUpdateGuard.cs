namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string QueueRowidUpdateGuardMigrationId = "0076_queue_rowid_update_guard";

    // The 0074 ID guard does not stop UPDATE OR REPLACE from moving a queue
    // row onto another row's hidden rowid while keeping its own ID unchanged.
    // OLD and NEW rowid are defined for UPDATE; ordinary queue state changes
    // preserve both. ABORT also rolls back earlier trigger effects in the
    // attempted statement before SQLite may delete a replacement victim.
    public const string QueueRowidUpdateGuardMigrationSql = """
        CREATE TRIGGER queue_rowid_update_guard
        BEFORE UPDATE ON operation_queue
        WHEN NEW.rowid IS NOT OLD.rowid
        BEGIN SELECT RAISE(ABORT,'A retained queue rowid cannot be rebound.'); END;
        """;
}
