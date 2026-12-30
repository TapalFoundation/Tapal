using System.Globalization;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public enum CalendarInviteResponse
{
    Accept,
    Decline,
    Tentative
}

public sealed record ParsedCalendarInvite(
    CalendarEvent Event,
    string Method,
    string Status,
    string RawIcs)
{
    /// <summary>Bounded-parser observations of source meaning absent from CalendarEvent or its current consumers.</summary>
    public IReadOnlyList<CalendarImportProjectionGap> ProjectionGaps { get; init; } = [];
}

public sealed partial class IcsCalendarService
{
    public const int MaximumReplyUtf8Bytes = 25 * 1024 * 1024;
    public const int MaximumPublishUtf8Bytes = 8 * 1024 * 1024;
    private const int MaximumReplyFieldCharacters = 64 * 1024;
    private const int MaximumPublishSourceCharacters = 2 * 1024 * 1024;
    public const int MaximumPublishAttendees = 256;
    public const int MaximumPublishReminders = 64;
    private static readonly UTF8Encoding StrictGeneratedUtf8 = new(false, true);

    private static readonly string[] DateTimeFormats =
    [
        "yyyyMMdd'T'HHmmss'Z'",
        "yyyyMMdd'T'HHmmss",
        "yyyyMMdd"
    ];

    public IReadOnlyList<ParsedCalendarInvite> ParseInvites(string content)
    {
        if (string.IsNullOrWhiteSpace(content) ||
            !content.Contains("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        return ExtractCalendarBlocks(content)
            .SelectMany(ParseCalendarBlock)
            .ToArray();
    }

    public string GenerateReply(
        ParsedCalendarInvite invite,
        string attendeeEmail,
        CalendarInviteResponse response) =>
        GenerateReply(invite, attendeeEmail, response, MaximumReplyUtf8Bytes, CancellationToken.None);

    public string GenerateReply(
        ParsedCalendarInvite invite,
        string attendeeEmail,
        CalendarInviteResponse response,
        int maximumUtf8Bytes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentNullException.ThrowIfNull(invite.Event);
        if (maximumUtf8Bytes is <= 0 or > MaximumReplyUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(maximumUtf8Bytes));
        cancellationToken.ThrowIfCancellationRequested();
        var source = invite.Event;
        if (source.Id is null || source.Summary is null)
            throw new ArgumentException("Calendar reply needs a complete event identity and summary.", nameof(invite));
        ValidateReplyField(source.ExternalUid ?? source.Id, nameof(invite));
        ValidateReplyField(source.Summary, nameof(invite));
        ValidateReplyField(source.RecurrenceRule, nameof(invite));
        ValidateReplyField(source.TimeZoneId, nameof(invite));
        ValidateReplyField(source.AvailabilityStatus, nameof(invite));
        ValidateReplyField(source.OrganizerEmail, nameof(invite));
        ValidateReplyField(attendeeEmail, nameof(attendeeEmail));
        RequireSingleLineCalendarAddress(attendeeEmail, nameof(attendeeEmail));
        if (source.OrganizerEmail is { } organizerEmail)
            RequireSingleLineCalendarAddress(organizerEmail, nameof(invite));
        var temporal = source.Temporal?.ValidateAndSnapshot(cancellationToken);
        var partstat = response switch
        {
            CalendarInviteResponse.Accept => "ACCEPTED",
            CalendarInviteResponse.Decline => "DECLINED",
            CalendarInviteResponse.Tentative => "TENTATIVE",
            _ => throw new ArgumentOutOfRangeException(nameof(response), response, null)
        };
        var output = new BoundedIcsWriter(maximumUtf8Bytes, cancellationToken, ReplyLimit);
        output.Add("BEGIN:VCALENDAR");
        output.Add("VERSION:2.0");
        output.Add("PRODID:-//tapal//EN");
        output.Add("METHOD:REPLY");
        if (temporal is null)
        {
            foreach (var line in IcsTimeZoneComponent.BuildLines(source.TimeZoneId, source.StartsAt))
                output.Add(FoldReplyLine(line));
        }
        else
        {
            // Retained temporal definitions already carry their verified folding.
            foreach (var line in TemporalZoneLines(temporal, source.RecurrenceRule, cancellationToken)) output.Add(line);
        }
        output.Add("BEGIN:VEVENT");
        output.Add(FoldReplyLine($"UID:{EscapeText(source.ExternalUid ?? source.Id)}"));

        if (temporal is not null)
        {
            var dates = new List<string>(3);
            AppendTemporalDates(dates, temporal);
            foreach (var line in dates) output.Add(line);
        }
        else
        {
            if (source.RecurrenceOriginalStartsAt is not null)
                output.Add(FoldReplyLine(ToIcalDateProperty("RECURRENCE-ID", source.RecurrenceOriginalStartsAt.Value, source.TimeZoneId)));
            output.Add(FoldReplyLine(ToIcalDateProperty("DTSTART", source.StartsAt, source.TimeZoneId)));
            output.Add(FoldReplyLine(ToIcalDateProperty("DTEND", source.EndsAt, source.TimeZoneId)));
        }
        output.Add(FoldReplyLine($"SUMMARY:{EscapeText(source.Summary)}"));

        if (!string.IsNullOrWhiteSpace(source.RecurrenceRule))
        {
            output.Add(FoldReplyLine($"RRULE:{NormalizeRecurrenceRule(source.RecurrenceRule)}"));
        }
        if (temporal is not null)
        {
            var recurrenceDates = new List<string>();
            AppendTemporalRecurrenceDates(recurrenceDates, temporal);
            foreach (var line in recurrenceDates) output.Add(line);
        }

        foreach (var line in AvailabilityLines(source.AvailabilityStatus)) output.Add(line);

        if (!string.IsNullOrWhiteSpace(source.OrganizerEmail))
        {
            output.Add(FoldReplyLine($"ORGANIZER:mailto:{source.OrganizerEmail}"));
        }

        output.Add(FoldReplyLine($"ATTENDEE;PARTSTAT={partstat}:mailto:{attendeeEmail}"));
        output.Add("END:VEVENT");
        output.Add("END:VCALENDAR");
        return output.Complete();
    }

    private static void ValidateReplyField(string? value, string parameterName)
    {
        if (value is null) return;
        if (value.Length > MaximumReplyFieldCharacters) throw ReplyLimit();
        try { _ = StrictGeneratedUtf8.GetByteCount(value); }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("Calendar reply text contains an invalid Unicode scalar.", parameterName);
        }
    }

    private static string FoldReplyLine(string line)
    {
        try { _ = StrictGeneratedUtf8.GetByteCount(line); }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("Generated calendar text contains an invalid Unicode scalar.", nameof(line));
        }
        var folded = new StringBuilder();
        var columnBytes = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (columnBytes + rune.Utf8SequenceLength > 75)
            {
                folded.Append("\r\n ");
                columnBytes = 1;
            }
            folded.Append(rune.ToString());
            columnBytes += rune.Utf8SequenceLength;
        }
        return folded.ToString();
    }

    private sealed class BoundedIcsWriter(
        int maximumUtf8Bytes, CancellationToken cancellationToken, Func<IcsGenerationException> limit)
    {
        private readonly StringBuilder output = new();
        private int usedBytes;

        internal void Add(string line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int lineBytes;
            try { lineBytes = StrictGeneratedUtf8.GetByteCount(line); }
            catch (EncoderFallbackException)
            {
                throw new ArgumentException("Generated calendar text contains an invalid Unicode scalar.", nameof(line));
            }
            if (lineBytes > maximumUtf8Bytes - usedBytes - 2) throw limit();
            output.Append(line).Append("\r\n");
            usedBytes += lineBytes + 2;
        }

        internal string Complete()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return output.ToString();
        }
    }

    private static IcsGenerationException ReplyLimit() =>
        new(IcsGenerationFailureReason.OutputLimitExceeded, "Calendar reply exceeds the bounded output limit.");

    public string GeneratePublish(CalendarEvent calendarEvent) =>
        GeneratePublish(calendarEvent, MaximumPublishUtf8Bytes, CancellationToken.None);

    public string GeneratePublish(
        CalendarEvent calendarEvent, int maximumUtf8Bytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(calendarEvent);
        if (maximumUtf8Bytes is <= 0 or > MaximumPublishUtf8Bytes)
            throw new ArgumentOutOfRangeException(nameof(maximumUtf8Bytes));
        cancellationToken.ThrowIfCancellationRequested();
        if (calendarEvent.Id is null || calendarEvent.Summary is null)
            throw new ArgumentException("Calendar publish needs a complete event identity and summary.", nameof(calendarEvent));

        var sourceCharacters = 0;
        ValidatePublishField(calendarEvent.ExternalUid ?? calendarEvent.Id, ref sourceCharacters);
        ValidatePublishField(calendarEvent.Summary, ref sourceCharacters);
        ValidatePublishField(calendarEvent.Location, ref sourceCharacters);
        ValidatePublishField(calendarEvent.OrganizerEmail, ref sourceCharacters);
        ValidatePublishField(calendarEvent.RecurrenceRule, ref sourceCharacters);
        ValidatePublishField(calendarEvent.TimeZoneId, ref sourceCharacters);
        ValidatePublishField(calendarEvent.AvailabilityStatus, ref sourceCharacters);
        var attendees = SnapshotPublishAttendees(calendarEvent.AttendeeEmails, ref sourceCharacters, cancellationToken);
        var reminders = SnapshotPublishReminders(calendarEvent.ReminderOffsetsMinutesBefore, cancellationToken);
        var source = calendarEvent with { AttendeeEmails = attendees, ReminderOffsetsMinutesBefore = reminders };
        var temporal = source.Temporal?.ValidateAndSnapshot(cancellationToken);

        var output = new BoundedIcsWriter(maximumUtf8Bytes, cancellationToken, PublishLimit);
        output.Add("BEGIN:VCALENDAR");
        output.Add("VERSION:2.0");
        output.Add("PRODID:-//Tapal//Tapal Calendar//EN");
        output.Add("CALSCALE:GREGORIAN");
        output.Add("METHOD:PUBLISH");
        if (temporal is null)
        {
            foreach (var line in IcsTimeZoneComponent.BuildLines(source.TimeZoneId, source.StartsAt))
                output.Add(FoldReplyLine(line));
        }
        else
        {
            // Validated retained definitions carry their original folding.
            foreach (var line in TemporalZoneLines(temporal, source.RecurrenceRule, cancellationToken)) output.Add(line);
        }
        output.Add("BEGIN:VEVENT");
        output.Add(FoldReplyLine($"UID:{EscapeText(source.ExternalUid ?? source.Id)}"));
        output.Add($"DTSTAMP:{ToIcalDate(DateTimeOffset.UtcNow)}");

        if (temporal is not null)
        {
            var dates = new List<string>(3);
            AppendTemporalDates(dates, temporal);
            foreach (var line in dates) output.Add(line);
        }
        else
        {
            if (source.RecurrenceOriginalStartsAt is not null)
                output.Add(FoldReplyLine(ToIcalDateProperty("RECURRENCE-ID", source.RecurrenceOriginalStartsAt.Value, source.TimeZoneId)));
            output.Add(FoldReplyLine(ToIcalDateProperty("DTSTART", source.StartsAt, source.TimeZoneId)));
            output.Add(FoldReplyLine(ToIcalDateProperty("DTEND", source.EndsAt, source.TimeZoneId)));
        }
        output.Add(FoldReplyLine($"SUMMARY:{EscapeText(source.Summary)}"));

        if (!string.IsNullOrWhiteSpace(source.RecurrenceRule))
            output.Add(FoldReplyLine($"RRULE:{NormalizeRecurrenceRule(source.RecurrenceRule)}"));
        if (temporal is not null)
        {
            var recurrenceDates = new List<string>();
            AppendTemporalRecurrenceDates(recurrenceDates, temporal);
            foreach (var line in recurrenceDates) output.Add(line);
        }

        if (!string.IsNullOrWhiteSpace(source.Location))
            output.Add(FoldReplyLine($"LOCATION:{EscapeText(source.Location)}"));
        if (!string.IsNullOrWhiteSpace(source.OrganizerEmail))
            output.Add(FoldReplyLine($"ORGANIZER:mailto:{EscapeText(source.OrganizerEmail.Trim())}"));

        var emittedAttendees = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var address in attendees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(address)) continue;
            var attendee = address.Trim();
            if (emittedAttendees.Add(attendee))
                output.Add(FoldReplyLine($"ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:{EscapeText(attendee)}"));
        }

        foreach (var line in AvailabilityLines(source.AvailabilityStatus)) output.Add(line);
        var normalizedReminders = CalendarReminderOffsets(source);
        if (normalizedReminders.Count > MaximumPublishReminders) throw PublishLimit();
        foreach (var reminderMinutes in normalizedReminders)
        {
            output.Add("BEGIN:VALARM");
            output.Add("ACTION:DISPLAY");
            output.Add(FoldReplyLine($"DESCRIPTION:{EscapeText(source.Summary)}"));
            output.Add($"TRIGGER:{FormatReminderTrigger(reminderMinutes)}");
            output.Add("END:VALARM");
        }

        output.Add("END:VEVENT");
        output.Add("END:VCALENDAR");
        return output.Complete();
    }

    private static void ValidatePublishField(string? value, ref int sourceCharacters)
    {
        if (value is null) return;
        if (value.Length > MaximumReplyFieldCharacters ||
            value.Length > MaximumPublishSourceCharacters - sourceCharacters) throw PublishLimit();
        try { _ = StrictGeneratedUtf8.GetByteCount(value); }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("Calendar publish text contains an invalid Unicode scalar.", nameof(value));
        }
        sourceCharacters += value.Length;
    }

    private static IReadOnlyList<string> SnapshotPublishAttendees(
        IReadOnlyList<string> values, ref int sourceCharacters, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        var count = values.Count;
        if (count is < 0 or > MaximumPublishAttendees) throw PublishLimit();
        var captured = new string[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = values[index];
            ValidatePublishField(value, ref sourceCharacters);
            captured[index] = value;
        }
        return Array.AsReadOnly(captured);
    }

    private static IReadOnlyList<int>? SnapshotPublishReminders(
        IReadOnlyList<int>? values, CancellationToken cancellationToken)
    {
        if (values is null) return null;
        var count = values.Count;
        if (count is < 0 or > MaximumPublishReminders) throw PublishLimit();
        var captured = new int[count];
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            captured[index] = values[index];
        }
        return Array.AsReadOnly(captured);
    }

    private static IcsGenerationException PublishLimit() =>
        new(IcsGenerationFailureReason.OutputLimitExceeded, "Calendar publish exceeds the bounded output limit.");

    private IEnumerable<ParsedCalendarInvite> ParseCalendarBlock(string rawIcs)
    {
        var unfolded = Unfold(rawIcs);
        var lines = unfolded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var method = PropertyValue(lines.FirstOrDefault(line => line.StartsWith("METHOD:", StringComparison.OrdinalIgnoreCase)) ?? string.Empty)
            .ToUpperInvariant();
        var events = new List<ParsedCalendarInvite>();

        var inEvent = false;
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attendees = new List<string>();
        var reminderOffsets = new List<int>();
        foreach (var line in lines)
        {
            if (line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                values.Clear();
                attendees.Clear();
                reminderOffsets.Clear();
                continue;
            }

            if (line.Equals("END:VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = false;
                var uid = values.GetValueOrDefault("UID") ?? Guid.NewGuid().ToString("N");
                var startTimeZone = values.GetValueOrDefault("DTSTART_TZID");
                var endTimeZone = values.GetValueOrDefault("DTEND_TZID");
                var startsAt = ParseDate(values.GetValueOrDefault("DTSTART"), startTimeZone);
                var parsedEndsAt = ParseDate(values.GetValueOrDefault("DTEND"), endTimeZone ?? startTimeZone);
                var normalizedReminderOffsets = CalendarReminderPolicy.Normalize(reminderOffsets);
                events.Add(new ParsedCalendarInvite(
                    new CalendarEvent(
                        Id: uid,
                        ExternalUid: uid,
                        Summary: values.GetValueOrDefault("SUMMARY") ?? "(No title)",
                        StartsAt: startsAt,
                        EndsAt: parsedEndsAt == default ? startsAt : parsedEndsAt,
                        Location: values.GetValueOrDefault("LOCATION"),
                        OrganizerEmail: values.GetValueOrDefault("ORGANIZER"),
                        AttendeeEmails: attendees.ToArray(),
                        RecurrenceRule: values.GetValueOrDefault("RRULE"),
                        ReminderMinutesBefore: normalizedReminderOffsets.Count == 0 ? null : normalizedReminderOffsets[0],
                        TimeZoneId: startTimeZone ?? endTimeZone,
                        AvailabilityStatus: AvailabilityFromIcs(
                            values.GetValueOrDefault("TRANSP"),
                            values.GetValueOrDefault("STATUS"),
                            values.GetValueOrDefault("X-MICROSOFT-CDO-BUSYSTATUS")),
                        ReminderOffsetsMinutesBefore: normalizedReminderOffsets),
                    method,
                    values.GetValueOrDefault("STATUS") ?? string.Empty,
                    rawIcs));
                continue;
            }

            if (!inEvent)
            {
                continue;
            }

            var parsed = ParseProperty(line);
            if (parsed.Key.Equals("ATTENDEE", StringComparison.OrdinalIgnoreCase))
            {
                attendees.Add(ExtractEmail(parsed.Value));
            }
            else if (parsed.Key.Equals("ORGANIZER", StringComparison.OrdinalIgnoreCase))
            {
                values["ORGANIZER"] = ExtractEmail(parsed.Value);
            }
            else if (parsed.Key.Equals("RRULE", StringComparison.OrdinalIgnoreCase))
            {
                values["RRULE"] = NormalizeRecurrenceRule(parsed.Value);
            }
            else if (parsed.Key.Equals("X-MICROSOFT-CDO-BUSYSTATUS", StringComparison.OrdinalIgnoreCase))
            {
                values["X-MICROSOFT-CDO-BUSYSTATUS"] = NormalizeAvailabilityStatus(parsed.Value);
            }
            else if (parsed.Key.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase))
            {
                var reminderMinutes = ParseReminderMinutesBefore(parsed.Value);
                if (reminderMinutes is not null)
                {
                    reminderOffsets.Add(reminderMinutes.Value);
                }
            }
            else if (parsed.Key is "DTSTART" or "DTEND")
            {
                if (!values.ContainsKey(parsed.Key))
                {
                    values[parsed.Key] = UnescapeText(parsed.Value);
                }

                if (parsed.Parameters.TryGetValue("TZID", out var timeZoneId) &&
                    !string.IsNullOrWhiteSpace(timeZoneId))
                {
                    values[$"{parsed.Key}_TZID"] = NormalizeTimeZoneId(timeZoneId);
                }
            }
            else if (!values.ContainsKey(parsed.Key))
            {
                values[parsed.Key] = UnescapeText(parsed.Value);
            }
        }

        return events;
    }

    private static IEnumerable<string> ExtractCalendarBlocks(string content)
    {
        var index = 0;
        while (index < content.Length)
        {
            var start = content.IndexOf("BEGIN:VCALENDAR", index, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                yield break;
            }

            var end = content.IndexOf("END:VCALENDAR", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                yield break;
            }

            end += "END:VCALENDAR".Length;
            yield return content[start..end];
            index = end;
        }
    }

    private static string Unfold(string raw) =>
        raw.Replace("\r\n ", string.Empty, StringComparison.Ordinal)
            .Replace("\r\n\t", string.Empty, StringComparison.Ordinal)
            .Replace("\n ", string.Empty, StringComparison.Ordinal)
            .Replace("\n\t", string.Empty, StringComparison.Ordinal);

    private static (string Key, string Value, IReadOnlyDictionary<string, string> Parameters) ParseProperty(string line)
    {
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return (line.ToUpperInvariant(), string.Empty, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        var keyPart = line[..colon];
        var segments = keyPart.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var key = segments.Length == 0 ? keyPart.ToUpperInvariant() : segments[0].ToUpperInvariant();
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in segments.Skip(1))
        {
            var equals = segment.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var parameterKey = segment[..equals].ToUpperInvariant();
            var parameterValue = segment[(equals + 1)..].Trim().Trim('"');
            parameters[parameterKey] = parameterValue;
        }

        return (key, line[(colon + 1)..], parameters);
    }

    private static string PropertyValue(string line)
    {
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        return colon < 0 ? string.Empty : line[(colon + 1)..];
    }

    private static DateTimeOffset ParseDate(string? value, string? timeZoneId = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        var normalized = value.Trim();
        if (!normalized.EndsWith('Z') &&
            !string.IsNullOrWhiteSpace(timeZoneId) &&
            DateTime.TryParseExact(
                normalized,
                DateTimeFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var localTime))
        {
            return ToZonedInstant(localTime, timeZoneId);
        }

        if (DateTimeOffset.TryParseExact(
            normalized,
            DateTimeFormats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed))
        {
            return parsed;
        }

        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed)
            ? parsed
            : default;
    }

    private static string ToIcalDate(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    private static string ToIcalDateProperty(string propertyName, DateTimeOffset value, string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId) &&
            CalendarTimeZoneIds.TryFindForIcsGeneration(timeZoneId, out var timeZone, out var normalizedTimeZoneId))
        {
            var localTime = TimeZoneInfo.ConvertTime(value, timeZone).DateTime;
            return $"{propertyName};TZID={normalizedTimeZoneId}:{localTime:yyyyMMdd'T'HHmmss}";
        }

        return $"{propertyName}:{ToIcalDate(value)}";
    }

    private static IEnumerable<string> AvailabilityLines(string? availabilityStatus)
    {
        var normalized = NormalizeAvailabilityStatus(availabilityStatus);
        yield return normalized == "Free"
            ? "TRANSP:TRANSPARENT"
            : "TRANSP:OPAQUE";

        if (normalized == "Tentative")
        {
            yield return "STATUS:TENTATIVE";
        }
        else if (normalized == "OutOfOffice")
        {
            yield return "X-MICROSOFT-CDO-BUSYSTATUS:OOF";
        }
    }

    private static DateTimeOffset ToZonedInstant(DateTime localTime, string timeZoneId)
    {
        if (!CalendarTimeZoneIds.TryFind(timeZoneId, out var timeZone))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(localTime, DateTimeKind.Local)).ToUniversalTime();
        }

        var unspecified = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
        var offset = timeZone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToUniversalTime();
    }

    private static string ExtractEmail(string value) =>
        value.Replace("mailto:", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

    private static void RequireSingleLineCalendarAddress(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Any(char.IsControl))
            throw new ArgumentException("Calendar addresses must not contain control characters.", parameterName);
    }

    private static string EscapeText(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace(";", "\\;", StringComparison.Ordinal)
            .Replace(",", "\\,", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);

    private static string UnescapeText(string value) =>
        value.Replace("\\n", "\n", StringComparison.Ordinal)
            .Replace("\\,", ",", StringComparison.Ordinal)
            .Replace("\\;", ";", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);

    private static string NormalizeRecurrenceRule(string value) =>
        value.Trim()
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);

    private static string NormalizeTimeZoneId(string value) =>
        CalendarTimeZoneIds.Normalize(value);

    private static string AvailabilityFromIcs(string? transparency, string? status, string? microsoftBusyStatus)
    {
        var busyStatus = NormalizeAvailabilityStatus(microsoftBusyStatus);
        if (busyStatus == "OutOfOffice")
        {
            return "OutOfOffice";
        }

        if (string.Equals(status?.Trim(), "TENTATIVE", StringComparison.OrdinalIgnoreCase))
        {
            return "Tentative";
        }

        return string.Equals(transparency?.Trim(), "TRANSPARENT", StringComparison.OrdinalIgnoreCase)
            ? "Free"
            : "Busy";
    }

    private static string NormalizeAvailabilityStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Busy";
        }

        return value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "FREE" or "TRANSPARENT" => "Free",
            "TENTATIVE" => "Tentative",
            "OUTOFOFFICE" or "OOF" => "OutOfOffice",
            _ => "Busy"
        };
    }

    private static int? ParseReminderMinutesBefore(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToUpperInvariant();
        if (normalized is "PT0M" or "-PT0M")
        {
            return 0;
        }

        if (normalized.StartsWith("-PT", StringComparison.Ordinal) &&
            normalized.EndsWith('M') &&
            int.TryParse(normalized[3..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var minutes))
        {
            return minutes;
        }

        if (normalized.StartsWith("-PT", StringComparison.Ordinal) &&
            normalized.EndsWith('H') &&
            int.TryParse(normalized[3..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours))
        {
            return hours <= int.MaxValue / 60 ? hours * 60 : null;
        }

        if (normalized.StartsWith("-P", StringComparison.Ordinal) &&
            normalized.EndsWith('D') &&
            int.TryParse(normalized[2..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            return days <= int.MaxValue / 1440 ? days * 1440 : null;
        }

        return null;
    }

    private static IReadOnlyList<int> CalendarReminderOffsets(CalendarEvent calendarEvent)
    {
        var offsets = new List<int>();
        if (calendarEvent.ReminderOffsetsMinutesBefore is not null)
        {
            offsets.AddRange(calendarEvent.ReminderOffsetsMinutesBefore);
        }

        if (calendarEvent.ReminderMinutesBefore is { } minutes)
        {
            offsets.Add(minutes);
        }

        return CalendarReminderPolicy.Normalize(offsets);
    }

    private static string FormatReminderTrigger(int minutesBefore) =>
        minutesBefore <= 0
            ? "PT0M"
            : $"-PT{minutesBefore.ToString(CultureInfo.InvariantCulture)}M";

}
