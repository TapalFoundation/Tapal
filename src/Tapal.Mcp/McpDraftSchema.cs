using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

internal static class McpDraftSchema
{
    internal static JsonElement Create(string tool)
    {
        if (tool == "mail_draft_publish") return CreatePublishSchema();
        var properties = new JsonObject();
        var required = new List<string>();
        if (tool == "mail_draft_observe")
        {
            properties["accountId"] = Text(4096); properties["operationId"] = Text(4096);
            required.AddRange(["accountId", "operationId"]);
        }
        else
        {
            foreach (var name in McpDraftCodec.ProducerFields(tool))
                properties[name] = name switch
                {
                    "send" or "queueSend" => McpJson.Object(("type", "boolean")),
                    "accountId" or "messageId" => Text(4096),
                    "body" or "plainTextBody" or "text" or "htmlBody" => Text(McpDraftCodec.MaximumText),
                    "to" or "cc" or "bcc" => McpJson.Object(("oneOf", new JsonNode[] { Text(65536),
                        McpJson.Object(("type", "array"), ("maxItems", 1024), ("items", Text(4096))) })),
                    _ => Text(65536)
                };
            if (tool != "mail_compose") required.Add("messageId");
        }
        var schema = McpJson.Object(("type", "object"), ("additionalProperties", false),
            ("properties", properties), ("required", required),
            ("description", tool == "mail_draft_observe"
                ? "Read only the original account/operation's historical local publication result. No resume, live-row guarantee or provider-delivery acknowledgement."
                : "Draft mode (send omitted/false) only prepares saveIntent and saves nothing. First publication is currently held until the original selected account can be securely bound; retain the exact intent for review and do not assume mail_draft_publish can save a new draft. Send mode follows the existing send policy. Boolean send/queueSend aliases, body/plainTextBody/text aliases, attendeeEmail/attendee and response/status/mode aliases must not be supplied together. The runtime codec also checks identity, Unicode and aggregate budgets beyond this schema: encoded arguments/output 896 KiB, decoded argument text 512 Ki characters and 1024 recipients total, so individual maxima cannot all be used together."));
        if (tool == "mail_calendar_respond")
            schema["anyOf"] = McpJson.Array(new[] { McpJson.Object(("required", new[] { "attendeeEmail" })),
                McpJson.Object(("required", new[] { "attendee" })) });
        return McpJson.Element(schema);
    }

    private static JsonElement CreatePublishSchema()
    {
        JsonObject CommonProperties(int version)
        {
            var fields = new JsonObject
            {
                ["schemaVersion"] = McpJson.Object(("type", "integer"), ("const", version)),
                ["accountId"] = Text(4096),
                ["operationId"] = Text(4096),
                ["messageId"] = Text(4096),
                ["folderId"] = Text(4096),
                ["createdAt"] = Text(64),
                ["availableAt"] = NullableText(64),
                ["serializedPayload"] = Text(McpDraftCodec.MaximumText)
            };
            return fields;
        }

        var legacy = CommonProperties(1);
        var current = CommonProperties(2);
        var identity = new JsonObject
        {
            ["accountId"] = Text(4096),
            ["accountIncarnationId"] = Text(32),
            ["providerKind"] = McpJson.Object(("type", "string"),
                ("enum", new[] { "Gmail", "MicrosoftGraph", "ImapSmtp" })),
            ["primaryAddress"] = Text(4096),
            ["principalIssuer"] = NullableText(512),
            ["principalSubject"] = NullableText(255),
            ["principalTenantId"] = NullableText(36),
            ["imapWriterGeneration"] = NullableText(32),
            ["imapAuthorityDigest"] = NullableText(64)
        };
        current["creationIdentity"] = McpJson.Object(("oneOf", new JsonNode[]
        {
            McpJson.Object(("type", "null")),
            McpJson.Object(("type", "object"), ("additionalProperties", false),
                ("properties", identity), ("required", identity.Select(item => item.Key).ToArray()))
        }));
        var legacySchema = McpJson.Object(("type", "object"), ("additionalProperties", false),
            ("properties", legacy), ("required", legacy.Select(item => item.Key).ToArray()));
        var currentSchema = McpJson.Object(("type", "object"), ("additionalProperties", false),
            ("properties", current), ("required", current.Select(item => item.Key).ToArray()));
        return McpJson.Element(McpJson.Object(
            ("type", "object"),
            ("oneOf", new JsonNode[] { legacySchema, currentSchema }),
            ("description", "Reconcile only the exact caller-held saveIntent in a standalone call. First publication is currently held without the original selected-account admission; a version 2 creationIdentity is an untrusted claim and cannot replace that admission. Version 1 has no creation identity and remains held. Keep all fields unchanged, including nullable slots, exact payload and canonical O timestamps. The runtime codec additionally validates provider-specific identity, payload, Unicode and aggregate budgets. No attachments are supported. Any acknowledgement is historical local insertion, not a live-row or provider-delivery guarantee. Never mint replacement IDs or retry automatically after an uncertain result.")));
    }

    private static JsonObject Text(int max) => McpJson.Object(("type", "string"), ("maxLength", max));
    private static JsonObject NullableText(int max) =>
        McpJson.Object(("type", new[] { "string", "null" }), ("maxLength", max));
}
