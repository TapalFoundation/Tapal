using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private sealed record DraftStoredBlob(int Ordinal, string StorageKey, string AttachmentId,
        string FileName, string ContentType, int PlaintextLength, string Sha256);

    private sealed record DraftPublicationSnapshot(DraftPublicationIdentity Identity,
        string PublicationToken, int SerializedPayloadBytes, DraftPublicationScope Scope,
        DateTimeOffset CreatedAt, DateTimeOffset? AvailableAt, DraftPublicationObservationKind Kind,
        bool IsCurrent, DateTimeOffset PreparedAt, DateTimeOffset? TerminalAt,
        DraftPublicationReason? HoldReason, int CreationBindingVersion,
        string? CreationIdentitySha256, IReadOnlyList<DraftStoredBlob> Blobs);

    public Task<DraftPublicationObservation> ObserveDraftPublicationAsync(
        string accountId, string operationId, CancellationToken cancellationToken)
    {
        // Immutable caller strings are validated synchronously before lease/SQL work.
        if (!IsDraftPublicationIdentity(accountId) || !IsDraftPublicationIdentity(operationId))
            throw new ArgumentException("A bounded exact draft account and operation identity are required.");
        cancellationToken.ThrowIfCancellationRequested();
        return ObserveDraftPublicationCoreAsync(accountId, operationId, cancellationToken);
    }

    private async Task<DraftPublicationObservation> ObserveDraftPublicationCoreAsync(
        string accountId, string operationId, CancellationToken ct)
    {
        Tapal.Core.Contracts.IProfileMutationExecution? leaseExecution = null; ProfileOwnedDatabaseLease? lease = null;
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        Exception? primaryFailure = null;
        try
        {
            lease = await AcquireOperationLeaseAsync(ct);
            leaseExecution = lease.EnterExecution();
            await InitializeCoreAsync(ct);
            connection = await OpenConnectionAsync(ct);
            transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
            var snapshot = await ReadDraftPublicationInTransactionAsync(connection, transaction, accountId, operationId, ct);
            await transaction.CommitAsync(ct);
            return snapshot is null ? new(DraftPublicationObservationKind.Unknown)
                : new(snapshot.Kind, new DraftPublicationReceipt(snapshot.Identity, snapshot.IsCurrent,
                    snapshot.PreparedAt, snapshot.TerminalAt, snapshot.HoldReason));
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally
        {
            leaseExecution?.Dispose(); leaseExecution = null; await DisposeDraftObservationResourcesAsync(primaryFailure, transaction, connection, lease);
        }
    }

    // Borrowed transaction, no nested lease or live-state lookup. A historical
    // receipt remains valid after account/message/queue deletion. Null is scoped
    // absence only; the command separately detects a foreign global ID collision.
    private static async Task<DraftPublicationSnapshot?> ReadDraftPublicationInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string operationId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var encoding = await ReadDraftPublicationEncodingAsync(connection, transaction, ct);
        DraftPublicationSnapshot snapshot;
        int attachmentCount;
        SqliteCommand? command = null;
        SqliteDataReader? reader = null;
        Exception? primaryFailure = null;
        try
        {
            var textColumns = new[] { "operation_id", "publication_token", "message_id", "account_id", "folder_id",
                "request_sha256", "creation_identity_sha256", "account_provider_kind", "account_primary_address", "drafts_provider_path",
                "created_at", "available_at", "prepared_at_utc", "state", "terminal_at_utc", "hold_reason" };
            var integerColumns = new[] { "request_version", "creation_binding_version", "serialized_payload_bytes", "account_is_enabled", "attachment_count", "is_current" };
            command = CreateCommand(connection, $"SELECT {DraftObservationColumns(textColumns, integerColumns)} " +
                "FROM draft_publications WHERE account_id = $account AND operation_id = $operation LIMIT 2;", transaction);
            AddParameter(command, "$account", accountId);
            AddParameter(command, "$operation", operationId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            if (!await reader.ReadAsync(ct)) return null;
            var account = Text("account_id");
            var operation = Text("operation_id");
            var message = Text("message_id");
            var folder = Text("folder_id");
            if (account != accountId || operation != operationId || !IsDraftPublicationIdentity(account) ||
                !IsDraftPublicationIdentity(operation) || !IsDraftPublicationIdentity(message) || !IsDraftPublicationIdentity(folder))
                throw InvalidDraftPublication();
            var version = (int)Number("request_version", 1, int.MaxValue);
            if (version != DraftPublicationFingerprintVersion)
                throw new NotSupportedException("The retained draft request version is unsupported; no draft was changed.");
            var hash = Text("request_sha256");
            var creationBindingVersion = (int)Number("creation_binding_version", 1, 2);
            var creationIdentitySha256 = Optional("creation_identity_sha256");
            if ((creationBindingVersion == 1 && creationIdentitySha256 is not null) ||
                (creationBindingVersion == 2 && (creationIdentitySha256 is null ||
                    !IsDraftPublicationHex(creationIdentitySha256, 64))))
                throw InvalidDraftPublication();
            var publicationToken = Text("publication_token");
            if (!IsDraftPublicationHex(hash, 64) || !IsDraftPublicationHex(publicationToken, 32)) throw InvalidDraftPublication();
            var provider = Text("account_provider_kind");
            var address = Text("account_primary_address");
            if (!Enum.TryParse<MailProviderKind>(provider, out var providerKind) || !Enum.IsDefined(providerKind) ||
                providerKind.ToString() != provider) throw InvalidDraftPublication();
            var path = Text("drafts_provider_path");
            if (string.IsNullOrWhiteSpace(path)) throw InvalidDraftPublication();
            var enabled = Number("account_is_enabled", 0, 1) == 1;
            var payloadBytes = (int)Number("serialized_payload_bytes", 1, DraftMaximumJsonBytes);
            attachmentCount = (int)Number("attachment_count", 0, DraftMaximumAttachments);
            var current = Number("is_current", 0, 1) == 1;
            var created = ParseDraftPublicationInstant(Text("created_at"), utc: false);
            var availableText = Optional("available_at");
            var available = availableText is null ? (DateTimeOffset?)null : ParseDraftPublicationInstant(availableText, utc: false);
            var prepared = ParseDraftPublicationInstant(Text("prepared_at_utc"), utc: true);
            var terminalText = Optional("terminal_at_utc");
            var terminal = terminalText is null ? (DateTimeOffset?)null : ParseDraftPublicationInstant(terminalText, utc: true);
            var state = Text("state");
            if (!Enum.TryParse<DraftPublicationObservationKind>(state, out var kind) || !Enum.IsDefined(kind) ||
                kind == DraftPublicationObservationKind.Unknown || kind.ToString() != state) throw InvalidDraftPublication();
            var reasonText = Optional("hold_reason");
            DraftPublicationReason? reason = null;
            if (reasonText is not null)
            {
                if (!Enum.TryParse<DraftPublicationReason>(reasonText, out var parsed) || !Enum.IsDefined(parsed) ||
                    parsed.ToString() != reasonText) throw InvalidDraftPublication();
                reason = parsed;
            }
            if ((kind == DraftPublicationObservationKind.Planned && (terminal is not null || reason is not null)) ||
                (kind == DraftPublicationObservationKind.Committed && (current || terminal is null || reason is not null)) ||
                (kind == DraftPublicationObservationKind.Held && (current || terminal is null || reason is null)))
                throw InvalidDraftPublication();
            snapshot = new(new(account, operation, message, folder, version, hash), publicationToken, payloadBytes,
                new(provider, address, enabled, path), created, available, kind, current, prepared, terminal, reason,
                creationBindingVersion, creationIdentitySha256, Array.Empty<DraftStoredBlob>());
            if (await reader.ReadAsync(ct)) throw InvalidDraftPublication();

            string Text(string name) => Optional(name) ?? throw InvalidDraftPublication();
            string? Optional(string name) => ReadDraftObservationText(reader!, name, encoding, ct);
            long Number(string name, long min, long max) => ReadDraftObservationInteger(reader!, name, min, max);
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally { await DisposeDraftObservationResourcesAsync(primaryFailure, reader, command); }

        // Ordered rows plus the one-row sentinel prove full cardinality; no
        // prefix or live files are returned. Zero-attachment plans are complete.
        var blobs = new DraftStoredBlob[attachmentCount];
        command = null;
        reader = null;
        primaryFailure = null;
        try
        {
            command = CreateCommand(connection, $"SELECT {DraftObservationColumns(new[] { "operation_id", "storage_key", "attachment_id", "file_name", "content_type", "sha256" }, new[] { "ordinal", "plaintext_length" })} " +
                "FROM draft_publication_blobs WHERE operation_id = $operation ORDER BY ordinal LIMIT 257;", transaction);
            AddParameter(command, "$operation", operationId);
            reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
            var index = 0;
            long aggregateBytes = 0;
            while (await reader.ReadAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                if (index >= blobs.Length) throw InvalidDraftPublication();
                var ordinal = (int)ReadDraftObservationInteger(reader, "ordinal", 0, DraftMaximumAttachments - 1);
                if (ordinal != index || Text("operation_id") != operationId) throw InvalidDraftPublication();
                var attachmentId = Text("attachment_id");
                var storageKey = Text("storage_key");
                var expectedId = "draft-publication-" + snapshot.PublicationToken + "-" + ordinal.ToString(CultureInfo.InvariantCulture);
                if (attachmentId != expectedId || storageKey != "attachments/" + expectedId + "/content.blob")
                    throw InvalidDraftPublication();
                var name = Text("file_name");
                var mediaType = Text("content_type");
                if (string.IsNullOrWhiteSpace(mediaType)) throw InvalidDraftPublication();
                var length = (int)ReadDraftObservationInteger(reader, "plaintext_length", 0, DraftMaximumAttachmentBytes);
                aggregateBytes += length;
                if (aggregateBytes > DraftMaximumAggregateAttachmentBytes) throw InvalidDraftPublication();
                var hash = Text("sha256");
                if (!IsDraftPublicationHex(hash, 64)) throw InvalidDraftPublication();
                blobs[index++] = new(ordinal, storageKey, attachmentId, name, mediaType, length, hash);
            }
            if (index != blobs.Length) throw InvalidDraftPublication();
            ct.ThrowIfCancellationRequested();
            return snapshot with { Blobs = Array.AsReadOnly(blobs) };

            string Text(string name) => ReadDraftObservationText(reader!, name, encoding, ct) ?? throw InvalidDraftPublication();
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally { await DisposeDraftObservationResourcesAsync(primaryFailure, reader, command); }
    }

    private static string DraftObservationColumns(IEnumerable<string> textColumns, IEnumerable<string> integerColumns) =>
        string.Join(", ", textColumns.Select(column =>
            $"CASE WHEN typeof({column}) = 'text' AND length(CAST({column} AS BLOB)) <= 16384 " +
            $"THEN CAST({column} AS BLOB) ELSE NULL END AS {column}, typeof({column}) AS type_{column}")
            .Concat(integerColumns.Select(column =>
                $"CASE WHEN typeof({column}) = 'integer' THEN {column} ELSE NULL END AS {column}, typeof({column}) AS type_{column}")));

    private static string? ReadDraftObservationText(SqliteDataReader reader, string column, Encoding encoding, CancellationToken ct)
    {
        var type = reader.GetString(reader.GetOrdinal("type_" + column));
        if (type == "null") return null;
        if (type != "text" || reader.IsDBNull(reader.GetOrdinal(column))) throw InvalidDraftPublication();
        var bytes = reader.GetFieldValue<byte[]>(reader.GetOrdinal(column));
        try
        {
            if (bytes.Length > 16384) throw InvalidDraftPublication();
            string value;
            try { value = encoding.GetString(bytes); }
            catch (DecoderFallbackException) { ct.ThrowIfCancellationRequested(); throw InvalidDraftPublication(); }
            if (value.Length > DraftMaximumReferenceCharacters) throw InvalidDraftPublication();
            // Strict decoding already rejects invalid Unicode. Opaque metadata
            // intentionally preserves NUL/control characters and exact spelling.
            ct.ThrowIfCancellationRequested();
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static long ReadDraftObservationInteger(SqliteDataReader reader, string column, long min, long max)
    {
        if (reader.GetString(reader.GetOrdinal("type_" + column)) != "integer") throw InvalidDraftPublication();
        var value = reader.GetInt64(reader.GetOrdinal(column));
        return value >= min && value <= max ? value : throw InvalidDraftPublication();
    }

    private static async Task<Encoding> ReadDraftPublicationEncodingAsync(SqliteConnection connection,
        SqliteTransaction transaction, CancellationToken ct)
    {
        SqliteCommand? command = null;
        Exception? primaryFailure = null;
        try
        {
            command = CreateCommand(connection, "PRAGMA encoding;", transaction);
            return (await command.ExecuteScalarAsync(ct)) switch
            {
                "UTF-8" => new UTF8Encoding(false, true),
                "UTF-16le" => new UnicodeEncoding(false, false, true),
                "UTF-16be" => new UnicodeEncoding(true, false, true),
                _ => throw InvalidDraftPublication()
            };
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally { await DisposeDraftObservationResourcesAsync(primaryFailure, command); }
    }

    private static DateTimeOffset ParseDraftPublicationInstant(string value, bool utc)
    {
        if (value.Length > 64 || !DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed) || (utc && parsed.Offset != TimeSpan.Zero) ||
            parsed.ToString("O", CultureInfo.InvariantCulture) != value) throw InvalidDraftPublication();
        return parsed;
    }

    private static bool IsDraftPublicationHex(string value, int length) => value.Length == length &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsDraftPublicationIdentity(string? value)
    {
        if (value is null || value.Length is 0 or > DraftMaximumReferenceCharacters || string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (char.IsControl(character) || char.IsLowSurrogate(character)) return false;
            if (char.IsHighSurrogate(character) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) return false;
        }
        return true;
    }

    private static async Task DisposeDraftObservationResourcesAsync(Exception? primaryFailure, params IAsyncDisposable?[] resources)
    {
        Exception? cleanupFailure = null;
        foreach (var resource in resources)
            if (resource is not null)
                try { await RetireProfileSqlResourceAsync(resource); } catch (Exception error) { cleanupFailure ??= error; }
        // Read-only cleanup cannot establish an acknowledgement or mutate history.
        // Preserve an earlier malformed-source/storage/cancellation failure exactly.
        if (primaryFailure is null && cleanupFailure is not null) ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
    }

    private static InvalidDataException InvalidDraftPublication() =>
        new("The retained draft publication is malformed; no draft was changed.");
}
