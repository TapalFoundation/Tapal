using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class SqliteLocalTaskStore
{
    public Task<LocalTaskItem?> ObserveReferenceAsync(LocalTaskReference reference, CancellationToken cancellationToken) =>
        LocalTaskReferenceObservation.ObserveAsync(this, reference, cancellationToken);

    public Task<LocalTaskItem?> TryAdoptReferenceIfCurrentAsync(LocalTaskItem expected, CancellationToken cancellationToken) =>
        TryMutateIfCurrentAsync(expected, static task => task, cancellationToken, adoptIncarnation: true);

    private static async Task EnsureTaskIdentitySchemaAsync(SqliteConnection connection, bool hasIncarnation,
        CancellationToken cancellationToken)
    {
        var transaction = await CreateTaskPhysicalAsync(async () =>
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false));
        await using var transactionOwner = RetainTaskPhysical(transaction);
        try
        {
            var command = CreateTaskPhysical(() => connection.CreateCommand());
            await using var commandOwner = RetainTaskPhysical(command);
            try
            {
                command.Transaction = transaction;
                if (!hasIncarnation)
                {
                    command.CommandText = TaskIncarnationColumn.AddStatement;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                command.Parameters.AddWithValue("$storeKey", LocalTaskIdentityState.StoreMetadataKey);
                command.Parameters.AddWithValue("$counterKey", LocalTaskIdentityState.CounterMetadataKey);
                command.CommandText = "SELECT COUNT(*) FROM local_task_metadata WHERE key IN ($storeKey, $counterKey);";
                var present = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                if (present == 0)
                {
                    command.CommandText = "SELECT (SELECT COUNT(*) FROM local_tasks WHERE task_incarnation IS NOT NULL) + (SELECT COUNT(*) FROM local_task_lists);";
                    if (Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture) != 0)
                        throw new InvalidDataException("The task lifetime allocator was lost; existing claims cannot be rebased.");
                    command.CommandText = """
                        INSERT INTO local_task_metadata(key, value) VALUES ($storeKey, $store), ($counterKey, '0');
                        """;
                    command.Parameters.AddWithValue("$store", LocalTaskIdentityState.Create().StoreIncarnationId);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                else if (present != 2)
                    throw new InvalidDataException("The task lifetime allocator is incomplete and was left unchanged.");
                _ = await ReadTaskIdentityAsync(connection, transaction, cancellationToken);
                command.CommandText = TaskIncarnationIndex.CreateStatement;
                await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
        }
        catch (Exception body) { transactionOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }

    private static async Task<LocalTaskIdentityState> ReadTaskIdentityAsync(SqliteConnection connection,
        SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var commandOwner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT
                    (SELECT value FROM local_task_metadata WHERE key = $storeKey),
                    (SELECT value FROM local_task_metadata WHERE key = $counterKey);
                """;
            command.Parameters.AddWithValue("$storeKey", LocalTaskIdentityState.StoreMetadataKey);
            command.Parameters.AddWithValue("$counterKey", LocalTaskIdentityState.CounterMetadataKey);
            var reader = await CreateTaskPhysicalAsync(() => command.ExecuteReaderAsync(cancellationToken));
            await using var readerOwner = RetainTaskPhysical(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) throw new InvalidDataException("The task lifetime allocator is unavailable.");
                var result = LocalTaskIdentityState.Parse(ReadString(reader, 0), ReadString(reader, 1));
                if (await reader.ReadAsync(cancellationToken)) throw new InvalidDataException("The task lifetime allocator is ambiguous.");
                return result;
            }
            catch (Exception body) { readerOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
        }
        catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }

    private static async Task<LocalTaskIdentityState> AllocateTaskIdentityAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var original = await ReadTaskIdentityAsync(connection, transaction, cancellationToken);
        var next = original.Allocate();
        var command = CreateTaskPhysical(() => connection.CreateCommand());
        await using var commandOwner = RetainTaskPhysical(command);
        try
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE local_task_metadata SET value = $next WHERE key = $key AND value = $original COLLATE BINARY;";
            command.Parameters.AddWithValue("$key", LocalTaskIdentityState.CounterMetadataKey);
            command.Parameters.AddWithValue("$next", next.LastIncarnation.ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$original", original.LastIncarnation.ToString(CultureInfo.InvariantCulture));
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidDataException("The task lifetime allocator changed before the original create.");
            return next;
        }
        catch (Exception body) { commandOwner.RecordBodyFailure(body); RecordTaskMutationBodyFailure(body); throw; }
    }
}
