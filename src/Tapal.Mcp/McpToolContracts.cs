using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

public sealed record McpToolCall(
    string Name,
    IReadOnlyDictionary<string, JsonElement> Arguments);

public sealed record McpToolCallResult(
    bool IsError,
    string Message,
    JsonNode? StructuredContent)
{
    public static McpToolCallResult Success(string message, JsonNode? structuredContent = null) =>
        new(false, message, structuredContent);

    public static McpToolCallResult Error(string message, JsonNode? structuredContent = null) =>
        new(true, message, structuredContent);
}

public sealed record McpToolDescriptor(
    string Name,
    string Description,
    JsonElement InputSchema,
    McpToolAnnotationDescriptor Annotations);

public sealed record McpToolAnnotationDescriptor(
    string Title,
    bool ReadOnlyHint,
    bool DestructiveHint,
    bool IdempotentHint,
    bool OpenWorldHint);

internal static class McpToolSchemaFactory
{
    public static McpToolDescriptor CreateDescriptor(McpToolDefinition tool) =>
        new(
            tool.Name,
            Describe(tool),
            SchemaFor(tool.Name),
            new McpToolAnnotationDescriptor(
                TitleFor(tool.Name),
                tool.ReadOnly,
                tool.Destructive,
                tool.Idempotent,
                OpenWorldHint: false));

    private static string Describe(McpToolDefinition tool) =>
        tool.Name switch
        {
            "mail_accounts" => "List local Tapal mail accounts available to this agent.",
            "mail_list" => "List message summaries from an account folder or the unified inbox.",
            "mail_read" => "Read one local message by messageId.",
            "mail_search" => "Search local indexed mail by query and filters.",
            "mail_compose" => "Create a queued draft, or queue a send when the client policy allows it.",
            "mail_reply" => "Create a queued reply draft for a message.",
            "mail_forward" => "Create a queued forward draft for a message.",
            "mail_mark_read" => "Mark one or more messages read or unread.",
            "mail_flag" => "Flag or unflag one or more messages.",
            "mail_move" => "Move one or more messages to a folder.",
            "mail_trash" => "Move one or more messages to Trash.",
            "mail_bulk_delete" => "Bulk-delete messages through the local operation policy gate.",
            "calendar_list" => "List local Tapal calendars available to this agent.",
            "calendar_events" => "List local calendar events in an optional date range.",
            "calendar_search" => "Search local calendar events by text and date range.",
            "calendar_create_event" => "Create or update a local calendar event.",
            "calendar_delete_event" => "Delete a local calendar event.",
            "contact_list" => "List local Tapal contacts.",
            "contact_search" => "Search local Tapal contacts.",
            "contact_card" => "Read a contact card with linked mail history.",
            "ai_overview" => "Run local-first mailbox intelligence without taking actions.",
            "ai_summarize_thread" => "Summarize a local mail thread.",
            "ai_workflow" => "Run a local AI workflow that returns suggestions only.",
            _ => $"{tool.Category} tool from the frozen Tapal MCP compatibility contract."
        };

    private static string TitleFor(string name) =>
        string.Join(
            ' ',
            name.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static JsonElement SchemaFor(string name)
    {
        var json = name switch
        {
            "mail_read" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string" }
                  },
                  "required": ["messageId"]
                }
                """,
            "mail_list" => """
                {
                  "type": "object",
                  "properties": {
                    "accountId": { "type": "string" },
                    "folderId": { "type": "string" },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "mail_search" => """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string" },
                    "accountIds": { "type": "array", "items": { "type": "string" } },
                    "folderId": { "type": "string" },
                    "unreadOnly": { "type": "boolean" },
                    "flaggedOnly": { "type": "boolean" },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "mail_compose" or "mail_reply" or "mail_forward" => """
                {
                  "type": "object",
                  "properties": {
                    "accountId": { "type": "string" },
                    "messageId": { "type": "string" },
                    "from": { "type": "string" },
                    "to": { "oneOf": [{ "type": "string" }, { "type": "array", "items": { "type": "string" } }] },
                    "cc": { "oneOf": [{ "type": "string" }, { "type": "array", "items": { "type": "string" } }] },
                    "bcc": { "oneOf": [{ "type": "string" }, { "type": "array", "items": { "type": "string" } }] },
                    "subject": { "type": "string" },
                    "body": { "type": "string" },
                    "htmlBody": { "type": "string" },
                    "send": { "type": "boolean" }
                  }
                }
                """,
            "mail_mark_read" or "mail_flag" or "mail_move" or "mail_trash" or "mail_bulk_delete" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string" },
                    "messageIds": { "type": "array", "items": { "type": "string" } },
                    "isRead": { "type": "boolean" },
                    "isFlagged": { "type": "boolean" },
                    "folderId": { "type": "string" }
                  }
                }
                """,
            "calendar_events" or "calendar_search" => """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string" },
                    "startsAfter": { "type": "string" },
                    "endsBefore": { "type": "string" },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "calendar_create_event" => """
                {
                  "type": "object",
                  "properties": {
                    "id": { "type": "string" },
                    "summary": { "type": "string" },
                    "startsAt": { "type": "string" },
                    "endsAt": { "type": "string" },
                    "location": { "type": "string" },
                    "organizerEmail": { "type": "string" },
                    "attendeeEmails": { "type": "array", "items": { "type": "string" } },
                    "reminderMinutesBefore": { "type": "integer", "minimum": 0, "maximum": 10080 },
                    "reminderOffsetsMinutesBefore": {
                      "type": "array",
                      "items": { "type": "integer", "minimum": 0, "maximum": 10080 }
                    },
                    "recurrenceRule": { "type": "string" },
                    "timeZoneId": { "type": "string" },
                    "availabilityStatus": { "type": "string" }
                  },
                  "required": ["summary", "startsAt"]
                }
                """,
            "calendar_delete_event" => """
                {
                  "type": "object",
                  "properties": {
                    "eventId": { "type": "string" }
                  },
                  "required": ["eventId"]
                }
                """,
            "contact_list" or "contact_search" => """
                {
                  "type": "object",
                  "properties": {
                    "query": { "type": "string" },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "contact_card" => """
                {
                  "type": "object",
                  "properties": {
                    "email": { "type": "string" }
                  },
                  "required": ["email"]
                }
                """,
            "ai_overview" => """
                {
                  "type": "object",
                  "properties": {
                    "useLocalEmbeddings": { "type": "boolean" },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "ai_summarize_thread" => """
                {
                  "type": "object",
                  "properties": {
                    "threadId": { "type": "string" },
                    "useLocalEmbeddings": { "type": "boolean" }
                  },
                  "required": ["threadId"]
                }
                """,
            "ai_workflow" => """
                {
                  "type": "object",
                  "properties": {
                    "workflow": {
                      "type": "string",
                      "enum": ["summarize_inbox", "prepare_reply", "clean_newsletters", "extract_tasks", "meeting_prep", "follow_up_reminders"]
                    },
                    "messageId": { "type": "string" },
                    "useLocalEmbeddings": { "type": "boolean" },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  },
                  "required": ["workflow"]
                }
                """,
            _ => """
                {
                  "type": "object",
                  "properties": {}
                }
                """
        };

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
