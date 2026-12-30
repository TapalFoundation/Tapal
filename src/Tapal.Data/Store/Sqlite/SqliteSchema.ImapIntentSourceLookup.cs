namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapIntentSourceLookupMigrationId = "0051_imap_intent_source_lookup";

    // ResolveProviderSnapshotAsync checks this exact tuple for every observed
    // summary before writing a route. This index supports IS equality for a
    // concrete UIDVALIDITY or a NULL (previously unknown) epoch.
    public const string ImapIntentSourceLookupMigrationSql = """
        CREATE INDEX ix_imap_destination_scan_intents_source
            ON imap_destination_scan_intents(account_id,source_folder_path,source_uid,source_uid_validity);
        """;
}
