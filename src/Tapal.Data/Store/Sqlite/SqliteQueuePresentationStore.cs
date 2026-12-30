using Microsoft.Data.Sqlite;
using System.Globalization;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumQueueReferenceCharacters = 4096;
    private const int MaximumQueueDiagnosticCharacters = 2048;
    private const int MaximumQueueSummaryPageSize = 513;

    private static void AdmitOutboundWrite(QueuedMailOperation operation, CancellationToken cancellationToken)
    {
        if(operation.RulesOriginFormat!=0)throw new InvalidOperationException("Original future queue origins are not caller input.");
        if (operation.Kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft)) return;
        if (operation.Id is null || operation.Id.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(operation.Id) ||
            operation.AccountId is null || operation.AccountId.Length > MaximumQueueReferenceCharacters || string.IsNullOrWhiteSpace(operation.AccountId) ||
            operation.MessageId?.Length > MaximumQueueReferenceCharacters)
            throw new InvalidOperationException("Queued outbound identity exceeds the supported local limit.");
        var inspection = QueuedOutboundPayloadAdmission.Inspect(operation, cancellationToken);
        TrackedSendOperationPayloads.RequireOriginalBinding(operation, inspection);
    }

    // This projection never selects the serialized request. NULL references are
    // intentionally non-actionable rather than shortened into a different ID.
    private static readonly string QueueSummaryProjection = $"""
        CASE WHEN length(id) <= $maximumReferenceCharacters THEN id ELSE NULL END,
        CASE WHEN length(kind) <= 64 THEN kind ELSE NULL END,
        CASE WHEN length(account_id) <= $maximumReferenceCharacters THEN account_id ELSE NULL END,
        CASE WHEN message_id IS NULL OR length(message_id) <= $maximumReferenceCharacters THEN message_id ELSE NULL END,
        CASE WHEN length(created_at_utc) <= 64 THEN created_at_utc ELSE NULL END,
        CASE WHEN typeof(attempt_count) = 'integer'
                  AND attempt_count BETWEEN 0 AND 2147483647 THEN attempt_count ELSE NULL END,
        CASE WHEN last_attempt_at_utc IS NULL OR length(last_attempt_at_utc) <= 64 THEN last_attempt_at_utc ELSE NULL END,
        CASE WHEN last_error IS NULL THEN NULL ELSE substr(last_error, 1, $maximumDiagnosticCharacters) END,
        CASE WHEN last_error IS NOT NULL AND length(last_error) > $maximumDiagnosticCharacters THEN 1 ELSE 0 END,
        CASE WHEN available_at_utc IS NULL OR length(available_at_utc) <= 64 THEN available_at_utc ELSE NULL END,
        CASE WHEN lease_expires_at_utc IS NULL OR length(lease_expires_at_utc) <= 64 THEN lease_expires_at_utc ELSE NULL END,
        CASE WHEN status = 'review_required' THEN 1 ELSE 0 END,
        CASE WHEN status = 'conflict' THEN 1 ELSE 0 END,
        CASE WHEN status = 'paused' THEN 1 ELSE 0 END,
        CASE WHEN status = 'send_undo_hold' THEN 1 ELSE 0 END,
        CASE WHEN undo_presentation_generation IS NULL OR length(undo_presentation_generation) <= $maximumReferenceCharacters
             THEN undo_presentation_generation ELSE NULL END,
        CASE WHEN length(status) <= 64 THEN status ELSE 'unavailable' END,
        CASE WHEN kind NOT IN ('Send', 'SaveDraft') THEN 1
             WHEN length(payload) > $maximumPayloadBytes THEN 0
             WHEN length(CAST(payload AS BLOB)) > $maximumPayloadBytes THEN 0
             ELSE 1 END,
        CASE WHEN length(id) <= $maximumReferenceCharacters
                   AND length(account_id) <= $maximumReferenceCharacters
                   AND (message_id IS NULL OR length(message_id) <= $maximumReferenceCharacters)
                   AND (undo_presentation_generation IS NULL OR length(undo_presentation_generation) <= $maximumReferenceCharacters)
                   AND length(created_at_utc) <= 64
                   AND length(kind) <= 64 AND length(status) <= 64
                   AND (last_attempt_at_utc IS NULL OR length(last_attempt_at_utc) <= 64)
                   AND (available_at_utc IS NULL OR length(available_at_utc) <= 64)
                   AND (lease_expires_at_utc IS NULL OR length(lease_expires_at_utc) <= 64)
                   AND ({QueueCreationWitnessCurrentSql("operation_queue")})
                   AND operation_queue.account_id <> $reservedAccount COLLATE BINARY
                   AND (operation_queue.message_id IS NULL OR EXISTS (
                       SELECT 1 FROM messages AS queue_owner
                       WHERE queue_owner.id = operation_queue.message_id COLLATE BINARY
                         AND queue_owner.account_id = operation_queue.account_id COLLATE BINARY
                         AND queue_owner.account_id <> $reservedAccount COLLATE BINARY))
             THEN 1 ELSE 0 END,
        CASE WHEN typeof(review_generation) = 'integer' AND review_generation BETWEEN 0 AND 9223372036854775806
             THEN review_generation ELSE NULL END
        """;

    public async Task<IReadOnlyList<QueuedMailOperationSummary>> ListQueuedOperationSummariesAsync(
        int limit, CancellationToken cancellationToken)
    {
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
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, DateTimeOffset.UtcNow, cancellationToken);
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}
            FROM operation_queue
            WHERE status IN ('send_undo_hold', 'pending', 'paused', 'processing', 'review_required', 'conflict')
            ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC, rowid ASC
            LIMIT $limit;
            """);
                await using var profilePhysical3 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    AddParameter(command, "$limit", Math.Clamp(limit, 1, MaximumQueueSummaryPageSize));
                    return await ReadSummaryRowsAsync(command, cancellationToken);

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

    public async Task<QueuedOperationSummaryPage> ListQueuedOperationSummaryPageAsync(
        long afterRowId, int limit, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical4 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical4.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical5 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, DateTimeOffset.UtcNow, cancellationToken);
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}, rowid
            FROM operation_queue
            WHERE status IN ('send_undo_hold', 'pending', 'paused', 'processing', 'review_required', 'conflict')
              AND rowid > $afterRowId
            ORDER BY rowid ASC LIMIT $limitPlusOne;
            """);
                await using var profilePhysical6 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    var boundedLimit = Math.Clamp(limit, 1, 25);
                    AddParameter(command, "$afterRowId", afterRowId);
                    AddParameter(command, "$limitPlusOne", boundedLimit + 1);
                    var items = new List<QueuedMailOperationSummary>();
                    long lastRowId = afterRowId;
                    var hasMore = false;
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical7 = RetainProfileSqlResource(reader);
                    try
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            if (items.Count == boundedLimit) { hasMore = true; break; }
                            items.Add(ReadQueueSummary(reader));
                            lastRowId = reader.GetInt64(20);
                        }
                        return new QueuedOperationSummaryPage(items, hasMore ? lastRowId : null);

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
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<QueuedMailOperationSummary?> GetLatestUndoableSendSummaryAsync(
        DateTimeOffset now, CancellationToken cancellationToken)
    {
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
            SELECT {QueueSummaryProjection}
            FROM operation_queue
            WHERE status = 'pending' AND kind = 'Send'
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND message_id IS NULL AND undo_presentation_generation IS NULL
              AND original_available_at_utc = available_at_utc
              AND typeof(payload) = 'text'
              AND length(CAST(payload AS BLOB)) <= $maximumPayloadBytes
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND julianday(available_at_utc) > julianday($now)
            ORDER BY julianday(created_at_utc) DESC, rowid DESC LIMIT 1;
            """);
                await using var profilePhysical10 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    AddParameter(command, "$now", FormatInstant(now));
                    var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
                    await using var profilePhysical11 = RetainProfileSqlResource(reader);
                    try
                    {
                        return await reader.ReadAsync(cancellationToken) ? ReadQueueSummary(reader) : null;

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

    public async Task<IReadOnlyList<QueuedMailOperationSummary>> ListOutgoingOperationSummariesAsync(
        int limit, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical12 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical12.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical13 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, DateTimeOffset.UtcNow, cancellationToken);
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}
            FROM operation_queue
            WHERE status IN ('send_undo_hold', 'pending', 'processing', 'review_required', 'conflict')
              AND kind IN ('Send', 'SaveDraft')
            ORDER BY CASE WHEN status IN ('review_required', 'conflict') THEN 0 ELSE 1 END,
                     COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC, rowid ASC
            LIMIT $limit;
            """);
                await using var profilePhysical14 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    AddParameter(command, "$limit", Math.Clamp(limit, 1, MaximumQueueSummaryPageSize));
                    return await ReadSummaryRowsAsync(command, cancellationToken);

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

    public async Task<IReadOnlyList<QueuedMailOperationSummary>> ReadQueuedOperationSummariesAsync(
        IReadOnlyCollection<string> operationIds, CancellationToken cancellationToken)
    {
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical15 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical15.EnterLifecycleExecution();
        try
        {
            ArgumentNullException.ThrowIfNull(operationIds);
            if (operationIds.Count > 10_000)
                throw new InvalidOperationException("Too many queue identities were requested for one display observation.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var totalCharacters = 0L;
            var hasUnaddressableIdentity = false;
            foreach (var id in operationIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (id is null || id.Length == 0) continue;
                totalCharacters += id.Length;
                if (totalCharacters > 4L * 1024 * 1024)
                    throw new InvalidOperationException("Queue identities exceed the display observation limit.");
                if (id.Length > MaximumQueueReferenceCharacters)
                {
                    hasUnaddressableIdentity = true;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(id)) continue;
                ids.Add(id);
            }
            if (ids.Count == 0 && !hasUnaddressableIdentity) return [];
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical16 = RetainProfileSqlResource(connection);
            try
            {
                await QuarantineExpiredUncertainOperationsAsync(connection, accountId: null, DateTimeOffset.UtcNow, cancellationToken);
                var result = new List<QueuedMailOperationSummary>();
                foreach (var chunk in ids.Chunk(500))
                {
                    var names = chunk.Select((_, index) => $"$id{index}").ToArray();
            var command = CreateCommand(connection, $"""
                SELECT {QueueSummaryProjection}
                FROM operation_queue
                -- Exact batch correlation needs retained terminal states too.
                WHERE status IN ('send_undo_hold', 'pending', 'paused', 'processing', 'review_required', 'conflict', 'completed', 'cancelled')
                  AND id IN ({string.Join(", ", names)})
                ORDER BY COALESCE(available_at_utc, created_at_utc) ASC, created_at_utc ASC, rowid ASC;
                """);
                    await using var profilePhysical17 = RetainProfileSqlResource(command);
                    try
                    {
                        AddSummaryParameters(command);
                        for (var index = 0; index < chunk.Length; index++) AddParameter(command, names[index], chunk[index]);
                        result.AddRange(await ReadSummaryRowsAsync(command, cancellationToken));

                    }
                    catch (Exception profileBodyFailure)
                    {profilePhysical17.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
                }

                // A malformed request ID may already be retained by a private batch.
                // A single bounded sentinel keeps the batch unresolved without echoing
                // the unbounded ID or treating absence as provider completion.
                if (hasUnaddressableIdentity)
                    result.Add(new QueuedMailOperationSummary(string.Empty, MessageOperationKind.Send, string.Empty, null,
                        DateTimeOffset.MinValue, 0, null, "Operation identity exceeds the local display limit.",
                        null, null, true, false, false, false, null, "unavailable", false, false, false));
                return result;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical16.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical15.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<IReadOnlyList<QueuedMailOperationSummary>>
        ReadExactQueuedOperationSummaryNoQuarantineAsync(
            string operationId, CancellationToken cancellationToken)
    {
        // Refuse an unaddressable ID before a lease, connection or SQL read.
        // This API deliberately never runs the global expired-lease
        // quarantine used by the legacy backlog display methods.
        if (string.IsNullOrWhiteSpace(operationId) ||
            operationId.Length > MaximumQueueReferenceCharacters)
            throw new ArgumentException(
                "An exact bounded queue operation ID is required.",
                nameof(operationId));
        cancellationToken.ThrowIfCancellationRequested();
        var lifecycleLease = await AcquireOperationLeaseAsync(
            cancellationToken);
        await using var profilePhysical18 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical18.EnterLifecycleExecution();
        try
        {
            // A first-use initialization can migrate or repair the store. This
            // observation is deliberately read-only, so an uninitialized store
            // must be held instead of initialized here. Synchronize with an
            // already running initializer before inspecting its completion flag.
            await initializationGate.WaitAsync(cancellationToken);
            try
            {
                if (!initialized)
                    throw new InvalidOperationException(
                        "The local queue store has not completed initialization.");
            }
            finally { initializationGate.Release(); }
            var connection = await OpenConnectionAsync(
                cancellationToken);
            await using var profilePhysical19 = RetainProfileSqlResource(connection);
            try
            {
        var command = CreateCommand(connection, $"""
            SELECT {QueueSummaryProjection}
            FROM operation_queue
            WHERE id = $exactOperationId COLLATE BINARY
            LIMIT 2;
            """);
                await using var profilePhysical20 = RetainProfileSqlResource(command);
                try
                {
                    AddSummaryParameters(command);
                    AddParameter(command, "$exactOperationId", operationId);
                    return await ReadSummaryRowsAsync(command, cancellationToken);

                }
                catch (Exception profileBodyFailure)
                {profilePhysical20.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

            }
            catch (Exception profileBodyFailure)
            {profilePhysical19.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical18.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static void AddSummaryParameters(SqliteCommand command)
    {
        AddParameter(command, "$maximumReferenceCharacters", MaximumQueueReferenceCharacters);
        AddParameter(command, "$maximumDiagnosticCharacters", MaximumQueueDiagnosticCharacters);
        AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
        AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
    }

    private static async Task<IReadOnlyList<QueuedMailOperationSummary>> ReadSummaryRowsAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
        var operations = new List<QueuedMailOperationSummary>();
        var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
        await using var profilePhysical21 = RetainProfileSqlResource(reader);
        try
        {
            while (await reader.ReadAsync(cancellationToken)) operations.Add(ReadQueueSummary(reader));
            return operations;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical21.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static QueuedMailOperationSummary ReadQueueSummary(SqliteDataReader reader)
    {
        MessageOperationKind kind = default;
        var kindValid = !reader.IsDBNull(1) &&
                        Enum.TryParse(reader.GetString(1), out kind) &&
                        Enum.IsDefined(kind);
        var createdValid = TryReadSummaryInstant(reader, 4, out var createdAt);
        var attemptedValid = TryReadSummaryInstant(reader, 6, out var lastAttemptAt);
        var availableValid = TryReadSummaryInstant(reader, 9, out var availableAt);
        var leaseValid = TryReadSummaryInstant(reader, 10, out var leaseExpiresAt);
        var id = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
        var accountId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
        var attemptValid = !reader.IsDBNull(5);
        var attemptCount = attemptValid ? checked((int)reader.GetInt64(5)) : 0;
        var reviewGeneration = reader.IsDBNull(19) ? 0L : reader.GetInt64(19);
        var identityAvailable = reader.GetInt32(18) == 1 && kindValid && createdValid && attemptValid &&
                                attemptedValid && availableValid && leaseValid &&
                                (reader.GetInt32(11) != 1 || reviewGeneration > 0) &&
                                !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(accountId);
        return new QueuedMailOperationSummary(
            id,
            kindValid ? kind : MessageOperationKind.Send,
            accountId,
            reader.IsDBNull(3) ? null : reader.GetString(3),
            createdAt ?? DateTimeOffset.MinValue,
            attemptCount,
            lastAttemptAt,
            reader.IsDBNull(7) ? null : reader.GetString(7),
            availableAt,
            leaseExpiresAt,
            reader.GetInt32(11) == 1,
            reader.GetInt32(12) == 1,
            reader.GetInt32(13) == 1,
            reader.GetInt32(14) == 1,
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.GetString(16),
            reader.GetInt32(17) == 1,
            identityAvailable,
            reader.GetInt32(8) == 1)
        {
            ReviewGeneration = reviewGeneration
        };
    }

    private static bool TryReadSummaryInstant(SqliteDataReader reader, int column, out DateTimeOffset? value)
    {
        value = null;
        if (reader.IsDBNull(column)) return column != 4;
        if (!DateTimeOffset.TryParse(reader.GetString(column), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed)) return false;
        value = parsed;
        return true;
    }
}
