using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<IReadOnlyList<MailFolder>> UpsertLocalImportFoldersAsync(
        string accountId, IReadOnlyList<MailFolder> folders, CancellationToken cancellationToken)
    {
        ValidateLocalImportFolderText(accountId, nameof(accountId));
        ArgumentNullException.ThrowIfNull(folders);
        cancellationToken.ThrowIfCancellationRequested();
        // Capture before returning the task: later caller list changes cannot
        // change metadata or smuggle caller-supplied counts into the transaction.
        var snapshot = new MailFolder[folders.Count];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < snapshot.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = folders[index];
            ArgumentNullException.ThrowIfNull(folder);
            ValidateLocalImportFolderText(folder.Id, nameof(folders));
            ValidateLocalImportFolderText(folder.Name, nameof(folders));
            if (!string.Equals(folder.AccountId, accountId, StringComparison.Ordinal))
                throw new ArgumentException("Every import folder must belong to the requested account.", nameof(folders));
            if (!ids.Add(folder.Id))
                throw new ArgumentException("Import folder IDs must be unique.", nameof(folders));
            if (!Enum.IsDefined(folder.Kind))
                throw new ArgumentException("The import folder kind is not recognized.", nameof(folders));
            if (folder.ProviderPath is not null)
                ValidateLocalImportFolderText(folder.ProviderPath, nameof(folders));
            snapshot[index] = folder with { TotalCount = 0, UnreadCount = 0 };
        }
        return UpsertLocalImportFoldersCoreAsync(accountId, snapshot, cancellationToken);
    }

    private async Task<IReadOnlyList<MailFolder>> UpsertLocalImportFoldersCoreAsync(
        string accountId, MailFolder[] snapshot, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken);
                if (await ScalarAsync<long>(connection, "PRAGMA foreign_keys;", cancellationToken) != 1)
                    throw new InvalidOperationException("Local-import folder discovery requires foreign-key enforcement.");
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM accounts WHERE id = $accountId
              AND provider_kind IN ('AppleMailImport', 'ThunderbirdImport', 'Maildir');
            """, cancellationToken, transaction, ("$accountId", accountId)) != 1)
                        throw new InvalidOperationException("The local-import account is missing or has a non-local provider.");

                    var result = new MailFolder[snapshot.Length];
                    for (var index = 0; index < snapshot.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var folder = snapshot[index];
                        // The immediate transaction pins the account/ID observation until
                        // the chosen UPDATE or strict INSERT has finished.
            var existing = await ScalarAsync<long>(connection, """
                SELECT CASE
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id AND account_id = $accountId) THEN 1
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id) THEN -1
                    ELSE 0 END;
                """, cancellationToken, transaction,
                            ("$id", folder.Id), ("$accountId", accountId));
                        if (existing < 0)
                            throw new InvalidOperationException("An import folder ID belongs to a different account.");
                        await WriteLocalImportFolderMetadataRowAsync(connection, transaction, accountId, folder, existing == 1, cancellationToken);
                        if (await ScalarAsync<long>(connection, "SELECT changes();", cancellationToken, transaction) != 1)
                            throw new InvalidOperationException("An import folder ID belongs to a different account.");

            await ExecuteNonQueryAsync(connection, """
                UPDATE folders SET
                    total_count = (SELECT COUNT(*) FROM messages
                        WHERE account_id = $accountId AND folder_id = $id),
                    unread_count = (SELECT COUNT(*) FROM messages
                        WHERE account_id = $accountId AND folder_id = $id AND is_read = 0)
                WHERE id = $id AND account_id = $accountId;
                """, cancellationToken, transaction, ("$id", folder.Id), ("$accountId", accountId));

            var command = CreateCommand(connection, """
                SELECT total_count, unread_count FROM folders WHERE id = $id AND account_id = $accountId;
                """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$id", folder.Id);
                            AddParameter(command, "$accountId", accountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken))
                                    throw new InvalidOperationException("The import folder disappeared during discovery.");
                                result[index] = folder with
                                {
                                    TotalCount = reader.GetInt64(0),
                                    UnreadCount = reader.GetInt64(1)
                                };

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    var committedFolders = Array.AsReadOnly(result);
                    await transaction.CommitAsync(cancellationToken);
                    return committedFolders;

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

    private static Task WriteLocalImportFolderMetadataRowAsync(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, string accountId, MailFolder folder, bool update,
        CancellationToken token) => ExecuteNonQueryAsync(connection,
        update
            ? """
              UPDATE folders SET name = $name, kind = $kind, provider_path = $path
              WHERE id = $id AND account_id = $accountId;
              """
            : """
              INSERT INTO folders (id, account_id, name, kind, provider_path, total_count, unread_count)
              VALUES ($id, $accountId, $name, $kind, $path, 0, 0);
              """, token, transaction, ("$id", folder.Id), ("$accountId", accountId), ("$name", folder.Name),
        ("$kind", folder.Kind.ToString()), ("$path", folder.ProviderPath));

    private static void ValidateLocalImportFolderText(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new ArgumentException("Import folder identifiers and metadata must be nonblank and contain no control characters.", parameterName);
    }
}
