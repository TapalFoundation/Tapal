// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>Bounded immutable value capture only; no row, version or mutation authority is issued.</summary>
public sealed record CapturedLocalCalendarMutation(LocalCalendarMutationRequest Request,
    CalendarEvent? Proposed, CalendarMutationGuard? Expected, CalendarSlotProbe? Probe);

/// <summary>Original local Calendar capture refusal data, translated by the genuine product writer.</summary>
public sealed class LocalCalendarInputException(LocalCalendarMutationStatus status, LocalCalendarMutationReason reason) : Exception
{
    public LocalCalendarMutationStatus Status { get; } = status;
    public LocalCalendarMutationReason Reason { get; } = reason;
}

/// <summary>The single original capture policy for ordinary local Calendar inputs and inert restore projections.</summary>
public static class LocalCalendarMutationCapture
{
    public const int MaximumFieldCharacters = 65536;
    public const long MaximumRequestCharacters = 16L * 1024 * 1024;
    public const int MaximumFamilyRows = 4096;
    public static CalendarOccurrenceLimits SemanticLimits { get; } =
        CalendarOccurrenceLimits.Default with { MaximumSourceRows = MaximumFamilyRows * 2 };

    public static void RequireSemantics(CalendarLocalFamilyAdmissionResult facts)
    {
        if (facts.Status == CalendarOccurrenceStatus.Complete) return;
        throw facts.Status switch
        {
            CalendarOccurrenceStatus.ResourceLimit => new LocalCalendarInputException(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit),
            CalendarOccurrenceStatus.Unsupported => new LocalCalendarInputException(LocalCalendarMutationStatus.Unsupported, LocalCalendarMutationReason.UnsupportedRecurrence),
            CalendarOccurrenceStatus.Conflict => new LocalCalendarInputException(LocalCalendarMutationStatus.Conflict, LocalCalendarMutationReason.RecurrenceConflict),
            _ => new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidRecurrence)
        };
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse(LocalCalendarMutationStatus status, LocalCalendarMutationReason reason) =>
        throw new LocalCalendarInputException(status, reason);

    public static CapturedLocalCalendarMutation Capture(LocalCalendarMutationRequest request, CancellationToken token)
    {
        if (request is null) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
        long characters = 0;
        CalendarEvent? proposed = null;
        CalendarMutationGuard? guard = null;
        CalendarSlotProbe? probe = null;
        switch (request)
        {
            case CreateLocalCalendarRoot create: proposed = Event(create.Proposed); break;
            case ReplaceLocalCalendarEvent replace: proposed = Event(replace.Proposed); guard = Guard(replace.Expected); break;
            case WriteLocalCalendarOccurrence write:
                proposed = Event(write.Proposed); guard = Guard(write.Expected); probe = Probe(write.Original);
                if (write.ExpectedExistingChildId is not null) Identity(write.ExpectedExistingChildId);
                break;
            case RestoreLocalCalendarOccurrence restore:
                Identity(restore.CancellationEventId); guard = Guard(restore.Expected); probe = Probe(restore.Original); break;
            case DeleteLocalCalendarLeaf delete: Identity(delete.EventId); guard = Guard(delete.Expected); break;
            case DeleteLocalCalendarSeries delete: guard = Guard(delete.Expected); break;
            default: Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput); break;
        }
        LocalCalendarMutationRequest captured = request switch
        {
            CreateLocalCalendarRoot => new CreateLocalCalendarRoot(proposed!),
            ReplaceLocalCalendarEvent => new ReplaceLocalCalendarEvent(proposed!, guard!),
            WriteLocalCalendarOccurrence write => new WriteLocalCalendarOccurrence(proposed!, guard!, probe!, write.ExpectedExistingChildId),
            RestoreLocalCalendarOccurrence restore => new RestoreLocalCalendarOccurrence(restore.CancellationEventId, guard!, probe!),
            DeleteLocalCalendarLeaf delete => new DeleteLocalCalendarLeaf(delete.EventId, guard!),
            DeleteLocalCalendarSeries => new DeleteLocalCalendarSeries(guard!),
            _ => throw new InvalidOperationException("Unknown captured calendar intent.")
        };
        token.ThrowIfCancellationRequested();
        return new(captured, proposed, guard, probe);

        void Charge(long count)
        {
            token.ThrowIfCancellationRequested();
            if (count < 0 || count > MaximumRequestCharacters - characters)
                Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            characters += count;
        }
        void Text(string? value, bool required = false)
        {
            if (value is null)
            {
                if (required) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
                return;
            }
            if (value.Length > MaximumFieldCharacters)
                Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            Charge(value.Length);
            for (var index = 0; index < value.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                if (char.IsLowSurrogate(value[index]) ||
                    (char.IsHighSurrogate(value[index]) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))))
                    Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            }
        }
        void Identity(string? value)
        {
            Text(value, required: true);
            if (!IsValidIdentity(value, token))
                Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
        }
        CalendarRowVersion Version(CalendarRowVersion? value)
        {
            if (value is null) throw new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            Identity(value.EventId); Text(value.Incarnation, required: true);
            if (value.Revision < 0 || value.Incarnation.Length != 32 || value.Incarnation.Any(c => c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))))
                Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            return value with { };
        }
        CalendarMutationGuard Guard(CalendarMutationGuard? value)
        {
            if (value?.DirectChildren is null) throw new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            var root = Version(value.Root);
            var source = value.DirectChildren;
            var count = source.Count;
            if (count is < 0 or >= MaximumFamilyRows)
                Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            var copy = new CalendarRowVersion[count];
            var ids = new HashSet<string>(StringComparer.Ordinal) { root.EventId };
            for (var index = 0; index < count; index++)
            {
                copy[index] = Version(source[index]);
                if (!ids.Add(copy[index].EventId)) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            }
            if (source.Count != count) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            Array.Sort(copy, (left, right) => string.CompareOrdinal(left.EventId, right.EventId));
            token.ThrowIfCancellationRequested();
            return new(root, Array.AsReadOnly(copy));
        }
        CalendarTemporalMetadata? Temporal(CalendarTemporalMetadata? value)
        {
            if (value is null) return null;
            CalendarTemporalMetadata captured;
            try
            {
                var zones = Copy(value.TimeZones, CalendarTemporalLimits.MaximumTimeZones);
                var dates = Copy(value.RecurrenceDates, CalendarTemporalLimits.MaximumRecurrenceValues);
                var exclusions = Copy(value.ExclusionDates, CalendarTemporalLimits.MaximumRecurrenceValues);
                captured = (value with { TimeZones = zones, RecurrenceDates = dates, ExclusionDates = exclusions }).ValidateAndSnapshot(token);
            }
            catch (ArgumentException) { token.ThrowIfCancellationRequested(); throw new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput); }
            Charge(captured.Start.TimeZoneId?.Length ?? 0); Charge(captured.End?.TimeZoneId?.Length ?? 0); Charge(captured.RecurrenceId?.TimeZoneId?.Length ?? 0);
            foreach (var date in captured.RecurrenceDates.Concat(captured.ExclusionDates)) Charge(date.TimeZoneId?.Length ?? 0);
            foreach (var zone in captured.TimeZones) { Charge(zone.SourceScope.Length); Charge(zone.TimeZoneId.Length); Charge(zone.ComponentText.Length); }
            return captured;
        }
        IReadOnlyList<T> Copy<T>(IReadOnlyList<T>? source, int maximum)
        {
            if (source is null) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            var count = source.Count;
            if (count < 0 || count > maximum) Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            var copy = new T[count];
            for (var index = 0; index < count; index++) { token.ThrowIfCancellationRequested(); copy[index] = source[index]; }
            if (source.Count != count) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            return Array.AsReadOnly(copy);
        }
        CalendarSlotProbe Probe(CalendarSlotProbe? value)
        {
            if (value is null) throw new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            Identity(value.ExpectedOccurrenceKey);
            var temporal = Temporal(new CalendarTemporalMetadata(1, value.OriginalStart, null, null,
                CalendarTemporalEndForm.DerivedDefault, null, value.OriginalTimeZones,
                Array.Empty<CalendarTemporalValue>(), Array.Empty<CalendarTemporalValue>()))!;
            return new(temporal.Start, temporal.TimeZones, value.ExpectedOccurrenceKey);
        }
        CalendarEvent Event(CalendarEvent? value)
        {
            if (value is null) throw new LocalCalendarInputException(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            Identity(value.Id); Text(value.ExternalUid); Text(value.Summary, required: true); Text(value.Location);
            Text(value.OrganizerEmail); Text(value.RecurrenceRule); Text(value.TimeZoneId); Text(value.AvailabilityStatus);
            Text(value.RecurrenceExceptionKind);
            if (value.RecurrenceParentId is not null) Identity(value.RecurrenceParentId);
            if (value.SourceAccountId is not null) Refuse(LocalCalendarMutationStatus.NotLocal, LocalCalendarMutationReason.ProviderOwned);
            if (value.EndsAt < value.StartsAt || value.ReminderMinutesBefore is < 0 or > 10080 || value.AttendeeEmails is null)
                Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            var sourceAttendees = value.AttendeeEmails!;
            var count = sourceAttendees.Count;
            if (count is < 0 or > 256) Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            var attendees = new string[count];
            for (var index = 0; index < count; index++) { var item = sourceAttendees[index]; Text(item, required: true); attendees[index] = item; }
            if (sourceAttendees.Count != count) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            var sourceOffsets = value.ReminderOffsetsMinutesBefore;
            var offsetCount = sourceOffsets?.Count ?? 0;
            if (offsetCount is < 0 or > 64) Refuse(LocalCalendarMutationStatus.LimitExceeded, LocalCalendarMutationReason.ResourceLimit);
            var offsets = new int[sourceOffsets is null ? value.ReminderMinutesBefore is null ? 0 : 1 : offsetCount];
            if (sourceOffsets is null && value.ReminderMinutesBefore is { } primary) offsets[0] = primary;
            var distinct = new HashSet<int>();
            for (var index = 0; index < offsetCount; index++)
            {
                token.ThrowIfCancellationRequested(); var item = sourceOffsets![index];
                if (item is < 0 or > 10080 || !distinct.Add(item)) Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
                offsets[index] = item;
            }
            if (sourceOffsets is not null && (sourceOffsets.Count != offsetCount ||
                value.ReminderMinutesBefore is { } first && !distinct.Contains(first)))
                Refuse(LocalCalendarMutationStatus.InvalidSource, LocalCalendarMutationReason.InvalidInput);
            return value with { AttendeeEmails = Array.AsReadOnly(attendees), ReminderOffsetsMinutesBefore = Array.AsReadOnly(offsets), Temporal = Temporal(value.Temporal) };
        }
    }

    public static bool IsValidIdentity(string? value, CancellationToken cancellationToken)
    {
        if (value is null || value.Length is 0 or > 65536) return false;
        var nonWhitespace = false;
        for (var index = 0; index < value.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var character = value[index];
            if (char.IsControl(character) || char.IsLowSurrogate(character)) return false;
            if (!char.IsWhiteSpace(character)) nonWhitespace = true;
            if (char.IsHighSurrogate(character) && (++index >= value.Length || !char.IsLowSurrogate(value[index]))) return false;
        }
        return nonWhitespace;
    }

}
