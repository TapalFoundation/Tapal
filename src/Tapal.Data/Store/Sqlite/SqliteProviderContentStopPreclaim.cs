using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentStopPreclaimStore
{
    private const int MaximumProviderStopRosterTickets = 512;

    public Task PrepareProviderContentStopRosterAsync(
        ProviderContentStopRosterRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateProviderStopIdentity(request.OperationId, request.AccountId, request.AccountIncarnationId);
        ArgumentNullException.ThrowIfNull(request.Tickets);
        var count = request.Tickets.Count;
        if (count is < 1 or > MaximumProviderStopRosterTickets)
            throw new ArgumentOutOfRangeException(nameof(request));
        // Snapshot a caller-owned list before the first await. Do not expose a
        // prefix when it changes during capture; each ticket is a sealed record
        // of immutable scalars and an independently copied location record.
        var tickets = new ProviderContentFetchTicket[count];
        for (var index = 0; index < count; index++)
        {
            var ticket = request.Tickets[index] ?? throw new ArgumentException("A Stop ticket is missing.", nameof(request));
            ValidateProviderStopTicket(ticket, request.AccountId, request.AccountIncarnationId);
            tickets[index] = ticket with
            {
                ImapLocation = ticket.ImapLocation is { } location ? location with { } : null
            };
        }
        if (request.Tickets.Count != count)
            throw new ArgumentException("The Stop roster changed during capture.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareProviderContentStopRosterCoreAsync(
            request.OperationId, request.AccountId, request.AccountIncarnationId, tickets, cancellationToken);
    }

    /// <summary>
    /// Evaluates external backup-rollback fencing (<c>L1182</c>) and bounded 90-day whole-operation
    /// ordinary retention (<c>L1175</c>) before admitting a complete new Stop roster. Refuses the entire
    /// new roster before any mutation if rollback/unreconciled history or full live capacity holds.
    /// </summary>
    public async Task<ProviderContentStopPreclaimAdmissionResult> PrepareProviderContentStopRosterWithRetentionAsync(
        ProviderContentStopRosterRequest request,
        DateTimeOffset utcNow,
        IProviderContentStopHistoryHeadStore? trustedHeadStore,
        bool allowInitialBootstrapOnEmptyHistory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateProviderStopIdentity(request.OperationId, request.AccountId, request.AccountIncarnationId);
        ArgumentNullException.ThrowIfNull(request.Tickets);
        var count = request.Tickets.Count;
        if (count is < 1 or > MaximumProviderStopRosterTickets)
            throw new ArgumentOutOfRangeException(nameof(request));

        var tickets = new ProviderContentFetchTicket[count];
        for (var index = 0; index < count; index++)
        {
            var ticket = request.Tickets[index] ?? throw new ArgumentException("A Stop ticket is missing.", nameof(request));
            ValidateProviderStopTicket(ticket, request.AccountId, request.AccountIncarnationId);
            tickets[index] = ticket with
            {
                ImapLocation = ticket.ImapLocation is { } location ? location with { } : null
            };
        }
        if (request.Tickets.Count != count)
            throw new ArgumentException("The Stop roster changed during capture.", nameof(request));
        cancellationToken.ThrowIfCancellationRequested();

        ProviderContentStopRollbackFenceVerdict? rollbackVerdict = null;
        if (trustedHeadStore is not null)
        {
            rollbackVerdict = await EvaluateStopHistoryRollbackFenceAsync(
                trustedHeadStore, allowInitialBootstrapOnEmptyHistory, cancellationToken).ConfigureAwait(false);
            if (!rollbackVerdict.AllowsStopAdmission)
            {
                var currentCapacity = await ReadProviderContentStopCapacitySnapshotAsync(
                    request.AccountId, request.AccountIncarnationId, cancellationToken).ConfigureAwait(false);
                return new ProviderContentStopPreclaimAdmissionResult(
                    Admitted: false,
                    HoldCode: rollbackVerdict.HoldReason ?? "stop_history_rollback_fence_held",
                    RetentionResult: null,
                    RollbackVerdict: rollbackVerdict,
                    CapacityAfter: currentCapacity);
            }
        }

        var retentionResult = await RetireExpiredProviderContentStopOperationsAsync(
            request.AccountId, request.AccountIncarnationId, utcNow, cancellationToken).ConfigureAwait(false);

        if (!retentionResult.CapacityAfter.CanAdmitLiveRoster(tickets.Length))
        {
            if (trustedHeadStore is not null && retentionResult.RetiredOperationCount > 0)
            {
                await RecordTrustedStopHistoryHeadAsync(trustedHeadStore, cancellationToken).ConfigureAwait(false);
            }

            return new ProviderContentStopPreclaimAdmissionResult(
                Admitted: false,
                HoldCode: "provider_stop_live_capacity_full",
                RetentionResult: retentionResult,
                RollbackVerdict: rollbackVerdict,
                CapacityAfter: retentionResult.CapacityAfter);
        }

        await PrepareProviderContentStopRosterCoreAsync(
            request.OperationId, request.AccountId, request.AccountIncarnationId, tickets, cancellationToken).ConfigureAwait(false);

        if (trustedHeadStore is not null)
        {
            await RecordTrustedStopHistoryHeadAsync(trustedHeadStore, cancellationToken).ConfigureAwait(false);
        }

        var afterCapacity = await ReadProviderContentStopCapacitySnapshotAsync(
            request.AccountId, request.AccountIncarnationId, cancellationToken).ConfigureAwait(false);

        return new ProviderContentStopPreclaimAdmissionResult(
            Admitted: true,
            HoldCode: null,
            RetentionResult: retentionResult,
            RollbackVerdict: rollbackVerdict,
            CapacityAfter: afterCapacity);
    }

    private async Task PrepareProviderContentStopRosterCoreAsync(
        Guid operationId, string accountId, string incarnation,
        ProviderContentFetchTicket[] tickets, CancellationToken ct)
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
                    var created = FormatInstant(DateTimeOffset.UtcNow);
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO provider_content_stop_operations
                (operation_id,account_id,account_incarnation_id,total_tickets,state,created_at_utc,ready_at_utc)
            VALUES($operation,$account,$incarnation,$total,'Preparing',$created,NULL);
            """, ct, transaction, ("$operation", operation), ("$account", accountId),
                        ("$incarnation", incarnation), ("$total", tickets.Length), ("$created", created));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
                        throw InvalidProviderStopJournal();

                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    for (var index = 0; index < tickets.Length; index++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var expected = tickets[index];
                        if (!seen.Add(expected.Token)) throw InvalidProviderStopJournal();
                        // Live and compact retired reservations both fence this immutable
                        // issuer token, including an old AlreadyCommitted receipt whose
                        // fetch ticket remained live after Stop.
            if (await ScalarAsync<long>(connection, """
                    SELECT EXISTS(SELECT 1 FROM provider_content_stop_tickets WHERE fetch_token = $token)
                        OR EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens WHERE fetch_token = $token);
                    """, ct, transaction, ("$token", expected.Token)) != 0)
                            throw InvalidProviderStopJournal();
                        var observed = await ReadProviderFetchTicketAsync(connection, transaction, expected.Token, encoding, ct);
                        var actual = observed.Ticket;
                        if (actual is null || actual != expected ||
                            !actual.CreatedAtUtc.EqualsExact(expected.CreatedAtUtc) ||
                            actual.AccountIncarnationId != incarnation)
                            throw InvalidProviderStopJournal();
            await ExecuteNonQueryAsync(connection, """
                INSERT INTO provider_content_stop_tickets
                    (operation_id,ordinal,fetch_token,fetch_created_at_utc,state)
                VALUES($operation,$ordinal,$token,$created,'NotAttempted');
                """, ct, transaction, ("$operation", operation), ("$ordinal", index),
                            ("$token", actual.Token), ("$created", FormatInstant(actual.CreatedAtUtc)));
                        if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
                            throw InvalidProviderStopJournal();
                    }
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_stop_operations SET state='Ready',ready_at_utc=$ready
            WHERE operation_id=$operation AND state='Preparing';
            """, ct, transaction, ("$ready", FormatInstant(DateTimeOffset.UtcNow)),
                        ("$operation", operation));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
                        throw InvalidProviderStopJournal();
                    ct.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(ct);
                    // An exception from CommitAsync is ambiguous. The caller may only use
                    // Observe with this operation ID; this method never invokes an effect.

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

    public Task<ProviderContentStopEffectCapability> CommitProviderContentStopPreclaimAsync(
        ProviderContentStopClaimRequest request, CancellationToken cancellationToken)
    {
        ValidateProviderStopClaimRequest(request);
        cancellationToken.ThrowIfCancellationRequested();
        var ticket = request.Ticket with
        {
            ImapLocation = request.Ticket.ImapLocation is { } location ? location with { } : null
        };
        return CommitProviderContentStopPreclaimCoreAsync(
            request.OperationId, request.AccountId, request.AccountIncarnationId,
            request.Ordinal, ticket, cancellationToken);
    }

    private async Task<ProviderContentStopEffectCapability> CommitProviderContentStopPreclaimCoreAsync(
        Guid operationId, string accountId, string incarnation, int ordinal,
        ProviderContentFetchTicket expected, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical4 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var profilePhysical6 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                    await RequireProviderStopLiveAccountAsync(connection, transaction, accountId, incarnation, encoding, ct);
                    var operation = operationId.ToString("N");
        if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_operations o
                JOIN provider_content_stop_tickets t ON t.operation_id=o.operation_id
                WHERE o.operation_id=$operation AND o.account_id=$account
                  AND o.account_incarnation_id=$incarnation AND o.state='Ready'
                  AND t.ordinal=$ordinal AND t.fetch_token=$token
                  AND t.fetch_created_at_utc=$created AND t.state='NotAttempted';
                """, ct, transaction, ("$operation", operation), ("$account", accountId),
                            ("$incarnation", incarnation), ("$ordinal", ordinal),
                            ("$token", expected.Token), ("$created", FormatInstant(expected.CreatedAtUtc))) != 1)
                        throw InvalidProviderStopJournal();
                    var observed = await ReadProviderFetchTicketAsync(connection, transaction, expected.Token, encoding, ct);
                    var actual = observed.Ticket;
                    if (actual is null || actual != expected ||
                        !actual.CreatedAtUtc.EqualsExact(expected.CreatedAtUtc))
                        throw InvalidProviderStopJournal();
        if (await ScalarAsync<long>(connection, """
                SELECT EXISTS(SELECT 1 FROM provider_content_stop_tickets
                    WHERE fetch_token=$token AND state='Unconfirmed');
                """, ct, transaction, ("$token", expected.Token)) != 0)
                        throw InvalidProviderStopJournal();
        await ExecuteNonQueryAsync(connection, """
            UPDATE provider_content_stop_tickets SET state='Unconfirmed'
            WHERE operation_id=$operation AND ordinal=$ordinal AND fetch_token=$token
              AND fetch_created_at_utc=$created AND state='NotAttempted';
            """, ct, transaction, ("$operation", operation), ("$ordinal", ordinal),
                        ("$token", expected.Token), ("$created", FormatInstant(expected.CreatedAtUtc)));
                    if (await ScalarAsync<long>(connection, "SELECT changes();", ct, transaction) != 1)
                        throw InvalidProviderStopJournal();
                    ct.ThrowIfCancellationRequested();
                    await transaction.CommitAsync(ct);
                    // The result is delivered only when CommitAsync and all async cleanup
                    // return normally. A thrown/ambiguous commit never grants effect work.
                    return new ProviderContentStopEffectCapability(this, providerStopCapabilityKey,
                        new ProviderContentStopClaimRequest(operationId, accountId, incarnation, ordinal, expected));

                }
                catch (Exception profileBodyFailure)
                {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public Task<ProviderContentStopClaimObservation> ObserveProviderContentStopClaimAsync(
        ProviderContentStopClaimRequest request, CancellationToken cancellationToken)
    {
        ValidateProviderStopClaimRequest(request);
        cancellationToken.ThrowIfCancellationRequested();
        var ticket = request.Ticket with
        {
            ImapLocation = request.Ticket.ImapLocation is { } location ? location with { } : null
        };
        return ObserveProviderContentStopClaimCoreAsync(request.OperationId, request.AccountId,
            request.AccountIncarnationId, request.Ordinal, ticket, cancellationToken);
    }

    private async Task<ProviderContentStopClaimObservation> ObserveProviderContentStopClaimCoreAsync(
        Guid operationId, string accountId, string incarnation, int ordinal,
        ProviderContentFetchTicket expected, CancellationToken ct)
    {
        var lease = await AcquireOperationLeaseAsync(ct);
        await using var profilePhysical7 = RetainProfileSqlResource(lease);
        using var leaseExecution = profilePhysical7.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(ct);
            var connection = await OpenConnectionAsync(ct);
            await using var profilePhysical8 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical9 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
        var command = CreateCommand(connection, """
            SELECT o.state,t.state FROM provider_content_stop_operations o
            JOIN provider_content_stop_tickets t ON t.operation_id=o.operation_id
            WHERE o.operation_id=$operation AND o.account_id=$account
              AND o.account_incarnation_id=$incarnation AND t.ordinal=$ordinal
              AND t.fetch_token=$token AND t.fetch_created_at_utc=$created;
            """, transaction);
                    await using var profilePhysical10 = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$operation", operationId.ToString("N"));
                        AddParameter(command, "$account", accountId);
                        AddParameter(command, "$incarnation", incarnation);
                        AddParameter(command, "$ordinal", ordinal);
                        AddParameter(command, "$token", expected.Token);
                        AddParameter(command, "$created", FormatInstant(expected.CreatedAtUtc));
                        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                        await using var profilePhysical11 = RetainProfileSqlResource(reader);
                        try
                        {
                            var state = ProviderContentStopClaimState.Missing;
                            if (await reader.ReadAsync(ct))
                            {
                                if (reader.GetFieldType(0) != typeof(string) || reader.GetString(0) != "Ready" ||
                                    reader.GetFieldType(1) != typeof(string)) throw InvalidProviderStopJournal();
                                state = reader.GetString(1) switch
                                {
                                    "NotAttempted" => ProviderContentStopClaimState.NotAttempted,
                                    "Unconfirmed" => ProviderContentStopClaimState.Unconfirmed,
                                    "Acknowledged" => ProviderContentStopClaimState.Acknowledged,
                                    _ => throw InvalidProviderStopJournal()
                                };
                                if (await reader.ReadAsync(ct)) throw InvalidProviderStopJournal();
                            }
                            await RetireProfileSqlResourceAsync(reader);
                            if (state != ProviderContentStopClaimState.Missing)
                            {
                                var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
                                var fetch = await ReadProviderFetchTicketAsync(
                                    connection, transaction, expected.Token, encoding, ct);
                                if (fetch.Ticket is not { } actual || actual != expected ||
                                    !actual.CreatedAtUtc.EqualsExact(expected.CreatedAtUtc))
                                    throw InvalidProviderStopJournal();
                            }
                            await transaction.CommitAsync(ct);
                            // Even Missing or NotAttempted after an ambiguous earlier commit is
                            // only an observation. It never authorizes an effect or automatic retry.
                            return new(state);

                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical9.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task RequireProviderStopLiveAccountAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string incarnation, System.Text.Encoding encoding, CancellationToken ct)
    {
        var actual = await ReadProviderFetchAccountIncarnationAsync(
            connection, transaction, accountId, encoding, ct);
        if (actual is null || actual != incarnation) throw InvalidProviderStopJournal();
    }

    private static void ValidateProviderStopClaimRequest(ProviderContentStopClaimRequest? request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateProviderStopIdentity(request.OperationId, request.AccountId, request.AccountIncarnationId);
        if (request.Ordinal is < 0 or >= MaximumProviderStopRosterTickets)
            throw new ArgumentOutOfRangeException(nameof(request));
        ValidateProviderStopTicket(request.Ticket, request.AccountId, request.AccountIncarnationId);
    }

    private static void ValidateProviderStopIdentity(Guid operationId, string accountId, string incarnation)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("A new Stop operation ID is required.", nameof(operationId));
        ValidateProviderFetchAccount(accountId);
        if (!Guid.TryParseExact(incarnation, "N", out var parsed) || parsed == Guid.Empty ||
            !string.Equals(parsed.ToString("N"), incarnation, StringComparison.Ordinal))
            throw new ArgumentException("A proven exact account incarnation is required.", nameof(incarnation));
    }

    private static void ValidateProviderStopTicket(
        ProviderContentFetchTicket? ticket, string accountId, string incarnation)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ValidateProviderFetchToken(ticket.Token);
        ValidateProviderFetchRequest(new ProviderContentFetchRequest(ticket.AccountId,
            ticket.MessageId, ticket.FolderId, ticket.Route, ticket.ProviderMessageId, ticket.ImapLocation));
        if (ticket.AccountId != accountId || ticket.AccountIncarnationId != incarnation)
            throw new ArgumentException("A Stop ticket must match its proven account incarnation.", nameof(ticket));
    }

    private static InvalidDataException InvalidProviderStopJournal() =>
        new("The exact provider Stop journal claim is unavailable or changed; no new stop was started.");
}
