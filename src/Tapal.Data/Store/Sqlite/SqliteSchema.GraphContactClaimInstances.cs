using System.Text;

namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GraphContactClaimInstancesMigrationId = "0114_graph_contact_claim_instances";
    public const string GraphContactClaimInstancesMigrationFingerprint = "dcde5de08cd12a604fdc82fd39414f1e76a3e4578215209ef26bfa9b170dee0b";
    public const string GraphContactClaimInstancesTableFingerprint = "e3b357a52a1ba2087b3b75825464b53e4a8972ca475bebd7d77a7c982d287095";

    // Local instance issuance only. The original migration transaction owns the
    // complete replacement and receipt. No captured provider authority is adopted.
    public static string BuildGraphContactClaimInstancesMigrationSql() => """
        CREATE TEMP TABLE tapal_graph_claims_snapshot114 AS SELECT * FROM graph_contact_link_claims;
        DROP VIEW graph_contact_unclaimed_for_review;
        DROP TRIGGER graph_contact_claim_insert_account_and_contact;
        DROP TRIGGER graph_contact_claim_contact_update;
        DROP TRIGGER graph_contact_claim_update_immutable;
        DROP TABLE graph_contact_link_claims;
        """ + "\n" + GraphContactClaimInstancesTableSql + "\n" + """
        INSERT INTO graph_contact_link_claims (account_id,account_incarnation_id,tenant_id,user_object_id,folder_kind,folder_id,provider_contact_id,contact_id,reported_parent_folder_id,claim_instance_id)
            SELECT account_id,account_incarnation_id,tenant_id,user_object_id,folder_kind,folder_id,provider_contact_id,contact_id,reported_parent_folder_id,lower(hex(randomblob(16))) FROM temp.tapal_graph_claims_snapshot114;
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
        DROP TABLE temp.tapal_graph_claims_snapshot114;
        """ + "\n" + BuildGraphClaimRestoreCatalog114Migration();

    public const string GraphContactClaimInstancesTableSql = """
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
                    claim_instance_id TEXT NOT NULL CHECK(typeof(claim_instance_id)='text' AND length(claim_instance_id)=32
                        AND claim_instance_id NOT GLOB '*[^0-9a-f]*' AND claim_instance_id<>'00000000000000000000000000000000'),
                    CHECK((folder_kind='default' AND folder_id='') OR
                          (folder_kind='named' AND length(folder_id)>0)),
                    PRIMARY KEY(account_id, account_incarnation_id,
                                folder_kind, folder_id, provider_contact_id)
                );
        """;

    public static string BuildGraphClaimRestoreCatalog114Schema() =>
        BuildSpecialFolderPolicyRestoreCatalog113Schema()
            .Replace("<=113", "<=114", StringComparison.Ordinal)
            .Replace("BETWEEN 94 AND 113", "BETWEEN 94 AND 114", StringComparison.Ordinal);

    public static string BuildGraphClaimRestoreCatalog114Migration()
    {
        string[] tables =
        [
            "restore_import_items_v10",
            "restore_import_quarantine_items_v10",
            "restore_import_item_observations_v10",
            "restore_import_typed_identity_maps_v10"
        ];
        var sql = new StringBuilder();
        foreach (var table in tables)
            sql.Append("CREATE TEMP TABLE tapal_").Append(table).Append("_snapshot114 AS SELECT * FROM ").Append(table).AppendLine(";");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE ").Append(table).AppendLine(";");
        sql.AppendLine(BuildGraphClaimRestoreCatalog114Schema());
        foreach (var table in tables)
            sql.Append("INSERT INTO ").Append(table).Append(" SELECT * FROM tapal_").Append(table).AppendLine("_snapshot114;");
        foreach (var table in tables.Reverse())
            sql.Append("DROP TABLE temp.tapal_").Append(table).AppendLine("_snapshot114;");
        return sql.ToString();
    }
}
