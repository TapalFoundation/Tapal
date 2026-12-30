using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Historical source observation has its own private readonly open. The
    // normal selected open's current-epoch/effect fence remains unchanged.
    // Configured source identity is not substituted for a physically read epoch.
    private Task<SqliteConnection> OpenOriginalSourceReadConnectionAsync(SourceSnapshotResult retained)
    {
        var operation = retained.Operation;
        lock (sourceSnapshotGate)
            if (!ReferenceEquals(operation.Store, this) || !sourceSnapshotOperations.Contains(operation))
                throw SourceSnapshotHeld();
        return operation.StartConnectionReadAsync();
    }

    private async Task<SqliteConnection> OpenOriginalSourceReadConnectionCoreAsync(SourceSnapshotResult retained, Task actualStart)
    {
        await actualStart.ConfigureAwait(false);
        SqliteConnection? connection = null;
        Exception? first = null;
        try
        {
            RequireSelectedProfileFiles();
            if (!options.EncryptAtRest || options.RequiredExistingProfile is null || secretStore is null)
                throw new SourceSnapshotKeyUnavailableException();
            // Existing-item-only: no generic GetOrCreate, key cache, fallback,
            // profile creation, permission changes or database initialization.
            var key = await ProfileSecretRead.ReadAsync(secretStore, options.EncryptionKeyName,
                GetActualProfileSqlPhysicalLoan(typeof(ProfileSecretRead)) ?? throw SourceSnapshotHeld(),
                CancellationToken.None, error => retained.Record(error,
                    Tapal.Core.Contracts.RuleOriginalSourceSnapshotFault.SqlOpen)).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(key)) throw new SourceSnapshotKeyUnavailableException();
            SqliteRuntime.Initialize();
            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = options.DatabasePath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString()));
            await connection.OpenAsync(CancellationToken.None).ConfigureAwait(false);
            await ExecuteOriginalSourceOpenCommandAsync(connection,
                $"PRAGMA key = '{EscapePragmaString(key)}';", retained).ConfigureAwait(false);
            await RequireOriginalSourceCipherAsync(connection, retained).ConfigureAwait(false);
            RequireSelectedProfileFiles();
            return connection;
        }
        catch (Exception error)
        {
            first = error;
            retained.Record(error, error is SourceSnapshotKeyUnavailableException ?
                Tapal.Core.Contracts.RuleOriginalSourceSnapshotFault.SqlKeyUnavailable :
                Tapal.Core.Contracts.RuleOriginalSourceSnapshotFault.SqlOpen);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
        }
        // The actual source connection factory is already retained before open.
        // Its final close is ordered behind native and SQL-child retirement,
        // including an open failure that escapes before returning the connection.
        ExceptionDispatchInfo.Capture(first!).Throw();
        throw new InvalidOperationException();
    }

    private sealed class SourceSnapshotKeyUnavailableException : InvalidOperationException
    { internal SourceSnapshotKeyUnavailableException() : base("The existing source SQL key is unavailable.") { } }

    private static async Task ExecuteOriginalSourceOpenCommandAsync(SqliteConnection connection, string sql,
        SourceSnapshotResult retained)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand()); command.CommandText = sql;
            await command.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            first = error; retained.Record(error, Tapal.Core.Contracts.RuleOriginalSourceSnapshotFault.SqlOpen);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
        }
        finally
        { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    private static async Task RequireOriginalSourceCipherAsync(SqliteConnection connection, SourceSnapshotResult retained)
    {
        SqliteCommand? command = null; Exception? first = null;
        try
        {
            command = AcquireProfileSqlPhysicalResource(() => connection.CreateCommand()); command.CommandText = "PRAGMA cipher_version;";
            var value = await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            if (value is not string cipher || string.IsNullOrWhiteSpace(cipher))
                throw new InvalidOperationException("The existing encrypted source requires SQLCipher.");
        }
        catch (Exception error)
        {
            first = error; retained.Record(error, Tapal.Core.Contracts.RuleOriginalSourceSnapshotFault.SqlOpen);
            ProfileMutationDomain.RecordCurrentBodyFailure(error);
        }
        finally
        { if (command is not null) try { await RetireProfileSqlResourceAsync(command).ConfigureAwait(false); } catch (Exception error) { first ??= error; } }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}
