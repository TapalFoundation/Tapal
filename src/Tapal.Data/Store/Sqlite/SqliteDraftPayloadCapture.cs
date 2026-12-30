using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tapal.Core.Domain;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private const int DraftMaximumJsonBytes = 64 * 1024 * 1024;
    private const int DraftMaximumTextCharacters = 4 * 1024 * 1024;
    private const int DraftMaximumAttachmentBytes = 25 * 1024 * 1024;
    private const int DraftMaximumAggregateAttachmentBytes = 32 * 1024 * 1024;
    private const int DraftMaximumAttachments = 256;
    private const int DraftMaximumRecipients = 1024;
    private const int DraftMaximumReferenceCharacters = 4096;
    private const int DraftMaximumOrdinaryCharacters = 65536;
    private const int DraftMaximumTokens = 100_000;

    // Single-consumer bytes owned by this command only. The original immutable
    // JSON remains the exact queue payload; it is not reconstructed from the DTO.
    private sealed class OwnedDraftPayload(QueuedMailOperation operation, string folderId,
        SaveDraftOperation payload, byte[][] buffers) : IDisposable
    {
        internal QueuedMailOperation Operation { get; } = operation;
        internal string FolderId { get; } = folderId;
        internal SaveDraftOperation Payload { get; } = payload;
        public void Dispose()
        {
            foreach (var bytes in buffers)
                if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static OwnedDraftPayload CaptureDraftPayload(QueuedMailOperation operation,
        string draftFolderId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        Identity(operation.Id); Identity(operation.AccountId); Identity(operation.MessageId); Identity(draftFolderId);
        ValidateFreshMessageOperation(operation, cancellationToken);
        if (operation.Kind != MessageOperationKind.SaveDraft) throw InvalidDraftPayload();
        var serialized = operation.SerializedPayload;
        if (serialized is null) throw InvalidDraftPayload();
        // A character cap precedes the bounded framework encoding scan. No hard
        // CPU deadline or total-heap bound is asserted for that scan.
        if (serialized.Length > DraftMaximumJsonBytes) throw DraftPayloadLimit();
        byte[]? json = null;
        var attachments = new byte[DraftMaximumAttachments][];
        var transferred = false;
        try
        {
            var encoding = new UTF8Encoding(false, true);
            var encodedLength = encoding.GetByteCount(serialized);
            cancellationToken.ThrowIfCancellationRequested();
            if (encodedLength > DraftMaximumJsonBytes) throw DraftPayloadLimit();
            json = new byte[encodedLength];
            encoding.GetBytes(serialized.AsSpan(), json);
            cancellationToken.ThrowIfCancellationRequested();
            var parser = new DraftPayloadReader(json, attachments, cancellationToken);
            var payload = parser.Parse();
            cancellationToken.ThrowIfCancellationRequested();
            var result = new OwnedDraftPayload(operation, draftFolderId, payload, attachments);
            transferred = true;
            return result;
        }
        catch (JsonException) { cancellationToken.ThrowIfCancellationRequested(); throw InvalidDraftPayload(); }
        catch (EncoderFallbackException) { cancellationToken.ThrowIfCancellationRequested(); throw InvalidDraftPayload(); }
        finally
        {
            if (json is not null) CryptographicOperations.ZeroMemory(json);
            if (!transferred)
                foreach (var bytes in attachments)
                    if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }

        void Identity(string? value)
        {
            if (value is null) throw InvalidDraftPayload();
            if (value.Length > DraftMaximumReferenceCharacters) throw DraftPayloadLimit();
            if (string.IsNullOrWhiteSpace(value)) throw InvalidDraftPayload();
            ValidateDraftScalar(value, cancellationToken, rejectControls: true);
        }
    }

    private static void ValidateDraftScalar(string value, CancellationToken token, bool rejectControls = false)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var current = value[index];
            if (rejectControls && char.IsControl(current) || char.IsLowSurrogate(current)) throw InvalidDraftPayload();
            if (char.IsHighSurrogate(current) && (++index >= value.Length || !char.IsLowSurrogate(value[index])))
                throw InvalidDraftPayload();
        }
    }

    private static InvalidOperationException InvalidDraftPayload() =>
        new("The draft payload is malformed or uses an unsupported representation. No draft was saved.");
    private static InvalidOperationException DraftPayloadLimit() =>
        new("The complete draft exceeds the local payload limits. No draft was saved.");

    private ref struct DraftPayloadReader
    {
        private Utf8JsonReader reader;
        private readonly byte[][] attachmentBuffers;
        private readonly CancellationToken token;
        private int tokens, textCharacters, recipients, attachmentBytes;

        internal DraftPayloadReader(ReadOnlySpan<byte> json, byte[][] buffers, CancellationToken cancellationToken)
        {
            reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
            attachmentBuffers = buffers; token = cancellationToken;
            tokens = textCharacters = recipients = attachmentBytes = 0;
        }

        internal SaveDraftOperation Parse()
        {
            RequireRead(JsonTokenType.StartObject);
            SendMailRequest? draft = null;
            string? path = null;
            var seen = 0;
            while (Next() != JsonTokenType.EndObject)
            {
                Require(JsonTokenType.PropertyName);
                var field = reader.ValueTextEquals("Draft"u8) ? 1 : reader.ValueTextEquals("DraftsFolderProviderPath"u8) ? 2 : 0;
                Mark(ref seen, field);
                Next();
                if (field == 1) draft = ReadDraft();
                else if (field == 2) path = Text(DraftMaximumReferenceCharacters);
                else SkipUnknown();
            }
            if (seen != 3 || draft is null || string.IsNullOrWhiteSpace(path)) throw InvalidDraftPayload();
            if (Read()) throw InvalidDraftPayload();
            return new(draft, path);
        }

        private SendMailRequest ReadDraft()
        {
            Require(JsonTokenType.StartObject);
            string? from = null, subject = null, plain = null, html = null, clientId = null;
            IReadOnlyList<string>? to = null, cc = null, bcc = null;
            IReadOnlyList<RemoteAttachment>? attachments = null;
            var seen = 0;
            while (Next() != JsonTokenType.EndObject)
            {
                Require(JsonTokenType.PropertyName);
                var field = reader.ValueTextEquals("From"u8) ? 1 : reader.ValueTextEquals("To"u8) ? 2 :
                    reader.ValueTextEquals("Cc"u8) ? 4 : reader.ValueTextEquals("Bcc"u8) ? 8 :
                    reader.ValueTextEquals("Subject"u8) ? 16 : reader.ValueTextEquals("PlainTextBody"u8) ? 32 :
                    reader.ValueTextEquals("HtmlBody"u8) ? 64 : reader.ValueTextEquals("Attachments"u8) ? 128 :
                    reader.ValueTextEquals("ClientOperationId"u8) ? 256 : 0;
                Mark(ref seen, field);
                Next();
                switch (field)
                {
                    case 1: from = Text(DraftMaximumOrdinaryCharacters); break;
                    case 2: to = Addresses(); break;
                    case 4: cc = Addresses(); break;
                    case 8: bcc = Addresses(); break;
                    case 16: subject = Text(DraftMaximumOrdinaryCharacters); break;
                    case 32: plain = Text(DraftMaximumTextCharacters); break;
                    case 64: html = OptionalText(DraftMaximumTextCharacters); break;
                    case 128: attachments = Attachments(); break;
                    case 256: clientId = OptionalText(DraftMaximumOrdinaryCharacters); break;
                    default: SkipUnknown(); break;
                }
            }
            const int required = 1 | 2 | 4 | 8 | 16 | 32 | 128;
            if ((seen & required) != required || from is null || subject is null || plain is null ||
                to is null || cc is null || bcc is null || attachments is null) throw InvalidDraftPayload();
            return new(from, to, cc, bcc, subject, plain, html, attachments, clientId);
        }

        private IReadOnlyList<string> Addresses()
        {
            Require(JsonTokenType.StartArray);
            var result = new List<string>();
            while (Next() != JsonTokenType.EndArray)
            {
                if (++recipients > DraftMaximumRecipients) throw DraftPayloadLimit();
                result.Add(Text(DraftMaximumReferenceCharacters));
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private IReadOnlyList<RemoteAttachment> Attachments()
        {
            Require(JsonTokenType.StartArray);
            var result = new List<RemoteAttachment>();
            while (Next() != JsonTokenType.EndArray)
            {
                if (result.Count >= DraftMaximumAttachments) throw DraftPayloadLimit();
                Require(JsonTokenType.StartObject);
                string? name = null, mediaType = null;
                byte[]? content = null;
                var seen = 0;
                while (Next() != JsonTokenType.EndObject)
                {
                    Require(JsonTokenType.PropertyName);
                    var field = reader.ValueTextEquals("FileName"u8) ? 1 : reader.ValueTextEquals("ContentType"u8) ? 2 :
                        reader.ValueTextEquals("Content"u8) ? 4 : 0;
                    Mark(ref seen, field);
                    Next();
                    if (field == 1) name = Text(DraftMaximumReferenceCharacters);
                    else if (field == 2) mediaType = Text(DraftMaximumReferenceCharacters);
                    else if (field == 4) content = Content(result.Count);
                    else SkipUnknown();
                }
                if (seen != 7 || name is null || string.IsNullOrWhiteSpace(mediaType) || content is null) throw InvalidDraftPayload();
                // Publication uses a fixed ordinal leaf; original filenames are
                // bounded metadata and never enter a filesystem path.
                result.Add(new(name, mediaType, content));
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private string? OptionalText(int maximum) => reader.TokenType == JsonTokenType.Null ? null : Text(maximum);

        private string Text(int maximum)
        {
            Require(JsonTokenType.String);
            maximum = Math.Min(maximum, DraftMaximumTextCharacters - textCharacters);
            // For contiguous UTF8 JSON, decoded UTF16 length cannot exceed raw
            // token byte length. Capacity is bounded before any decoded string.
            var chars = new char[Math.Min(reader.ValueSpan.Length, maximum)];
            try
            {
                int count;
                try { count = reader.CopyString(chars.AsSpan()); }
                catch (ArgumentException) { token.ThrowIfCancellationRequested(); throw DraftPayloadLimit(); }
                catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); throw InvalidDraftPayload(); }
                token.ThrowIfCancellationRequested();
                var value = new string(chars, 0, count);
                ValidateDraftScalar(value, token);
                textCharacters += count;
                return value;
            }
            finally { Array.Clear(chars); }
        }

        private byte[] Content(int index)
        {
            Require(JsonTokenType.String);
            const int maximumBase64Characters = ((DraftMaximumAttachmentBytes + 2) / 3) * 4;
            byte[]? scratch = null;
            try
            {
                ReadOnlySpan<byte> encoded = reader.ValueSpan;
                if (reader.ValueIsEscaped)
                {
                    scratch = new byte[Math.Min(encoded.Length, maximumBase64Characters)];
                    int count;
                    try { count = reader.CopyString(scratch.AsSpan()); }
                    catch (ArgumentException) { token.ThrowIfCancellationRequested(); throw DraftPayloadLimit(); }
                    catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); throw InvalidDraftPayload(); }
                    encoded = scratch.AsSpan(0, count);
                }
                token.ThrowIfCancellationRequested();
                if (encoded.Length > maximumBase64Characters) throw DraftPayloadLimit();
                if ((encoded.Length & 3) != 0) throw InvalidDraftPayload();
                var padding = encoded.Length == 0 ? 0 : encoded[^1] == '=' ? encoded.Length > 1 && encoded[^2] == '=' ? 2 : 1 : 0;
                for (var offset = 0; offset < encoded.Length - padding; offset++)
                {
                    if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (Base64Digit(encoded[offset]) < 0) throw InvalidDraftPayload();
                }
                if (padding == 1 && (Base64Digit(encoded[^2]) & 3) != 0 ||
                    padding == 2 && (Base64Digit(encoded[^3]) & 15) != 0) throw InvalidDraftPayload();
                var length = encoded.Length / 4 * 3 - padding;
                if (length > DraftMaximumAttachmentBytes || length > DraftMaximumAggregateAttachmentBytes - attachmentBytes)
                    throw DraftPayloadLimit();
                attachmentBytes += length;
                var bytes = new byte[length];
                attachmentBuffers[index] = bytes; // Register before decoding or constructing any DTO.
                if (Base64.DecodeFromUtf8(encoded, bytes, out var consumed, out var written) != OperationStatus.Done ||
                    consumed != encoded.Length || written != length) throw InvalidDraftPayload();
                token.ThrowIfCancellationRequested();
                return bytes;
            }
            finally { if (scratch is not null) CryptographicOperations.ZeroMemory(scratch); }
        }

        private static int Base64Digit(byte value) => value switch
        {
            >= (byte)'A' and <= (byte)'Z' => value - 'A',
            >= (byte)'a' and <= (byte)'z' => value - 'a' + 26,
            >= (byte)'0' and <= (byte)'9' => value - '0' + 52,
            (byte)'+' => 62, (byte)'/' => 63, _ => -1
        };

        private void SkipUnknown()
        {
            if (reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray)) return;
            var nesting = 1;
            while (nesting != 0)
            {
                var kind = Next();
                if (kind is JsonTokenType.StartObject or JsonTokenType.StartArray) nesting++;
                else if (kind is JsonTokenType.EndObject or JsonTokenType.EndArray) nesting--;
            }
        }
        private static void Mark(ref int seen, int field)
        {
            if (field != 0 && (seen & field) != 0) throw InvalidDraftPayload();
            seen |= field;
        }
        private bool Read()
        {
            token.ThrowIfCancellationRequested();
            if (!reader.Read()) return false;
            if (++tokens > DraftMaximumTokens) throw DraftPayloadLimit();
            return true;
        }
        private JsonTokenType Next() { if (!Read()) throw InvalidDraftPayload(); return reader.TokenType; }
        private void RequireRead(JsonTokenType kind) { Next(); Require(kind); }
        private void Require(JsonTokenType kind) { if (reader.TokenType != kind) throw InvalidDraftPayload(); }
    }

    private static string DraftBodyPreview(string body, CancellationToken token)
    {
        // Preserve Split(RemoveEmptyEntries).FirstOrDefault without its line array.
        var start = 0;
        while (start < body.Length && body[start] is '\r' or '\n')
        { if ((start & 4095) == 0) token.ThrowIfCancellationRequested(); start++; }
        var end = start;
        while (end < body.Length && body[end] is not ('\r' or '\n'))
        { if ((end & 4095) == 0) token.ThrowIfCancellationRequested(); end++; }
        token.ThrowIfCancellationRequested();
        return body[start..end];
    }
}
