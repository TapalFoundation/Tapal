using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

internal sealed class McpCalendarCodecException(bool limit = false) : Exception
{
    internal bool IsLimit { get; } = limit;
}

/// <summary>Exact local edit wire contract; no viewer-zone conversion or omitted-field defaults.</summary>
internal sealed class McpCalendarMutationCodec(CancellationToken token)
{
    internal const int MaximumBytes = 896 * 1024;
    private const int MaximumText = 512 * 1024;
    private int characters;

    internal static bool IsMutation(string name) => name is "calendar_create_event" or "calendar_update_event" or
        "calendar_write_occurrence" or "calendar_restore_occurrence" or "calendar_delete_event";
    internal static bool IsTool(string name) => IsMutation(name) || name == "calendar_read_for_edit";

    internal JsonElement Capture(IReadOnlyDictionary<string, JsonElement> arguments)
    {
        token.ThrowIfCancellationRequested();
        if (arguments.Count > 6) throw new McpCalendarCodecException();
        using var buffer = new CappedBuffer();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 32 }))
        {
            writer.WriteStartObject();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in arguments)
            {
                token.ThrowIfCancellationRequested();
                if (pair.Key.Length > 64 || !seen.Add(pair.Key) || seen.Count > 6) throw new McpCalendarCodecException();
                writer.WritePropertyName(pair.Key); pair.Value.WriteTo(writer);
            }
            if (seen.Count != arguments.Count) throw new McpCalendarCodecException();
            writer.WriteEndObject(); writer.Flush();
        }
        using var document = JsonDocument.Parse(buffer.Written, new JsonDocumentOptions { MaxDepth = 32 });
        return document.RootElement.Clone();
    }
    internal static void BoundOutput(JsonNode node)
    {
        using var buffer = new CappedBuffer();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { MaxDepth = 32 });
        node.WriteTo(writer); writer.Flush();
    }
    internal Dictionary<string, JsonElement> Object(JsonElement value, params string[] names)
    {
        token.ThrowIfCancellationRequested();
        if (value.ValueKind != JsonValueKind.Object) throw new McpCalendarCodecException();
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= names.Length || !names.Contains(property.Name, StringComparer.Ordinal) || !result.TryAdd(property.Name, property.Value))
                throw new McpCalendarCodecException();
        }
        if (result.Count != names.Length) throw new McpCalendarCodecException();
        return result;
    }
    internal string? Text(JsonElement value, bool nullable = false, bool identity = false, int maximum = 65536)
    {
        token.ThrowIfCancellationRequested();
        if (nullable && value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new McpCalendarCodecException();
        string text;
        try { text = value.GetString()!; } catch (InvalidOperationException) { throw new McpCalendarCodecException(); }
        if (text.Length > maximum || text.Length > MaximumText - characters) throw new McpCalendarCodecException(true);
        characters += text.Length;
        var hasContent = false;
        for (var index = 0; index < text.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var ch = text[index];
            if (identity && char.IsControl(ch)) throw new McpCalendarCodecException();
            if (char.IsLowSurrogate(ch) || char.IsHighSurrogate(ch) && (++index >= text.Length || !char.IsLowSurrogate(text[index])))
                throw new McpCalendarCodecException();
            if (!char.IsWhiteSpace(ch)) hasContent = true;
        }
        if (identity && (!hasContent || text.StartsWith("occurrence-v1:", StringComparison.Ordinal))) throw new McpCalendarCodecException();
        return text;
    }
    private int Integer(JsonElement value, int minimum, int maximum)
    {
        token.ThrowIfCancellationRequested();
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result) || result < minimum || result > maximum)
            throw new McpCalendarCodecException();
        return result;
    }
    private IReadOnlyList<T> Array<T>(JsonElement value, int maximum, Func<JsonElement, T> read)
    {
        if (value.ValueKind != JsonValueKind.Array) throw new McpCalendarCodecException();
        var count = value.GetArrayLength();
        if (count > maximum) throw new McpCalendarCodecException(true);
        var result = new T[count];
        for (var index = 0; index < count; index++) { token.ThrowIfCancellationRequested(); result[index] = read(value[index]); }
        return System.Array.AsReadOnly(result);
    }
    private DateTimeOffset Instant(JsonElement value)
    {
        var text = Text(value, maximum: 64)!;
        if (!DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant) ||
            instant.ToString("O", CultureInfo.InvariantCulture) != text) throw new McpCalendarCodecException();
        return instant;
    }
    internal CalendarEvent Event(JsonElement value)
    {
        var p = Object(value, "id", "externalUid", "summary", "startsAt", "endsAt", "location", "organizerEmail", "attendeeEmails",
            "recurrenceRule", "reminderMinutesBefore", "timeZoneId", "availabilityStatus", "recurrenceParentId", "recurrenceOriginalStartsAt",
            "recurrenceExceptionKind", "reminderOffsetsMinutesBefore", "sourceAccountId", "temporal");
        if (p["sourceAccountId"].ValueKind != JsonValueKind.Null) throw new McpCalendarCodecException();
        return new CalendarEvent(Text(p["id"], identity: true)!, Text(p["externalUid"], true), Text(p["summary"])!, Instant(p["startsAt"]), Instant(p["endsAt"]),
            Text(p["location"], true), Text(p["organizerEmail"], true), Array(p["attendeeEmails"], 256, item => Text(item)!), Text(p["recurrenceRule"], true),
            p["reminderMinutesBefore"].ValueKind == JsonValueKind.Null ? null : Integer(p["reminderMinutesBefore"], 0, 10080),
            Text(p["timeZoneId"], true), Text(p["availabilityStatus"], true), Text(p["recurrenceParentId"], true, true),
            p["recurrenceOriginalStartsAt"].ValueKind == JsonValueKind.Null ? null : Instant(p["recurrenceOriginalStartsAt"]), Text(p["recurrenceExceptionKind"], true),
            p["reminderOffsetsMinutesBefore"].ValueKind == JsonValueKind.Null ? null : Array(p["reminderOffsetsMinutesBefore"], 64, item => Integer(item, 0, 10080)), null)
            { Temporal = Temporal(p["temporal"]) };
    }
    internal CalendarMutationGuard Guard(JsonElement value)
    {
        var p = Object(value, "root", "directChildren");
        var root = Version(p["root"]);
        var children = Array(p["directChildren"], 4095, Version);
        var ids = new HashSet<string>(StringComparer.Ordinal) { root.EventId };
        foreach (var child in children) if (!ids.Add(child.EventId)) throw new McpCalendarCodecException();
        return new(root, children);
    }
    private CalendarRowVersion Version(JsonElement value)
    {
        var p = Object(value, "eventId", "incarnation", "revision");
        var id = Text(p["eventId"], identity: true)!;
        var incarnation = Text(p["incarnation"], maximum: 32)!;
        var revision = Text(p["revision"], maximum: 19)!;
        if (incarnation.Length != 32 || incarnation.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) ||
            !long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0 ||
            number.ToString(CultureInfo.InvariantCulture) != revision) throw new McpCalendarCodecException();
        return new(id, incarnation, number);
    }
    internal CalendarSlotProbe Probe(JsonElement value)
    {
        var p = Object(value, "originalStart", "originalTimeZones", "expectedOccurrenceKey");
        var key = Text(p["expectedOccurrenceKey"], maximum: 78)!;
        if (key.Length != 78 || !key.StartsWith("occurrence-v1:", StringComparison.Ordinal) ||
            key.AsSpan(14).ContainsAnyExcept("0123456789abcdef")) throw new McpCalendarCodecException();
        return new(Value(p["originalStart"]), Zones(p["originalTimeZones"]), key);
    }
    private CalendarTemporalMetadata? Temporal(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var p = Object(value, "version", "start", "end", "recurrenceId", "endForm", "duration", "timeZones", "recurrenceDates", "exclusionDates");
        var form = Text(p["endForm"], maximum: 32) switch
        {
            "ExplicitEnd" => CalendarTemporalEndForm.ExplicitEnd, "ExplicitDuration" => CalendarTemporalEndForm.ExplicitDuration,
            "DerivedDefault" => CalendarTemporalEndForm.DerivedDefault, _ => throw new McpCalendarCodecException()
        };
        CalendarTemporalDuration? duration = null;
        if (p["duration"].ValueKind != JsonValueKind.Null)
        {
            var d = Object(p["duration"], "nominalDays", "elapsedSeconds");
            if (d["elapsedSeconds"].ValueKind != JsonValueKind.Number || !d["elapsedSeconds"].TryGetInt64(out var seconds) ||
                seconds < 0 || seconds > CalendarTemporalLimits.MaximumElapsedSeconds) throw new McpCalendarCodecException();
            duration = new(Integer(d["nominalDays"], 0, int.MaxValue), seconds);
        }
        var metadata = new CalendarTemporalMetadata(Integer(p["version"], 1, 1), Value(p["start"]),
            p["end"].ValueKind == JsonValueKind.Null ? null : Value(p["end"]), p["recurrenceId"].ValueKind == JsonValueKind.Null ? null : Value(p["recurrenceId"]),
            form, duration, Zones(p["timeZones"]), Array(p["recurrenceDates"], 4096, Value), Array(p["exclusionDates"], 4096, Value));
        try { return metadata.ValidateAndSnapshot(token); } catch (ArgumentException) { throw new McpCalendarCodecException(); }
    }
    private IReadOnlyList<CalendarTimeZoneDefinition> Zones(JsonElement value) => Array(value, 32, item =>
    {
        var z = Object(item, "sourceScope", "timeZoneId", "componentText");
        return new CalendarTimeZoneDefinition(Text(z["sourceScope"], maximum: 64)!, Text(z["timeZoneId"], maximum: 1024)!, Text(z["componentText"], maximum: 256 * 1024)!);
    });
    private CalendarTemporalValue Value(JsonElement value)
    {
        var p = Object(value, "kind", "value", "timeZoneId");
        var kind = Text(p["kind"], maximum: 16) switch
        {
            "Utc" => CalendarTemporalKind.Utc, "Zoned" => CalendarTemporalKind.Zoned,
            "Floating" => CalendarTemporalKind.Floating, "Date" => CalendarTemporalKind.Date, _ => throw new McpCalendarCodecException()
        };
        var text = Text(p["value"], maximum: 64)!;
        var format = kind == CalendarTemporalKind.Date ? "yyyy-MM-dd" : "O";
        if (!DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ||
            date.ToString(format, CultureInfo.InvariantCulture) != text ||
            date.Kind != (kind == CalendarTemporalKind.Utc ? DateTimeKind.Utc : DateTimeKind.Unspecified)) throw new McpCalendarCodecException();
        return new(kind, date, Text(p["timeZoneId"], true, maximum: 1024));
    }

    internal static JsonObject EventNode(CalendarEvent e) => McpJson.Object(("id", e.Id), ("externalUid", e.ExternalUid), ("summary", e.Summary),
        ("startsAt", Stamp(e.StartsAt)), ("endsAt", Stamp(e.EndsAt)), ("location", e.Location), ("organizerEmail", e.OrganizerEmail),
        ("attendeeEmails", e.AttendeeEmails), ("recurrenceRule", e.RecurrenceRule), ("reminderMinutesBefore", e.ReminderMinutesBefore),
        ("timeZoneId", e.TimeZoneId), ("availabilityStatus", e.AvailabilityStatus), ("recurrenceParentId", e.RecurrenceParentId),
        ("recurrenceOriginalStartsAt", e.RecurrenceOriginalStartsAt is { } original ? Stamp(original) : null),
        ("recurrenceExceptionKind", e.RecurrenceExceptionKind), ("reminderOffsetsMinutesBefore", e.ReminderOffsetsMinutesBefore),
        ("sourceAccountId", e.SourceAccountId), ("temporal", TemporalNode(e.Temporal)));
    internal static JsonObject GuardNode(CalendarMutationGuard g) => McpJson.Object(("root", VersionNode(g.Root)), ("directChildren", McpJson.Array(g.DirectChildren.Select(VersionNode))));
    internal static JsonObject ProbeNode(CalendarSlotProbe p) => McpJson.Object(("originalStart", ValueNode(p.OriginalStart)),
        ("originalTimeZones", McpJson.Array(p.OriginalTimeZones.Select(ZoneNode))), ("expectedOccurrenceKey", p.ExpectedOccurrenceKey));
    private static JsonObject VersionNode(CalendarRowVersion v) => McpJson.Object(("eventId", v.EventId), ("incarnation", v.Incarnation), ("revision", v.Revision.ToString(CultureInfo.InvariantCulture)));
    private static string Stamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);
    private static JsonObject? ValueNode(CalendarTemporalValue? value) => value is null ? null : McpJson.Object(("kind", value.Kind.ToString()),
        ("value", value.Value.ToString(value.Kind == CalendarTemporalKind.Date ? "yyyy-MM-dd" : "O", CultureInfo.InvariantCulture)), ("timeZoneId", value.TimeZoneId));
    private static JsonObject ZoneNode(CalendarTimeZoneDefinition zone) => McpJson.Object(("sourceScope", zone.SourceScope), ("timeZoneId", zone.TimeZoneId), ("componentText", zone.ComponentText));
    private static JsonObject? TemporalNode(CalendarTemporalMetadata? value) => value is null ? null : McpJson.Object(("version", value.Version),
        ("start", ValueNode(value.Start)), ("end", ValueNode(value.End)), ("recurrenceId", ValueNode(value.RecurrenceId)), ("endForm", value.EndForm.ToString()),
        ("duration", value.Duration is null ? null : McpJson.Object(("nominalDays", value.Duration.NominalDays), ("elapsedSeconds", value.Duration.ElapsedSeconds))),
        ("timeZones", McpJson.Array(value.TimeZones.Select(ZoneNode))), ("recurrenceDates", McpJson.Array(value.RecurrenceDates.Select(ValueNode))),
        ("exclusionDates", McpJson.Array(value.ExclusionDates.Select(ValueNode))));

    private sealed class CappedBuffer : IBufferWriter<byte>, IDisposable
    {
        private readonly byte[] bytes = new byte[MaximumBytes];
        private int length;
        internal ReadOnlyMemory<byte> Written => bytes.AsMemory(0, length);
        public void Advance(int count) { if (count < 0 || count > bytes.Length - length) throw new McpCalendarCodecException(true); length += count; }
        public Memory<byte> GetMemory(int sizeHint = 0) { Check(sizeHint); return bytes.AsMemory(length); }
        public Span<byte> GetSpan(int sizeHint = 0) { Check(sizeHint); return bytes.AsSpan(length); }
        private void Check(int sizeHint) { if (sizeHint < 0 || Math.Max(1, sizeHint) > bytes.Length - length) throw new McpCalendarCodecException(true); }
        public void Dispose() => CryptographicOperations.ZeroMemory(bytes);
    }
}
