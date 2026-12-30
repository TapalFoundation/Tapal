using System.Globalization;

namespace Tapal.Core.Calendar;

public static class IcsTimeZoneComponent
{
    private const int MaximumZoneTextCharacters = 64 * 1024;

    public static IReadOnlyList<string> BuildLines(
        string? timeZoneId,
        DateTimeOffset referenceTime)
    {
        if (timeZoneId?.Length > MaximumZoneTextCharacters) throw ZoneTextLimit();
        if (string.IsNullOrWhiteSpace(timeZoneId) ||
            !CalendarTimeZoneIds.TryFindForIcsGeneration(timeZoneId, out var timeZone, out var normalizedId))
        {
            return [];
        }
        if (normalizedId.Length > MaximumZoneTextCharacters ||
            timeZone.StandardName.Length > MaximumZoneTextCharacters ||
            timeZone.DaylightName.Length > MaximumZoneTextCharacters)
            throw ZoneTextLimit();

        var lines = new List<string>
        {
            "BEGIN:VTIMEZONE",
            $"TZID:{normalizedId}",
            $"X-LIC-LOCATION:{normalizedId}"
        };

        var rule = FindRule(timeZone, referenceTime);
        if (rule is null || rule.DaylightDelta == TimeSpan.Zero)
        {
            AddFixedOffsetComponent(lines, timeZone, referenceTime);
        }
        else
        {
            AddTransitionComponent(
                lines,
                "DAYLIGHT",
                timeZone.DaylightName,
                timeZone.BaseUtcOffset,
                timeZone.BaseUtcOffset + rule.DaylightDelta,
                rule.DaylightTransitionStart,
                rule);
            AddTransitionComponent(
                lines,
                "STANDARD",
                timeZone.StandardName,
                timeZone.BaseUtcOffset + rule.DaylightDelta,
                timeZone.BaseUtcOffset,
                rule.DaylightTransitionEnd,
                rule);
        }

        lines.Add("END:VTIMEZONE");
        return lines;
    }

    private static IcsGenerationException ZoneTextLimit() =>
        new(IcsGenerationFailureReason.OutputLimitExceeded, "Time-zone text exceeds the bounded export limit.");

    private static void AddFixedOffsetComponent(
        ICollection<string> lines,
        TimeZoneInfo timeZone,
        DateTimeOffset referenceTime)
    {
        var localTime = TimeZoneInfo.ConvertTime(referenceTime, timeZone).DateTime;
        var offset = timeZone.GetUtcOffset(localTime);
        lines.Add("BEGIN:STANDARD");
        lines.Add("DTSTART:19700101T000000");
        lines.Add($"TZOFFSETFROM:{FormatOffset(offset)}");
        lines.Add($"TZOFFSETTO:{FormatOffset(offset)}");
        lines.Add($"TZNAME:{EscapeText(timeZone.StandardName)}");
        lines.Add("END:STANDARD");
    }

    private static void AddTransitionComponent(
        ICollection<string> lines,
        string componentName,
        string timeZoneName,
        TimeSpan offsetFrom,
        TimeSpan offsetTo,
        TimeZoneInfo.TransitionTime transition,
        TimeZoneInfo.AdjustmentRule rule)
    {
        var startYear = Math.Max(1970, rule.DateStart.Year);
        lines.Add($"BEGIN:{componentName}");
        lines.Add($"DTSTART:{TransitionDateTime(startYear, transition):yyyyMMdd'T'HHmmss}");
        lines.Add($"TZOFFSETFROM:{FormatOffset(offsetFrom)}");
        lines.Add($"TZOFFSETTO:{FormatOffset(offsetTo)}");
        lines.Add($"TZNAME:{EscapeText(timeZoneName)}");
        lines.Add(TransitionRule(transition));
        lines.Add($"END:{componentName}");
    }

    private static TimeZoneInfo.AdjustmentRule? FindRule(
        TimeZoneInfo timeZone,
        DateTimeOffset referenceTime)
    {
        var localDate = TimeZoneInfo.ConvertTime(referenceTime, timeZone).Date;
        var rules = timeZone.GetAdjustmentRules();
        if (rules.Length > 4096)
            throw new IcsGenerationException(IcsGenerationFailureReason.TimeZoneCoverageLimit,
                "Time-zone export exceeds the bounded rule budget.");
        TimeZoneInfo.AdjustmentRule? selected = null;
        foreach (var rule in rules)
            if (rule.DateStart <= localDate && rule.DateEnd >= localDate &&
                (selected is null || rule.DateStart > selected.DateStart)) selected = rule;
        return selected;
    }

    private static DateTime TransitionDateTime(
        int year,
        TimeZoneInfo.TransitionTime transition)
    {
        DateTime date;
        if (transition.IsFixedDateRule)
        {
            var day = Math.Min(transition.Day, DateTime.DaysInMonth(year, transition.Month));
            date = new DateTime(year, transition.Month, day);
        }
        else
        {
            date = FloatingTransitionDate(year, transition);
        }

        return date.Date + transition.TimeOfDay.TimeOfDay;
    }

    private static DateTime FloatingTransitionDate(
        int year,
        TimeZoneInfo.TransitionTime transition)
    {
        if (transition.Week == 5)
        {
            var lastDay = new DateTime(year, transition.Month, DateTime.DaysInMonth(year, transition.Month));
            var offset = ((int)lastDay.DayOfWeek - (int)transition.DayOfWeek + 7) % 7;
            return lastDay.AddDays(-offset);
        }

        var firstDay = new DateTime(year, transition.Month, 1);
        var firstOffset = ((int)transition.DayOfWeek - (int)firstDay.DayOfWeek + 7) % 7;
        return firstDay.AddDays(firstOffset + ((transition.Week - 1) * 7));
    }

    private static string TransitionRule(TimeZoneInfo.TransitionTime transition)
    {
        var month = transition.Month.ToString(CultureInfo.InvariantCulture);
        if (transition.IsFixedDateRule)
        {
            return $"RRULE:FREQ=YEARLY;BYMONTH={month};BYMONTHDAY={transition.Day.ToString(CultureInfo.InvariantCulture)}";
        }

        var week = transition.Week == 5
            ? "-1"
            : transition.Week.ToString(CultureInfo.InvariantCulture);
        return $"RRULE:FREQ=YEARLY;BYMONTH={month};BYDAY={week}{DayOfWeekCode(transition.DayOfWeek)}";
    }

    private static string FormatOffset(TimeSpan offset)
    {
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var absolute = offset.Duration();
        return $"{sign}{((int)absolute.TotalHours).ToString("00", CultureInfo.InvariantCulture)}{absolute.Minutes.ToString("00", CultureInfo.InvariantCulture)}";
    }

    private static string EscapeText(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\r\n", "\\n", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\n", StringComparison.Ordinal);

    private static string DayOfWeekCode(DayOfWeek dayOfWeek) =>
        dayOfWeek switch
        {
            DayOfWeek.Monday => "MO",
            DayOfWeek.Tuesday => "TU",
            DayOfWeek.Wednesday => "WE",
            DayOfWeek.Thursday => "TH",
            DayOfWeek.Friday => "FR",
            DayOfWeek.Saturday => "SA",
            _ => "SU"
        };
}
