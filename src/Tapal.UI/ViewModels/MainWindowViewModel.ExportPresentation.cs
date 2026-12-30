using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static string UniqueExportPath(
        string directory,
        string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var name = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var index = 2; index < 10_000; index++)
        {
            candidate = Path.Combine(directory, $"{name}-{index}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{name}-{Guid.NewGuid():N}{extension}");
    }

    private string MessageExportPath(MailMessageSummary summary, string extension)
    {
        var date = summary.HasKnownDate ? summary.Date.LocalDateTime.ToString("dddd, MMMM d yyyy HH:mm") : "Unknown date";
        return UniqueExportPath(Path.Combine(platformServices.Paths.DataDirectory, "exports", "messages"),
            SafeExportFileName($"{date}-{summary.Subject}") + extension);
    }

    private string CurrentMboxExportScopeLabel() =>
        HasActiveSearch
            ? $"{MailboxScopeEyebrow} - {SelectedMailboxTitle} search ({SearchFilterSummary})"
            : $"{MailboxScopeEyebrow} - {SelectedMailboxTitle}";

    private string MailboxExportPath(string scopeLabel, int loadedCount, string extension)
    {
        var fileName = SafeExportFileName(
            $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-loaded-{loadedCount}-messages-{scopeLabel}") + extension;
        return UniqueExportPath(
            Path.Combine(platformServices.Paths.DataDirectory, "exports", "mailboxes"),
            fileName);
    }

    private string CalendarInviteExportPath(CalendarEventViewModel calendarEvent)
    {
        var fileName = CalendarExportFileName(calendarEvent.OccurrenceStartsAt, calendarEvent.Summary, string.Empty);
        return UniqueExportPath(
            Path.Combine(platformServices.Paths.DataDirectory, "exports", "calendar"),
            fileName);
    }

    private string CalendarRsvpReplyExportPath(
        CalendarEventViewModel calendarEvent,
        CalendarInviteResponse response)
    {
        return UniqueExportPath(
            Path.Combine(platformServices.Paths.DataDirectory, "exports", "calendar-rsvp"),
            CalendarRsvpReplyFileName(calendarEvent, response));
    }

    private static string CalendarRsvpReplyFileName(
        CalendarEventViewModel calendarEvent,
        CalendarInviteResponse response)
    {
        return CalendarExportFileName(calendarEvent.OccurrenceStartsAt,
            calendarEvent.Summary, $"-{response}-reply");
    }

    private static string CalendarExportFileName(DateTimeOffset startsAt, string? summary, string suffix)
    {
        var prefix = $"{startsAt.LocalDateTime:yyyyMMdd-HHmm}-";
        var source = summary ?? string.Empty;
        var available = Math.Max(0, 96 - prefix.Length - suffix.Length);
        var shortSummary = source[..Math.Min(source.Length, available)];
        return SafeExportFileName($"{prefix}{shortSummary}{suffix}") + ".ics";
    }

    private static string CalendarRsvpMailSubjectPrefix(CalendarInviteResponse response) =>
        response switch
        {
            CalendarInviteResponse.Accept => "Accepted",
            CalendarInviteResponse.Tentative => "Tentative",
            CalendarInviteResponse.Decline => "Declined",
            _ => "RSVP"
        };

    private static string BuildCalendarRsvpMailBody(
        CalendarEventViewModel calendarEvent,
        string attendeeEmail,
        CalendarInviteResponse response)
    {
        var action = response switch
        {
            CalendarInviteResponse.Accept => "accepted",
            CalendarInviteResponse.Tentative => "tentatively accepted",
            CalendarInviteResponse.Decline => "declined",
            _ => "responded to"
        };
        var location = string.IsNullOrWhiteSpace(calendarEvent.Location)
            ? "Location not specified"
            : calendarEvent.Location;
        var uid = string.IsNullOrWhiteSpace(calendarEvent.Event.ExternalUid)
            ? calendarEvent.Event.Id
            : calendarEvent.Event.ExternalUid;

        return string.Join(
            Environment.NewLine,
            [
                $"RSVP response for {calendarEvent.Summary}",
                string.Empty,
                $"{attendeeEmail} has {action} this invite.",
                string.Empty,
                $"When: {calendarEvent.TimeLabel}",
                $"Where: {location}",
                $"UID: {uid}",
                string.Empty,
                "Tapal attached a standards-shaped iCalendar METHOD:REPLY file. No mail has been sent yet; review the draft before sending."
            ]);
    }

    private string PrintExportPath(MailMessageSummary summary)
    {
        var date = summary.HasKnownDate ? summary.Date.LocalDateTime.ToString("dddd, MMMM d yyyy HH:mm") : "Unknown date";
        return UniqueExportPath(Path.Combine(platformServices.Paths.DataDirectory, "exports", "print"),
            SafeExportFileName($"{date}-{summary.Subject}-print") + ".pdf");
    }
}
