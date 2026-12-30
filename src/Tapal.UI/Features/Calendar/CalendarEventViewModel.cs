using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class CalendarEventViewModel
{
    public CalendarEventViewModel(
        CalendarEvent calendarEvent,
        DateTimeOffset? occurrenceStartsAt = null,
        DateTimeOffset? occurrenceEndsAt = null,
        int occurrenceIndex = 0,
        TimeZoneInfo? contextTimeZone = null,
        CalendarRowObservation? originalRowObservation = null)
    {
        Event = calendarEvent;
        if (originalRowObservation is { } original &&
            (!CalendarRowObservation.IsValidDatabaseEpoch(original.DatabaseEpoch) || original.Version is null ||
             !string.Equals(original.Version.EventId, calendarEvent.Id, StringComparison.Ordinal)))
            throw new ArgumentException("Calendar row observation is not aligned with this displayed source.", nameof(originalRowObservation));
        OriginalRowObservation = originalRowObservation;
        displayTimeZone = contextTimeZone ?? TimeZoneInfo.Local;
        var interval = occurrenceStartsAt is { } suppliedStart && occurrenceEndsAt is { } suppliedEnd
            ? (StartsAt: suppliedStart, EndsAt: suppliedEnd)
            : CalendarTemporalPresentation.Resolve(calendarEvent, displayTimeZone);
        OccurrenceStartsAt = occurrenceStartsAt ?? interval.StartsAt;
        OccurrenceEndsAt = occurrenceEndsAt ?? interval.EndsAt;
        OccurrenceIndex = Math.Max(0, occurrenceIndex);
    }

    public CalendarEventViewModel(CalendarOccurrence occurrence, TimeZoneInfo? contextTimeZone = null,
        CalendarRowObservation? originalRowObservation = null)
        : this((occurrence ?? throw new ArgumentNullException(nameof(occurrence))).SourceEvent,
            occurrence.Timing.StartsAt, occurrence.Timing.EndsAt, contextTimeZone: contextTimeZone, originalRowObservation: originalRowObservation)
    {
        OccurrenceProjection = occurrence;
    }

    public CalendarEventViewModel(CalendarOccurrenceCancellation cancellation, TimeZoneInfo? contextTimeZone = null,
        CalendarRowObservation? originalRowObservation = null)
        : this((cancellation ?? throw new ArgumentNullException(nameof(cancellation))).SourceEvent,
            cancellation.OriginalTiming.StartsAt, cancellation.OriginalTiming.EndsAt, contextTimeZone: contextTimeZone, originalRowObservation: originalRowObservation)
    {
        CancellationProjection = cancellation;
    }

    public CalendarOccurrence? OccurrenceProjection { get; }
    public CalendarOccurrenceCancellation? CancellationProjection { get; }
    public CalendarOccurrenceTiming? EffectiveTiming => OccurrenceProjection?.Timing ?? CancellationProjection?.OriginalTiming;
    public CalendarTemporalValue? OriginalStart => OccurrenceProjection?.OriginalStart ?? CancellationProjection?.OriginalStart ?? Event.Temporal?.RecurrenceId;
    public string MasterEventId => OccurrenceProjection?.MasterEventId ?? CancellationProjection?.MasterEventId ?? Event.RecurrenceParentId ?? Event.Id;
    public bool IsSeriesMember => OccurrenceProjection?.IsSeriesMember ?? (CancellationProjection is not null || IsRecurring || IsRecurrenceException);
    public bool IsSeriesStart => OccurrenceProjection?.IsSeriesStart ?? (CancellationProjection is null && IsRecurring && OccurrenceIndex == 0);
    internal TimeZoneInfo DisplayTimeZone => displayTimeZone;

    public CalendarEvent Event { get; }
    public CalendarRowObservation? OriginalRowObservation { get; }

    public string Id => Event.Id;

    public string OccurrenceKey => OccurrenceProjection?.OccurrenceKey ?? CancellationProjection?.OccurrenceKey ??
        (OccurrenceIndex == 0 ? Event.Id : $"{Event.Id}@{OccurrenceStartsAt.UtcDateTime:yyyyMMddTHHmmssZ}");

    public DateTimeOffset OccurrenceStartsAt { get; }

    public DateTimeOffset OccurrenceEndsAt { get; }

    public int OccurrenceIndex { get; }

    public bool IsRecurrenceOccurrence => OccurrenceProjection?.IsSeriesMember ?? (CancellationProjection is not null || OccurrenceIndex > 0);

    public bool IsRecurrenceException => OccurrenceProjection?.IsOverride ??
        (CancellationProjection is not null || !string.IsNullOrWhiteSpace(Event.RecurrenceParentId));

    public bool IsRecurrenceCancellation =>
        CancellationProjection is not null || string.Equals(Event.RecurrenceExceptionKind, "Cancelled", StringComparison.OrdinalIgnoreCase);

    public string OccurrenceLabel => IsRecurrenceCancellation
        ? "Cancelled occurrence"
        : IsRecurrenceException
        ? "Edited occurrence"
        : !IsRecurring
        ? "One-time event"
        : OccurrenceProjection is not null
            ? IsSeriesStart ? "Series start occurrence" : "Occurrence of series"
        : IsRecurrenceOccurrence
            ? $"Occurrence {OccurrenceIndex + 1} of local series"
            : "Series start";

    public string Summary => Event.Summary;

    public string TimeLabel => EffectiveTiming is { } timing
        ? CalendarTemporalPresentation.TimeLabel(timing, displayTimeZone)
        : CalendarTemporalPresentation.TimeLabel(Event, OccurrenceStartsAt, OccurrenceEndsAt, displayTimeZone);

    public string Location => Event.Location ?? string.Empty;

    public string Organizer => Event.OrganizerEmail ?? string.Empty;

    public string Attendees => string.Join(", ", Event.AttendeeEmails);

    public bool IsRecurring => OccurrenceProjection?.IsSeriesMember ??
        (CancellationProjection is not null || !string.IsNullOrWhiteSpace(Event.RecurrenceRule) ||
         Event.Temporal?.RecurrenceDates.Count > 0 || Event.Temporal?.ExclusionDates.Count > 0);

    public string RecurrenceLabel => IsRecurrenceCancellation
        ? "Cancelled local occurrence"
        : IsRecurrenceException
        ? "Edited local occurrence"
        : IsRecurring
        ? string.IsNullOrWhiteSpace(Event.RecurrenceRule) ? "Repeats on selected dates" : $"Repeats: {Event.RecurrenceRule}"
        : "Does not repeat";

    public IReadOnlyList<int> ReminderOffsets => CalendarReminderPolicy.Normalize(Event.ReminderOffsetsMinutesBefore, Event.ReminderMinutesBefore);

    public string ReminderLabel => ReminderOffsets.Count == 0
        ? "No reminder"
        : ReminderOffsets.Count == 1
            ? ReminderOffsetSentence(ReminderOffsets[0])
            : $"Reminders: {string.Join(", ", ReminderOffsets.Select(ReminderOffsetPhrase))}";

    public string TimeZoneLabel => EffectiveTiming is { } timing
        ? CalendarTemporalPresentation.TimeZoneLabel(timing.Start)
        : CalendarTemporalPresentation.TimeZoneLabel(Event);

    public string AvailabilityLabel => $"Availability: {AvailabilityDisplayName(Event.AvailabilityStatus)}";

    public string AccessibilityLabel => string.IsNullOrWhiteSpace(Location)
        ? $"{Summary}, {TimeLabel}, {RecurrenceLabel}, {OccurrenceLabel}, {ReminderLabel}, {TimeZoneLabel}, {AvailabilityLabel}"
        : $"{Summary}, {TimeLabel}, {Location}, {RecurrenceLabel}, {OccurrenceLabel}, {ReminderLabel}, {TimeZoneLabel}, {AvailabilityLabel}";

    public string AccessibilityHelpText => string.IsNullOrWhiteSpace(Attendees)
        ? $"Select this event to review or edit it in the calendar form. {RecurrenceLabel}. {OccurrenceHelpText} {ReminderLabel}. {TimeZoneLabel}. {AvailabilityLabel}."
        : $"Select this event to review or edit it. Attendees: {Attendees}. {RecurrenceLabel}. {OccurrenceHelpText} {ReminderLabel}. {TimeZoneLabel}. {AvailabilityLabel}.";

    private string OccurrenceHelpText => IsRecurrenceCancellation
        ? "This local cancellation suppresses one generated series occurrence."
        : IsRecurrenceException
        ? "This is an edited occurrence; deleting it cancels this occurrence. Restore it from cancelled occurrences when needed."
        : !IsRecurring
        ? "This is a local one-time event."
        : IsRecurrenceOccurrence
            ? "This is an expanded occurrence; saving changes creates a local exception for this occurrence."
            : "Editing changes the local series.";

    private static string ReminderOffsetSentence(int minutes) => minutes == 0
        ? "Reminder: at start"
        : $"Reminder: {CalendarTemporalPresentation.ReminderOffsetLabel(minutes)} before";

    private static string ReminderOffsetPhrase(int minutes) => minutes == 0
        ? "at start"
        : $"{CalendarTemporalPresentation.ReminderOffsetLabel(minutes)} before";

    private static string AvailabilityDisplayName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Busy";
        }

        return value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "FREE" or "TRANSPARENT" => "Free",
            "TENTATIVE" => "Tentative",
            "OUTOFOFFICE" or "OOF" => "Out of office",
            _ => "Busy"
        };
    }
}
