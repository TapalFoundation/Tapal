namespace Tapal.App.ViewModels;

public sealed class CalendarConflictViewModel
{
    public CalendarConflictViewModel(
        CalendarEventViewModel first,
        CalendarEventViewModel second,
        DateTimeOffset overlapStartsAt,
        DateTimeOffset overlapEndsAt)
    {
        First = first;
        Second = second;
        OverlapStartsAt = overlapStartsAt;
        OverlapEndsAt = overlapEndsAt;
    }

    public CalendarEventViewModel First { get; }

    public CalendarEventViewModel Second { get; }

    public DateTimeOffset OverlapStartsAt { get; }

    public DateTimeOffset OverlapEndsAt { get; }

    public string Summary => $"{First.Summary} overlaps {Second.Summary}";

    public string TimeLabel => $"{OverlapStartsAt.LocalDateTime:MMM d, HH:mm} - {OverlapEndsAt.LocalDateTime:HH:mm}";

    public string DetailLabel =>
        $"{First.TimeLabel} and {Second.TimeLabel}. {First.AvailabilityLabel}; {Second.AvailabilityLabel}.";

    public string AccessibilityLabel =>
        $"Calendar availability conflict. {Summary}. Overlap {TimeLabel}. {DetailLabel}";

    public bool Includes(CalendarEventViewModel calendarEvent) =>
        string.Equals(First.OccurrenceKey, calendarEvent.OccurrenceKey, StringComparison.Ordinal) ||
        string.Equals(Second.OccurrenceKey, calendarEvent.OccurrenceKey, StringComparison.Ordinal);
}
