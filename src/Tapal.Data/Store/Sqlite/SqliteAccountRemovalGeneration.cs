using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAccountRemovalGenerationStore
{
    public async Task<AccountRemovalLocalObservation?> ObserveAccountRemovalAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    // The existing removal UI has no cross-store recovery protocol yet.
                    // With an active SQL intent, suppress a new ordinary preview so it
                    // cannot start private cleanup against an in-progress operation.
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM account_removal_intents WHERE account_id = $account);
                """, cancellationToken, transaction, ("$account", accountId)) != 0)
                        return null;
                    MailAccount? account;
                    string generation;
                    {
            var command = CreateCommand(connection, """
            SELECT a.id,a.display_name,a.primary_address,a.provider_kind,a.is_enabled,
                   a.account_incarnation_id,g.generation
            FROM accounts a LEFT JOIN account_removal_generations g ON g.account_id = a.id
            WHERE a.id = $account LIMIT 1;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$account", accountId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken)) return null;
                                if (reader.IsDBNull(6))
                                    throw new InvalidOperationException("The local account has no durable removal generation.");
                                account = new MailAccount(
                                    reader.GetString(0), reader.GetString(1), reader.GetString(2),
                                    Enum.Parse<MailProviderKind>(reader.GetString(3)), reader.GetInt64(4) == 1)
                                {
                                    AccountIncarnationId = reader.IsDBNull(5) ? null : reader.GetString(5)
                                };
                                generation = reader.GetString(6);

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var summary = await ReadDeletionAccountSummaryAsync(connection, transaction, accountId, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new AccountRemovalLocalObservation(account, summary, generation);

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

    private static async Task RequireRemovalGenerationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string expectedGeneration, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGeneration);
        var matches = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM accounts a
                JOIN account_removal_generations g ON g.account_id = a.id
                WHERE a.id = $account AND g.generation = $generation);
            """, cancellationToken, transaction,
            ("$account", accountId), ("$generation", expectedGeneration));
        if (matches != 1)
            throw new InvalidOperationException("The local account changed since removal review. Review removal again.");
    }

    public async Task SetAccountEnabledForRemovalAsync(
        string accountId, string expectedGeneration, bool isEnabled, CancellationToken cancellationToken)
    {
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical6 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical7 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical8 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    await RequireNoAccountRemovalSqlIntentAsync(connection, transaction, accountId, cancellationToken);
                    await RequireRemovalGenerationAsync(connection, transaction, accountId, expectedGeneration, cancellationToken);
                    await ExecuteNonQueryAsync(connection,
                        "UPDATE accounts SET is_enabled = $enabled WHERE id = $account;",
                        cancellationToken, transaction, ("$enabled", isEnabled ? 1 : 0), ("$account", accountId));
                    await transaction.CommitAsync(cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<AccountLocalDataDeletionResult> DeleteAccountLocalDataForRemovalAsync(
        string accountId, string expectedGeneration, CancellationToken cancellationToken)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedGeneration);
        cancellationToken.ThrowIfCancellationRequested();
        // A local row generation is not an operation ID or a cross-store
        // completion witness. Only the intent-bound route may delete the row.
        return Task.FromException<AccountLocalDataDeletionResult>(new NotSupportedException(
            "Local account deletion requires an exact admitted removal operation."));
    }
}
