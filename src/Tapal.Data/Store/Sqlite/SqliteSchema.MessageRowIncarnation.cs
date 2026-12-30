namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string MessageRowIncarnationMigrationId = "0084_message_row_incarnation";

    // Existing rows receive a new observation generation, not an inferred
    // historical creation identity. Sidecar triggers avoid updating messages
    // merely to issue a token: other message triggers depend on update order.
    public const string MessageRowIncarnationMigrationSql = """
        CREATE TABLE message_row_incarnations (
            message_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(message_id) = 'text'),
            incarnation TEXT NOT NULL UNIQUE CHECK(
                typeof(incarnation) = 'text' AND length(incarnation) = 32 AND
                length(CAST(incarnation AS BLOB)) = 32 AND instr(incarnation, char(0)) = 0 AND
                incarnation NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;

        INSERT INTO message_row_incarnations(message_id, incarnation)
        SELECT id, lower(hex(randomblob(16))) FROM messages;

        -- This fires only for an actual INSERT, not an UPSERT UPDATE branch.
        -- REPLACE may suppress its victim's DELETE trigger. Retire any old
        -- same-ID token explicitly before issuing the new row's generation.
        CREATE TRIGGER message_incarnation_after_insert
        AFTER INSERT ON messages
        BEGIN
            DELETE FROM message_row_incarnations WHERE message_id IS NEW.id;
            INSERT INTO message_row_incarnations(message_id, incarnation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Message insertion did not establish an incarnation.') END;
        END;

        -- Ordinary same-ID, same-account updates preserve the generation.
        -- ID-changing UPDATE OR REPLACE may suppress the destination DELETE
        -- trigger, so retire both old and destination tokens explicitly.
        CREATE TRIGGER message_incarnation_after_update_identity
        AFTER UPDATE OF id, account_id ON messages
        WHEN NEW.id IS NOT OLD.id OR NEW.account_id IS NOT OLD.account_id
        BEGIN
            DELETE FROM message_row_incarnations
            WHERE message_id IS OLD.id OR message_id IS NEW.id;
            INSERT INTO message_row_incarnations(message_id, incarnation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Message identity update did not establish a new incarnation.') END;
        END;

        CREATE TRIGGER message_incarnation_after_delete
        AFTER DELETE ON messages
        BEGIN
            DELETE FROM message_row_incarnations WHERE message_id IS OLD.id;
        END;
        """;
}
