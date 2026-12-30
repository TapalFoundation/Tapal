using System.Globalization;
using System.Text;

namespace Tapal.Core.Calendar;

internal static class CalendarSourceZoneParser
{
    private sealed record Property(string Name, string Value, IReadOnlyDictionary<string, string> Parameters);
    private sealed class Observance(bool daylight)
    {
        internal bool Daylight { get; } = daylight;
        internal DateTime? Start;
        internal int? From, To;
        internal List<DateTime> Dates { get; } = [];
        internal string? Rule;
    }

    internal static CalendarSourceZoneProgram Parse(CalendarTimeZoneDefinition definition,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        var transitions = new List<CalendarSourceZoneTransition>();
        var annual = new List<CalendarSourceZoneAnnualObservance>();
        var offsets = new HashSet<int>();
        var rootFields = new HashSet<string>(StringComparer.Ordinal);
        var rootOpen = false;
        var complete = false;
        var observances = 0;
        var dates = 0;
        long? until = null, declaredStart = null, declaredEnd = null;
        Observance? current = null;
        foreach (var line in Lines(definition.ComponentText, session, token))
        {
            if (line.Length == 0 && complete) continue;
            var property = ReadProperty(line, session, token);
            var name = property.Name;
            if (name == "BEGIN")
            {
                Parameters(property);
                if (!rootOpen && !complete && property.Value.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase))
                { rootOpen = true; continue; }
                if (!rootOpen || current is not null || property.Value.ToUpperInvariant() is not ("STANDARD" or "DAYLIGHT")) throw Invalid();
                if (++observances > session.Limits.MaximumObservances) throw session.ResourceFailure();
                current = new(property.Value.Equals("DAYLIGHT", StringComparison.OrdinalIgnoreCase));
                continue;
            }
            if (name == "END")
            {
                Parameters(property);
                if (current is not null)
                {
                    if (!property.Value.Equals(current.Daylight ? "DAYLIGHT" : "STANDARD", StringComparison.OrdinalIgnoreCase)) throw Invalid();
                    Finish(current);
                    current = null;
                }
                else
                {
                    if (!rootOpen || !property.Value.Equals("VTIMEZONE", StringComparison.OrdinalIgnoreCase)) throw Invalid();
                    rootOpen = false; complete = true;
                }
                continue;
            }
            if (!rootOpen) throw Invalid();
            if (current is null)
            {
                Parameters(property);
                if (!rootFields.Add(name)) throw Invalid();
                switch (name)
                {
                    // Exact decoded identifier/framing were checked by the shared
                    // snapshot admission before this internal compiler is called.
                    case "TZID": break;
                    case "TZUNTIL": until = Utc(property.Value); break;
                    case "X-TAPAL-COVERAGE-START": declaredStart = Utc(property.Value); break;
                    case "X-TAPAL-COVERAGE-END": declaredEnd = Utc(property.Value); break;
                    case "LAST-MODIFIED": _ = Utc(property.Value); break;
                    case "TZURL":
                        if (!Uri.TryCreate(property.Value, UriKind.Absolute, out _)) throw Invalid();
                        break;
                    case "X-LIC-LOCATION": break; // Retained descriptive alias; never execution authority.
                    default: throw Unsupported();
                }
                continue;
            }
            switch (name)
            {
                case "DTSTART":
                    Parameters(property, "VALUE"); DateTimeType(property);
                    if (current.Start is not null) throw Invalid();
                    if (dates >= session.Limits.MaximumDatesPerDefinition) throw session.ResourceFailure();
                    dates++;
                    current.Start = Local(property.Value); break;
                case "TZOFFSETFROM":
                    Parameters(property);
                    if (current.From is not null) throw Invalid();
                    current.From = Offset(property.Value); break;
                case "TZOFFSETTO":
                    Parameters(property);
                    if (current.To is not null) throw Invalid();
                    current.To = Offset(property.Value); break;
                case "RDATE":
                    Parameters(property, "VALUE"); DateTimeType(property);
                    var start = 0;
                    for (var index = 0; index <= property.Value.Length; index++)
                    {
                        session.Charge(1, token);
                        if (index < property.Value.Length && property.Value[index] != ',') continue;
                        if (index == start) throw Invalid();
                        if (current.Dates.Count >= session.Limits.MaximumDatesPerObservance - 1 || dates >= session.Limits.MaximumDatesPerDefinition)
                            throw session.ResourceFailure();
                        dates++; current.Dates.Add(Local(property.Value[start..index])); start = index + 1;
                    }
                    break;
                case "RRULE":
                    Parameters(property);
                    if (current.Rule is not null) throw Invalid();
                    current.Rule = property.Value;
                    break;
                case "TZNAME": Parameters(property, "LANGUAGE"); break;
                case "COMMENT": Parameters(property, "LANGUAGE", "ALTREP"); break;
                default: throw Unsupported();
            }
        }
        if (!complete || rootOpen || current is not null || !rootFields.Contains("TZID") || transitions.Count == 0) throw Invalid();
        var lower = transitions[0].UtcTicks;
        if (until is { } upper && upper <= lower) throw Invalid();
        if (declaredStart is not null || declaredEnd is not null)
        {
            // No compatibility guess for partially declared private bounds.
            if (declaredStart != lower || declaredEnd is null || until is null || declaredEnd != until) throw Conflict();
        }
        var activeOffset = transitions[0].OffsetToSeconds;
        for (var index = 1; index < transitions.Count; index++)
        {
            session.Charge(1, token);
            var transition = transitions[index];
            if (until is { } bound && transition.UtcTicks >= bound) throw Invalid();
            // Annual onsets can fill the spaces between future explicit RDATE
            // entries. Their chain is validated only in a complete certified
            // prefix by expansion, never against this explicit-only list.
            if (annual.Count == 0 && transition.OffsetFromSeconds != activeOffset) throw Conflict();
            activeOffset = transition.OffsetToSeconds;
        }
        session.Charge(transitions.Count + (long)annual.Count, token);
        session.AdmitOwnedMemory(checked(256L + 8L * transitions.Count));
        var explicitTransitions = Array.AsReadOnly(transitions.ToArray());
        CalendarSourceZoneDefinition? finite = annual.Count == 0
            ? new(definition.TimeZoneId, lower, until, explicitTransitions) : null;
        session.AdmitOwnedMemory(checked(512L + 8L * annual.Count));
        return new(definition.TimeZoneId, lower, until, explicitTransitions, Array.AsReadOnly(annual.ToArray()), finite);

        void Finish(Observance value)
        {
            if (value.Start is null || value.From is null || value.To is null) throw Invalid();
            offsets.Add(value.From.Value); offsets.Add(value.To.Value);
            if (offsets.Count > session.Limits.MaximumOffsets) throw session.ResourceFailure();
            if (value.Rule is not null)
            {
                var rule = CalendarSourceZoneYearlyRule.Parse(value.Rule, value.Start.Value, value.From.Value, session, token);
                annual.Add(new(value.Start.Value, value.From.Value, value.To.Value, value.Daylight, rule));
            }
            Insert(value.Start.Value, value);
            foreach (var date in value.Dates) Insert(date, value);
        }

        void Insert(DateTime local, Observance value)
        {
            session.AddTransition(token); // Charge attempted entries, including duplicates.
            var ticks = local.Ticks - value.From!.Value * TimeSpan.TicksPerSecond;
            if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.OutOfRange);
            var next = new CalendarSourceZoneTransition(ticks, value.From.Value, value.To!.Value, value.Daylight);
            var low = 0; var high = transitions.Count;
            while (low < high)
            {
                session.Charge(1, token);
                var mid = low + (high - low) / 2;
                if (transitions[mid].UtcTicks < ticks) low = mid + 1; else high = mid;
            }
            if (low < transitions.Count && transitions[low].UtcTicks == ticks)
            {
                if (transitions[low] != next) throw Conflict();
                return;
            }
            // Account for the bounded array shift before List.Insert performs it.
            session.Charge(transitions.Count - low + 1L, token);
            transitions.Insert(low, next);
        }
    }

    private static IEnumerable<string> Lines(string text, CalendarSourceZoneSession session, CancellationToken token)
    {
        var logical = new StringBuilder();
        var have = false;
        var index = 0;
        var count = 0;
        while (index < text.Length)
        {
            if (++count > CalendarTemporalLimits.MaximumTimeZoneLines) throw session.ResourceFailure();
            var start = index;
            while (index < text.Length && text[index] is not ('\r' or '\n')) { session.Charge(1, token); index++; }
            var length = index - start;
            if (index < text.Length && text[index++] == '\r' && (index >= text.Length || text[index++] != '\n')) throw Invalid();
            if (length > 0 && text[start] is ' ' or '\t')
            {
                if (!have || logical.Length == 0) throw Invalid();
                start++; length--;
            }
            else
            {
                if (have) { session.Charge(logical.Length, token); yield return logical.ToString(); }
                logical.Clear();
            }
            if (length > CalendarTemporalLimits.MaximumTimeZoneLogicalLineCharacters - logical.Length) throw session.ResourceFailure();
            logical.Append(text, start, length); have = true;
        }
        if (have) { session.Charge(logical.Length, token); yield return logical.ToString(); }
    }

    private static Property ReadProperty(string line, CalendarSourceZoneSession session, CancellationToken token)
    {
        var quoted = false; var colon = -1;
        for (var index = 0; index < line.Length; index++)
        {
            session.Charge(1, token);
            if (line[index] == '"') quoted = !quoted;
            else if (line[index] == ':' && !quoted) { colon = index; break; }
        }
        if (colon <= 0 || quoted) throw Invalid();
        var header = line[..colon];
        var separator = header.IndexOf(';');
        var name = separator < 0 ? header : header[..separator];
        if (!Token(name)) throw Invalid();
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (separator >= 0)
        {
            if (parameters.Count >= 32) throw session.ResourceFailure();
            var end = separator + 1; quoted = false;
            while (end < header.Length)
            {
                session.Charge(1, token);
                if (header[end] == '"') quoted = !quoted;
                else if (header[end] == ';' && !quoted) break;
                end++;
            }
            if (quoted) throw Invalid();
            var segment = header[(separator + 1)..end];
            var equals = segment.IndexOf('=');
            if (equals <= 0) throw Invalid();
            var key = segment[..equals]; var value = segment[(equals + 1)..];
            if (!Token(key) || value.Length == 0 || parameters.ContainsKey(key)) throw Invalid();
            if (value.StartsWith('"'))
            {
                if (value.Length < 2 || !value.EndsWith('"') || value.AsSpan(1, value.Length - 2).Contains('"')) throw Unsupported();
                value = value[1..^1];
            }
            else if (value.IndexOfAny(['"', ',']) >= 0) throw Unsupported();
            if (value.Contains('^')) throw Unsupported();
            parameters.Add(key, value);
            separator = end < header.Length ? end : -1;
        }
        session.Charge(line.Length, token);
        return new(name.ToUpperInvariant(), line[(colon + 1)..], parameters);
    }

    private static void Parameters(Property property, params string[] allowed)
    {
        if (property.Parameters.Keys.Any(key => !allowed.Contains(key, StringComparer.OrdinalIgnoreCase))) throw Unsupported();
    }
    private static void DateTimeType(Property property)
    {
        if (property.Parameters.TryGetValue("VALUE", out var value) && !value.Equals("DATE-TIME", StringComparison.OrdinalIgnoreCase)) throw Unsupported();
    }
    private static DateTime Local(string value)
    {
        if (!DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) throw Invalid();
        return DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
    }
    private static long Utc(string value)
    {
        if (!DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) throw Invalid();
        return parsed.Ticks;
    }
    private static int Offset(string value)
    {
        if (value.Length is not (5 or 7) || value[0] is not ('+' or '-')) throw Invalid();
        for (var index = 1; index < value.Length; index++) if (!char.IsAsciiDigit(value[index])) throw Invalid();
        var hours = (value[1] - '0') * 10 + value[2] - '0';
        var minutes = (value[3] - '0') * 10 + value[4] - '0';
        var seconds = value.Length == 7 ? (value[5] - '0') * 10 + value[6] - '0' : 0;
        if (hours > 23 || minutes > 59 || seconds > 59) throw Invalid();
        var total = hours * 3600 + minutes * 60 + seconds;
        if (value[0] == '-' && total == 0) throw Invalid();
        return value[0] == '-' ? -total : total;
    }
    private static bool Token(string value) => value.Length != 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    private static CalendarSourceZoneFailure Invalid() => new(CalendarTemporalObservationCode.InvalidCustomDefinition);
    private static CalendarSourceZoneFailure Unsupported() => new(CalendarTemporalObservationCode.UnsupportedCustomRule);
    private static CalendarSourceZoneFailure Conflict() => new(CalendarTemporalObservationCode.CustomZoneConflict);
}
