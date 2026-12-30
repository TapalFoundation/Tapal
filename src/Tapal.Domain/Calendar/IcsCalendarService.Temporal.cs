using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Core.Calendar;

public sealed partial class IcsCalendarService
{
    private static IEnumerable<string> TemporalZoneLines(CalendarTemporalMetadata temporal, string? recurrenceRule, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceZoneSession = new CalendarSourceZoneSession();
        var definitions = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var definition in temporal.TimeZones)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Validated metadata guards component framing. Preserve the retained
            // definition; never replace a scoped definition by a host-name match.
            var lines = definition.ComponentText.Replace("\r\n", "\n", StringComparison.Ordinal)
                .TrimEnd('\n').Split('\n');
            cancellationToken.ThrowIfCancellationRequested();
            definitions.Add(definition.TimeZoneId, lines);
        }
        var values = new List<CalendarTemporalValue> { temporal.Start };
        if (temporal.End is not null) values.Add(temporal.End);
        if (temporal.RecurrenceId is not null) values.Add(temporal.RecurrenceId);
        values.AddRange(temporal.RecurrenceDates);
        values.AddRange(temporal.ExclusionDates);
        var generated = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var systemIds = new List<string>();
        var seenSystemIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (value.Kind == CalendarTemporalKind.Zoned && !definitions.ContainsKey(value.TimeZoneId!) &&
                seenSystemIds.Add(value.TimeZoneId!))
                systemIds.Add(value.TimeZoneId!);
        }
        if (systemIds.Count + definitions.Count > CalendarTemporalLimits.MaximumTimeZones) throw ZoneLimit();
        if (systemIds.Count > 0)
        {
            if (!string.IsNullOrEmpty(recurrenceRule))
                throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm,
                    "System-zone recurrence export requires the forthcoming bounded recurrence coverage engine.");
            var resolved = CalendarTemporalResolver.Resolve(temporal, TimeZoneInfo.Utc, sourceZoneSession, cancellationToken);
            if (!resolved.IsResolved) throw ZoneUnsupported();
            var first = resolved.StartsAt;
            var last = resolved.EndsAt;
            foreach (var value in values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reference = CalendarTemporalResolver.ResolveValue(value, temporal.TimeZones, TimeZoneInfo.Utc, sourceZoneSession, cancellationToken);
                if (!reference.IsResolved) throw ZoneUnsupported();
                if (reference.Instant < first) first = reference.Instant;
                if (reference.Instant > last) last = reference.Instant;
            }
            foreach (var id in systemIds)
            {
                cancellationToken.ThrowIfCancellationRequested();
                generated.Add(id, SystemZoneIntervalLines(id, first, last, cancellationToken).ToArray());
            }
        }
        var totalCharacters = 0;
        foreach (var lines in definitions.Values)
            foreach (var line in lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length + 2 > CalendarTemporalLimits.MaximumAggregateTimeZoneCharacters - totalCharacters) throw ZoneLimit();
                totalCharacters += line.Length + 2;
                yield return line;
            }
        foreach (var lines in generated.Values)
            foreach (var line in lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (line.Length + 2 > CalendarTemporalLimits.MaximumAggregateTimeZoneCharacters - totalCharacters) throw ZoneLimit();
                totalCharacters += line.Length + 2;
                yield return FoldReplyLine(line);
            }
    }

    private static void AppendTemporalDates(List<string> lines, CalendarTemporalMetadata temporal)
    {
        if (temporal.End is not null &&
            (temporal.Start.Kind == CalendarTemporalKind.Utc) != (temporal.End.Kind == CalendarTemporalKind.Utc))
            throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm,
                "ICS requires matching local-versus-UTC start/end forms; this descriptor needs an explicit conversion decision.");
        if (temporal.RecurrenceId is not null) lines.Add(TemporalDateLine("RECURRENCE-ID", temporal.RecurrenceId));
        lines.Add(TemporalDateLine("DTSTART", temporal.Start));
        switch (temporal.EndForm)
        {
            case CalendarTemporalEndForm.ExplicitEnd:
                lines.Add(TemporalDateLine("DTEND", temporal.End!));
                break;
            case CalendarTemporalEndForm.ExplicitDuration:
                lines.Add("DURATION:" + TemporalDuration(temporal.Duration!));
                break;
            case CalendarTemporalEndForm.DerivedDefault: break;
            default: throw new ArgumentException("Unsupported temporal end form.");
        }
    }

    private static void AppendTemporalRecurrenceDates(List<string> lines, CalendarTemporalMetadata temporal)
    {
        foreach (var value in temporal.RecurrenceDates) lines.Add(TemporalDateLine("RDATE", value));
        foreach (var value in temporal.ExclusionDates) lines.Add(TemporalDateLine("EXDATE", value));
    }

    private static string TemporalDateLine(string name, CalendarTemporalValue value)
    {
        if (value.Value.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm,
                "ICS cannot retain subsecond temporal values.");
        var date = value.Value.ToString(value.Kind == CalendarTemporalKind.Date ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        return FoldTemporalLine(value.Kind switch
        {
            CalendarTemporalKind.Utc => name + ":" + date + "Z",
            CalendarTemporalKind.Floating => name + ":" + date,
            CalendarTemporalKind.Date => name + ";VALUE=DATE:" + date,
            CalendarTemporalKind.Zoned => name + ";TZID=" + TemporalParameter(value.TimeZoneId!) + ":" + date,
            _ => throw new ArgumentException("Unsupported temporal value kind.")
        });
    }

    private static string TemporalParameter(string value)
    {
        if (value.IndexOfAny(['"', '^', '\r', '\n']) >= 0)
            throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm, "This time-zone identifier requires unsupported parameter encoding.");
        return value.IndexOfAny([':', ';', ',']) >= 0 ? "\"" + value + "\"" : value;
    }

    private static string TemporalDuration(CalendarTemporalDuration duration)
    {
        if (duration.NominalDays == 0 && duration.ElapsedSeconds == 0)
            throw new IcsGenerationException(IcsGenerationFailureReason.UnsupportedTemporalForm,
                "ICS requires a positive explicit event duration.");
        var days = duration.NominalDays == 0 ? "" : duration.NominalDays.ToString(CultureInfo.InvariantCulture) + "D";
        // Elapsed time remains in the time portion, even beyond 24 hours; it must
        // not turn into nominal civil days across offset changes.
        var seconds = duration.ElapsedSeconds == 0 ? "" : "T" + duration.ElapsedSeconds.ToString(CultureInfo.InvariantCulture) + "S";
        return "P" + days + seconds;
    }

    private static string FoldTemporalLine(string line)
    {
        var output = new StringBuilder();
        var column = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (column + rune.Utf8SequenceLength > 75) { output.Append("\r\n "); column = 1; }
            output.Append(rune.ToString());
            column += rune.Utf8SequenceLength;
        }
        return output.ToString();
    }

    private sealed partial class BoundedIcsParser
    {
        private CalendarTemporalValue TemporalValue(Property property)
        {
            RequireParameters(property, "VALUE", "TZID");
            var type = property.Parameters.GetValueOrDefault("VALUE") ?? "DATE-TIME";
            var dateOnly = type.Equals("DATE", StringComparison.OrdinalIgnoreCase);
            if (!dateOnly && !type.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase)) Unsupported("Unsupported temporal value type.");
            var value = property.Value;
            var utc = !dateOnly && value.EndsWith('Z');
            if (!DateTime.TryParseExact(value, dateOnly ? "yyyyMMdd" : utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) Invalid("Invalid calendar temporal value.");
            if (dateOnly)
            {
                if (property.Parameters.ContainsKey("TZID")) Invalid("A DATE value cannot carry a time zone.");
                return new(CalendarTemporalKind.Date, DateTime.SpecifyKind(date, DateTimeKind.Unspecified));
            }
            if (utc)
            {
                if (property.Parameters.ContainsKey("TZID")) Invalid("A UTC value cannot carry TZID.");
                return new(CalendarTemporalKind.Utc, DateTime.SpecifyKind(date, DateTimeKind.Utc));
            }
            date = DateTime.SpecifyKind(date, DateTimeKind.Unspecified);
            return property.Parameters.TryGetValue("TZID", out var id)
                ? new(CalendarTemporalKind.Zoned, date, id)
                : new(CalendarTemporalKind.Floating, date);
        }

        private IReadOnlyList<CalendarTimeZoneDefinition> TemporalDefinitions(Component calendar)
        {
            var result = new List<CalendarTimeZoneDefinition>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var aggregateCharacters = 0;
            foreach (var component in calendar.Children.Where(child => child.Name == "VTIMEZONE"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Count >= CalendarTemporalLimits.MaximumTimeZones) Limit("Calendar time-zone definition count exceeded.");
                var properties = component.Properties.Where(property => property.Name == "TZID").ToArray();
                if (properties.Length != 1) Invalid("Each time-zone definition needs one TZID.");
                RequireParameters(properties[0]);
                var id = Text(properties[0]);
                if (!ids.Add(id)) Invalid("Duplicate embedded time-zone identifiers.");
                var text = new StringBuilder();
                foreach (var line in ZoneLines(component))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (line.Length + 2 > CalendarTemporalLimits.MaximumTimeZoneCharacters - text.Length ||
                        line.Length + 2 > CalendarTemporalLimits.MaximumAggregateTimeZoneCharacters - aggregateCharacters - text.Length) Limit("Calendar time-zone definition character limit exceeded.");
                    text.Append(line).Append("\r\n"); Charge(line.Length + 2);
                }
                aggregateCharacters += text.Length;
                Retain(text.Length);
                var canonical = text.ToString();
                var bytes = Encoding.UTF8.GetBytes(canonical);
                string scope;
                try { scope = Convert.ToHexStringLower(SHA256.HashData(bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                result.Add(new(scope, id, canonical));
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private IReadOnlyList<CalendarTemporalValue> TemporalSet(IReadOnlyList<Property> properties)
        {
            var result = new List<CalendarTemporalValue>();
            foreach (var property in properties)
            {
                if (property.Parameters.TryGetValue("VALUE", out var type) && type.Equals("PERIOD", StringComparison.OrdinalIgnoreCase))
                    Unsupported("Period-valued recurrence dates require an additional recurrence-period representation.");
                foreach (var value in Parts(property.Value, ',', 4096))
                {
                    if (result.Count >= 4096) Limit("Calendar recurrence date count exceeded.");
                    result.Add(TemporalValue(property with { Value = value }));
                }
            }
            return Array.AsReadOnly(result.ToArray());
        }

        private CalendarTemporalMetadata SnapshotTemporal(CalendarTemporalMetadata temporal)
        {
            // Validation, resolution and identity each inspect a bounded snapshot.
            // Charge their repeated scans before retaining any per-event result.
            foreach (var zone in temporal.TimeZones) Charge((long)zone.ComponentText.Length * 5);
            Charge((long)(temporal.RecurrenceDates.Count + temporal.ExclusionDates.Count + 3) * 5);
            try { return temporal.ValidateAndSnapshot(cancellationToken); }
            catch (ArgumentException) { throw new IcsParseException(IcsParseFailureReason.InvalidStructure, "Calendar temporal metadata is invalid or exceeds supported limits."); }
        }
    }
}
