namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ScheduledSendRowInstanceMigrationId = "0077_scheduled_send_row_instance";

    // A scheduled queue ID remains reserved after DELETE. A displayed send
    // must never acquire a new row with the same ID and matching content.
    // Tokens are issued only after a successful INSERT; historical NULL
    // original-due rows remain unclaimable and are not manufactured here.
    public const string ScheduledSendRowInstanceMigrationSql = """
        CREATE TABLE queue_scheduled_row_instances (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY
                CHECK(typeof(id)='text' AND length(id) BETWEEN 1 AND 4096 AND
                      length(CAST(id AS BLOB)) BETWEEN 1 AND 16384 AND
                      instr(id,char(0))=0),
            instance_token BLOB NOT NULL
                CHECK(typeof(instance_token)='blob' AND length(instance_token)=32)
        ) WITHOUT ROWID;

        INSERT INTO queue_scheduled_row_instances (id, instance_token)
        SELECT id, randomblob(32) FROM operation_queue
        WHERE kind='Send' COLLATE BINARY
          AND original_available_at_utc IS NOT NULL
          AND typeof(id)='text' AND length(id) BETWEEN 1 AND 4096
          AND length(CAST(id AS BLOB)) BETWEEN 1 AND 16384
          AND instr(id,char(0))=0;

        CREATE TRIGGER queue_scheduled_instance_valid_id
        BEFORE INSERT ON operation_queue
        WHEN NEW.kind='Send' COLLATE BINARY
          AND NEW.original_available_at_utc IS NOT NULL
          AND (typeof(NEW.id)<>'text' OR length(NEW.id) NOT BETWEEN 1 AND 4096 OR
               length(CAST(NEW.id AS BLOB)) NOT BETWEEN 1 AND 16384 OR
               instr(NEW.id,char(0))<>0)
        BEGIN SELECT RAISE(ABORT,'A scheduled queue ID must be bounded text'); END;

        CREATE TRIGGER queue_scheduled_instance_no_reuse
        BEFORE INSERT ON operation_queue
        WHEN EXISTS(SELECT 1 FROM queue_scheduled_row_instances prior
            WHERE prior.id=NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'A scheduled queue ID cannot be reused'); END;

        CREATE TRIGGER queue_scheduled_instance_issue
        AFTER INSERT ON operation_queue
        WHEN NEW.kind='Send' COLLATE BINARY AND NEW.original_available_at_utc IS NOT NULL
        BEGIN
            INSERT INTO queue_scheduled_row_instances(id,instance_token)
            VALUES(NEW.id,randomblob(32));
        END;

        CREATE TRIGGER queue_scheduled_instance_insert_guard
        BEFORE INSERT ON queue_scheduled_row_instances
        WHEN EXISTS(SELECT 1 FROM queue_scheduled_row_instances prior
            WHERE prior.id=NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'A scheduled queue instance cannot be replaced'); END;

        CREATE TRIGGER queue_scheduled_instance_update_guard
        BEFORE UPDATE ON queue_scheduled_row_instances
        BEGIN SELECT RAISE(ABORT,'A scheduled queue instance cannot change'); END;

        CREATE TRIGGER queue_scheduled_instance_delete_guard
        BEFORE DELETE ON queue_scheduled_row_instances
        BEGIN SELECT RAISE(ABORT,'A scheduled queue instance cannot be deleted'); END;
        """;
}
