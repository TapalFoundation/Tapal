using System.Globalization;

namespace Tapal.Core.Calendar;

/// <summary>A deliberately bounded YEARLY subset for VTIMEZONE observances, not VEVENT expansion.</summary>
internal sealed class CalendarSourceZoneYearlyRule
{
    private readonly record struct Weekday(DayOfWeek Day, int Ordinal);
    private readonly int[]? months, monthDays, hours, minutes, seconds, setPositions;
    private readonly Weekday[]? weekdays;
    internal int Interval { get; }
    internal int? Count { get; }
    internal long? UntilUtcTicks { get; }

    private CalendarSourceZoneYearlyRule(int interval, int? count, long? until,
        int[]? months, int[]? monthDays, Weekday[]? weekdays,
        int[]? hours, int[]? minutes, int[]? seconds, int[]? setPositions)
    {
        Interval = interval; Count = count; UntilUtcTicks = until;
        this.months = months; this.monthDays = monthDays; this.weekdays = weekdays;
        this.hours = hours; this.minutes = minutes; this.seconds = seconds; this.setPositions = setPositions;
    }

    internal static CalendarSourceZoneYearlyRule Parse(string value, DateTime start,
        int offsetFromSeconds, CalendarSourceZoneSession session, CancellationToken token)
    {
        var parts = new Dictionary<string, string>(StringComparer.Ordinal);
        var position = 0;
        for (var index = 0; index <= value.Length; index++)
        {
            session.Charge(1, token);
            if (index < value.Length && value[index] != ';') continue;
            if (index == position) throw Invalid();
            if (parts.Count >= session.Limits.MaximumAnnualRuleParts) throw session.ResourceFailure();
            var part = value[position..index];
            var equals = part.IndexOf('=');
            if (equals <= 0 || equals == part.Length - 1 || part.AsSpan(equals + 1).Contains('=')) throw Invalid();
            var key = part[..equals];
            foreach (var character in key)
            {
                session.Charge(1, token);
                if (!char.IsAsciiLetter(character)) throw Invalid();
            }
            session.Charge((long)part.Length * (parts.Count + 2), token);
            if (!parts.TryAdd(key.ToUpperInvariant(), part[(equals + 1)..])) throw Invalid();
            position = index + 1;
        }
        if (!parts.TryGetValue("FREQ", out var frequency)) throw Invalid();
        if (!frequency.Equals("YEARLY", StringComparison.OrdinalIgnoreCase)) throw Unsupported();
        int interval = 1; int? count = null; long? until = null;
        int[]? months = null, monthDays = null, hours = null, minutes = null, seconds = null, setPositions = null;
        Weekday[]? weekdays = null;
        var listValues = 0;
        foreach (var part in parts)
        {
            session.Charge(1, token);
            switch (part.Key)
            {
                case "FREQ": break;
                case "INTERVAL": interval = Number(part.Value, 1, int.MaxValue, false); break;
                case "COUNT": count = Number(part.Value, 1, int.MaxValue, false); break;
                case "UNTIL":
                    session.Charge(part.Value.Length, token);
                    if (part.Value.Length != 16 || part.Value[8] != 'T' || part.Value[15] != 'Z' ||
                        !DateTime.TryParseExact(part.Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var end)) throw Invalid();
                    for (var digit = 0; digit < part.Value.Length; digit++)
                        if (digit is not (8 or 15) && !char.IsAsciiDigit(part.Value[digit])) throw Invalid();
                    until = end.Ticks;
                    break;
                case "BYMONTH": months = Numbers(part.Value, 1, 12, false, 2); break;
                case "BYMONTHDAY": monthDays = Numbers(part.Value, -31, 31, true, 2); break;
                case "BYHOUR": hours = Numbers(part.Value, 0, 23, false, 2); break;
                case "BYMINUTE": minutes = Numbers(part.Value, 0, 59, false, 2); break;
                case "BYSECOND":
                    seconds = Numbers(part.Value, 0, 60, false, 2);
                    if (Array.IndexOf(seconds, 60) >= 0) throw Unsupported(); // DateTime cannot retain leap seconds.
                    break;
                case "BYSETPOS": setPositions = Numbers(part.Value, -366, 366, true, 3); break;
                case "BYDAY":
                    var days = new List<Weekday>();
                    foreach (var item in Items(part.Value))
                    {
                        if (item.Length < 2) throw Invalid();
                        var day = Day(item[^2..]);
                        var ordinal = item.Length == 2 ? 0 : Number(item[..^2], -53, 53, true, 2);
                        var next = new Weekday(day, ordinal);
                        var found = false;
                        foreach (var previous in days)
                        {
                            session.Charge(1, token);
                            if (previous == next) { found = true; break; }
                        }
                        if (!found) days.Add(next);
                    }
                    session.Charge(days.Count, token);
                    weekdays = days.ToArray();
                    break;
                case "WKST": _ = Day(part.Value); break; // No week-based selector is supported here.
                default: throw Unsupported();
            }
        }
        if (count is not null && until is not null) throw Invalid();
        if (setPositions is not null && months is null && monthDays is null && weekdays is null &&
            hours is null && minutes is null && seconds is null) throw Invalid();
        var rule = new CalendarSourceZoneYearlyRule(interval, count, until, months, monthDays, weekdays,
            hours, minutes, seconds, setPositions);
        // RFC 5545 leaves unsynchronised DTSTART/rule sets undefined. Do not
        // silently add a DTSTART that cannot be selected by the declared rule.
        if (!Includes(rule.GenerateYear(start, start.Year, session, token), start)) throw Invalid();
        if (until is { } last)
        {
            var startUtc = start.Ticks - offsetFromSeconds * TimeSpan.TicksPerSecond;
            var localTicks = last + offsetFromSeconds * TimeSpan.TicksPerSecond;
            if (last < startUtc || localTicks < DateTime.MinValue.Ticks || localTicks > DateTime.MaxValue.Ticks) throw Invalid();
            var local = new DateTime(localTicks, DateTimeKind.Unspecified);
            // VTIMEZONE UNTIL is the actual final onset, unlike a general
            // event cutoff. Prove synchrony in its one interval, not by eagerly
            // generating every intervening year during source compilation.
            if (!Includes(rule.GenerateYear(start, local.Year, session, token), local)) throw Invalid();
        }
        return rule;

        bool Includes(IReadOnlyList<DateTime> candidates, DateTime candidate)
        {
            foreach (var item in candidates)
            {
                session.Charge(1, token);
                if (item == candidate) return true;
            }
            return false;
        }

        IEnumerable<string> Items(string list)
        {
            var beginning = 0;
            for (var index = 0; index <= list.Length; index++)
            {
                session.Charge(1, token);
                if (index < list.Length && list[index] != ',') continue;
                if (index == beginning) throw Invalid();
                if (listValues >= session.Limits.MaximumAnnualListValues) throw session.ResourceFailure();
                listValues++;
                session.Charge(index - beginning, token);
                yield return list[beginning..index];
                beginning = index + 1;
            }
        }

        int[] Numbers(string list, int minimum, int maximum, bool signed, int maximumDigits)
        {
            var result = new List<int>();
            foreach (var item in Items(list))
            {
                var number = Number(item, minimum, maximum, signed, maximumDigits);
                var insertion = 0;
                while (insertion < result.Count)
                {
                    session.Charge(1, token);
                    if (result[insertion] >= number) break;
                    insertion++;
                }
                if (insertion < result.Count && result[insertion] == number) continue;
                session.Charge(result.Count - insertion + 1L, token);
                result.Insert(insertion, number);
            }
            session.Charge(result.Count, token);
            return result.ToArray();
        }

        int Number(string number, int minimum, int maximum, bool signed, int maximumDigits = int.MaxValue)
        {
            var index = 0; var sign = 1;
            if (signed && number.Length != 0 && number[0] is '+' or '-')
            { if (number[0] == '-') sign = -1; index++; }
            if (index == number.Length || number.Length - index > maximumDigits) throw Invalid();
            long parsed = 0;
            for (; index < number.Length; index++)
            {
                session.Charge(1, token);
                if (!char.IsAsciiDigit(number[index])) throw Invalid();
                parsed = parsed * 10 + number[index] - '0';
                if (parsed > int.MaxValue) throw Invalid();
            }
            var result = (int)parsed * sign;
            if (result < minimum || result > maximum || (signed && result == 0)) throw Invalid();
            return result;
        }

        DayOfWeek Day(string day)
        {
            session.Charge(day.Length, token);
            return day.ToUpperInvariant() switch
            {
                "SU" => DayOfWeek.Sunday, "MO" => DayOfWeek.Monday, "TU" => DayOfWeek.Tuesday,
                "WE" => DayOfWeek.Wednesday, "TH" => DayOfWeek.Thursday, "FR" => DayOfWeek.Friday,
                "SA" => DayOfWeek.Saturday, _ => throw Invalid()
            };
        }
    }

    /// <summary>Full active-year set after BYSETPOS, before DTSTART clipping or COUNT/UNTIL application.</summary>
    internal IReadOnlyList<DateTime> GenerateYear(DateTime start, int year,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        session.AddAnnualPeriod(token);
        if (year is < 1 or > 9999) throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.OutOfRange);
        if (year < start.Year || (year - start.Year) % Interval != 0) return Array.Empty<DateTime>();
        session.AdmitOwnedMemory(1024); // Every actual annual interval: fixed lists/default selectors/wrappers.
        var dates = new List<DateTime>();
        for (var month = 1; month <= 12; month++)
        {
            session.Charge(1, token);
            if (months is not null ? !Contains(months, month) : monthDays is null && weekdays is null && month != start.Month) continue;
            var daysInMonth = DateTime.DaysInMonth(year, month);
            for (var day = 1; day <= daysInMonth; day++)
            {
                session.Charge(1, token);
                if (monthDays is not null && !MonthDayMatches(day, daysInMonth)) continue;
                var date = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Unspecified);
                if (weekdays is not null && !WeekdayMatches(date, daysInMonth)) continue;
                if (monthDays is null && weekdays is null && day != start.Day) continue;
                if (dates.Count == dates.Capacity)
                    session.AdmitOwnedMemory(checked(128L + 8L * Math.Max(4L, (long)dates.Capacity * 2)));
                dates.Add(date);
            }
        }
        var selectedHours = hours ?? [start.Hour];
        var selectedMinutes = minutes ?? [start.Minute];
        var selectedSeconds = seconds ?? [start.Second];
        // At most 366*24*60*60 with admitted selectors: long product cannot
        // overflow. Reject before building a dense intermediate annual set.
        var candidateCount = (long)dates.Count * selectedHours.Length * selectedMinutes.Length * selectedSeconds.Length;
        if (candidateCount > session.Limits.MaximumAnnualCandidatesPerYear || candidateCount > Array.MaxLength) throw session.ResourceFailure();
        session.AdmitOwnedMemory(checked(256L + 8L * candidateCount));
        var candidates = new List<DateTime>((int)candidateCount);
        foreach (var date in dates)
        foreach (var hour in selectedHours)
        foreach (var minute in selectedMinutes)
        foreach (var second in selectedSeconds)
        {
            session.Charge(1, token);
            candidates.Add(date.AddTicks(((long)hour * 3600 + minute * 60 + second) * TimeSpan.TicksPerSecond));
        }
        if (setPositions is null)
        {
            session.Charge(candidates.Count, token);
            session.AdmitOwnedMemory(checked(256L + 8L * candidates.Count));
            return Array.AsReadOnly(candidates.ToArray());
        }
        // Select within the complete YEARLY interval, not within a month or
        // the truncated first year. Negative positions are relative to its end.
        var indices = new List<int>();
        foreach (var position in setPositions)
        {
            session.Charge(1, token);
            var index = position > 0 ? position - 1 : candidates.Count + position;
            if (index < 0 || index >= candidates.Count) continue;
            var insertion = 0;
            while (insertion < indices.Count)
            {
                session.Charge(1, token);
                if (indices[insertion] >= index) break;
                insertion++;
            }
            if (insertion < indices.Count && indices[insertion] == index) continue;
            session.Charge(indices.Count - insertion + 1L, token);
            if (indices.Count == indices.Capacity)
                session.AdmitOwnedMemory(checked(128L + 4L * Math.Max(4L, (long)indices.Capacity * 2)));
            indices.Insert(insertion, index);
        }
        session.Charge(indices.Count, token);
        session.AdmitOwnedMemory(checked(256L + 8L * indices.Count));
        var selected = new DateTime[indices.Count];
        for (var index = 0; index < indices.Count; index++) selected[index] = candidates[indices[index]];
        return Array.AsReadOnly(selected);

        bool Contains(int[] values, int wanted)
        {
            foreach (var value in values)
            {
                session.Charge(1, token);
                if (value == wanted) return true;
            }
            return false;
        }

        bool MonthDayMatches(int day, int length)
        {
            foreach (var value in monthDays!)
            {
                session.Charge(1, token);
                if (day == (value > 0 ? value : length + value + 1)) return true;
            }
            return false;
        }

        bool WeekdayMatches(DateTime date, int length)
        {
            foreach (var value in weekdays!)
            {
                session.Charge(1, token);
                if (date.DayOfWeek != value.Day) continue;
                if (value.Ordinal == 0) return true;
                var day = months is null ? date.DayOfYear : date.Day;
                var periodLength = months is null ? (DateTime.IsLeapYear(year) ? 366 : 365) : length;
                var ordinal = value.Ordinal > 0 ? (day - 1) / 7 + 1 : -((periodLength - day) / 7 + 1);
                if (ordinal == value.Ordinal) return true;
            }
            return false;
        }
    }

    private static CalendarSourceZoneFailure Invalid() => new(CalendarTemporalObservationCode.InvalidCustomDefinition);
    private static CalendarSourceZoneFailure Unsupported() => new(CalendarTemporalObservationCode.UnsupportedCustomRule);
}
