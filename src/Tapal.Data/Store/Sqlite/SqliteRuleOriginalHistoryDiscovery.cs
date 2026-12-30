using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Shared bounded discovery is read-only and uses the caller's existing
    // transaction. It owns its actual commands/readers, never a lifecycle.
    private static async Task<IReadOnlyList<OriginalHistoryRowIdentity>> ReadBoundedOriginalHistoryIdentitiesAsync(
        SqliteConnection connection, SqliteTransaction transaction, int count,
        bool hasCaptures, bool hasUndos, CancellationToken cancellationToken)
    {
        SqliteCommand? command = null; SqliteDataReader? rowReader = null;
        IReadOnlyList<OriginalHistoryRowIdentity>? result = null; Exception? first = null;
        try
        {
            // Preflight aggregate raw bytes before materializing any payload.
            // <=2MiB is a finite history read budget, not 1024 one-MiB promises.
            command = CreateCommand(connection, hasUndos ? """
                SELECT COALESCE(SUM(size),0) FROM (
                    SELECT CASE WHEN typeof(roster_bytes)='blob' AND length(roster_bytes) BETWEEN 1 AND 1048576
                        AND (receipt_bytes IS NULL OR typeof(receipt_bytes)='blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)
                        THEN length(roster_bytes)+COALESCE(length(receipt_bytes),0) ELSE 2097153 END AS size FROM rule_original_executions
                    UNION ALL SELECT CASE WHEN typeof(capture_bytes)='blob' AND length(capture_bytes) BETWEEN 1 AND 1048576
                        THEN length(capture_bytes) ELSE 2097153 END AS size FROM rule_original_preview_captures
                    UNION ALL SELECT CASE WHEN typeof(undo_bytes)='blob' AND length(undo_bytes) BETWEEN 1 AND 1048576
                        AND (receipt_bytes IS NULL OR typeof(receipt_bytes)='blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)
                        THEN length(undo_bytes)+COALESCE(length(receipt_bytes),0) ELSE 2097153 END AS size FROM rule_original_undos LIMIT 1025
                );
                """ : hasCaptures ? """
                SELECT COALESCE(SUM(size), 0) FROM (
                    SELECT CASE WHEN typeof(roster_bytes) = 'blob' AND length(roster_bytes) BETWEEN 1 AND 1048576
                        AND (receipt_bytes IS NULL OR typeof(receipt_bytes) = 'blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)
                        THEN length(roster_bytes) + COALESCE(length(receipt_bytes), 0) ELSE 2097153 END AS size
                    FROM rule_original_executions
                    UNION ALL
                    SELECT CASE WHEN typeof(capture_bytes) = 'blob' AND length(capture_bytes) BETWEEN 1 AND 1048576
                        THEN length(capture_bytes) ELSE 2097153 END AS size FROM rule_original_preview_captures
                    LIMIT 1025
                );
                """ : """
                SELECT COALESCE(SUM(size), 0) FROM (
                    SELECT CASE WHEN typeof(roster_bytes) = 'blob' AND length(roster_bytes) BETWEEN 1 AND 1048576
                        AND (receipt_bytes IS NULL OR typeof(receipt_bytes) = 'blob' AND length(receipt_bytes) BETWEEN 1 AND 1048576)
                        THEN length(roster_bytes) + COALESCE(length(receipt_bytes), 0) ELSE 2097153 END AS size
                    FROM rule_original_executions LIMIT 1025
                );
                """, transaction);
            if (await command.ExecuteScalarAsync(cancellationToken) is not long total || total is < 0 or > 2097152)
                throw new InvalidDataException("Complete original history exceeds its finite payload budget.");
            var retiredBudget = command; command = null; await RetireProfileSqlResourceAsync(retiredBudget);
            var projection = """
                SELECT execution_id, database_epoch, profile_fingerprint, request_fingerprint, roster_sha256, 1 AS format
                FROM rule_original_executions
                """;
            var futureShape=await ScalarAsync<long>(connection,
                "SELECT COUNT(*) FROM schema_migrations WHERE id=$id;",cancellationToken,transaction,
                [("$id",SqliteSchema.FutureRuleExecutionMigrationId)])==1;
            if(futureShape)projection=projection.Replace("1 AS format",
                "CASE WHEN typeof(roster_format)='integer' AND roster_format IN(1,4) THEN roster_format ELSE 0 END AS format",
                StringComparison.Ordinal);
            if (hasCaptures) projection += "\n" + """
                UNION ALL SELECT execution_id, database_epoch, profile_fingerprint, request_fingerprint, capture_sha256,
                    CASE WHEN typeof(format_version)='integer' AND format_version IN (2,5) THEN format_version ELSE 0 END AS format
                FROM rule_original_preview_captures
                """;
            if (hasUndos) projection += "\n" + """
                UNION ALL SELECT undo_id AS execution_id,database_epoch,profile_fingerprint,undo_sha256 AS request_fingerprint,
                    undo_sha256 AS roster_sha256,3 AS format FROM rule_original_undos
                """;
            command = CreateCommand(connection, "SELECT " + """
                CASE WHEN typeof(execution_id) = 'text' AND length(CAST(execution_id AS BLOB)) = 32 AND instr(execution_id, char(0)) = 0 THEN execution_id ELSE NULL END,
                CASE WHEN typeof(database_epoch) = 'text' AND length(CAST(database_epoch AS BLOB)) = 32 AND instr(database_epoch, char(0)) = 0 THEN database_epoch ELSE NULL END,
                CASE WHEN typeof(profile_fingerprint) = 'text' AND length(CAST(profile_fingerprint AS BLOB)) = 64 AND instr(profile_fingerprint, char(0)) = 0 THEN profile_fingerprint ELSE NULL END,
                CASE WHEN typeof(request_fingerprint) = 'text' AND length(CAST(request_fingerprint AS BLOB)) = 64 AND instr(request_fingerprint, char(0)) = 0 THEN request_fingerprint ELSE NULL END,
                CASE WHEN typeof(roster_sha256) = 'text' AND length(CAST(roster_sha256 AS BLOB)) = 64 AND instr(roster_sha256, char(0)) = 0 THEN roster_sha256 ELSE NULL END,
                format FROM (
                """ + projection + ") ORDER BY execution_id COLLATE BINARY LIMIT 1025;", transaction);
            rowReader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            var identities = new List<OriginalHistoryRowIdentity>(count); var ids = new HashSet<string>(StringComparer.Ordinal);
            while (await rowReader.ReadAsync(cancellationToken))
            {
                for (var index = 0; index < 5; index++) if (rowReader.IsDBNull(index))
                    throw new InvalidDataException("Original history contains malformed identity data.");
                var row = new OriginalHistoryRowIdentity(rowReader.GetString(0), rowReader.GetString(1), rowReader.GetString(2),
                    rowReader.GetString(3), rowReader.GetString(4), rowReader.GetInt32(5));
                if (!IsLowerHex(row.Id, 32) || !IsLowerHex(row.Epoch, 32) || !IsLowerHex(row.Profile, 64) ||
                    !IsLowerHex(row.RequestHash, 64) || !IsLowerHex(row.RosterHash, 64) ||
                    row.Format is not (1 or 2 or 3 or 4 or 5) || !ids.Add(row.Id))
                    throw new InvalidDataException("Original history contains ambiguous identity data.");
                identities.Add(row);
            }
            var retiredReader = rowReader; rowReader = null; await RetireProfileSqlResourceAsync(retiredReader);
            var retiredCommand = command; command = null; await RetireProfileSqlResourceAsync(retiredCommand);
            if (identities.Count != count) throw new InvalidDataException("Original history discovery is incomplete.");
            result = identities.AsReadOnly();
        }
        catch (Exception error) { first = error; ProfileMutationDomain.RecordCurrentBodyFailure(error); }
        finally
        {
            if (rowReader is not null) try { await RetireProfileSqlResourceAsync(rowReader); } catch (Exception error) { first ??= error; }
            if (command is not null) try { await RetireProfileSqlResourceAsync(command); } catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result!;
    }
}
