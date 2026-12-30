namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string DraftPublicationCreationBindingMigrationId = "0073_draft_publication_creation_binding";

    // Existing request-v1 journals and fences remain retained, readable history.
    // New rows carry a separate v2 binding to the complete provider-issued
    // QueueCreationIdentity; a legacy NULL digest never gains that authority.
    public const string DraftPublicationCreationBindingMigrationSql = """
        ALTER TABLE draft_publications ADD COLUMN creation_binding_version INTEGER NOT NULL DEFAULT 1
            CHECK(typeof(creation_binding_version)='integer' AND creation_binding_version IN (1,2));
        ALTER TABLE draft_publications ADD COLUMN creation_identity_sha256 TEXT NULL
            CHECK(creation_identity_sha256 IS NULL OR
                (typeof(creation_identity_sha256)='text' AND length(creation_identity_sha256)=64 AND
                 length(CAST(creation_identity_sha256 AS BLOB))=64 AND
                 creation_identity_sha256 NOT GLOB '*[^0-9a-f]*'));
        ALTER TABLE draft_preparation_cancellations ADD COLUMN creation_binding_version INTEGER NOT NULL DEFAULT 1
            CHECK(typeof(creation_binding_version)='integer' AND creation_binding_version IN (1,2));
        ALTER TABLE draft_preparation_cancellations ADD COLUMN creation_identity_sha256 TEXT NULL
            CHECK(creation_identity_sha256 IS NULL OR
                (typeof(creation_identity_sha256)='text' AND length(creation_identity_sha256)=64 AND
                 length(CAST(creation_identity_sha256 AS BLOB))=64 AND
                 creation_identity_sha256 NOT GLOB '*[^0-9a-f]*'));

        CREATE TRIGGER draft_publications_creation_binding_insert BEFORE INSERT ON draft_publications
        WHEN NEW.creation_binding_version IS NOT 2 OR
             typeof(NEW.creation_identity_sha256)!='text' OR
             length(NEW.creation_identity_sha256)!=64 OR
             length(CAST(NEW.creation_identity_sha256 AS BLOB))!=64 OR
             NEW.creation_identity_sha256 GLOB '*[^0-9a-f]*'
        BEGIN SELECT RAISE(ABORT,'A new draft journal requires a typed creation binding.'); END;
        CREATE TRIGGER draft_publications_creation_binding_immutable
        BEFORE UPDATE OF creation_binding_version,creation_identity_sha256 ON draft_publications
        WHEN OLD.creation_binding_version IS NOT NEW.creation_binding_version OR
             OLD.creation_identity_sha256 IS NOT NEW.creation_identity_sha256
        BEGIN SELECT RAISE(ABORT,'A draft creation binding cannot be rebound.'); END;
        CREATE TRIGGER draft_publications_legacy_commit_hold BEFORE UPDATE OF state ON draft_publications
        WHEN OLD.state='Planned' AND NEW.state='Committed' AND
             (OLD.creation_binding_version IS NOT 2 OR OLD.creation_identity_sha256 IS NULL)
        BEGIN SELECT RAISE(ABORT,'A legacy draft plan needs review before commit.'); END;
        CREATE TRIGGER draft_preparation_cancellations_creation_binding_insert
        BEFORE INSERT ON draft_preparation_cancellations
        WHEN NEW.creation_binding_version IS NOT 2 OR
             typeof(NEW.creation_identity_sha256)!='text' OR
             length(NEW.creation_identity_sha256)!=64 OR
             length(CAST(NEW.creation_identity_sha256 AS BLOB))!=64 OR
             NEW.creation_identity_sha256 GLOB '*[^0-9a-f]*'
        BEGIN SELECT RAISE(ABORT,'A new draft cancellation requires a typed creation binding.'); END;
        """;
}
