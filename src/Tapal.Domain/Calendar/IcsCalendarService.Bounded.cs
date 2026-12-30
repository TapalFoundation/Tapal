using System.Globalization;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public sealed partial class IcsCalendarService
{
    /// <summary>
    /// Bounded complete-source staging. Unsupported temporal/model features hold
    /// the source instead of inventing dates, zones or event identities.
    /// Legacy extraction-oriented parsing remains in the one-argument overload.
    /// </summary>
    public IReadOnlyList<ParsedCalendarInvite> ParseInvites(string content, IcsParseLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return new BoundedIcsParser(limits with { }, cancellationToken).Parse(content);
    }

    private sealed partial class BoundedIcsParser(IcsParseLimits limits, CancellationToken cancellationToken)
    {
        private sealed record Property(string Name, string Value, IReadOnlyDictionary<string, string> Parameters);
        private sealed class Component(string name, int start)
        {
            public string Name { get; } = name;
            public int Start { get; } = start;
            public int End { get; set; }
            public List<Property> Properties { get; } = [];
            public List<Component> Children { get; } = [];
            public List<object> Content { get; } = [];
        }
        private readonly Stack<Component> stack = new();
        private readonly List<Component> calendars = [];
        private int components, events, retained;
        private long work;
        private readonly CalendarSourceZoneSession sourceZoneSession = new();

        internal IReadOnlyList<ParsedCalendarInvite> Parse(string content)
        {
            if (content.Length > limits.MaximumInputCharacters) Limit("Calendar input character limit exceeded.");
            var line = new StringBuilder();
            var index = content.Length > 0 && content[0] == '\uFEFF' ? 1 : 0;
            var physical = 0;
            var haveLine = false;
            var logicalStart = index;
            var logicalEnd = index;
            while (index < content.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++physical > limits.MaximumPhysicalLines) Limit("Calendar physical line limit exceeded.");
                var start = index;
                while (index < content.Length && content[index] is not ('\r' or '\n'))
                {
                    Tick();
                    var c = content[index];
                    if (c == '\u007f' || (c < ' ' && c != '\t') || char.IsLowSurrogate(c)) Invalid("Invalid calendar text scalar.");
                    if (char.IsHighSurrogate(c))
                    {
                        if (index + 1 >= content.Length || !char.IsLowSurrogate(content[index + 1])) Invalid("Invalid calendar text scalar.");
                        index++; Tick();
                    }
                    index++;
                }
                var length = index - start;
                if (index < content.Length && content[index++] == '\r')
                    if (index == content.Length || content[index++] != '\n') Invalid("Bare carriage returns are unsupported.");
                var folded = length > 0 && content[start] is ' ' or '\t';
                if (folded)
                {
                    if (!haveLine || line.Length == 0) Invalid("A folded calendar line lacks preceding content.");
                    start++; length--;
                }
                else
                {
                    if (haveLine) Process(line.ToString(), logicalStart, logicalEnd);
                    line.Clear(); logicalStart = start;
                }
                if (length > limits.MaximumLogicalLineCharacters - line.Length) Limit("Calendar logical line limit exceeded.");
                Charge(length);
                line.Append(content, start, length);
                logicalEnd = index; haveLine = true;
            }
            if (haveLine) Process(line.ToString(), logicalStart, logicalEnd);
            if (stack.Count != 0) Invalid("An iCalendar component is unfinished.");
            if (calendars.Count == 0) Invalid("No complete VCALENDAR was found.");
            var result = new List<ParsedCalendarInvite>();
            foreach (var calendar in calendars)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ProjectCalendar(calendar, content, result);
            }
            cancellationToken.ThrowIfCancellationRequested();
            return Array.AsReadOnly(result.ToArray());
        }

        private void Process(string line, int start, int end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Charge(line.Length);
            if (line.Length == 0 && stack.Count == 0) return;
            var property = ReadProperty(line);
            if (property.Name == "BEGIN")
            {
                if (property.Parameters.Count != 0 || !Token(property.Value)) Invalid("Invalid component begin marker.");
                var name = property.Value.ToUpperInvariant();
                var parent = stack.Count == 0 ? null : stack.Peek();
                var allowed = parent?.Name switch
                {
                    null => name == "VCALENDAR",
                    "VCALENDAR" => name is "VEVENT" or "VTIMEZONE",
                    "VEVENT" => name == "VALARM",
                    "VTIMEZONE" => name is "STANDARD" or "DAYLIGHT",
                    _ => false
                };
                if (!allowed) Unsupported("This calendar component structure is not represented by the local event model.");
                if (++components > limits.MaximumComponents || stack.Count >= limits.MaximumComponentDepth) Limit("Calendar component limit exceeded.");
                if (name == "VEVENT" && ++events > limits.MaximumEvents) Limit("Calendar event limit exceeded.");
                if (name == "VALARM" && parent!.Children.Count >= limits.MaximumAlarmsPerEvent) Limit("Calendar alarm limit exceeded.");
                var component = new Component(name, start);
                if (parent is null)
                {
                    if (calendars.Count >= limits.MaximumCalendars) Limit("Calendar count limit exceeded.");
                    calendars.Add(component);
                }
                else { parent.Children.Add(component); parent.Content.Add(component); }
                stack.Push(component);
            }
            else if (property.Name == "END")
            {
                if (property.Parameters.Count != 0 || stack.Count == 0 || !property.Value.Equals(stack.Peek().Name, StringComparison.OrdinalIgnoreCase)) Invalid("Mismatched calendar component end marker.");
            }
            else
            {
                if (stack.Count == 0) Invalid("Calendar content appears outside VCALENDAR.");
                var component = stack.Peek();
                if (component.Properties.Count >= limits.MaximumPropertiesPerComponent) Limit("Calendar property limit exceeded.");
                component.Properties.Add(property);
            }
            // The content tape preserves child positions, including properties
            // after children. A full zone comparison never silently reorders it.
            Retain(line.Length);
            stack.Peek().Content.Add(line);
            if (property.Name == "END") { stack.Peek().End = end; stack.Pop(); }
        }

        private Property ReadProperty(string line)
        {
            var quoted = false;
            var colon = -1;
            for (var index = 0; index < line.Length; index++)
            {
                Tick();
                if (line[index] == '"') quoted = !quoted;
                else if (line[index] == ':' && !quoted) { colon = index; break; }
            }
            if (colon <= 0 || quoted) Invalid("A calendar content line has no unquoted value separator.");
            var header = line[..colon];
            var valueLength = line.Length - colon - 1;
            if (valueLength > limits.MaximumFieldCharacters) Limit("Calendar field character limit exceeded.");
            var separator = header.IndexOf(';');
            var name = separator < 0 ? header : header[..separator];
            if (!Token(name)) Invalid("Invalid calendar property name.");
            var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (separator >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (parameters.Count >= limits.MaximumParametersPerProperty) Limit("Calendar parameter limit exceeded.");
                var end = separator + 1;
                quoted = false;
                while (end < header.Length)
                {
                    Tick();
                    if (header[end] == '"') quoted = !quoted;
                    else if (header[end] == ';' && !quoted) break;
                    end++;
                }
                if (quoted) Invalid("Unterminated quoted calendar parameter.");
                var segment = header[(separator + 1)..end];
                var equals = segment.IndexOf('=');
                if (equals <= 0) Invalid("Invalid calendar parameter.");
                var key = segment[..equals];
                var parameterValue = segment[(equals + 1)..];
                if (!Token(key) || parameters.ContainsKey(key)) Invalid("Invalid or repeated calendar parameter.");
                if (parameterValue.Length > limits.MaximumFieldCharacters) Limit("Calendar parameter character limit exceeded.");
                if (parameterValue.StartsWith('"'))
                {
                    if (parameterValue.Length < 2 || !parameterValue.EndsWith('"') || parameterValue.AsSpan(1, parameterValue.Length - 2).Contains('"'))
                        Unsupported("Quoted parameter lists require explicit projection support.");
                    parameterValue = parameterValue[1..^1];
                }
                else if (parameterValue.Contains('"') || parameterValue.Contains(':')) Invalid("Invalid unquoted parameter.");
                if (parameterValue.Contains('^')) Unsupported("Caret-encoded calendar parameters require explicit decoding support.");
                Retain(key.Length + parameterValue.Length);
                parameters.Add(key.ToUpperInvariant(), parameterValue);
                separator = end < header.Length ? end : -1;
            }
            Retain(name.Length + valueLength);
            return new(name.ToUpperInvariant(), line[(colon + 1)..], parameters);
        }

        private Dictionary<string, Property> Scalars(Component component, params string[] allowed)
        {
            var result = new Dictionary<string, Property>(StringComparer.Ordinal);
            foreach (var property in component.Properties)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!allowed.Contains(property.Name, StringComparer.Ordinal)) Unsupported("A calendar property has no supported local projection.");
                if (!result.TryAdd(property.Name, property)) Unsupported("Repeated calendar scalar properties require review.");
            }
            return result;
        }

        private void RequireParameters(Property property, params string[] allowed)
        {
            foreach (var parameter in property.Parameters.Keys)
                if (!allowed.Contains(parameter, StringComparer.Ordinal)) Unsupported("A calendar parameter has no supported projection.");
        }

        private string Text(Property property)
        {
            RequireParameters(property, "LANGUAGE", "ALTREP");
            if (property.Parameters.ContainsKey("ALTREP")) Unsupported("Alternate calendar text representations require review.");
            var builder = new StringBuilder();
            for (var index = 0; index < property.Value.Length; index++)
            {
                Tick();
                var c = property.Value[index];
                if (c == '\\')
                {
                    if (++index == property.Value.Length) Invalid("An iCalendar text escape is incomplete.");
                    c = property.Value[index] switch
                    {
                        'n' or 'N' => '\n', '\\' => '\\', ',' => ',', ';' => ';',
                        _ => throw new IcsParseException(IcsParseFailureReason.UnsupportedFeature, "Unsupported calendar text escape.")
                    };
                }
                else if (c is ',' or ';') Invalid("An iCalendar text separator must be escaped.");
                builder.Append(c);
            }
            Retain(builder.Length);
            return builder.ToString();
        }

        private static bool Token(string value) => value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        private static Property Required(Dictionary<string, Property> values, string name) => values.TryGetValue(name, out var value)
            ? value : throw new IcsParseException(IcsParseFailureReason.InvalidStructure, "A required calendar property is missing: " + name + ".");
        private void Retain(int count)
        {
            if (count > limits.MaximumRetainedCharacters - retained) Limit("Calendar retained text limit exceeded.");
            retained += count;
        }
        private void Charge(long count)
        {
            if (count > limits.MaximumWorkUnits - work) Limit("Calendar parser work limit exceeded.");
            work += count;
        }
        private void Tick() { if ((work & 255) == 0) cancellationToken.ThrowIfCancellationRequested(); Charge(1); }
        private static void Invalid(string message) => throw new IcsParseException(IcsParseFailureReason.InvalidStructure, message);
        private static void Unsupported(string message) => throw new IcsParseException(IcsParseFailureReason.UnsupportedFeature, message);
        private static void Limit(string message) => throw new IcsParseException(IcsParseFailureReason.LimitExceeded, message);
    }
}
