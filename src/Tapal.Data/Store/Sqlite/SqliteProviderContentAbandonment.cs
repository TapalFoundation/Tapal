using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentAbandonmentStore
{
    public Task<ProviderContentAbandonmentResult> AbandonProviderContentAttemptAsync(
        string accountId, ProviderContentFetchTicket expected, CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        ArgumentNullException.ThrowIfNull(expected);
        ValidateProviderFetchToken(expected.Token);
        ValidateProviderFetchRequest(new(expected.AccountId, expected.MessageId, expected.FolderId,
            expected.Route, expected.ProviderMessageId, expected.ImapLocation));
        cancellationToken.ThrowIfCancellationRequested();
        // Records contain only immutable scalars/strings and a sealed location
        // record. Capture before the first await; no live caller collection exists.
        var snapshot = expected with { ImapLocation = expected.ImapLocation is { } location ? location with { } : null };
        return AbandonProviderContentAttemptCoreAsync(accountId, snapshot, cancellationToken);
    }

    private async Task<ProviderContentAbandonmentResult> AbandonProviderContentAttemptCoreAsync(
        string accountId, ProviderContentFetchTicket expected, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical1 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical2 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var publication = await ReadProviderContentPublicationInTransactionAsync(
                        connection, transaction, accountId, expected.Token, ct);
        var hasScopedTicket = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets
                WHERE token = $token AND typeof(account_id) = 'text' AND account_id = $account);
            """, ct, transaction, ("$token", expected.Token), ("$account", accountId)) == 1;
                    if (!hasScopedTicket)
                    {
                        if (publication.Kind != ProviderContentPublicationKind.Unknown) throw InvalidProviderPublication();
                        return new(ProviderContentAbandonmentKind.Unknown,
                            new(ProviderContentFetchObservationKind.Unknown), publication);
                    }

                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    var fetch = await ReadProviderFetchTicketAsync(connection, transaction, expected.Token, encoding, ct);
                    if (fetch.Ticket is not { } actual || actual.AccountId != accountId)
                        throw InvalidProviderFetchTicket();
                    if (actual != expected || !actual.CreatedAtUtc.EqualsExact(expected.CreatedAtUtc))
                        return new(ProviderContentAbandonmentKind.TicketMismatch, fetch, publication);
                    if (publication.Publication is { } retained &&
                        (retained.Fetch != actual || !retained.Fetch.CreatedAtUtc.EqualsExact(actual.CreatedAtUtc)))
                        throw InvalidProviderPublication();

                    var outcome = await ApplyProviderContentAbandonmentInTransactionAsync(
                        connection, transaction, accountId, actual, fetch, publication, encoding, ct);
                    ct.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(ct);
                    return new(outcome.Kind, outcome.Fetch, outcome.Publication, outcome.Changed);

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

    private static async Task<bool> CancelAbandonedProviderTicketAsync(SqliteConnection connection,
        SqliteTransaction transaction, ProviderContentFetchTicket ticket, CancellationToken ct)
    {
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_fetch_tickets SET is_current = 0, is_cancelled = 1
            WHERE token = $token AND account_id = $account AND is_cancelled = 0;
            """, ct, transaction, ("$token", ticket.Token), ("$account", ticket.AccountId));
        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
            throw new InvalidOperationException("The selected provider content attempt could not be cancelled.");
        return true;
    }
}
