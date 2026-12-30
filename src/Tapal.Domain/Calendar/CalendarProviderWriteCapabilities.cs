using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>
/// Admission for existing provider calendar writers. This is a temporal capability
/// check, not a claim that all other event fields round-trip through the provider.
/// </summary>
public static class CalendarProviderWriteCapabilities
{
    /// <summary>
    /// Captures known metadata and admits only the explicit UTC interval represented
    /// by the existing Graph/Google builders. Legacy unknown metadata is unchanged.
    /// Invoke before acquiring credentials and again at the HTTP entry point.
    /// </summary>
    public static CalendarEvent ValidateLegacyFixedUtcWrite(CalendarEvent calendarEvent,
        string targetAccountId, CancellationToken cancellationToken = default)
    {
        var captured = Capture(calendarEvent, targetAccountId, cancellationToken);
        if (captured.Temporal is not { } temporal) return captured;
        var end = temporal.End;
        if (temporal.Start.Kind != CalendarTemporalKind.Utc ||
            temporal.EndForm != CalendarTemporalEndForm.ExplicitEnd ||
            end is null || end.Kind != CalendarTemporalKind.Utc ||
            temporal.Start.Value.Ticks % TimeSpan.TicksPerSecond != 0 ||
            end.Value.Ticks % TimeSpan.TicksPerSecond != 0 ||
            temporal.RecurrenceId is not null || temporal.TimeZones.Count != 0 ||
            temporal.RecurrenceDates.Count != 0 || temporal.ExclusionDates.Count != 0 ||
            !string.IsNullOrEmpty(captured.RecurrenceRule) ||
            captured.RecurrenceParentId is not null || captured.RecurrenceOriginalStartsAt is not null ||
            captured.RecurrenceExceptionKind is not null)
            throw new NotSupportedException("This calendar provider cannot yet preserve these event time settings. Keep the event locally or export its calendar file.");
        cancellationToken.ThrowIfCancellationRequested();
        return captured;
    }

    /// <summary>
    /// Captures known metadata and generates the actual ICS representation before
    /// credentials/network use. Unsupported forms fail instead of using cached dates.
    /// </summary>
    public static (CalendarEvent Event, string Content) PrepareIcsWrite(CalendarEvent calendarEvent,
        string targetAccountId, CancellationToken cancellationToken = default)
    {
        var captured = Capture(calendarEvent, targetAccountId, cancellationToken);
        var content = new IcsCalendarService().GeneratePublish(
            captured, IcsCalendarService.MaximumPublishUtf8Bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return (captured, content);
    }

    private static CalendarEvent Capture(CalendarEvent calendarEvent, string targetAccountId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAccountId);
        cancellationToken.ThrowIfCancellationRequested();
        if (calendarEvent.SourceAccountId is not null &&
            !string.Equals(calendarEvent.SourceAccountId, targetAccountId, StringComparison.Ordinal))
            throw new InvalidOperationException("The calendar event belongs to a different account.");
        var temporal = calendarEvent.Temporal is null ? null
            : CalendarTemporalResolver.ValidateCompatibilityProjection(calendarEvent, cancellationToken);
        return calendarEvent with
        {
            Temporal = temporal,
            AttendeeEmails = Snapshot(calendarEvent.AttendeeEmails, cancellationToken),
            ReminderOffsetsMinutesBefore = calendarEvent.ReminderOffsetsMinutesBefore is { } reminders
                ? Snapshot(reminders, cancellationToken) : null
        };
    }

    private static IReadOnlyList<T> Snapshot<T>(IReadOnlyList<T> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = values.Count;
        if (count is < 0 or > 4096)
            throw new ArgumentException("Calendar provider write collection exceeds its item limit.");
        var captured = new T[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            captured[index] = values[index];
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Array.AsReadOnly(captured);
    }
}
