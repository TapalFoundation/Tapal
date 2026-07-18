using System.Text;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Intelligence;
using Tapal.Core.Mime;

namespace Tapal.UnitTests;

public sealed class MailParityServiceTests
{
    [Fact]
    public void Categorization_ports_legacy_safe_cleanup_rules_and_preview()
    {
        var service = new MailCategorizationService();
        var messages = new[]
        {
            Summary("msg-1", "Notification: standup moved", "calendar@example.com", isRead: true),
            Summary("msg-2", "IEEE conference CFP", "chair@example.org", isRead: true),
            Summary("msg-3", "urgent invoice", "billing@example.com", isRead: false)
        };

        var categorization = service.Categorize(messages);
        var triage = service.Triage(messages);
        var preview = service.PreviewCleanup(categorization, "meeting-notification");

        Assert.Contains(categorization.Categories, bucket => bucket.Category == "meeting-notification" && bucket.SafeToDelete);
        Assert.Contains(categorization.Categories, bucket => bucket.Category == "academic" && !bucket.SafeToDelete);
        Assert.Equal(TriagePriority.Urgent, triage.Messages[0].Priority);
        Assert.True(preview.SafeToDelete);
        Assert.Equal(["msg-1"], preview.MessageIds);
    }

    [Fact]
    public void Daily_brief_uses_one_explainable_taxonomy_and_honors_local_correction()
    {
        var service = new MailCategorizationService();
        var flagged = Summary("flagged", "Board packet", "chief@example.com", isRead: false) with
        {
            IsFlagged = true
        };
        var action = Summary("action", "Invoice payment deadline", "billing@example.com", isRead: false);
        var read = Summary("read", "Build notification", "no-reply@example.com", isRead: false);
        var later = Summary("later", "Weekly roundup", "newsletter@example.com", isRead: false);
        var review = Summary("review", "Hello", "person@example.com", isRead: false);

        var classifications = new[] { flagged, action, read, later, review }
            .Select(message => service.ClassifyForDailyBrief(message))
            .ToArray();

        Assert.Equal(
            [DailyBriefLane.Now, DailyBriefLane.Action, DailyBriefLane.Read, DailyBriefLane.Later, DailyBriefLane.Review],
            classifications.Select(item => item.Lane).ToArray());
        Assert.All(classifications, classification => Assert.False(string.IsNullOrWhiteSpace(classification.Rationale)));
        Assert.Contains("flagged", classifications[0].Rationale, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("action signal", classifications[1].Rationale, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("automated", classifications[2].Rationale, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("bulk mail", classifications[3].Rationale, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No strong local priority signal", classifications[4].Rationale, StringComparison.Ordinal);

        var corrected = service.ClassifyForDailyBrief(flagged, DailyBriefLane.Later);

        Assert.Equal(DailyBriefLane.Later, corrected.Lane);
        Assert.True(corrected.IsUserCorrection);
        Assert.Contains("Provider categories are unchanged", corrected.Rationale, StringComparison.Ordinal);
    }

    [Fact]
    public void Ics_parser_extracts_invites_and_generates_imip_reply()
    {
        var service = new IcsCalendarService();
        var invites = service.ParseInvites("""
            BEGIN:VCALENDAR
            VERSION:2.0
            METHOD:REQUEST
            BEGIN:VEVENT
            UID:event-1
            SUMMARY:Design Review
            DTSTART;TZID=America/New_York:20260601T090000
            DTEND;TZID=America/New_York:20260601T100000
            RRULE:FREQ=WEEKLY;COUNT=2
            TRANSP:TRANSPARENT
            LOCATION:Room 1
            ORGANIZER:mailto:organizer@example.com
            ATTENDEE:mailto:reader@example.com
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Design Review
            TRIGGER:-PT30M
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Design Review
            TRIGGER:-PT5M
            END:VALARM
            END:VEVENT
            END:VCALENDAR
            """);

        var reply = service.GenerateReply(invites[0], "reader@example.com", CalendarInviteResponse.Accept);
        var publish = service.GeneratePublish(invites[0].Event);
        var unfoldedPublish = publish.Replace("\r\n ", string.Empty, StringComparison.Ordinal);
        var exceptionReply = service.GenerateReply(
            invites[0] with
            {
                Event = invites[0].Event with
                {
                    StartsAt = new DateTimeOffset(2026, 6, 8, 14, 0, 0, TimeSpan.Zero),
                    EndsAt = new DateTimeOffset(2026, 6, 8, 15, 0, 0, TimeSpan.Zero),
                    RecurrenceOriginalStartsAt = new DateTimeOffset(2026, 6, 8, 13, 0, 0, TimeSpan.Zero),
                    RecurrenceParentId = "event-1"
                }
            },
            "reader@example.com",
            CalendarInviteResponse.Tentative);

        Assert.Single(invites);
        Assert.Equal("REQUEST", invites[0].Method);
        Assert.Equal("Design Review", invites[0].Event.Summary);
        Assert.Equal("FREQ=WEEKLY;COUNT=2", invites[0].Event.RecurrenceRule);
        Assert.Equal(30, invites[0].Event.ReminderMinutesBefore);
        Assert.Equal([30, 5], invites[0].Event.ReminderOffsetsMinutesBefore);
        Assert.Equal("America/New_York", invites[0].Event.TimeZoneId);
        Assert.Equal("Free", invites[0].Event.AvailabilityStatus);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero), invites[0].Event.StartsAt);
        Assert.Contains("METHOD:REPLY", reply, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", reply, StringComparison.Ordinal);
        Assert.Contains("TZID:America/New_York", reply, StringComparison.Ordinal);
        Assert.Contains("X-LIC-LOCATION:America/New_York", reply, StringComparison.Ordinal);
        Assert.Contains("DTSTART;TZID=America/New_York:20260601T090000", reply, StringComparison.Ordinal);
        Assert.Contains("DTEND;TZID=America/New_York:20260601T100000", reply, StringComparison.Ordinal);
        Assert.Contains("RRULE:FREQ=WEEKLY;COUNT=2", reply, StringComparison.Ordinal);
        Assert.Contains("TRANSP:TRANSPARENT", reply, StringComparison.Ordinal);
        Assert.Contains("PARTSTAT=ACCEPTED", reply, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", exceptionReply, StringComparison.Ordinal);
        Assert.Contains("RECURRENCE-ID;TZID=America/New_York:20260608T090000", exceptionReply, StringComparison.Ordinal);
        Assert.Contains("DTSTART;TZID=America/New_York:20260608T100000", exceptionReply, StringComparison.Ordinal);
        Assert.Contains("PARTSTAT=TENTATIVE", exceptionReply, StringComparison.Ordinal);
        Assert.Contains("METHOD:PUBLISH", unfoldedPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("METHOD:REPLY", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VTIMEZONE", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("DTSTART;TZID=America/New_York:20260601T090000", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:reader@example.com", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("TRANSP:TRANSPARENT", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT30M", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("TRIGGER:-PT5M", unfoldedPublish, StringComparison.Ordinal);
    }

    [Fact]
    public void Ics_parser_normalizes_common_timezone_aliases()
    {
        var service = new IcsCalendarService();
        var invites = service.ParseInvites("""
            BEGIN:VCALENDAR
            VERSION:2.0
            METHOD:REQUEST
            BEGIN:VEVENT
            UID:event-alias
            SUMMARY:Alias timezone review
            DTSTART;TZID=US/Eastern:20260601T090000
            DTEND;TZID=US/Eastern:20260601T100000
            ORGANIZER:mailto:organizer@example.com
            ATTENDEE:mailto:reader@example.com
            END:VEVENT
            END:VCALENDAR
            """);

        var invite = Assert.Single(invites);
        var publish = service.GeneratePublish(invite.Event);
        var unfoldedPublish = publish.Replace("\r\n ", string.Empty, StringComparison.Ordinal);

        Assert.Equal("America/New_York", invite.Event.TimeZoneId);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 13, 0, 0, TimeSpan.Zero), invite.Event.StartsAt);
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero), invite.Event.EndsAt);
        Assert.Contains("BEGIN:VTIMEZONE", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("TZID:America/New_York", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("X-LIC-LOCATION:America/New_York", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("DTSTART;TZID=America/New_York:20260601T090000", unfoldedPublish, StringComparison.Ordinal);
        Assert.Contains("DTEND;TZID=America/New_York:20260601T100000", unfoldedPublish, StringComparison.Ordinal);
        Assert.DoesNotContain("US/Eastern", unfoldedPublish, StringComparison.Ordinal);
    }

    [Fact]
    public void Simple_mime_parser_extracts_headers_and_plain_body()
    {
        var parsed = SimpleMimeParser.Parse("""
            Message-ID: <message-1@example.com>
            From: Alice <alice@example.com>
            To: Reader <reader@example.com>
            Subject: =?UTF-8?B?SGVsbG8gVGFwYWw=?=
            Date: Fri, 22 May 2026 09:00:00 +0000

            Body line one.
            Body line two.
            """, "fallback");

        Assert.Equal("message-1@example.com", parsed.MessageId);
        Assert.Equal("Hello Tapal", parsed.Subject);
        Assert.Contains("Body line one", parsed.PlainTextBody, StringComparison.Ordinal);
        Assert.Empty(parsed.Attachments);
    }

    [Fact]
    public void Simple_mime_parser_extracts_multipart_attachments()
    {
        var parsed = SimpleMimeParser.Parse("""
            Message-ID: <message-attachment@example.com>
            From: Alice <alice@example.com>
            To: Reader <reader@example.com>
            Subject: Attachment sample
            Date: Fri, 22 May 2026 09:00:00 +0000
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="tapal-boundary"

            --tapal-boundary
            Content-Type: text/plain; charset=utf-8

            Please review the attachment.
            --tapal-boundary
            Content-Type: text/plain; name="agenda.txt"
            Content-Disposition: attachment; filename="agenda.txt"
            Content-Transfer-Encoding: base64

            QXR0YWNobWVudCBmcm9tIGltcG9ydC4=
            --tapal-boundary--
            """, "fallback");

        var attachment = Assert.Single(parsed.Attachments);
        Assert.Equal("agenda.txt", attachment.FileName);
        Assert.Equal("text/plain", attachment.ContentType);
        Assert.Equal("Attachment from import.", Encoding.UTF8.GetString(attachment.Content));
    }

    private static MailMessageSummary Summary(
        string id,
        string subject,
        string from,
        bool isRead) =>
        new(
            id,
            "acct",
            "inbox",
            from,
            ["reader@example.com"],
            [],
            subject,
            subject,
            DateTimeOffset.UtcNow,
            isRead,
            IsFlagged: false,
            HasAttachments: false,
            ThreadId: null);
}
