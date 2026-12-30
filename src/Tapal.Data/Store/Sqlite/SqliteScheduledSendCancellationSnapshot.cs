using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Build after static initialization of the current creation-witness SQL.
    private static string ScheduledSendCancellationSnapshotSql => $"""
        SELECT operation_queue.id, operation_queue.account_id,
               operation_queue.created_at_utc, operation_queue.original_available_at_utc,
               operation_queue.available_at_utc,
               operation_queue.creation_incarnation_id,
               operation_queue.creation_provider_kind,
               operation_queue.creation_primary_address,
               operation_queue.creation_principal_issuer,
               operation_queue.creation_principal_subject,
               operation_queue.creation_principal_tenant_id,
               operation_queue.creation_imap_writer_generation,
               operation_queue.creation_imap_authority_digest,
               instance.instance_token, CAST(operation_queue.payload AS BLOB)
        FROM operation_queue
        JOIN queue_scheduled_row_instances AS instance
          ON instance.id = operation_queue.id COLLATE BINARY
        WHERE ($targetId IS NULL OR operation_queue.id = $targetId COLLATE BINARY)
          AND operation_queue.kind = 'Send' COLLATE BINARY
          AND operation_queue.message_id IS NULL
          AND operation_queue.status = 'pending' COLLATE BINARY
          AND {OrdinaryQueueOwnerSql}
          AND ({OrdinaryQueueCreationWitnessSql})
          AND typeof(operation_queue.id) = 'text'
          AND length(operation_queue.id) = 37
          AND length(CAST(operation_queue.id AS BLOB)) = 37
          AND substr(operation_queue.id,1,5) COLLATE BINARY = 'send-'
          AND substr(operation_queue.id,6,32) NOT GLOB '*[^0-9a-f]*'
          AND substr(operation_queue.id,6,32) COLLATE BINARY <> '00000000000000000000000000000000'
          AND typeof(operation_queue.account_id) = 'text'
          AND length(operation_queue.account_id) BETWEEN 1 AND $maximumReferenceCharacters
          AND typeof(operation_queue.created_at_utc) = 'text'
          AND length(operation_queue.created_at_utc) BETWEEN 1 AND 64
          AND typeof(operation_queue.original_available_at_utc) = 'text'
          AND length(operation_queue.original_available_at_utc) BETWEEN 1 AND 64
          AND typeof(operation_queue.available_at_utc) = 'text'
          AND length(operation_queue.available_at_utc) BETWEEN 1 AND 64
          AND operation_queue.original_available_at_utc = operation_queue.available_at_utc COLLATE BINARY
          AND typeof(operation_queue.payload) = 'text'
          AND length(CAST(operation_queue.payload AS BLOB)) <= $maximumPayloadBytes
          AND typeof(instance.instance_token) = 'blob'
          AND length(instance.instance_token) = 32
          AND typeof(operation_queue.attempt_count) = 'integer'
          AND operation_queue.attempt_count = 0
          AND operation_queue.last_attempt_at_utc IS NULL
          AND operation_queue.last_error IS NULL
          AND operation_queue.lease_owner IS NULL
          AND operation_queue.lease_expires_at_utc IS NULL
          AND operation_queue.undo_presentation_generation IS NULL
          AND julianday(operation_queue.available_at_utc) > julianday($now)
          AND julianday(operation_queue.available_at_utc) > julianday('now')
        ORDER BY julianday(operation_queue.created_at_utc) DESC, operation_queue.rowid DESC
        LIMIT 1;
        """;

    public async Task<ScheduledSendCancellationSnapshot?>
        GetLatestScheduledSendCancellationSnapshotAsync(
            DateTimeOffset now, CancellationToken cancellationToken)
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
                return await ReadScheduledSendCancellationSnapshotAsync(
                    connection, null, null, now, cancellationToken);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    public async Task<bool> CancelScheduledSendSnapshotAsync(
        ScheduledSendCancellationSnapshot original, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (!ValidScheduledSendCancellationSnapshot(original)) return false;
        var lifecycleLease = await AcquireOperationLeaseAsync(cancellationToken);
        await using var profilePhysical3 = RetainProfileSqlResource(lifecycleLease);
        using var lifecycleLeaseExecution = profilePhysical3.EnterLifecycleExecution();
        try
        {
            await InitializeCoreAsync(cancellationToken);
            var connection = await OpenConnectionAsync(cancellationToken);
            await using var profilePhysical4 = RetainProfileSqlResource(connection);
            try
            {
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: false));
                await using var profilePhysical5 = RetainProfileSqlResource(transaction);
                try
                {
                    var current = await ReadScheduledSendCancellationSnapshotAsync(
                        connection, transaction, original.Id, DateTimeOffset.UtcNow, cancellationToken);
                    if (current is null || current != original) return false;

                    // The immediate transaction excludes another writer between the raw
                    // payload hash above and this effect. The deadline is checked again
                    // inside the UPDATE, after any connection or lock wait.
        var command = CreateCommand(connection, $"""
            UPDATE operation_queue
            SET status = 'cancelled',
                last_attempt_at_utc = strftime('%Y-%m-%dT%H:%M:%fZ','now'),
                last_error = NULL, available_at_utc = NULL,
                lease_owner = NULL, lease_expires_at_utc = NULL
            WHERE id = $id COLLATE BINARY
              AND kind = 'Send' COLLATE BINARY
              AND typeof(id) = 'text' AND length(id) = 37
              AND length(CAST(id AS BLOB)) = 37
              AND substr(id,1,5) COLLATE BINARY = 'send-'
              AND substr(id,6,32) NOT GLOB '*[^0-9a-f]*'
              AND substr(id,6,32) COLLATE BINARY <> '00000000000000000000000000000000'
              AND account_id = $accountId COLLATE BINARY
              AND message_id IS NULL
              AND created_at_utc = $createdAt COLLATE BINARY
              AND original_available_at_utc = $originalAvailableAt COLLATE BINARY
              AND available_at_utc = $availableAt COLLATE BINARY
              AND {OrdinaryQueueOwnerSql}
              AND ({OrdinaryQueueCreationWitnessSql})
              AND ({QueueCreationIdentityExactMatchSql})
              AND EXISTS(SELECT 1 FROM queue_scheduled_row_instances AS instance
                  WHERE instance.id = operation_queue.id COLLATE BINARY
                    AND hex(instance.instance_token) = $instanceToken COLLATE BINARY)
              AND typeof(payload) = 'text'
              AND length(CAST(payload AS BLOB)) <= $maximumPayloadBytes
              AND status = 'pending' COLLATE BINARY
              AND typeof(attempt_count) = 'integer'
              AND attempt_count = 0 AND last_attempt_at_utc IS NULL
              AND last_error IS NULL
              AND lease_owner IS NULL AND lease_expires_at_utc IS NULL
              AND undo_presentation_generation IS NULL
              AND julianday(available_at_utc) > julianday('now');
            """, transaction);
                    await using var profilePhysical6 = RetainProfileSqlResource(command);
                    try
                    {
                        AddParameter(command, "$id", original.Id);
                        AddParameter(command, "$accountId", original.AccountId);
                        AddParameter(command, "$createdAt", original.CreatedAtUtc);
                        AddParameter(command, "$originalAvailableAt", original.OriginalAvailableAtUtc);
                        AddParameter(command, "$availableAt", original.AvailableAtUtc);
                        AddParameter(command, "$instanceToken", original.RowInstanceTokenHex);
                        AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
                        AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
                        AddQueueCreationIdentityParameters(command, original.CreationIdentity);
                        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) return false;
                        await transaction.CommitAsync(cancellationToken);
                        return true;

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
        catch (Exception profileBodyFailure)
        {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ScheduledSendCancellationSnapshot?>
        ReadScheduledSendCancellationSnapshotAsync(
            SqliteConnection connection, SqliteTransaction? transaction, string? targetId,
            DateTimeOffset now, CancellationToken cancellationToken)
    {
        var command = CreateCommand(connection, ScheduledSendCancellationSnapshotSql, transaction);
        await using var profilePhysical7 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$targetId", targetId);
            AddParameter(command, "$now", FormatInstant(now));
            AddParameter(command, "$reservedAccount", LegacySampleMailboxIdentity.AccountId);
            AddParameter(command, "$maximumReferenceCharacters", MaximumQueueReferenceCharacters);
            AddParameter(command, "$maximumPayloadBytes", MaximumQueuedOutboundPayloadBytes);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(cancellationToken));
            await using var profilePhysical8 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var id = reader.GetString(0);
                if (!ScheduledSendIdentity.IsCanonicalId(id)) return null;
                var accountId = reader.GetString(1);
                var createdAt = reader.GetString(2);
                var originalAvailableAt = reader.GetString(3);
                var availableAt = reader.GetString(4);
                if (!TryCanonicalScheduledInstant(createdAt, out var created) ||
                    !TryCanonicalScheduledInstant(originalAvailableAt, out var originalDue) ||
                    !TryCanonicalScheduledInstant(availableAt, out var due) ||
                    originalDue != due || due <= created || due <= now)
                    return null;

                var providerName = reader.GetString(6);
                if (!Enum.TryParse<MailProviderKind>(providerName, out var providerKind) ||
                    providerKind.ToString() != providerName)
                    return null;
                string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
                var creationIdentity = new QueueCreationIdentity(
                    accountId, reader.GetString(5), providerKind, reader.GetString(7),
                    Optional(8), Optional(9), Optional(10), Optional(11), Optional(12));
                try { RequireQueueCreationIdentityShape(creationIdentity, accountId); }
                catch (InvalidOperationException) { return null; }

                var token = reader.GetFieldValue<byte[]>(13);
                var payload = reader.GetFieldValue<byte[]>(14);
                if (token.Length != 32 || payload.Length > MaximumQueuedOutboundPayloadBytes)
                    return null;
                return new ScheduledSendCancellationSnapshot(
                    id, accountId, createdAt, originalAvailableAt, availableAt, due,
                    creationIdentity, Convert.ToHexString(token),
                    Convert.ToHexString(SHA256.HashData(payload)));

            }
            catch (Exception profileBodyFailure)
            {profilePhysical8.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical7.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool TryCanonicalScheduledInstant(string value, out DateTimeOffset instant)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out instant)) return false;
        return FormatInstant(instant) == value;
    }

    private static bool ValidScheduledSendCancellationSnapshot(
        ScheduledSendCancellationSnapshot snapshot)
    {
        if (!ScheduledSendIdentity.IsCanonicalId(snapshot.Id) ||
            string.IsNullOrWhiteSpace(snapshot.AccountId) ||
            snapshot.AccountId.Length > MaximumQueueReferenceCharacters ||
            !UpperHex(snapshot.RowInstanceTokenHex, 64) ||
            !UpperHex(snapshot.PayloadSha256Hex, 64) ||
            !TryCanonicalScheduledInstant(snapshot.CreatedAtUtc, out var created) ||
            !TryCanonicalScheduledInstant(snapshot.OriginalAvailableAtUtc, out var originalDue) ||
            !TryCanonicalScheduledInstant(snapshot.AvailableAtUtc, out var due) ||
            originalDue != due || due <= created || due != snapshot.AvailableAt ||
            snapshot.CreationIdentity is null)
            return false;
        try { RequireQueueCreationIdentityShape(snapshot.CreationIdentity, snapshot.AccountId); }
        catch (InvalidOperationException) { return false; }
        return true;
    }

    private static bool UpperHex(string? value, int length) =>
        value is not null && value.Length == length &&
        value.All(static character => character is >= '0' and <= '9' or >= 'A' and <= 'F');
}
