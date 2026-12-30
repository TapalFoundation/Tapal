using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    internal static CalendarMutationContext CaptureCalendarEditContext(CalendarMutationContext input, string selectedId)
    {
        if (input.RootEvent is null || input.DirectChildren is null || input.Guard?.Root is null || input.Guard.DirectChildren is null ||
            input.SelectedEventId != selectedId) throw Invalid();
        if (input.DatabaseEpoch is { } epoch)
        {
            if (!CalendarRowObservation.IsValidDatabaseEpoch(epoch)) throw Invalid();
        }
        var count = input.DirectChildren.Count;
        if (count is < 0 or > 4095 || input.Guard.DirectChildren.Count != count) throw Invalid();
        var rows = new CalendarEvent[count + 1];
        var versions = new CalendarRowVersion[count + 1];
        long characters = 0, copiedValues = 0;
        Text(input.DatabaseEpoch, 32);
        rows[0] = Capture(input.RootEvent); versions[0] = input.Guard.Root;
        if (rows[0].RecurrenceParentId is not null) throw Invalid();
        for (var index = 0; index < count; index++)
        {
            var child = Capture(input.DirectChildren[index]);
            if (child.RecurrenceParentId != rows[0].Id || child.ExternalUid is not null && rows[0].ExternalUid is not null &&
                child.ExternalUid != rows[0].ExternalUid) throw Invalid();
            rows[index + 1] = child; versions[index + 1] = input.Guard.DirectChildren[index];
        }
        if (input.DirectChildren.Count != count || input.Guard.DirectChildren.Count != count || !rows.Any(item => item.Id == selectedId)) throw Invalid();
        var capturedVersions = CalendarRowVersion.CaptureAligned(rows, versions, CalendarEditReadLimits);
        return new(selectedId, rows[0], Array.AsReadOnly(rows[1..]),
            new(capturedVersions[0], Array.AsReadOnly(capturedVersions.Skip(1).ToArray())))
        {
            DatabaseEpoch = input.DatabaseEpoch
        };

        CalendarEvent Capture(CalendarEvent source)
        {
            if (source is null || source.SourceAccountId is not null || source.Summary is null || source.EndsAt < source.StartsAt) throw Invalid();
            foreach (var text in new[] { source.Id, source.ExternalUid, source.Summary, source.Location, source.OrganizerEmail,
                         source.RecurrenceRule, source.TimeZoneId, source.AvailabilityStatus, source.RecurrenceParentId, source.RecurrenceExceptionKind }) Text(text);
            var attendees = Copy(source.AttendeeEmails, 256);
            foreach (var attendee in attendees) { if (attendee is null) throw Invalid(); Text(attendee); }
            var reminders = source.ReminderOffsetsMinutesBefore is null ? null : Copy(source.ReminderOffsetsMinutesBefore, 64);
            var temporal = source.Temporal;
            if (temporal is not null)
            {
                var zones = Copy(temporal.TimeZones, CalendarTemporalLimits.MaximumTimeZones);
                var dates = Copy(temporal.RecurrenceDates, CalendarTemporalLimits.MaximumRecurrenceValues);
                var exclusions = Copy(temporal.ExclusionDates, CalendarTemporalLimits.MaximumRecurrenceValues);
                Text(temporal.Start?.TimeZoneId); Text(temporal.End?.TimeZoneId); Text(temporal.RecurrenceId?.TimeZoneId);
                foreach (var value in dates.Concat(exclusions)) { if (value is null) throw Invalid(); Text(value.TimeZoneId); }
                foreach (var zone in zones)
                {
                    if (zone is null) throw Invalid();
                    Text(zone.SourceScope); Text(zone.TimeZoneId); Text(zone.ComponentText, CalendarTemporalLimits.MaximumTimeZoneCharacters);
                }
                temporal = (temporal with { TimeZones = zones, RecurrenceDates = dates, ExclusionDates = exclusions }).ValidateAndSnapshot();
            }
            return source with { AttendeeEmails = attendees, ReminderOffsetsMinutesBefore = reminders, Temporal = temporal };
        }
        IReadOnlyList<T> Copy<T>(IReadOnlyList<T> list, int maximum)
        {
            if (list is null) throw Invalid();
            var length = list.Count;
            if (length < 0 || length > maximum || length > 1_000_000 - copiedValues) throw Invalid();
            copiedValues += length;
            var result = new T[length];
            for (var index = 0; index < length; index++) result[index] = list[index];
            if (list.Count != length) throw Invalid();
            return Array.AsReadOnly(result);
        }
        void Text(string? value, int maximum = 65536)
        {
            if (value is null) return;
            if (value.Length > maximum || value.Length > CalendarEditReadLimits.MaximumRetainedCharacters - characters) throw Invalid();
            characters += value.Length;
            for (var index = 0; index < value.Length; index++)
            {
                if (char.IsLowSurrogate(value[index])) throw Invalid();
                if (char.IsHighSurrogate(value[index]) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) throw Invalid();
            }
        }
        static InvalidOperationException Invalid() => new("The calendar family observation is invalid or exceeds edit limits.");
    }
}
