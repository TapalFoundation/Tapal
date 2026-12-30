using System.Globalization;

namespace Tapal.Core.Calendar;

public enum IcsGenerationFailureReason { UnsupportedTemporalForm, TimeZoneCoverageLimit, UnsupportedTimeZoneRules, OutputLimitExceeded }
public sealed class IcsGenerationException(IcsGenerationFailureReason reason, string message) : NotSupportedException(message)
{
    public IcsGenerationFailureReason Reason { get; } = reason;
}

public sealed partial class IcsCalendarService
{
    // Finite observances for the referenced interval, never an inferred infinite
    // recurrence definition. Null-Temporal callers retain the legacy generator.
    private static IReadOnlyList<string> SystemZoneIntervalLines(string id, DateTimeOffset first, DateTimeOffset last, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CalendarTimeZoneIds.TryFindForIcsGeneration(id, out var zone, out _)) throw ZoneUnsupported();
        if (last < first || last - first > TimeSpan.FromDays(3660) ||
            first.Year < 3 || last.Year > 9997)
            throw new IcsGenerationException(IcsGenerationFailureReason.TimeZoneCoverageLimit, "Time-zone export requires a supported bounded date interval.");
        var lower = first.UtcDateTime.AddDays(-2);
        var upper = last.UtcDateTime.AddDays(2);
        var rules = zone.GetAdjustmentRules();
        cancellationToken.ThrowIfCancellationRequested();
        if (rules.Length > 4096) throw ZoneLimit();
        var offsets = new HashSet<TimeSpan> { zone.BaseUtcOffset };
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Public Unix rules reconstruct local transitions from raw UTC
            // boundaries using the base offset (and daylight delta), whereas
            // Windows transitions use the effective base delta as well.
            offsets.Add(zone.BaseUtcOffset + rule.BaseUtcOffsetDelta);
            offsets.Add(zone.BaseUtcOffset + rule.BaseUtcOffsetDelta + rule.DaylightDelta);
            offsets.Add(zone.BaseUtcOffset + rule.DaylightDelta);
            if (offsets.Count > 256) throw ZoneLimit();
        }
        var candidates = new SortedSet<long>();
        var work = 0;
        foreach (var rule in rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rule.DateEnd.Year < lower.Year - 1 || rule.DateStart.Year > upper.Year + 1) continue;
            AddLocal(rule.DateStart);
            if (rule.DateEnd.Date < DateTime.MaxValue.Date) AddLocal(rule.DateEnd.Date.AddDays(1));
            for (var year = Math.Max(lower.Year - 1, rule.DateStart.Year); year <= Math.Min(upper.Year + 1, rule.DateEnd.Year); year++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                AddTransition(year, rule.DaylightTransitionStart);
                AddTransition(year, rule.DaylightTransitionEnd);
            }
        }
        var result = new List<string>
        {
            // The outer generated-line writer folds this once by Unicode scalar.
            "BEGIN:VTIMEZONE", "TZID:" + EscapeText(id),
            "X-TAPAL-COVERAGE-START:" + lower.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture),
            "TZUNTIL:" + upper.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture),
            "X-TAPAL-COVERAGE-END:" + upper.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)
        };
        var outputCharacters = result.Sum(line => line.Length + 2);
        var initial = zone.GetUtcOffset(new DateTimeOffset(lower));
        AddObservance(lower, initial, initial);
        var expected = initial;
        foreach (var ticks in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instant = new DateTimeOffset(ticks, TimeSpan.Zero);
            var before = zone.GetUtcOffset(instant.AddTicks(-1));
            var after = zone.GetUtcOffset(instant);
            if (before == after) continue;
            if (ticks % TimeSpan.TicksPerSecond != 0) throw ZoneUnsupported();
            if (before != expected) throw ZoneUnsupported();
            AddObservance(instant.UtcDateTime, before, after);
            expected = after;
        }
        if (zone.GetUtcOffset(new DateTimeOffset(upper.AddTicks(-1))) != expected) throw ZoneUnsupported();
        AddLine("END:VTIMEZONE");
        return result.AsReadOnly();

        void AddTransition(int year, TimeZoneInfo.TransitionTime transition)
        {
            if (transition.Month is < 1 or > 12) throw ZoneUnsupported();
            DateTime date;
            if (transition.IsFixedDateRule)
                date = new DateTime(year, transition.Month, Math.Min(transition.Day, DateTime.DaysInMonth(year, transition.Month)));
            else
            {
                var firstDay = new DateTime(year, transition.Month, 1);
                var day = 1 + (((int)transition.DayOfWeek - (int)firstDay.DayOfWeek + 7) % 7) + (transition.Week - 1) * 7;
                if (day > DateTime.DaysInMonth(year, transition.Month)) day -= 7;
                date = new DateTime(year, transition.Month, day);
            }
            var time = transition.TimeOfDay.TimeOfDay;
            var remainder = time.Ticks % TimeSpan.TicksPerSecond;
            // Unix public rules truncate an inclusive end to .999 seconds.
            // Probe that instant AND its following millisecond. Any actual
            // subsecond offset change remains unrepresentable and fails below.
            var local = date.Add(time);
            AddLocal(local);
            if (remainder == 999 * TimeSpan.TicksPerMillisecond && local <= DateTime.MaxValue.AddMilliseconds(-1))
                AddLocal(local.AddMilliseconds(1));
        }

        void AddLocal(DateTime local)
        {
            foreach (var offset in offsets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++work > 65536) throw ZoneLimit();
                var ticks = local.Ticks - offset.Ticks;
                if (ticks <= lower.Ticks || ticks >= upper.Ticks) continue;
                candidates.Add(ticks);
            }
        }

        void AddObservance(DateTime utc, TimeSpan before, TimeSpan after)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Count + 6 > CalendarTemporalLimits.MaximumTimeZoneLines) throw ZoneLimit();
            var kind = zone.IsDaylightSavingTime(new DateTimeOffset(utc)) ? "DAYLIGHT" : "STANDARD";
            var local = utc.Add(before);
            AddLine("BEGIN:" + kind);
            AddLine("DTSTART:" + local.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            AddLine("TZOFFSETFROM:" + Offset(before));
            AddLine("TZOFFSETTO:" + Offset(after));
            AddLine("END:" + kind);
        }

        void AddLine(string line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (line.Length + 2 > CalendarTemporalLimits.MaximumTimeZoneCharacters - outputCharacters) throw ZoneLimit();
            outputCharacters += line.Length + 2;
            result.Add(line);
        }
    }

    private static string Offset(TimeSpan offset)
    {
        if (offset.Ticks % TimeSpan.TicksPerSecond != 0 || offset.Duration() >= TimeSpan.FromHours(24)) throw ZoneUnsupported();
        var absolute = offset.Duration();
        return (offset < TimeSpan.Zero ? "-" : "+") + ((int)absolute.TotalHours).ToString("00", CultureInfo.InvariantCulture) +
            absolute.Minutes.ToString("00", CultureInfo.InvariantCulture) + (absolute.Seconds == 0 ? "" : absolute.Seconds.ToString("00", CultureInfo.InvariantCulture));
    }

    private static IcsGenerationException ZoneUnsupported() => new(IcsGenerationFailureReason.UnsupportedTimeZoneRules,
        "This system time-zone rule shape cannot be exported with verified finite observances.");
    private static IcsGenerationException ZoneLimit() => new(IcsGenerationFailureReason.TimeZoneCoverageLimit,
        "Time-zone export exceeds the bounded rule or transition budget.");
}
