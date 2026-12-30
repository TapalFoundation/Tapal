using System.Globalization;

namespace Tapal.Core.Calendar;

/// <summary>Bounded supported date-selector grammar. Unsupported parts never disappear.</summary>
internal sealed class CalendarOccurrenceRule
{
    internal string Frequency { get; private init; } = "";
    internal int Interval { get; private init; } = 1;
    internal int? Count { get; private init; }
    internal CalendarTemporalValue? Until { get; private init; }
    internal DayOfWeek WeekStart { get; private init; } = DayOfWeek.Monday;
    internal int[] Months { get; private init; } = [];
    internal int[] MonthDays { get; private init; } = [];
    internal (int Ordinal, DayOfWeek Day)[] Days { get; private init; } = [];
    internal int[] Positions { get; private init; } = [];

    internal static CalendarOccurrenceRule Parse(string text, CalendarTemporalValue start, Action charge)
    {
        if (text.Length > 65536) throw Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.ResourceLimit);
        for (var index = 0; index < text.Length; index++) charge();
        var parts = text.Split(';');
        if (parts.Length > 32) throw Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.ResourceLimit);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            charge();
            var i = part.IndexOf('=');
            if (i <= 0 || i == part.Length - 1 || !fields.TryAdd(part[..i].ToUpperInvariant(), part[(i + 1)..].ToUpperInvariant())) Invalid();
        }
        if (!fields.TryGetValue("FREQ", out var freq)) Invalid();
        if (freq is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY")) Unsupported();
        foreach (var key in fields.Keys)
            if (key is not ("FREQ" or "INTERVAL" or "COUNT" or "UNTIL" or "WKST" or "BYMONTH" or "BYMONTHDAY" or "BYDAY" or "BYSETPOS")) Unsupported();
        if (fields.ContainsKey("COUNT") && fields.ContainsKey("UNTIL")) Invalid();
        int Positive(string key, int fallback)
        {
            if (!fields.TryGetValue(key, out var raw)) return fallback;
            var number = 0;
            if (!NumberToken(raw, 10, false) || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0) Invalid();
            return number;
        }
        int[] Numbers(string key, int min, int max)
        {
            if (!fields.TryGetValue(key, out var raw)) return [];
            var tokens = raw.Split(',');
            if (tokens.Length > 512) throw Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.ResourceLimit);
            var values = new SortedSet<int>();
            foreach (var token in tokens)
            {
                charge();
                var n = 0;
                if (!NumberToken(token, key == "BYMONTH" ? 2 : key == "BYSETPOS" ? 3 : 2, key != "BYMONTH") || !int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n) || n == 0 || n < min || n > max) Invalid();
                for (var comparison = 0; comparison < 10; comparison++) charge();
                values.Add(n);
            }
            return values.ToArray();
        }
        var days = new List<(int, DayOfWeek)>();
        if (fields.TryGetValue("BYDAY", out var dayText))
        {
            var tokens = dayText.Split(',');
            if (tokens.Length > 512) throw Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.ResourceLimit);
            foreach (var token in tokens)
            {
                charge();
                if (token.Length < 2) Invalid();
                var weekday = Day(token[^2..]);
                var ordinal = 0;
                if (token.Length > 2 && (!NumberToken(token[..^2], 2, true) || !int.TryParse(token.AsSpan(0, token.Length - 2), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out ordinal) || ordinal is 0 or < -53 or > 53 || freq is not ("MONTHLY" or "YEARLY"))) Invalid();
                foreach (var unused in days) charge();
                if (!days.Contains((ordinal, weekday))) days.Add((ordinal, weekday));
            }
        }
        var monthDays = Numbers("BYMONTHDAY", -31, 31);
        if (freq == "WEEKLY" && monthDays.Length > 0) Invalid();
        var positions = Numbers("BYSETPOS", -366, 366);
        if (positions.Length > 0 && !fields.Keys.Any(k => k is "BYMONTH" or "BYMONTHDAY" or "BYDAY")) Invalid();
        CalendarTemporalValue? until = null;
        if (fields.TryGetValue("UNTIL", out var end))
        {
            var kind = start.Kind == CalendarTemporalKind.Zoned ? CalendarTemporalKind.Utc : start.Kind;
            var format = kind == CalendarTemporalKind.Date ? "yyyyMMdd" : kind == CalendarTemporalKind.Utc ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss";
            if (!DateTime.TryParseExact(end, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) Invalid();
            until = new(kind, DateTime.SpecifyKind(date, kind == CalendarTemporalKind.Utc ? DateTimeKind.Utc : DateTimeKind.Unspecified));
        }
        return new()
        {
            Frequency = freq!, Interval = Positive("INTERVAL", 1), Count = fields.ContainsKey("COUNT") ? Positive("COUNT", 1) : null,
            Until = until, WeekStart = fields.TryGetValue("WKST", out var wkst) ? Day(wkst) : DayOfWeek.Monday,
            Months = Numbers("BYMONTH", 1, 12), MonthDays = monthDays, Days = days.ToArray(), Positions = positions
        };
    }

    internal DateTime FirstPeriod(DateTime start)
    {
        var date = start.Date;
        return Frequency switch
        {
            "DAILY" => date,
            "WEEKLY" => date.AddDays(-(((int)date.DayOfWeek - (int)WeekStart + 7) % 7)),
            "MONTHLY" => new(date.Year, date.Month, 1),
            _ => new(date.Year, 1, 1)
        };
    }
    internal DateTime NextPeriod(DateTime period) => Frequency switch
    {
        "DAILY" => period.AddDays(Interval),
        "WEEKLY" => period.AddDays((long)Interval * 7),
        "MONTHLY" => period.AddMonths(Interval),
        _ => period.AddYears(Interval)
    };
    internal IEnumerable<DateTime> Dates(DateTime period, DateTime start, Action charge)
    {
        var length = Frequency switch
        {
            "DAILY" => 1, "WEEKLY" => 7, "MONTHLY" => DateTime.DaysInMonth(period.Year, period.Month),
            _ => DateTime.IsLeapYear(period.Year) ? 366 : 365
        };
        for (var i = 0; i < length; i++)
        {
            charge();
            for (var scan = 0; scan < Months.Length + MonthDays.Length + Days.Length; scan++) charge();
            var date = period.AddDays(i);
            if (Months.Length > 0 && !Months.Contains(date.Month)) continue;
            var dim = DateTime.DaysInMonth(date.Year, date.Month);
            if (MonthDays.Length > 0 && !MonthDays.Any(d => d > 0 ? d == date.Day : dim + d + 1 == date.Day)) continue;
            if (Days.Length > 0 && !Days.Any(d => Matches(date, d))) continue;
            if (Frequency == "WEEKLY" && Days.Length == 0 && date.DayOfWeek != start.DayOfWeek) continue;
            if ((Frequency is "MONTHLY" or "YEARLY") && MonthDays.Length == 0 && Days.Length == 0 && date.Day != start.Day) continue;
            if (Frequency == "YEARLY" && Months.Length == 0 && MonthDays.Length == 0 && Days.Length == 0 && date.Month != start.Month) continue;
            yield return date.AddTicks(start.TimeOfDay.Ticks);
        }
    }
    private bool Matches(DateTime date, (int Ordinal, DayOfWeek Day) selector)
    {
        if (date.DayOfWeek != selector.Day) return false;
        if (selector.Ordinal == 0) return true;
        var annual = Frequency == "YEARLY" && Months.Length == 0;
        var first = annual ? new DateTime(date.Year, 1, 1) : new DateTime(date.Year, date.Month, 1);
        var last = annual ? new DateTime(date.Year, 12, 31) : new DateTime(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
        var forward = (int)(date - first).TotalDays / 7 + 1;
        var backward = (int)(last - date).TotalDays / 7 + 1;
        return selector.Ordinal > 0 ? forward == selector.Ordinal : backward == -selector.Ordinal;
    }
    private static bool NumberToken(string value, int maximumDigits, bool signed)
    {
        var offset = signed && value.Length > 0 && (value[0] is '+' or '-') ? 1 : 0;
        if (value.Length - offset is <= 0 || value.Length - offset > maximumDigits) return false;
        for (var i = offset; i < value.Length; i++) if (value[i] is < '0' or > '9') return false;
        return true;
    }
    private static DayOfWeek Day(string value) => value switch
    {
        "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday, "WE" => DayOfWeek.Wednesday,
        "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday, "SA" => DayOfWeek.Saturday,
        "SU" => DayOfWeek.Sunday, _ => throw Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.InvalidRule)
    };
    private static void Invalid() => throw Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.InvalidRule);
    private static void Unsupported() => throw Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.UnsupportedRule);
    private static CalendarOccurrenceFailure Fail(CalendarOccurrenceStatus status, CalendarOccurrenceObservationCode code) => new(status, code);
}
