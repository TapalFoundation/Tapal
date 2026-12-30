namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string ContactProviderLinkUniquenessMigrationId =
        "0067_contact_provider_link_uniqueness";

    public const string ContactProviderLinkUniquenessMigrationSql = """
        -- Legacy mailboxes may already contain multiple cards for one provider
        -- resource. Preserve those cards for review; a UNIQUE index would make
        -- this migration fail or require an unsafe choice of survivor.
        CREATE INDEX ix_contacts_provider_link_claim
            ON contacts(source_account_id, external_uid)
            WHERE source_account_id IS NOT NULL AND external_uid IS NOT NULL;

        -- AFTER INSERT runs only when an insert actually creates a card. In
        -- particular, an existing-id UPSERT takes the UPDATE path, so updating
        -- an existing legacy duplicate's other fields remains possible.
        CREATE TRIGGER contact_provider_link_claim_insert_unique
        AFTER INSERT ON contacts
        WHEN NEW.source_account_id IS NOT NULL AND NEW.external_uid IS NOT NULL
             AND EXISTS (
                 SELECT 1 FROM contacts
                 WHERE source_account_id = NEW.source_account_id COLLATE BINARY
                   AND external_uid = NEW.external_uid COLLATE BINARY
                   AND id != NEW.id COLLATE BINARY)
        BEGIN
            SELECT RAISE(ABORT, 'A provider contact link already belongs to another card');
        END;

        -- An unchanged link on a legacy duplicate is allowed. A new or changed
        -- claim must be free across all cards, including ambiguous legacy rows.
        CREATE TRIGGER contact_provider_link_claim_update_unique
        AFTER UPDATE OF source_account_id, external_uid ON contacts
        WHEN NEW.source_account_id IS NOT NULL AND NEW.external_uid IS NOT NULL
             AND (NEW.source_account_id IS NOT OLD.source_account_id OR
                  NEW.external_uid IS NOT OLD.external_uid)
             AND EXISTS (
                 SELECT 1 FROM contacts
                 WHERE source_account_id = NEW.source_account_id COLLATE BINARY
                   AND external_uid = NEW.external_uid COLLATE BINARY
                   AND id != NEW.id COLLATE BINARY)
        BEGIN
            SELECT RAISE(ABORT, 'A provider contact link already belongs to another card');
        END;
        """;
}
