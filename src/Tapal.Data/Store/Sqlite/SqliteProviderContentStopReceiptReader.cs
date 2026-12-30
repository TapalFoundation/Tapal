using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Tapal.Data.Store.Sqlite;

/// <summary>Read-only, token-free cross-reopen Stop observation; no effect path consumes it.</summary>
public sealed partial class SqliteLocalMailStore : IProviderContentStopReceiptReader
{
    public async Task<ProviderContentStopReceiptReadResult> ReadProviderContentStopOperationAsync(
        Guid operationId, string accountId, string accountIncarnationId, CancellationToken cancellationToken)
    {
        ValidateProviderStopIdentity(operationId, accountId, accountIncarnationId);
        cancellationToken.ThrowIfCancellationRequested();
        // In particular, do not initialize the store here: initialization may
        // create a mailbox key or migrate a database during a recovery read.
        if (!File.Exists(options.DatabasePath)) return StopRead(ProviderContentStopReceiptReadKind.Held);
        try
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                if (!File.Exists(options.DatabasePath)) return StopRead(ProviderContentStopReceiptReadKind.Held);
                if (options.EncryptAtRest)
                {
                    if (secretStore is null) return StopRead(ProviderContentStopReceiptReadKind.KeyUnavailable);
                    string? existingKey;
                    try { existingKey = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken); }
                    catch (OperationCanceledException) { throw; }
                    catch (OutOfMemoryException) { throw; }
                    catch (Exception) { return StopRead(ProviderContentStopReceiptReadKind.KeyUnavailable); }
                    if (string.IsNullOrWhiteSpace(existingKey))
                        return StopRead(ProviderContentStopReceiptReadKind.KeyUnavailable);
                }
                var connection = await OpenRetentionPreviewConnectionAsync(cancellationToken);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        // These reads, the Ready header and every ordinal share one SQLite
                        // snapshot. A partially prepared roster is never returned.
                        if (!await HasStopJournalSchemaAsync(connection, transaction, cancellationToken))
                            return StopRead(ProviderContentStopReceiptReadKind.Held);
                        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken);
                        if (await ScalarAsync<long>(connection,
                                "SELECT COUNT(*) FROM accounts WHERE id=$account;", cancellationToken,
                                transaction, ("$account", accountId)) != 1)
                            return StopRead(ProviderContentStopReceiptReadKind.Held);
                        var liveIncarnation = await ReadProviderFetchAccountIncarnationAsync(
                            connection, transaction, accountId, encoding, cancellationToken);
                        if (!string.Equals(liveIncarnation, accountIncarnationId, StringComparison.Ordinal))
                            return StopRead(ProviderContentStopReceiptReadKind.Held);

                        var retirementSchema = await ReadStopRetirementSchemaAsync(
                            connection, transaction, cancellationToken);
                        if (retirementSchema == StopRetirementSchemaKind.Held)
                            return StopRead(ProviderContentStopReceiptReadKind.Held);
                        var header = await ReadStopHeaderAsync(connection, transaction, operationId,
                            accountId, accountIncarnationId, encoding, cancellationToken);
                        // The live header and 0091 tombstone are inspected in one snapshot.
                        // The retired route never reconstructs a deleted ticket/effect path.
                        ProviderContentStopReceiptReadResult? retired = null;
                        if (retirementSchema == StopRetirementSchemaKind.Available)
                            retired = await ReadStopRetiredOperationAsync(connection, transaction,
                                operationId, accountId, accountIncarnationId, encoding, cancellationToken);
                        if (retired?.Kind == ProviderContentStopReceiptReadKind.Malformed ||
                            (header is not null && retired?.Kind == ProviderContentStopReceiptReadKind.Retired))
                            return StopRead(ProviderContentStopReceiptReadKind.Malformed);
                        if (header is null)
                        {
                            await transaction.CommitAsync(cancellationToken);
                            return retired ?? StopRead(ProviderContentStopReceiptReadKind.Missing);
                        }
                        if (header.Value.Kind != ProviderContentStopReceiptReadKind.Complete)
                            return StopRead(header.Value.Kind);
                        var created = header.Value.Created;
                        var ready = header.Value.Ready;
                        var total = header.Value.Total;
                        var tickets = await ReadStopTicketsAsync(connection, transaction, operationId,
                            accountId, accountIncarnationId, total, encoding, cancellationToken);
                        if (tickets is null) return StopRead(ProviderContentStopReceiptReadKind.Malformed);
                        await transaction.CommitAsync(cancellationToken);
                        return new(ProviderContentStopReceiptReadKind.Complete,
                            new ProviderContentStopOperationReceipt(operationId, accountId, accountIncarnationId,
                                created, ready, tickets));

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
        catch (OperationCanceledException) { throw; }
        catch (OutOfMemoryException) { throw; }
        catch (InvalidDataException) { return StopRead(ProviderContentStopReceiptReadKind.Malformed); }
        catch (InvalidCastException) { return StopRead(ProviderContentStopReceiptReadKind.Malformed); }
        catch (FormatException) { return StopRead(ProviderContentStopReceiptReadKind.Malformed); }
        catch (OverflowException) { return StopRead(ProviderContentStopReceiptReadKind.Malformed); }
        // Wrong/missing keys, unsupported migration history, a busy store and
        // other failed reads cannot establish absence or a complete receipt.
        catch (Exception) { return StopRead(ProviderContentStopReceiptReadKind.Held); }
    }

    /// <summary>
    /// Unified cross-reopen and post-removal Stop observation (<c>D3d</c>): checks external
    /// trusted backup-rollback fencing first, then live <c>0089</c> / ordinary-retired <c>0091</c>,
    /// and finally <c>0123</c> post-<c>DeleteLocalData</c> token-free removal tombstones without
    /// exposing raw tokens or recovery effect authority.
    /// </summary>
    public async Task<ProviderContentStopDurableReceiptObservation> ReadProviderContentStopDurableReceiptAsync(
        Guid operationId,
        string accountId,
        string accountIncarnationId,
        IProviderContentStopHistoryHeadStore? trustedHeadStore,
        bool allowInitialBootstrapOnEmptyHistory,
        CancellationToken cancellationToken)
    {
        ValidateProviderStopIdentity(operationId, accountId, accountIncarnationId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(options.DatabasePath))
        {
            return new(ProviderContentStopDurableReadKind.Held, DiagnosticCode: "stop_db_missing");
        }

        ProviderContentStopRollbackFenceVerdict? rollbackVerdict = null;
        if (trustedHeadStore is not null)
        {
            try
            {
                rollbackVerdict = await EvaluateStopHistoryRollbackFenceAsync(
                    trustedHeadStore, allowInitialBootstrapOnEmptyHistory, cancellationToken).ConfigureAwait(false);
                var isHardRollbackOrCorrupt = rollbackVerdict.Disposition is
                    ProviderContentStopRollbackDisposition.HeldBackupRollbackSuspected
                    or ProviderContentStopRollbackDisposition.HeldInvalidExternalHead;
                var isUnreconciledBlocked = rollbackVerdict.Disposition ==
                    ProviderContentStopRollbackDisposition.HeldExternalHeadUnreconciled &&
                    !allowInitialBootstrapOnEmptyHistory;
                if (isHardRollbackOrCorrupt || isUnreconciledBlocked)
                {
                    return new(
                        ProviderContentStopDurableReadKind.HeldBackupRollback,
                        RollbackVerdict: rollbackVerdict,
                        DiagnosticCode: rollbackVerdict.HoldReason ?? "stop_history_backup_rollback_suspected");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (OutOfMemoryException) { throw; }
            catch (Exception)
            {
                return new(ProviderContentStopDurableReadKind.Held, DiagnosticCode: "stop_history_head_verification_failed");
            }
        }

        var liveOrRetired = await ReadProviderContentStopOperationAsync(
            operationId, accountId, accountIncarnationId, cancellationToken).ConfigureAwait(false);

        if (liveOrRetired.Kind is ProviderContentStopReceiptReadKind.Complete
            or ProviderContentStopReceiptReadKind.Retired
            or ProviderContentStopReceiptReadKind.KeyUnavailable
            or ProviderContentStopReceiptReadKind.Malformed)
        {
            return new(
                liveOrRetired.Kind switch
                {
                    ProviderContentStopReceiptReadKind.Complete => ProviderContentStopDurableReadKind.Complete,
                    ProviderContentStopReceiptReadKind.Retired => ProviderContentStopDurableReadKind.Retired,
                    ProviderContentStopReceiptReadKind.KeyUnavailable => ProviderContentStopDurableReadKind.KeyUnavailable,
                    _ => ProviderContentStopDurableReadKind.Malformed
                },
                LiveOrRetiredResult: liveOrRetired,
                RollbackVerdict: rollbackVerdict);
        }

        if (liveOrRetired.Kind == ProviderContentStopReceiptReadKind.Missing)
        {
            var removalAfterMiss = await TryReadRemovalTombstoneAsync(
                operationId, accountId, accountIncarnationId, rollbackVerdict, cancellationToken).ConfigureAwait(false);
            return removalAfterMiss ?? new(
                ProviderContentStopDurableReadKind.Missing,
                LiveOrRetiredResult: liveOrRetired,
                RollbackVerdict: rollbackVerdict);
        }

        // Held from ReadProviderContentStopOperationAsync can indicate account was deleted via D4c DeleteLocalData
        // (live account absent) or incarnation changed. Check 0123 token-free removal tombstones before returning Held.
        var removalAfterHeld = await TryReadRemovalTombstoneAsync(
            operationId, accountId, accountIncarnationId, rollbackVerdict, cancellationToken).ConfigureAwait(false);
        return removalAfterHeld ?? new(
            ProviderContentStopDurableReadKind.Held,
            LiveOrRetiredResult: liveOrRetired,
            RollbackVerdict: rollbackVerdict,
            DiagnosticCode: "stop_operation_held_pending_verification");
    }

    private async Task<ProviderContentStopDurableReceiptObservation?> TryReadRemovalTombstoneAsync(
        Guid operationId,
        string accountId,
        string accountIncarnationId,
        ProviderContentStopRollbackFenceVerdict? rollbackVerdict,
        CancellationToken cancellationToken)
    {
        try
        {
            var lease = await AcquireOperationLeaseAsync(cancellationToken).ConfigureAwait(false);
            await using var profilePhysical1 = RetainProfileSqlResource(lease);
            using var leaseExecution = profilePhysical1.EnterLifecycleExecution();
            try
            {
                if (!File.Exists(options.DatabasePath)) return null;
                if (options.EncryptAtRest)
                {
                    if (secretStore is null)
                        return new(ProviderContentStopDurableReadKind.KeyUnavailable, RollbackVerdict: rollbackVerdict);
                    string? existingKey;
                    try { existingKey = await secretStore.ReadAsync(options.EncryptionKeyName, cancellationToken).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (OutOfMemoryException) { throw; }
                    catch (Exception)
                    {
                        return new(ProviderContentStopDurableReadKind.KeyUnavailable, RollbackVerdict: rollbackVerdict);
                    }
                    if (string.IsNullOrWhiteSpace(existingKey))
                        return new(ProviderContentStopDurableReadKind.KeyUnavailable, RollbackVerdict: rollbackVerdict);
                }

                var connection = await OpenRetentionPreviewConnectionAsync(cancellationToken).ConfigureAwait(false);
                await using var profilePhysical2 = RetainProfileSqlResource(connection);
                try
                {
                    var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                    using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                    try
                    {
                        if (await ScalarAsync<long>(connection, """
                            SELECT COUNT(*) FROM sqlite_master
                            WHERE type='table' AND name='provider_content_stop_removal_tombstones';
                            """, cancellationToken, transaction).ConfigureAwait(false) != 1)
                        {
                            return null;
                        }

                        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                        var cmd = CreateCommand(connection, """
                            SELECT
                                CASE WHEN typeof(account_id)='text' AND length(CAST(account_id AS BLOB)) BETWEEN 1 AND 16384
                                    THEN CAST(account_id AS BLOB) END, typeof(account_id),
                                CASE WHEN typeof(account_incarnation_id)='text' AND length(CAST(account_incarnation_id AS BLOB))=32
                                    THEN CAST(account_incarnation_id AS BLOB) END, typeof(account_incarnation_id),
                                CASE WHEN typeof(removal_operation_id)='text' AND length(CAST(removal_operation_id AS BLOB))=32
                                    THEN CAST(removal_operation_id AS BLOB) END, typeof(removal_operation_id),
                                total_tickets, typeof(total_tickets),
                                CASE WHEN typeof(source_kind)='text' AND length(CAST(source_kind AS BLOB))<=32
                                    THEN CAST(source_kind AS BLOB) END, typeof(source_kind),
                                CASE WHEN typeof(retired_at_utc)='text' AND length(CAST(retired_at_utc AS BLOB)) BETWEEN 1 AND 64
                                    THEN CAST(retired_at_utc AS BLOB) END, typeof(retired_at_utc)
                            FROM provider_content_stop_removal_tombstones
                            WHERE operation_id=$operation AND account_id IS $account
                              AND account_incarnation_id IS $incarnation
                            LIMIT 1;
                            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(cmd);
                        try
                        {
                            AddParameter(cmd, "$operation", operationId.ToString("N"));
                            AddParameter(cmd, "$account", accountId);
                            AddParameter(cmd, "$incarnation", accountIncarnationId);
                            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                            await using var profilePhysical5 = RetainProfileSqlResource(reader);
                            try
                            {
                                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                                    return null;

                                var storedAccount = StopText(reader, 0, 1, encoding);
                                var storedIncarnation = StopText(reader, 2, 3, encoding);
                                var removalOpText = StopText(reader, 4, 5, encoding);
                                var ticketCount = reader.GetString(7) == "integer" ? reader.GetInt64(6) : -1;
                                var sourceKind = StopText(reader, 8, 9, encoding);
                                var retiredText = StopText(reader, 10, 11, encoding);
                                if (!string.Equals(storedAccount, accountId, StringComparison.Ordinal) ||
                                    !string.Equals(storedIncarnation, accountIncarnationId, StringComparison.Ordinal) ||
                                    !StopGuid(removalOpText) ||
                                    !Guid.TryParseExact(removalOpText, "N", out var removalOperationId) ||
                                    ticketCount is < 1 or > 512 ||
                                    sourceKind is not ("LiveComplete" or "CompactRetired") ||
                                    !StopTime(retiredText, out var retiredAtUtc))
                                {
                                    return new(ProviderContentStopDurableReadKind.Malformed, RollbackVerdict: rollbackVerdict,
                                        DiagnosticCode: "malformed_stop_removal_tombstone");
                                }

                                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                                return new(
                                    ProviderContentStopDurableReadKind.RemovedAccountTombstone,
                                    RemovalTombstone: new ProviderContentStopRemovalTombstoneReceipt(
                                        operationId,
                                        accountId,
                                        accountIncarnationId,
                                        removalOperationId,
                                        (int)ticketCount,
                                        retiredAtUtc,
                                        sourceKind),
                                    RollbackVerdict: rollbackVerdict);
                            }
                            catch (Exception profileBodyFailure)
                            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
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
        catch (OperationCanceledException) { throw; }
        catch (OutOfMemoryException) { throw; }
        catch (InvalidDataException) { return new(ProviderContentStopDurableReadKind.Malformed, RollbackVerdict: rollbackVerdict); }
        catch (InvalidCastException) { return new(ProviderContentStopDurableReadKind.Malformed, RollbackVerdict: rollbackVerdict); }
        catch (FormatException) { return new(ProviderContentStopDurableReadKind.Malformed, RollbackVerdict: rollbackVerdict); }
        catch (OverflowException) { return new(ProviderContentStopDurableReadKind.Malformed, RollbackVerdict: rollbackVerdict); }
        catch (Exception) { return new(ProviderContentStopDurableReadKind.Held, RollbackVerdict: rollbackVerdict); }
    }

    private static ProviderContentStopReceiptReadResult StopRead(ProviderContentStopReceiptReadKind kind) => new(kind);

    private static async Task<bool> HasStopJournalSchemaAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        if (await ScalarAsync<long>(connection, """
                SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN
                    ('schema_migrations','accounts','provider_content_stop_operations',
                     'provider_content_stop_tickets','provider_content_fetch_tickets');
                """, ct, transaction) != 5)
            return false;
        return await ScalarAsync<long>(connection,
            "SELECT COUNT(*) FROM schema_migrations WHERE id=$id;", ct, transaction,
            ("$id", SqliteSchema.ProviderContentStopJournalMigrationId)) == 1;
    }

    private static async Task<(ProviderContentStopReceiptReadKind Kind, DateTimeOffset Created,
        DateTimeOffset Ready, int Total)?> ReadStopHeaderAsync(SqliteConnection connection,
        SqliteTransaction transaction, Guid operationId, string accountId, string incarnation,
        Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT
                CASE WHEN typeof(account_id)='text' AND length(CAST(account_id AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(account_id AS BLOB) END, typeof(account_id),
                CASE WHEN typeof(account_incarnation_id)='text' AND length(CAST(account_incarnation_id AS BLOB))=32
                    THEN CAST(account_incarnation_id AS BLOB) END, typeof(account_incarnation_id),
                total_tickets, typeof(total_tickets),
                CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=16
                    THEN CAST(state AS BLOB) END, typeof(state),
                CASE WHEN typeof(created_at_utc)='text' AND length(CAST(created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(created_at_utc AS BLOB) END, typeof(created_at_utc),
                CASE WHEN typeof(ready_at_utc)='text' AND length(CAST(ready_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(ready_at_utc AS BLOB) END, typeof(ready_at_utc)
            FROM provider_content_stop_operations
            WHERE operation_id=$operation AND account_id IS $account
                AND account_incarnation_id IS $incarnation;
            """, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$operation", operationId.ToString("N"));
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$incarnation", incarnation);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical5 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                var storedAccount = StopText(reader, 0, 1, encoding);
                var storedIncarnation = StopText(reader, 2, 3, encoding);
                var total = reader.GetString(5) == "integer" ? reader.GetInt64(4) : -1;
                var state = StopText(reader, 6, 7, encoding);
                var createdText = StopText(reader, 8, 9, encoding);
                var readyText = StopText(reader, 10, 11, encoding);
                if (storedAccount is null || storedIncarnation is null || state is null ||
                    createdText is null || readyText is null || total is < 1 or > 512 ||
                    !StopTime(createdText, out var created) || !StopTime(readyText, out var ready) ||
                    state != "Ready")
                    return (ProviderContentStopReceiptReadKind.Malformed, default, default, 0);
                if (storedAccount != accountId || storedIncarnation != incarnation)
                    return (ProviderContentStopReceiptReadKind.Malformed, default, default, 0);
                return (ProviderContentStopReceiptReadKind.Complete, created, ready, (int)total);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ProviderContentStopTicketReceipt[]?> ReadStopTicketsAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        string accountId, string incarnation, int total, Encoding encoding, CancellationToken ct)
    {
        var command = CreateCommand(connection, """
            SELECT ordinal, typeof(ordinal),
                CASE WHEN typeof(fetch_token)='text' AND length(CAST(fetch_token AS BLOB))=32
                    THEN CAST(fetch_token AS BLOB) END, typeof(fetch_token),
                CASE WHEN typeof(fetch_created_at_utc)='text' AND length(CAST(fetch_created_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(fetch_created_at_utc AS BLOB) END, typeof(fetch_created_at_utc),
                CASE WHEN typeof(state)='text' AND length(CAST(state AS BLOB))<=16
                    THEN CAST(state AS BLOB) END, typeof(state),
                CASE WHEN typeof(result_kind)='text' AND length(CAST(result_kind AS BLOB))<=32
                    THEN CAST(result_kind AS BLOB) END, typeof(result_kind),
                CASE WHEN typeof(fetch_kind)='text' AND length(CAST(fetch_kind AS BLOB))<=16
                    THEN CAST(fetch_kind AS BLOB) END, typeof(fetch_kind),
                CASE WHEN typeof(publication_kind)='text' AND length(CAST(publication_kind AS BLOB))<=16
                    THEN CAST(publication_kind AS BLOB) END, typeof(publication_kind),
                CASE WHEN typeof(publication_hold_code)='text' AND length(CAST(publication_hold_code AS BLOB))<=32
                    THEN CAST(publication_hold_code AS BLOB) END, typeof(publication_hold_code),
                ticket_cancellation_changed, typeof(ticket_cancellation_changed),
                CASE WHEN typeof(acknowledged_at_utc)='text' AND length(CAST(acknowledged_at_utc AS BLOB)) BETWEEN 1 AND 64
                    THEN CAST(acknowledged_at_utc AS BLOB) END, typeof(acknowledged_at_utc),
                EXISTS(SELECT 1 FROM provider_content_fetch_tickets fetch
                    WHERE fetch.token IS t.fetch_token AND fetch.account_id IS $account
                        AND fetch.account_incarnation_id IS $incarnation
                        AND fetch.created_at_utc IS t.fetch_created_at_utc)
            FROM provider_content_stop_tickets t WHERE operation_id=$operation
            ORDER BY ordinal LIMIT 513;
            """, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$operation", operationId.ToString("N"));
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$incarnation", incarnation);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical7 = RetainProfileSqlResource(reader);
            try
            {
                var result = new ProviderContentStopTicketReceipt[total];
                var seenTokens = new HashSet<string>(StringComparer.Ordinal);
                var count = 0;
                while (await reader.ReadAsync(ct))
                {
                    if (count >= total || reader.GetString(1) != "integer" || reader.GetInt64(0) != count)
                        return null;
                    var token = StopText(reader, 2, 3, encoding);
                    var fetchCreated = StopText(reader, 4, 5, encoding);
                    var stateText = StopText(reader, 6, 7, encoding);
                    if (!StopGuid(token) || !seenTokens.Add(token!) ||
                        !StopTime(fetchCreated, out var fetchAt) || stateText is null)
                        return null;
                    ProviderContentStopClaimState state;
                    if (stateText == "NotAttempted") state = ProviderContentStopClaimState.NotAttempted;
                    else if (stateText == "Unconfirmed") state = ProviderContentStopClaimState.Unconfirmed;
                    else if (stateText == "Acknowledged") state = ProviderContentStopClaimState.Acknowledged;
                    else return null;
                    var issuerMatches = reader.GetInt64(20) == 1;
                    var resultText = StopText(reader, 8, 9, encoding);
                    var fetchText = StopText(reader, 10, 11, encoding);
                    var publicationText = StopText(reader, 12, 13, encoding);
                    var holdText = StopText(reader, 14, 15, encoding);
                    var changedType = reader.GetString(17);
                    var acknowledgedText = StopText(reader, 18, 19, encoding);
                    if (state != ProviderContentStopClaimState.Acknowledged)
                    {
                        if (resultText is not null || fetchText is not null || publicationText is not null ||
                            holdText is not null || changedType != "null" || acknowledgedText is not null ||
                            reader.GetString(9) != "null" || reader.GetString(11) != "null" ||
                            reader.GetString(13) != "null" || reader.GetString(15) != "null" ||
                            reader.GetString(19) != "null" || !issuerMatches) return null;
                        result[count] = new(count, state, fetchAt, null, null, null, null, null, null);
                    }
                    else
                    {
                        if (!StopEnum(resultText, out ProviderContentAbandonmentKind resultKind) ||
                            !StopEnum(fetchText, out ProviderContentFetchObservationKind fetchKind) ||
                            !StopEnum(publicationText, out ProviderContentPublicationKind publicationKind) ||
                            changedType != "integer" || reader.GetInt64(16) is not (0 or 1) ||
                            !StopTime(acknowledgedText, out var acknowledgedAt))
                            return null;
                        ProviderContentPublicationHoldCode? hold = null;
                        if (publicationKind == ProviderContentPublicationKind.Held)
                        {
                            if (!StopEnum(holdText, out ProviderContentPublicationHoldCode parsedHold)) return null;
                            hold = parsedHold;
                        }
                        else if (holdText is not null || reader.GetString(15) != "null") return null;
                        var changed = reader.GetInt64(16) == 1;
                        if (!StopAcknowledgementShape(resultKind, fetchKind, publicationKind, hold, changed))
                            return null;
                        if (resultKind is not (ProviderContentAbandonmentKind.Unknown or
                            ProviderContentAbandonmentKind.TicketMismatch) && !issuerMatches)
                            return null;
                        result[count] = new(count, state, fetchAt, resultKind, fetchKind,
                            publicationKind, hold, changed, acknowledgedAt);
                    }
                    count++;
                }
                return count == total ? result : null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static string? StopText(SqliteDataReader reader, int value, int type, Encoding encoding)
    {
        var kind = reader.GetString(type);
        if (kind == "null") return reader.IsDBNull(value) ? null : throw InvalidProviderStopJournal();
        if (kind != "text") throw InvalidProviderStopJournal();
        return ReadProviderFetchText(reader, value, encoding);
    }

    private static bool StopGuid(string? value) => value is not null &&
        Guid.TryParseExact(value, "N", out var parsed) && parsed != Guid.Empty &&
        string.Equals(parsed.ToString("N"), value, StringComparison.Ordinal);

    private static bool StopTime(string? value, out DateTimeOffset parsed)
    {
        if (value is not null && DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out parsed) && parsed.Offset == TimeSpan.Zero &&
            string.Equals(FormatInstant(parsed), value, StringComparison.Ordinal)) return true;
        parsed = default;
        return false;
    }

    private static bool StopEnum<T>(string? value, out T parsed) where T : struct, Enum
    {
        parsed = default;
        return value is not null && Enum.TryParse(value, out parsed) && Enum.IsDefined(parsed) &&
            string.Equals(parsed.ToString(), value, StringComparison.Ordinal);
    }

    private static bool StopAcknowledgementShape(ProviderContentAbandonmentKind result,
        ProviderContentFetchObservationKind fetch, ProviderContentPublicationKind publication,
        ProviderContentPublicationHoldCode? hold, bool changed) => result switch
    {
        ProviderContentAbandonmentKind.Unknown => fetch == ProviderContentFetchObservationKind.Unknown &&
            publication == ProviderContentPublicationKind.Unknown && !changed,
        ProviderContentAbandonmentKind.TicketMismatch => fetch != ProviderContentFetchObservationKind.Unknown && !changed,
        ProviderContentAbandonmentKind.AlreadyCommitted => publication == ProviderContentPublicationKind.Committed && !changed,
        ProviderContentAbandonmentKind.AlreadyHeld => publication == ProviderContentPublicationKind.Held &&
            fetch != ProviderContentFetchObservationKind.Current,
        ProviderContentAbandonmentKind.PublicationCancelled => publication == ProviderContentPublicationKind.Held &&
            hold == ProviderContentPublicationHoldCode.Cancelled && fetch == ProviderContentFetchObservationKind.Cancelled,
        ProviderContentAbandonmentKind.FetchCancelled => publication == ProviderContentPublicationKind.Unknown &&
            fetch == ProviderContentFetchObservationKind.Cancelled && changed,
        ProviderContentAbandonmentKind.AlreadyInactive => publication == ProviderContentPublicationKind.Unknown &&
            (fetch is ProviderContentFetchObservationKind.Stale or ProviderContentFetchObservationKind.Cancelled) && !changed,
        _ => false
    };
}
