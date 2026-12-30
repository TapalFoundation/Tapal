using System.Globalization;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;

namespace Tapal.App.ViewModels;

public sealed partial class CalendarEventViewModel
{
    private readonly TimeZoneInfo displayTimeZone;
    public bool IsAllDay => (EffectiveTiming?.Start.Kind ?? Event.Temporal?.Start.Kind) == CalendarTemporalKind.Date;
}

internal static class CalendarTemporalPresentation
{
    // The same captured boundary policy serves the query and intermediate timeline days.
    internal static CalendarTemporalValueResolution ResolveDisplayBoundary(DateTime civil, TimeZoneInfo context) =>
        CalendarTemporalResolver.ResolveValue(new(CalendarTemporalKind.Floating, civil), [], context);

    internal static IReadOnlyList<CalendarClockStop> TimelineClockStops(DateTimeOffset start, DateTimeOffset end,
        TimeZoneInfo context, CultureInfo culture)
    {
        var duration = end.UtcTicks - start.UtcTicks;
        if (duration < 0 || duration > CalendarTimelineLimits.MaximumDayTicks)
            throw new InvalidOperationException("The complete day axis exceeds its display budget.");
        if (duration == 0) return Array.Empty<CalendarClockStop>();
        // Known instants only: no event end, gap/fold choice or source rule is resolved again.
        // Offset-bearing elapsed-hour samples do not claim an exact transition instant.
        var stops = new List<CalendarClockStop>((int)(CalendarTimelineLimits.MaximumDayTicks / TimeSpan.TicksPerHour) + 2);
        for (long ticks = 0; ticks < duration; ticks += TimeSpan.TicksPerHour) Add(ticks);
        Add(duration);
        return Array.AsReadOnly(stops.ToArray());
        void Add(long ticks)
        {
            if (stops.Count >= CalendarTimelineLimits.MaximumClockStopsPerDay)
                throw new InvalidOperationException("Clock labels exceed the complete day display budget.");
            var local = TimeZoneInfo.ConvertTime(start.AddTicks(ticks), context);
            var offset = SafeTextFormatter.Value(local, culture, "zzz");
            var caption = SafeTextFormatter.Value(local, culture, "t") + "\n" + offset;
            var accessible = SafeTextFormatter.Value(local, culture, "f") + " " + offset;
            stops.Add(new(ticks, LanguageTags.IsolateDisplaySegment(caption), LanguageTags.IsolateDisplaySegment(accessible)));
        }
    }

    internal static (DateTimeOffset StartsAt, DateTimeOffset EndsAt) Resolve(CalendarEvent item, TimeZoneInfo context)
    {
        if (item.Temporal is null) return (item.StartsAt, item.EndsAt);
        var resolved = CalendarTemporalResolver.Resolve(item.Temporal, context, CancellationToken.None);
        if (!resolved.IsResolved)
            throw new InvalidOperationException("This calendar event needs time-zone resolution before it can be displayed.");
        return (resolved.StartsAt, resolved.EndsAt);
    }

    internal static DateTime ExclusiveDateEnd(CalendarTemporalMetadata temporal) =>
        temporal.EndForm == CalendarTemporalEndForm.ExplicitEnd
            ? temporal.End!.Value
            : temporal.Start.Value.AddDays(temporal.EndForm == CalendarTemporalEndForm.ExplicitDuration
                ? temporal.Duration!.NominalDays : 1);

    internal static string TimeLabel(CalendarEvent item, DateTimeOffset startsAt, DateTimeOffset endsAt, TimeZoneInfo context)
    {
        if (item.Temporal is { Start.Kind: CalendarTemporalKind.Date } temporal)
        {
            var first = temporal.Start.Value.Date;
            var last = ExclusiveDateEnd(temporal).AddDays(-1).Date;
            return first == last ? $"{first:MMM d, yyyy} · All day" : $"{first:MMM d, yyyy} – {last:MMM d, yyyy} · All day";
        }
        var start = TimeZoneInfo.ConvertTime(startsAt, context);
        var end = TimeZoneInfo.ConvertTime(endsAt, context);
        var endFormat = start.Date == end.Date ? "HH:mm" : "MMM d, yyyy HH:mm";
        return $"{start:MMM d, yyyy HH:mm} – {end.ToString(endFormat, CultureInfo.CurrentCulture)}";
    }

    internal static string TimeLabel(CalendarOccurrenceTiming timing, TimeZoneInfo context)
    {
        if (timing.Start.Kind == CalendarTemporalKind.Date)
        {
            var first = timing.Start.Value.Date;
            var last = timing.End.Value.AddDays(-1).Date;
            return first == last ? $"{first:MMM d, yyyy} · All day" : $"{first:MMM d, yyyy} – {last:MMM d, yyyy} · All day";
        }
        var start = TimeZoneInfo.ConvertTime(timing.StartsAt, context);
        var end = TimeZoneInfo.ConvertTime(timing.EndsAt, context);
        var endFormat = start.Date == end.Date ? "HH:mm" : "MMM d, yyyy HH:mm";
        return $"{start:MMM d, yyyy HH:mm} – {end.ToString(endFormat, CultureInfo.CurrentCulture)}";
    }

    internal static string TimeZoneLabel(CalendarTemporalValue start) => start.Kind switch
    {
        CalendarTemporalKind.Date => "All-day dates do not change with your time zone",
        CalendarTemporalKind.Floating => "Local clock time wherever you are",
        CalendarTemporalKind.Utc => "Event time zone: UTC; times shown in your local zone",
        _ => $"Event time zone: {start.TimeZoneId}; times shown in your local zone"
    };

    internal static string TimeZoneLabel(CalendarEvent item) => item.Temporal?.Start.Kind switch
    {
        CalendarTemporalKind.Date => "All-day dates do not change with your time zone",
        CalendarTemporalKind.Floating => "Local clock time wherever you are",
        CalendarTemporalKind.Utc => "Event time zone: UTC; times shown in your local zone",
        CalendarTemporalKind.Zoned => $"Event time zone: {item.Temporal.Start.TimeZoneId}; times shown in your local zone",
        _ => string.IsNullOrWhiteSpace(item.TimeZoneId) ? "Timezone: local" : $"Timezone: {item.TimeZoneId}"
    };

    internal static string ReminderOffsetLabel(int minutes)
    {
        if (minutes % 1440 == 0)
        {
            var days = minutes / 1440;
            return days == 1 ? "1 day" : $"{days} days";
        }

        if (minutes % 60 == 0)
        {
            var hours = minutes / 60;
            return hours == 1 ? "1 hour" : $"{hours} hours";
        }

        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}
