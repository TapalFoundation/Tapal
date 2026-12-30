namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string QueueCreationIdentityMigrationId = "0072_queue_creation_identity";

    // Historical queue rows have no creation identity. Leave every existing
    // column NULL: current account ID/address or an imported backup cannot
    // establish which account lifetime originally queued an effect.
    public const string QueueCreationIdentityMigrationSql = """
        ALTER TABLE operation_queue ADD COLUMN creation_incarnation_id TEXT NULL
            CHECK(creation_incarnation_id IS NULL OR
                (typeof(creation_incarnation_id)='text' AND length(creation_incarnation_id)=32 AND
                 length(CAST(creation_incarnation_id AS BLOB))=32 AND
                 creation_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                 creation_incarnation_id <> '00000000000000000000000000000000'));
        ALTER TABLE operation_queue ADD COLUMN creation_provider_kind TEXT NULL
            CHECK(creation_provider_kind IS NULL OR
                (typeof(creation_provider_kind)='text' AND
                 creation_provider_kind IN ('Gmail','MicrosoftGraph','ImapSmtp')));
        ALTER TABLE operation_queue ADD COLUMN creation_primary_address TEXT NULL
            CHECK(creation_primary_address IS NULL OR
                (typeof(creation_primary_address)='text' AND
                 length(creation_primary_address) BETWEEN 1 AND 4096 AND
                 length(CAST(creation_primary_address AS BLOB))<=16384 AND
                 instr(creation_primary_address,char(0))=0));
        ALTER TABLE operation_queue ADD COLUMN creation_principal_issuer TEXT NULL
            CHECK(creation_principal_issuer IS NULL OR
                (typeof(creation_principal_issuer)='text' AND
                 length(creation_principal_issuer) BETWEEN 1 AND 512 AND
                 length(CAST(creation_principal_issuer AS BLOB))<=2048 AND
                 instr(creation_principal_issuer,char(0))=0));
        ALTER TABLE operation_queue ADD COLUMN creation_principal_subject TEXT NULL
            CHECK(creation_principal_subject IS NULL OR
                (typeof(creation_principal_subject)='text' AND
                 length(creation_principal_subject) BETWEEN 1 AND 255 AND
                 length(CAST(creation_principal_subject AS BLOB))<=1024 AND
                 instr(creation_principal_subject,char(0))=0));
        ALTER TABLE operation_queue ADD COLUMN creation_principal_tenant_id TEXT NULL
            CHECK(creation_principal_tenant_id IS NULL OR
                (typeof(creation_principal_tenant_id)='text' AND
                 length(creation_principal_tenant_id)=36 AND
                 length(CAST(creation_principal_tenant_id AS BLOB))=36 AND
                 instr(creation_principal_tenant_id,char(0))=0));
        ALTER TABLE operation_queue ADD COLUMN creation_imap_writer_generation TEXT NULL
            CHECK(creation_imap_writer_generation IS NULL OR
                (typeof(creation_imap_writer_generation)='text' AND
                 length(creation_imap_writer_generation)=32 AND
                 length(CAST(creation_imap_writer_generation AS BLOB))=32 AND
                 creation_imap_writer_generation NOT GLOB '*[^0-9a-f]*' AND
                 creation_imap_writer_generation <> '00000000000000000000000000000000'));
        ALTER TABLE operation_queue ADD COLUMN creation_imap_authority_digest TEXT NULL
            CHECK(creation_imap_authority_digest IS NULL OR
                (typeof(creation_imap_authority_digest)='text' AND
                 length(creation_imap_authority_digest)=64 AND
                 length(CAST(creation_imap_authority_digest AS BLOB))=64 AND
                 creation_imap_authority_digest NOT GLOB '*[^0-9a-f]*' AND
                 creation_imap_authority_digest <>
                    '0000000000000000000000000000000000000000000000000000000000000000'));

        -- A later review must not relabel an old queue row as freshly created.
        -- New typed ingress must supply the entire witness at original INSERT.
        CREATE TRIGGER queue_creation_identity_no_rebind
        BEFORE UPDATE OF creation_incarnation_id,creation_provider_kind,
            creation_primary_address,creation_principal_issuer,
            creation_principal_subject,creation_principal_tenant_id,
            creation_imap_writer_generation,creation_imap_authority_digest
        ON operation_queue
        WHEN OLD.creation_incarnation_id IS NOT NEW.creation_incarnation_id OR
             OLD.creation_provider_kind IS NOT NEW.creation_provider_kind OR
             OLD.creation_primary_address IS NOT NEW.creation_primary_address OR
             OLD.creation_principal_issuer IS NOT NEW.creation_principal_issuer OR
             OLD.creation_principal_subject IS NOT NEW.creation_principal_subject OR
             OLD.creation_principal_tenant_id IS NOT NEW.creation_principal_tenant_id OR
             OLD.creation_imap_writer_generation IS NOT NEW.creation_imap_writer_generation OR
             OLD.creation_imap_authority_digest IS NOT NEW.creation_imap_authority_digest
        BEGIN SELECT RAISE(ABORT,'A queued creation identity cannot be rebound'); END;
        """;
}
