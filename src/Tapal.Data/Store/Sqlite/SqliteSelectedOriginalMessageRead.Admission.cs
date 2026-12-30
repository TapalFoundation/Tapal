using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // Owner-local counters only. These bound admitted payload destinations,
    // not CLR/SQLite/provider heaps, pooled backing capacity or query work.
    private sealed class SelectedOriginalContentAdmission(SelectedOriginalMessageReadLimits limits)
    {
        internal SelectedOriginalMessageReadLimits Limits { get; } = limits;
        private long encoded, characters;
        internal bool Charge(long encodedBytes, long utf16Characters)
        {
            if (encodedBytes < 0 || utf16Characters < 0 ||
                encodedBytes > Limits.MaximumEncodedPayloadBytes - encoded ||
                utf16Characters > Limits.MaximumOwnedUtf16Characters - characters) return false;
            encoded += encodedBytes; characters += utf16Characters; return true;
        }
    }

    private static async Task<SelectedOriginalMessageBoundedReadStatus> AdmitSelectedOriginalContentAsync(
        SqliteConnection connection, SqliteTransaction transaction, SelectedOriginalMessageSource source,
        SelectedOriginalContentAdmission admission, CancellationToken token)
    {
        var limits = admission.Limits;
        var field = limits.MaximumFieldEncodedBytes;
        // EncodedCopies includes the stored input and known encoded temporary
        // content upper bounds. It is not a BCL backing-array size assertion.
        (string Sql, bool Nullable, int Maximum, int CharacterCopies, int EncodedCopies)[] summary =
        [
            ("m.id", false, field, 1, 1),
            ("m.account_id", false, field, 2, 1), // folder ownership comparison then summary
            ("m.folder_id", false, field, 1, 1),
            ("m.from_address", false, field, 1, 1),
            ("m.to_json", false, limits.MaximumRecipientJsonEncodedBytes, 1, 4),
            ("m.cc_json", false, limits.MaximumRecipientJsonEncodedBytes, 1, 4),
            ("m.subject", false, field, 1, 1),
            ("m.body_preview", false, field, 1, 1),
            ("m.date_utc", false, Math.Min(field, 128), 1, 1),
            ("m.thread_id", true, field, 1, 1),
            ("m.provider_message_id", true, field, 1, 1),
            ("(SELECT v.incarnation FROM message_row_incarnations v WHERE v.message_id=m.id)", true, field, 1, 1),
            ("(SELECT e.observed_list_id FROM selected_message_mime_list_evidence e WHERE e.message_id=m.id)", true, field, 1, 1),
            (CurrentGmailCategoryProjectionSql, true, field, 1, 1),
            ("f.account_id", false, field, 1, 1),
            ("m.plain_text_body", true, limits.MaximumBodyFieldEncodedBytes, 1, 1),
            ("m.html_body", true, limits.MaximumBodyFieldEncodedBytes, 1, 1),
            ("m.bcc_json", false, limits.MaximumRecipientJsonEncodedBytes, 1, 4),
            ("m.content_diagnostic_codes_json", false, Math.Min(field, 512), 4, 5),
            ("m.content_publication_token", true, Math.Min(field, 128), 2, 2),
            ("m.raw_mime_storage_key", true, field, 2, 5) // raw witness plus provider observer
        ];
        var scalarShape = "typeof(m.is_read)='integer' AND typeof(m.is_flagged)='integer' AND " +
            "typeof(m.has_attachments)='integer' AND typeof(m.has_known_date)='integer' AND " +
            "typeof(m.is_body_truncated)='integer' AND typeof(m.content_projection_status)='integer' AND " +
            "m.content_projection_status BETWEEN 0 AND 2 AND typeof(" + CurrentRecordedMimeImportanceProjectionSql +
            ") IN ('integer','null') AND typeof(f.account_id)='text' AND " +
            "f.account_id COLLATE BINARY=m.account_id";
        var status = await ReadSelectedOriginalAdmissionRowsAsync(connection, transaction, source, admission,
            summary, scalarShape, "FROM messages m LEFT JOIN folders f ON f.id=m.folder_id " +
            "WHERE m.id=$messageId AND m.account_id=$accountId", "", 1, true, 0, token);
        if (status != SelectedOriginalMessageBoundedReadStatus.Complete) return status;
        // Every JSON function is protected by nested lazy CASE, including the
        // json_each argument itself. No stored JSON enters managed memory here.
        foreach (var column in new[] { "to_json", "cc_json", "bcc_json" })
        {
            status = await AdmitSelectedOriginalRecipientsAsync(
                connection, transaction, source, admission, column, token);
            if (status != SelectedOriginalMessageBoundedReadStatus.Complete) return status;
        }
        (string Sql, bool Nullable, int Maximum, int CharacterCopies, int EncodedCopies)[] parts =
        [
            ("content_type", false, field, 1, 1),
            ("file_name", true, field, 1, 1),
            ("storage_key", false, field, 1, 1)
        ];
        status = await ReadSelectedOriginalAdmissionRowsAsync(connection, transaction, source, admission,
            parts, "typeof(id)='integer' AND typeof(size_bytes)='integer' AND size_bytes>=0",
            "FROM mime_parts WHERE message_id=$messageId", "ORDER BY id", limits.MaximumParts, false, 64, token);
        if (status != SelectedOriginalMessageBoundedReadStatus.Complete) return status;
        (string Sql, bool Nullable, int Maximum, int CharacterCopies, int EncodedCopies)[] attachments =
        [
            ("a.id", false, field, 1, 1),
            ("a.file_name", false, field, 1, 1),
            ("a.content_type", false, field, 1, 1),
            ("a.content_hash", false, field, 1, 1),
            ("a.storage_key", false, field, 1, 1),
            ("a.content_id", true, field, 1, 1),
            ("a.disposition", true, field, 1, 1),
            ("incarnation.incarnation", true, field, 1, 1)
        ];
        return await ReadSelectedOriginalAdmissionRowsAsync(connection, transaction, source, admission,
            attachments, "typeof(a.size_bytes)='integer' AND a.size_bytes>=0 AND " +
            "typeof(a.mime_metadata_known)='integer' AND a.mime_metadata_known BETWEEN -2147483648 AND 2147483647",
            "FROM attachments AS a LEFT JOIN attachment_row_incarnations AS incarnation " +
            "ON incarnation.attachment_id COLLATE BINARY=a.id WHERE a.message_id=$messageId",
            "ORDER BY a.file_name", limits.MaximumAttachments, false, 64, token);
    }

    private static string SelectedOriginalAdmissionTextLength(string expression, bool nullable) =>
        "CASE " + (nullable ? "WHEN typeof(" + expression + ")='null' THEN 0 " : "") +
        "WHEN typeof(" + expression + ")='text' THEN length(CAST(" + expression + " AS BLOB)) ELSE -1 END";

    private static long ReadSelectedOriginalAdmissionInteger(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(long))
            throw new InvalidDataException("The selected-content admission returned noninteger metadata.");
        return reader.GetInt64(ordinal);
    }

    private static async Task<SelectedOriginalMessageBoundedReadStatus> ReadSelectedOriginalAdmissionRowsAsync(
        SqliteConnection connection, SqliteTransaction transaction, SelectedOriginalMessageSource source,
        SelectedOriginalContentAdmission admission,
        (string Sql, bool Nullable, int Maximum, int CharacterCopies, int EncodedCopies)[] fields,
        string scalarShape, string from, string order, int maximumRows, bool requireOne,
        int fixedCharactersPerRow, CancellationToken token)
    {
        var metadata = string.Join(",", fields.Select(field => SelectedOriginalAdmissionTextLength(field.Sql, field.Nullable)));
        var command = CreateCommand(connection, "SELECT CASE WHEN " + scalarShape + " THEN 1 ELSE 0 END," +
            metadata + " " + from + " " + order + " LIMIT $rowLimit;", transaction);
        await using var commandPhysical = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", source.MessageId);
            if (requireOne) AddParameter(command, "$accountId", source.AccountId);
            AddParameter(command, "$rowLimit", checked(maximumRows + 1));
            var reader = await AcquireProfileSqlPhysicalResourceAsync(
                async () => await command.ExecuteReaderAsync(token));
            await using var readerPhysical = RetainProfileSqlResource(reader);
            try
            {
                var rows = 0;
                while (await reader.ReadAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (rows++ >= maximumRows)
                        return requireOne ? SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection :
                            SelectedOriginalMessageBoundedReadStatus.LimitExceeded;
                    if (ReadSelectedOriginalAdmissionInteger(reader, 0) != 1)
                        return SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection;
                    if (!admission.Charge(0, fixedCharactersPerRow))
                        return SelectedOriginalMessageBoundedReadStatus.LimitExceeded;
                    for (var index = 0; index < fields.Length; index++)
                    {
                        var length = ReadSelectedOriginalAdmissionInteger(reader, index + 1);
                        if (length < 0) return SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection;
                        var field = fields[index];
                        if (length > field.Maximum || !admission.Charge(
                                checked(length * field.EncodedCopies), checked(length * field.CharacterCopies)))
                            return SelectedOriginalMessageBoundedReadStatus.LimitExceeded;
                    }
                }
                return requireOne && rows != 1 ? SelectedOriginalMessageBoundedReadStatus.SourceChanged :
                    SelectedOriginalMessageBoundedReadStatus.Complete;
            }
            catch (Exception error)
            { readerPhysical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { commandPhysical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }

    private static async Task<SelectedOriginalMessageBoundedReadStatus> AdmitSelectedOriginalRecipientsAsync(
        SqliteConnection connection, SqliteTransaction transaction, SelectedOriginalMessageSource source,
        SelectedOriginalContentAdmission admission, string column, CancellationToken token)
    {
        // Only the three fixed call-site literals reach this private selector.
        if (column is not ("to_json" or "cc_json" or "bcc_json"))
            throw new InvalidOperationException("The selected recipient projection is unavailable.");
        var value = "m." + column;
        var shape = "CASE WHEN typeof(" + value + ")='text' THEN " +
            "CASE WHEN length(CAST(" + value + " AS BLOB))<=$jsonBytes THEN " +
            "CASE WHEN json_valid(" + value + ")=1 THEN " +
            "CASE WHEN json_type(" + value + ")='array' THEN " +
            "CASE WHEN json_array_length(" + value + ")<=$recipients THEN 1 ELSE 2 END " +
            "ELSE 0 END ELSE 0 END ELSE 2 END ELSE 0 END";
        var safe = "CASE WHEN (" + shape + ")=1 THEN " + value + " ELSE '[]' END";
        var each = " FROM json_each(" + safe + ") AS element";
        var length = "CASE WHEN element.type='text' THEN length(CAST(element.atom AS BLOB)) ELSE 0 END";
        var command = CreateCommand(connection, "SELECT (" + shape + ")," +
            "(SELECT count(*)" + each + ")," +
            "(SELECT coalesce(sum(CASE WHEN element.type='text' THEN 0 ELSE 1 END),0)" + each + ")," +
            "(SELECT coalesce(max(" + length + "),0)" + each + ")," +
            "(SELECT coalesce(sum(" + length + "),0)" + each + ") " +
            "FROM messages m WHERE m.id=$messageId AND m.account_id=$accountId LIMIT 2;", transaction);
        await using var commandPhysical = RetainProfileSqlResource(command);
        try
        {
            AddParameter(command, "$messageId", source.MessageId);
            AddParameter(command, "$accountId", source.AccountId);
            AddParameter(command, "$jsonBytes", admission.Limits.MaximumRecipientJsonEncodedBytes);
            AddParameter(command, "$recipients", admission.Limits.MaximumRecipientsPerList);
            var reader = await AcquireProfileSqlPhysicalResourceAsync(
                async () => await command.ExecuteReaderAsync(token));
            await using var readerPhysical = RetainProfileSqlResource(reader);
            try
            {
                if (!await reader.ReadAsync(token)) return SelectedOriginalMessageBoundedReadStatus.SourceChanged;
                var state = ReadSelectedOriginalAdmissionInteger(reader, 0);
                if (state == 2) return SelectedOriginalMessageBoundedReadStatus.LimitExceeded;
                if (state != 1) return SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection;
                var count = ReadSelectedOriginalAdmissionInteger(reader, 1);
                var invalid = ReadSelectedOriginalAdmissionInteger(reader, 2);
                var maximum = ReadSelectedOriginalAdmissionInteger(reader, 3);
                var decoded = ReadSelectedOriginalAdmissionInteger(reader, 4);
                if (count < 0 || invalid != 0 || maximum < 0 || decoded < 0)
                    return SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection;
                if (count > admission.Limits.MaximumRecipientsPerList ||
                    maximum > admission.Limits.MaximumFieldEncodedBytes || !admission.Charge(0, decoded))
                    return SelectedOriginalMessageBoundedReadStatus.LimitExceeded;
                if (await reader.ReadAsync(token)) return SelectedOriginalMessageBoundedReadStatus.InvalidStoredProjection;
                return SelectedOriginalMessageBoundedReadStatus.Complete;
            }
            catch (Exception error)
            { readerPhysical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
        }
        catch (Exception error)
        { commandPhysical.RecordBodyFailure(error); ProfileMutationDomain.RecordCurrentBodyFailure(error); throw; }
    }
}
