namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string LegacySampleQueueHoldMigrationId = "0071_legacy_sample_queue_hold";

    // Match LegacySampleMailboxIdentity.AccountId exactly. Existing historical
    // rows are retained; generic insert/update/delete writers cannot mutate a
    // row naming this account or an actually reserved-owned message. Recovery
    // needs a separate reviewed protocol rather than weakening this backstop.
    public const string LegacySampleQueueHoldMigrationSql = """
        CREATE TRIGGER legacy_sample_queue_insert_hold
        BEFORE INSERT ON operation_queue
        WHEN NEW.account_id COLLATE BINARY = 'sample-executive-mail'
          OR EXISTS (SELECT 1 FROM messages AS actual
              WHERE actual.id = NEW.message_id COLLATE BINARY
                AND actual.account_id COLLATE BINARY = 'sample-executive-mail')
          OR EXISTS (SELECT 1 FROM operation_queue AS victim
              WHERE (victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
                AND (victim.account_id COLLATE BINARY = 'sample-executive-mail'
                  OR EXISTS (SELECT 1 FROM messages AS actual
                      WHERE actual.id = victim.message_id COLLATE BINARY
                        AND actual.account_id COLLATE BINARY = 'sample-executive-mail')))
        BEGIN
            SELECT RAISE(ABORT, 'Historical sample queue row requires recovery review.');
        END;

        CREATE TRIGGER legacy_sample_queue_update_hold
        BEFORE UPDATE ON operation_queue
        WHEN OLD.account_id COLLATE BINARY = 'sample-executive-mail'
          OR NEW.account_id COLLATE BINARY = 'sample-executive-mail'
          OR EXISTS (SELECT 1 FROM messages AS actual
              WHERE actual.id = OLD.message_id COLLATE BINARY
                AND actual.account_id COLLATE BINARY = 'sample-executive-mail')
          OR EXISTS (SELECT 1 FROM messages AS actual
              WHERE actual.id = NEW.message_id COLLATE BINARY
                AND actual.account_id COLLATE BINARY = 'sample-executive-mail')
          OR EXISTS (SELECT 1 FROM operation_queue AS victim
              WHERE (victim.id IS NEW.id OR victim.rowid IS NEW.rowid)
                AND (victim.account_id COLLATE BINARY = 'sample-executive-mail'
                  OR EXISTS (SELECT 1 FROM messages AS actual
                      WHERE actual.id = victim.message_id COLLATE BINARY
                        AND actual.account_id COLLATE BINARY = 'sample-executive-mail')))
        BEGIN
            SELECT RAISE(ABORT, 'Historical sample queue row requires recovery review.');
        END;

        CREATE TRIGGER legacy_sample_queue_delete_hold
        BEFORE DELETE ON operation_queue
        WHEN OLD.account_id COLLATE BINARY = 'sample-executive-mail'
          OR EXISTS (SELECT 1 FROM messages AS actual
              WHERE actual.id = OLD.message_id COLLATE BINARY
                AND actual.account_id COLLATE BINARY = 'sample-executive-mail')
        BEGIN
            SELECT RAISE(ABORT, 'Historical sample queue row requires recovery review.');
        END;
        """;
}
