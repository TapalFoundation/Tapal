namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ScheduledSendCanonicalIdentityMigrationId = "0078_scheduled_send_canonical_identity";

    // Forward-only amendment: preserve every 0077 sidecar row, including
    // noncanonical historical tombstones. Only newly admitted scheduled Sends
    // may obtain a token, and they must use the bounded canonical identity.
    public const string ScheduledSendCanonicalIdentityMigrationSql = """
        DROP TRIGGER queue_scheduled_instance_valid_id;
        DROP TRIGGER queue_scheduled_instance_issue;

        CREATE TRIGGER queue_scheduled_instance_valid_id
        BEFORE INSERT ON operation_queue
        WHEN NEW.kind='Send' COLLATE BINARY
          AND NEW.original_available_at_utc IS NOT NULL
          AND (typeof(NEW.id)<>'text' OR length(NEW.id)<>37 OR
               length(CAST(NEW.id AS BLOB))<>37 OR
               substr(NEW.id,1,5) COLLATE BINARY <> 'send-' OR
               substr(NEW.id,6,32) GLOB '*[^0-9a-f]*' OR
               substr(NEW.id,6,32) COLLATE BINARY = '00000000000000000000000000000000')
        BEGIN SELECT RAISE(ABORT,'A canonical scheduled queue ID is required'); END;

        CREATE TRIGGER queue_scheduled_instance_issue
        AFTER INSERT ON operation_queue
        WHEN NEW.kind='Send' COLLATE BINARY AND NEW.original_available_at_utc IS NOT NULL
          AND typeof(NEW.id)='text' AND length(NEW.id)=37
          AND length(CAST(NEW.id AS BLOB))=37
          AND substr(NEW.id,1,5) COLLATE BINARY = 'send-'
          AND substr(NEW.id,6,32) NOT GLOB '*[^0-9a-f]*'
          AND substr(NEW.id,6,32) COLLATE BINARY <> '00000000000000000000000000000000'
        BEGIN
            INSERT INTO queue_scheduled_row_instances(id,instance_token)
            VALUES(NEW.id,randomblob(32));
        END;

        CREATE TRIGGER queue_scheduled_instance_canonical_insert
        BEFORE INSERT ON queue_scheduled_row_instances
        WHEN typeof(NEW.id)<>'text' OR length(NEW.id)<>37 OR
             length(CAST(NEW.id AS BLOB))<>37 OR
             substr(NEW.id,1,5) COLLATE BINARY <> 'send-' OR
             substr(NEW.id,6,32) GLOB '*[^0-9a-f]*' OR
             substr(NEW.id,6,32) COLLATE BINARY = '00000000000000000000000000000000'
        BEGIN SELECT RAISE(ABORT,'A canonical scheduled row instance ID is required'); END;
        """;
}
