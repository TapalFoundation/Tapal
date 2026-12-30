using System.Globalization;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Modules.Calendar;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private (DateTimeOffset StartsAt, DateTimeOffset EndsAt, string Label) CurrentCalendarRange(TimeZoneInfo? contextTimeZone = null,
        CalendarViewMode? requestedMode = null, CalendarWorkspaceScope? workspace = null)
    {
        var context = contextTimeZone ?? TimeZoneInfo.Local;
        var mode = requestedMode ?? SelectedCalendarViewMode;
        DateTime first, after;
        if (workspace is not null)
        {
            var anchor = workspace.Anchor;
            DateOnly firstDate, afterDate;
            if (mode == CalendarViewMode.Month)
            {
                // Explicit boundary blanks are never dates. Every valid visible
                // slot is covered by this one complete occurrence query.
                firstDate = workspace.Days.First(day => day is not null)!.Date;
                afterDate = workspace.Days.Last(day => day is not null)!.Date.AddDays(1);
            }
            else if (mode is CalendarViewMode.Day or CalendarViewMode.Week)
            {
                if (workspace.Days.Count != (mode == CalendarViewMode.Day ? 1 : CalendarTimelineLimits.MaximumDays) ||
                    workspace.Days.Any(day => day is null))
                    throw new InvalidOperationException("The complete calendar display dates are outside the supported range.");
                firstDate = workspace.Days[0]!.Date;
                afterDate = workspace.Days[^1]!.Date.AddDays(1);
            }
            else if (workspace.SingleDay)
            {
                firstDate = anchor;
                afterDate = anchor.AddDays(1);
            }
            else
            {
                firstDate = anchor.AddDays(-7);
                afterDate = anchor.AddDays(45);
            }
            first = firstDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
            after = afterDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        }
        else
        {
            var now = DateTimeOffset.UtcNow;
            var today = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(now, context).Date, DateTimeKind.Unspecified);
            first = mode switch
            {
                CalendarViewMode.Week => today.AddDays(-(int)today.DayOfWeek),
                CalendarViewMode.Month => new DateTime(today.Year, today.Month, 1),
                _ => today
            };
            after = mode switch
            {
                CalendarViewMode.Week => first.AddDays(7),
                CalendarViewMode.Month => first.AddMonths(1),
                _ => first.AddDays(1)
            };
            if (mode is not (CalendarViewMode.Day or CalendarViewMode.Week or CalendarViewMode.Month))
                return (now.AddDays(-7), now.AddDays(45), "Agenda: next 45 days");
        }
        var start = CalendarTemporalPresentation.ResolveDisplayBoundary(first, context);
        var end = CalendarTemporalPresentation.ResolveDisplayBoundary(after, context);
        if (!start.IsResolved || !end.IsResolved || end.Instant <= start.Instant)
            throw new InvalidOperationException("The calendar view's date boundaries could not be resolved.");
        var label = workspace is not null
            ? mode == CalendarViewMode.Month
                ? SafeTextFormatter.Value(workspace.Anchor, workspace.Culture, "MMMM yyyy")
                : ShellLocalization.Format("calendar.workspace.range", [
                    SafeTextFormatter.Value(DateOnly.FromDateTime(first), workspace.Culture, "d"),
                    SafeTextFormatter.Value(DateOnly.FromDateTime(after.AddDays(-1)), workspace.Culture, "d")]).Text
            : mode switch
            {
                CalendarViewMode.Day => $"Day: {first:MMM d}",
                CalendarViewMode.Week => $"Week: {first:MMM d} – {after.AddDays(-1):MMM d}",
                _ => $"Month: {first:MMMM yyyy}"
            };
        return (start.Instant, end.Instant, label);
    }

    private bool TryBuildCalendarEvent(out CalendarEvent calendarEvent, out string error)
    {
        calendarEvent = default!;
        error = string.Empty;

        if (calendarEditSession is not { } session)
        {
            error = "Explicitly load an edit observation or start a new event before saving.";
            return false;
        }
        var fields = CalendarEditorFields.Capture(CalendarEditor);
        if (new[] { fields.Summary, fields.StartsAt, fields.EndsAt, fields.Location, fields.Organizer,
                fields.Attendees, fields.Rule, fields.Reminders, fields.Zone, fields.Availability }.Any(value => value is null || value.Length > 65536))
        {
            error = "A calendar field exceeds the edit limit.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(CalendarEditor.Summary))
        {
            error = "Calendar event needs a title";
            return false;
        }

        if (!CalendarEditor.TryReadTemporalValues(out var temporal, out var eventStartsAt,
                out var eventEndsAt, out var timeZoneId, out error)) return false;

        var loaded = session.Source;
        var baseline = session.Fields;
        if (loaded is not null && fields.StartsAt == baseline.StartsAt && fields.EndsAt == baseline.EndsAt &&
            fields.Zone == baseline.Zone && fields.AllDay == baseline.AllDay && fields.Floating == baseline.Floating)
        {
            eventStartsAt = loaded.StartsAt; eventEndsAt = loaded.EndsAt;
            timeZoneId = loaded.TimeZoneId; temporal = loaded.Temporal;
        }
        var id = session.ProposedId;
        var uid = loaded is not null ? loaded.ExternalUid : $"tapal-{id}";
        var organizer = loaded is not null && fields.Organizer == baseline.Organizer ? loaded.OrganizerEmail
            : string.IsNullOrWhiteSpace(fields.Organizer) ? null : fields.Organizer.Trim();
        // These identity fields are captured source authority, not editable form
        // text. In particular, trimming an imported parent ID changes its row.
        var recurrenceParentId = loaded?.RecurrenceParentId;
        DateTimeOffset? recurrenceOriginalStartsAt = null;
        if (recurrenceParentId is not null)
        {
            if (loaded?.RecurrenceOriginalStartsAt is not { } observedOriginal)
            {
                error = "The captured occurrence is missing its original identity.";
                return false;
            }
            // The editor never edits RID. Preserve the exact cached offset as well as the typed source authority.
            recurrenceOriginalStartsAt = observedOriginal;
            if (loaded.Temporal is null && temporal is not null)
            {
                if (session.Intent != CalendarEditIntent.Occurrence ||
                    session.Original?.OriginalStart.Kind is not (CalendarTemporalKind.Utc or CalendarTemporalKind.Zoned))
                {
                    error = "This legacy occurrence's date or floating original identity cannot be promoted by this editor. Keep its original time fields or review it separately.";
                    return false;
                }
                // Constrained legacy promotion: the stored instant is the original authority. The conditional
                // writer re-proves membership, key and occupant; a display clock is never used as RID.
                temporal = temporal with { RecurrenceId = new(CalendarTemporalKind.Utc, observedOriginal.UtcDateTime) };
            }
        }

        var recurrenceRule = loaded is not null && fields.Rule == baseline.Rule ? loaded.RecurrenceRule
            : !string.IsNullOrWhiteSpace(recurrenceParentId) || string.IsNullOrWhiteSpace(fields.Rule)
                ? null : NormalizeIcsRecurrenceRule(fields.Rule);
        if (!string.IsNullOrWhiteSpace(recurrenceRule) &&
            !recurrenceRule.Contains("FREQ=", StringComparison.OrdinalIgnoreCase))
        {
            error = "Calendar recurrence rule must include FREQ=, for example FREQ=WEEKLY;COUNT=4";
            return false;
        }
        IReadOnlyList<int>? reminderOffsets;
        int? primaryReminder;
        if (loaded is not null && fields.Reminders == baseline.Reminders)
        {
            reminderOffsets = loaded.ReminderOffsetsMinutesBefore;
            primaryReminder = loaded.ReminderMinutesBefore;
        }
        else
        {
            if (!TryReadCalendarReminderOffsets(fields.Reminders, out var parsedReminders, out error)) return false;
            reminderOffsets = parsedReminders;
            primaryReminder = parsedReminders.Count == 0 ? null : parsedReminders[0];
        }
        var availabilityStatus = loaded is not null && fields.Availability == baseline.Availability ? loaded.AvailabilityStatus
            : string.IsNullOrWhiteSpace(fields.Availability) ? null : NormalizeCalendarAvailabilityStatus(fields.Availability);
        var recurrenceExceptionKind = string.IsNullOrWhiteSpace(recurrenceParentId)
            ? null
            : loaded?.RecurrenceExceptionKind ?? CalendarRecurrenceExceptionEdited;

        calendarEvent = new CalendarEvent(
            id,
            uid,
            loaded is not null && fields.Summary == baseline.Summary ? loaded.Summary : fields.Summary.Trim(),
            eventStartsAt,
            eventEndsAt,
            loaded is not null && fields.Location == baseline.Location ? loaded.Location
                : string.IsNullOrWhiteSpace(fields.Location) ? null : fields.Location.Trim(),
            organizer,
            loaded is not null && fields.Attendees == baseline.Attendees ? loaded.AttendeeEmails : SplitAddresses(fields.Attendees),
            recurrenceRule,
            primaryReminder,
            timeZoneId,
            availabilityStatus,
            recurrenceParentId,
            recurrenceOriginalStartsAt,
            recurrenceExceptionKind,
            reminderOffsets, loaded?.SourceAccountId) { Temporal = temporal };
        return true;
    }

}
