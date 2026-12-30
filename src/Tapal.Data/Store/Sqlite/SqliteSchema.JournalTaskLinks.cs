namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append only. The immutable 0098 Journal tables and source kinds are unchanged.
    public const string JournalTaskLinksMigrationId = "0099_journal_task_links";
    public const string JournalTaskLinksMigrationSql = """
        CREATE TABLE journal_task_links (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*'),
            entry_id TEXT NOT NULL COLLATE BINARY REFERENCES journal_entries(id) ON DELETE RESTRICT,
            task_store_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(task_store_incarnation)='text' AND length(task_store_incarnation)=32 AND task_store_incarnation NOT GLOB '*[^0-9a-f]*' AND task_store_incarnation<>'00000000000000000000000000000000'),
            task_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(task_id)='text' AND length(CAST(task_id AS BLOB)) BETWEEN 1 AND 4000 AND instr(task_id,char(0))=0),
            task_incarnation INTEGER NOT NULL CHECK(typeof(task_incarnation)='integer' AND task_incarnation>0),
            UNIQUE(entry_id,task_store_incarnation,task_id,task_incarnation)
        ) WITHOUT ROWID;
        CREATE INDEX ix_journal_task_links_entry ON journal_task_links(entry_id,id);
        CREATE TRIGGER journal_task_links_no_update BEFORE UPDATE ON journal_task_links
        BEGIN SELECT RAISE(ABORT,'Unlink the original task relationship before replacing it.'); END;
        CREATE TRIGGER journal_task_links_limit BEFORE INSERT ON journal_task_links
        WHEN (SELECT COUNT(*) FROM journal_links WHERE entry_id=NEW.entry_id)+
            (SELECT COUNT(*) FROM journal_task_links WHERE entry_id=NEW.entry_id)>=64 OR
            EXISTS(SELECT 1 FROM journal_links WHERE id=NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'The combined Journal link limit or original link identity is held.'); END;
        CREATE TRIGGER journal_links_task_limit BEFORE INSERT ON journal_links
        WHEN (SELECT COUNT(*) FROM journal_links WHERE entry_id=NEW.entry_id)+
            (SELECT COUNT(*) FROM journal_task_links WHERE entry_id=NEW.entry_id)>=64 OR
            EXISTS(SELECT 1 FROM journal_task_links WHERE id=NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'The combined Journal link limit or original link identity is held.'); END;
        """;
}
