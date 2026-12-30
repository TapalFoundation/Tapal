namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    // Append-only catalog entry. Selected-profile and archive readers qualify
    // this literal schema together with the original immutable catalog prefix.
    public const string LocalJournalMigrationId = "0098_local_journal";
    public const string LocalJournalMigrationSql = """
        CREATE TABLE journal_entries (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY CHECK(typeof(id)='text' AND length(CAST(id AS BLOB)) BETWEEN 1 AND 4000),
            incarnation TEXT NOT NULL COLLATE BINARY UNIQUE CHECK(length(incarnation)=32 AND incarnation NOT GLOB '*[^0-9a-f]*'),
            revision INTEGER NOT NULL CHECK(typeof(revision)='integer' AND revision>=0),
            local_date TEXT NOT NULL CHECK(typeof(local_date)='text' AND length(local_date)=10 AND length(CAST(local_date AS BLOB))<=40),
            title TEXT NOT NULL CHECK(typeof(title)='text' AND length(title)<=200 AND length(CAST(title AS BLOB))<=800),
            body TEXT NOT NULL CHECK(typeof(body)='text' AND length(body)<=65536 AND length(CAST(body AS BLOB))<=262144),
            created_at_utc TEXT NOT NULL CHECK(typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 256),
            updated_at_utc TEXT NOT NULL CHECK(typeof(updated_at_utc)='text' AND length(CAST(updated_at_utc AS BLOB)) BETWEEN 1 AND 256),
            deleted_at_utc TEXT NULL CHECK(deleted_at_utc IS NULL OR (typeof(deleted_at_utc)='text' AND length(CAST(deleted_at_utc AS BLOB)) BETWEEN 1 AND 256)),
            creation_operation_id TEXT NOT NULL COLLATE BINARY UNIQUE CHECK(length(creation_operation_id)=32 AND creation_operation_id NOT GLOB '*[^0-9a-f]*'),
            creation_fingerprint TEXT NOT NULL CHECK(length(creation_fingerprint)=64 AND creation_fingerprint NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;
        CREATE INDEX ix_journal_entries_date ON journal_entries(local_date DESC, created_at_utc DESC, id);
        CREATE TRIGGER journal_entries_identity_immutable
        BEFORE UPDATE OF id,incarnation,created_at_utc,creation_operation_id,creation_fingerprint ON journal_entries
        WHEN NEW.id IS NOT OLD.id OR NEW.incarnation IS NOT OLD.incarnation OR NEW.created_at_utc IS NOT OLD.created_at_utc OR
            NEW.creation_operation_id IS NOT OLD.creation_operation_id OR NEW.creation_fingerprint IS NOT OLD.creation_fingerprint
        BEGIN SELECT RAISE(ABORT,'A journal entry retains its original identity.'); END;
        CREATE TRIGGER journal_entries_no_delete BEFORE DELETE ON journal_entries
        BEGIN SELECT RAISE(ABORT,'Journal entries use explicit soft delete and restore.'); END;
        CREATE TABLE journal_links (
            id TEXT NOT NULL COLLATE BINARY PRIMARY KEY,
            entry_id TEXT NOT NULL COLLATE BINARY REFERENCES journal_entries(id) ON DELETE RESTRICT,
            kind INTEGER NOT NULL CHECK(kind BETWEEN 1 AND 4),
            civil_date TEXT NULL,
            source_database_epoch TEXT NULL,
            source_id TEXT NULL,
            source_incarnation TEXT NULL,
            source_account_id TEXT NULL,
            source_account_incarnation TEXT NULL,
            CHECK((kind=1 AND civil_date IS NOT NULL AND source_database_epoch IS NULL AND source_id IS NULL AND
                source_incarnation IS NULL AND source_account_id IS NULL AND source_account_incarnation IS NULL) OR
                (kind=2 AND civil_date IS NULL AND source_database_epoch IS NOT NULL AND source_id IS NOT NULL AND
                source_incarnation IS NOT NULL AND source_account_id IS NOT NULL AND source_account_incarnation IS NOT NULL) OR
                (kind IN (3,4) AND civil_date IS NULL AND source_database_epoch IS NOT NULL AND source_id IS NOT NULL AND
                source_incarnation IS NOT NULL AND source_account_id IS NULL AND source_account_incarnation IS NULL))
        ) WITHOUT ROWID;
        CREATE INDEX ix_journal_links_entry ON journal_links(entry_id, id);
        CREATE TRIGGER journal_links_limit BEFORE INSERT ON journal_links
        WHEN (SELECT COUNT(*) FROM journal_links WHERE entry_id=NEW.entry_id)>=64
        BEGIN SELECT RAISE(ABORT,'The journal entry link limit is reached.'); END;
        CREATE TRIGGER journal_links_no_update BEFORE UPDATE ON journal_links
        BEGIN SELECT RAISE(ABORT,'Unlink an original journal source before replacing its link.'); END;
        """;
}
