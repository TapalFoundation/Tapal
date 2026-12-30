namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ImapIntentAccountDeletionHoldMigrationId = "0053_imap_intent_account_deletion_hold";

    // Schema 50 retains private mailbox/UID evidence even after the parent
    // account disappears. Until a purpose-bound erasure/tombstone transition
    // exists, never let a full-account delete silently leave that evidence.
    public const string ImapIntentAccountDeletionHoldMigrationSql = """
        CREATE TRIGGER imap_intent_account_deletion_hold BEFORE DELETE ON accounts
        WHEN EXISTS(SELECT 1 FROM imap_destination_scan_intents intent
            WHERE intent.account_id IS OLD.id)
        BEGIN SELECT RAISE(ABORT,
            'Account deletion is held because an IMAP destination scan intent needs review.'); END;
        """;
}
