using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class CalendarOccurrenceEngineTests
{
    [Fact]
    public void Position_selection_follows_gap_filtering_and_count_uses_selected_valid_slots()
    {
        var zone = SpringGapZone();
        var start = Civil(2026, 2, 8, 2, 30);
        var master = Master(start, "FREQ=MONTHLY;BYMONTHDAY=8,15;BYSETPOS=1;COUNT=3",
            CalendarTemporalKind.Floating);

        // This synthetic zone is owned by the fixture, independent of OS tzdata.
        Assert.True(zone.IsInvalidTime(Civil(2026, 3, 8, 2, 30)));
        var result = Expand(master, Utc(2026, 2, 1), Utc(2026, 5, 1), zone);

        AssertComplete(result,
            Civil(2026, 2, 8, 2, 30), Civil(2026, 3, 15, 2, 30), Civil(2026, 4, 8, 2, 30));
        Assert.Equal(new[] { Utc(2026, 2, 8, 2, 30), Utc(2026, 3, 15, 1, 30), Utc(2026, 4, 8, 1, 30) },
            result.Occurrences.Select(item => item.Timing.StartsAt).ToArray());
    }

    [Fact]
    public void Signed_duplicate_positions_preserve_weekday_filter_and_chronological_count()
    {
        var master = Master(Utc(2026, 1, 1, 9).UtcDateTime,
            "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1,1,1;COUNT=4");

        var result = Expand(master, Utc(2026, 1, 1), Utc(2026, 3, 1));

        AssertComplete(result, Utc(2026, 1, 1, 9).UtcDateTime, Utc(2026, 1, 30, 9).UtcDateTime,
            Utc(2026, 2, 2, 9).UtcDateTime, Utc(2026, 2, 27, 9).UtcDateTime);
        Assert.All(result.Occurrences, item => Assert.DoesNotContain(item.OriginalStart.Value.DayOfWeek,
            new[] { DayOfWeek.Saturday, DayOfWeek.Sunday }));
    }

    [Fact]
    public void Count_is_measured_from_dtstart_before_exclusions_and_the_display_window()
    {
        var master = Master(Utc(2026, 1, 1, 9).UtcDateTime, "FREQ=DAILY;COUNT=3");
        master = master with
        {
            Temporal = master.Temporal! with
            {
                ExclusionDates = new[] { Value(Utc(2026, 1, 1, 9).UtcDateTime),
                    Value(Utc(2026, 1, 2, 9).UtcDateTime) }
            }
        };

        var result = Expand(master, Utc(2026, 1, 2), Utc(2026, 1, 7));

        AssertComplete(result, Utc(2026, 1, 3, 9).UtcDateTime);
        Assert.False(Assert.Single(result.Occurrences).IsSeriesStart);
    }

    [Fact]
    public void Until_includes_its_exact_slot_but_the_display_window_end_is_exclusive()
    {
        var master = Master(Utc(2026, 1, 1, 9).UtcDateTime, "FREQ=DAILY;UNTIL=20260103T090000Z");

        var beforeEnd = Expand(master, Utc(2026, 1, 1), Utc(2026, 1, 3, 9));
        var throughUntil = Expand(master, Utc(2026, 1, 1), Utc(2026, 1, 5));

        AssertComplete(beforeEnd, Utc(2026, 1, 1, 9).UtcDateTime, Utc(2026, 1, 2, 9).UtcDateTime);
        AssertComplete(throughUntil, Utc(2026, 1, 1, 9).UtcDateTime, Utc(2026, 1, 2, 9).UtcDateTime,
            Utc(2026, 1, 3, 9).UtcDateTime);
    }

    [Fact]
    public void Unsynchronized_dtstart_refuses_the_whole_series_instead_of_returning_a_prefix()
    {
        var master = Master(Utc(2026, 1, 2, 9).UtcDateTime,
            "FREQ=MONTHLY;BYMONTHDAY=1;COUNT=2");

        var result = Expand(master, Utc(2026, 1, 1), Utc(2026, 3, 1));

        AssertRefused(result, CalendarOccurrenceStatus.Invalid,
            CalendarOccurrenceObservationCode.UnsynchronizedStart);
    }

    [Fact]
    public void Unsupported_rule_parts_are_not_silently_discarded()
    {
        var master = Master(Utc(2026, 1, 1, 9).UtcDateTime,
            "FREQ=DAILY;BYHOUR=9;COUNT=2");

        var result = Expand(master, Utc(2026, 1, 1), Utc(2026, 1, 5));

        AssertRefused(result, CalendarOccurrenceStatus.Unsupported,
            CalendarOccurrenceObservationCode.UnsupportedRule);
    }

    [Fact]
    public void Output_exhaustion_returns_no_actionable_prefix_or_total()
    {
        var master = Master(Utc(2026, 1, 1, 9).UtcDateTime, "FREQ=DAILY;COUNT=2");

        var result = Expand(master, Utc(2026, 1, 1), Utc(2026, 1, 5),
            limits: CalendarOccurrenceLimits.Default with { MaximumOutputItems = 1 });

        AssertRefused(result, CalendarOccurrenceStatus.ResourceLimit,
            CalendarOccurrenceObservationCode.ResourceLimit);
    }

    private static CalendarEvent Master(DateTime start, string rule,
        CalendarTemporalKind kind = CalendarTemporalKind.Utc)
    {
        // Floating cached instants are the required UTC-context compatibility
        // projection; the query's explicit context still owns actual resolution.
        var cachedStart = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc));
        return new("series", null, "Local recurrence", cachedStart, cachedStart.AddHours(1),
            null, null, Array.Empty<string>(), RecurrenceRule: rule)
        {
            Temporal = new(1, Value(start, kind), Value(start.AddHours(1), kind), null,
                CalendarTemporalEndForm.ExplicitEnd, null, Array.Empty<CalendarTimeZoneDefinition>(),
                Array.Empty<CalendarTemporalValue>(), Array.Empty<CalendarTemporalValue>())
        };
    }

    private static CalendarOccurrenceResult Expand(CalendarEvent master, DateTimeOffset from,
        DateTimeOffset until, TimeZoneInfo? zone = null, CalendarOccurrenceLimits? limits = null) =>
        CalendarOccurrenceEngine.Expand(
            new(new(CalendarOccurrenceAccountScope.SelectedAccounts, Array.Empty<string>(), IncludeLocal: true),
                new[] { master }),
            new(from, until, zone ?? TimeZoneInfo.Utc), limits ?? CalendarOccurrenceLimits.Default);

    private static void AssertComplete(CalendarOccurrenceResult result, params DateTime[] expected)
    {
        Assert.Equal(CalendarOccurrenceStatus.Complete, result.Status);
        Assert.True(result.IsComplete);
        Assert.Equal(expected.Length, result.Total);
        Assert.Equal(expected, result.Occurrences.Select(item => item.OriginalStart.Value).ToArray());
        Assert.Empty(result.Cancellations);
        Assert.All(result.Occurrences, item => Assert.Equal("series", item.MasterEventId));
        Assert.Equal(expected.Length, result.Occurrences.Select(item => item.OccurrenceKey).Distinct().Count());
    }

    private static void AssertRefused(CalendarOccurrenceResult result, CalendarOccurrenceStatus status,
        CalendarOccurrenceObservationCode observation)
    {
        Assert.Equal(status, result.Status);
        Assert.False(result.IsComplete);
        Assert.Empty(result.Occurrences);
        Assert.Empty(result.Cancellations);
        Assert.Null(result.Total);
        Assert.Contains(result.Observations, item => item.Code == observation);
    }

    private static CalendarTemporalValue Value(DateTime value,
        CalendarTemporalKind kind = CalendarTemporalKind.Utc) =>
        new(kind, DateTime.SpecifyKind(value,
            kind == CalendarTemporalKind.Utc ? DateTimeKind.Utc : DateTimeKind.Unspecified));

    private static DateTime Civil(int year, int month, int day, int hour, int minute) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);

    private static DateTimeOffset Utc(int year, int month, int day, int hour = 0, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    private static TimeZoneInfo SpringGapZone()
    {
        var twoAm = new DateTime(1, 1, 1, 2, 0, 0, DateTimeKind.Unspecified);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            new DateTime(2026, 1, 1), new DateTime(2026, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(twoAm, 3, 8),
            TimeZoneInfo.TransitionTime.CreateFixedDateRule(twoAm, 11, 1));
        return TimeZoneInfo.CreateCustomTimeZone("Tapal.Test.SpringGap", TimeSpan.Zero,
            "Synthetic spring gap", "Synthetic standard", "Synthetic daylight", new[] { rule });
    }
}
