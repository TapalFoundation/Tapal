using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Every cursor predating migration 0079 lacks issuance provenance and
    // fails this check. The count/min/max proof is
    // exact because the ledger primary key makes each generation unique.
    private async Task<bool> HasCompleteGraphContactIssuanceHistoryAsync(
        SqliteConnection connection, SqliteTransaction transaction,
        GraphContactFolderCustodyQuery query, GraphContactFolderCursor cursor,
        CancellationToken cancellationToken)
    {
        var history = CreateCommand(connection, """
            SELECT COUNT(*), MIN(generation), MAX(generation),
                   COALESCE(SUM(CASE WHEN generation=$generation
                       AND inventory_run_id=$inventoryRunId COLLATE BINARY
                       AND issuance_id=$issuanceId COLLATE BINARY
                       AND terminal_link_sha256=$terminalDigest COLLATE BINARY
                       THEN 1 ELSE 0 END),0)
            FROM graph_contact_folder_issuances
            WHERE account_id=$accountId COLLATE BINARY
              AND account_incarnation_id=$incarnation COLLATE BINARY
              AND folder_id=$folderId COLLATE BINARY;
            """, transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(history);
        try
        {
            AddParameter(history, "$generation", cursor.Generation);
            AddParameter(history, "$inventoryRunId", cursor.InventoryRunId.ToString("N"));
            AddParameter(history, "$issuanceId", cursor.IssuanceId.ToString("N"));
            AddParameter(history, "$terminalDigest", GraphContactTerminalLinkDigest(cursor.TerminalDeltaLink));
            AddParameter(history, "$accountId", query.AccountId);
            AddParameter(history, "$incarnation", query.AccountIncarnationId);
            AddParameter(history, "$folderId", query.NamedFolderId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await history.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical2 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return false;
                return reader.GetInt64(0) == cursor.Generation &&
                       !reader.IsDBNull(1) && reader.GetInt64(1) == 1 &&
                       !reader.IsDBNull(2) && reader.GetInt64(2) == cursor.Generation &&
                       reader.GetInt64(3) == 1;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string GraphContactTerminalLinkDigest(string terminalLink) =>
        Convert.ToHexStringLower(SHA256.HashData(StrictGraphFolderUtf8.GetBytes(terminalLink)));
}
