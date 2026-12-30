namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MessageFolderPlacementMigrationId = "0094_message_folder_placement";

    // A row incarnation identifies the local message and intentionally survives
    // ordinary updates. This independent token identifies one exact placement:
    // A -> B -> A changes it twice, so an old Undo cannot match today's A.
    public const string MessageFolderPlacementMigrationSql = """
        CREATE TABLE message_folder_placements (
            message_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(message_id) = 'text'),
            generation TEXT NOT NULL UNIQUE CHECK(
                typeof(generation) = 'text' AND length(generation) = 32 AND
                length(CAST(generation AS BLOB)) = 32 AND instr(generation, char(0)) = 0 AND
                generation NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;

        -- Existing mail receives a fresh *current* placement observation;
        -- no historical move or legacy Undo is inferred by this migration.
        INSERT INTO message_folder_placements(message_id, generation)
        SELECT id, lower(hex(randomblob(16))) FROM messages;

        CREATE TRIGGER message_placement_after_insert
        AFTER INSERT ON messages
        BEGIN
            DELETE FROM message_folder_placements WHERE message_id IS NEW.id;
            INSERT INTO message_folder_placements(message_id, generation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Message insertion did not establish a placement.') END;
        END;

        -- UPDATE OR REPLACE may suppress the replaced row's DELETE trigger.
        -- Retire both identity keys before issuing the new placement token.
        CREATE TRIGGER message_placement_after_update
        AFTER UPDATE OF id, account_id, folder_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
             OR NEW.folder_id IS NOT OLD.folder_id
        BEGIN
            DELETE FROM message_folder_placements
            WHERE message_id IS OLD.id OR message_id IS NEW.id;
            INSERT INTO message_folder_placements(message_id, generation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Message update did not establish a placement.') END;
        END;

        CREATE TRIGGER message_placement_after_delete
        AFTER DELETE ON messages
        BEGIN
            DELETE FROM message_folder_placements WHERE message_id IS OLD.id;
        END;
        """;
}
