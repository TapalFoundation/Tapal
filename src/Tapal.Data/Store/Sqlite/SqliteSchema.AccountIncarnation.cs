namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string AccountIncarnationMigrationId = "0059_account_incarnation";

    // Existing rows remain unverified. No migration may infer an incarnation
    // from an account ID, address, rotating writer generation, or backup.
    public const string AccountIncarnationMigrationSql = """
        ALTER TABLE accounts ADD COLUMN account_incarnation_id TEXT NULL
            CHECK(account_incarnation_id IS NULL OR
                (typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                 length(CAST(account_incarnation_id AS BLOB))=32 AND
                 account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                 account_incarnation_id <> '00000000000000000000000000000000'));

        CREATE UNIQUE INDEX ux_accounts_incarnation
            ON accounts(account_incarnation_id) WHERE account_incarnation_id IS NOT NULL;

        CREATE TRIGGER account_incarnation_no_rebind BEFORE UPDATE ON accounts
        WHEN OLD.id IS NOT NEW.id OR OLD.account_incarnation_id IS NOT NEW.account_incarnation_id
        BEGIN SELECT RAISE(ABORT,'An account ID and incarnation cannot be rebound by ordinary mutation.'); END;

        -- Catch INSERT OR REPLACE even when it would silently remove a live
        -- rowid victim with recursive triggers disabled. Ordinary upserts use
        -- an explicit transaction and UPDATE instead of conflicting INSERT.
        CREATE TRIGGER account_incarnation_no_replace BEFORE INSERT ON accounts
        WHEN EXISTS(SELECT 1 FROM accounts victim
            WHERE victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
        BEGIN SELECT RAISE(ABORT,'A live account ID cannot be replaced by INSERT.'); END;
        """;
}
