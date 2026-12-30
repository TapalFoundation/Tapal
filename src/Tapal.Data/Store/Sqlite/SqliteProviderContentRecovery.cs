namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentPublicationRecoveryStore
{
    private const int MaximumUnresolvedProviderPublications = 256;

    public Task<ProviderContentUnresolvedSnapshot> ReadUnresolvedProviderContentPublicationsAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadUnresolvedProviderContentPublicationsCoreAsync(accountId, cancellationToken);
    }

    private async Task<ProviderContentUnresolvedSnapshot> ReadUnresolvedProviderContentPublicationsCoreAsync(
        string accountId, CancellationToken cancellationToken)
    {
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
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken);
                    var observedAtUtc = DateTimeOffset.UtcNow;
                    var tokens = new List<string>();
                    // The journal is the authority for unresolved history. Do not filter by
                    // current ticket, current content token, age, or live parent existence.
                    {
            var command = CreateCommand(connection, """
            SELECT CASE WHEN typeof(fetch_token) = 'text' AND length(CAST(fetch_token AS BLOB)) BETWEEN 32 AND 128
                THEN CAST(fetch_token AS BLOB) ELSE NULL END
            FROM provider_content_publications INDEXED BY ix_provider_content_publications_account_planned
            WHERE account_id = $account AND state = 'Planned'
            ORDER BY fetch_token LIMIT $probeLimit;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(command);
                        try
                        {
                            AddParameter(command, "$account", accountId);
                            AddParameter(command, "$probeLimit", MaximumUnresolvedProviderPublications + 1);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                while (await reader.ReadAsync(cancellationToken))
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    if (tokens.Count == MaximumUnresolvedProviderPublications)
                                        return new(ProviderContentUnresolvedSnapshotKind.LimitExceeded, accountId, observedAtUtc,
                                            Array.Empty<ProviderContentPublicationRecord>());
                                    var storedToken = ReadProviderFetchText(reader, 0, encoding);
                                    if (!IsProviderFetchToken(storedToken)) throw InvalidProviderPublication();
                                    tokens.Add(storedToken!);
                                }

                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }

                    var publications = new List<ProviderContentPublicationRecord>(tokens.Count);
                    foreach (var storedToken in tokens)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var observation = await ReadProviderContentPublicationInTransactionAsync(
                            connection, transaction, accountId, storedToken, cancellationToken);
                        if (observation.Kind != ProviderContentPublicationKind.Planned || observation.Publication is not { } publication ||
                            !string.Equals(publication.Fetch.AccountId, accountId, StringComparison.Ordinal) ||
                            !string.Equals(publication.Fetch.Token, storedToken, StringComparison.Ordinal))
                            throw InvalidProviderPublication();
                        publications.Add(publication);
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(cancellationToken);
                    return new(ProviderContentUnresolvedSnapshotKind.Complete, accountId, observedAtUtc,
                        Array.AsReadOnly(publications.ToArray()));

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
