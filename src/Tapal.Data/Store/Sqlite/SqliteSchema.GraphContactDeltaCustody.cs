namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GraphContactDeltaCustodyMigrationId = "0069_graph_contact_delta_custody";

    // These tables have no selected writer. In particular, migration must not
    // infer a folder, principal, or cursor issuance from the legacy JSON map
    // or from a contact's folder-agnostic external_uid.
    public const string GraphContactDeltaCustodyMigrationSql = """
        CREATE TABLE graph_contact_folder_checkpoints (
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            account_incarnation_id TEXT NOT NULL
                CHECK(typeof(account_incarnation_id)='text' AND
                      length(account_incarnation_id)=32 AND
                      account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                      account_incarnation_id <> '00000000000000000000000000000000'),
            tenant_id TEXT NOT NULL
                CHECK(typeof(tenant_id)='text' AND length(tenant_id)=36 AND
                      substr(tenant_id,9,1)='-' AND substr(tenant_id,14,1)='-' AND
                      substr(tenant_id,19,1)='-' AND substr(tenant_id,24,1)='-' AND
                      length(replace(tenant_id,'-',''))=32 AND
                      replace(tenant_id,'-','') NOT GLOB '*[^0-9a-f]*' AND
                      replace(tenant_id,'-','')<>'00000000000000000000000000000000'),
            user_object_id TEXT NOT NULL
                CHECK(typeof(user_object_id)='text' AND length(user_object_id)=36 AND
                      substr(user_object_id,9,1)='-' AND substr(user_object_id,14,1)='-' AND
                      substr(user_object_id,19,1)='-' AND substr(user_object_id,24,1)='-' AND
                      length(replace(user_object_id,'-',''))=32 AND
                      replace(user_object_id,'-','') NOT GLOB '*[^0-9a-f]*' AND
                      replace(user_object_id,'-','')<>'00000000000000000000000000000000'),
            issuer TEXT NOT NULL
                CHECK(typeof(issuer)='text' AND
                      issuer=('https://login.microsoftonline.com/' || tenant_id || '/v2.0')),
            scope_kind TEXT NOT NULL CHECK(scope_kind IN ('all','selected')),
            scope_folder_id TEXT NOT NULL
                CHECK(length(CAST(scope_folder_id AS BLOB))<=2048),
            folder_kind TEXT NOT NULL CHECK(folder_kind IN ('default','named')),
            folder_id TEXT NOT NULL
                CHECK(length(CAST(folder_id AS BLOB))<=2048),
            inventory_run_id TEXT NOT NULL
                CHECK(length(inventory_run_id)=32 AND
                      inventory_run_id NOT GLOB '*[^0-9a-f]*' AND
                      inventory_run_id <> '00000000000000000000000000000000'),
            issuance_id TEXT NOT NULL
                CHECK(length(issuance_id)=32 AND
                      issuance_id NOT GLOB '*[^0-9a-f]*' AND
                      issuance_id <> '00000000000000000000000000000000'),
            generation INTEGER NOT NULL CHECK(generation>0),
            terminal_delta_link TEXT NOT NULL
                CHECK(typeof(terminal_delta_link)='text' AND length(terminal_delta_link)>0 AND
                      length(CAST(terminal_delta_link AS BLOB))<=16384),
            completed_at_utc TEXT NOT NULL,
            CHECK((scope_kind='all' AND scope_folder_id='') OR
                  (scope_kind='selected' AND
                   ((folder_kind='default' AND scope_folder_id='') OR
                    (folder_kind='named' AND scope_folder_id=folder_id)))),
            CHECK((folder_kind='default' AND folder_id='') OR
                  (folder_kind='named' AND length(folder_id)>0)),
            PRIMARY KEY(account_id, account_incarnation_id,
                        scope_kind, scope_folder_id, folder_kind, folder_id),
            UNIQUE(account_id, account_incarnation_id, issuance_id)
        );

        -- A provider ID can occur in more than one folder until Graph's real
        -- uniqueness contract is verified. A new v2 contact therefore keeps
        -- external_uid NULL and carries its folder-scoped link here. Existing
        -- linked contacts are preserved for explicit review, never adopted.
        CREATE TABLE graph_contact_link_claims (
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            account_incarnation_id TEXT NOT NULL
                CHECK(typeof(account_incarnation_id)='text' AND
                      length(account_incarnation_id)=32 AND
                      account_incarnation_id NOT GLOB '*[^0-9a-f]*' AND
                      account_incarnation_id <> '00000000000000000000000000000000'),
            tenant_id TEXT NOT NULL
                CHECK(typeof(tenant_id)='text' AND length(tenant_id)=36 AND
                      substr(tenant_id,9,1)='-' AND substr(tenant_id,14,1)='-' AND
                      substr(tenant_id,19,1)='-' AND substr(tenant_id,24,1)='-' AND
                      length(replace(tenant_id,'-',''))=32 AND
                      replace(tenant_id,'-','') NOT GLOB '*[^0-9a-f]*' AND
                      replace(tenant_id,'-','')<>'00000000000000000000000000000000'),
            user_object_id TEXT NOT NULL
                CHECK(typeof(user_object_id)='text' AND length(user_object_id)=36 AND
                      substr(user_object_id,9,1)='-' AND substr(user_object_id,14,1)='-' AND
                      substr(user_object_id,19,1)='-' AND substr(user_object_id,24,1)='-' AND
                      length(replace(user_object_id,'-',''))=32 AND
                      replace(user_object_id,'-','') NOT GLOB '*[^0-9a-f]*' AND
                      replace(user_object_id,'-','')<>'00000000000000000000000000000000'),
            folder_kind TEXT NOT NULL CHECK(folder_kind IN ('default','named')),
            folder_id TEXT NOT NULL
                CHECK(length(CAST(folder_id AS BLOB))<=2048),
            provider_contact_id TEXT NOT NULL
                CHECK(length(provider_contact_id)>0 AND
                      length(CAST(provider_contact_id AS BLOB))<=2048),
            contact_id TEXT NOT NULL UNIQUE REFERENCES contacts(id) ON DELETE CASCADE
                CHECK(typeof(contact_id)='text' AND length(contact_id)=64 AND
                      contact_id NOT GLOB '*[^0-9a-f]*'),
            reported_parent_folder_id TEXT NULL
                CHECK(reported_parent_folder_id IS NULL OR
                      length(CAST(reported_parent_folder_id AS BLOB))<=2048),
            CHECK((folder_kind='default' AND folder_id='') OR
                  (folder_kind='named' AND length(folder_id)>0)),
            PRIMARY KEY(account_id, account_incarnation_id,
                        folder_kind, folder_id, provider_contact_id)
        );

        CREATE TRIGGER graph_contact_checkpoint_insert_account
        BEFORE INSERT ON graph_contact_folder_checkpoints
        WHEN NEW.generation<>1 OR
             EXISTS(SELECT 1 FROM graph_contact_folder_checkpoints prior
                WHERE prior.account_id=NEW.account_id COLLATE BINARY
                  AND prior.account_incarnation_id=NEW.account_incarnation_id COLLATE BINARY
                  AND prior.scope_kind=NEW.scope_kind COLLATE BINARY
                  AND prior.scope_folder_id=NEW.scope_folder_id COLLATE BINARY
                  AND prior.folder_kind=NEW.folder_kind COLLATE BINARY
                  AND prior.folder_id=NEW.folder_id COLLATE BINARY) OR
             NOT EXISTS(SELECT 1 FROM accounts a
            WHERE a.id=NEW.account_id COLLATE BINARY
              AND a.provider_kind='MicrosoftGraph'
              AND a.account_incarnation_id=NEW.account_incarnation_id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'Graph cursor requires the current account incarnation'); END;

        CREATE TRIGGER graph_contact_checkpoint_update_generation
        BEFORE UPDATE ON graph_contact_folder_checkpoints
        WHEN NEW.account_id IS NOT OLD.account_id OR
             NEW.account_incarnation_id IS NOT OLD.account_incarnation_id OR
             NEW.tenant_id IS NOT OLD.tenant_id OR
             NEW.user_object_id IS NOT OLD.user_object_id OR
             NEW.issuer IS NOT OLD.issuer OR
             NEW.scope_kind IS NOT OLD.scope_kind OR
             NEW.scope_folder_id IS NOT OLD.scope_folder_id OR
             NEW.folder_kind IS NOT OLD.folder_kind OR
             NEW.folder_id IS NOT OLD.folder_id OR
             NEW.inventory_run_id IS OLD.inventory_run_id OR
             NEW.issuance_id IS OLD.issuance_id OR
             NEW.generation IS NOT OLD.generation+1
        BEGIN SELECT RAISE(ABORT,'Graph cursor generation or principal changed'); END;

        CREATE TRIGGER graph_contact_claim_insert_account_and_contact
        BEFORE INSERT ON graph_contact_link_claims
        WHEN EXISTS(SELECT 1 FROM graph_contact_link_claims prior
                WHERE prior.contact_id=NEW.contact_id COLLATE BINARY OR
                     (prior.account_id=NEW.account_id COLLATE BINARY AND
                      prior.account_incarnation_id=NEW.account_incarnation_id COLLATE BINARY AND
                      prior.folder_kind=NEW.folder_kind COLLATE BINARY AND
                      prior.folder_id=NEW.folder_id COLLATE BINARY AND
                      prior.provider_contact_id=NEW.provider_contact_id COLLATE BINARY)) OR
             NOT EXISTS(SELECT 1 FROM accounts a
            WHERE a.id=NEW.account_id COLLATE BINARY
              AND a.provider_kind='MicrosoftGraph'
              AND a.account_incarnation_id=NEW.account_incarnation_id COLLATE BINARY) OR
             NOT EXISTS(SELECT 1 FROM contacts c
                WHERE c.id=NEW.contact_id COLLATE BINARY
                  AND c.source_account_id=NEW.account_id COLLATE BINARY
                  AND c.external_uid IS NULL) OR
             EXISTS(SELECT 1 FROM contacts legacy
                WHERE legacy.source_account_id=NEW.account_id COLLATE BINARY
                  AND legacy.external_uid=NEW.provider_contact_id COLLATE BINARY)
        BEGIN SELECT RAISE(ABORT,'Graph contact link lacks current custody or has a legacy claim'); END;

        -- Ordinary contact edits cannot silently reassign a v2 link to a
        -- different account or turn it into an unqualified legacy link.
        CREATE TRIGGER graph_contact_claim_contact_update
        BEFORE UPDATE OF source_account_id, external_uid ON contacts
        WHEN EXISTS(SELECT 1 FROM graph_contact_link_claims claim
            WHERE claim.contact_id=NEW.id COLLATE BINARY AND
                  (claim.account_id IS NOT NEW.source_account_id OR
                   NEW.external_uid IS NOT NULL))
        BEGIN SELECT RAISE(ABORT,'A Graph contact claim cannot be rebound'); END;

        CREATE TRIGGER graph_contact_claim_update_immutable
        BEFORE UPDATE ON graph_contact_link_claims
        BEGIN SELECT RAISE(ABORT,'Graph contact link claims are immutable'); END;

        CREATE VIEW graph_contact_unclaimed_for_review AS
        SELECT c.id AS contact_id, c.source_account_id AS account_id,
               c.external_uid AS provider_contact_id,
               (SELECT COUNT(*) FROM contacts peer
                WHERE peer.source_account_id=c.source_account_id COLLATE BINARY
                  AND peer.external_uid=c.external_uid COLLATE BINARY) AS matching_link_count
        FROM contacts c JOIN accounts a ON a.id=c.source_account_id COLLATE BINARY
        WHERE a.provider_kind='MicrosoftGraph' AND
              NOT EXISTS(SELECT 1 FROM graph_contact_link_claims claim
                         WHERE claim.contact_id=c.id COLLATE BINARY);
        """;
}
