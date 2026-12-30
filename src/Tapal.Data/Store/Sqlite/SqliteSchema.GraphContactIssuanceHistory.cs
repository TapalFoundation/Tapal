namespace Tapal.Data.Store.Sqlite;

public static partial class SqliteSchema
{
    public const string GraphContactIssuanceHistoryMigrationId = "0079_graph_contact_issuance_history";

    // No pre-migration cursor has durable provider-issuance provenance, even
    // generation one. Do not backfill mutable checkpoints into trusted history.
    // Only a post-migration atomic effects+ledger+checkpoint commit can start
    // a replayable selected-folder lineage. Retain IDs and exact URL digests,
    // not historical opaque delta URLs.
    public const string GraphContactIssuanceHistoryMigrationSql = """
        CREATE TABLE graph_contact_folder_issuances (
            account_id TEXT NOT NULL REFERENCES accounts(id) ON DELETE CASCADE,
            account_incarnation_id TEXT NOT NULL
                CHECK(typeof(account_incarnation_id)='text' AND
                      length(account_incarnation_id)=32 AND
                      account_incarnation_id NOT GLOB '*[^0-9a-f]*'),
            folder_id TEXT NOT NULL
                CHECK(typeof(folder_id)='text' AND length(folder_id)>0 AND
                      length(CAST(folder_id AS BLOB))<=2048),
            generation INTEGER NOT NULL CHECK(typeof(generation)='integer' AND generation>0),
            inventory_run_id TEXT NOT NULL
                CHECK(typeof(inventory_run_id)='text' AND length(inventory_run_id)=32 AND
                      inventory_run_id NOT GLOB '*[^0-9a-f]*' AND
                      inventory_run_id<>'00000000000000000000000000000000'),
            issuance_id TEXT NOT NULL
                CHECK(typeof(issuance_id)='text' AND length(issuance_id)=32 AND
                      issuance_id NOT GLOB '*[^0-9a-f]*' AND
                      issuance_id<>'00000000000000000000000000000000'),
            terminal_link_sha256 TEXT NOT NULL
                CHECK(typeof(terminal_link_sha256)='text' AND
                      length(terminal_link_sha256)=64 AND
                      terminal_link_sha256 NOT GLOB '*[^0-9a-f]*'),
            PRIMARY KEY(account_id,account_incarnation_id,folder_id,generation),
            UNIQUE(account_id,account_incarnation_id,issuance_id)
        ) WITHOUT ROWID;

        """;
}
