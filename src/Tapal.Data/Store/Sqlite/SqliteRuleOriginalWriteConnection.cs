using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Original execution admission must not create a replacement database or
    // key after the caller captured its journal epoch. Ordinary first-use
    // initialization remains a separate explicit application operation.
    private async Task<SqliteConnection> OpenExistingRuleJournalWriteConnectionAsync(
        CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();
        SqliteConnection? connection = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(options.DatabasePath))
                throw new InvalidDataException(
                    "The original Rules database is unavailable for execution.");
            string? encryptionKey = null;
            if (options.EncryptAtRest)
            {
                if (secretStore is null)
                    throw new InvalidOperationException(
                        "The original Rules database key store is unavailable.");
                encryptionKey = await secretStore.ReadAsync(
                    options.EncryptionKeyName, cancellationToken);
                if (string.IsNullOrWhiteSpace(encryptionKey))
                    throw new InvalidOperationException(
                        "The existing Rules database key is unavailable.");
            }
            connection = AcquireProfileSqlPhysicalResource(() => new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadWrite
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
            RestrictLocalStorePermissions();
            return connection;
        }
        catch (Exception error)
        { ProfileMutationDomain.RecordCurrentBodyFailure(error);
            derivedKeyCache.Clear();
            if (connection is not null)
            await RetireProfileSqlResourceAsync(connection);
            if (LocalStoreFailures.TryTranslate(error, out var translated))
                throw translated;
            throw;
        }
    }
}
