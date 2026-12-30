using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

/// <summary>Private 0091 tombstone observation; it never returns replay tokens.</summary>
public sealed partial class SqliteLocalMailStore
{
    private enum StopRetirementSchemaKind { Absent, Available, Held }

    private static async Task<StopRetirementSchemaKind> ReadStopRetirementSchemaAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        var tableCount = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN
                ('provider_content_stop_retired_operations',
                 'provider_content_stop_retired_tokens',
                 'provider_content_stop_ordinary_retirement_admissions');
            """, ct, transaction);
        var migrationCount = await ScalarAsync<long>(connection,
            "SELECT COUNT(*) FROM schema_migrations WHERE id=$id;", ct, transaction,
            ("$id", SqliteSchema.ProviderContentStopOrdinaryRetirementMigrationId));
        if (tableCount == 0 && migrationCount == 0) return StopRetirementSchemaKind.Absent;
        if (tableCount == 3 && migrationCount == 1) return StopRetirementSchemaKind.Available;
        return StopRetirementSchemaKind.Held;
    }

    private static async Task<ProviderContentStopReceiptReadResult> ReadStopRetiredOperationAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        string accountId, string accountIncarnationId, Encoding encoding, CancellationToken ct)
    {
        int total;
        DateTimeOffset retiredAt;
        {
            var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(account_id)='text' AND length(CAST(account_id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(account_id AS BLOB) END, typeof(account_id),
                CASE WHEN typeof(account_incarnation_id)='text' AND length(CAST(account_incarnation_id AS BLOB))=32
                    THEN CAST(account_incarnation_id AS BLOB) END, typeof(account_incarnation_id),
                total_tickets, typeof(total_tickets),
                CASE WHEN typeof(retired_at_utc)='text' AND length(CAST(retired_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(retired_at_utc AS BLOB) END, typeof(retired_at_utc)
            FROM provider_content_stop_retired_operations
            WHERE operation_id=$operation AND account_id IS $account
                AND account_incarnation_id IS $incarnation;
            """, transaction);
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$operation", operationId.ToString("N"));
                AddParameter(command, "$account", accountId);
                AddParameter(command, "$incarnation", accountIncarnationId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical2 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct))
                        return new(ProviderContentStopReceiptReadKind.Missing);
                    var storedAccount = StopText(reader, 0, 1, encoding);
                    var storedIncarnation = StopText(reader, 2, 3, encoding);
                    var retiredText = StopText(reader, 6, 7, encoding);
                    if (!string.Equals(storedAccount, accountId, StringComparison.Ordinal) ||
                        !string.Equals(storedIncarnation, accountIncarnationId, StringComparison.Ordinal) ||
                        reader.GetString(5) != "integer" || reader.GetInt64(4) is < 1 or > 512 ||
                        !StopTime(retiredText, out retiredAt))
                        return new(ProviderContentStopReceiptReadKind.Malformed);
                    total = (int)reader.GetInt64(4);
                    if (await reader.ReadAsync(ct)) return new(ProviderContentStopReceiptReadKind.Malformed);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (!await HasExactRetiredReservationsAsync(connection, transaction,
                operationId, accountId, accountIncarnationId, total, encoding, ct))
            return new(ProviderContentStopReceiptReadKind.Malformed);
        return new(ProviderContentStopReceiptReadKind.Retired,
            RetiredOperation: new ProviderContentStopRetiredOperationReceipt(
                operationId, accountId, accountIncarnationId, total, retiredAt));
    }

    private static async Task<bool> HasExactRetiredReservationsAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        string accountId, string accountIncarnationId, int expectedCount,
        Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(fetch_token)='text' AND length(CAST(fetch_token AS BLOB))=32
                    THEN CAST(fetch_token AS BLOB) END, typeof(fetch_token),
                CASE WHEN typeof(fetch_created_at_utc)='text' AND length(CAST(fetch_created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(fetch_created_at_utc AS BLOB) END, typeof(fetch_created_at_utc),
                EXISTS(SELECT 1 FROM provider_content_fetch_tickets fetch
                    WHERE fetch.token IS reservation.fetch_token
                        AND fetch.created_at_utc IS reservation.fetch_created_at_utc
                        AND fetch.account_id IS $account
                        AND fetch.account_incarnation_id IS $incarnation)
            FROM provider_content_stop_retired_tokens reservation
            WHERE operation_id=$operation LIMIT 513;
            """, transaction);
        await using var profilePhysical3 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$operation", operationId.ToString("N"));
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$incarnation", accountIncarnationId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical4 = RetainProfileSqlResource(reader);
            try
            {
                var count = 0;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (await reader.ReadAsync(ct))
                {
                    if (count >= expectedCount) return false;
                    var token = StopText(reader, 0, 1, encoding);
                    var issuerTime = StopText(reader, 2, 3, encoding);
                    if (!StopGuid(token) || !seen.Add(token!) ||
                        !StopTime(issuerTime, out _) || reader.GetInt64(4) != 1) return false;
                    count++;
                }
                return count == expectedCount;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
