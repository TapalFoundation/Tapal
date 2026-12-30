using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    public Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, CancellationToken cancellationToken) =>
        Task.FromException<ScheduledSendAdmissionState>(new InvalidOperationException(
            "A new scheduled Send requires a retained selected-account admission."));

    public async Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken) =>
        await EnqueueOriginalScheduledSendIfFutureAsync(original, admission, null, cancellationToken);

    public async Task<ScheduledSendAdmissionState> EnqueueOriginalScheduledSendIfFutureAsync(
        QueuedMailOperation original, IQueueCreationIdentityAdmission admission,
        Func<bool>? originalIntent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(admission);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, original.AccountId);
        if (admission.Identity != original.CreationIdentity)
            throw new InvalidOperationException("The live scheduled-send admission differs from the original operation.");
        if (!ScheduledSendIdentity.IsCanonicalId(original.Id))
            throw new ArgumentException("A canonical scheduled Send identity is required.", nameof(original));
        if (original.Kind != MessageOperationKind.Send || original.MessageId is not null ||
            original.AvailableAt is not { } due || due <= original.CreatedAt ||
            original.AttemptCount != 0 || original.LastAttemptAt is not null ||
            original.LastError is not null || original.ReplayLeaseExpiresAt is not null ||
            original.RequiresReview || original.HasConflict || original.IsPaused ||
            original.IsAwaitingUndoWindow || original.UndoPresentationGeneration is not null ||
            original.QueueStatus != "pending")
            throw new ArgumentException("A fresh original scheduled Send is required.", nameof(original));
        // Scheduled sends write the queue directly, bypassing generic enqueue.
        if (LegacySampleMailboxIdentity.IsReservedAccountId(original.AccountId))
            throw new InvalidOperationException("Legacy sample mail needs recovery review before scheduling.");
        var outbound = InspectOutboundWriteOnce(original, cancellationToken);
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
                await using var profilePhysical3 = RetainProfileSqlResource(transaction);
                try
                {
                    var creationIdentity = await RequireQueueCreationIdentityForInsertAsync(
                        connection, transaction, original, cancellationToken);
                    if (outbound.HasBcc)
                        await RequireCurrentBccProviderAsync(connection, transaction, original.AccountId, cancellationToken);
                    var formattedDue = FormatInstant(due);
                    // A definitively missed preflight never invokes INSERT. This is an
                    // observation of this invocation only, not proof about prior sends.
                    {
            var deadline = CreateCommand(connection, """
            SELECT CASE WHEN julianday($availableAt) > julianday('now', '+1 second')
                        THEN 1 ELSE 0 END;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(deadline);
                        try
                        {
                            AddParameter(deadline, "$availableAt", formattedDue);
                            var safelyFuture = await deadline.ExecuteScalarAsync(cancellationToken);
                            if (safelyFuture is not long future || future != 1)
                                return ScheduledSendAdmissionState.DeadlineNotSafelyFuture;
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    // Migration 0075 aborts duplicate IDs so earlier BEFORE INSERT trigger
                    // effects roll back with the statement. Preserve this API's NotInserted
                    // result by observing the exact ID under the same immediate write lock.
                    if (await ScalarAsync<long>(connection,
                            "SELECT EXISTS(SELECT 1 FROM operation_queue WHERE id = $id COLLATE BINARY);",
                            cancellationToken, transaction, ("$id", original.Id)) != 0)
                        return ScheduledSendAdmissionState.NotInserted;
                    // The second clock predicate is inside the insert itself, after any
                    // connection/lock wait. A late result is never converted into a retry.
        var insert = CreateCommand(connection, $"""
            INSERT INTO operation_queue (
                id, kind, account_id, message_id, created_at_utc, payload,
                attempt_count, last_attempt_at_utc, last_error, available_at_utc,
                original_available_at_utc, status, {QueueCreationIdentityColumnsSql})
            SELECT $id, 'Send', $accountId, NULL, $createdAt, $payload,
                   0, NULL, NULL, $availableAt, $availableAt, 'pending',
                   {QueueCreationIdentityValuesSql}
            WHERE julianday($availableAt) > julianday('now', '+1 second')
              AND $accountId COLLATE BINARY <> $reservedAccount
            ON CONFLICT(id) DO NOTHING;
            """, transaction);
                    await using var profilePhysical5 = RetainProfileSqlResource(insert);
                    try
                    {
                        AddParameter(insert, "$id", original.Id);
                        AddParameter(insert, "$accountId", original.AccountId);
                        AddLegacySampleQueueTransitionParameter(insert);
                        AddParameter(insert, "$createdAt", FormatInstant(original.CreatedAt));
                        AddParameter(insert, "$payload", original.SerializedPayload);
                        AddParameter(insert, "$availableAt", formattedDue);
                        AddQueueCreationIdentityParameters(insert, creationIdentity);
                        if (originalIntent?.Invoke() == false)
                            throw new InvalidOperationException("The original composer intent changed before the first scheduled Send insert.");
                        var inserted = await insert.ExecuteNonQueryAsync(cancellationToken);
                        if (inserted != 1) return ScheduledSendAdmissionState.NotInserted;
                        await transaction.CommitAsync(cancellationToken);
                        return ScheduledSendAdmissionState.Inserted;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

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

    public async Task<ExactQueuedOperationObservation> ObserveExactQueuedOperationAsync(
        QueuedMailOperation original, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (original.Kind != MessageOperationKind.Send || original.AvailableAt is null)
            throw new ArgumentException("An original scheduled Send is required.", nameof(original));
        AdmitOutboundWrite(original, cancellationToken);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical6 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical6.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical7 = RetainProfileSqlResource(connection);
            try
            {
                // Every comparison and status is projected by the same SELECT. The
                // bounded payload is compared in SQLite as bytes and is never returned.
        var command = CreateCommand(connection, $"""
            SELECT
                CASE WHEN typeof(kind) = 'text' AND length(kind) BETWEEN 1 AND 64
                       AND typeof(account_id) = 'text' AND length(account_id) BETWEEN 1 AND $maximumReferenceCharacters
                       AND {LegacySampleQueueTransitionAllowedSql}
                       AND (message_id IS NULL OR (typeof(message_id) = 'text' AND length(message_id) <= $maximumReferenceCharacters))
                       AND typeof(created_at_utc) = 'text' AND length(created_at_utc) BETWEEN 1 AND 64
                       AND typeof(original_available_at_utc) = 'text'
                       AND length(original_available_at_utc) BETWEEN 1 AND 64
                       AND typeof(payload) = 'text' AND length(CAST(payload AS BLOB)) <= $maximumPayloadBytes
                       AND typeof(status) = 'text'
                       AND status IN ('send_undo_hold', 'pending', 'paused', 'processing',
                                      'review_required', 'conflict', 'completed', 'cancelled')
                       AND typeof(attempt_count) = 'integer' AND attempt_count BETWEEN 0 AND 2147483647
                       AND (last_attempt_at_utc IS NULL OR
                            (typeof(last_attempt_at_utc) = 'text' AND length(last_attempt_at_utc) BETWEEN 1 AND 64))
                       AND (lease_owner IS NULL OR
                            (typeof(lease_owner) = 'text' AND length(lease_owner) <= $maximumReferenceCharacters))
                       AND (lease_expires_at_utc IS NULL OR
                            (typeof(lease_expires_at_utc) = 'text' AND length(lease_expires_at_utc) BETWEEN 1 AND 64))
                     THEN 1 ELSE 0 END AS row_available,
                CASE WHEN kind = 'Send' AND account_id = $accountId
                       AND ((message_id IS NULL AND $messageId IS NULL) OR message_id = $messageId)
                       AND created_at_utc = $createdAt
                       AND original_available_at_utc = $availableAt
                       AND ({QueueCreationIdentityExactMatchSql})
                       AND CASE WHEN typeof(payload) != 'text' THEN 0
                                WHEN length(payload) > $maximumPayloadBytes THEN 0
                                WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN 0
                                WHEN CAST(payload AS BLOB) = CAST($payload AS BLOB) THEN 1
                                ELSE 0 END = 1
                     THEN 1 ELSE 0 END AS original_matches,
                CASE WHEN typeof(status) = 'text' AND length(status) <= 64 THEN status ELSE NULL END,
                CASE WHEN typeof(attempt_count) = 'integer' AND attempt_count BETWEEN 0 AND 2147483647
                     THEN attempt_count ELSE NULL END,
                CASE WHEN last_attempt_at_utc IS NULL OR length(last_attempt_at_utc) <= 64
                     THEN last_attempt_at_utc ELSE NULL END,
                CASE WHEN lease_owner IS NOT NULL OR lease_expires_at_utc IS NOT NULL THEN 1 ELSE 0 END
            FROM operation_queue
            WHERE id = $id
            LIMIT 1;
            """);
                await using var profilePhysical8 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", original.Id);
                    AddParameter(command, "$accountId", original.AccountId);
                    AddParameter(command, "$messageId", original.MessageId);
                    AddParameter(command, "$createdAt", FormatInstant(original.CreatedAt));
                    AddParameter(command, "$availableAt", FormatInstant(original.AvailableAt.Value));
                    AddParameter(command, "$payload", original.SerializedPayload);
                    AddQueueCreationIdentityParameters(command, original.CreationIdentity);
                    AddParameter(command, "$maximumReferenceCharacters", MaximumQueueReferenceCharacters);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    AddLegacySampleQueueTransitionParameter(command);
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical9 = RetainProfileSqlResource(reader);
                    try
                    {
                        if (!await reader.ReadAsync(cancellationToken))
                            return new ExactQueuedOperationObservation(ExactQueuedOperationState.Missing);
                        if (reader.GetInt32(0) != 1)
                            return new ExactQueuedOperationObservation(ExactQueuedOperationState.Unavailable);
                        if (reader.GetInt32(1) != 1)
                            return new ExactQueuedOperationObservation(ExactQueuedOperationState.Mismatch);
                        if (reader.IsDBNull(2) || reader.IsDBNull(3))
                            return new ExactQueuedOperationObservation(ExactQueuedOperationState.Unavailable);
                        DateTimeOffset? lastAttemptAt = null;
                        if (!reader.IsDBNull(4))
                        {
                            if (!DateTimeOffset.TryParse(reader.GetString(4), CultureInfo.InvariantCulture,
                                    DateTimeStyles.RoundtripKind, out var parsed))
                                return new ExactQueuedOperationObservation(ExactQueuedOperationState.Unavailable);
                            lastAttemptAt = parsed;
                        }
                        return new ExactQueuedOperationObservation(
                            ExactQueuedOperationState.Exact, reader.GetString(2), reader.GetInt32(3),
                            lastAttemptAt, reader.GetInt32(5) == 1);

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
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> CancelOriginalScheduledSendAsync(
        QueuedMailOperation original, DateTimeOffset cancelledAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        // Retained legacy markers remain readable for recovery review, but
        // cannot authorize an automatic cancellation effect.
        if (!ScheduledSendIdentity.IsCanonicalId(original.Id)) return false;
        if (original.Kind != MessageOperationKind.Send || original.AvailableAt is null ||
            original.AttemptCount != 0 || original.LastAttemptAt is not null ||
            original.ReplayLeaseExpiresAt is not null || original.RequiresReview ||
            original.HasConflict || original.IsPaused || original.IsAwaitingUndoWindow ||
            original.UndoPresentationGeneration is not null || original.QueueStatus != "pending")
            throw new ArgumentException("A fresh original scheduled Send is required.", nameof(original));
        AdmitOutboundWrite(original, cancellationToken);
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical10 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical10.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical11 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue
            SET status = 'cancelled', last_attempt_at_utc = $cancelledAt,
                last_error = NULL, available_at_utc = NULL,
                lease_owner = NULL, lease_expires_at_utc = NULL
            WHERE id = $id AND kind = 'Send' AND account_id = $accountId
              AND {LegacySampleQueueTransitionAllowedSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND ((message_id IS NULL AND $messageId IS NULL) OR message_id = $messageId)
              AND created_at_utc = $createdAt
              AND original_available_at_utc = $availableAt
              AND available_at_utc = $availableAt
              AND ({QueueCreationIdentityExactMatchSql})
              AND CASE WHEN typeof(payload) != 'text' THEN 0
                       WHEN length(payload) > $maximumPayloadBytes THEN 0
                       WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN 0
                       WHEN CAST(payload AS BLOB) = CAST($payload AS BLOB) THEN 1
                       ELSE 0 END = 1
              AND status = 'pending' AND attempt_count = 0
              AND last_attempt_at_utc IS NULL AND undo_presentation_generation IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND available_at_utc > $cancelledAt;
            """);
                await using var profilePhysical12 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", original.Id);
                    AddParameter(command, "$accountId", original.AccountId);
                    AddParameter(command, "$messageId", original.MessageId);
                    AddParameter(command, "$createdAt", FormatInstant(original.CreatedAt));
                    AddParameter(command, "$availableAt", FormatInstant(original.AvailableAt.Value));
                    AddParameter(command, "$payload", original.SerializedPayload);
                    AddQueueCreationIdentityParameters(command, original.CreationIdentity);
                    AddParameter(command, "$cancelledAt", FormatInstant(cancelledAt));
                    AddLegacySampleQueueTransitionParameter(command);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical10.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    // Generic metadata cannot prove the original due, payload or retained
    // row instance. Callers must use CancelScheduledSendSnapshotAsync instead.
    public Task<bool> CancelExactScheduledSendAsync(
        QueuedMailOperationSummary original, DateTimeOffset cancelledAt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(false);
    }

}
