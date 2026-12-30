namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string AccountRemovalPersonalInfoReceiptMigrationId =
        "0065_account_removal_personal_info_receipt";

    public const string AccountRemovalPersonalInfoReceiptMigrationSql = """
        ALTER TABLE account_removal_intents
            ADD COLUMN personal_info_deleted_at_utc TEXT;
        ALTER TABLE account_removal_intents
            ADD COLUMN deleted_contact_count INTEGER CHECK (deleted_contact_count >= 0);
        ALTER TABLE account_removal_intents
            ADD COLUMN deleted_calendar_event_count INTEGER CHECK (deleted_calendar_event_count >= 0);

        -- A new operation begins without a cleanup receipt. The selected
        -- application mutation transaction writes one after pruning its scope.
        CREATE TRIGGER account_removal_personal_info_receipt_insert_empty
        BEFORE INSERT ON account_removal_intents
        WHEN NEW.personal_info_deleted_at_utc IS NOT NULL
            OR NEW.deleted_contact_count IS NOT NULL
            OR NEW.deleted_calendar_event_count IS NOT NULL
        BEGIN
            SELECT RAISE(ABORT, 'A new account removal intent cannot include a cleanup receipt');
        END;

        CREATE TRIGGER account_removal_personal_info_receipt_complete
        BEFORE UPDATE OF personal_info_deleted_at_utc, deleted_contact_count,
            deleted_calendar_event_count ON account_removal_intents
        WHEN (NEW.personal_info_deleted_at_utc IS NULL) != (NEW.deleted_contact_count IS NULL)
            OR (NEW.personal_info_deleted_at_utc IS NULL) != (NEW.deleted_calendar_event_count IS NULL)
        BEGIN
            SELECT RAISE(ABORT, 'Account personal-information removal receipt is incomplete');
        END;

        -- A committed receipt cannot be rewritten with a new count or time.
        CREATE TRIGGER account_removal_personal_info_receipt_immutable
        BEFORE UPDATE OF personal_info_deleted_at_utc, deleted_contact_count,
            deleted_calendar_event_count ON account_removal_intents
        WHEN OLD.personal_info_deleted_at_utc IS NOT NULL AND
            (NEW.personal_info_deleted_at_utc IS NOT OLD.personal_info_deleted_at_utc OR
             NEW.deleted_contact_count IS NOT OLD.deleted_contact_count OR
             NEW.deleted_calendar_event_count IS NOT OLD.deleted_calendar_event_count)
        BEGIN
            SELECT RAISE(ABORT, 'Account personal-information removal receipt is immutable');
        END;
        """;
}
