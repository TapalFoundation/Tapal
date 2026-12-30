namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ScheduledSendOriginalAvailableMigrationId = "0070_scheduled_send_original_available";

    // Existing rows stay NULL: a mutable current retry time cannot prove their
    // original scheduled instant. Only new inserts carry the immutable witness.
    public const string ScheduledSendOriginalAvailableMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN original_available_at_utc TEXT NULL;
        CREATE TRIGGER scheduled_send_original_available_immutable
        BEFORE UPDATE OF original_available_at_utc ON operation_queue
        WHEN NEW.original_available_at_utc IS NOT OLD.original_available_at_utc
        BEGIN
            SELECT RAISE(ABORT, 'The original queued availability cannot change.');
        END;
        """;
}
