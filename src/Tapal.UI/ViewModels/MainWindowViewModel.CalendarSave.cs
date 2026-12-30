using System.Diagnostics;
using System.Text;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public enum CalendarSaveOutcome
{
    Saved,
    Cancelled,
    Unavailable,
    Failed
}

public sealed partial class MainWindowViewModel
{
    private long calendarSaveGeneration;
    private long calendarSaveStatusChangeVersion;
    private string? activeCalendarSaveOperationId;
    private CalendarExportDocumentKind? activeCalendarSaveKind;
    private string calendarSaveStatus = "Choose Save a copy to select where an iCalendar file goes.";

    public string CalendarSaveStatus
    {
        get => calendarSaveStatus;
        private set
        {
            if (string.Equals(calendarSaveStatus, value, StringComparison.Ordinal)) return;
            calendarSaveStatus = value;
            Interlocked.Increment(ref calendarSaveStatusChangeVersion);
            OnPropertyChanged(nameof(CalendarSaveStatus));
        }
    }

    public async Task<CalendarExportDocument?> CaptureCalendarSaveDocumentAsync(
        CalendarExportDocumentKind kind, CalendarInviteResponse response, CancellationToken cancellationToken)
    {
        if (kind is not (CalendarExportDocumentKind.Publish or CalendarExportDocumentKind.Reply))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == CalendarExportDocumentKind.Reply &&
            response is not (CalendarInviteResponse.Accept or CalendarInviteResponse.Tentative or CalendarInviteResponse.Decline))
            throw new ArgumentOutOfRangeException(nameof(response));
        var generation = Interlocked.Increment(ref calendarSaveGeneration);
        var operationId = Guid.NewGuid().ToString("N");
        activeCalendarSaveOperationId = operationId;
        activeCalendarSaveKind = kind;
        bool OwnsOperation() => !disposed &&
            generation == Interlocked.Read(ref calendarSaveGeneration) &&
            string.Equals(activeCalendarSaveOperationId, operationId, StringComparison.Ordinal);

        var selectedEvent = SelectedCalendarEvent;
        if (selectedEvent is null)
        {
            if (OwnsOperation()) CalendarSaveStatus = "Select a calendar event before saving a copy.";
            return null;
        }
        CalendarEvent exportEvent;
        try
        {
            if (!TryCreateCalendarExportSource(selectedEvent, out exportEvent, out _))
            {
                if (OwnsOperation()) CalendarSaveStatus = "This calendar event needs review before a copy can be saved.";
                return null;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine($"Calendar copy source review held: {exception.GetType().Name}");
            if (OwnsOperation()) CalendarSaveStatus = "This calendar event needs review before a copy can be saved.";
            return null;
        }

        // The record contains borrowed collections. Copy them on the UI side
        // before Task.Run so later selection/editor changes cannot retarget it.
        try
        {
            if (kind == CalendarExportDocumentKind.Publish &&
                (exportEvent.AttendeeEmails is null ||
                 exportEvent.AttendeeEmails.Count > IcsCalendarService.MaximumPublishAttendees ||
                 exportEvent.ReminderOffsetsMinutesBefore?.Count > IcsCalendarService.MaximumPublishReminders))
                throw new InvalidDataException("Calendar export source exceeds its collection limits.");
            exportEvent = exportEvent with
            {
                AttendeeEmails = kind == CalendarExportDocumentKind.Publish
                    ? exportEvent.AttendeeEmails.ToArray()
                    : Array.Empty<string>(),
                ReminderOffsetsMinutesBefore = kind == CalendarExportDocumentKind.Publish
                    ? exportEvent.ReminderOffsetsMinutesBefore?.ToArray()
                    : null,
                Temporal = exportEvent.Temporal?.ValidateAndSnapshot(cancellationToken)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (OwnsOperation()) CalendarSaveStatus = "Calendar copy preparation was cancelled before a destination was opened.";
            return null;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (OwnsOperation()) CalendarSaveStatus = "This calendar event exceeds the complete-copy limits or needs review.";
            Debug.WriteLine($"Calendar copy source capture held: {exception.GetType().Name}");
            return null;
        }

        var attendee = CalendarRsvpAttendeeEmail;
        if (kind == CalendarExportDocumentKind.Reply &&
            (attendee is null || attendee.Length > DraftRequestCapture.MaximumReferenceCharacters ||
             string.IsNullOrWhiteSpace(attendee)))
        {
            if (OwnsOperation()) CalendarSaveStatus = "Enter a valid attendee address before saving a reply copy.";
            return null;
        }

        // Bound filename work before sanitizing source-controlled text.
        string suggestedFileName;
        try
        {
            suggestedFileName = kind == CalendarExportDocumentKind.Reply
                ? CalendarExportFileName(selectedEvent.OccurrenceStartsAt,
                    exportEvent.Summary, $"-{response}-reply")
                : CalendarExportFileName(selectedEvent.OccurrenceStartsAt,
                    exportEvent.Summary, string.Empty);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (OwnsOperation()) CalendarSaveStatus = "A safe calendar filename could not be prepared.";
            Debug.WriteLine($"Calendar copy filename held: {exception.GetType().Name}");
            return null;
        }

        try
        {
            var document = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ics = kind == CalendarExportDocumentKind.Reply
                    ? icsCalendarService.GenerateReply(
                        new ParsedCalendarInvite(exportEvent, "REQUEST", string.Empty, string.Empty),
                        attendee!.Trim(), response, DraftRequestCapture.MaximumAttachmentBytes, cancellationToken)
                    : icsCalendarService.GeneratePublish(
                        exportEvent, IcsCalendarService.MaximumPublishUtf8Bytes, cancellationToken);
                return CalendarExportDocument.Create(ics, suggestedFileName, kind, operationId);
            }, cancellationToken);
            if (OwnsOperation()) return document;
            document.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (OwnsOperation()) CalendarSaveStatus = "Calendar copy preparation was cancelled before a destination was opened.";
        }
        catch (IcsGenerationException exception)
        {
            if (OwnsOperation()) CalendarSaveStatus = exception.Reason == IcsGenerationFailureReason.OutputLimitExceeded
                ? "The complete calendar copy exceeds its size limit. Shorten the event before saving."
                : "The calendar event time or time zone needs review before saving a copy.";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidDataException or EncoderFallbackException)
        {
            if (OwnsOperation()) CalendarSaveStatus = "The calendar source could not be encoded as a complete iCalendar copy.";
            Debug.WriteLine($"Calendar copy preparation held: {exception.GetType().Name}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (OwnsOperation()) CalendarSaveStatus = "A complete calendar copy could not be prepared. Review the event before retrying.";
            Debug.WriteLine($"Calendar copy preparation held: {exception.GetType().Name}");
        }
        return null;
    }

    public void ReportCalendarSaveResult(CalendarSaveOutcome outcome, string sourceOperationId)
    {
        if (disposed || string.IsNullOrEmpty(sourceOperationId) ||
            !string.Equals(activeCalendarSaveOperationId, sourceOperationId, StringComparison.Ordinal)) return;
        var generation = Interlocked.Read(ref calendarSaveGeneration);
        var copyKind = activeCalendarSaveKind == CalendarExportDocumentKind.Reply
            ? "RSVP reply copy"
            : "Calendar event copy";
        // Consume this result before audit/status observers can reenter it.
        activeCalendarSaveOperationId = null;
        activeCalendarSaveKind = null;
        bool OwnsResult() => !disposed &&
            generation == Interlocked.Read(ref calendarSaveGeneration) &&
            activeCalendarSaveOperationId is null;
        var status = outcome switch
        {
            CalendarSaveOutcome.Saved => $"{copyKind} saved to the chosen destination. No invitation or reply was sent.",
            CalendarSaveOutcome.Cancelled => $"{copyKind} save cancelled before Tapal opened a destination for writing.",
            CalendarSaveOutcome.Unavailable => $"Saving the {copyKind.ToLowerInvariant()} to a chosen destination is unavailable on this device.",
            _ => $"A complete {copyKind.ToLowerInvariant()} could not be confirmed. The chosen destination may contain a partial or replaced file."
        };
        var statusBefore = Interlocked.Read(ref calendarSaveStatusChangeVersion);
        var headlineBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
        try { AddAudit("User", "Calendar copy save", outcome == CalendarSaveOutcome.Saved ? "One captured copy saved" : "Copy not confirmed"); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Debug.WriteLine($"Calendar copy audit presentation failed: {exception.GetType().Name}");
        }
        if (!OwnsResult() || Interlocked.Read(ref calendarSaveStatusChangeVersion) != statusBefore) return;
        try { CalendarSaveStatus = status; }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The setter stores the result before notifying observers. Preserve a
            // chance to publish the headline if an observer then throws.
            Debug.WriteLine($"Calendar copy status presentation failed: {exception.GetType().Name}");
        }
        var statusAfter = Interlocked.Read(ref calendarSaveStatusChangeVersion);
        if (OwnsResult() &&
            string.Equals(CalendarSaveStatus, status, StringComparison.Ordinal) &&
            (statusAfter == statusBefore || statusAfter == statusBefore + 1) &&
            Interlocked.Read(ref forwardStatusAssignmentVersion) == headlineBefore)
            StatusText = status;
    }
}
