using System.Globalization;

namespace Tapal.Core.Calendar;

public sealed partial class IcsCalendarService
{
    private sealed partial class BoundedIcsParser
    {
        private string RecurrenceRule(Property property, CalendarTemporalValue start, DateTimeOffset startsAt)
        {
            RequireParameters(property);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in Parts(property.Value, ';', 32))
            {
                var equal = part.IndexOf('=');
                if (equal <= 0 || equal == part.Length - 1) Invalid("Malformed recurrence rule part.");
                var name = part[..equal].ToUpperInvariant();
                if (!Token(name) || !values.TryAdd(name, part[(equal + 1)..].ToUpperInvariant())) Invalid("Repeated or malformed recurrence rule part.");
            }
            if (!values.TryGetValue("FREQ", out var frequency)) Invalid("A recurrence frequency is required.");
            if (frequency is not ("SECONDLY" or "MINUTELY" or "HOURLY" or "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"))
                Invalid("Invalid recurrence frequency.");
            if (values.ContainsKey("COUNT") && values.ContainsKey("UNTIL")) Invalid("COUNT and UNTIL cannot both occur.");
            foreach (var (name, value) in values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (name)
                {
                    case "FREQ": break;
                    case "COUNT":
                    case "INTERVAL":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var positive) || positive <= 0)
                            Invalid("Recurrence counts and intervals must be positive supported integers.");
                        break;
                    case "UNTIL":
                        var untilParameters = new Dictionary<string, string>();
                        if (start.Kind == CalendarTemporalKind.Date) untilParameters.Add("VALUE", "DATE");
                        var until = TemporalValue(new("UNTIL", value, untilParameters));
                        var expectedKind = start.Kind == CalendarTemporalKind.Zoned ? CalendarTemporalKind.Utc : start.Kind;
                        if (until.Kind != expectedKind) Invalid("Recurrence UNTIL has a different temporal value type from DTSTART.");
                        var precedesStart = until.Kind == CalendarTemporalKind.Utc
                            ? new DateTimeOffset(until.Value) < startsAt
                            : until.Value < start.Value;
                        if (precedesStart) Invalid("Recurrence UNTIL precedes DTSTART.");
                        break;
                    case "WKST":
                        if (!Weekday(value)) Invalid("Invalid recurrence week start.");
                        break;
                    case "BYDAY":
                        foreach (var day in Parts(value, ',', 512))
                        {
                            if (day.Length < 2 || !Weekday(day[^2..])) Invalid("Invalid recurrence weekday.");
                            if (day.Length > 2)
                            {
                                if (frequency is not ("MONTHLY" or "YEARLY") ||
                                    !int.TryParse(day.AsSpan(0, day.Length - 2), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ordinal) ||
                                    ordinal is 0 or < -53 or > 53) Invalid("Invalid ordinal recurrence weekday.");
                                if (frequency == "YEARLY" && values.ContainsKey("BYWEEKNO")) Invalid("Ordinal BYDAY conflicts with BYWEEKNO.");
                            }
                        }
                        break;
                    case "BYSECOND": ValidateNumbers(value, 0, 60, false); break;
                    case "BYMINUTE": ValidateNumbers(value, 0, 59, false); break;
                    case "BYHOUR": ValidateNumbers(value, 0, 23, false); break;
                    case "BYMONTH": ValidateNumbers(value, 1, 12, false); break;
                    case "BYMONTHDAY":
                        if (frequency == "WEEKLY") Invalid("BYMONTHDAY is incompatible with weekly recurrence.");
                        ValidateNumbers(value, -31, 31, true); break;
                    case "BYYEARDAY":
                        if (frequency is "DAILY" or "WEEKLY" or "MONTHLY") Invalid("BYYEARDAY is incompatible with this recurrence frequency.");
                        ValidateNumbers(value, -366, 366, true); break;
                    case "BYWEEKNO":
                        if (frequency != "YEARLY") Invalid("BYWEEKNO requires yearly recurrence.");
                        ValidateNumbers(value, -53, 53, true); break;
                    case "BYSETPOS":
                        if (!values.Keys.Any(key => key.StartsWith("BY", StringComparison.Ordinal) && key != "BYSETPOS"))
                            Invalid("BYSETPOS requires another BY rule part.");
                        ValidateNumbers(value, -366, 366, true); break;
                    default: Unsupported("This recurrence extension needs explicit representation and expansion support."); break;
                }
            }
            // Preserve the source rule. This primitive does not assert the UI's
            // existing fixed-offset recurrence engine can expand every valid rule.
            return property.Value;
        }

        private void ValidateNumbers(string value, int minimum, int maximum, bool rejectZero)
        {
            foreach (var item in Parts(value, ',', 512))
                if (!int.TryParse(item, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ||
                    number < minimum || number > maximum || (rejectZero && number == 0)) Invalid("Invalid recurrence list number.");
        }

        private IEnumerable<string> Parts(string value, char delimiter, int maximum)
        {
            var count = 0;
            var start = 0;
            for (var index = 0; index <= value.Length; index++)
            {
                Tick();
                if (index < value.Length && value[index] != delimiter) continue;
                if (++count > maximum) Limit("Recurrence part/list limit exceeded.");
                if (index == start) Invalid("An empty recurrence rule part is unsupported.");
                yield return value[start..index];
                start = index + 1;
            }
        }

        private static bool Weekday(string value) => value is "MO" or "TU" or "WE" or "TH" or "FR" or "SA" or "SU";
    }
}
