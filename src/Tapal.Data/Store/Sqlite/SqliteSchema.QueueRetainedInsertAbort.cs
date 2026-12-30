namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string QueueRetainedInsertAbortMigrationId = "0075_queue_retained_insert_abort";

    // Migration 0074's IGNORE stopped a same-ID replacement, but it did not
    // roll back side effects of earlier BEFORE INSERT triggers. ABORT restores
    // statement atomicity for a duplicate retained queue ID, including with
    // INSERT OR REPLACE and ON CONFLICT DO NOTHING writers.
    public const string QueueRetainedInsertAbortMigrationSql = """
        DROP TRIGGER queue_retained_id_insert_guard;

        CREATE TRIGGER queue_retained_id_insert_guard
        BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM operation_queue AS retained
            WHERE retained.id COLLATE BINARY = NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'A retained queue ID cannot be replaced.'); END;
        """;
}
