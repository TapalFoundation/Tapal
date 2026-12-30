using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

internal sealed class McpDraftCodecException(bool limit = false) : Exception
{
    internal bool IsLimit { get; } = limit;
}

internal sealed class McpDraftCodec(CancellationToken token)
{
    internal const int MaximumBytes = 896 * 1024;
    internal const int MaximumText = 512 * 1024;
    private int characters;
    internal static bool IsProducer(string name) => name is "mail_compose" or "mail_reply" or "mail_forward" or "mail_calendar_respond";
    internal static bool IsTool(string name) => IsProducer(name) || name is "mail_draft_publish" or "mail_draft_observe";
    internal static string[] ProducerFields(string tool) => tool switch
    {
        "mail_compose" => ["accountId", "from", "to", "cc", "bcc", "subject", "body", "plainTextBody", "text", "htmlBody", "send", "queueSend"],
        "mail_reply" => ["messageId", "from", "cc", "bcc", "subject", "body", "plainTextBody", "text", "htmlBody", "send", "queueSend"],
        "mail_forward" => ["messageId", "from", "to", "cc", "bcc", "subject", "body", "plainTextBody", "text", "htmlBody", "send", "queueSend"],
        "mail_calendar_respond" => ["messageId", "attendeeEmail", "attendee", "response", "status", "mode", "send", "queueSend"],
        _ => throw new McpDraftCodecException()
    };
    private static readonly string[] IntentFieldsV1 = ["schemaVersion", "accountId", "operationId", "messageId", "folderId", "createdAt", "availableAt", "serializedPayload"];
    private static readonly string[] IntentFieldsV2 = [.. IntentFieldsV1, "creationIdentity"];
    private static readonly string[] CreationIdentityFields =
    [
        "accountId", "accountIncarnationId", "providerKind", "primaryAddress",
        "principalIssuer", "principalSubject", "principalTenantId",
        "imapWriterGeneration", "imapAuthorityDigest"
    ];

    internal IReadOnlyDictionary<string, JsonElement> Capture(string tool, IReadOnlyDictionary<string, JsonElement> arguments)
    {
        if (arguments.Count > 24) throw new McpDraftCodecException(true);
        using var output = new CappedBuffer();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = 16 }))
        {
            writer.WriteStartObject();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in arguments)
            {
                token.ThrowIfCancellationRequested();
                if (pair.Key.Length > 64 || !seen.Add(pair.Key) || seen.Count > 24) throw new McpDraftCodecException();
                writer.WritePropertyName(pair.Key); pair.Value.WriteTo(writer);
            }
            if (seen.Count != arguments.Count) throw new McpDraftCodecException();
            writer.WriteEndObject(); writer.Flush();
        }
        using var document = JsonDocument.Parse(output.Written, new JsonDocumentOptions { MaxDepth = 16 });
        var captured = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject()) captured.Add(property.Name, property.Value.Clone());
        if (IsProducer(tool))
        {
            var allowed = ProducerFields(tool);
            var recipientCount = 0;
            foreach (var pair in captured)
            {
                if (!allowed.Contains(pair.Key, StringComparer.Ordinal)) throw new McpDraftCodecException();
                if (pair.Key is "send" or "queueSend")
                {
                    if (pair.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new McpDraftCodecException();
                }
                else if (pair.Key is "to" or "cc" or "bcc")
                {
                    if (pair.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in pair.Value.EnumerateArray())
                        {
                            if (++recipientCount > 1024) throw new McpDraftCodecException(true);
                            _ = Text(item, maximum: 4096);
                        }
                    }
                    else
                    {
                        var value = Text(pair.Value, maximum: 65536);
                        var start = 0;
                        for (var index = 0; index <= value.Length; index++)
                        {
                            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
                            if (index < value.Length && value[index] is not (',' or ';' or '\r' or '\n')) continue;
                            var item = value.AsSpan(start, index - start).Trim();
                            if (!item.IsEmpty && (++recipientCount > 1024 || item.Length > 4096)) throw new McpDraftCodecException(true);
                            start = index + 1;
                        }
                    }
                }
                else _ = Text(pair.Value, identity: pair.Key is "accountId" or "messageId",
                    maximum: pair.Key is "body" or "plainTextBody" or "text" or "htmlBody" ? MaximumText : 65536);
            }
            Aliases(captured, "send", "queueSend"); Aliases(captured, "body", "plainTextBody", "text");
            Aliases(captured, "attendeeEmail", "attendee"); Aliases(captured, "response", "status", "mode");
            if (tool != "mail_compose" && !captured.ContainsKey("messageId")) throw new McpDraftCodecException();
            if (tool == "mail_calendar_respond" && !captured.ContainsKey("attendeeEmail") && !captured.ContainsKey("attendee"))
                throw new McpDraftCodecException();
        }
        else if (tool == "mail_draft_observe")
        {
            Exact(captured, "accountId", "operationId");
            _ = Text(captured["accountId"], true); _ = Text(captured["operationId"], true);
        }
        else if (tool == "mail_draft_publish") _ = ReadIntent(captured);
        else throw new McpDraftCodecException();
        return captured;
    }

    internal (QueuedMailOperation Operation, string FolderId) ReadIntent(IReadOnlyDictionary<string, JsonElement> values)
    {
        if (!values.TryGetValue("schemaVersion", out var schemaVersion) ||
            schemaVersion.ValueKind != JsonValueKind.Number ||
            !schemaVersion.TryGetInt32(out var version))
            throw new McpDraftCodecException();
        if (version == 1) Exact(values, IntentFieldsV1);
        else if (version == 2) Exact(values, IntentFieldsV2);
        else throw new McpDraftCodecException();

        var account = Text(values["accountId"], true); var operation = Text(values["operationId"], true);
        var message = Text(values["messageId"], true); var folder = Text(values["folderId"], true);
        var created = Instant(values["createdAt"]);
        var available = values["availableAt"].ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : Instant(values["availableAt"]);
        var payload = Text(values["serializedPayload"], maximum: MaximumText);
        ValidatePayload(payload);
        // A v1 intent is historical and cannot be upgraded by parsing it.
        // A v2 field is a caller-held claim, not current provider authority.
        var creationIdentity = version == 2
            ? ReadCreationIdentity(values["creationIdentity"], account)
            : null;
        return (new QueuedMailOperation(operation, MessageOperationKind.SaveDraft, account,
            message, created, payload, 0, AvailableAt: available)
        { CreationIdentity = creationIdentity }, folder);
    }

    private QueueCreationIdentity? ReadCreationIdentity(JsonElement value, string operationAccountId)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var fields = Object(value, CreationIdentityFields);
        var accountId = Text(fields["accountId"], true);
        var incarnation = Text(fields["accountIncarnationId"], maximum: 32);
        var providerName = Text(fields["providerKind"], maximum: 32);
        var providerKind = providerName switch
        {
            "Gmail" => MailProviderKind.Gmail,
            "MicrosoftGraph" => MailProviderKind.MicrosoftGraph,
            "ImapSmtp" => MailProviderKind.ImapSmtp,
            _ => throw new McpDraftCodecException()
        };
        var address = Text(fields["primaryAddress"], maximum: 4096);
        string? Optional(string name, int maximum) =>
            fields[name].ValueKind == JsonValueKind.Null
                ? null : Text(fields[name], maximum: maximum);
        var identity = new QueueCreationIdentity(
            accountId, incarnation, providerKind, address,
            Optional("principalIssuer", 512), Optional("principalSubject", 255),
            Optional("principalTenantId", 36), Optional("imapWriterGeneration", 32),
            Optional("imapAuthorityDigest", 64));
        ValidateCreationIdentity(identity, operationAccountId);
        return identity;
    }

    private static void ValidateCreationIdentity(QueueCreationIdentity identity, string accountId)
    {
        if (!string.Equals(identity.AccountId, accountId, StringComparison.Ordinal) ||
            !ValidQueueText(identity.AccountId) ||
            !ValidQueueText(identity.PrimaryAddress) ||
            !CanonicalGuid(identity.AccountIncarnationId, "N"))
            throw new McpDraftCodecException();

        var providerValid = identity.ProviderKind switch
        {
            MailProviderKind.Gmail =>
                identity.PrincipalIssuer == "https://accounts.google.com" &&
                identity.PrincipalSubject is { Length: >= 1 and <= 255 } subject &&
                subject.All(static character => character is >= '!' and <= '~') &&
                identity.PrincipalTenantId is null &&
                identity.ImapWriterGeneration is null && identity.ImapAuthorityDigest is null,
            MailProviderKind.MicrosoftGraph =>
                CanonicalGuid(identity.PrincipalTenantId, "D") &&
                CanonicalGuid(identity.PrincipalSubject, "D") &&
                identity.PrincipalIssuer ==
                    "https://login.microsoftonline.com/" + identity.PrincipalTenantId + "/v2.0" &&
                identity.ImapWriterGeneration is null && identity.ImapAuthorityDigest is null,
            MailProviderKind.ImapSmtp =>
                identity.PrincipalIssuer is null && identity.PrincipalSubject is null &&
                identity.PrincipalTenantId is null &&
                CanonicalGuid(identity.ImapWriterGeneration, "N") &&
                LowerHex(identity.ImapAuthorityDigest, 64),
            _ => false
        };
        if (!providerValid) throw new McpDraftCodecException();
    }

    private static bool ValidQueueText(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 4096 &&
        Encoding.UTF8.GetByteCount(value) <= 16384 &&
        value.IndexOf('\0') < 0;

    private static bool CanonicalGuid(string? value, string format) =>
        value is not null && Guid.TryParseExact(value, format, out var parsed) &&
        parsed != Guid.Empty && value == parsed.ToString(format);

    private static bool LowerHex(string? value, int length) =>
        value is not null && value.Length == length &&
        value.Any(static character => character != '0') &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal string Text(JsonElement value, bool identity = false, int maximum = 65536)
    {
        if (value.ValueKind != JsonValueKind.String) throw new McpDraftCodecException();
        string text;
        try { text = value.GetString()!; } catch (InvalidOperationException) { throw new McpDraftCodecException(); }
        CheckText(text, identity ? 4096 : maximum, identity);
        return text;
    }

    internal void CheckText(string value, int maximum = 65536, bool identity = false)
    {
        token.ThrowIfCancellationRequested();
        if (value is null) throw new McpDraftCodecException();
        if (value.Length > maximum || value.Length > MaximumText - characters) throw new McpDraftCodecException(true);
        if (identity && string.IsNullOrWhiteSpace(value)) throw new McpDraftCodecException();
        for (var index = 0; index < value.Length; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            var current = value[index];
            if (identity && char.IsControl(current) || char.IsLowSurrogate(current) ||
                char.IsHighSurrogate(current) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw new McpDraftCodecException();
        }
        characters += value.Length;
    }

    private DateTimeOffset Instant(JsonElement element)
    {
        var value = Text(element, maximum: 64);
        if (!DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant) ||
            instant.ToString("O", CultureInfo.InvariantCulture) != value) throw new McpDraftCodecException();
        return instant;
    }

    private void ValidatePayload(string payload)
    {
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        var fields = Object(document.RootElement, "Draft", "DraftsFolderProviderPath");
        var projection = new McpDraftCodec(token);
        var path = projection.Text(fields["DraftsFolderProviderPath"], maximum: 4096);
        if (string.IsNullOrWhiteSpace(path)) throw new McpDraftCodecException();
        var draft = Object(fields["Draft"], "From", "To", "Cc", "Bcc", "Subject", "PlainTextBody", "HtmlBody", "Attachments", "ClientOperationId");
        _ = projection.Text(draft["From"]); _ = projection.Text(draft["Subject"]);
        _ = projection.Text(draft["PlainTextBody"], maximum: MaximumText);
        if (draft["HtmlBody"].ValueKind != JsonValueKind.Null) _ = projection.Text(draft["HtmlBody"], maximum: MaximumText);
        if (draft["ClientOperationId"].ValueKind != JsonValueKind.Null) _ = projection.Text(draft["ClientOperationId"]);
        var count = 0;
        foreach (var name in new[] { "To", "Cc", "Bcc" })
        {
            if (draft[name].ValueKind != JsonValueKind.Array) throw new McpDraftCodecException();
            foreach (var address in draft[name].EnumerateArray())
            {
                if (++count > 1024) throw new McpDraftCodecException(true);
                _ = projection.Text(address, maximum: 4096);
            }
        }
        if (draft["Attachments"].ValueKind != JsonValueKind.Array || draft["Attachments"].GetArrayLength() != 0)
            throw new McpDraftCodecException(); // No attachment upload capability is advertised by these tools.
    }

    private Dictionary<string, JsonElement> Object(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new McpDraftCodecException();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (!names.Contains(field.Name, StringComparer.Ordinal) || !fields.TryAdd(field.Name, field.Value)) throw new McpDraftCodecException();
        }
        Exact(fields, names); return fields;
    }
    private static void Exact(IReadOnlyDictionary<string, JsonElement> fields, params string[] names)
    {
        if (fields.Count != names.Length || fields.Keys.Any(name => !names.Contains(name, StringComparer.Ordinal))) throw new McpDraftCodecException();
    }
    private static void Aliases(IReadOnlyDictionary<string, JsonElement> fields, params string[] names)
    {
        if (names.Count(fields.ContainsKey) > 1) throw new McpDraftCodecException();
    }
    internal static bool IsSend(IReadOnlyDictionary<string, JsonElement> fields) =>
        fields.TryGetValue("send", out var send) && send.ValueKind == JsonValueKind.True ||
        fields.TryGetValue("queueSend", out var queue) && queue.ValueKind == JsonValueKind.True;

    internal static JsonObject IntentNode(QueuedMailOperation operation, string folderId)
    {
        // Continue emitting the historical shape until an issuer has supplied a
        // typed claim. No codec field is itself proof of current authority.
        var intent = McpJson.Object(
            ("schemaVersion", operation.CreationIdentity is null ? 1 : 2),
            ("accountId", operation.AccountId), ("operationId", operation.Id),
            ("messageId", operation.MessageId), ("folderId", folderId),
            ("createdAt", operation.CreatedAt.ToString("O", CultureInfo.InvariantCulture)),
            ("availableAt", operation.AvailableAt?.ToString("O", CultureInfo.InvariantCulture)),
            ("serializedPayload", operation.SerializedPayload));
        if (operation.CreationIdentity is { } identity)
        {
            // Bound the typed claim before building caller-visible JSON.
            ValidateCreationIdentity(identity, operation.AccountId);
            var claim = McpJson.Object(
                ("accountId", identity.AccountId),
                ("accountIncarnationId", identity.AccountIncarnationId),
                ("providerKind", identity.ProviderKind.ToString()),
                ("primaryAddress", identity.PrimaryAddress),
                ("principalIssuer", identity.PrincipalIssuer),
                ("principalSubject", identity.PrincipalSubject),
                ("principalTenantId", identity.PrincipalTenantId),
                ("imapWriterGeneration", identity.ImapWriterGeneration),
                ("imapAuthorityDigest", identity.ImapAuthorityDigest));
            using var document = JsonDocument.Parse(claim.ToJsonString());
            _ = new McpDraftCodec(CancellationToken.None)
                .ReadCreationIdentity(document.RootElement, operation.AccountId);
            intent["creationIdentity"] = claim;
        }
        return intent;
    }

    internal static void BoundOutput(JsonNode value)
    {
        using var output = new CappedBuffer();
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { MaxDepth = 16 });
        value.WriteTo(writer); writer.Flush();
    }

    private sealed class CappedBuffer : IBufferWriter<byte>, IDisposable
    {
        private readonly byte[] bytes = new byte[MaximumBytes];
        private int length;
        internal ReadOnlyMemory<byte> Written => bytes.AsMemory(0, length);
        public void Advance(int count) { if (count < 0 || count > bytes.Length - length) throw new McpDraftCodecException(true); length += count; }
        public Memory<byte> GetMemory(int sizeHint = 0) { Check(sizeHint); return bytes.AsMemory(length); }
        public Span<byte> GetSpan(int sizeHint = 0) { Check(sizeHint); return bytes.AsSpan(length); }
        private void Check(int hint) { if (hint < 0 || Math.Max(1, hint) > bytes.Length - length) throw new McpDraftCodecException(true); }
        public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
    }
}
