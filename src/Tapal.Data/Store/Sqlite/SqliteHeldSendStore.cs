using Microsoft.Data.Sqlite;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // A queue row can name a different account from its stored message owner.
    // Require the exact non-reserved queue account and one matching stored owner
    // in each actionable read or transition. A missing owner remains held.
    private const string LegacySampleQueueTransitionAllowedSql = """
        operation_queue.account_id COLLATE BINARY <> $reservedAccount
        AND (operation_queue.message_id IS NULL OR
             (SELECT COUNT(*) FROM messages AS actual
              WHERE actual.id COLLATE BINARY = operation_queue.message_id
                AND actual.account_id COLLATE BINARY = operation_queue.account_id) = 1)
        """;

    private static void AddLegacySampleQueueTransitionParameter(SqliteCommand command) =>
        AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);

    private static async Task RequireAdmittedQueueInsertOwnerAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId,
        string? messageId, CancellationToken cancellationToken)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(accountId))
            throw new InvalidOperationException("Legacy sample mail needs recovery review before queue insertion.");
        if (messageId is null) return;
        var ownerCount = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM messages
            WHERE id COLLATE BINARY = $messageId
              AND account_id COLLATE BINARY = $accountId;
            """, cancellationToken, transaction,
            ("$messageId", messageId), ("$accountId", accountId));
        if (ownerCount != 1)
            throw new InvalidOperationException("The queued message owner is missing or differs from its queue account.");
    }

    // Keep the token after release/cancellation: generic enqueue must never revive
    // this ID, and recovery must distinguish an already prepared snapshot.
    private static string HeldSendProjection => """
        id, kind, account_id, message_id, created_at_utc,
        CASE WHEN length(payload) > $maximumPayloadBytes THEN NULL
             WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN NULL
             ELSE payload END AS payload,
        attempt_count, last_attempt_at_utc, last_error, available_at_utc,
        lease_expires_at_utc,
        CASE WHEN status = 'review_required' THEN 1 ELSE 0 END AS requires_review,
        CASE WHEN status = 'conflict' THEN 1 ELSE 0 END AS has_conflict,
        CASE WHEN status = 'paused' THEN 1 ELSE 0 END AS is_paused,
        CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END AS is_awaiting_undo_window,
        undo_presentation_generation, status,
        """ + QueueCreationIdentityProjectionSql;

    public Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration, CancellationToken cancellationToken) =>
        Task.FromException<QueuedMailOperation>(new InvalidOperationException(
            "A new held Send requires a retained selected-account admission."));

    public async Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration,
        IQueueCreationIdentityAdmission admission, CancellationToken cancellationToken) =>
        await PrepareImmediateSendAsync(operation, presentationGeneration, admission,
            static () => true, cancellationToken);

    public async Task<QueuedMailOperation> PrepareImmediateSendAsync(
        QueuedMailOperation operation, string presentationGeneration,
        IQueueCreationIdentityAdmission admission, Func<bool> originalIntent,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(admission);
        ArgumentNullException.ThrowIfNull(originalIntent);
        var issuer = Volatile.Read(ref boundQueueCreationIdentityIssuer) ??
            throw new InvalidOperationException("This mail store has no bound queue identity issuer.");
        using var retained = issuer.RetainOperation(admission, operation.AccountId);
        if (admission.Identity != operation.CreationIdentity)
            throw new InvalidOperationException("The live Undo-send admission differs from the original operation.");
        if (presentationGeneration is null || presentationGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(presentationGeneration))
            throw new ArgumentException("A bounded Undo presentation generation is required.", nameof(presentationGeneration));
        if (operation.UndoWindowSeconds is not (5 or 10 or 20 or 30))
            throw new ArgumentException("A captured Undo Send window is required.", nameof(operation));
        if (operation.Kind != MessageOperationKind.Send || operation.AttemptCount != 0 ||
            operation.LastAttemptAt is not null || operation.ReplayLeaseExpiresAt is not null ||
            operation.AvailableAt is not null || operation.RequiresReview || operation.HasConflict || operation.IsPaused)
            throw new ArgumentException("Only a new, unscheduled, unattempted send can be prepared.", nameof(operation));

        // This direct queue route bypasses generic enqueue admission. Hold the
        // exact reserved account before payload inspection or store effects.
        if (LegacySampleMailboxIdentity.IsReservedAccountId(operation.AccountId))
            throw new InvalidOperationException("Legacy sample mail needs recovery review before send preparation.");
        // Keep the original recovery marker and avoid temporary DB/WAL growth
        // when a direct caller supplies an unadmitted outbound request.
        var outbound = InspectOutboundWriteOnce(operation, cancellationToken);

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
                    await RequireAdmittedQueueInsertOwnerAsync(connection, transaction,
                        operation.AccountId, operation.MessageId, cancellationToken);
                    var historical = await ReadPreparedSendCoreAsync(connection, transaction, operation.Id, cancellationToken);
                    if (historical is not null)
                    {
                        RequireExactPreparedSend(historical, operation);
                        await transaction.CommitAsync(cancellationToken);
                        // Exact retries observe the retained state, even if current provider
                        // policy now holds new Bcc admissions. No second window is created.
                        return historical;
                    }
                    var creationIdentity = await RequireQueueCreationIdentityForInsertAsync(
                        connection, transaction, operation, cancellationToken);
                    if (outbound.HasBcc)
                        await RequireCurrentBccProviderAsync(connection, transaction, operation.AccountId, cancellationToken);
                    {
            var insert = CreateCommand(connection, $"""
            INSERT INTO operation_queue (
                id, kind, account_id, message_id, created_at_utc, payload, attempt_count,
                last_attempt_at_utc, last_error, available_at_utc, lease_owner,
                lease_expires_at_utc, status, undo_presentation_generation,
                {QueueCreationIdentityColumnsSql}, undo_window_seconds)
            VALUES ($id, 'Send', $accountId, $messageId, $createdAt, $payload, 0,
                NULL, NULL, NULL, NULL, NULL, 'send_undo_hold', $generation,
                {QueueCreationIdentityValuesSql}, $undoWindowSeconds)
            ON CONFLICT(id) DO NOTHING;
            """, transaction);
                        await using var profilePhysical4 = RetainProfileSqlResource(insert);
                        try
                        {
                            AddParameter(insert, "$id", operation.Id);
                            AddParameter(insert, "$accountId", operation.AccountId);
                            AddParameter(insert, "$messageId", operation.MessageId);
                            AddParameter(insert, "$createdAt", FormatInstant(operation.CreatedAt));
                            AddParameter(insert, "$payload", operation.SerializedPayload);
                            AddParameter(insert, "$generation", presentationGeneration);
                            AddParameter(insert, "$undoWindowSeconds", operation.UndoWindowSeconds);
                            AddQueueCreationIdentityParameters(insert, creationIdentity);
                            if (!originalIntent())
                                throw new InvalidOperationException("The original composer intent changed before the first held Send insert.");
                            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                                throw new InvalidOperationException("The send operation ID is already bound to a different operation or payload.");
                        }
                        catch (Exception profileBodyFailure)
                        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                    }
                    var stored = await ReadPreparedSendCoreAsync(connection, transaction, operation.Id, cancellationToken);
                    if (stored is null)
                        throw new InvalidOperationException("The prepared send could not be verified by its original ID.");
                    RequireExactPreparedSend(stored, operation);
                    await transaction.CommitAsync(cancellationToken);
                    return stored;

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

    private static void RequireExactPreparedSend(QueuedMailOperation stored, QueuedMailOperation operation)
    {
        if (stored.Kind != operation.Kind ||
            !string.Equals(stored.AccountId, operation.AccountId, StringComparison.Ordinal) ||
            !string.Equals(stored.MessageId, operation.MessageId, StringComparison.Ordinal) ||
            stored.CreatedAt != operation.CreatedAt ||
            !string.Equals(stored.SerializedPayload, operation.SerializedPayload, StringComparison.Ordinal) ||
            stored.CreationIdentity != operation.CreationIdentity ||
            stored.UndoWindowSeconds != operation.UndoWindowSeconds)
            throw new InvalidOperationException("The send operation ID is already bound to a different operation or payload.");
    }

    public async Task<bool> RenewHeldSendPresentationAsync(
        string operationId, string expectedGeneration, string newGeneration, CancellationToken cancellationToken)
    {
        if (operationId is null || operationId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("A bounded held-send operation ID is required.", nameof(operationId));
        if (expectedGeneration is null || expectedGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(expectedGeneration))
            throw new ArgumentException("A bounded Undo presentation generation is required.", nameof(expectedGeneration));
        if (newGeneration is null || newGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(newGeneration))
            throw new ArgumentException("A bounded Undo presentation generation is required.", nameof(newGeneration));
        if (string.Equals(expectedGeneration, newGeneration, StringComparison.Ordinal))
            throw new ArgumentException("A resumed presentation requires a new generation.", nameof(newGeneration));
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical5 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical5.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical6 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue SET undo_presentation_generation = $newGeneration
            WHERE id = $id AND kind = 'Send' AND status = 'send_undo_hold'
              AND undo_presentation_generation = $expectedGeneration
              AND {LegacySampleQueueTransitionAllowedSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND CASE WHEN length(payload) > $maximumPayloadBytes THEN 0
                       WHEN length(CAST(payload AS BLOB)) <= $maximumPayloadBytes THEN 1
                       ELSE 0 END = 1;
            """);
                await using var profilePhysical7 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$expectedGeneration", expectedGeneration);
                    AddParameter(command, "$newGeneration", newGeneration);
                    AddLegacySampleQueueTransitionParameter(command);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> ReleaseHeldSendAsync(
        string operationId, string presentationGeneration, DateTimeOffset releasedAt, CancellationToken cancellationToken)
    {
        if (operationId is null || operationId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("A bounded held-send operation ID is required.", nameof(operationId));
        if (presentationGeneration is null || presentationGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(presentationGeneration))
            throw new ArgumentException("A bounded Undo presentation generation is required.", nameof(presentationGeneration));
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical8 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical8.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical9 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue SET status = 'pending', available_at_utc = $releasedAt
            WHERE id = $id AND kind = 'Send' AND status = 'send_undo_hold'
              AND undo_presentation_generation = $generation
              AND {LegacySampleQueueTransitionAllowedSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND CASE WHEN length(payload) > $maximumPayloadBytes THEN 0
                       WHEN length(CAST(payload AS BLOB)) <= $maximumPayloadBytes THEN 1
                       ELSE 0 END = 1;
            """);
                await using var profilePhysical10 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$generation", presentationGeneration);
                    AddParameter(command, "$releasedAt", FormatInstant(releasedAt));
                    AddLegacySampleQueueTransitionParameter(command);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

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

    public async Task<IReadOnlyList<QueuedMailOperation>> ListHeldSendOperationsAsync(
        int limit, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical11 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical11.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical12 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            SELECT {HeldSendProjection} FROM operation_queue
            WHERE kind = 'Send' AND status = 'send_undo_hold'
              AND {LegacySampleQueueTransitionAllowedSql}
            ORDER BY created_at_utc ASC, id ASC LIMIT $limit;
            """);
                await using var profilePhysical13 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$limit", Math.Clamp(limit, 1, 10));
                    AddLegacySampleQueueTransitionParameter(command);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    var result = new List<QueuedMailOperation>();
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical14 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadQueuedOperation(reader));
                        return result;

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical14.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical13.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical12.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical11.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<HeldSendSummaryPage> ListHeldSendSummariesAsync(
        long afterRowId, int limit, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical15 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical15.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical16 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}, rowid
            FROM operation_queue
            WHERE kind = 'Send' AND status = 'send_undo_hold' AND rowid > $afterRowId
            ORDER BY rowid ASC LIMIT $limitPlusOne;
            """);
                await using var profilePhysical17 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    var boundedLimit = Math.Clamp(limit, 1, 10);
                    AddParameter(command, "$afterRowId", afterRowId);
                    AddParameter(command, "$limitPlusOne", boundedLimit + 1);
                    var items = new List<QueuedMailOperationSummary>();
                    long lastRowId = afterRowId;
                    var hasMore = false;
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical18 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            if (items.Count == boundedLimit)
                            {
                                hasMore = true;
                                break;
                            }
                            items.Add(ReadQueueSummary(reader));
                            lastRowId = reader.GetInt64(20);
                        }
                        return new HeldSendSummaryPage(items, hasMore ? lastRowId : null);

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> CancelHeldSendByIdentityAsync(
        string operationId, string accountId, string presentationGeneration,
        DateTimeOffset cancelledAt, CancellationToken cancellationToken)
    {
        if (operationId is null || operationId.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(operationId) ||
            accountId is null || accountId.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(accountId) ||
            presentationGeneration is null || presentationGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(presentationGeneration))
            throw new ArgumentException("A bounded exact held-send identity is required.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical19 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical19.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical20 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue
            SET status = 'cancelled', last_attempt_at_utc = $cancelledAt,
                last_error = NULL, available_at_utc = NULL
            WHERE id = $id AND account_id = $accountId AND kind = 'Send'
              AND status = 'send_undo_hold'
              AND {LegacySampleQueueTransitionAllowedSql}
              AND undo_presentation_generation = $generation
              AND {LegacySampleQueueTransitionAllowedSql}
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL;
            """);
                await using var profilePhysical21 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", operationId);
                    AddParameter(command, "$accountId", accountId);
                    AddParameter(command, "$generation", presentationGeneration);
                    AddParameter(command, "$cancelledAt", FormatInstant(cancelledAt));
                    AddLegacySampleQueueTransitionParameter(command);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical21.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical20.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical19.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> CancelReleasedPreparedSendAsync(
        QueuedMailOperation original, string presentationGeneration,
        DateTimeOffset cancelledAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (presentationGeneration is null || presentationGeneration.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(presentationGeneration))
            throw new ArgumentException("A bounded Undo presentation generation is required.", nameof(presentationGeneration));
        if (original.Kind != MessageOperationKind.Send)
            throw new ArgumentException("Only an original prepared send can be cancelled here.", nameof(original));
        if (original.Id is null || original.Id.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(original.Id) ||
            original.AccountId is null || original.AccountId.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(original.AccountId) ||
            original.MessageId?.Length > MaximumQueueReferenceCharacters ||
            original.SerializedPayload is null || original.SerializedPayload.Length > MaximumQueuedOutboundPayloadBytes ||
            Encoding.UTF8.GetByteCount(original.SerializedPayload) > MaximumQueuedOutboundPayloadBytes)
            throw new InvalidOperationException("The original send exceeds the exact cancellation parameter limit.");
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical22 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical22.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical23 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue
            SET status = 'cancelled', last_attempt_at_utc = $cancelledAt,
                last_error = NULL, available_at_utc = NULL
            WHERE id = $id AND kind = 'Send' AND status = 'pending'
              AND {LegacySampleQueueTransitionAllowedSql}
              AND account_id = $accountId
              AND ((message_id IS NULL AND $messageId IS NULL) OR message_id = $messageId)
              AND created_at_utc = $createdAt
              AND payload = $payload COLLATE BINARY
              AND undo_presentation_generation = $generation
              AND {LegacySampleQueueTransitionAllowedSql}
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND CASE WHEN length(payload) > $maximumPayloadBytes THEN 0
                       WHEN length(CAST(payload AS BLOB)) <= $maximumPayloadBytes THEN 1
                       ELSE 0 END = 1;
            """);
                await using var profilePhysical24 = RetainProfileSqlResource(command);
                try
                {
                    AddParameter(command, "$id", original.Id);
                    AddParameter(command, "$accountId", original.AccountId);
                    AddParameter(command, "$messageId", original.MessageId);
                    AddParameter(command, "$createdAt", FormatInstant(original.CreatedAt));
                    AddParameter(command, "$payload", original.SerializedPayload);
                    AddParameter(command, "$generation", presentationGeneration);
                    AddParameter(command, "$cancelledAt", FormatInstant(cancelledAt));
                    AddLegacySampleQueueTransitionParameter(command);
                    AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical24.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical23.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical22.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> IsQueuedOperationIdOccupiedAsync(string operationId, CancellationToken cancellationToken)
    {
        if (operationId is null || operationId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("A bounded queue operation ID is required.", nameof(operationId));
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical25 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical25.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical26 = RetainProfileSqlResource(connection);
            try
            {
                // All kinds, statuses and generations reserve the exact ID. Do not read
                // payload, trust a presentation token, or infer who owns this row.
        return await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM operation_queue WHERE id COLLATE BINARY = $id COLLATE BINARY);
            """, cancellationToken, null, ("$id", operationId)) != 0;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical26.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical25.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<QueuedMailOperation?> GetPreparedSendAsync(string operationId, CancellationToken cancellationToken)
    {
        if (operationId is null || operationId.Length > MaximumQueueReferenceCharacters ||
            string.IsNullOrWhiteSpace(operationId))
            throw new ArgumentException("A bounded held-send operation ID is required.", nameof(operationId));
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical27 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical27.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical28 = RetainProfileSqlResource(connection);
            try
            {
                return await ReadPreparedSendCoreAsync(connection, null, operationId, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical28.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical27.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<QueuedMailOperation?> ReadPreparedSendCoreAsync(
        SqliteConnection connection, SqliteTransaction? transaction, string operationId, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, $"""
            SELECT {HeldSendProjection} FROM operation_queue
            WHERE id = $id AND undo_presentation_generation IS NOT NULL
              AND {LegacySampleQueueTransitionAllowedSql};
            """, transaction);
        await using var profilePhysical29 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$id", operationId);
            AddLegacySampleQueueTransitionParameter(command);
            AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical30 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var operation = ReadQueuedOperation(reader);
                // A malformed partial witness can be listed for review, but it cannot
                // impersonate an exact historical all-NULL prepared send.
                if (reader.GetInt32(25) != 0 && operation.CreationIdentity is null)
                    throw new InvalidOperationException("The prepared send has an incomplete creation identity.");
                return operation;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical30.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical29.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
