namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapDestinationScanGenerationMigrationId = "0058_imap_destination_scan_generation";

    // Upgrade already-applied schema 54 without changing its historical SQL.
    // A scan cannot reinterpret an immutable intent under a newer account
    // writer generation, even if an interval has no observed summaries.
    public const string ImapDestinationScanGenerationMigrationSql = """
        DROP TRIGGER imap_destination_scan_admissions_admit;
        CREATE TRIGGER imap_destination_scan_admissions_admit BEFORE INSERT ON imap_destination_scan_admissions
        WHEN (SELECT COUNT(*) FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id
                AND intent.scan_token IS NEW.intent_scan_token
                AND intent.writer_generation IS NEW.admitted_writer_generation
                AND account.provider_kind='ImapSmtp' AND typeof(account.is_enabled)='integer'
                AND account.is_enabled=1) IS NOT 1
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start requires its exact retained case and writer generation.'); END;

        CREATE TRIGGER imap_destination_scan_pages_generation_admit
        BEFORE INSERT ON imap_destination_scan_pages
        WHEN NOT EXISTS (
            SELECT 1 FROM imap_destination_scan_admissions start
            JOIN imap_destination_scan_intents intent
                ON intent.account_id=start.account_id AND intent.message_id=start.message_id
            WHERE start.scan_generation IS NEW.scan_generation
              AND intent.scan_token IS start.intent_scan_token
              AND intent.writer_generation IS start.admitted_writer_generation
        )
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan page requires its exact retained writer generation.'); END;
        """;
}
