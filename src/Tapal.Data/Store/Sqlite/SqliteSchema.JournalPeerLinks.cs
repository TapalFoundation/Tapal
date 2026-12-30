namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append only. The original 0098/0099/0100 SQL bodies stay unchanged.
    public const string JournalPeerLinksMigrationId = "0101_journal_peer_links";
    private const string JournalPeerCombinedLinkGuardSql = """
        WHEN (SELECT COUNT(*) FROM journal_links WHERE entry_id=NEW.entry_id)+
            (SELECT COUNT(*) FROM journal_task_links WHERE entry_id=NEW.entry_id)+
            (SELECT COUNT(*) FROM journal_peer_links WHERE entry_id=NEW.entry_id)>=64 OR
            EXISTS(SELECT 1 FROM journal_links WHERE id=NEW.id COLLATE BINARY) OR
            EXISTS(SELECT 1 FROM journal_task_links WHERE id=NEW.id COLLATE BINARY) OR
            EXISTS(SELECT 1 FROM journal_peer_links WHERE id=NEW.id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'The combined Journal link limit or original link identity is held.'); END;
        """;
    public const string JournalPeerLinksMigrationSql = """
        CREATE TABLE journal_peer_links (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(id)=32 AND id NOT GLOB '*[^0-9a-f]*' AND id<>'00000000000000000000000000000000'),
            entry_id TEXT NOT NULL COLLATE BINARY REFERENCES journal_entries(id) ON DELETE RESTRICT,
            kind INTEGER NOT NULL CHECK(typeof(kind)='integer' AND kind IN (6,7)),
            source_database_epoch TEXT NOT NULL COLLATE BINARY CHECK(typeof(source_database_epoch)='text' AND length(source_database_epoch)=32 AND source_database_epoch NOT GLOB '*[^0-9a-f]*' AND source_database_epoch<>'00000000000000000000000000000000'),
            chat_namespace TEXT NOT NULL COLLATE BINARY CHECK(typeof(chat_namespace)='text' AND length(chat_namespace)=32 AND chat_namespace NOT GLOB '*[^0-9a-f]*' AND chat_namespace<>'00000000000000000000000000000000'),
            account_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(account_id)='text' AND length(account_id)=32 AND account_id NOT GLOB '*[^0-9a-f]*' AND account_id<>'00000000000000000000000000000000'),
            account_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(account_incarnation)='text' AND length(account_incarnation)=32 AND account_incarnation NOT GLOB '*[^0-9a-f]*' AND account_incarnation<>'00000000000000000000000000000000'),
            conversation_id TEXT NOT NULL COLLATE BINARY CHECK(typeof(conversation_id)='text' AND length(conversation_id)=32 AND conversation_id NOT GLOB '*[^0-9a-f]*' AND conversation_id<>'00000000000000000000000000000000'),
            conversation_incarnation TEXT NOT NULL COLLATE BINARY CHECK(typeof(conversation_incarnation)='text' AND length(conversation_incarnation)=32 AND conversation_incarnation NOT GLOB '*[^0-9a-f]*' AND conversation_incarnation<>'00000000000000000000000000000000'),
            message_id TEXT COLLATE BINARY CHECK(message_id IS NULL OR (typeof(message_id)='text' AND length(message_id)=32 AND message_id NOT GLOB '*[^0-9a-f]*' AND message_id<>'00000000000000000000000000000000')),
            message_incarnation TEXT COLLATE BINARY CHECK(message_incarnation IS NULL OR (typeof(message_incarnation)='text' AND length(message_incarnation)=32 AND message_incarnation NOT GLOB '*[^0-9a-f]*' AND message_incarnation<>'00000000000000000000000000000000')),
            CHECK((kind=6 AND message_id IS NULL AND message_incarnation IS NULL) OR
                (kind=7 AND message_id IS NOT NULL AND message_incarnation IS NOT NULL))
        ) WITHOUT ROWID;
        CREATE UNIQUE INDEX ix_journal_peer_links_original ON journal_peer_links(entry_id,kind,source_database_epoch,
            chat_namespace,account_id,account_incarnation,conversation_id,conversation_incarnation,
            ifnull(message_id,''),ifnull(message_incarnation,''));
        CREATE INDEX ix_journal_peer_links_entry ON journal_peer_links(entry_id,id);
        CREATE TRIGGER journal_peer_links_no_update BEFORE UPDATE ON journal_peer_links
        BEGIN SELECT RAISE(ABORT,'Unlink the original peer relationship before replacing it.'); END;
        CREATE TRIGGER journal_peer_links_limit BEFORE INSERT ON journal_peer_links
        """ + "\n" + JournalPeerCombinedLinkGuardSql + "\n" + """
        CREATE TRIGGER journal_links_peer_limit BEFORE INSERT ON journal_links
        """ + "\n" + JournalPeerCombinedLinkGuardSql + "\n" + """
        CREATE TRIGGER journal_task_links_peer_limit BEFORE INSERT ON journal_task_links
        """ + "\n" + JournalPeerCombinedLinkGuardSql + "\n";
}
