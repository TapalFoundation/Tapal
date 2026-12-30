// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Calendar;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

/// <summary>
/// Verification of bounded public IcsCalendarService.GeneratePublish limits,
/// Unicode rune-safe 75-octet folding, VTIMEZONE generation, and control-character refusal (L1909).
/// </summary>
public sealed class IcsCalendarPublishBoundsTests
{
    private static CalendarEvent CreateBaseEvent(
        string summary = "Team Sync",
        string? timeZoneId = "UTC",
        IReadOnlyList<string>? attendees = null,
        IReadOnlyList<int>? reminders = null) =>
        new(
            Id: "evt-bounds-1",
            ExternalUid: "uid-bounds-1",
            Summary: summary,
            StartsAt: new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero),
            EndsAt: new DateTimeOffset(2026, 10, 20, 10, 0, 0, TimeSpan.Zero),
            Location: "Room 101",
            OrganizerEmail: "organizer@example.com",
            AttendeeEmails: attendees ?? [],
            ReminderMinutesBefore: 15,
            TimeZoneId: timeZoneId,
            AvailabilityStatus: "Busy",
            ReminderOffsetsMinutesBefore: reminders,
            SourceAccountId: "acct-1");

    [Fact]
    public void GeneratePublish_enforces_exact_attendee_and_reminder_caps_and_utf8_output_limit()
    {
        var service = new IcsCalendarService();

        var maxAttendees = Enumerable.Range(0, IcsCalendarService.MaximumPublishAttendees)
            .Select(i => $"user{i}@example.com")
            .ToArray();
        var maxReminders = Enumerable.Range(1, IcsCalendarService.MaximumPublishReminders).ToArray();

        var okIcs = service.GeneratePublish(CreateBaseEvent(attendees: maxAttendees, reminders: maxReminders));
        Assert.Contains("BEGIN:VCALENDAR", okIcs, StringComparison.Ordinal);
        Assert.Contains("END:VCALENDAR", okIcs, StringComparison.Ordinal);
        var unfoldedOkIcs = okIcs.Replace("\r\n ", string.Empty, StringComparison.Ordinal);
        Assert.Contains($"ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:user{IcsCalendarService.MaximumPublishAttendees - 1}@example.com", unfoldedOkIcs, StringComparison.Ordinal);

        var overAttendees = maxAttendees.Append("overflow@example.com").ToArray();
        var attendeeEx = Assert.Throws<IcsGenerationException>(() =>
            service.GeneratePublish(CreateBaseEvent(attendees: overAttendees)));
        Assert.Equal(IcsGenerationFailureReason.OutputLimitExceeded, attendeeEx.Reason);

        var overReminders = maxReminders.Append(999).ToArray();
        var reminderEx = Assert.Throws<IcsGenerationException>(() =>
            service.GeneratePublish(CreateBaseEvent(reminders: overReminders)));
        Assert.Equal(IcsGenerationFailureReason.OutputLimitExceeded, reminderEx.Reason);

        // Caller-specified output byte cap refuses before unbounded allocation.
        var capEx = Assert.Throws<IcsGenerationException>(() =>
            service.GeneratePublish(CreateBaseEvent(summary: new string('A', 200)), maximumUtf8Bytes: 128, CancellationToken.None));
        Assert.Equal(IcsGenerationFailureReason.OutputLimitExceeded, capEx.Reason);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.GeneratePublish(CreateBaseEvent(), maximumUtf8Bytes: 0, CancellationToken.None));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            service.GeneratePublish(CreateBaseEvent(), maximumUtf8Bytes: IcsCalendarService.MaximumPublishUtf8Bytes + 1, CancellationToken.None));
    }

    [Fact]
    public void GeneratePublish_folds_utf8_at_75_octets_without_splitting_multibyte_runes_and_rejects_invalid_scalars()
    {
        var service = new IcsCalendarService();
        // Mix of 4-byte emoji (😀) and CJK characters spanning multiple 75-byte fold boundaries.
        var multibyteSummary = string.Concat(Enumerable.Repeat("Launch🚀会議🎉", 25));

        var ics = service.GeneratePublish(CreateBaseEvent(summary: multibyteSummary, timeZoneId: "America/New_York"));
        Assert.Contains("BEGIN:VTIMEZONE", ics, StringComparison.Ordinal);
        Assert.Contains("TZID:America/New_York", ics, StringComparison.Ordinal);

        var lines = ics.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(line) <= 75,
                $"Line exceeds 75 UTF-8 octets: {line}");
        }

        // Round-trip via ParseInvites restores complete unsplit multibyte summary.
        var parsed = Assert.Single(service.ParseInvites(ics));
        Assert.Equal(multibyteSummary, parsed.Event.Summary);

        // Lone high surrogate rejects cleanly before writing invalid UTF-8.
        Assert.Throws<ArgumentException>(() =>
            service.GeneratePublish(CreateBaseEvent(summary: "bad\ud800scalar")));

        // Invalid Unicode scalar in attendee and CRLF control-character escaping prevent raw header injection.
        Assert.Throws<ArgumentException>(() =>
            service.GeneratePublish(CreateBaseEvent(attendees: ["bad\ud800@example.com"])));
        var crlfIcs = service.GeneratePublish(CreateBaseEvent(attendees: ["bad\r\nATTACK:1@example.com"]));
        Assert.DoesNotContain("\r\nATTACK:", crlfIcs, StringComparison.Ordinal);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            service.GeneratePublish(CreateBaseEvent(), IcsCalendarService.MaximumPublishUtf8Bytes, cts.Token));
    }
}
