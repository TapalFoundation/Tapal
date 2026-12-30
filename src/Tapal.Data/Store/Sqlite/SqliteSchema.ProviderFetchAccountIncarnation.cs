namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ProviderFetchAccountIncarnationMigrationId = "0088_provider_fetch_account_incarnation";

    // Existing ticket rows remain NULL/unverified. In particular, no migration
    // may backfill an incarnation from a current account with the same ID.
    public const string ProviderFetchAccountIncarnationMigrationSql = """
        ALTER TABLE provider_content_fetch_tickets ADD COLUMN account_incarnation_id TEXT NULL
            CHECK(account_incarnation_id IS NULL OR
                (typeof(account_incarnation_id) = 'text' AND length(account_incarnation_id) = 32 AND
                 length(CAST(account_incarnation_id AS BLOB)) = 32 AND
                 account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                 account_incarnation_id <> '00000000000000000000000000000000'));

        -- A new observation must copy the currently admitted account row's
        -- incarnation (including NULL for an unverified legacy account).
        -- Historical rows are not joined to a live account on read.
        CREATE TRIGGER provider_fetch_incarnation_insert BEFORE INSERT ON provider_content_fetch_tickets
        WHEN NOT EXISTS(SELECT 1 FROM accounts a WHERE a.id IS NEW.account_id
            AND a.account_incarnation_id IS NEW.account_incarnation_id)
        BEGIN SELECT RAISE(ABORT,'Provider fetch ticket account incarnation does not match the live account.'); END;

        -- Status retirement is allowed; the issuance witness cannot change.
        CREATE TRIGGER provider_fetch_incarnation_no_rebind BEFORE UPDATE ON provider_content_fetch_tickets
        WHEN OLD.account_incarnation_id IS NOT NEW.account_incarnation_id
        BEGIN SELECT RAISE(ABORT,'A provider fetch account incarnation cannot be rebound.'); END;
        """;
}
