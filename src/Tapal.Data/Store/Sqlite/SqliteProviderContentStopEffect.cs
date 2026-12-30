using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentStopEffectStore
{
    // This private object is not exposed by InternalsVisibleTo. An internal
    // constructor alone would let friend provider assemblies forge a claim.
    private readonly object providerStopCapabilityKey = new();

    public Task<ProviderContentAbandonmentResult> AbandonClaimedProviderContentAttemptAsync(
        ProviderContentStopEffectCapability capability, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capability);
        cancellationToken.ThrowIfCancellationRequested();
        // Consume before the first effect await. A fault after this point is
        // uncertain and cannot be retried with a copied public claim tuple.
        var request = capability.ConsumeFor(this, providerStopCapabilityKey);
        ValidateProviderStopClaimRequest(request);
        var expected = request.Ticket with
        {
            ImapLocation = request.Ticket.ImapLocation is { } location ? location with { } : null
        };
        return AbandonClaimedProviderContentAttemptCoreAsync(request.OperationId, request.AccountId,
            request.AccountIncarnationId, request.Ordinal, expected, cancellationToken);
    }

    private async Task<ProviderContentAbandonmentResult> AbandonClaimedProviderContentAttemptCoreAsync(
        Guid operationId, string accountId, string incarnation, int ordinal,
        ProviderContentFetchTicket expected, CancellationToken ct)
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
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    await RequireProviderStopLiveAccountAsync(connection, transaction, accountId, incarnation, encoding, ct);
                    var operation = operationId.ToString("N");
                    // The preclaim was committed by a separate transaction. Recheck it under
                    // this write transaction before any cancellation/publication mutation.
        if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_operations o
                JOIN provider_content_stop_tickets t ON t.operation_id=o.operation_id
                WHERE o.operation_id=$operation AND o.account_id=$account
                  AND o.account_incarnation_id=$incarnation AND o.state='Ready'
                  AND t.ordinal=$ordinal AND t.fetch_token=$token
                  AND t.fetch_created_at_utc=$created AND t.state='Unconfirmed';
                """, ct, transaction, ("$operation", operation), ("$account", accountId),
                            ("$incarnation", incarnation), ("$ordinal", ordinal),
                            ("$token", expected.Token), ("$created", FormatInstant(expected.CreatedAtUtc))) != 1)
                        throw InvalidProviderStopJournal();

                    var publication = await ReadProviderContentPublicationInTransactionAsync(
                        connection, transaction, accountId, expected.Token, ct);
        var hasScopedTicket = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_fetch_tickets
                WHERE token = $token AND typeof(account_id) = 'text' AND account_id = $account);
            """, ct, transaction, ("$token", expected.Token), ("$account", accountId)) == 1;
                    ProviderContentAbandonmentResult result;
                    if (!hasScopedTicket)
                    {
                        if (publication.Kind != ProviderContentPublicationKind.Unknown) throw InvalidProviderPublication();
                        result = new(ProviderContentAbandonmentKind.Unknown,
                            new(ProviderContentFetchObservationKind.Unknown), publication);
                    }
                    else
                    {
                        var fetch = await ReadProviderFetchTicketAsync(connection, transaction, expected.Token, encoding, ct);
                        if (fetch.Ticket is not { } actual || actual.AccountId != accountId)
                            throw InvalidProviderFetchTicket();
                        if (actual != expected || !actual.CreatedAtUtc.EqualsExact(expected.CreatedAtUtc))
                            result = new(ProviderContentAbandonmentKind.TicketMismatch, fetch, publication);
                        else
                        {
                            if (actual.AccountIncarnationId != incarnation ||
                                publication.Publication is { } retained &&
                                (retained.Fetch != actual || !retained.Fetch.CreatedAtUtc.EqualsExact(actual.CreatedAtUtc)))
                                throw InvalidProviderStopJournal();
                            var outcome = await ApplyProviderContentAbandonmentInTransactionAsync(
                                connection, transaction, accountId, actual, fetch, publication, encoding, ct);
                            result = new(outcome.Kind, outcome.Fetch, outcome.Publication, outcome.Changed);
                        }
                    }

                    // The receipt is the final write in the same transaction. A changed
                    // ticket/publication without this one exact acknowledgement rolls back.
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_stop_tickets
            SET state='Acknowledged', result_kind=$result, fetch_kind=$fetch,
                publication_kind=$publication, publication_hold_code=$hold,
                ticket_cancellation_changed=$changed, acknowledged_at_utc=$at
            WHERE operation_id=$operation AND ordinal=$ordinal AND fetch_token=$token
              AND fetch_created_at_utc=$created AND state='Unconfirmed';
            """, ct, transaction, ("$result", result.Kind.ToString()),
                        ("$fetch", result.Fetch.Kind.ToString()),
                        ("$publication", result.Publication.Kind.ToString()),
                        ("$hold", result.Publication.Publication?.HoldCode?.ToString()),
                        ("$changed", result.TicketCancellationChanged ? 1 : 0),
                        ("$at", FormatInstant(DateTimeOffset.UtcNow)), ("$operation", operation),
                        ("$ordinal", ordinal), ("$token", expected.Token),
                        ("$created", FormatInstant(expected.CreatedAtUtc)));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
                        throw InvalidProviderStopJournal();
                    ct.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(ct);
                    // A thrown CommitAsync remains unconfirmed to the caller even if SQLite
                    // committed; D3 recovery must read the retained receipt, never re-stop.
                    return result;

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
