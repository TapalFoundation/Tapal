namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapDestinationScanAdmissionsMigrationId = "0054_imap_destination_scan_admissions";

    // This is only an immutable start witness. Cursor zero has not acknowledged
    // any UID interval, summary, deletion or mailbox coverage. A later atomic
    // page-application protocol must use a new schema transition to progress.
    public const string ImapDestinationScanAdmissionsMigrationSql = """
        CREATE TABLE imap_destination_scan_admissions (
            account_id TEXT NOT NULL CHECK(typeof(account_id)='text' AND length(account_id) BETWEEN 1 AND 4096 AND instr(account_id,char(0))=0 AND length(CAST(account_id AS BLOB))<=16384),
            message_id TEXT NOT NULL CHECK(typeof(message_id)='text' AND length(message_id) BETWEEN 1 AND 4096 AND instr(message_id,char(0))=0 AND length(CAST(message_id AS BLOB))<=16384),
            intent_scan_token TEXT NOT NULL CHECK(typeof(intent_scan_token)='text' AND length(intent_scan_token)=32 AND length(CAST(intent_scan_token AS BLOB))=32 AND intent_scan_token NOT GLOB '*[^0-9a-f]*' AND intent_scan_token <> '00000000000000000000000000000000'),
            admitted_writer_generation TEXT NOT NULL CHECK(typeof(admitted_writer_generation)='text' AND length(admitted_writer_generation)=32 AND length(CAST(admitted_writer_generation AS BLOB))=32 AND admitted_writer_generation NOT GLOB '*[^0-9a-f]*' AND admitted_writer_generation <> '00000000000000000000000000000000'),
            scan_generation TEXT NOT NULL UNIQUE CHECK(typeof(scan_generation)='text' AND length(scan_generation)=32 AND length(CAST(scan_generation AS BLOB))=32 AND scan_generation NOT GLOB '*[^0-9a-f]*' AND scan_generation <> '00000000000000000000000000000000'),
            uid_validity INTEGER NOT NULL CHECK(typeof(uid_validity)='integer' AND uid_validity BETWEEN 1 AND 4294967295),
            high_water_exclusive INTEGER NOT NULL CHECK(typeof(high_water_exclusive)='integer' AND high_water_exclusive BETWEEN 1 AND 4294967295),
            scanned_through_uid INTEGER NOT NULL DEFAULT 0 CHECK(typeof(scanned_through_uid)='integer' AND scanned_through_uid=0),
            started_at_utc TEXT NOT NULL CHECK(typeof(started_at_utc)='text' AND length(started_at_utc) BETWEEN 1 AND 64 AND instr(started_at_utc,char(0))=0 AND length(CAST(started_at_utc AS BLOB))<=256),
            PRIMARY KEY(account_id,message_id),
            FOREIGN KEY(account_id,message_id) REFERENCES imap_destination_scan_intents(account_id,message_id)
        ) WITHOUT ROWID;

        CREATE TRIGGER imap_destination_scan_admissions_no_replace BEFORE INSERT ON imap_destination_scan_admissions
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_admissions prior
            WHERE (prior.account_id IS NEW.account_id AND prior.message_id IS NEW.message_id)
               OR prior.scan_generation IS NEW.scan_generation)
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start cannot replace retained history.'); END;
        CREATE TRIGGER imap_destination_scan_admissions_no_update BEFORE UPDATE ON imap_destination_scan_admissions
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start is immutable.'); END;
        CREATE TRIGGER imap_destination_scan_admissions_no_delete BEFORE DELETE ON imap_destination_scan_admissions
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start must be retained.'); END;
        CREATE TRIGGER imap_destination_scan_admissions_admit BEFORE INSERT ON imap_destination_scan_admissions
        WHEN (SELECT COUNT(*) FROM imap_destination_scan_intents intent
            JOIN accounts account ON account.id=intent.account_id
            JOIN messages message ON message.account_id=intent.account_id
                AND message.id=intent.message_id
            JOIN folders folder ON folder.account_id=intent.account_id
                AND folder.provider_path=intent.destination_folder_path
            WHERE intent.account_id IS NEW.account_id AND intent.message_id IS NEW.message_id
                AND intent.scan_token IS NEW.intent_scan_token
                AND account.provider_kind='ImapSmtp' AND typeof(account.is_enabled)='integer'
                AND account.is_enabled=1) IS NOT 1
        BEGIN SELECT RAISE(ABORT,'An IMAP destination scan start requires its exact retained case and live account.'); END;
        """;
}
