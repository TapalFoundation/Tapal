namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string AttachmentMemoryWindowMigrationId =
        "0093_attachment_memory_window";

    public const string AttachmentMemoryWindowMigrationSql = """
        -- Existing rows receive an observation token. No historical creation
        -- identity can be inferred for them. INSERT/REPLACE and every UPDATE
        -- issue a new row token, including a same-ID, same-metadata rewrite.
        CREATE TABLE attachment_row_incarnations (
            attachment_id TEXT NOT NULL COLLATE BINARY PRIMARY KEY
                REFERENCES attachments(id) ON UPDATE CASCADE ON DELETE CASCADE
                CHECK(typeof(attachment_id) = 'text'),
            incarnation TEXT NOT NULL UNIQUE CHECK(
                typeof(incarnation) = 'text' AND length(incarnation) = 32 AND
                length(CAST(incarnation AS BLOB)) = 32 AND instr(incarnation, char(0)) = 0 AND
                incarnation NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;

        INSERT INTO attachment_row_incarnations(attachment_id, incarnation)
        SELECT id, lower(hex(randomblob(16))) FROM attachments;

        CREATE TRIGGER attachment_incarnation_after_insert
        AFTER INSERT ON attachments
        BEGIN
            DELETE FROM attachment_row_incarnations WHERE attachment_id IS NEW.id;
            INSERT INTO attachment_row_incarnations(attachment_id, incarnation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Attachment insertion did not establish an incarnation.') END;
        END;

        -- UPDATE OR REPLACE can suppress the destination DELETE trigger. The
        -- old and destination tokens are retired explicitly before issuing the
        -- new row generation, even for an ordinary metadata update.
        CREATE TRIGGER attachment_incarnation_after_update
        AFTER UPDATE ON attachments
        BEGIN
            DELETE FROM attachment_row_incarnations
            WHERE attachment_id IS OLD.id OR attachment_id IS NEW.id;
            INSERT INTO attachment_row_incarnations(attachment_id, incarnation)
            VALUES(NEW.id, lower(hex(randomblob(16))));
            SELECT CASE WHEN changes() != 1
                THEN RAISE(ABORT, 'Attachment update did not establish an incarnation.') END;
        END;

        CREATE TRIGGER attachment_incarnation_after_delete
        AFTER DELETE ON attachments
        BEGIN
            DELETE FROM attachment_row_incarnations WHERE attachment_id IS OLD.id;
        END;

        -- The Files search below uses only accounts/messages/attachments as
        -- its relational source. All changes to those tables conservatively
        -- rotate a cohort, including changes outside the current search.
        -- FTS is deliberately excluded from this authority because direct
        -- writes to that optional virtual index are not observable here.
        CREATE TABLE attachment_memory_cohort (
            singleton INTEGER NOT NULL PRIMARY KEY CHECK(singleton = 1),
            token TEXT NOT NULL CHECK(
                typeof(token) = 'text' AND length(token) = 32 AND
                length(CAST(token AS BLOB)) = 32 AND instr(token, char(0)) = 0 AND
                token NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;
        INSERT INTO attachment_memory_cohort(singleton, token)
        VALUES(1, lower(hex(randomblob(16))));

        CREATE TRIGGER attachment_memory_cohort_attachments_insert
        AFTER INSERT ON attachments BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_attachments_update
        AFTER UPDATE ON attachments BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_attachments_delete
        AFTER DELETE ON attachments BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_messages_insert
        AFTER INSERT ON messages BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_messages_update
        AFTER UPDATE ON messages BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_messages_delete
        AFTER DELETE ON messages BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_accounts_insert
        AFTER INSERT ON accounts BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_accounts_update
        AFTER UPDATE ON accounts BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        CREATE TRIGGER attachment_memory_cohort_accounts_delete
        AFTER DELETE ON accounts BEGIN
            UPDATE attachment_memory_cohort SET token = lower(hex(randomblob(16))) WHERE singleton = 1;
            SELECT CASE WHEN changes() != 1 THEN RAISE(ABORT, 'Files cohort unavailable.') END;
        END;
        """;
}
