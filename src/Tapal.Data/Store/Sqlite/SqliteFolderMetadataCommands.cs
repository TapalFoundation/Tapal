using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public async Task UpsertFolderMetadataPreservingCountsAsync(
        IReadOnlyList<MailFolder> folders,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var snapshot = folders.ToArray();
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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {

                    // This optional metadata path is also a direct store ingress. Check
                    // the complete batch before writing names or inserting any folder.
                    foreach (var folder in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ArgumentNullException.ThrowIfNull(folder);
                        if (LegacySampleMailboxIdentity.IsReservedAccountId(folder.AccountId) ||
                await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM folders
                        WHERE id = $id COLLATE BINARY
                          AND account_id = $reserved COLLATE BINARY);
                    """, cancellationToken, transaction,
                                ("$id", folder.Id),
                                ("$reserved", LegacySampleMailboxIdentity.AccountId)) != 0)
                            throw new InvalidOperationException(
                                "A legacy sample-account folder requires recovery review.");
                    }

                    foreach (var folder in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
            var existing = await ScalarAsync<long>(connection, """
                SELECT CASE
                    WHEN NOT EXISTS(SELECT 1 FROM accounts WHERE id = $accountId) THEN -1
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id AND account_id = $accountId) THEN 1
                    WHEN EXISTS(SELECT 1 FROM folders WHERE id = $id) THEN -1
                    ELSE 0 END;
                """, cancellationToken, transaction,
                            ("$id", folder.Id), ("$accountId", folder.AccountId));
                        if (existing < 0)
                            throw new InvalidOperationException("A folder identity already belongs to another or missing account.");
                        if (existing == 1)
                await ExecuteNonQueryAsync(connection, """
                    UPDATE folders SET name = $name, kind = $kind, provider_path = $providerPath
                    WHERE id = $id AND account_id = $accountId;
                    """, cancellationToken, transaction,
                                ("$id", folder.Id), ("$accountId", folder.AccountId),
                                ("$name", folder.Name), ("$kind", folder.Kind.ToString()),
                                ("$providerPath", folder.ProviderPath));
                        else
                await ExecuteNonQueryAsync(connection, """
                    INSERT INTO folders (id, account_id, name, kind, provider_path, total_count, unread_count)
                    VALUES ($id, $accountId, $name, $kind, $providerPath, 0, 0);
                    """, cancellationToken, transaction,
                                ("$id", folder.Id), ("$accountId", folder.AccountId),
                                ("$name", folder.Name), ("$kind", folder.Kind.ToString()),
                                ("$providerPath", folder.ProviderPath));
                    }

                    await transaction.CommitAsync(cancellationToken);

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
}
