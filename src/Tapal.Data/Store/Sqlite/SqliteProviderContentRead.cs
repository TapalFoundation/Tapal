using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    /// <summary>
    /// Runs inside the caller's aggregate read transaction. A known observation
    /// must still select its committed journal/raw binding; original folder and
    /// provider route may have changed without changing content. No file proof.
    /// </summary>
    private static async Task<ProviderContentObservation> ReadProviderContentObservationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string messageId, string accountId,
        CancellationToken ct)
    {
        var encoding = await ReadProviderFetchEncodingAsync(connection, transaction, ct);
        int status;
        string diagnosticJson;
        string? publicationToken, rawKey;
        {
            var command = CreateCommand(connection, """
            SELECT content_projection_status, typeof(content_projection_status),
                CASE WHEN typeof(content_diagnostic_codes_json) = 'text'
                    AND length(CAST(content_diagnostic_codes_json AS BLOB)) BETWEEN 2 AND 512
                    THEN CAST(content_diagnostic_codes_json AS BLOB) ELSE NULL END,
                CASE WHEN typeof(content_publication_token) = 'text'
                    AND length(CAST(content_publication_token AS BLOB)) BETWEEN 32 AND 128
                    THEN CAST(content_publication_token AS BLOB) ELSE NULL END,
                typeof(content_publication_token),
                CASE WHEN typeof(raw_mime_storage_key) = 'text'
                    AND length(CAST(raw_mime_storage_key AS BLOB)) BETWEEN 1 AND 16384
                    THEN CAST(raw_mime_storage_key AS BLOB) ELSE NULL END,
                typeof(raw_mime_storage_key)
            FROM messages WHERE id = $id AND account_id = $account;
            """, transaction);
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                AddParameter(command, "$id", messageId);
                AddParameter(command, "$account", accountId);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(ct));
                await using var profilePhysical2 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(ct) || reader.GetString(1) != "integer" || reader.GetInt64(0) is < 0 or > 2)
                        throw InvalidProviderContentObservation();
                    status = (int)reader.GetInt64(0);
                    diagnosticJson = ReadProviderFetchText(reader, 2, encoding) ?? throw InvalidProviderContentObservation();
                    publicationToken = reader.GetString(4) == "null" ? null :
                        ReadProviderFetchText(reader, 3, encoding) ?? throw InvalidProviderContentObservation();
                    if (publicationToken is not null && !IsProviderFetchToken(publicationToken))
                        throw InvalidProviderContentObservation();
                    // Legacy/invalidated rows need not have a usable current original.
                    // Known observations require strict key hydration below.
                    rawKey = status == 0 ? null : ReadProviderFetchText(reader, 5, encoding);
                    if (status != 0 && (reader.GetString(6) != "text" || rawKey is null))
                        throw InvalidProviderContentObservation();

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        var codes = ReadProviderPublicationDiagnostics(diagnosticJson);
        if (status == 0)
        {
            if (codes.Count != 0) throw InvalidProviderContentObservation();
            return new ProviderContentObservation(ProviderContentProjectionStatus.Unknown, codes, publicationToken is not null);
        }
        if (publicationToken is null ||
            (status == 1 && codes.Count != 0) || (status == 2 && codes.Count == 0))
            throw InvalidProviderContentObservation();
        var selected = await ScalarAsync<long>(connection, """
            SELECT EXISTS(SELECT 1 FROM provider_content_publications p
                JOIN provider_content_publication_blobs b ON b.fetch_token = p.fetch_token
                WHERE p.fetch_token = $token AND p.message_id = $message AND p.account_id = $account
                  AND p.state = 'Committed' AND typeof(p.payload_version) = 'integer' AND p.payload_version = 1
                  AND typeof(p.projection_status) = 'integer' AND p.projection_status = $status
                  AND typeof(p.diagnostic_codes_json) = 'text' AND p.diagnostic_codes_json = $diagnostics
                  AND typeof(b.ordinal) = 'integer' AND b.ordinal = 0 AND b.kind = 'RawMime'
                  AND typeof(b.storage_key) = 'text' AND b.storage_key = $raw);
            """, ct, transaction, ("$token", publicationToken), ("$message", messageId), ("$account", accountId),
            ("$status", status), ("$diagnostics", diagnosticJson), ("$raw", rawKey));
        if (selected != 1) throw InvalidProviderContentObservation();
        return new ProviderContentObservation((ProviderContentProjectionStatus)status, codes, true);
    }

    private static InvalidDataException InvalidProviderContentObservation() =>
        new("The current provider content observation is invalid or no longer matches its retained publication.");
}
