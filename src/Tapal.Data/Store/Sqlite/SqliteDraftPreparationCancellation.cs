using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record DraftPreparationCancellationSnapshot(DraftPublicationIdentity Identity,
        int SerializedPayloadBytes, string DraftsProviderPath, int AttachmentCount,
        DateTimeOffset CreatedAt, DateTimeOffset? AvailableAt, DateTimeOffset CancelledAt,
        int CreationBindingVersion, string? CreationIdentitySha256);

    // A private, bounded, account-scoped read. Null says only that this account
    // has no fence for the operation; callers check global identity collisions
    // separately and never expose another account's retained fields.
    private static async Task<DraftPreparationCancellationSnapshot?> ReadDraftPreparationCancellationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string operationId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var encoding = await ReadDraftPublicationEncodingAsync(connection, transaction, ct);
        var textColumns = new[] { "operation_id", "message_id", "account_id", "folder_id",
            "request_sha256", "creation_identity_sha256", "drafts_provider_path", "created_at", "available_at", "cancelled_at_utc" };
        var integerColumns = new[] { "request_version", "creation_binding_version", "serialized_payload_bytes", "attachment_count" };
        var command = CreateCommand(connection,
            $"SELECT {DraftObservationColumns(textColumns, integerColumns)} " +
            "FROM draft_preparation_cancellations WHERE account_id = $account AND operation_id = $operation LIMIT 2;",
            transaction);
        await using var profilePhysical1 = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$operation", operationId);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            await using var profilePhysical2 = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(ct)) return null;
                string Text(string name) => ReadDraftObservationText(reader, name, encoding, ct)
                    ?? throw InvalidDraftPublicationCommand();
                var operation = Text("operation_id");
                var message = Text("message_id");
                var account = Text("account_id");
                var folder = Text("folder_id");
                if (operation != operationId || account != accountId ||
                    !IsDraftPublicationIdentity(operation) || !IsDraftPublicationIdentity(message) ||
                    !IsDraftPublicationIdentity(account) || !IsDraftPublicationIdentity(folder))
                    throw InvalidDraftPublicationCommand();
                var version = (int)ReadDraftObservationInteger(reader, "request_version", 1, int.MaxValue);
                if (version != DraftPublicationFingerprintVersion)
                    throw new NotSupportedException("The retained draft cancellation version is unsupported; no draft was changed.");
                var hash = Text("request_sha256");
                if (!IsDraftPublicationHex(hash, 64)) throw InvalidDraftPublicationCommand();
                var creationBindingVersion = (int)ReadDraftObservationInteger(reader, "creation_binding_version", 1, 2);
                var creationIdentitySha256 = ReadDraftObservationText(reader, "creation_identity_sha256", encoding, ct);
                if ((creationBindingVersion == 1 && creationIdentitySha256 is not null) ||
                    (creationBindingVersion == 2 && (creationIdentitySha256 is null ||
                        !IsDraftPublicationHex(creationIdentitySha256, 64))))
                    throw InvalidDraftPublicationCommand();
                var bytes = (int)ReadDraftObservationInteger(reader, "serialized_payload_bytes", 1, DraftMaximumJsonBytes);
                var path = Text("drafts_provider_path");
                if (string.IsNullOrWhiteSpace(path)) throw InvalidDraftPublicationCommand();
                var count = (int)ReadDraftObservationInteger(reader, "attachment_count", 0, DraftMaximumAttachments);
                var created = ParseDraftPublicationInstant(Text("created_at"), utc: false);
                var availableText = ReadDraftObservationText(reader, "available_at", encoding, ct);
                var available = availableText is null ? (DateTimeOffset?)null : ParseDraftPublicationInstant(availableText, utc: false);
                var cancelled = ParseDraftPublicationInstant(Text("cancelled_at_utc"), utc: true);
                if (await reader.ReadAsync(ct)) throw InvalidDraftPublicationCommand();
                ct.ThrowIfCancellationRequested();
                return new(new(account, operation, message, folder, version, hash), bytes,
                    path, count, created, available, cancelled, creationBindingVersion, creationIdentitySha256);

            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static bool ExactDraftPreparationCancellation(
        DraftPreparationCancellationSnapshot retained, DraftPublicationIdentity requested,
        OwnedDraftPayload captured, DraftPublicationFingerprint fingerprint)
    {
        // A changed request with the same operation ID is a conflict. An equal
        // fingerprint with contradictory redundant columns is corrupt evidence.
        if (retained.Identity != requested ||
            !DraftCreationBindingMatches(retained.CreationBindingVersion, retained.CreationIdentitySha256,
                captured.Operation, CancellationToken.None)) return false;
        if (retained.SerializedPayloadBytes != fingerprint.SerializedPayloadBytes ||
            retained.DraftsProviderPath != captured.Payload.DraftsFolderProviderPath ||
            retained.AttachmentCount != captured.Payload.Draft.Attachments.Count ||
            !retained.CreatedAt.EqualsExact(captured.Operation.CreatedAt) ||
            !ExactDraftOptionalInstant(retained.AvailableAt, captured.Operation.AvailableAt))
            throw InvalidDraftPublicationCommand();
        return true;
    }

    private static async Task RequireExclusiveDraftCancellationHistoryAsync(
        SqliteConnection connection, SqliteTransaction transaction, DraftPublicationIdentity identity,
        bool journalObserved, CancellationToken ct)
    {
        var table = journalObserved ? "draft_preparation_cancellations" : "draft_publications";
        var occupied = await ScalarAsync<long>(connection,
            $"SELECT EXISTS(SELECT 1 FROM {table} WHERE operation_id = $operation OR message_id = $message);",
            ct, transaction, ("$operation", identity.OperationId), ("$message", identity.MessageId));
        if (occupied != 0) throw InvalidDraftPublicationCommand();
    }

    private static async Task InsertDraftPreparationCancellationAsync(
        SqliteConnection connection, SqliteTransaction transaction, OwnedDraftPayload captured,
        DraftPublicationFingerprint fingerprint, DateTimeOffset cancelledAt, CancellationToken ct)
    {
        var operation = captured.Operation;
        var creationIdentitySha256 = ComputeDraftCreationIdentitySha256(operation, ct) ??
            throw new InvalidOperationException("A verified draft creation identity is required.");
        await ExecuteNonQueryAsync(connection, """
            INSERT INTO draft_preparation_cancellations(operation_id, message_id, account_id, folder_id,
                request_version, request_sha256, serialized_payload_bytes, drafts_provider_path,
                attachment_count, created_at, available_at, cancelled_at_utc,
                creation_binding_version, creation_identity_sha256)
            VALUES($operation, $message, $account, $folder, $version, $hash, $bytes, $path,
                $count, $created, $available, $cancelled, 2, $creationIdentitySha256);
            """, ct, transaction,
            ("$operation", operation.Id), ("$message", operation.MessageId),
            ("$account", operation.AccountId), ("$folder", captured.FolderId),
            ("$version", fingerprint.Version), ("$hash", fingerprint.Sha256),
            ("$bytes", fingerprint.SerializedPayloadBytes),
            ("$path", captured.Payload.DraftsFolderProviderPath),
            ("$count", captured.Payload.Draft.Attachments.Count),
            ("$created", operation.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
            ("$available", operation.AvailableAt?.ToString("O", CultureInfo.InvariantCulture)),
            ("$cancelled", cancelledAt.ToString("O", CultureInfo.InvariantCulture)),
            ("$creationIdentitySha256", creationIdentitySha256));
        await RequireDraftPublicationOneChangeAsync(connection, transaction, ct);
    }
}
