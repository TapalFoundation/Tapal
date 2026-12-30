// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

public sealed record ProviderContentStopRemovalTombstone(
    string OperationId,
    string AccountId,
    string AccountIncarnationId,
    string RemovalOperationId,
    string RemovalLocalGeneration,
    long TotalTickets,
    string SourceKind,
    string RetiredAtUtc);

public sealed partial class SqliteLocalMailStore
{
    public const int ProviderContentStopOrdinaryRetentionDays = 90;
    private const int MaxLiveStopTicketsPerIncarnation = 4096;
    private const int MaxLiveStopTicketsGlobal = 65536;
    private const int MaxRetiredStopTicketsPerIncarnation = 4096;
    private const int MaxRetiredStopOperationsGlobal = 16384;
    private const int MaxRetiredStopTokensGlobal = 65536;
    private const int MaxRemovalTombstonesGlobal = 65536;
    private static readonly byte[] StopHistoryHeadDomain = "tapal.stop-history-head.v1\n"u8.ToArray();
    private static readonly UTF8Encoding StopHeadUtf8 = new(false, true);

    private sealed record ProviderContentStopRemovalFootprint(
        string? AccountIncarnationId,
        long LiveOperationCount,
        long LiveTicketCount,
        long RetiredOperationCount,
        long RetiredTokenCount)
    {
        public bool HasAnyStopHistory => LiveOperationCount > 0 || RetiredOperationCount > 0;
    }

    private static async Task<ProviderContentStopRemovalFootprint> InspectProviderContentStopRemovalFootprintInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string removalOperationId,
        string expectedGeneration,
        CancellationToken cancellationToken)
    {
        var liveOps = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_operations WHERE account_id IS $account;
            """, cancellationToken, transaction, ("$account", accountId)).ConfigureAwait(false);
        var retiredOps = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_retired_operations WHERE account_id IS $account;
            """, cancellationToken, transaction, ("$account", accountId)).ConfigureAwait(false);
        if (liveOps == 0 && retiredOps == 0)
            return new ProviderContentStopRemovalFootprint(null, 0, 0, 0, 0);

        if (liveOps > 1024 || retiredOps > 4096)
            throw new InvalidOperationException("Account deletion is held because provider Stop evidence exceeds removal capacity.");

        var liveTickets = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_tickets t
            JOIN provider_content_stop_operations s ON s.operation_id IS t.operation_id
            WHERE s.account_id IS $account;
            """, cancellationToken, transaction, ("$account", accountId)).ConfigureAwait(false);
        var retiredTokens = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_retired_tokens t
            JOIN provider_content_stop_retired_operations r ON r.operation_id IS t.operation_id
            WHERE r.account_id IS $account;
            """, cancellationToken, transaction, ("$account", accountId)).ConfigureAwait(false);
        if (liveTickets > 65536 || retiredTokens > 65536)
            throw new InvalidOperationException("Account deletion is held because provider Stop tokens exceed removal capacity.");

        string? accountIncarnationId = null;
        {
            var cmd = CreateCommand(connection, """
                SELECT a.account_incarnation_id
                FROM accounts a
                JOIN account_removal_intents i ON i.account_id IS a.id
                JOIN account_removal_pop_preimages p ON p.account_id IS a.id
                WHERE a.id IS $account
                  AND i.operation_id IS $op
                  AND i.local_generation IS $gen
                  AND i.mode = 'DeleteLocalData'
                  AND i.is_sealed = 0
                  AND p.operation_id IS i.operation_id
                  AND p.local_generation IS i.local_generation
                  AND p.account_incarnation_id IS a.account_incarnation_id
                LIMIT 2;
                """, transaction);
            await using var cmdScope = RetainProfileSqlResource(cmd);
            try
            {
                AddParameter(cmd, "$account", accountId);
                AddParameter(cmd, "$op", removalOperationId);
                AddParameter(cmd, "$gen", expectedGeneration);
                var raw = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                accountIncarnationId = raw is string text ? text : null;
            }
            catch (Exception profileBodyFailure)
            { cmdScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (string.IsNullOrEmpty(accountIncarnationId))
            throw new InvalidOperationException("Account deletion is held because provider Stop evidence lacks a matching POP incarnation preimage.");

        var invalid = await ScalarAsync<long>(connection, """
            SELECT
                EXISTS(SELECT 1 FROM provider_content_stop_operations s
                    WHERE s.account_id IS $account
                      AND (s.state IS NOT 'Ready'
                           OR s.account_incarnation_id IS NOT $incarnation
                           OR (SELECT COUNT(*) FROM provider_content_stop_tickets t
                               WHERE t.operation_id IS s.operation_id) IS NOT s.total_tickets
                           OR EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones rb
                               WHERE rb.operation_id IS s.operation_id)
                           OR EXISTS(SELECT 1 FROM provider_content_stop_retired_operations ro
                               WHERE ro.operation_id IS s.operation_id)))
              OR EXISTS(SELECT 1 FROM provider_content_stop_tickets t
                    JOIN provider_content_stop_operations s ON s.operation_id IS t.operation_id
                    WHERE s.account_id IS $account
                      AND (t.state IS NOT 'Acknowledged'
                           OR t.result_kind IN ('Unknown', 'TicketMismatch')
                           OR NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets f
                               WHERE f.token IS t.fetch_token
                                 AND f.created_at_utc IS t.fetch_created_at_utc
                                 AND f.account_id IS $account
                                 AND f.account_incarnation_id IS $incarnation)))
              OR EXISTS(SELECT 1 FROM provider_content_stop_retired_operations r
                    WHERE r.account_id IS $account
                      AND (r.account_incarnation_id IS NOT $incarnation
                           OR (SELECT COUNT(*) FROM provider_content_stop_retired_tokens rt
                               WHERE rt.operation_id IS r.operation_id) IS NOT r.total_tickets
                           OR EXISTS(SELECT 1 FROM provider_content_stop_removal_tombstones rb
                               WHERE rb.operation_id IS r.operation_id)))
              OR EXISTS(SELECT 1 FROM provider_content_stop_retired_tokens rt
                    JOIN provider_content_stop_retired_operations r ON r.operation_id IS rt.operation_id
                    WHERE r.account_id IS $account
                      AND NOT EXISTS(SELECT 1 FROM provider_content_fetch_tickets f
                          WHERE f.token IS rt.fetch_token
                            AND f.created_at_utc IS rt.fetch_created_at_utc
                            AND f.account_id IS $account
                            AND f.account_incarnation_id IS $incarnation))
              OR EXISTS(SELECT 1 FROM provider_content_stop_retirement_admissions adm
                    WHERE adm.account_id IS $account);
            """, cancellationToken, transaction,
            ("$account", accountId), ("$incarnation", accountIncarnationId)).ConfigureAwait(false);
        if (invalid != 0)
            throw new InvalidOperationException("Account deletion is held because provider Stop evidence requires review.");

        return new ProviderContentStopRemovalFootprint(
            accountIncarnationId, liveOps, liveTickets, retiredOps, retiredTokens);
    }

    private static async Task RetireProviderContentStopForAccountDeletionInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string removalOperationId,
        string expectedGeneration,
        ProviderContentStopRemovalFootprint footprint,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        if (!footprint.HasAnyStopHistory)
            return;

        if (string.IsNullOrEmpty(footprint.AccountIncarnationId))
            throw new InvalidOperationException("Provider Stop removal requires a verified account incarnation.");

        await ExecuteNonQueryAsync(connection, """
            INSERT INTO provider_content_stop_removal_admissions (
                removal_operation_id, account_id, account_incarnation_id,
                removal_local_generation, expected_live_operations, expected_live_tickets,
                expected_retired_operations, expected_retired_tokens, retired_at_utc)
            VALUES ($op, $account, $incarnation, $gen, $liveOps, $liveTickets, $retiredOps, $retiredTokens, $at);
            """, cancellationToken, transaction,
            ("$op", removalOperationId),
            ("$account", accountId),
            ("$incarnation", footprint.AccountIncarnationId),
            ("$gen", expectedGeneration),
            ("$liveOps", footprint.LiveOperationCount),
            ("$liveTickets", footprint.LiveTicketCount),
            ("$retiredOps", footprint.RetiredOperationCount),
            ("$retiredTokens", footprint.RetiredTokenCount),
            ("$at", FormatInstant(retiredAtUtc))).ConfigureAwait(false);

        var residual = await ScalarAsync<long>(connection, """
            SELECT
                (SELECT COUNT(*) FROM provider_content_stop_operations WHERE account_id IS $account)
              + (SELECT COUNT(*) FROM provider_content_stop_tickets t
                    JOIN provider_content_stop_operations s ON s.operation_id IS t.operation_id
                    WHERE s.account_id IS $account)
              + (SELECT COUNT(*) FROM provider_content_stop_retired_operations WHERE account_id IS $account)
              + (SELECT COUNT(*) FROM provider_content_stop_retired_tokens rt
                    JOIN provider_content_stop_retired_operations r ON r.operation_id IS rt.operation_id
                    WHERE r.account_id IS $account)
              + (SELECT COUNT(*) FROM provider_content_stop_removal_admissions WHERE removal_operation_id IS $op);
            """, cancellationToken, transaction, ("$account", accountId), ("$op", removalOperationId)).ConfigureAwait(false);
        if (residual != 0)
            throw new InvalidOperationException("Provider Stop removal left unexpected residual rows.");

        var tombstones = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_removal_tombstones
            WHERE account_id IS $account AND removal_operation_id IS $op;
            """, cancellationToken, transaction, ("$account", accountId), ("$op", removalOperationId)).ConfigureAwait(false);
        if (tombstones != footprint.LiveOperationCount + footprint.RetiredOperationCount)
            throw new InvalidOperationException("Provider Stop removal tombstone count did not match admitted operations.");
    }

    public async Task<IReadOnlyList<ProviderContentStopRemovalTombstone>> ReadProviderContentStopRemovalTombstonesAsync(
        string accountId, CancellationToken cancellationToken)
    {
        ValidateDeletionIdentity(accountId, nameof(accountId));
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
                    var result = new List<ProviderContentStopRemovalTombstone>();
                    var cmd = CreateCommand(connection, """
                        SELECT operation_id, account_id, account_incarnation_id, removal_operation_id,
                               removal_local_generation, total_tickets, source_kind, retired_at_utc
                        FROM provider_content_stop_removal_tombstones
                        WHERE account_id IS $account
                        ORDER BY retired_at_utc ASC, operation_id ASC;
                        """, transaction);
                    await using var cmdScope = RetainProfileSqlResource(cmd);
                    try
                    {
                        AddParameter(cmd, "$account", accountId);
                        var reader = await AcquireProfileSqlPhysicalResourceAsync(() => cmd.ExecuteReaderAsync(cancellationToken)).ConfigureAwait(false);
                        await using var readerScope = RetainProfileSqlResource(reader);
                        try
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                result.Add(new ProviderContentStopRemovalTombstone(
                                    reader.GetString(0),
                                    reader.GetString(1),
                                    reader.GetString(2),
                                    reader.GetString(3),
                                    reader.GetString(4),
                                    reader.GetInt64(5),
                                    reader.GetString(6),
                                    reader.GetString(7)));
                            }
                        }
                        catch (Exception profileBodyFailure)
                        { readerScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    catch (Exception profileBodyFailure)
                    { cmdScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
                catch (Exception profileBodyFailure)
                { profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            { profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ProviderContentStopCapacitySnapshot> ReadProviderContentStopCapacitySnapshotAsync(
        string accountId,
        string accountIncarnationId,
        CancellationToken cancellationToken)
    {
        ValidateProviderStopIdentity(Guid.NewGuid(), accountId, accountIncarnationId);
        var lease = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var leaseScope = RetainProfileSqlResource(lease);
        using var leaseExecution = leaseScope.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var connScope = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var txScope = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var snapshot = await ReadProviderStopCapacityInTransactionAsync(
                        connection, transaction, accountId, accountIncarnationId, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return snapshot;
                }
                catch (Exception profileBodyFailure)
                { txScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            { connScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { leaseScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    /// <summary>
    /// Bounded D4b whole-operation 90-day UTC ordinary Stop retention (<c>L1175</c>, <c>L1179</c>, <c>L1180</c>).
    /// Moves only complete acknowledged non-review-required rosters into <c>0091</c> compact replay
    /// tombstones inside one write transaction without updating <c>provider_content_fetch_tickets</c>
    /// and refuses cleanly when compact capacity is exhausted or any removal intent is pending.
    /// </summary>
    public async Task<ProviderContentStopRetentionResult> RetireExpiredProviderContentStopOperationsAsync(
        string accountId,
        string accountIncarnationId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        ValidateProviderStopIdentity(Guid.NewGuid(), accountId, accountIncarnationId);
        var lease = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var leaseScope = RetainProfileSqlResource(lease);
        using var leaseExecution = leaseScope.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var connScope = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                using var txScope = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var result = await RetireExpiredProviderContentStopOperationsInTransactionAsync(
                        connection, transaction, accountId, accountIncarnationId, utcNow, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
                catch (Exception profileBodyFailure)
                { txScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            { connScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { leaseScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ProviderContentStopCapacitySnapshot> ReadProviderStopCapacityInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string accountIncarnationId,
        CancellationToken cancellationToken)
    {
        var liveOps = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM provider_content_stop_operations
            WHERE account_id IS $account AND account_incarnation_id IS $incarnation;
            """, cancellationToken, transaction, ("$account", accountId), ("$incarnation", accountIncarnationId)).ConfigureAwait(false);
        var liveAccTickets = await ScalarAsync<long>(connection, """
            SELECT COALESCE(SUM(total_tickets), 0) FROM provider_content_stop_operations
            WHERE account_id IS $account AND account_incarnation_id IS $incarnation;
            """, cancellationToken, transaction, ("$account", accountId), ("$incarnation", accountIncarnationId)).ConfigureAwait(false);
        var liveGlobalTickets = await ScalarAsync<long>(connection, """
            SELECT COALESCE(SUM(total_tickets), 0) FROM provider_content_stop_operations;
            """, cancellationToken, transaction).ConfigureAwait(false);

        long retiredAccOps = 0;
        long retiredAccTickets = 0;
        long retiredGlobalOps = 0;
        long retiredGlobalTokens = 0;
        long removalTombstones = 0;

        if (await ReadStopRetirementSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false) == StopRetirementSchemaKind.Available)
        {
            retiredAccOps = await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_retired_operations
                WHERE account_id IS $account AND account_incarnation_id IS $incarnation;
                """, cancellationToken, transaction, ("$account", accountId), ("$incarnation", accountIncarnationId)).ConfigureAwait(false);
            retiredAccTickets = await ScalarAsync<long>(connection, """
                SELECT COALESCE(SUM(total_tickets), 0) FROM provider_content_stop_retired_operations
                WHERE account_id IS $account AND account_incarnation_id IS $incarnation;
                """, cancellationToken, transaction, ("$account", accountId), ("$incarnation", accountIncarnationId)).ConfigureAwait(false);
            retiredGlobalOps = await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_retired_operations;
                """, cancellationToken, transaction).ConfigureAwait(false);
            retiredGlobalTokens = await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_retired_tokens;
                """, cancellationToken, transaction).ConfigureAwait(false);
        }

        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name='provider_content_stop_removal_tombstones';
            """, cancellationToken, transaction).ConfigureAwait(false) == 1)
        {
            removalTombstones = await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM provider_content_stop_removal_tombstones;
                """, cancellationToken, transaction).ConfigureAwait(false);
        }

        return new ProviderContentStopCapacitySnapshot(
            LiveAccountIncarnationOperations: liveOps,
            LiveAccountIncarnationTickets: liveAccTickets,
            LiveGlobalTickets: liveGlobalTickets,
            RetiredAccountIncarnationOperations: retiredAccOps,
            RetiredAccountIncarnationTickets: retiredAccTickets,
            RetiredGlobalOperations: retiredGlobalOps,
            RetiredGlobalTokens: retiredGlobalTokens,
            RemovalTombstones: removalTombstones,
            MaxLivePerIncarnationTickets: MaxLiveStopTicketsPerIncarnation,
            MaxLiveGlobalTickets: MaxLiveStopTicketsGlobal,
            MaxRetiredPerIncarnationTickets: MaxRetiredStopTicketsPerIncarnation,
            MaxRetiredGlobalOperations: MaxRetiredStopOperationsGlobal,
            MaxRetiredGlobalTokens: MaxRetiredStopTokensGlobal,
            MaxRemovalTombstones: MaxRemovalTombstonesGlobal);
    }

    private sealed record StopRetentionCandidateRow(
        string OperationId,
        int TotalTickets,
        string State,
        string? CreatedAtUtcText,
        string? ReadyAtUtcText);

    private static async Task<ProviderContentStopRetentionResult> RetireExpiredProviderContentStopOperationsInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string accountId,
        string accountIncarnationId,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken)
    {
        var capturedUtc = utcNow.ToUniversalTime();
        var cutoffUtc = capturedUtc.AddDays(-ProviderContentStopOrdinaryRetentionDays);
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await RequireProviderStopLiveAccountAsync(connection, transaction, accountId, accountIncarnationId, encoding, cancellationToken).ConfigureAwait(false);

        var capacity = await ReadProviderStopCapacityInTransactionAsync(
            connection, transaction, accountId, accountIncarnationId, cancellationToken).ConfigureAwait(false);

        if (await ReadStopRetirementSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false) != StopRetirementSchemaKind.Available)
        {
            return new(
                ProviderContentStopRetentionOutcomeKind.HeldSchemaUnavailable,
                capturedUtc, cutoffUtc, 0, 0, 0, 0, capacity,
                "stop_ordinary_retirement_schema_unavailable");
        }

        var hasRemovalIntent = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM account_removal_intents WHERE account_id IS $account);
            """, cancellationToken, transaction, ("$account", accountId)).ConfigureAwait(false) != 0;
        if (hasRemovalIntent)
        {
            return new(
                ProviderContentStopRetentionOutcomeKind.HeldAccountRemovalPending,
                capturedUtc, cutoffUtc, 0, 0, 0, 0, capacity,
                "account_removal_intent_holds_ordinary_stop_retention");
        }

        var candidates = new List<StopRetentionCandidateRow>();
        {
            var cmd = CreateCommand(connection, """
                SELECT
                    CASE WHEN typeof(operation_id)='text' AND length(CAST(operation_id AS BLOB))=32
                        THEN CAST(operation_id AS BLOB) END,
                    total_tickets,
                    CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=16
                        THEN CAST(state AS BLOB) END,
                    CASE WHEN typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64
                        THEN CAST(created_at_utc AS BLOB) END,
                    CASE WHEN typeof(ready_at_utc)='text' AND length(CAST(ready_at_utc AS BLOB)) BETWEEN 1 AND 64
                        THEN CAST(ready_at_utc AS BLOB) END
                FROM provider_content_stop_operations
                WHERE account_id IS $account AND account_incarnation_id IS $incarnation
                ORDER BY created_at_utc ASC, operation_id ASC
                LIMIT 1025;
                """, transaction);
            await using var cmdScope = RetainProfileSqlResource(cmd);
            try
            {
                AddParameter(cmd, "$account", accountId);
                AddParameter(cmd, "$incarnation", accountIncarnationId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(() => cmd.ExecuteReaderAsync(cancellationToken)).ConfigureAwait(false);
                await using var readerScope = RetainProfileSqlResource(reader);
                try
                {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var opId = reader.IsDBNull(0) ? null : ReadProviderFetchText(reader, 0, encoding);
                        var total = reader.GetInt64(1);
                        var state = reader.IsDBNull(2) ? null : ReadProviderFetchText(reader, 2, encoding);
                        var createdText = reader.IsDBNull(3) ? null : ReadProviderFetchText(reader, 3, encoding);
                        var readyText = reader.IsDBNull(4) ? null : ReadProviderFetchText(reader, 4, encoding);
                        if (opId is not null && state is not null && total is >= 1 and <= MaximumProviderStopRosterTickets)
                        {
                            candidates.Add(new StopRetentionCandidateRow(opId, (int)total, state, createdText, readyText));
                        }
                    }
                }
                catch (Exception profileBodyFailure)
                { readerScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            { cmdScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        var retiredOpCount = 0;
        var retiredTicketCount = 0;
        var skippedUnderAgeOrIncomplete = 0;
        var skippedMalformedOrFuture = 0;
        var capacityHeld = false;
        var retiredAtText = FormatInstant(capturedUtc);

        foreach (var candidate in candidates)
        {
            if (candidate.State != "Ready" ||
                !StopGuid(candidate.OperationId))
            {
                skippedUnderAgeOrIncomplete++;
                continue;
            }

            if (!StopTime(candidate.CreatedAtUtcText, out var opCreatedUtc) ||
                !StopTime(candidate.ReadyAtUtcText, out var opReadyUtc) ||
                opCreatedUtc > opReadyUtc ||
                opCreatedUtc > capturedUtc ||
                opReadyUtc > capturedUtc)
            {
                skippedMalformedOrFuture++;
                continue;
            }

            var eligibility = await EvaluateCandidateTicketsForOrdinaryRetirementAsync(
                connection, transaction, candidate.OperationId, accountId, accountIncarnationId,
                candidate.TotalTickets, opCreatedUtc, capturedUtc, cutoffUtc, encoding, cancellationToken).ConfigureAwait(false);

            if (eligibility == CandidateTicketEligibility.MalformedOrFuture)
            {
                skippedMalformedOrFuture++;
                continue;
            }

            if (eligibility == CandidateTicketEligibility.UnderAgeOrIncomplete)
            {
                skippedUnderAgeOrIncomplete++;
                continue;
            }

            if (opCreatedUtc > cutoffUtc || opReadyUtc > cutoffUtc)
            {
                skippedUnderAgeOrIncomplete++;
                continue;
            }

            var runningSnapshot = capacity with
            {
                LiveAccountIncarnationOperations = Math.Max(0, capacity.LiveAccountIncarnationOperations - retiredOpCount),
                LiveAccountIncarnationTickets = Math.Max(0, capacity.LiveAccountIncarnationTickets - retiredTicketCount),
                LiveGlobalTickets = Math.Max(0, capacity.LiveGlobalTickets - retiredTicketCount),
                RetiredAccountIncarnationOperations = capacity.RetiredAccountIncarnationOperations + retiredOpCount,
                RetiredAccountIncarnationTickets = capacity.RetiredAccountIncarnationTickets + retiredTicketCount,
                RetiredGlobalOperations = capacity.RetiredGlobalOperations + retiredOpCount,
                RetiredGlobalTokens = capacity.RetiredGlobalTokens + retiredTicketCount
            };

            if (!runningSnapshot.CanRetireCompactOperation(candidate.TotalTickets))
            {
                capacityHeld = true;
                break;
            }

            await ExecuteNonQueryAsync(connection, """
                INSERT INTO provider_content_stop_ordinary_retirement_admissions (
                    operation_id, account_id, account_incarnation_id, expected_ticket_count,
                    expected_created_at_utc, expected_ready_at_utc, retired_at_utc)
                VALUES ($op, $account, $incarnation, $count, $created, $ready, $retiredAt);
                """, cancellationToken, transaction,
                ("$op", candidate.OperationId),
                ("$account", accountId),
                ("$incarnation", accountIncarnationId),
                ("$count", candidate.TotalTickets),
                ("$created", candidate.CreatedAtUtcText),
                ("$ready", candidate.ReadyAtUtcText),
                ("$retiredAt", retiredAtText)).ConfigureAwait(false);

            retiredOpCount++;
            retiredTicketCount += candidate.TotalTickets;
        }

        var refreshedCapacity = await ReadProviderStopCapacityInTransactionAsync(
            connection, transaction, accountId, accountIncarnationId, cancellationToken).ConfigureAwait(false);

        if (capacityHeld && retiredOpCount == 0)
        {
            return new(
                ProviderContentStopRetentionOutcomeKind.HeldCompactCapacityFull,
                capturedUtc, cutoffUtc, 0, 0, skippedUnderAgeOrIncomplete, skippedMalformedOrFuture,
                refreshedCapacity, "provider_stop_compact_retirement_capacity_full");
        }

        if (retiredOpCount > 0)
        {
            return new(
                ProviderContentStopRetentionOutcomeKind.Retired,
                capturedUtc, cutoffUtc, retiredOpCount, retiredTicketCount,
                skippedUnderAgeOrIncomplete, skippedMalformedOrFuture, refreshedCapacity,
                capacityHeld ? "provider_stop_compact_retirement_capacity_reached_partial_stop" : null);
        }

        return new(
            ProviderContentStopRetentionOutcomeKind.NothingEligible,
            capturedUtc, cutoffUtc, 0, 0, skippedUnderAgeOrIncomplete, skippedMalformedOrFuture,
            refreshedCapacity, null);
    }

    private enum CandidateTicketEligibility
    {
        Eligible = 0,
        UnderAgeOrIncomplete = 1,
        MalformedOrFuture = 2
    }

    private static async Task<CandidateTicketEligibility> EvaluateCandidateTicketsForOrdinaryRetirementAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string operationId,
        string accountId,
        string accountIncarnationId,
        int expectedTotalTickets,
        DateTimeOffset opCreatedUtc,
        DateTimeOffset capturedUtc,
        DateTimeOffset cutoffUtc,
        Encoding encoding,
        CancellationToken cancellationToken)
    {
        var observedTickets = 0;
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var hasIncompleteOrUnderAge = false;
        var hasMalformedOrFuture = false;

        var cmd = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(t.fetch_token)='text' AND length(CAST(t.fetch_token AS BLOB))=32
                    THEN CAST(t.fetch_token AS BLOB) END,
                CASE WHEN typeof(t.fetch_created_at_utc)='text' AND length(CAST(t.fetch_created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(t.fetch_created_at_utc AS BLOB) END,
                CASE WHEN typeof(t.state)='text' AND length(CAST(t.state AS BLOB))<=16
                    THEN CAST(t.state AS BLOB) END,
                CASE WHEN typeof(t.result_kind)='text' AND length(CAST(t.result_kind AS BLOB))<=32
                    THEN CAST(t.result_kind AS BLOB) END,
                CASE WHEN typeof(t.fetch_kind)='text' AND length(CAST(t.fetch_kind AS BLOB))<=16
                    THEN CAST(t.fetch_kind AS BLOB) END,
                CASE WHEN typeof(t.publication_kind)='text' AND length(CAST(t.publication_kind AS BLOB))<=16
                    THEN CAST(t.publication_kind AS BLOB) END,
                CASE WHEN typeof(t.publication_hold_code)='text' AND length(CAST(t.publication_hold_code AS BLOB))<=32
                    THEN CAST(t.publication_hold_code AS BLOB) END,
                t.ticket_cancellation_changed,
                CASE WHEN typeof(t.acknowledged_at_utc)='text' AND length(CAST(t.acknowledged_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(t.acknowledged_at_utc AS BLOB) END,
                EXISTS(SELECT 1 FROM provider_content_fetch_tickets f
                    WHERE f.token IS t.fetch_token
                      AND f.created_at_utc IS t.fetch_created_at_utc
                      AND f.account_id IS $account
                      AND f.account_incarnation_id IS $incarnation),
                EXISTS(SELECT 1 FROM provider_content_stop_tickets other
                    WHERE other.fetch_token IS t.fetch_token AND other.operation_id IS NOT t.operation_id)
            FROM provider_content_stop_tickets t
            WHERE t.operation_id IS $op
            ORDER BY t.ordinal ASC
            LIMIT 513;
            """, transaction);
        await using var cmdScope = RetainProfileSqlResource(cmd);
        try
        {
            AddParameter(cmd, "$op", operationId);
            AddParameter(cmd, "$account", accountId);
            AddParameter(cmd, "$incarnation", accountIncarnationId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(() => cmd.ExecuteReaderAsync(cancellationToken)).ConfigureAwait(false);
            await using var readerScope = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    observedTickets++;
                    var token = reader.IsDBNull(0) ? null : ReadProviderFetchText(reader, 0, encoding);
                    var fetchCreatedText = reader.IsDBNull(1) ? null : ReadProviderFetchText(reader, 1, encoding);
                    var state = reader.IsDBNull(2) ? null : ReadProviderFetchText(reader, 2, encoding);
                    var resultKind = reader.IsDBNull(3) ? null : ReadProviderFetchText(reader, 3, encoding);
                    var fetchKind = reader.IsDBNull(4) ? null : ReadProviderFetchText(reader, 4, encoding);
                    var publicationKind = reader.IsDBNull(5) ? null : ReadProviderFetchText(reader, 5, encoding);
                    var holdCode = reader.IsDBNull(6) ? null : ReadProviderFetchText(reader, 6, encoding);
                    var cancelChanged = reader.IsDBNull(7) ? -1L : reader.GetInt64(7);
                    var ackText = reader.IsDBNull(8) ? null : ReadProviderFetchText(reader, 8, encoding);
                    var issuerMatches = reader.GetInt64(9) == 1;
                    var duplicateTokenElsewhere = reader.GetInt64(10) == 1;

                    if (!StopGuid(token) || !seenTokens.Add(token!) || !StopTime(fetchCreatedText, out var fetchCreatedUtc))
                    {
                        hasMalformedOrFuture = true;
                        continue;
                    }

                    if (fetchCreatedUtc > opCreatedUtc || fetchCreatedUtc > capturedUtc || !issuerMatches || duplicateTokenElsewhere)
                    {
                        hasMalformedOrFuture = true;
                        continue;
                    }

                    if (state != "Acknowledged")
                    {
                        hasIncompleteOrUnderAge = true;
                        continue;
                    }

                    if (!StopTime(ackText, out var acknowledgedAtUtc) ||
                        acknowledgedAtUtc > capturedUtc ||
                        acknowledgedAtUtc < opCreatedUtc)
                    {
                        hasMalformedOrFuture = true;
                        continue;
                    }

                    var isNonReviewTerminal =
                        (resultKind == "AlreadyCommitted" && publicationKind == "Committed" && cancelChanged == 0) ||
                        (resultKind == "PublicationCancelled" && publicationKind == "Held" && holdCode == "Cancelled" && fetchKind == "Cancelled") ||
                        (resultKind == "FetchCancelled" && publicationKind == "Unknown" && fetchKind == "Cancelled" && cancelChanged == 1);

                    if (!isNonReviewTerminal || acknowledgedAtUtc > cutoffUtc)
                    {
                        hasIncompleteOrUnderAge = true;
                    }
                }
            }
            catch (Exception profileBodyFailure)
            { readerScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { cmdScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        if (observedTickets != expectedTotalTickets || hasMalformedOrFuture)
        {
            return CandidateTicketEligibility.MalformedOrFuture;
        }

        return hasIncompleteOrUnderAge
            ? CandidateTicketEligibility.UnderAgeOrIncomplete
            : CandidateTicketEligibility.Eligible;
    }

    public async Task<ProviderContentStopHistoryHeadSnapshot> ComputeStopHistoryHeadSnapshotAsync(
        CancellationToken cancellationToken)
    {
        var lease = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
        await using var leaseScope = RetainProfileSqlResource(lease);
        using var leaseExecution = leaseScope.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var connScope = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var txScope = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                    var head = await ComputeStopHistoryHeadInTransactionAsync(
                        connection, transaction, encoding, DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return head;
                }
                catch (Exception profileBodyFailure)
                { txScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            { connScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { leaseScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<ProviderContentStopRollbackFenceVerdict> EvaluateStopHistoryRollbackFenceAsync(
        IProviderContentStopHistoryHeadStore trustedHeadStore,
        bool allowInitialBootstrapOnEmptyHistory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trustedHeadStore);
        var observed = await ComputeStopHistoryHeadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var trusted = await trustedHeadStore.ReadTrustedHeadAsync(cancellationToken).ConfigureAwait(false);

        if (trusted is null)
        {
            return observed.MonotonicGeneration == 0 && allowInitialBootstrapOnEmptyHistory
                ? new(ProviderContentStopRollbackDisposition.BootstrapEmptyHistory, observed, null, null)
                : new(ProviderContentStopRollbackDisposition.HeldExternalHeadUnreconciled, observed, null,
                    "missing_trusted_external_stop_history_head");
        }

        if (trusted.MonotonicGeneration < 0 ||
            trusted.LiveOperationCount < 0 ||
            trusted.RetiredOperationCount < 0 ||
            trusted.RemovalTombstoneCount < 0 ||
            trusted.MonotonicGeneration != checked(trusted.LiveOperationCount + trusted.RetiredOperationCount + trusted.RemovalTombstoneCount) ||
            !IsLowerHexSha256(trusted.CanonicalHeadDigest))
        {
            return new(ProviderContentStopRollbackDisposition.HeldInvalidExternalHead, observed, trusted,
                "invalid_trusted_external_stop_history_head");
        }

        if (trusted.MonotonicGeneration > observed.MonotonicGeneration)
        {
            return new(ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected, observed, trusted,
                "stop_history_generation_rolled_back_relative_to_trusted_external_head");
        }

        if (trusted.MonotonicGeneration == observed.MonotonicGeneration)
        {
            return FixedHexEquals(trusted.CanonicalHeadDigest, observed.CanonicalHeadDigest)
                ? new(ProviderContentStopRollbackDisposition.VerifiedCurrent, observed, trusted, null)
                : new(ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected, observed, trusted,
                    "stop_history_digest_mismatch_at_equal_generation");
        }

        return new(ProviderContentStopRollbackDisposition.HeldExternalHeadUnreconciled, observed, trusted,
            "stop_history_ahead_of_trusted_external_head_requires_reconciliation");
    }

    public async Task<ProviderContentStopHistoryHeadSnapshot> RecordTrustedStopHistoryHeadAsync(
        IProviderContentStopHistoryHeadStore trustedHeadStore,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(trustedHeadStore);
        var snapshot = await ComputeStopHistoryHeadSnapshotAsync(cancellationToken).ConfigureAwait(false);
        await trustedHeadStore.WriteTrustedHeadAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return snapshot;
    }

    private static async Task<ProviderContentStopHistoryHeadSnapshot> ComputeStopHistoryHeadInTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Encoding encoding,
        DateTimeOffset recordedAtUtc,
        CancellationToken cancellationToken)
    {
        var entries = new List<(string Kind, string OperationId, string AccountId, string IncarnationId, long TotalTickets)>();

        await CollectHeadEntriesAsync(connection, transaction, encoding, "Live", """
            SELECT CAST(operation_id AS BLOB), CAST(account_id AS BLOB), CAST(account_incarnation_id AS BLOB), total_tickets
            FROM provider_content_stop_operations
            ORDER BY operation_id ASC;
            """, entries, cancellationToken).ConfigureAwait(false);

        if (await ReadStopRetirementSchemaAsync(connection, transaction, cancellationToken).ConfigureAwait(false) == StopRetirementSchemaKind.Available)
        {
            await CollectHeadEntriesAsync(connection, transaction, encoding, "CompactRetired", """
                SELECT CAST(operation_id AS BLOB), CAST(account_id AS BLOB), CAST(account_incarnation_id AS BLOB), total_tickets
                FROM provider_content_stop_retired_operations
                ORDER BY operation_id ASC;
                """, entries, cancellationToken).ConfigureAwait(false);
        }

        if (await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name='provider_content_stop_removal_tombstones';
            """, cancellationToken, transaction).ConfigureAwait(false) == 1)
        {
            await CollectHeadEntriesAsync(connection, transaction, encoding, "RemovalTombstone", """
                SELECT CAST(operation_id AS BLOB), CAST(account_id AS BLOB), CAST(account_incarnation_id AS BLOB), total_tickets
                FROM provider_content_stop_removal_tombstones
                ORDER BY operation_id ASC;
                """, entries, cancellationToken).ConfigureAwait(false);
        }

        long liveCount = 0;
        long retiredCount = 0;
        long tombstoneCount = 0;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(StopHistoryHeadDomain);
        Span<byte> totalBuf = stackalloc byte[8];
        foreach (var entry in entries)
        {
            switch (entry.Kind)
            {
                case "Live":
                    liveCount++;
                    break;
                case "CompactRetired":
                    retiredCount++;
                    break;
                case "RemovalTombstone":
                    tombstoneCount++;
                    break;
            }

            AppendHeadText(hash, entry.Kind);
            AppendHeadText(hash, entry.OperationId);
            AppendHeadText(hash, entry.AccountId);
            AppendHeadText(hash, entry.IncarnationId);
            BinaryPrimitives.WriteInt64LittleEndian(totalBuf, entry.TotalTickets);
            hash.AppendData(totalBuf);
        }

        var generation = checked(liveCount + retiredCount + tombstoneCount);
        var digest = Convert.ToHexStringLower(hash.GetHashAndReset());
        return new ProviderContentStopHistoryHeadSnapshot(
            MonotonicGeneration: generation,
            LiveOperationCount: liveCount,
            RetiredOperationCount: retiredCount,
            RemovalTombstoneCount: tombstoneCount,
            CanonicalHeadDigest: digest,
            RecordedAtUtc: recordedAtUtc.ToUniversalTime());
    }

    private static async Task CollectHeadEntriesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Encoding encoding,
        string kind,
        string sql,
        List<(string Kind, string OperationId, string AccountId, string IncarnationId, long TotalTickets)> entries,
        CancellationToken cancellationToken)
    {
        var cmd = CreateCommand(connection, sql, transaction);
        await using var cmdScope = RetainProfileSqlResource(cmd);
        try
        {
            var reader = await AcquireProfileSqlPhysicalResourceAsync(() => cmd.ExecuteReaderAsync(cancellationToken)).ConfigureAwait(false);
            await using var readerScope = RetainProfileSqlResource(reader);
            try
            {
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var opId = ReadProviderFetchText(reader, 0, encoding) ?? string.Empty;
                    var accountId = ReadProviderFetchText(reader, 1, encoding) ?? string.Empty;
                    var incarnationId = ReadProviderFetchText(reader, 2, encoding) ?? string.Empty;
                    var totalTickets = reader.GetInt64(3);
                    entries.Add((kind, opId, accountId, incarnationId, totalTickets));
                }
            }
            catch (Exception profileBodyFailure)
            { readerScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        catch (Exception profileBodyFailure)
        { cmdScope.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void AppendHeadText(IncrementalHash hash, string value)
    {
        var bytes = StopHeadUtf8.GetBytes(value);
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(len, bytes.Length);
        hash.AppendData(len);
        hash.AppendData(bytes);
    }

    private static bool IsLowerHexSha256(string? value) =>
        value is { Length: 64 } &&
        value.All(static ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool FixedHexEquals(string left, string right)
    {
        var a = StopHeadUtf8.GetBytes(left);
        var b = StopHeadUtf8.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
