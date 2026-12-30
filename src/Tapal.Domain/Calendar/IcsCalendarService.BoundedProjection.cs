using System.Globalization;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public sealed partial class IcsCalendarService
{
    private sealed partial class BoundedIcsParser
    {
        private void ProjectCalendar(Component calendar, string source, List<ParsedCalendarInvite> destination)
        {
            var metadata = Scalars(calendar, "VERSION", "PRODID", "CALSCALE", "METHOD");
            foreach (var property in metadata.Values) RequireParameters(property);
            if (Required(metadata, "VERSION").Value != "2.0") Unsupported("Only iCalendar version 2.0 is supported.");
            if (metadata.TryGetValue("CALSCALE", out var scale) && !scale.Value.Equals("GREGORIAN", StringComparison.OrdinalIgnoreCase))
                Unsupported("Only the Gregorian calendar is represented.");
            var method = metadata.GetValueOrDefault("METHOD")?.Value.ToUpperInvariant() ?? "";
            if (method.Length > 0 && !Token(method)) Invalid("Invalid calendar METHOD.");
            var definitions = TemporalDefinitions(calendar);
            var rawLength = calendar.End - calendar.Start;
            Retain(rawLength);
            Charge(rawLength);
            var raw = source.Substring(calendar.Start, rawLength);
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var component in calendar.Children.Where(child => child.Name == "VEVENT"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var gaps = new HashSet<CalendarImportProjectionGap>();
                var values = new Dictionary<string, Property>(StringComparer.Ordinal);
                var attendees = new List<string>();
                var recurrenceDates = new List<Property>();
                var exclusionDates = new List<Property>();
                foreach (var property in component.Properties)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (property.Name is "RDATE" or "EXDATE")
                    {
                        (property.Name == "RDATE" ? recurrenceDates : exclusionDates).Add(property);
                        continue;
                    }
                    if (property.Name == "ATTENDEE")
                    {
                        if (attendees.Count >= limits.MaximumAttendeesPerEvent) Limit("Calendar attendee limit exceeded.");
                        attendees.Add(Address(property, true));
                        ParticipantGaps(property, gaps);
                        continue;
                    }
                    if (property.Name != "ORGANIZER" && property.Parameters.ContainsKey("LANGUAGE"))
                        gaps.Add(CalendarImportProjectionGap.TextLanguageMetadata);
                    if (property.Name is not ("UID" or "DTSTART" or "DTEND" or "DURATION" or "SUMMARY" or "LOCATION" or
                        "ORGANIZER" or "RRULE" or "RECURRENCE-ID" or "TRANSP" or "STATUS" or "X-MICROSOFT-CDO-BUSYSTATUS" or
                        "DTSTAMP" or "CREATED" or "LAST-MODIFIED" or "SEQUENCE"))
                        Unsupported("An event property needs additional local representation.");
                    if (!values.TryAdd(property.Name, property)) Unsupported("Repeated event scalar properties require review.");
                }
                var uid = Text(Required(values, "UID"));
                if (string.IsNullOrWhiteSpace(uid)) Invalid("A stable nonempty UID is required.");
                var start = TemporalValue(Required(values, "DTSTART"));
                CalendarTemporalValue? recurrence = null;
                if (values.TryGetValue("RECURRENCE-ID", out var recurrenceProperty))
                {
                    if (recurrenceProperty.Parameters.ContainsKey("RANGE")) Unsupported("Recurrence ranges need additional model support.");
                    recurrence = TemporalValue(recurrenceProperty);
                }
                CalendarTemporalValue? end = null;
                CalendarTemporalDuration? durationValue = null;
                var endForm = CalendarTemporalEndForm.DerivedDefault;
                if (values.TryGetValue("DTEND", out var endProperty))
                {
                    if (values.ContainsKey("DURATION")) Invalid("DTEND and DURATION cannot both occur.");
                    end = TemporalValue(endProperty);
                    if ((start.Kind == CalendarTemporalKind.Utc) != (end.Kind == CalendarTemporalKind.Utc))
                        Invalid("ICS DTSTART and DTEND must agree on local-versus-UTC form.");
                    endForm = CalendarTemporalEndForm.ExplicitEnd;
                }
                else if (values.TryGetValue("DURATION", out var duration))
                {
                    RequireParameters(duration);
                    var parsedDuration = ReadDuration(duration.Value, allowNegative: false);
                    if (parsedDuration.Days == 0 && parsedDuration.Seconds == 0)
                        Invalid("An explicit event DURATION must be positive.");
                    if (start.Kind == CalendarTemporalKind.Date && duration.Value.Contains('T'))
                        Invalid("A DATE event DURATION must use only day or week syntax.");
                    durationValue = new(parsedDuration.Days, parsedDuration.Seconds);
                    endForm = CalendarTemporalEndForm.ExplicitDuration;
                }
                var temporal = SnapshotTemporal(new(CalendarTemporalLimits.CurrentVersion, start, end, recurrence,
                    endForm, durationValue, definitions, TemporalSet(recurrenceDates), TemporalSet(exclusionDates)));
                // Explicit UTC context supplies only a compatibility cache for
                // floating/date values. Their civil metadata remains authority.
                var zoneWorkBefore = sourceZoneSession.WorkUnitsConsumed;
                var resolved = CalendarTemporalResolver.Resolve(temporal, TimeZoneInfo.Utc, sourceZoneSession, cancellationToken);
                Charge(sourceZoneSession.WorkUnitsConsumed - zoneWorkBefore);
                if (!resolved.IsResolved && resolved.Observations.Any(observation =>
                        observation.Code == CalendarTemporalObservationCode.CustomZoneResourceLimit))
                    Limit("Calendar custom time-zone execution budget exceeded.");
                if (!resolved.IsResolved) Unsupported("This calendar temporal definition cannot yet be resolved without guessing.");
                var summary = values.TryGetValue("SUMMARY", out var summaryProperty) ? Text(summaryProperty) : "";
                var location = values.TryGetValue("LOCATION", out var locationProperty) ? Text(locationProperty) : null;
                var organizer = values.TryGetValue("ORGANIZER", out var organizerProperty) ? Address(organizerProperty, false) : null;
                if (organizerProperty is not null) ParticipantGaps(organizerProperty, gaps);
                var status = Scalar(values, "STATUS")?.ToUpperInvariant() ?? "";
                if (status is not ("" or "TENTATIVE" or "CONFIRMED" or "CANCELLED")) Unsupported("Unsupported event status.");
                if (status.Length > 0) gaps.Add(CalendarImportProjectionGap.EventStatus);
                if (status == "CANCELLED" && recurrence is null) Unsupported("Whole-series cancellation needs persistent calendar status support.");
                var transparency = Scalar(values, "TRANSP")?.ToUpperInvariant();
                if (transparency is not (null or "OPAQUE" or "TRANSPARENT")) Invalid("Invalid event transparency.");
                var busy = Scalar(values, "X-MICROSOFT-CDO-BUSYSTATUS")?.ToUpperInvariant();
                if (busy is not (null or "FREE" or "BUSY" or "TENTATIVE" or "OOF")) Unsupported("Unsupported busy-status extension.");
                var availability = ProjectAvailability(transparency, status, busy);
                foreach (var timestamp in new[] { "DTSTAMP", "CREATED", "LAST-MODIFIED" })
                    if (values.TryGetValue(timestamp, out var stamp))
                    {
                        var parsedStamp = TemporalValue(stamp);
                        if (parsedStamp.Kind != CalendarTemporalKind.Utc) Invalid("Calendar revision timestamps must be UTC.");
                        gaps.Add(CalendarImportProjectionGap.RevisionTimestamps);
                    }
                if (values.TryGetValue("SEQUENCE", out var sequence))
                {
                    RequireParameters(sequence);
                    if (!int.TryParse(sequence.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0) Invalid("Invalid event sequence.");
                    if (number != 0) Unsupported("Nonzero event revisions need persistent sequence representation.");
                }
                var rule = values.TryGetValue("RRULE", out var ruleProperty) ? RecurrenceRule(ruleProperty, start, resolved.StartsAt) : null;
                if (rule is not null || recurrence is not null || temporal.RecurrenceDates.Count != 0 || temporal.ExclusionDates.Count != 0) gaps.Add(CalendarImportProjectionGap.RecurrenceExpansion);
                if (recurrence is not null && rule is not null) Unsupported("An exception carrying its own recurrence rule needs explicit expansion support.");
                var reminders = new List<int>();
                foreach (var alarm in component.Children)
                {
                    var fields = Scalars(alarm, "ACTION", "DESCRIPTION", "TRIGGER");
                    var action = Required(fields, "ACTION"); RequireParameters(action);
                    if (!action.Value.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)) Unsupported("Only display reminders are represented.");
                    var description = Text(Required(fields, "DESCRIPTION"));
                    if (fields["DESCRIPTION"].Parameters.ContainsKey("LANGUAGE")) gaps.Add(CalendarImportProjectionGap.TextLanguageMetadata);
                    if (!string.Equals(description, summary, StringComparison.Ordinal)) Unsupported("Distinct alarm descriptions need additional model support.");
                    var trigger = Required(fields, "TRIGGER");
                    RequireParameters(trigger, "RELATED", "VALUE");
                    if (trigger.Parameters.TryGetValue("RELATED", out var related) && !related.Equals("START", StringComparison.OrdinalIgnoreCase))
                        Unsupported("End-relative alarms need additional model support.");
                    if (trigger.Parameters.TryGetValue("VALUE", out var triggerType) && !triggerType.Equals("DURATION", StringComparison.OrdinalIgnoreCase))
                        Unsupported("Absolute alarms need additional model support.");
                    var offset = ReadDuration(trigger.Value, allowNegative: true);
                    if (offset.Seconds % 60 != 0 || offset.Days > 7) Unsupported("This reminder offset is outside the current minute model.");
                    var minutes = checked(offset.Days * 1440L + offset.Seconds / 60);
                    if ((!offset.Negative && minutes != 0) || minutes > 10080) Unsupported("This reminder offset is outside the current before-start model.");
                    // Day/week alarms are nominal durations in zoned calendars;
                    // converting to fixed reminder minutes could cross DST.
                    if (offset.Days > 0 && start.Kind != CalendarTemporalKind.Utc)
                        Unsupported("Zoned nominal-day alarms need explicit temporal reminder support.");
                    if (!reminders.Contains((int)minutes)) reminders.Add((int)minutes);
                }
                var id = CreateIdentity(uid, temporal);
                if (!identities.Add(id)) Unsupported("Repeated UID/recurrence-instance identities require source revision resolution.");
                var item = new CalendarEvent(id, uid, summary, resolved.StartsAt, resolved.EndsAt, location, organizer,
                    Array.AsReadOnly(attendees.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()), rule,
                    reminders.Count == 0 ? null : reminders[0], start.TimeZoneId,
                    availability,
                    recurrence is null ? null : CreateIdentity(uid, temporal with { RecurrenceId = null }), resolved.RecurrenceOriginalStartsAt,
                    recurrence is null ? null : status == "CANCELLED" ? "Cancelled" : "Edited",
                    Array.AsReadOnly(reminders.ToArray())) { Temporal = temporal };
                destination.Add(new(item, method, status, raw)
                {
                    ProjectionGaps = Array.AsReadOnly(gaps.Order().ToArray())
                });
            }
        }

        private static void ParticipantGaps(Property property, HashSet<CalendarImportProjectionGap> gaps)
        {
            if (property.Parameters.ContainsKey("CN") || property.Parameters.ContainsKey("LANGUAGE"))
                gaps.Add(CalendarImportProjectionGap.ParticipantDisplayMetadata);
            if (property.Parameters.Keys.Any(key => key is "ROLE" or "PARTSTAT" or "RSVP" or "CUTYPE"))
                gaps.Add(CalendarImportProjectionGap.ParticipantSchedulingParameters);
        }

        private string CreateIdentity(string uid, CalendarTemporalMetadata temporal)
        {
            if (uid.Length > 65536) Limit("Calendar UID exceeds the persistent identity limit.");
            cancellationToken.ThrowIfCancellationRequested(); Charge(uid.Length);
            try
            {
                var id = LocalCalendarImportIdentity.CreateId(uid, temporal, cancellationToken);
                Retain(id.Length);
                return id;
            }
            catch (ArgumentException)
            { throw new IcsParseException(IcsParseFailureReason.InvalidStructure, "Calendar UID contains unsupported identity characters."); }
        }

        private static string ProjectAvailability(string? transparency, string status, string? busy)
        {
            if ((transparency == "TRANSPARENT" && (status == "TENTATIVE" || busy is "BUSY" or "TENTATIVE" or "OOF")) ||
                (transparency == "OPAQUE" && busy == "FREE") ||
                (status == "TENTATIVE" && busy is "FREE" or "BUSY" or "OOF"))
                Unsupported("These combined availability meanings need separate persistent status fields.");
            return busy == "OOF" ? "OutOfOffice" : status == "TENTATIVE" || busy == "TENTATIVE" ? "Tentative" :
                transparency == "TRANSPARENT" || busy == "FREE" ? "Free" : "Busy";
        }

        private static IEnumerable<string> ZoneLines(Component component)
        {
            foreach (var item in component.Content)
            {
                if (item is string line) yield return line;
                else if (item is Component child)
                    foreach (var nested in ZoneLines(child)) yield return nested;
            }
        }

        private string? Scalar(Dictionary<string, Property> values, string name)
        {
            if (!values.TryGetValue(name, out var value)) return null;
            RequireParameters(value);
            return value.Value;
        }

        private string Address(Property property, bool attendee)
        {
            if (attendee) RequireParameters(property, "CN", "ROLE", "PARTSTAT", "RSVP", "CUTYPE", "LANGUAGE");
            else RequireParameters(property, "CN", "LANGUAGE");
            if (!property.Value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) Unsupported("Only mailto calendar participants are represented.");
            var text = property.Value[7..];
            if (text.Length == 0 || text.Any(char.IsWhiteSpace) || text.IndexOfAny(['?', '#', '%']) >= 0)
                Unsupported("Structured calendar addresses require review.");
            // Tapal's generator applies TEXT escaping to participant addresses.
            // Decode those escapes only; do not broadly strip embedded mailto.
            var result = Text(new(property.Name, text, new Dictionary<string, string>()));
            if (result.Length == 0 || result.Any(char.IsWhiteSpace) || result.IndexOfAny(['?', '#', '%']) >= 0)
                Unsupported("Decoded calendar address requires additional mailbox-URI support.");
            Retain(result.Length);
            return result;
        }

        private sealed record DurationValue(bool Negative, int Days, long Seconds);
        private DurationValue ReadDuration(string value, bool allowNegative)
        {
            var index = 0;
            var negative = value.StartsWith('-');
            if (negative || value.StartsWith('+')) index++;
            if (negative && !allowNegative) Invalid("An event duration cannot be negative.");
            if (index >= value.Length || value[index++] != 'P') Invalid("Invalid calendar duration.");
            var time = false; var seen = false; var rank = 0; var days = 0; long seconds = 0;
            while (index < value.Length)
            {
                Tick();
                if (value[index] == 'T')
                {
                    if (time || rank == 1 || index == value.Length - 1) Invalid("Invalid duration time section.");
                    time = true; index++; continue;
                }
                var start = index;
                while (index < value.Length && char.IsAsciiDigit(value[index])) { Tick(); index++; }
                long amount = 0;
                if (start == index || index == value.Length || !long.TryParse(value.AsSpan(start, index - start), NumberStyles.None, CultureInfo.InvariantCulture, out amount))
                    Invalid("Invalid duration quantity.");
                var unit = value[index++];
                var nextRank = unit switch { 'W' when !time => 1, 'D' when !time => 2, 'H' when time => 3, 'M' when time => 4, 'S' when time => 5, _ => 0 };
                if (nextRank == 0 || nextRank <= rank || (rank == 1) || (unit == 'W' && index != value.Length)) Invalid("Invalid duration unit ordering.");
                rank = nextRank; seen = true;
                if (unit == 'W') { if (amount > int.MaxValue / 7) Invalid("Duration is outside supported range."); days = (int)amount * 7; }
                else if (unit == 'D') { if (amount > int.MaxValue) Invalid("Duration is outside supported range."); days = (int)amount; }
                else
                {
                    var multiplier = unit == 'H' ? 3600 : unit == 'M' ? 60 : 1;
                    if (amount > (CalendarTemporalLimits.MaximumElapsedSeconds - seconds) / multiplier)
                        Invalid("Duration is outside supported range.");
                    seconds += amount * multiplier;
                }
            }
            if (!seen) Invalid("Empty calendar duration.");
            return new(negative, days, seconds);
        }

    }
}
