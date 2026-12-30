using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Ordinary OpenConnectionAsync is create-capable. An original-history
    // observation must hold if the physical database or existing key has
    // vanished; a newly created file could present false missing-history.
    private async Task<SqliteConnection> OpenExistingRuleJournalReadConnectionAsync(
        CancellationToken cancellationToken,
        bool immutableCheckpointedRead = false)
    {
        SqliteRuntime.Initialize();
        SqliteConnection? connection = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(options.DatabasePath))
                throw new InvalidDataException(
                    "The original Rules database is unavailable for observation.");
            string? encryptionKey = null;
            if (options.EncryptAtRest)
            {
                if (secretStore is null)
                    throw new InvalidOperationException(
                        "The original Rules database key store is unavailable.");
                // ReadAsync never creates a replacement key. The ordinary
                // ReadEncryptionKeyAsync path is intentionally not used here.
                encryptionKey = await secretStore.ReadAsync(
                    options.EncryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(encryptionKey))
                    throw new InvalidOperationException(
                        "The existing Rules database key is unavailable.");
            }
            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = immutableCheckpointedRead
                    ? new Uri(Path.GetFullPath(options.DatabasePath)).AbsoluteUri + "?immutable=1"
                    : options.DatabasePath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadOnly
                }.ToString()));
            await connection.OpenAsync(cancellationToken);
            if (options.EncryptAtRest)
            {
                if (!await derivedKeyCache.TryKeyExistingAsync(
                        connection, options.DatabasePath, encryptionKey!, cancellationToken))
                    await ExecuteNonQueryAsync(connection,
                        $"PRAGMA key = '{EscapePragmaString(encryptionKey!)}';",
                        cancellationToken);
                await VerifyEncryptionAvailableAsync(connection, cancellationToken);
            }
            // SQLite connection-local guard, also used by existing retention
            // evidence readers. It prevents accidental writes from a future
            // observation extension after the read-only open mode.
            await ExecuteNonQueryAsync(connection,
                "PRAGMA query_only = ON;", cancellationToken);
            return connection;
        }
        catch (Exception exception)
        { ProfileMutationDomain.RecordCurrentBodyFailure(exception);
            derivedKeyCache.Clear();
            if (connection is not null)
            await RetireProfileSqlResourceAsync(connection);
            if (LocalStoreFailures.TryTranslate(exception, out var translated))
                throw translated;
            throw;
        }
    }
}
