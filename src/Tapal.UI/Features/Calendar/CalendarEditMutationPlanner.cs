using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

internal sealed record CalendarEditMutationDecision(LocalCalendarMutationRequest Request, string Success);

// Chooses an explicit local request from the already-captured edit session.
// Submission and acknowledgement remain with MainWindowViewModel.
internal static class CalendarEditMutationPlanner
{
    internal static CalendarEditMutationDecision ForSave(CalendarEditSession session, CalendarEvent proposed) =>
        new(session.Intent switch
        {
            CalendarEditIntent.NewRoot => new CreateLocalCalendarRoot(proposed),
            CalendarEditIntent.Occurrence => new WriteLocalCalendarOccurrence(proposed, session.Context!.Guard,
                session.Original!, session.ExpectedExistingChildId),
            CalendarEditIntent.ReplaceRow or CalendarEditIntent.Series =>
                new ReplaceLocalCalendarEvent(proposed, session.Context!.Guard),
            _ => throw new InvalidOperationException("This calendar edit cannot be saved.")
        }, "Calendar event saved");

    internal static CalendarEditMutationDecision ForDelete(CalendarEditSession session, string cancelledExceptionKind) =>
        session.Intent switch
        {
            CalendarEditIntent.Occurrence => new(
                new WriteLocalCalendarOccurrence(session.Source! with { RecurrenceExceptionKind = cancelledExceptionKind },
                    session.Context!.Guard, session.Original!, session.ExpectedExistingChildId),
                "Calendar occurrence cancelled locally"),
            CalendarEditIntent.ReplaceRow => new(
                new DeleteLocalCalendarLeaf(session.Source!.Id, session.Context!.Guard),
                "Local calendar event deleted"),
            _ => throw new InvalidOperationException("This calendar edit cannot be deleted as a leaf.")
        };

    internal static CalendarEditMutationDecision ForRestore(CalendarEditSession session) =>
        session.Intent == CalendarEditIntent.Restore
            ? new(new RestoreLocalCalendarOccurrence(session.Source!.Id, session.Context!.Guard, session.Original!),
                "Calendar occurrence restored locally")
            : throw new InvalidOperationException("This calendar edit is not a cancellation review.");

    internal static CalendarEditMutationDecision ForSeriesDelete(CalendarEditSession session) =>
        session.Intent == CalendarEditIntent.Series
            ? new(new DeleteLocalCalendarSeries(session.Context!.Guard), "Entire local calendar series deleted")
            : throw new InvalidOperationException("This calendar edit is not a series deletion review.");
}
