using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tapal.Core.Domain;

public enum QueuedOutboundPayloadShape
{
    Send,
    NeutralDraft,
    DirectDraft,
    TrackedSend
}

public readonly record struct QueuedOutboundPayloadInspection(
    QueuedOutboundPayloadShape Shape, bool HasBcc)
{
    public MailProviderKind? TrackedProvider { get; init; }
    public string? TrackingCorrelationId { get; init; }
    public TrackedSendPayloadWitness? TrackedWitness { get; init; }
}

/// <summary>
/// Finite, pre-deserialization admission for historical Send/SaveDraft queue JSON.
/// It never rewrites the original payload or treats a parse as provider success.
/// The caller must retain review status when admission fails.
/// </summary>
public static class QueuedOutboundPayloadAdmission
{
    private const int MaximumTokens = 100_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static QueuedOutboundPayloadShape Admit(QueuedMailOperation operation, CancellationToken cancellationToken = default)
        => Inspect(operation, cancellationToken).Shape;

    public static QueuedOutboundPayloadInspection Inspect(
        QueuedMailOperation operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (operation.Kind is not (MessageOperationKind.Send or MessageOperationKind.SaveDraft))
            throw new ArgumentException("Only queued Send and SaveDraft payloads can be admitted here.", nameof(operation));
        return InspectPayload(operation.Kind, operation.SerializedPayload, cancellationToken);
    }

    internal static QueuedOutboundPayloadInspection InspectSendPayload(string source,
        CancellationToken cancellationToken) => InspectPayload(MessageOperationKind.Send, source, cancellationToken);

    private static QueuedOutboundPayloadInspection InspectPayload(MessageOperationKind kind, string? source,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source is null) throw Invalid();
        if (source.Length > DraftRequestCapture.MaximumJsonBytes) throw Limit();

        byte[]? json = null;
        try
        {
            var length = Utf8.GetByteCount(source);
            cancellationToken.ThrowIfCancellationRequested();
            if (length > DraftRequestCapture.MaximumJsonBytes) throw Limit();
            json = new byte[length];
            Utf8.GetBytes(source.AsSpan(), json);
            cancellationToken.ThrowIfCancellationRequested();
            var scanner = new Scanner(json, cancellationToken);
            var inspection = scanner.Parse(kind);
            if (inspection.Shape != QueuedOutboundPayloadShape.TrackedSend) return inspection;
            if (inspection.TrackedProvider is not { } provider || inspection.TrackingCorrelationId is not { } correlation)
                throw Invalid();
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(json, digest);
            cancellationToken.ThrowIfCancellationRequested();
            return inspection with
            {
                TrackedWitness = new(provider, correlation, json.Length, Convert.ToHexStringLower(digest))
            };
        }
        catch (JsonException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
        catch (EncoderFallbackException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
        finally { if (json is not null) CryptographicOperations.ZeroMemory(json); }
    }

    private static InvalidOperationException Invalid() =>
        new("The queued outbound payload is malformed or uses an unsupported representation. Keep the original operation for review.");

    private static InvalidOperationException Limit() =>
        new("The queued outbound payload exceeds supported replay limits. Keep the original operation for review.");

    private ref struct Scanner
    {
        private Utf8JsonReader reader;
        private readonly CancellationToken cancellationToken;
        private int tokens;
        private int textCharacters;
        private int recipients;
        private int attachmentBytes;

        internal Scanner(ReadOnlySpan<byte> json, CancellationToken token)
        {
            reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 16 });
            cancellationToken = token;
            tokens = textCharacters = recipients = attachmentBytes = 0;
        }

        internal QueuedOutboundPayloadInspection Parse(MessageOperationKind kind)
        {
            RequireRead(JsonTokenType.StartObject);
            var direct = new MailState();
            var wrapperSeen = 0;
            var wrappedHasBcc = false;
            var trackedSeen = 0;
            var unknownRoot = false;
            var trackedHasBcc = false;
            MailProviderKind? trackedProvider = null;
            string? correlation = null;
            while (Next() != JsonTokenType.EndObject)
            {
                Require(JsonTokenType.PropertyName);
                var field = MailField();
                var wrapper = reader.ValueTextEquals("Draft"u8) ? 1 :
                    reader.ValueTextEquals("DraftsFolderProviderPath"u8) ? 2 : 0;
                var tracked = reader.ValueTextEquals("Version"u8) ? 1 :
                    reader.ValueTextEquals("ProviderKind"u8) ? 2 :
                    reader.ValueTextEquals("CorrelationId"u8) ? 4 :
                    reader.ValueTextEquals("Request"u8) ? 8 : 0;
                if (field != 0) Mark(ref direct.Seen, field);
                if (wrapper != 0) Mark(ref wrapperSeen, wrapper);
                if (tracked != 0) Mark(ref trackedSeen, tracked);
                unknownRoot |= field == 0 && wrapper == 0 && tracked == 0;
                Next();
                if (tracked == 1)
                {
                    if (reader.TokenType != JsonTokenType.Number || !reader.ValueSpan.SequenceEqual("1"u8)) throw Invalid();
                }
                else if (tracked == 2)
                {
                    ReadText(64, requireNonBlank: true);
                    trackedProvider = reader.ValueTextEquals("Gmail"u8) ? MailProviderKind.Gmail :
                        reader.ValueTextEquals("MicrosoftGraph"u8) ? MailProviderKind.MicrosoftGraph : throw Invalid();
                }
                else if (tracked == 4)
                {
                    Require(JsonTokenType.String);
                    if (reader.ValueSpan.Length > 192) throw Invalid(); // At most32 escaped scalar code units.
                    ReadText(32, requireNonBlank: true); // Share the original aggregate text budget.
                    correlation = reader.GetString();
                    if (!TrackedSendOperationPayloads.IsCanonicalCorrelation(correlation)) throw Invalid();
                }
                else if (tracked == 8) trackedHasBcc = ReadMail(strictRequest: true);
                else if (wrapper == 1) wrappedHasBcc = ReadMail();
                else if (wrapper == 2) ReadText(DraftRequestCapture.MaximumReferenceCharacters, requireNonBlank: true);
                else if (field != 0) ReadMailField(field, ref direct);
                else SkipUnknown();
            }
            if (Read()) throw Invalid();
            if (trackedSeen != 0)
            {
                if (trackedSeen != 15 || unknownRoot || direct.Seen != 0 || wrapperSeen != 0 ||
                    kind != MessageOperationKind.Send) throw Invalid();
                return new(QueuedOutboundPayloadShape.TrackedSend, trackedHasBcc)
                    { TrackedProvider = trackedProvider, TrackingCorrelationId = correlation };
            }
            if (kind == MessageOperationKind.Send)
            {
                if (wrapperSeen != 0) throw Invalid();
                RequireMail(direct);
                return new(QueuedOutboundPayloadShape.Send, direct.HasBcc);
            }
            if (wrapperSeen == 3 && direct.Seen == 0)
                return new(QueuedOutboundPayloadShape.NeutralDraft, wrappedHasBcc);
            if (wrapperSeen != 0) throw Invalid();
            RequireMail(direct);
            return new(QueuedOutboundPayloadShape.DirectDraft, direct.HasBcc);
        }

        private bool ReadMail(bool strictRequest = false)
        {
            Require(JsonTokenType.StartObject);
            var state = new MailState();
            while (Next() != JsonTokenType.EndObject)
            {
                Require(JsonTokenType.PropertyName);
                var field = MailField();
                Mark(ref state.Seen, field);
                Next();
                if (field != 0) ReadMailField(field, ref state, strictRequest);
                else if (strictRequest) throw Invalid();
                else SkipUnknown();
            }
            RequireMail(state);
            return state.HasBcc;
        }

        private int MailField() =>
            reader.ValueTextEquals("From"u8) ? 1 : reader.ValueTextEquals("To"u8) ? 2 :
            reader.ValueTextEquals("Cc"u8) ? 4 : reader.ValueTextEquals("Bcc"u8) ? 8 :
            reader.ValueTextEquals("Subject"u8) ? 16 : reader.ValueTextEquals("PlainTextBody"u8) ? 32 :
            reader.ValueTextEquals("HtmlBody"u8) ? 64 : reader.ValueTextEquals("Attachments"u8) ? 128 :
            reader.ValueTextEquals("ClientOperationId"u8) ? 256 : 0;

        private void ReadMailField(int field, ref MailState state, bool strictRequest = false)
        {
            switch (field)
            {
                case 1 or 16: ReadText(DraftRequestCapture.MaximumOrdinaryCharacters); break;
                case 2 or 4: ReadAddresses(); break;
                case 8: state.HasBcc = ReadAddresses(); break;
                case 32: ReadText(DraftRequestCapture.MaximumTextCharacters); break;
                case 64: ReadOptionalText(DraftRequestCapture.MaximumTextCharacters); break;
                case 128: ReadAttachments(strictRequest); break;
                case 256: ReadOptionalText(DraftRequestCapture.MaximumOrdinaryCharacters); break;
                default: throw Invalid();
            }
        }

        private bool ReadAddresses()
        {
            Require(JsonTokenType.StartArray);
            var any = false;
            while (Next() != JsonTokenType.EndArray)
            {
                if (++recipients > DraftRequestCapture.MaximumRecipients) throw Limit();
                ReadText(DraftRequestCapture.MaximumReferenceCharacters);
                any = true;
            }
            return any;
        }

        private void ReadAttachments(bool strictRequest = false)
        {
            Require(JsonTokenType.StartArray);
            var count = 0;
            while (Next() != JsonTokenType.EndArray)
            {
                if (++count > DraftRequestCapture.MaximumAttachments) throw Limit();
                Require(JsonTokenType.StartObject);
                var seen = 0;
                while (Next() != JsonTokenType.EndObject)
                {
                    Require(JsonTokenType.PropertyName);
                    var field = reader.ValueTextEquals("FileName"u8) ? 1 :
                        reader.ValueTextEquals("ContentType"u8) ? 2 :
                        reader.ValueTextEquals("Content"u8) ? 4 :
                        reader.ValueTextEquals("Id"u8) ? 8 : 0;
                    Mark(ref seen, field);
                    Next();
                    if (field == 1) ReadText(DraftRequestCapture.MaximumReferenceCharacters);
                    else if (field == 2) ReadText(DraftRequestCapture.MaximumReferenceCharacters, requireNonBlank: true);
                    else if (field == 4) ReadBase64();
                    else if (field == 8 && !strictRequest) ReadOptionalText(DraftRequestCapture.MaximumReferenceCharacters);
                    else if (strictRequest) throw Invalid();
                    else SkipUnknown();
                }
                if ((seen & 7) != 7) throw Invalid();
            }
        }

        private void ReadOptionalText(int maximum)
        {
            if (reader.TokenType != JsonTokenType.Null) ReadText(maximum);
        }

        private void ReadText(int maximum, bool requireNonBlank = false)
        {
            Require(JsonTokenType.String);
            maximum = Math.Min(maximum, DraftRequestCapture.MaximumTextCharacters - textCharacters);
            var chars = new char[Math.Min(reader.ValueSpan.Length, maximum)];
            try
            {
                int count;
                try { count = reader.CopyString(chars.AsSpan()); }
                catch (ArgumentException) { cancellationToken.ThrowIfCancellationRequested(); throw Limit(); }
                catch (InvalidOperationException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
                cancellationToken.ThrowIfCancellationRequested();
                ValidateScalar(chars.AsSpan(0, count));
                if (requireNonBlank && chars.AsSpan(0, count).Trim().IsEmpty) throw Invalid();
                textCharacters += count;
            }
            finally { Array.Clear(chars); }
        }

        private void ReadBase64()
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
                    int length;
                    try { length = reader.CopyString(scratch.AsSpan()); }
                    catch (ArgumentException) { cancellationToken.ThrowIfCancellationRequested(); throw Limit(); }
                    catch (InvalidOperationException) { cancellationToken.ThrowIfCancellationRequested(); throw Invalid(); }
                    encoded = scratch.AsSpan(0, length);
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (encoded.Length > maximumEncoded) throw Limit();
                if ((encoded.Length & 3) != 0) throw Invalid();
                var padding = encoded.Length == 0 ? 0 : encoded[^1] == '=' ?
                    encoded.Length > 1 && encoded[^2] == '=' ? 2 : 1 : 0;
                for (var index = 0; index < encoded.Length - padding; index++)
                {
                    if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                    if (Base64Digit(encoded[index]) < 0) throw Invalid();
                }
                if (padding == 1 && (Base64Digit(encoded[^2]) & 3) != 0 ||
                    padding == 2 && (Base64Digit(encoded[^3]) & 15) != 0) throw Invalid();
                var lengthBytes = encoded.Length / 4 * 3 - padding;
                if (lengthBytes > DraftRequestCapture.MaximumAttachmentBytes ||
                    lengthBytes > DraftRequestCapture.MaximumAggregateAttachmentBytes - attachmentBytes) throw Limit();
                attachmentBytes += lengthBytes;
            }
            finally { if (scratch is not null) CryptographicOperations.ZeroMemory(scratch); }
        }

        private void ValidateScalar(ReadOnlySpan<char> value)
        {
            for (var index = 0; index < value.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (char.IsLowSurrogate(value[index])) throw Invalid();
                if (char.IsHighSurrogate(value[index]) &&
                    (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Invalid();
            }
        }

        // Utf8JsonReader may replace an isolated escaped surrogate while
        // unescaping a string. Keep malformed escapes out of every field,
        // including unknown fields skipped by the generated DTO deserializer.
        private void ValidateEscapedUnicode(ReadOnlySpan<byte> value)
        {
            for (var index = 0; index < value.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (value[index] != (byte)'\\') continue;
                if (++index >= value.Length) throw Invalid();
                if (value[index] != (byte)'u') continue;
                if (index + 4 >= value.Length) throw Invalid();
                var scalar = Hex4(value.Slice(index + 1, 4));
                index += 4;
                if (scalar is >= 0xDC00 and <= 0xDFFF) throw Invalid();
                if (scalar is not (>= 0xD800 and <= 0xDBFF)) continue;
                if (index + 6 >= value.Length || value[index + 1] != (byte)'\\' ||
                    value[index + 2] != (byte)'u' ||
                    Hex4(value.Slice(index + 3, 4)) is not (>= 0xDC00 and <= 0xDFFF))
                    throw Invalid();
                index += 6;
            }
        }

        private static int Hex4(ReadOnlySpan<byte> digits)
        {
            var result = 0;
            foreach (var digit in digits)
            {
                var value = digit switch
                {
                    >= (byte)'0' and <= (byte)'9' => digit - (byte)'0',
                    >= (byte)'a' and <= (byte)'f' => digit - (byte)'a' + 10,
                    >= (byte)'A' and <= (byte)'F' => digit - (byte)'A' + 10,
                    _ => -1
                };
                if (value < 0) throw Invalid();
                result = result * 16 + value;
            }
            return result;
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
                var type = Next();
                if (type is JsonTokenType.StartObject or JsonTokenType.StartArray) depth++;
                else if (type is JsonTokenType.EndObject or JsonTokenType.EndArray) depth--;
            }
        }

        private bool Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.Read()) return false;
            if (++tokens > MaximumTokens) throw Limit();
            if ((reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) && reader.ValueIsEscaped)
                ValidateEscapedUnicode(reader.ValueSpan);
            return true;
        }

        private JsonTokenType Next()
        {
            if (!Read()) throw Invalid();
            return reader.TokenType;
        }

        private void RequireRead(JsonTokenType kind) { Next(); Require(kind); }
        private void Require(JsonTokenType kind) { if (reader.TokenType != kind) throw Invalid(); }
        private static void Mark(ref int seen, int field)
        {
            if (field != 0 && (seen & field) != 0) throw Invalid();
            seen |= field;
        }
        private static void RequireMail(MailState state)
        {
            const int required = 1 | 2 | 4 | 8 | 16 | 32 | 128;
            if ((state.Seen & required) != required) throw Invalid();
        }

        private struct MailState { internal int Seen; internal bool HasBcc; }
    }
}
