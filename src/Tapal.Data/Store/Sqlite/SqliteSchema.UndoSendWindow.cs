namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Allocated after the registered 0091 migration for captured Undo Send windows.
    public const string UndoSendWindowMigrationId = "0092_undo_send_window";
    public const string UndoSendWindowMigrationSql = """
        ALTER TABLE operation_queue
          ADD COLUMN undo_window_seconds INTEGER NULL
          CHECK (undo_window_seconds IS NULL OR undo_window_seconds IN (5, 10, 20, 30));
        """;
}
