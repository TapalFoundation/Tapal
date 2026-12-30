using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tapal.Mcp;

internal static class McpCalendarMutationSchema
{
    internal static JsonElement Create(string name)
    {
        var text = McpJson.Object(("type", "string"), ("maxLength", 65536));
        var nullableText = Nullable(text);
        var instant = McpJson.Object(("type", "string"), ("maxLength", 64),
            ("description", "Canonical invariant O DateTimeOffset with seven fractional digits and explicit offset; preserve the observed offset."));
        var value = Object(("kind", Choice("Utc", "Zoned", "Floating", "Date")),
            ("value", McpJson.Object(("type", "string"), ("maxLength", 64),
                ("description", "Date: yyyy-MM-dd. Utc: invariant O ending Z. Zoned/Floating: invariant O with no offset; seven fractional digits."))),
            ("timeZoneId", Nullable(McpJson.Object(("type", "string"), ("maxLength", 1024)))));
        var zone = Object(("sourceScope", McpJson.Object(("type", "string"), ("pattern", "^[0-9a-f]{64}$"))),
            ("timeZoneId", McpJson.Object(("type", "string"), ("maxLength", 1024))),
            ("componentText", McpJson.Object(("type", "string"), ("maxLength", 262144))));
        var zones = Array(zone, 32);
        var temporal = Nullable(Object(("version", McpJson.Object(("const", 1))), ("start", value), ("end", Nullable(value)),
            ("recurrenceId", Nullable(value)), ("endForm", Choice("ExplicitEnd", "ExplicitDuration", "DerivedDefault")),
            ("duration", Nullable(Object(("nominalDays", Integer(0, int.MaxValue)), ("elapsedSeconds", Integer(0, 315537897599L))))),
            ("timeZones", zones), ("recurrenceDates", Array(value, 4096)), ("exclusionDates", Array(value, 4096))));
        var proposed = Object(("id", text), ("externalUid", nullableText), ("summary", text), ("startsAt", instant), ("endsAt", instant),
            ("location", nullableText), ("organizerEmail", nullableText), ("attendeeEmails", Array(text, 256)), ("recurrenceRule", nullableText),
            ("reminderMinutesBefore", Nullable(Integer(0, 10080))), ("timeZoneId", nullableText), ("availabilityStatus", nullableText),
            ("recurrenceParentId", nullableText), ("recurrenceOriginalStartsAt", Nullable(instant)), ("recurrenceExceptionKind", nullableText),
            ("reminderOffsetsMinutesBefore", Nullable(Array(Integer(0, 10080), 64))), ("sourceAccountId", McpJson.Object(("type", "null"))), ("temporal", temporal));
        var version = Object(("eventId", text), ("incarnation", McpJson.Object(("type", "string"), ("pattern", "^[0-9a-f]{32}$"))),
            ("revision", McpJson.Object(("type", "string"), ("maxLength", 19), ("pattern", "^(0|[1-9][0-9]*)$"),
                ("description", "Exact nonnegative Int64 decimal string; never a JSON number."))));
        var expected = Object(("root", version), ("directChildren", Array(version, 4095)));
        var original = Object(("originalStart", value), ("originalTimeZones", zones),
            ("expectedOccurrenceKey", McpJson.Object(("type", "string"), ("pattern", "^occurrence-v1:[0-9a-f]{64}$"))));
        var schemaVersion = McpJson.Object(("const", 1));
        var schema = name switch
        {
            "calendar_read_for_edit" => Object(("eventId", text)),
            "calendar_create_event" => Object(("schemaVersion", schemaVersion), ("proposed", proposed)),
            "calendar_update_event" => Object(("schemaVersion", schemaVersion), ("proposed", proposed), ("expected", expected)),
            "calendar_write_occurrence" => Object(("schemaVersion", schemaVersion), ("proposed", proposed), ("expected", expected),
                ("original", original), ("expectedExistingChildId", nullableText)),
            "calendar_restore_occurrence" => Object(("schemaVersion", schemaVersion), ("cancellationEventId", text), ("expected", expected), ("original", original)),
            "calendar_delete_event" => Object(("schemaVersion", schemaVersion), ("eventId", text), ("expected", expected), ("intent", Choice("leaf", "series"))),
            _ => throw new ArgumentException("Unknown calendar edit tool.", nameof(name))
        };
        schema["description"] = name == "calendar_read_for_edit"
            ? "Read a complete local edit snapshot using eventId only; arguments do not include schemaVersion. The returned schemaVersion 1 selectedEvent and expected guard describe historical observed state. Retain them unchanged for explicit review; no edit or automatic guard refresh occurs. The runtime codec additionally checks identity, Unicode, temporal semantics and aggregate limits. Maximum encoded arguments/output 896 KiB and decoded argument text 512 Ki characters; individual maxima cannot all fit together."
            : "Strict schemaVersion 1 local edit contract. All listed fields are required, including nullable slots. The runtime codec additionally checks identity, Unicode, temporal semantics and aggregate limits. Maximum encoded arguments/output 896 KiB and decoded argument text 512 Ki characters; individual maxima cannot all fit together. Use read-for-edit selectedEvent as proposed and retain expected unchanged. Mutations require standalone calls, stable IDs and explicit review after conflicts or unknown outcomes; never retry or refresh guards automatically.";
        return McpJson.Element(schema);
    }
    private static JsonObject Object(params (string Name, JsonNode Value)[] properties) => McpJson.Object(("type", "object"),
        ("properties", McpJson.Object(properties.Select(p => (p.Name, (object?)p.Value)).ToArray())),
        ("required", properties.Select(p => p.Name).ToArray()), ("additionalProperties", false));
    private static JsonObject Nullable(JsonNode value) => McpJson.Object(("anyOf", new[] { value, McpJson.Object(("type", "null")) }));
    private static JsonObject Array(JsonNode value, int maximum) => McpJson.Object(("type", "array"), ("items", value), ("maxItems", maximum));
    private static JsonObject Integer(long minimum, long maximum) => McpJson.Object(("type", "integer"), ("minimum", minimum), ("maximum", maximum));
    private static JsonObject Choice(params string[] values) => McpJson.Object(("type", "string"), ("enum", values));
}
