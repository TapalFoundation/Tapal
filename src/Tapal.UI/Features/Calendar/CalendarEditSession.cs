using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal enum CalendarEditIntent { NewRoot, ReplaceRow, Series, Occurrence, Restore }

// UI observation only. The store still compares the complete original guard in its transaction.
internal sealed record CalendarEditSession(Guid SessionId, CalendarEditIntent Intent, string ProposedId,
    CalendarEvent? Source, CalendarMutationContext? Context, CalendarSlotProbe? Original,
    string? ExpectedExistingChildId, CalendarEditorFields Fields);

// Raw immutable strings and the original live temporal source observation only.
// No parsing/normalization, new identity, family authority or durable checkpoint
// is produced here. Nested source values still require the original bounded
// capture policy before encoding through the product recovery codec.
internal sealed record CalendarEditorRawObservation(CalendarEditorFields Fields,
    string EventId, string Uid, string RecurrenceParentId, string RecurrenceOriginalStartsAt,
    CalendarEvent? LoadedTemporalSource, string LoadedStartText, string LoadedEndText,
    string LoadedZoneText, bool LoadedAllDay, bool LoadedFloating, string TemporalLoadError);

internal sealed record CalendarEditorFields(string Summary, string StartsAt, string EndsAt, string Location,
    string Organizer, string Attendees, string Rule, string Reminders, string Zone, string Availability,
    bool AllDay, bool Floating)
{
    internal static CalendarEditorFields Capture(CalendarEditorViewModel editor) => new(editor.Summary,
        editor.StartsAt, editor.EndsAt, editor.Location, editor.OrganizerEmail, editor.AttendeeEmails,
        editor.RecurrenceRule, editor.ReminderMinutesBefore, editor.TimeZoneId, editor.AvailabilityStatus,
        editor.IsAllDay, editor.IsFloatingTime);
}
