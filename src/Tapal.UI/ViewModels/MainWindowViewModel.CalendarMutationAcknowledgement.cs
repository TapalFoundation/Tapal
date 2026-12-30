using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Returned evidence is checked before discarding the draft. It is never installed as a fresh edit guard.
    private static void ValidateCalendarMutationAcknowledgement(CalendarEditSession session,
        LocalCalendarMutationRequest request, LocalCalendarMutationResult result)
    {
        if (result.Reason is not null || result.AffectedEventIds is null) throw Invalid();
        var expected = request switch
        {
            CreateLocalCalendarRoot create => new[] { create.Proposed.Id },
            ReplaceLocalCalendarEvent replace => new[] { replace.Proposed.Id },
            WriteLocalCalendarOccurrence write => new[] { write.Proposed.Id },
            RestoreLocalCalendarOccurrence restore => new[] { restore.CancellationEventId },
            DeleteLocalCalendarLeaf delete => new[] { delete.EventId },
            DeleteLocalCalendarSeries delete => new[] { delete.Expected.Root.EventId }.Concat(delete.Expected.DirectChildren.Select(item => item.EventId)).ToArray(),
            _ => throw Invalid()
        };
        var noChange = result.Status == LocalCalendarMutationStatus.NoChange;
        if (noChange && request is not ReplaceLocalCalendarEvent &&
            request is not WriteLocalCalendarOccurrence { ExpectedExistingChildId: not null }) throw Invalid();
        var input = result.AffectedEventIds;
        var count = input.Count;
        if (count != (noChange ? 0 : expected.Length) || count > 4096) throw Invalid();
        var observedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            var id = input[index];
            if (id is null || id.Length > 65536 || !observedIds.Add(id)) throw Invalid();
        }
        if (input.Count != count || !noChange && !observedIds.SetEquals(expected)) throw Invalid();

        var proposed = request switch
        {
            CreateLocalCalendarRoot create => create.Proposed,
            ReplaceLocalCalendarEvent replace => replace.Proposed,
            WriteLocalCalendarOccurrence write => write.Proposed,
            _ => null
        };
        var removesFamily = request is DeleteLocalCalendarSeries ||
            request is DeleteLocalCalendarLeaf leaf && leaf.EventId == session.Context!.RootEvent.Id;
        if (removesFamily)
        {
            if (result.Context is not null) throw Invalid();
            return;
        }
        var selectedId = proposed?.Id ?? session.Context!.RootEvent.Id;
        if (result.Context is null) throw Invalid();
        var next = CaptureCalendarEditContext(result.Context, selectedId);
        var expectedRootId = session.Context?.RootEvent.Id ?? proposed!.Id;
        if (next.RootEvent.Id != expectedRootId) throw Invalid();
        var priorRows = session.Context is null ? new Dictionary<string, CalendarEvent>(StringComparer.Ordinal) :
            new[] { session.Context.RootEvent }.Concat(session.Context.DirectChildren).ToDictionary(item => item.Id, StringComparer.Ordinal);
        var expectedRows = new Dictionary<string, CalendarEvent>(priorRows, StringComparer.Ordinal);
        if (proposed is not null) expectedRows[proposed.Id] = proposed;
        else foreach (var id in expected) expectedRows.Remove(id);
        var actualRows = new[] { next.RootEvent }.Concat(next.DirectChildren).ToArray();
        if (actualRows.Length != expectedRows.Count) throw Invalid();
        foreach (var row in actualRows)
        {
            if (!expectedRows.TryGetValue(row.Id, out var value)) throw Invalid();
            if (proposed?.Id == row.Id)
            {
                priorRows.TryGetValue(row.Id, out var old);
                // The writer preserves exact unchanged caches and normalizes only changed/new caches.
                value = value with
                {
                    StartsAt = old is not null && old.StartsAt.EqualsExact(value.StartsAt) ? old.StartsAt : value.StartsAt.ToUniversalTime(),
                    EndsAt = old is not null && old.EndsAt.EqualsExact(value.EndsAt) ? old.EndsAt : value.EndsAt.ToUniversalTime(),
                    RecurrenceOriginalStartsAt = old is null || old.Temporal is null && value.Temporal is not null && request is WriteLocalCalendarOccurrence
                        ? value.RecurrenceOriginalStartsAt?.ToUniversalTime() : old.RecurrenceOriginalStartsAt
                };
            }
            if (!SameEvent(row, value)) throw Invalid();
        }

        var priorVersions = session.Context is null ? new Dictionary<string, CalendarRowVersion>(StringComparer.Ordinal) :
            new[] { session.Context.Guard.Root }.Concat(session.Context.Guard.DirectChildren).ToDictionary(item => item.EventId, StringComparer.Ordinal);
        foreach (var version in new[] { next.Guard.Root }.Concat(next.Guard.DirectChildren))
        {
            if (!priorVersions.TryGetValue(version.EventId, out var old))
            {
                if (proposed?.Id != version.EventId || version.Revision != 0) throw Invalid();
            }
            else
            {
                var increment = !noChange && proposed?.Id == version.EventId;
                if (version.Incarnation != old.Incarnation || increment && old.Revision == long.MaxValue ||
                    version.Revision != old.Revision + (increment ? 1 : 0)) throw Invalid();
            }
        }
        static bool SameEvent(CalendarEvent left, CalendarEvent right) =>
            left.Id == right.Id && left.SourceAccountId == right.SourceAccountId && left.ExternalUid == right.ExternalUid &&
            left.Summary == right.Summary && left.StartsAt.EqualsExact(right.StartsAt) && left.EndsAt.EqualsExact(right.EndsAt) &&
            left.Location == right.Location && left.OrganizerEmail == right.OrganizerEmail &&
            left.AttendeeEmails.SequenceEqual(right.AttendeeEmails, StringComparer.Ordinal) &&
            left.RecurrenceRule == right.RecurrenceRule && left.ReminderMinutesBefore == right.ReminderMinutesBefore &&
            left.TimeZoneId == right.TimeZoneId && left.AvailabilityStatus == right.AvailabilityStatus &&
            left.RecurrenceParentId == right.RecurrenceParentId && SameOriginal(left.RecurrenceOriginalStartsAt, right.RecurrenceOriginalStartsAt) &&
            left.RecurrenceExceptionKind == right.RecurrenceExceptionKind &&
            Reminders(left).SequenceEqual(Reminders(right)) && SameTemporal(left.Temporal, right.Temporal);
        static bool SameOriginal(DateTimeOffset? left, DateTimeOffset? right) =>
            left is null ? right is null : right is { } value && left.Value.EqualsExact(value);
        static IEnumerable<int> Reminders(CalendarEvent value) => value.ReminderOffsetsMinutesBefore ??
            (value.ReminderMinutesBefore is { } primary ? new[] { primary } : Array.Empty<int>());
        static bool SameTemporal(CalendarTemporalMetadata? left, CalendarTemporalMetadata? right) =>
            left is null ? right is null : right is not null && left.Version == right.Version && left.Start == right.Start &&
            left.End == right.End && left.RecurrenceId == right.RecurrenceId && left.EndForm == right.EndForm && left.Duration == right.Duration &&
            left.TimeZones.SequenceEqual(right.TimeZones) && left.RecurrenceDates.SequenceEqual(right.RecurrenceDates) &&
            left.ExclusionDates.SequenceEqual(right.ExclusionDates);
        static InvalidOperationException Invalid() => new("The returned calendar acknowledgement does not match the submitted operation.");
    }
}
