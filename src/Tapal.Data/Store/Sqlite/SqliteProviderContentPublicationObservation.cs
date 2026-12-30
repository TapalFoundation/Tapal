using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IProviderContentPublicationObserver
{
    public Task<ProviderContentPublicationObservation> ReadProviderContentPublicationAsync(
        string accountId, string fetchToken, CancellationToken cancellationToken)
    {
        ValidateProviderFetchAccount(accountId);
        ValidateProviderFetchToken(fetchToken);
        cancellationToken.ThrowIfCancellationRequested();
        return ReadProviderContentPublicationCoreAsync(accountId, fetchToken, cancellationToken);
    }

    private async Task<ProviderContentPublicationObservation> ReadProviderContentPublicationCoreAsync(
        string accountId, string fetchToken, CancellationToken ct)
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
                var transaction = AcquireProfileSqlPhysicalResource(() => connection.BeginTransaction(deferred: true));
                using var profilePhysical3 = RetainProfileSqlResourceSynchronously(transaction);
                try
                {
                    var observation = await ReadProviderContentPublicationInTransactionAsync(connection, transaction, accountId, fetchToken, ct);
                    await transaction.CommitAsync(ct);
                    return observation;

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

    private static async Task<ProviderContentPublicationObservation> ReadProviderContentPublicationInTransactionAsync(
        SqliteConnection connection, SqliteTransaction transaction, string accountId, string fetchToken, CancellationToken ct)
    {
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        string account, message, folder, route, providerId, hash, state, diagnosticJson;
        string? mailbox, hold, evidenceHash, importanceHash, cleaningHash;
        long? epoch;
        int version, status, blobCount, attachmentCount;
        DateTimeOffset prepared;
        DateTimeOffset? completed;
        var textColumns = new[] { "account_id", "message_id", "folder_id", "route", "provider_message_id",
            "imap_mailbox_path", "prepared_at_utc", "payload_sha256", "diagnostic_codes_json", "state",
            "completed_at_utc", "hold_code", "list_evidence_sha256", "importance_evidence_sha256", "cleaning_protection_evidence_sha256" };
        var integerColumns = new[] { "imap_uid_validity", "payload_version", "projection_status",
            "planned_blob_count", "attachment_count" };
        var columns = textColumns.Select(column =>
            $"CASE WHEN typeof({column}) = 'text' AND length(CAST({column} AS BLOB)) BETWEEN 1 AND 16384 " +
            $"THEN CAST({column} AS BLOB) ELSE NULL END AS {column}, typeof({column}) AS type_{column}")
            .Concat(integerColumns.Select(column => $"{column}, typeof({column}) AS type_{column}"));
        {
            var command = CreateCommand(connection,
                $"SELECT {string.Join(", ", columns)} FROM provider_content_publications " +
                "WHERE fetch_token = $token AND account_id = $account;", transaction);
            await using var profilePhysical4 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$token", fetchToken);
                AddParameter(command, "$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical5 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct)) return new(ProviderContentPublicationKind.Unknown);
                    account = Required("account_id");
                    message = Required("message_id");
                    folder = Required("folder_id");
                    route = Required("route");
                    providerId = Required("provider_message_id");
                    mailbox = Optional("imap_mailbox_path");
                    epoch = reader.GetString(reader.GetOrdinal("type_imap_uid_validity")) == "null"
                        ? null : Integer("imap_uid_validity", 1, uint.MaxValue);
                    prepared = ParseProviderPublicationInstant(Required("prepared_at_utc"));
                    hash = Required("payload_sha256");
                    diagnosticJson = Required("diagnostic_codes_json");
                    state = Required("state");
                    var completion = Optional("completed_at_utc");
                    completed = completion is null ? null : ParseProviderPublicationInstant(completion);
                    hold = Optional("hold_code");
                    evidenceHash = Optional("list_evidence_sha256");
                    importanceHash = Optional("importance_evidence_sha256");
                    cleaningHash = Optional("cleaning_protection_evidence_sha256");
                    version = (int)Integer("payload_version", 1, int.MaxValue);
                    status = (int)Integer("projection_status", 1, 2);
                    blobCount = (int)Integer("planned_blob_count", 1, ProviderContentPayloadLimits.MaximumAttachments + 1);
                    attachmentCount = (int)Integer("attachment_count", 0, ProviderContentPayloadLimits.MaximumAttachments);

                    string Required(string column) => Optional(column) ?? throw InvalidProviderPublication();
                    string? Optional(string column)
                    {
                        var type = reader.GetString(reader.GetOrdinal("type_" + column));
                        if (type == "null") return null;
                        if (type != "text") throw InvalidProviderPublication();
                        return ReadProviderFetchText(reader, reader.GetOrdinal(column), encoding)
                            ?? throw InvalidProviderPublication();
                    }
                    long Integer(string column, long minimum, long maximum)
                    {
                        if (reader.GetString(reader.GetOrdinal("type_" + column)) != "integer")
                            throw InvalidProviderPublication();
                        var number = reader.GetInt64(reader.GetOrdinal(column));
                        return number >= minimum && number <= maximum ? number : throw InvalidProviderPublication();
                    }

                }
                catch (Exception profileBodyFailure)
                {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        if (version != ProviderContentPayloadFingerprint.Version)
            throw new NotSupportedException("The provider publication payload version is unsupported; no content was changed.");
        if (!string.Equals(account, accountId, StringComparison.Ordinal) || hash.Length != 64 ||
            hash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            (evidenceHash is not null && (evidenceHash.Length != 64 ||
                evidenceHash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))) ||
            (importanceHash is not null && (importanceHash.Length != 64 ||
                importanceHash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))) ||
            (cleaningHash is not null && (cleaningHash.Length != 64 ||
                cleaningHash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))) ||
            blobCount != attachmentCount + 1)
            throw InvalidProviderPublication();
        var fetched = await ReadProviderFetchTicketAsync(connection, transaction, fetchToken, encoding, ct);
        var ticket = fetched.Ticket ?? throw InvalidProviderPublication();
        if (ticket.AccountId != account || ticket.MessageId != message || ticket.FolderId != folder ||
            ticket.Route.ToString() != route || ticket.ProviderMessageId != providerId ||
            ticket.ImapLocation?.FolderProviderPath != mailbox || ticket.ImapLocation?.UidValidity != epoch)
            throw InvalidProviderPublication();

        var codes = ReadProviderPublicationDiagnostics(diagnosticJson);
        if ((status == (int)ProviderContentProjectionStatus.Complete && codes.Count != 0) ||
            (status == (int)ProviderContentProjectionStatus.RawRetained && (codes.Count == 0 || attachmentCount != 0)))
            throw InvalidProviderPublication();
        if (!Enum.TryParse<ProviderContentPublicationKind>(state, out var kind) ||
            kind == ProviderContentPublicationKind.Unknown || !Enum.IsDefined(kind) || kind.ToString() != state)
            throw InvalidProviderPublication();
        ProviderContentPublicationHoldCode? holdCode = null;
        if (hold is not null)
        {
            if (!Enum.TryParse<ProviderContentPublicationHoldCode>(hold, out var parsed) ||
                !Enum.IsDefined(parsed) || parsed.ToString() != hold)
                throw InvalidProviderPublication();
            holdCode = parsed;
        }
        if ((kind == ProviderContentPublicationKind.Planned && (completed is not null || holdCode is not null)) ||
            (kind == ProviderContentPublicationKind.Committed && (completed is null || holdCode is not null)) ||
            (kind == ProviderContentPublicationKind.Held && (completed is null || holdCode is null)))
            throw InvalidProviderPublication();
        var actualPlans = await ScalarAsync<long>(connection, """
            SELECT COUNT(*) FROM (SELECT 1 FROM provider_content_publication_blobs
                WHERE fetch_token = $token LIMIT 4098);
            """, ct, transaction, ("$token", fetchToken));
        if (actualPlans != blobCount) throw InvalidProviderPublication();
        // Null is an installed historical v1 plan only: migration 0085 blocks
        // every later INSERT without a v2 evidence digest. It grants no new
        // List-ID assertion, but preserves the original v1 retry semantics.
        return new(kind, new ProviderContentPublicationRecord(ticket, version, hash,
            (ProviderContentProjectionStatus)status, codes, blobCount, attachmentCount, prepared, completed, holdCode)
        { ListEvidenceSha256 = evidenceHash, ImportanceEvidenceSha256 = importanceHash, CleaningProtectionEvidenceSha256 = cleaningHash });
    }

    private static IReadOnlyList<ProviderContentDiagnosticCode> ReadProviderPublicationDiagnostics(string json)
    {
        if (json.Length > 128) throw InvalidProviderPublication();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > ProviderContentPayloadLimits.MaximumDiagnostics)
                throw InvalidProviderPublication();
            var codes = new ProviderContentDiagnosticCode[root.GetArrayLength()];
            var previous = 0;
            for (var index = 0; index < codes.Length; index++)
            {
                if (root[index].ValueKind != JsonValueKind.Number || !root[index].TryGetInt32(out var code) || code <= previous ||
                    !Enum.IsDefined((ProviderContentDiagnosticCode)code)) throw InvalidProviderPublication();
                codes[index] = (ProviderContentDiagnosticCode)code;
                previous = code;
            }
            var canonical = "[" + string.Join(",", codes.Select(code => ((int)code).ToString(CultureInfo.InvariantCulture))) + "]";
            if (canonical != json) throw InvalidProviderPublication();
            return Array.AsReadOnly(codes);
        }
        catch (JsonException) { throw InvalidProviderPublication(); }
    }

    private static DateTimeOffset ParseProviderPublicationInstant(string value)
    {
        if (value.Length > 64 || !DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)) throw InvalidProviderPublication();
        return parsed;
    }

    private static InvalidDataException InvalidProviderPublication() =>
        new("The retained provider publication is malformed; no content was changed.");
}
