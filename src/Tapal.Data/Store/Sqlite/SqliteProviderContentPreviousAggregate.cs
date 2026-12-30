using System.Globalization;
using Microsoft.Data.Sqlite;
using Tapal.Data.Store.Blob;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // These are source/retention bounds, not a native SQL time or total-heap bound.
    // Both old and prospective aggregates use exactly this admission policy.
    private const long ProviderArchiveMaximumBytes = 64L * 1024 * 1024;
    private const long ProviderArchiveScalarBytes = 16L * 1024 * 1024;
    private const long ProviderArchiveIdentityBytes = 16 * 1024;
    private sealed record ProviderArchiveField(string Name, bool Nullable = false,
        long MaximumBytes = ProviderArchiveIdentityBytes, bool Integer = false,
        long Minimum = long.MinValue, long Maximum = long.MaxValue, bool Identity = false);

    private static readonly ProviderArchiveField[] ProviderArchiveMessageFields =
    [
        new("id", Identity: true), new("account_id", Identity: true), new("folder_id", Identity: true),
        new("thread_id", true, Identity: true), new("from_address", MaximumBytes: ProviderArchiveScalarBytes),
        new("to_json", MaximumBytes: ProviderArchiveMaximumBytes), new("cc_json", MaximumBytes: ProviderArchiveMaximumBytes),
        new("subject", MaximumBytes: ProviderArchiveScalarBytes), new("body_preview", MaximumBytes: ProviderArchiveScalarBytes),
        new("date_utc"), new("has_known_date", Integer: true, Minimum: 0, Maximum: 1),
        new("is_read", Integer: true, Minimum: 0, Maximum: 1), new("is_flagged", Integer: true, Minimum: 0, Maximum: 1),
        new("has_attachments", Integer: true, Minimum: 0, Maximum: 1), new("raw_mime_storage_key", true, Identity: true),
        new("plain_text_body", true, ProviderArchiveScalarBytes), new("html_body", true, ProviderArchiveScalarBytes),
        new("is_body_truncated", Integer: true, Minimum: 0, Maximum: 1), new("provider_message_id", true, Identity: true),
        new("bcc_json", MaximumBytes: ProviderArchiveMaximumBytes),
        new("content_projection_status", Integer: true, Minimum: 0, Maximum: 2),
        new("content_diagnostic_codes_json"), new("content_publication_token", true, Identity: true)
    ];
    private static readonly ProviderArchiveField[] ProviderArchiveAttachmentFields =
    [
        new("id", Identity: true), new("message_id", Identity: true),
        new("file_name", MaximumBytes: ProviderArchiveScalarBytes), new("content_type", MaximumBytes: ProviderArchiveScalarBytes),
        new("size_bytes", Integer: true, Minimum: 0), new("content_hash", Identity: true), new("storage_key", Identity: true),
        new("mime_metadata_known", Integer: true, Minimum: 0, Maximum: 1),
        new("content_id", true, ProviderArchiveScalarBytes), new("disposition", true, ProviderArchiveScalarBytes)
    ];
    private static readonly ProviderArchiveField[] ProviderArchivePartFields =
    [
        new("id", Integer: true), new("message_id", Identity: true), new("content_type", MaximumBytes: ProviderArchiveScalarBytes),
        new("file_name", true, ProviderArchiveScalarBytes), new("size_bytes", Integer: true, Minimum: 0), new("storage_key", Identity: true)
    ];
    private static readonly ProviderArchiveField[] ProviderArchiveLabelFields =
    [
        new("message_id", Identity: true), new("label_id", Identity: true), new("label_account_id", Identity: true),
        new("label_name", MaximumBytes: ProviderArchiveScalarBytes), new("label_color", true, ProviderArchiveScalarBytes),
        new("label_provider_path", true, Identity: true)
    ];
    private static readonly ProviderArchiveField[] ProviderArchiveCreationFields =
    [
        new("creation_token", Identity: true), new("account_id", Identity: true), new("folder_id", Identity: true),
        new("content_fingerprint", Identity: true), new("raw_storage_key", Identity: true),
        new("is_pristine", Integer: true, Minimum: 0, Maximum: 1)
    ];

    private static Task<ProviderContentPublicationHoldCode?> InspectProviderContentAggregateAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        CancellationToken token) => InspectProviderArchiveCoreAsync(connection, transaction, ticket, null, null, null, token);

    private static async Task<ProviderContentPublicationHoldCode?> InspectProspectiveProviderContentAggregateAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        ProviderContentSqlProjection projection, IReadOnlyList<ProviderBlobPublication> plans, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (plans.Count is < 1 or > 4097 || plans[0].Kind != ProviderBlobPublicationKind.RawMime ||
            plans[0].Ordinal != 0 || plans[0].FetchToken != ticket.Token ||
            (!projection.Complete && plans.Count != 1))
            return ProviderContentPublicationHoldCode.PlanMismatch;
        // The name is generated locally, never from a caller/path/identifier.
        var table = "provider_archive_prospective_" + Guid.NewGuid().ToString("N");
        Exception? primaryFailure = null;
        var created = false;
        try
        {
            // No affinity: admission must see the actual bound SQLite storage types.
            await ExecuteNonQueryAsync(connection, $"CREATE TEMP TABLE {table} (" +
                string.Join(",", ProviderArchiveAttachmentFields.Select(f => f.Name)) + ");", token, transaction);
            created = true;
            {
                var insert = CreateCommand(connection, $"INSERT INTO {table} VALUES(" +
                    string.Join(",", ProviderArchiveAttachmentFields.Select(f => "$" + f.Name)) + ");", transaction);
                await using var profilePhysical1 = RetainProfileSqlResource(insert);
                try
                {
                    for (var index = 1; index < plans.Count; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var plan = plans[index];
                        var attachment = plan.Attachment;
                        if (plan.Kind != ProviderBlobPublicationKind.Attachment || plan.Ordinal != index ||
                            plan.FetchToken != ticket.Token || attachment?.MimeMetadata is null ||
                            attachment.StorageKey != plan.StorageKey || attachment.ContentHash != plan.Sha256 ||
                            attachment.SizeBytes != plan.Length)
                            return ProviderContentPublicationHoldCode.PlanMismatch;
                        insert.Parameters.Clear();
                        AddParameter(insert, "$id", attachment.Id);
                        AddParameter(insert, "$message_id", ticket.MessageId);
                        AddParameter(insert, "$file_name", attachment.FileName);
                        AddParameter(insert, "$content_type", attachment.ContentType);
                        AddParameter(insert, "$size_bytes", attachment.SizeBytes);
                        AddParameter(insert, "$content_hash", attachment.ContentHash);
                        AddParameter(insert, "$storage_key", attachment.StorageKey);
                        AddParameter(insert, "$mime_metadata_known", 1);
                        AddParameter(insert, "$content_id", attachment.MimeMetadata.ContentId);
                        AddParameter(insert, "$disposition", attachment.MimeMetadata.Disposition);
                        await insert.ExecuteNonQueryAsync(token);
                    }
                }
                catch (Exception profileBodyFailure)
                {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            return await InspectProviderArchiveCoreAsync(connection, transaction, ticket, projection, plans, table, token);
        }
        catch (Exception error) { ProfileMutationDomain.RecordCurrentBodyFailure(error); primaryFailure = error; throw; }
        finally
        {
            if (created)
            {
                try { await ExecuteNonQueryAsync(connection, $"DROP TABLE {table};", CancellationToken.None, transaction); }
                catch (Exception cleanupError) when (primaryFailure is not null)
                { primaryFailure.Data["ProviderArchiveTemporaryCleanupFailure"] = cleanupError.GetType().FullName; }
            }
        }
    }

    private static string ProviderArchiveCtes(bool prospective, string? attachmentTable)
    {
        var message = string.Join(", ", ProviderArchiveMessageFields.Select(field =>
        {
            var value = prospective ? field.Name switch
            {
                "from_address" => "CASE WHEN $complete = 1 THEN $from ELSE m.from_address END",
                "to_json" => "CASE WHEN $complete = 1 THEN $to ELSE m.to_json END",
                "cc_json" => "CASE WHEN $complete = 1 THEN $cc ELSE m.cc_json END",
                "subject" => "CASE WHEN $complete = 1 THEN $subject ELSE m.subject END",
                "date_utc" => "CASE WHEN $adoptMimeDate = 1 THEN $mimeDate ELSE m.date_utc END",
                "has_known_date" => "CASE WHEN $adoptMimeDate = 1 THEN $mimeDateKnown ELSE m.has_known_date END",
                "body_preview" => "$preview", "plain_text_body" => "$plain", "html_body" => "$html",
                "bcc_json" => "$bcc", "raw_mime_storage_key" => "$rawKey",
                "has_attachments" => "$hasAttachments", "is_body_truncated" => "1 - $complete",
                "content_projection_status" => "CASE WHEN $complete = 1 THEN 1 ELSE 2 END",
                "content_diagnostic_codes_json" => "$diagnostics", "content_publication_token" => "$fetchToken",
                _ => "m." + field.Name
            } : "m." + field.Name;
            return value + " AS " + field.Name;
        }));
        var attachments = prospective ? $"SELECT * FROM {attachmentTable}" :
            "SELECT * FROM attachments WHERE message_id = $message LIMIT 4097";
        var parts = prospective ?
            "SELECT 0 AS id, $message AS message_id, 'message/rfc822' AS content_type, NULL AS file_name, $rawLength AS size_bytes, $rawKey AS storage_key" :
            "SELECT * FROM mime_parts WHERE message_id = $message LIMIT 4098";
        var creation = string.Join(",", ProviderArchiveCreationFields.Select(f =>
            prospective && f.Name == "is_pristine" ? "0 AS is_pristine" : "c." + f.Name));
        return $"""
            WITH archive_message AS (SELECT {message} FROM messages m WHERE m.id = $message AND m.account_id = $account AND m.folder_id = $folder),
            archive_attachments AS ({attachments}), archive_parts AS ({parts}),
            archive_labels AS (SELECT ml.message_id, ml.label_id, l.account_id AS label_account_id,
                l.name AS label_name, l.color AS label_color, l.provider_path AS label_provider_path
                FROM message_labels ml LEFT JOIN labels l ON l.id = ml.label_id WHERE ml.message_id = $message LIMIT 4097),
            archive_creation AS (SELECT {creation} FROM local_import_message_creations c WHERE c.message_id = $message)
            """;
    }

    private static void BindProviderArchive(SqliteCommand command, ProviderContentFetchTicket ticket,
        ProviderContentSqlProjection? projection = null, IReadOnlyList<ProviderBlobPublication>? plans = null)
    {
        AddParameter(command, "$message", ticket.MessageId);
        AddParameter(command, "$account", ticket.AccountId);
        AddParameter(command, "$folder", ticket.FolderId);
        AddParameter(command, "$fetchToken", ticket.Token);
        // Fixed UTC representation has the same encoded width as the real capture timestamp.
        AddParameter(command, "$captureWidth", DateTimeOffset.UnixEpoch.ToString("O", CultureInfo.InvariantCulture));
        if (projection is null) return;
        var datePolicy = GetProviderContentDatePolicy(ticket, projection);
        AddParameter(command, "$adoptMimeDate", datePolicy.Adopt ? 1 : 0);
        AddParameter(command, "$mimeDate", datePolicy.DateUtc);
        AddParameter(command, "$mimeDateKnown", datePolicy.HasKnownDate);
        AddParameter(command, "$complete", projection.Complete ? 1 : 0);
        AddParameter(command, "$from", projection.From); AddParameter(command, "$to", projection.ToJson);
        AddParameter(command, "$cc", projection.CcJson); AddParameter(command, "$subject", projection.Subject);
        AddParameter(command, "$preview", projection.BodyPreview); AddParameter(command, "$plain", projection.PlainTextBody);
        AddParameter(command, "$html", projection.HtmlBody); AddParameter(command, "$bcc", projection.BccJson);
        AddParameter(command, "$diagnostics", projection.DiagnosticsJson);
        AddParameter(command, "$rawKey", plans![0].StorageKey); AddParameter(command, "$rawLength", plans[0].Length);
        AddParameter(command, "$hasAttachments", plans.Count > 1 ? 1 : 0);
    }

    private static async Task<ProviderContentPublicationHoldCode?> InspectProviderArchiveCoreAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        ProviderContentSqlProjection? projection, IReadOnlyList<ProviderBlobPublication>? plans,
        string? attachmentTable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ctes = ProviderArchiveCtes(projection is not null, attachmentTable);
        {
            var scope = CreateCommand(connection, ctes + """
            SELECT (SELECT COUNT(*) FROM archive_message),
                (SELECT COUNT(*) FROM archive_attachments), (SELECT COUNT(*) FROM archive_parts),
                (SELECT COUNT(*) FROM archive_labels),
                EXISTS(SELECT 1 FROM archive_labels WHERE label_account_id IS NOT $account),
                EXISTS(SELECT 1 FROM messages WHERE id = $message);
            """, transaction);
            await using var profilePhysical2 = RetainProfileSqlResource(scope);
            try
            {
                BindProviderArchive(scope, ticket, projection, plans);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await scope.ExecuteReaderAsync(token));
                await using var profilePhysical3 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(token)) throw new InvalidDataException("The archive admission query returned no result.");
                    if (reader.GetInt64(0) != 1)
                        return reader.GetInt64(5) == 0 ? ProviderContentPublicationHoldCode.TargetMissing : ProviderContentPublicationHoldCode.ScopeMismatch;
                    if (reader.GetInt64(1) > 4096 || reader.GetInt64(2) > 4097 || reader.GetInt64(3) > 4096)
                        return ProviderContentPublicationHoldCode.ArchiveLimit;
                    if (reader.GetInt64(4) != 0)
                        return ProviderContentPublicationHoldCode.ArchiveInvalid;

                }
                catch (Exception profileBodyFailure)
                {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }

        // Only fixed internal column/table names compose SQL; all request values are parameters.
        // Inspect original SQLite storage type before encoded size; never decode source text.
        var cells = new List<string>();
        void AddCells(string table, IEnumerable<ProviderArchiveField> fields)
        {
            foreach (var field in fields)
                cells.Add(FormattableString.Invariant($"SELECT {field.Name} AS value, {(field.Nullable ? 1 : 0)} AS nullable, {field.MaximumBytes} AS max_bytes, {(field.Integer ? 1 : 0)} AS integer_value, {field.Minimum} AS minimum_value, {field.Maximum} AS maximum_value, {(field.Identity ? 1 : 0)} AS identity_value FROM {table}"));
        }
        AddCells("archive_message", ProviderArchiveMessageFields);
        AddCells("archive_attachments", ProviderArchiveAttachmentFields);
        AddCells("archive_parts", ProviderArchivePartFields);
        AddCells("archive_labels", ProviderArchiveLabelFields);
        AddCells("archive_creation", ProviderArchiveCreationFields);
        // Charge the fetch token in every physical archived row, plus header scalar metadata.
        foreach (var table in new[] { "archive_message", "archive_attachments", "archive_parts", "archive_labels" })
            cells.Add($"SELECT $fetchToken AS value, 0 AS nullable, 16384 AS max_bytes, 0 AS integer_value, 0 AS minimum_value, 0 AS maximum_value, 1 AS identity_value FROM {table}");
        cells.Add("SELECT $captureWidth,0,16384,0,0,0,0");
        // snapshot version, three declared child counts and had_import_creation: 5 fixed integers.
        for (var index = 0; index < 5; index++) cells.Add("SELECT 0,0,0,1,0,9223372036854775807,0");
        var sql = ctes + ", archive_cells AS (" + string.Join(" UNION ALL ", cells) + ") " + """
            SELECT COALESCE(MAX(CASE
                WHEN value IS NULL THEN CASE WHEN nullable = 1 THEN 0 ELSE 1 END
                WHEN integer_value = 1 THEN CASE WHEN typeof(value) != 'integer' OR CAST(value AS INTEGER) < CAST(minimum_value AS INTEGER) OR CAST(value AS INTEGER) > CAST(maximum_value AS INTEGER) THEN 1 ELSE 0 END
                WHEN typeof(value) != 'text' THEN 1 ELSE 0 END),0),
                COALESCE(MAX(CASE WHEN value IS NOT NULL AND integer_value = 0 AND typeof(value) = 'text'
                    AND (length(CAST(value AS BLOB)) > max_bytes OR (identity_value = 1 AND length(value) > 4096)) THEN 1 ELSE 0 END),0),
                COALESCE(SUM(CASE WHEN value IS NULL THEN 0 WHEN integer_value = 1 THEN 8
                    ELSE length(CAST(value AS BLOB)) END),0)
            FROM archive_cells;
            """;
        var command = CreateCommand(connection, sql, transaction);
        await using var profilePhysical4 = RetainProfileSqlResource(command);
        try
        {
            BindProviderArchive(command, ticket, projection, plans);
            var result = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
            await using var profilePhysical5 = RetainProfileSqlResource(result);
            try
            {
                if (!await result.ReadAsync(token)) throw new InvalidDataException("The archive field query returned no result.");
                if (result.GetInt64(0) != 0) return ProviderContentPublicationHoldCode.ArchiveInvalid;
                if (result.GetInt64(1) != 0 || result.GetInt64(2) > ProviderArchiveMaximumBytes)
                    return ProviderContentPublicationHoldCode.ArchiveLimit;
                return null;

            }
            catch (Exception profileBodyFailure)
            {profilePhysical5.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }

        }
        catch (Exception profileBodyFailure)
        {profilePhysical4.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }

    private static async Task<ProviderContentPublicationHoldCode?> CaptureProviderContentPreviousAggregateAsync(
        SqliteConnection connection, SqliteTransaction transaction, ProviderContentFetchTicket ticket,
        DateTimeOffset capturedAtUtc, CancellationToken token)
    {
        var hold = await InspectProviderContentAggregateAsync(connection, transaction, ticket, token);
        if (hold is not null) return hold;
        // Same caller-owned immediate transaction: admission, exact before-images and final
        // replacement cannot race another writer. No JSON normalization or text hydration.
        static string ChildInsert(string suffix, IEnumerable<ProviderArchiveField> fields, string? source = null)
        {
            var names = string.Join(",", fields.Select(f => f.Name));
            return $"INSERT INTO provider_content_previous_{suffix}(fetch_token,{names}) " +
                $"SELECT $fetchToken,{names} FROM {source ?? suffix} WHERE message_id=$message;\n";
        }
        var messageColumns = string.Join(",", ProviderArchiveMessageFields.Select(f => f.Name));
        var sql = $"""
            INSERT INTO provider_content_previous_messages(fetch_token,snapshot_version,captured_at_utc,
                attachment_count,part_count,label_count,{messageColumns},had_import_creation,
                creation_token,creation_account_id,creation_folder_id,creation_content_fingerprint,creation_raw_storage_key,creation_is_pristine)
            SELECT $fetchToken,1,$captured,
                (SELECT COUNT(*) FROM attachments WHERE message_id=m.id),
                (SELECT COUNT(*) FROM mime_parts WHERE message_id=m.id),
                (SELECT COUNT(*) FROM message_labels WHERE message_id=m.id),
                {string.Join(",", ProviderArchiveMessageFields.Select(f => "m." + f.Name))},
                CASE WHEN c.message_id IS NULL THEN 0 ELSE 1 END,
                c.creation_token,c.account_id,c.folder_id,c.content_fingerprint,c.raw_storage_key,c.is_pristine
            FROM messages m LEFT JOIN local_import_message_creations c ON c.message_id=m.id
            WHERE m.id=$message AND m.account_id=$account AND m.folder_id=$folder;
            """;
        sql += ChildInsert("attachments", ProviderArchiveAttachmentFields);
        sql += ChildInsert("parts", ProviderArchivePartFields, "mime_parts");
        sql += """
            INSERT INTO provider_content_previous_labels(fetch_token,message_id,label_id,label_account_id,label_name,label_color,label_provider_path)
            SELECT $fetchToken,ml.message_id,ml.label_id,l.account_id,l.name,l.color,l.provider_path
            FROM message_labels ml JOIN labels l ON l.id=ml.label_id WHERE ml.message_id=$message;
            """;
        var command = CreateCommand(connection, sql, transaction);
        await using var profilePhysical6 = RetainProfileSqlResource(command);
        try
        {
            BindProviderArchive(command, ticket);
            AddParameter(command, "$captured", capturedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(token);
            return null;

        }
        catch (Exception profileBodyFailure)
        {profilePhysical6.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
    }
}
