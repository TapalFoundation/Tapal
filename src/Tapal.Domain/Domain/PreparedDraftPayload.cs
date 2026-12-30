using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tapal.Core.Domain;

/// <summary>
/// A single-consumer, read-only decoding of an original prepared SaveDraft intent.
/// The payload is not rewritten or submitted. Attachment arrays exposed through
/// Payload belong to this owner and are cleared on disposal; callers must not
/// retain the payload or its arrays after disposal.
/// </summary>
public sealed class PreparedDraftPayload : IDisposable
{
    private const int MaximumTokens = 100_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly SaveDraftOperation payload;
    private readonly byte[]?[] attachmentBuffers;
    private bool disposed;

    private PreparedDraftPayload(
        QueuedMailOperation operation,
        string draftFolderId,
        SaveDraftOperation payload,
        byte[]?[] attachmentBuffers)
    {
        Operation = operation;
        DraftFolderId = draftFolderId;
        this.payload = payload;
        this.attachmentBuffers = attachmentBuffers;
    }

    public QueuedMailOperation Operation { get; }
    public string DraftFolderId { get; }

    public SaveDraftOperation Payload
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return payload;
        }
    }

    public static PreparedDraftPayload Decode(
        QueuedMailOperation operation,
        string draftFolderId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        cancellationToken.ThrowIfCancellationRequested();
        ValidateIdentity(operation.Id, cancellationToken);
        ValidateIdentity(operation.AccountId, cancellationToken);
        ValidateIdentity(operation.MessageId, cancellationToken);
        ValidateIdentity(draftFolderId, cancellationToken);
        if (operation.Kind != MessageOperationKind.SaveDraft) throw Invalid();

        // The shared admission rejects ambiguous shapes, duplicate known fields,
        // malformed escaped scalars and excessive JSON before decoded allocation.
        if (QueuedOutboundPayloadAdmission.Admit(operation, cancellationToken) !=
            QueuedOutboundPayloadShape.NeutralDraft) throw Invalid();

        var source = operation.SerializedPayload;
        byte[]? json = null;
        var attachments = new byte[]?[DraftRequestCapture.MaximumAttachments];
        var transferred = false;
        try
        {
            var length = Utf8.GetByteCount(source);
            cancellationToken.ThrowIfCancellationRequested();
            if (length > DraftRequestCapture.MaximumJsonBytes) throw Limit();
            json = new byte[length];
            Utf8.GetBytes(source.AsSpan(), json);
            cancellationToken.ThrowIfCancellationRequested();
            var reader = new DraftReader(json, attachments, cancellationToken);
            var payload = reader.Parse();
            cancellationToken.ThrowIfCancellationRequested();
            var result = new PreparedDraftPayload(operation, draftFolderId, payload, attachments);
            transferred = true;
            return result;
        }
        catch (JsonException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
        catch (EncoderFallbackException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
        finally
        {
            if (json is not null) CryptographicOperations.ZeroMemory(json);
            if (!transferred) Clear(attachments);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear(attachmentBuffers);
    }

    private static void Clear(byte[]?[] buffers)
    {
        foreach (var bytes in buffers)
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
    }

    private static void ValidateIdentity(string? value, CancellationToken token)
    {
        if (value is null) throw Invalid();
        if (value.Length > DraftRequestCapture.MaximumReferenceCharacters) throw Limit();
        if (string.IsNullOrWhiteSpace(value)) throw Invalid();
        ValidateScalar(value, token, rejectControls: true);
    }

    private static void ValidateScalar(ReadOnlySpan<char> value, CancellationToken token, bool rejectControls = false)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var current = value[index];
            if (rejectControls && char.IsControl(current) || char.IsLowSurrogate(current)) throw Invalid();
            if (char.IsHighSurrogate(current) &&
                (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Invalid();
        }
    }

    private static InvalidOperationException Invalid() =>
        new("The prepared draft payload is malformed or unsupported. Keep the original intent for review.");

    private static InvalidOperationException Limit() =>
        new("The prepared draft exceeds supported review limits. Keep the original intent for review.");

    private ref struct DraftReader
    {
        private Utf8JsonReader reader;
        private readonly byte[]?[] attachmentBuffers;
        private readonly CancellationToken token;
        private int tokens;
        private int textCharacters;
        private int recipients;
        private int attachmentBytes;

        internal DraftReader(ReadOnlySpan<byte> json, byte[]?[] buffers, CancellationToken cancellationToken)
        {
            reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
            attachmentBuffers = buffers;
            token = cancellationToken;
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
                var field = reader.ValueTextEquals("Draft"u8) ? 1 :
                    reader.ValueTextEquals("DraftsFolderProviderPath"u8) ? 2 : 0;
                Mark(ref seen, field);
                Next();
                if (field == 1) draft = ReadDraft();
                else if (field == 2) path = Text(DraftRequestCapture.MaximumReferenceCharacters);
                else SkipUnknown();
            }
            if (seen != 3 || draft is null || string.IsNullOrWhiteSpace(path)) throw Invalid();
            if (Read()) throw Invalid();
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
                    case 1: from = Text(DraftRequestCapture.MaximumOrdinaryCharacters); break;
                    case 2: to = Addresses(); break;
                    case 4: cc = Addresses(); break;
                    case 8: bcc = Addresses(); break;
                    case 16: subject = Text(DraftRequestCapture.MaximumOrdinaryCharacters); break;
                    case 32: plain = Text(DraftRequestCapture.MaximumTextCharacters); break;
                    case 64: html = OptionalText(DraftRequestCapture.MaximumTextCharacters); break;
                    case 128: attachments = Attachments(); break;
                    case 256: clientId = OptionalText(DraftRequestCapture.MaximumOrdinaryCharacters); break;
                    default: SkipUnknown(); break;
                }
            }
            const int required = 1 | 2 | 4 | 8 | 16 | 32 | 128;
            if ((seen & required) != required || from is null || subject is null || plain is null ||
                to is null || cc is null || bcc is null || attachments is null) throw Invalid();
            return new(from, to, cc, bcc, subject, plain, html, attachments, clientId);
        }

        private IReadOnlyList<string> Addresses()
        {
            Require(JsonTokenType.StartArray);
            var result = new List<string>();
            while (Next() != JsonTokenType.EndArray)
            {
                if (++recipients > DraftRequestCapture.MaximumRecipients) throw Limit();
                result.Add(Text(DraftRequestCapture.MaximumReferenceCharacters));
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private IReadOnlyList<RemoteAttachment> Attachments()
        {
            Require(JsonTokenType.StartArray);
            var result = new List<RemoteAttachment>();
            while (Next() != JsonTokenType.EndArray)
            {
                if (result.Count >= DraftRequestCapture.MaximumAttachments) throw Limit();
                Require(JsonTokenType.StartObject);
                string? name = null, mediaType = null;
                byte[]? content = null;
                var seen = 0;
                while (Next() != JsonTokenType.EndObject)
                {
                    Require(JsonTokenType.PropertyName);
                    var field = reader.ValueTextEquals("FileName"u8) ? 1 :
                        reader.ValueTextEquals("ContentType"u8) ? 2 :
                        reader.ValueTextEquals("Content"u8) ? 4 : 0;
                    Mark(ref seen, field);
                    Next();
                    if (field == 1) name = Text(DraftRequestCapture.MaximumReferenceCharacters);
                    else if (field == 2) mediaType = Text(DraftRequestCapture.MaximumReferenceCharacters);
                    else if (field == 4) content = Content(result.Count);
                    else SkipUnknown();
                }
                if (seen != 7 || name is null || string.IsNullOrWhiteSpace(mediaType) || content is null)
                    throw Invalid();
                result.Add(new(name, mediaType, content));
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private string? OptionalText(int maximum) => reader.TokenType == JsonTokenType.Null ? null : Text(maximum);

        private string Text(int maximum)
        {
            Require(JsonTokenType.String);
            maximum = Math.Min(maximum, DraftRequestCapture.MaximumTextCharacters - textCharacters);
            var chars = new char[Math.Min(reader.ValueSpan.Length, maximum)];
            try
            {
                int count;
                try { count = reader.CopyString(chars.AsSpan()); }
                catch (ArgumentException) { token.ThrowIfCancellationRequested(); throw Limit(); }
                catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); throw Invalid(); }
                token.ThrowIfCancellationRequested();
                var value = new string(chars, 0, count);
                ValidateScalar(value, token);
                textCharacters += count;
                return value;
            }
            finally { Array.Clear(chars); }
        }

        private byte[] Content(int index)
        {
            Require(JsonTokenType.String);
            const int maximumEncoded = ((DraftRequestCapture.MaximumAttachmentBytes + 2) / 3) * 4;
            byte[]? scratch = null;
            try
            {
                ReadOnlySpan<byte> encoded = reader.ValueSpan;
                if (reader.ValueIsEscaped)
                {
                    scratch = new byte[Math.Min(encoded.Length, maximumEncoded)];
                    int count;
                    try { count = reader.CopyString(scratch.AsSpan()); }
                    catch (ArgumentException) { token.ThrowIfCancellationRequested(); throw Limit(); }
                    catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); throw Invalid(); }
                    encoded = scratch.AsSpan(0, count);
                }
                token.ThrowIfCancellationRequested();
                if (encoded.Length > maximumEncoded) throw Limit();
                if ((encoded.Length & 3) != 0) throw Invalid();
                var padding = encoded.Length == 0 ? 0 : encoded[^1] == '=' ?
                    encoded.Length > 1 && encoded[^2] == '=' ? 2 : 1 : 0;
                for (var offset = 0; offset < encoded.Length - padding; offset++)
                {
                    if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (Base64Digit(encoded[offset]) < 0) throw Invalid();
                }
                if (padding == 1 && (Base64Digit(encoded[^2]) & 3) != 0 ||
                    padding == 2 && (Base64Digit(encoded[^3]) & 15) != 0) throw Invalid();
                var length = encoded.Length / 4 * 3 - padding;
                if (length > DraftRequestCapture.MaximumAttachmentBytes ||
                    length > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes) throw Limit();
                attachmentBytes += length;
                var bytes = new byte[length];
                attachmentBuffers[index] = bytes;
                if (Base64.DecodeFromUtf8(encoded, bytes, out var consumed, out var written) != OperationStatus.Done ||
                    consumed != encoded.Length || written != length) throw Invalid();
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
            var depth = 1;
            while (depth != 0)
            {
                var kind = Next();
                if (kind is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                else if (kind is JsonTokenType.EndObject or JsonTokenType.EndArray) depth--;
            }
        }

        private static void Mark(ref int seen, int field)
        {
            if (field != 0 && (seen & field) != 0) throw Invalid();
            seen |= field;
        }

        private bool Read()
        {
            token.ThrowIfCancellationRequested();
            if (!reader.Read()) return false;
            if (++tokens > MaximumTokens) throw Limit();
            return true;
        }

        private JsonTokenType Next() { if (!Read()) throw Invalid(); return reader.TokenType; }
        private void RequireRead(JsonTokenType kind) { Next(); Require(kind); }
        private void Require(JsonTokenType kind) { if (reader.TokenType != kind) throw Invalid(); }
    }
}
