using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

/// <summary>
/// Bounded, read-only Stop header discovery. It shares the D3 receipt reader's
/// exact-scope and canonical-text checks but does not expose ticket tokens.
/// </summary>
public sealed partial class SqliteLocalMailStore : IProviderContentStopOperationDiscovery
{
    private const int MaximumProviderStopDiscoveryPageSize = 64;

    public async Task<ProviderContentStopDiscoveryReadResult> DiscoverProviderContentStopOperationsAsync(
        string accountId, string accountIncarnationId,
        ProviderContentStopDiscoveryCursor? cursor, int limit,
        CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        if (!StopGuid(accountIncarnationId))
            throw new ArgumentException("A canonical account incarnation is required.", nameof(accountIncarnationId));
        if (limit is < 1 or > MaximumProviderStopDiscoveryPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        if (cursor is not null &&
            (!string.Equals(cursor.AccountId, accountId, StringComparison.Ordinal) ||
             !string.Equals(cursor.AccountIncarnationId, accountIncarnationId, StringComparison.Ordinal) ||
             cursor.CreatedAtUtc.Offset != TimeSpan.Zero || cursor.OperationId == Guid.Empty))
            throw new ArgumentException("The cursor must name this exact account incarnation and a canonical position.",
                nameof(cursor));
        cancellationToken.ThrowIfCancellationRequested();
        // Discovery must not initialize a missing database or create a mailbox key.
        if (!File.Exists(options.DatabasePath)) return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held);
        try
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                if (!File.Exists(options.DatabasePath)) return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held);
                if (options.EncryptAtRest)
                {
                    if (secretStore is null) return DiscoveryRead(ProviderContentStopDiscoveryReadKind.KeyUnavailable);
                    string? existingKey;
                    try { existingKey = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken); }
                    catch (OperationCanceledException) { throw; }
                    catch (OutOfMemoryException) { throw; }
                    catch (Exception) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.KeyUnavailable); }
                    if (string.IsNullOrWhiteSpace(existingKey))
                        return DiscoveryRead(ProviderContentStopDiscoveryReadKind.KeyUnavailable);
                }
                var connection = await OpenRetentionPreviewConnectionAsync(cancellationToken);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        // Schema, live incarnation, and every header use one pinned read snapshot.
                        if (!await HasStopJournalSchemaAsync(connection, transaction, cancellationToken))
                            return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held);
                        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken);
                        if (await ScalarAsync<long>(connection,
                                "SELECT COUNT(*) FROM accounts WHERE id IS $account;", cancellationToken,
                                transaction, ("$account", accountId)) != 1)
                            return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held);
                        var liveIncarnation = await ReadProviderFetchAccountIncarnationAsync(
                            connection, transaction, accountId, encoding, cancellationToken);
                        if (!string.Equals(liveIncarnation, accountIncarnationId, StringComparison.Ordinal))
                            return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held);

                        var operations = await ReadStopDiscoveryPageAsync(connection, transaction,
                            accountId, accountIncarnationId, cursor, limit, encoding, cancellationToken);
                        if (operations is null) return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Malformed);
                        await transaction.CommitAsync(cancellationToken);
                        var hasMore = operations.Count > limit;
                        if (hasMore) operations.RemoveAt(limit); // the validated lookahead is never published
                        return new(ProviderContentStopDiscoveryReadKind.Complete,
                            new ProviderContentStopDiscoveryPage(accountId, accountIncarnationId,
                                operations.ToArray(), hasMore));

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (OperationCanceledException) { throw; }
        catch (OutOfMemoryException) { throw; }
        catch (InvalidDataException) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Malformed); }
        catch (InvalidCastException) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Malformed); }
        catch (FormatException) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Malformed); }
        catch (OverflowException) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Malformed); }
        // A busy or unreadable database does not establish an empty page.
        catch (Exception) { return DiscoveryRead(ProviderContentStopDiscoveryReadKind.Held); }
    }

    private static ProviderContentStopDiscoveryReadResult DiscoveryRead(
        ProviderContentStopDiscoveryReadKind kind) => new(kind);

    private static async Task<List<ProviderContentStopDiscoveredOperation>?> ReadStopDiscoveryPageAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string accountIncarnationId, ProviderContentStopDiscoveryCursor? cursor,
        int limit, Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(operation_id)='text' AND length(CAST(operation_id AS BLOB))=32
                    THEN CAST(operation_id AS BLOB) END, typeof(operation_id),
                CASE WHEN typeof(account_id)='text' AND length(CAST(account_id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(account_id AS BLOB) END, typeof(account_id),
                CASE WHEN typeof(account_incarnation_id)='text' AND length(CAST(account_incarnation_id AS BLOB))=32
                    THEN CAST(account_incarnation_id AS BLOB) END, typeof(account_incarnation_id),
                total_tickets, typeof(total_tickets),
                CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=16
                    THEN CAST(state AS BLOB) END, typeof(state),
                CASE WHEN typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(created_at_utc AS BLOB) END, typeof(created_at_utc),
                CASE WHEN typeof(ready_at_utc)='text' AND length(CAST(ready_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(ready_at_utc AS BLOB) END, typeof(ready_at_utc)
            FROM provider_content_stop_operations
            WHERE account_id IS $account AND account_incarnation_id IS $incarnation
              AND ($afterCreated IS NULL OR created_at_utc COLLATE BINARY > $afterCreated
                   OR (created_at_utc COLLATE BINARY = $afterCreated
                       AND operation_id COLLATE BINARY > $afterOperation))
            ORDER BY created_at_utc COLLATE BINARY, operation_id COLLATE BINARY
            LIMIT $probeLimit;
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$incarnation", accountIncarnationId);
            AddParameter(command, "$afterCreated", cursor is null ? null : FormatInstant(cursor.CreatedAtUtc));
            AddParameter(command, "$afterOperation", cursor is null ? null : cursor.OperationId.ToString("N"));
            AddParameter(command, "$probeLimit", limit + 1);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                var result = new List<ProviderContentStopDiscoveredOperation>(limit + 1);
                while (await reader.ReadAsync(ct))
                {
                    var operationText = StopText(reader, 0, 1, encoding);
                    var storedAccount = StopText(reader, 2, 3, encoding);
                    var storedIncarnation = StopText(reader, 4, 5, encoding);
                    var state = StopText(reader, 8, 9, encoding);
                    var createdText = StopText(reader, 10, 11, encoding);
                    var readyText = StopText(reader, 12, 13, encoding);
                    if (!StopGuid(operationText) ||
                        !string.Equals(storedAccount, accountId, StringComparison.Ordinal) ||
                        !string.Equals(storedIncarnation, accountIncarnationId, StringComparison.Ordinal) ||
                        reader.GetString(7) != "integer" || reader.GetInt64(6) is < 1 or > 512 ||
                        state != "Ready" || !StopTime(createdText, out var created) ||
                        !StopTime(readyText, out var ready))
                        return null; // discard the entire page, including any valid prefix
                    var operationId = Guid.ParseExact(operationText!, "N");
                    result.Add(new(operationId, created, ready, (int)reader.GetInt64(6)));
                }
                return result;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
