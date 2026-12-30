// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public enum CalendarRsvpDeliveryScope
{
    LocalOnlyNotSent = 0,
    LocalDraftPrepared = 1,
    LocalIcsExported = 2,
    ProviderAcknowledged = 3
}

public sealed record CalendarLocalRsvpReceipt(
    string EventId,
    string AttendeeEmail,
    CalendarInviteResponse Response,
    string PartStat,
    CalendarRsvpDeliveryScope DeliveryScope,
    bool IsProviderAcknowledged,
    DateTimeOffset RecordedAtUtc,
    string Summary);

public static class CalendarRsvpStateClassifier
{
    public const int MaximumAttendeeEmailCharacters = 4096;

    public static string ToPartStat(CalendarInviteResponse response) => response switch
    {
        CalendarInviteResponse.Accept => "ACCEPTED",
        CalendarInviteResponse.Tentative => "TENTATIVE",
        CalendarInviteResponse.Decline => "DECLINED",
        _ => throw new ArgumentOutOfRangeException(nameof(response), response, null)
    };

    public static CalendarLocalRsvpReceipt CreateLocalReceipt(
        string eventId,
        string attendeeEmail,
        CalendarInviteResponse response,
        CalendarRsvpDeliveryScope deliveryScope,
        DateTimeOffset recordedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(eventId))
        {
            throw new ArgumentException("Calendar event ID is required.", nameof(eventId));
        }

        if (!Enum.IsDefined(response))
        {
            throw new ArgumentOutOfRangeException(nameof(response), response, null);
        }

        if (!Enum.IsDefined(deliveryScope))
        {
            throw new ArgumentOutOfRangeException(nameof(deliveryScope), deliveryScope, null);
        }

        if (deliveryScope == CalendarRsvpDeliveryScope.ProviderAcknowledged)
        {
            throw new ArgumentException(
                "Local RSVP receipt helpers cannot assert provider acknowledgement.",
                nameof(deliveryScope));
        }

        ArgumentNullException.ThrowIfNull(attendeeEmail);
        var trimmedEmail = attendeeEmail.Trim();
        if (trimmedEmail.Length == 0 || trimmedEmail.Length > MaximumAttendeeEmailCharacters)
        {
            throw new ArgumentException(
                $"Attendee email must be between 1 and {MaximumAttendeeEmailCharacters} characters.",
                nameof(attendeeEmail));
        }

        for (var i = 0; i < trimmedEmail.Length; i++)
        {
            if (char.IsControl(trimmedEmail[i]))
            {
                throw new ArgumentException("Attendee email cannot contain control characters.", nameof(attendeeEmail));
            }
        }

        var atIndex = trimmedEmail.IndexOf('@');
        if (atIndex <= 0 || atIndex >= trimmedEmail.Length - 1)
        {
            throw new ArgumentException("Attendee email must be a valid address.", nameof(attendeeEmail));
        }

        var partStat = ToPartStat(response);
        var summary = deliveryScope switch
        {
            CalendarRsvpDeliveryScope.LocalIcsExported =>
                $"Local iMIP reply file exported ({partStat}); automatic send and provider acknowledgement remain off.",
            CalendarRsvpDeliveryScope.LocalDraftPrepared =>
                $"Local mail RSVP draft prepared for review ({partStat}); reply has not been sent automatically.",
            _ =>
                $"Local RSVP response recorded ({partStat}); reply has not been exported or sent."
        };

        return new CalendarLocalRsvpReceipt(
            eventId.Trim(),
            trimmedEmail,
            response,
            partStat,
            deliveryScope,
            IsProviderAcknowledged: false,
            recordedAtUtc,
            summary);
    }
}

public sealed record CalendarBusyBlock(
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    int OverlappingEventCount,
    IReadOnlyList<string> AccountScopes);

public sealed record CalendarFreeSlot(
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt);

public sealed record CalendarFreeBusySummary(
    DateTimeOffset WindowStartsAt,
    DateTimeOffset WindowEndsAt,
    IReadOnlyList<CalendarBusyBlock> BusyBlocks,
    IReadOnlyList<CalendarFreeSlot> FreeSlots,
    int TotalBusyEvents,
    int CrossAccountOverlapCount,
    int ExcludedCancelledOrFreeCount,
    string Headline);

public static class CalendarFreeBusyAggregator
{
    public static CalendarFreeBusySummary Aggregate(
        IEnumerable<(CalendarEvent Event, string AccountScope, bool IsRecurrenceCancellation)> entries,
        DateTimeOffset windowStartsAt,
        DateTimeOffset windowEndsAt)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (windowEndsAt <= windowStartsAt)
        {
            throw new ArgumentOutOfRangeException(
                nameof(windowEndsAt),
                "Free/busy aggregation window end must follow start.");
        }

        var active = new List<(DateTimeOffset Start, DateTimeOffset End, string Scope)>();
        var excludedCount = 0;

        foreach (var entry in entries)
        {
            var ev = entry.Event;
            if (ev is null)
            {
                continue;
            }

            var isCancelled = entry.IsRecurrenceCancellation ||
                string.Equals(ev.RecurrenceExceptionKind, "Cancelled", StringComparison.OrdinalIgnoreCase);
            var normalizedAvailability = ev.AvailabilityStatus?
                .Trim()
                .Replace(" ", string.Empty, StringComparison.Ordinal)
                .ToUpperInvariant();
            var isFree = normalizedAvailability is "FREE" or "TRANSPARENT";

            if (isCancelled || isFree)
            {
                excludedCount++;
                continue;
            }

            if (ev.EndsAt <= ev.StartsAt)
            {
                continue;
            }

            var start = ev.StartsAt > windowStartsAt ? ev.StartsAt : windowStartsAt;
            var end = ev.EndsAt < windowEndsAt ? ev.EndsAt : windowEndsAt;
            if (end <= start)
            {
                continue;
            }

            var scope = string.IsNullOrWhiteSpace(entry.AccountScope)
                ? "local"
                : entry.AccountScope.Trim();
            active.Add((start, end, scope));
        }

        active.Sort(static (left, right) =>
        {
            var startCmp = left.Start.CompareTo(right.Start);
            if (startCmp != 0)
            {
                return startCmp;
            }

            var endCmp = left.End.CompareTo(right.End);
            return endCmp != 0
                ? endCmp
                : StringComparer.OrdinalIgnoreCase.Compare(left.Scope, right.Scope);
        });

        var crossAccountOverlaps = 0;
        for (var i = 0; i < active.Count; i++)
        {
            var first = active[i];
            for (var j = i + 1; j < active.Count; j++)
            {
                var second = active[j];
                if (second.Start >= first.End)
                {
                    break;
                }

                if (!string.Equals(first.Scope, second.Scope, StringComparison.OrdinalIgnoreCase))
                {
                    crossAccountOverlaps++;
                }
            }
        }

        var busyBlocks = new List<CalendarBusyBlock>();
        if (active.Count > 0)
        {
            var blockStart = active[0].Start;
            var blockEnd = active[0].End;
            var blockCount = 1;
            var blockScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { active[0].Scope };

            for (var i = 1; i < active.Count; i++)
            {
                var item = active[i];
                if (item.Start <= blockEnd)
                {
                    if (item.End > blockEnd)
                    {
                        blockEnd = item.End;
                    }

                    blockCount++;
                    blockScopes.Add(item.Scope);
                }
                else
                {
                    busyBlocks.Add(new CalendarBusyBlock(
                        blockStart,
                        blockEnd,
                        blockCount,
                        blockScopes.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToArray()));
                    blockStart = item.Start;
                    blockEnd = item.End;
                    blockCount = 1;
                    blockScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { item.Scope };
                }
            }

            busyBlocks.Add(new CalendarBusyBlock(
                blockStart,
                blockEnd,
                blockCount,
                blockScopes.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        var freeSlots = new List<CalendarFreeSlot>();
        var cursor = windowStartsAt;
        foreach (var block in busyBlocks)
        {
            if (block.StartsAt > cursor)
            {
                freeSlots.Add(new CalendarFreeSlot(cursor, block.StartsAt));
            }

            if (block.EndsAt > cursor)
            {
                cursor = block.EndsAt;
            }
        }

        if (cursor < windowEndsAt)
        {
            freeSlots.Add(new CalendarFreeSlot(cursor, windowEndsAt));
        }

        var headline = active.Count == 0
            ? $"All open across {freeSlots.Count} free slot(s) in the selected range."
            : $"{active.Count} busy event(s) in {busyBlocks.Count} busy block(s), {freeSlots.Count} open slot(s), {crossAccountOverlaps} cross-account overlap(s).";

        return new CalendarFreeBusySummary(
            windowStartsAt,
            windowEndsAt,
            busyBlocks,
            freeSlots,
            active.Count,
            crossAccountOverlaps,
            excludedCount,
            headline);
    }
}
