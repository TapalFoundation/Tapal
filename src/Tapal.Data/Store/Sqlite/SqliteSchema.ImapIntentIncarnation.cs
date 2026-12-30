namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapIntentIncarnationMigrationId = "0068_imap_intent_incarnation";

    // Historical intents stay nullable and held. A fresh intent is bound to
    // the lifetime identity on its live local IMAP account; writer generation
    // alone is not an account-incarnation witness.
    public const string ImapIntentIncarnationMigrationSql = """
        ALTER TABLE imap_destination_scan_intents ADD COLUMN account_incarnation_id TEXT NULL
            CHECK(account_incarnation_id IS NULL OR
                (typeof(account_incarnation_id)='text' AND length(account_incarnation_id)=32 AND
                 length(CAST(account_incarnation_id AS BLOB))=32 AND
                 account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                 account_incarnation_id <> '00000000000000000000000000000000'));

        CREATE TRIGGER imap_destination_scan_intents_incarnation_admit
        BEFORE INSERT ON imap_destination_scan_intents
        WHEN NEW.account_incarnation_id IS NULL OR NOT EXISTS (
            SELECT 1 FROM accounts account
            WHERE account.id IS NEW.account_id AND account.provider_kind='ImapSmtp'
              AND account.account_incarnation_id IS NEW.account_incarnation_id
        )
        BEGIN SELECT RAISE(ABORT,'An IMAP destination intent requires its live account incarnation.'); END;

        DROP TRIGGER imap_destination_scan_admissions_admit;
        CREATE TRIGGER imap_destination_scan_admissions_admit
        BEFORE INSERT ON imap_destination_scan_admissions
        WHEN (SELECT COUNT(*) FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id
                AND intent.scan_token IS NEW.intent_scan_token
                AND intent.writer_generation IS NEW.admitted_writer_generation
                AND intent.account_incarnation_id IS NOT NULL
                AND account.account_incarnation_id IS intent.account_incarnation_id
                AND account.provider_kind='ImapSmtp' AND typeof(account.is_enabled)='integer'
                AND account.is_enabled=1) IS NOT 1
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start requires its exact live account incarnation.'); END;

        DROP TRIGGER imap_destination_scan_pages_generation_admit;
        CREATE TRIGGER imap_destination_scan_pages_generation_admit
        BEFORE INSERT ON imap_destination_scan_pages
        WHEN NOT EXISTS (
            SELECT 1 FROM imap_destination_scan_admissions start
            JOIN imap_destination_scan_intents intent
                ON intent.account_id=start.account_id AND intent.message_id=start.message_id
            JOIN accounts account ON account.id=intent.account_id
            WHERE start.scan_generation IS NEW.scan_generation
              AND intent.scan_token IS start.intent_scan_token
              AND intent.writer_generation IS start.admitted_writer_generation
              AND intent.account_incarnation_id IS NOT NULL
              AND account.account_incarnation_id IS intent.account_incarnation_id
              AND account.provider_kind='ImapSmtp'
              AND typeof(account.is_enabled)='integer' AND account.is_enabled=1
        )
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan page requires its exact live account incarnation.'); END;

        CREATE TRIGGER imap_destination_scan_decisions_incarnation_admit
        BEFORE INSERT ON imap_destination_scan_page_decisions
        WHEN NOT EXISTS (
            SELECT 1 FROM imap_destination_scan_admissions start
            JOIN imap_destination_scan_intents intent
                ON intent.account_id=start.account_id AND intent.message_id=start.message_id
            JOIN accounts account ON account.id=intent.account_id
            WHERE start.scan_generation IS NEW.scan_generation
              AND intent.scan_token IS start.intent_scan_token
              AND intent.writer_generation IS start.admitted_writer_generation
              AND intent.account_incarnation_id IS NOT NULL
              AND account.account_incarnation_id IS intent.account_incarnation_id
              AND account.provider_kind='ImapSmtp'
              AND typeof(account.is_enabled)='integer' AND account.is_enabled=1
        )
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan decision requires its exact live account incarnation.'); END;
        """;
}
