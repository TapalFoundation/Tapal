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
            "mail_account_stats" => "Read local totals and folder counts for accountId; when omitted, use the first visible account.",
            "mail_count" => "Count local messages and unread messages across visible folders, optionally filtered by accountId and folderId.",
            "mail_list" => "List message summaries from an account folder or the unified inbox.",
            "mail_read" => "Read one local message by messageId.",
            "mail_search" => "Search local indexed mail by query and filters.",
            "mail_triage" => "Triage unread messages from the first page of the unified inbox; optional limit controls the sampled page (default 50).",
            "mail_categorize" => "Categorize one local message by messageId, or the first 25 unified-inbox messages when omitted; optional limit caps items classified.",
            "mail_compose" => "Prepare a bounded saveIntent without writing a draft. First publication is currently held until the original selected account can be securely bound; retain the exact intent for review. Explicit send mode follows the existing send policy.",
            "mail_reply" => "Prepare a bounded reply saveIntent from usable source mail without saving it. First publication is currently held until the original selected account can be securely bound; retain the exact intent for review. Explicit send mode remains policy gated.",
            "mail_forward" => "Prepare a bounded forward saveIntent from usable attachment-free source mail without saving it. First publication is currently held until the original selected account can be securely bound; retain the exact intent for review. Explicit send mode remains policy gated.",
            "mail_calendar_invites" => "List only complete bounded plain-text ICS body events from at most 100 scanned inbox messages, returning at most 100 event items and 512 KiB of item JSON. Attachment bytes remain uninspected and make the result partial; this route does not prove whole-mailbox invite coverage.",
            "mail_calendar_respond" => "Prepare a bounded response only from one complete plain-text ICS METHOD:REQUEST event with no uninspected attachment and a matching attendee. Draft mode saves nothing and first publication is currently held until the original selected account can be securely bound; retain the exact intent for review. Explicit send mode requires calendar, draft and send permissions.",
            "mail_draft_publish" => "Reconcile the exact original saveIntent in a standalone call. First publication is currently held without the original selected-account admission. Any acknowledgement describes historical local draft/queue insertion, not a live row or provider delivery. Retain the envelope and observe after uncertainty; never regenerate it automatically.",
            "mail_draft_observe" => "Observe original account/operation draft publication history without publishing, resuming, or returning private files/content.",
            "mail_mark_read" => "Mark one or more messages read or unread.",
            "mail_flag" => "Flag or unflag one or more messages.",
            "mail_move" => "Move one or more messages to a folder.",
            "mail_trash" => "Move one or more messages to Trash.",
            "mail_bulk_delete" => "Preview local cleanup candidates with preview or dryRun under mail-read permission. Actual trash operations require the destructive policy gate; an unapproved category request returns a preview.",
            "mail_batch" => "Run up to 25 local tool calls in order. The entire batch shape is checked before the first call, but execution is not atomic: earlier calls may commit when a later call fails. Each nested call keeps its own authorization and result; draft publication and conditional calendar mutations require standalone calls.",
            "calendar_list" => "List calendars stored in Tapal with an exact occurrence count for now minus one day through now plus thirty days, in UTC. Incomplete expansion returns an error without a count.",
            "calendar_events" => "List complete calendar occurrences across stored accounts and local events in a finite half-open range. Defaults to now minus one day through now plus thirty days. Paging follows expansion; occurrenceKey is read-only and is not a stored event ID.",
            "calendar_search" => "Search complete calendar occurrences by text in a finite half-open range, with the same range defaults and occurrence paging as calendar_events. Incomplete expansion returns no partial events or total.",
            "calendar_read_for_edit" => "Read a complete local family guard and exact selectedEvent for explicit editing; provider-owned events are unavailable. Use selectedEvent as proposed without dropping fields.",
            "calendar_create_event" => "Standalone insert-only local calendar create using a stable caller-supplied proposed.id and complete proposed payload; never update or adopt an existing row. Do not retry automatically.",
            "calendar_update_event" => "Standalone conditional replacement using the captured complete family guard and full proposed event. No implicit refresh, merge or retry.",
            "calendar_write_occurrence" => "Standalone guarded Edited/Cancelled occurrence write with exact original slot and explicit expected occupant; no implicit replacement.",
            "calendar_restore_occurrence" => "Standalone guarded cancellation removal only when the original remains positive, unoccupied and unexcluded.",
            "calendar_delete_event" => "Standalone conditional local deletion with complete expected family guard and explicit leaf/series intent. No ID-only cascade or automatic retry.",
            "contact_list" => "List local Tapal contacts.",
            "contact_search" => "Search local Tapal contacts.",
            "contact_card" => "Read a contact card with linked mail history.",
            "ai_overview" => "Run local-first mailbox intelligence without taking actions.",
            "ai_summarize_thread" => "Summarize a local mail thread.",
            "ai_workflow" => "Run a local AI workflow that returns suggestions only. Meeting prep additionally requires calendar-read permission and reports calendar completeness separately.",
            _ => $"{tool.Category} tool from the frozen Tapal MCP compatibility contract."
        };

    private static string TitleFor(string name) =>
        string.Join(
            ' ',
            name.Split('_', StringSplitOptions.RemoveEmptyEntries)
                .Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    private static JsonElement SchemaFor(string name)
    {
        if (McpCalendarMutationCodec.IsTool(name)) return McpCalendarMutationSchema.Create(name);
        if (McpDraftCodec.IsTool(name)) return McpDraftSchema.Create(name);
        var json = name switch
        {
            "mail_account_stats" => """
                {
                  "type": "object",
                  "properties": {
                    "accountId": { "type": "string", "description": "Exact local account ID; when omitted, the first visible account is selected." }
                  }
                }
                """,
            "mail_count" => """
                {
                  "type": "object",
                  "properties": {
                    "accountId": { "type": "string", "description": "Optional exact local account ID; omitted means all visible accounts." },
                    "folderId": { "type": "string", "description": "Optional exact folder ID filtered from the selected account or visible accounts." }
                  }
                }
                """,
            "mail_triage" => """
                {
                  "type": "object",
                  "properties": {
                    "limit": { "type": "integer", "minimum": 1, "maximum": 10000, "description": "Maximum unified-inbox messages sampled from the first page; defaults to 50. Only unread sampled messages appear in triage." }
                  }
                }
                """,
            "mail_categorize" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string", "maxLength": 1024, "description": "Exact local message ID; omitted means the first 25 unified-inbox messages." },
                    "limit": { "type": "integer", "description": "Maximum summaries classified from the selected message or inbox page; omitted means all returned summaries. Zero or negative values classify none." }
                  }
                }
                """,
            "mail_calendar_invites" => """
                {
                  "type": "object",
                  "properties": {
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100, "description": "Maximum unified-inbox messages scanned from the first page; defaults to 100." }
                  }
                }
                """,
            "mail_read" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string", "maxLength": 1024 }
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
                    "accountIds": { "type": "array", "maxItems": 100, "items": { "type": "string", "maxLength": 1024 } },
                    "folderId": { "type": "string" },
                    "unreadOnly": { "type": "boolean" },
                    "flaggedOnly": { "type": "boolean" },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                }
                """,
            "mail_batch" => """
                {
                  "type": "object",
                  "properties": {
                    "operations": {
                      "type": "array",
                      "maxItems": 25,
                      "description": "Sequential, non-atomic calls. All item shapes are checked before any nested call; each nested tool still has its own authorization and result.",
                      "items": {
                        "type": "object",
                        "properties": {
                          "arguments": { "type": "object", "description": "Optional arguments for the named tool; omitted means an empty object." }
                        },
                        "anyOf": [
                          { "required": ["tool"], "properties": { "tool": { "type": "string" } } },
                          { "required": ["name"], "not": { "required": ["tool"] }, "properties": { "name": { "type": "string" } } }
                        ]
                      }
                    }
                  },
                  "required": ["operations"]
                }
                """,
            "mail_bulk_delete" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string", "maxLength": 1024 },
                    "messageIds": { "type": "array", "maxItems": 100, "items": { "type": "string", "maxLength": 1024 } },
                    "category": { "type": "string" },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 250 },
                    "preview": { "type": "boolean" },
                    "dryRun": { "type": "boolean" },
                    "approved": { "type": "boolean" },
                    "confirm": { "type": "boolean" }
                  }
                }
                """,
            "mail_mark_read" or "mail_flag" or "mail_move" or "mail_trash" => """
                {
                  "type": "object",
                  "properties": {
                    "messageId": { "type": "string", "maxLength": 1024 },
                    "messageIds": { "type": "array", "maxItems": 100, "items": { "type": "string", "maxLength": 1024 } },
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
                    "query": { "type": "string", "maxLength": 65536, "description": "Text filter for calendar_search, applied after recurrence and exception resolution." },
                    "startsAfter": { "type": "string", "maxLength": 64, "description": "Inclusive range start as ISO date or timestamp with seconds (optional fraction and offset); omitted offset means UTC. If only this bound is supplied, end is thirty days later." },
                    "endsBefore": { "type": "string", "maxLength": 64, "description": "Exclusive range end in the same format. If only this bound is supplied, start is thirty days earlier." },
                    "timeZoneId": { "type": "string", "description": "System time zone used for floating and all-day event ranges; defaults to UTC." },
                    "offset": { "type": "integer", "minimum": 0 },
                    "limit": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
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
