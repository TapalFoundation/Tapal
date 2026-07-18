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
    string RawIcs);

public sealed class IcsCalendarService
{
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
        CalendarInviteResponse response)
    {
        var partstat = response switch
        {
            CalendarInviteResponse.Accept => "ACCEPTED",
            CalendarInviteResponse.Decline => "DECLINED",
            CalendarInviteResponse.Tentative => "TENTATIVE",
            _ => throw new ArgumentOutOfRangeException(nameof(response), response, null)
        };
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//tapal//EN",
            "METHOD:REPLY"
        };
        lines.AddRange(IcsTimeZoneComponent.BuildLines(invite.Event.TimeZoneId, invite.Event.StartsAt));
        lines.Add("BEGIN:VEVENT");
        lines.Add(Fold($"UID:{EscapeText(invite.Event.ExternalUid ?? invite.Event.Id)}"));

        if (invite.Event.RecurrenceOriginalStartsAt is not null)
        {
            lines.Add(ToIcalDateProperty("RECURRENCE-ID", invite.Event.RecurrenceOriginalStartsAt.Value, invite.Event.TimeZoneId));
        }

        lines.Add(ToIcalDateProperty("DTSTART", invite.Event.StartsAt, invite.Event.TimeZoneId));
        lines.Add(ToIcalDateProperty("DTEND", invite.Event.EndsAt, invite.Event.TimeZoneId));
        lines.Add(Fold($"SUMMARY:{EscapeText(invite.Event.Summary)}"));

        if (!string.IsNullOrWhiteSpace(invite.Event.RecurrenceRule))
        {
            lines.Add(Fold($"RRULE:{NormalizeRecurrenceRule(invite.Event.RecurrenceRule)}"));
        }

        lines.AddRange(AvailabilityLines(invite.Event.AvailabilityStatus));

        if (!string.IsNullOrWhiteSpace(invite.Event.OrganizerEmail))
        {
            lines.Add(Fold($"ORGANIZER:mailto:{invite.Event.OrganizerEmail}"));
        }

        lines.Add(Fold($"ATTENDEE;PARTSTAT={partstat}:mailto:{attendeeEmail}"));
        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

    public string GeneratePublish(CalendarEvent calendarEvent)
    {
        var lines = new List<string>
        {
            "BEGIN:VCALENDAR",
            "VERSION:2.0",
            "PRODID:-//Tapal//Tapal Calendar//EN",
            "CALSCALE:GREGORIAN",
            "METHOD:PUBLISH"
        };
        lines.AddRange(IcsTimeZoneComponent.BuildLines(calendarEvent.TimeZoneId, calendarEvent.StartsAt));
        lines.Add("BEGIN:VEVENT");
        lines.Add(Fold($"UID:{EscapeText(calendarEvent.ExternalUid ?? calendarEvent.Id)}"));
        lines.Add($"DTSTAMP:{ToIcalDate(DateTimeOffset.UtcNow)}");

        if (calendarEvent.RecurrenceOriginalStartsAt is not null)
        {
            lines.Add(ToIcalDateProperty("RECURRENCE-ID", calendarEvent.RecurrenceOriginalStartsAt.Value, calendarEvent.TimeZoneId));
        }

        lines.Add(ToIcalDateProperty("DTSTART", calendarEvent.StartsAt, calendarEvent.TimeZoneId));
        lines.Add(ToIcalDateProperty("DTEND", calendarEvent.EndsAt, calendarEvent.TimeZoneId));
        lines.Add(Fold($"SUMMARY:{EscapeText(calendarEvent.Summary)}"));

        if (!string.IsNullOrWhiteSpace(calendarEvent.RecurrenceRule))
        {
            lines.Add(Fold($"RRULE:{NormalizeRecurrenceRule(calendarEvent.RecurrenceRule)}"));
        }

        if (!string.IsNullOrWhiteSpace(calendarEvent.Location))
        {
            lines.Add(Fold($"LOCATION:{EscapeText(calendarEvent.Location)}"));
        }

        if (!string.IsNullOrWhiteSpace(calendarEvent.OrganizerEmail))
        {
            lines.Add(Fold($"ORGANIZER:mailto:{EscapeText(calendarEvent.OrganizerEmail.Trim())}"));
        }

        foreach (var attendee in calendarEvent.AttendeeEmails
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            lines.Add(Fold($"ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:{EscapeText(attendee)}"));
        }

        lines.AddRange(AvailabilityLines(calendarEvent.AvailabilityStatus));
        foreach (var reminderMinutes in CalendarReminderOffsets(calendarEvent))
        {
            lines.Add("BEGIN:VALARM");
            lines.Add("ACTION:DISPLAY");
            lines.Add(Fold($"DESCRIPTION:{EscapeText(calendarEvent.Summary)}"));
            lines.Add($"TRIGGER:{FormatReminderTrigger(reminderMinutes)}");
            lines.Add("END:VALARM");
        }

        lines.Add("END:VEVENT");
        lines.Add("END:VCALENDAR");
        return string.Join("\r\n", lines) + "\r\n";
    }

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
                var normalizedReminderOffsets = NormalizeReminderOffsets(reminderOffsets);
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
            CalendarTimeZoneIds.TryFind(timeZoneId, out var timeZone, out var normalizedTimeZoneId))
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

    private static string EscapeText(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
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

        return NormalizeReminderOffsets(offsets);
    }

    private static string FormatReminderTrigger(int minutesBefore) =>
        minutesBefore <= 0
            ? "PT0M"
            : $"-PT{minutesBefore.ToString(CultureInfo.InvariantCulture)}M";

    private static IReadOnlyList<int> NormalizeReminderOffsets(IEnumerable<int> offsets) =>
        offsets
            .Where(minutes => minutes is >= 0 and <= 10080)
            .Distinct()
            .ToArray();

    private static string Fold(string line)
    {
        if (line.Length <= 75)
        {
            return line;
        }

        var builder = new StringBuilder();
        builder.Append(line[..75]);
        for (var index = 75; index < line.Length; index += 74)
        {
            builder.Append("\r\n ");
            builder.Append(line.Substring(index, Math.Min(74, line.Length - index)));
        }

        return builder.ToString();
    }
}
