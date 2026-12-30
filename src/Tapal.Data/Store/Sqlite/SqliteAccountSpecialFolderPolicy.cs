using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IAccountSpecialFolderPolicyStore
{
    public Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>> ListAccountSpecialFolderPoliciesAsync(
        CancellationToken cancellationToken) => ReadSpecialFolderPoliciesAsync(null, cancellationToken);

    public async Task<AccountSpecialFolderPolicySnapshot?> ReadAccountSpecialFolderPolicyAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        var rows = await ReadSpecialFolderPoliciesAsync(accountId, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    private async Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>> ReadSpecialFolderPoliciesAsync(
        string? accountId, CancellationToken cancellationToken)
    {
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var retainedLease = RetainProfileSqlResource(lease);
        using var execution = retainedLease.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var retainedConnection = RetainProfileSqlResource(connection);
            try
            {
                return await ReadSpecialFolderPoliciesCoreAsync(connection, null, accountId, cancellationToken);
            }
            catch (Exception error)
            { retainedConnection.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { retainedLease.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }

    private static async Task<IReadOnlyList<AccountSpecialFolderPolicySnapshot>> ReadSpecialFolderPoliciesCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string? accountId,
        CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, """
            SELECT a.id, a.provider_kind, a.account_incarnation_id, g.generation,
                   a.special_policy_new_install_baseline, a.special_show_sent,
                   a.special_show_drafts, a.special_include_junk, a.special_include_trash,
                   a.special_policy_revision
            FROM accounts a
            LEFT JOIN account_removal_generations g ON g.account_id = a.id
            WHERE ($account IS NULL OR a.id = $account)
            ORDER BY a.id COLLATE BINARY;
            """, transaction);
        await using var retainedCommand = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(
                async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var retainedReader = RetainProfileSqlResource(reader);
            try
            {
                var rows = new List<AccountSpecialFolderPolicySnapshot>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var providerText = reader.GetString(1);
                    if (!Enum.TryParse<MailProviderKind>(providerText, out var provider) ||
                        !Enum.IsDefined(provider) || provider.ToString() != providerText ||
                        reader.IsDBNull(3))
                        throw new InvalidDataException("The account policy has an unverified owner.");
                    var generation = reader.GetString(3);
                    if (!Guid.TryParseExact(generation, "N", out var parsed) || parsed == Guid.Empty ||
                        parsed.ToString("N") != generation)
                        throw new InvalidDataException("The account policy has an invalid local generation.");
                    static bool Flag(SqliteDataReader row, int index) => row.GetInt64(index) switch
                    {
                        0 => false,
                        1 => true,
                        _ => throw new InvalidDataException("An account special-folder flag is invalid.")
                    };
                    var revision = reader.GetInt64(9);
                    if (revision < 0) throw new InvalidDataException("The account policy revision is invalid.");
                    rows.Add(new AccountSpecialFolderPolicySnapshot(
                        reader.GetString(0), generation, provider,
                        reader.IsDBNull(2) ? null : reader.GetString(2), Flag(reader, 4),
                        new MailSpecialFolderViewPolicy(Flag(reader, 5), Flag(reader, 6),
                            Flag(reader, 7), Flag(reader, 8)), revision));
                }
                // Use the same CLR ordinal order as the captured UI cohort;
                // SQLite BINARY sorts UTF-8 bytes, which differs for some IDs.
                return rows.OrderBy(row => row.AccountId, StringComparer.Ordinal).ToArray();
            }
            catch (Exception error)
            { retainedReader.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { retainedCommand.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }

    public async Task<AccountSpecialFolderPolicySnapshot?> TrySaveAccountSpecialFolderPolicyAsync(
        AccountSpecialFolderPolicySnapshot expected,
        MailSpecialFolderViewPolicy proposed,
        AccountSpecialFolderPolicyWriteObservation observation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(proposed);
        ArgumentNullException.ThrowIfNull(observation);
        var lease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var retainedLease = RetainProfileSqlResource(lease);
        using var execution = retainedLease.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var retainedConnection = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var retainedTransaction = RetainProfileSqlResource(transaction);
                try
                {
                    var before = (await ReadSpecialFolderPoliciesCoreAsync(
                        connection, transaction, expected.AccountId, cancellationToken)).SingleOrDefault();
                    if (before != expected || expected.Revision == long.MaxValue ||
                        await ScalarAsync<long>(connection, """
                            SELECT EXISTS(SELECT 1 FROM account_removal_intents
                                WHERE account_id = $account);
                            """, cancellationToken, transaction, ("$account", expected.AccountId)) != 0)
                        return null;
                    var write = CreateCommand(connection, """
                        UPDATE accounts SET special_show_sent=$sent,
                            special_show_drafts=$drafts, special_include_junk=$junk,
                            special_include_trash=$trash,
                            special_policy_revision=special_policy_revision+1
                        WHERE id=$account AND special_policy_revision=$revision
                            AND account_incarnation_id IS $incarnation
                            AND EXISTS(SELECT 1 FROM account_removal_generations g
                                WHERE g.account_id=accounts.id AND g.generation=$generation);
                        """, transaction);
                    await using var retainedWrite = RetainProfileSqlResource(write);
                    try
                    {
                        AddParameter(write, "$sent", proposed.ShowSentFolder ? 1 : 0);
                        AddParameter(write, "$drafts", proposed.ShowDraftsFolder ? 1 : 0);
                        AddParameter(write, "$junk", proposed.IncludeJunkInAllMail ? 1 : 0);
                        AddParameter(write, "$trash", proposed.IncludeTrashInAllMail ? 1 : 0);
                        AddParameter(write, "$account", expected.AccountId);
                        AddParameter(write, "$revision", expected.Revision);
                        AddParameter(write, "$incarnation", expected.AccountIncarnationId);
                        AddParameter(write, "$generation", expected.LocalGeneration);
                        if (await write.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
                        var after = (await ReadSpecialFolderPoliciesCoreAsync(
                            connection, transaction, expected.AccountId, cancellationToken)).SingleOrDefault();
                        if (after is null || after.Revision != expected.Revision + 1 ||
                            after.Policy != proposed || after.LocalGeneration != expected.LocalGeneration ||
                            after.ProviderKind != expected.ProviderKind ||
                            after.AccountIncarnationId != expected.AccountIncarnationId ||
                            after.NewInstallBaseline != expected.NewInstallBaseline)
                            throw new InvalidDataException("The account policy write could not be read back exactly.");
                        await transaction.CommitAsync(cancellationToken);
                        observation.KnownCommittedSnapshot = after;
                        return after;
                    }
                    catch (Exception error)
                    { retainedWrite.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
                }
                catch (Exception error)
                { retainedTransaction.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
            }
            catch (Exception error)
            { retainedConnection.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { retainedLease.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
}
