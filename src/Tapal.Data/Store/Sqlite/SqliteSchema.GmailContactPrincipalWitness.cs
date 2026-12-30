namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GmailContactPrincipalWitnessMigrationId = "0066_gmail_contact_principal_witness";

    public const string GmailContactPrincipalWitnessMigrationSql = """
        ALTER TABLE contacts ADD COLUMN provider_witness_id TEXT NULL;
        ALTER TABLE contacts ADD COLUMN provider_witness_account_id TEXT NULL;
        ALTER TABLE contacts ADD COLUMN provider_witness_incarnation_id TEXT NULL;
        ALTER TABLE contacts ADD COLUMN provider_witness_issuer TEXT NULL;
        ALTER TABLE contacts ADD COLUMN provider_witness_subject TEXT NULL;
        ALTER TABLE contacts ADD COLUMN provider_witness_resource_id TEXT NULL;

        CREATE TRIGGER contact_principal_witness_insert_complete
        BEFORE INSERT ON contacts
        WHEN (NEW.provider_witness_id IS NOT NULL OR NEW.provider_witness_account_id IS NOT NULL OR
              NEW.provider_witness_incarnation_id IS NOT NULL OR NEW.provider_witness_issuer IS NOT NULL OR
              NEW.provider_witness_subject IS NOT NULL OR NEW.provider_witness_resource_id IS NOT NULL) AND
             (NEW.provider_witness_id IS NULL OR NEW.provider_witness_account_id IS NULL OR
              NEW.provider_witness_incarnation_id IS NULL OR NEW.provider_witness_issuer IS NULL OR
              NEW.provider_witness_subject IS NULL OR NEW.provider_witness_resource_id IS NULL OR
              NEW.provider_witness_account_id IS NOT NEW.source_account_id OR
              NEW.provider_witness_resource_id IS NOT NEW.external_uid)
        BEGIN
            SELECT RAISE(ABORT, 'A contact principal witness must be complete and match its link');
        END;

        CREATE TRIGGER contact_principal_witness_update_complete
        BEFORE UPDATE ON contacts
        WHEN (NEW.provider_witness_id IS NOT NULL OR NEW.provider_witness_account_id IS NOT NULL OR
              NEW.provider_witness_incarnation_id IS NOT NULL OR NEW.provider_witness_issuer IS NOT NULL OR
              NEW.provider_witness_subject IS NOT NULL OR NEW.provider_witness_resource_id IS NOT NULL) AND
             (NEW.provider_witness_id IS NULL OR NEW.provider_witness_account_id IS NULL OR
              NEW.provider_witness_incarnation_id IS NULL OR NEW.provider_witness_issuer IS NULL OR
              NEW.provider_witness_subject IS NULL OR NEW.provider_witness_resource_id IS NULL OR
              NEW.provider_witness_account_id IS NOT NEW.source_account_id OR
              NEW.provider_witness_resource_id IS NOT NEW.external_uid)
        BEGIN
            SELECT RAISE(ABORT, 'A contact principal witness must be complete and match its link');
        END;
        """;
}
