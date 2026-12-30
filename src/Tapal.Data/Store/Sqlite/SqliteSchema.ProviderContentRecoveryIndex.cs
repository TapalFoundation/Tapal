namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ProviderContentRecoveryIndexMigrationId = "0037_provider_content_recovery_index";

    // Account recovery must not scan/sort all terminal history to discover a
    // small Planned set. The matching reader explicitly selects this index.
    // This is an access-path guarantee, not a wall-clock or whole-I/O budget.
    public const string ProviderContentRecoveryIndexMigrationSql = """
        CREATE INDEX ix_provider_content_publications_account_planned
        ON provider_content_publications(account_id, fetch_token)
        WHERE state = 'Planned';
        """;
}
