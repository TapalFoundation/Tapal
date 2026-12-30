using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int MaximumGenericBlobReferences = 100_000;
    private const int MaximumGenericBlobFieldBytes = 16 * 1024;
    private const long MaximumGenericBlobTextBytes = 16L * 1024 * 1024;
    private const int MaximumGenericIncomingJsonBytes = 16 * 1024 * 1024;
    private sealed record GenericMessageWriteSnapshot(MailMessage Message, string IncomingAttachmentsJson);
    private enum GenericBlobReplacement { Raw, Attachment, Message }

    private static GenericMessageWriteSnapshot CaptureGenericMessageReferences(MailMessage message, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(message.Summary);
        ArgumentNullException.ThrowIfNull(message.Parts);
        ArgumentNullException.ThrowIfNull(message.Attachments);
        token.ThrowIfCancellationRequested();
        var sourceParts = message.Parts; var sourceAttachments = message.Attachments;
        var partCount = sourceParts.Count; var attachmentCount = sourceAttachments.Count;
        if (partCount < 0 || attachmentCount < 0 || partCount > MaximumGenericBlobReferences ||
            attachmentCount > MaximumGenericBlobReferences - partCount) throw GenericRetirementLimit();
        long characters = 0;
        Text(message.Summary.Id, required: true);
        var parts = new MimePart[partCount];
        for (var index = 0; index < partCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var part = sourceParts[index] ?? throw new InvalidDataException("A message part is unavailable.");
            Text(part.StorageKey, true); Text(part.ContentType, true); Text(part.FileName);
            if (part.SizeBytes < 0) throw new InvalidDataException("A message part length is invalid.");
            parts[index] = part with { };
        }
        var attachments = new AttachmentMetadata[attachmentCount];
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < attachmentCount; index++)
        {
            token.ThrowIfCancellationRequested();
            var attachment = sourceAttachments[index] ?? throw new InvalidDataException("An attachment is unavailable.");
            Text(attachment.Id, true); Text(attachment.StorageKey, true); Text(attachment.ContentHash, true);
            Text(attachment.FileName, true); Text(attachment.ContentType, true);
            Text(attachment.MimeMetadata?.ContentId); Text(attachment.MimeMetadata?.Disposition);
            if (attachment.SizeBytes < 0 || !ids.Add(attachment.Id))
                throw new InvalidDataException("Attachment identities must be unique and lengths nonnegative.");
            attachments[index] = attachment with { MimeMetadata = attachment.MimeMetadata is { } mime ? mime with { } : null };
        }
        if (sourceParts.Count != partCount || sourceAttachments.Count != attachmentCount)
            throw new InvalidDataException("Message reference collections changed during capture.");
        string incoming;
        if (attachmentCount == 0) incoming = "[]";
        else
        {
            using var buffer = new GenericRetirementJsonBuffer();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                foreach (var attachment in attachments)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteStartObject(); writer.WriteString("id", attachment.Id);
                    writer.WriteString("storageKey", attachment.StorageKey); writer.WriteEndObject();
                }
                writer.WriteEndArray(); writer.Flush();
            }
            incoming = Encoding.UTF8.GetString(buffer.Written);
        }
        var to = Recipients(message.Summary.To); var cc = Recipients(message.Summary.Cc);
        var bcc = message.Bcc is null ? null : Recipients(message.Bcc);
        token.ThrowIfCancellationRequested();
        return new(message with { Summary = message.Summary with { To = to, Cc = cc },
            Parts = Array.AsReadOnly(parts), Attachments = Array.AsReadOnly(attachments), Bcc = bcc }, incoming);

        IReadOnlyList<string> Recipients(IReadOnlyList<string>? source)
        {
            if (source is null) throw new InvalidDataException("Message recipients are unavailable.");
            var count = source.Count;
            if (count < 0 || count > MaximumGenericBlobReferences) throw GenericRetirementLimit();
            var copy = new string[count];
            for (var index = 0; index < count; index++) { var value = source[index]; Text(value, true); copy[index] = value; }
            if (source.Count != count) throw new InvalidDataException("Message recipient collections changed during capture.");
            return Array.AsReadOnly(copy);
        }

        void Text(string? value, bool required = false)
        {
            token.ThrowIfCancellationRequested();
            if (value is null)
            {
                if (required) throw new InvalidDataException("A message reference field is unavailable.");
                return;
            }
            if (value.Length > 4096 || value.Length > MaximumGenericBlobTextBytes - characters) throw GenericRetirementLimit();
            characters += value.Length;
            for (var index = 0; index < value.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (char.IsLowSurrogate(value[index]) || char.IsHighSurrogate(value[index]) &&
                    (++index >= value.Length || !char.IsLowSurrogate(value[index])))
                    throw new InvalidDataException("A message reference field contains invalid Unicode.");
            }
        }
    }

    private static InvalidDataException GenericRetirementLimit() =>
        new("Message replacement is held because complete blob reference evidence exceeds its limits.");

    private static async Task CaptureGenericBlobRetirementAsync(SqliteConnection connection, SqliteTransaction transaction,
        GenericBlobReplacement replacement, string messageId, string? newStorageKey, bool preserveUnspecifiedRaw,
        string incomingAttachmentsJson, string? attachmentId, CancellationToken token, bool inspectOnly = false)
    {
        token.ThrowIfCancellationRequested();
        ValidateGenericRetirementParameter(messageId, token);
        if (newStorageKey is not null) ValidateGenericRetirementParameter(newStorageKey, token);
        if (attachmentId is not null) ValidateGenericRetirementParameter(attachmentId, token);
        // Only internal mode selects SQL predicates. Incoming JSON is produced
        // from the same owned attachment list used for actual metadata writes.
        const string cte = """
            WITH incoming AS MATERIALIZED (
                SELECT json_extract(value,'$.id') AS id, json_extract(value,'$.storageKey') AS storage_key
                FROM json_each($incoming)
            ), reference_rows AS (
                SELECT 'RawMime' AS reference_kind,m.id AS reference_id,m.id AS message_id,m.account_id,
                    m.raw_mime_storage_key AS storage_key,NULL AS plaintext_length,NULL AS content_hash,c.creation_token
                FROM messages m LEFT JOIN local_import_message_creations c ON c.message_id=m.id
                WHERE m.id IS $message AND $mode IN ('Raw','Message') AND m.raw_mime_storage_key IS NOT NULL
                    AND NOT ($preserve=1 AND $newKey IS NULL) AND m.raw_mime_storage_key IS NOT $newKey
                UNION ALL
                SELECT 'Attachment',a.id,a.message_id,m.account_id,a.storage_key,a.size_bytes,a.content_hash,c.creation_token
                FROM attachments a LEFT JOIN messages m ON m.id=a.message_id
                LEFT JOIN local_import_message_creations c ON c.message_id=a.message_id
                LEFT JOIN incoming i ON i.id=a.id
                WHERE a.message_id IS $message AND (($mode='Attachment' AND a.id IS $attachment AND a.storage_key IS NOT $newKey)
                    OR ($mode='Message' AND (i.id IS NULL OR a.storage_key IS NOT i.storage_key)))
                UNION ALL
                SELECT 'MimePart',CAST(p.id AS TEXT),p.message_id,m.account_id,p.storage_key,p.size_bytes,NULL,c.creation_token
                FROM mime_parts p LEFT JOIN messages m ON m.id=p.message_id
                LEFT JOIN local_import_message_creations c ON c.message_id=p.message_id
                WHERE p.message_id IS $message AND $mode='Message'
            )
            """;
        var inspection = cte + """
            , bounded AS (SELECT * FROM reference_rows LIMIT $scan)
            SELECT COUNT(*), COALESCE(SUM(
                COALESCE(length(CAST(reference_id AS BLOB)),0)+COALESCE(length(CAST(message_id AS BLOB)),0)
                +COALESCE(length(CAST(account_id AS BLOB)),0)+COALESCE(length(CAST(storage_key AS BLOB)),0)
                +COALESCE(length(CAST(content_hash AS BLOB)),0)+COALESCE(length(CAST(creation_token AS BLOB)),0)),0),
                COALESCE(SUM(CASE WHEN typeof(reference_id)!='text' OR typeof(message_id)!='text'
                    OR typeof(account_id) NOT IN ('null','text') OR typeof(storage_key)!='text'
                    OR typeof(content_hash) NOT IN ('null','text') OR typeof(creation_token) NOT IN ('null','text')
                    OR typeof(plaintext_length) NOT IN ('null','integer') OR plaintext_length<0
                    OR length(CAST(reference_id AS BLOB))>$field OR length(CAST(message_id AS BLOB))>$field
                    OR length(CAST(account_id AS BLOB))>$field OR length(CAST(storage_key AS BLOB))>$field
                    OR length(CAST(content_hash AS BLOB))>$field OR length(CAST(creation_token AS BLOB))>$field
                    THEN 1 ELSE 0 END),0) FROM bounded;
            """;
        long count;
        {
            var command = CreateCommand(connection, inspection, transaction);
            await using var profilePhysical1 = RetainProfileSqlResource(command);
            try
            {
                Bind(command); AddParameter(command, "$scan", MaximumGenericBlobReferences + 1);
                AddParameter(command, "$field", MaximumGenericBlobFieldBytes);
                var reader = await AcquireProfileSqlPhysicalResourceAsync(async () => await command.ExecuteReaderAsync(token));
                await using var profilePhysical2 = RetainProfileSqlResource(reader);
                try
                {
                    if (!await reader.ReadAsync(token)) throw new InvalidDataException("Blob retirement admission is unavailable.");
                    count = reader.GetInt64(0);
                    if (count > MaximumGenericBlobReferences || reader.GetInt64(1) > MaximumGenericBlobTextBytes || reader.GetInt64(2) != 0)
                        throw GenericRetirementLimit();

                }
                catch (Exception profileBodyFailure)
                {profilePhysical2.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
            }
            catch (Exception profileBodyFailure)
            {profilePhysical1.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (inspectOnly || count == 0) return;
        {
            var command = CreateCommand(connection, cte + """
            INSERT INTO generic_blob_retirement_observations
                (operation_id,reason,reference_kind,reference_id,message_id,account_id,storage_key,
                 observed_plaintext_length,observed_content_hash,observed_creation_token,captured_at_utc)
            SELECT $operation,$reason,reference_kind,reference_id,message_id,account_id,storage_key,
                plaintext_length,content_hash,creation_token,$captured FROM reference_rows;
            """, transaction);
            await using var profilePhysical3 = RetainProfileSqlResource(command);
            try
            {
                Bind(command); AddParameter(command, "$operation", Guid.NewGuid().ToString("N"));
                AddParameter(command, "$reason", replacement switch
                {
                    GenericBlobReplacement.Raw => "RawReplacement", GenericBlobReplacement.Attachment => "AttachmentReplacement", _ => "MessageReplacement"
                });
                AddParameter(command, "$captured", FormatInstant(DateTimeOffset.UtcNow));
                await command.ExecuteNonQueryAsync(token);
            }
            catch (Exception profileBodyFailure)
            {profilePhysical3.RecordBodyFailure(profileBodyFailure); ProfileMutationDomain.RecordCurrentBodyFailure(profileBodyFailure); throw; }
        }
        if (await ScalarAsync<long>(connection, "SELECT changes();", token, transaction) != count)
            throw new InvalidDataException("Blob retirement capture did not retain its complete admitted references.");

        void Bind(SqliteCommand command)
        {
            AddParameter(command, "$incoming", incomingAttachmentsJson); AddParameter(command, "$message", messageId);
            AddParameter(command, "$mode", replacement.ToString()); AddParameter(command, "$newKey", newStorageKey);
            AddParameter(command, "$preserve", preserveUnspecifiedRaw ? 1 : 0); AddParameter(command, "$attachment", attachmentId);
        }
    }

    private static void ValidateGenericRetirementParameter(string value, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 4096) throw GenericRetirementLimit();
        for (var index = 0; index < value.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            if (char.IsLowSurrogate(value[index]) || char.IsHighSurrogate(value[index]) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index])))
                throw new InvalidDataException("A message reference parameter contains invalid Unicode.");
        }
    }

    private sealed class GenericRetirementJsonBuffer : IBufferWriter<byte>, IDisposable
    {
        private byte[] bytes = new byte[256];
        private int length;
        internal ReadOnlySpan<byte> Written => bytes.AsSpan(0, length);
        public void Advance(int count)
        {
            if (count < 0 || count > bytes.Length - length) throw GenericRetirementLimit();
            length += count;
        }
        public Memory<byte> GetMemory(int sizeHint = 0) { Ensure(sizeHint); return bytes.AsMemory(length); }
        public Span<byte> GetSpan(int sizeHint = 0) { Ensure(sizeHint); return bytes.AsSpan(length); }
        private void Ensure(int sizeHint)
        {
            if (sizeHint < 0 || Math.Max(1, sizeHint) > MaximumGenericIncomingJsonBytes - length) throw GenericRetirementLimit();
            var needed = length + Math.Max(1, sizeHint);
            if (needed <= bytes.Length) return;
            var next = new byte[Math.Min(MaximumGenericIncomingJsonBytes, Math.Max(needed, bytes.Length * 2))];
            bytes.AsSpan(0, length).CopyTo(next); CryptographicOperations.ZeroMemory(bytes); bytes = next;
        }
        public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
    }
}
