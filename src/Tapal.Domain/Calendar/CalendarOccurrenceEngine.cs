using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>Complete bounded occurrence projection; callers must supply a complete authorized source snapshot.</summary>
public static partial class CalendarOccurrenceEngine
{
    public static CalendarOccurrenceResult Expand(CalendarOccurrenceSourceSnapshot sources,
        CalendarOccurrenceQuery query, CalendarOccurrenceLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.ContextTimeZone);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return new Operation(query, query.ContextTimeZone, limits, cancellationToken).Run(sources);
    }

    private sealed partial class Operation(CalendarOccurrenceQuery? query, TimeZoneInfo contextTimeZone, CalendarOccurrenceLimits limits, CancellationToken token)
    {
        private readonly CalendarSourceZoneSession zones = new(limits.SourceZoneLimits, limits.SourceZoneMemoryAdmission);
        private readonly List<CalendarOccurrenceObservation> observations = [];
        private readonly List<CalendarOccurrence> output = [];
        private readonly List<CalendarOccurrenceCancellation> cancellations = [];
        private long work;
        private int candidates, retainedCharacters, observationCount;
        private string? activeId;
        private sealed record Row(CalendarEvent Event, CalendarTemporalMetadata Temporal, bool Legacy);
        private sealed record Slot(CalendarTemporalValue Value, DateTimeOffset Instant, bool FromInstant = false);

        internal CalendarOccurrenceResult Run(CalendarOccurrenceSourceSnapshot sources)
        {
            try
            {
                if (query is null) throw new InvalidOperationException("Occurrence projection requires a query.");
                if (query.RangeStart >= query.RangeEnd) Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.InvalidRange);
                if (query.RangeEnd.UtcTicks > DateTime.MaxValue.Ticks - TimeSpan.TicksPerDay)
                    Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.RangeOutsideSupportedDomain);
                Text(query.Text);
                if (sources.Scope is null || sources.Events is null) Invalid();
                CalendarOccurrenceSourceScope scope;
                try { scope = sources.Scope.ValidateAndSnapshot(token); }
                catch (ArgumentException) { Invalid(); throw; }
                if (sources.Events.Count < 0 || sources.Events.Count > limits.MaximumSourceRows) Limit();
                var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
                var count = sources.Events.Count;
                for (var i = 0; i < count; i++)
                {
                    Tick();
                    var source = sources.Events[i];
                    if (source is null) Invalid();
                    activeId = source!.Id is { Length: <= 65536 } ? source.Id : null;
                    if (source.SourceAccountId is null ? !scope.IncludeLocal :
                        scope.AccountScope != CalendarOccurrenceAccountScope.AllAccounts && !scope.AccountIds.Contains(source.SourceAccountId, StringComparer.Ordinal)) Invalid();
                    var row = Capture(source);
                    if (!rows.TryAdd(row.Event.Id, row)) Invalid();
                }
                if (sources.Events.Count != count) Invalid();
                var children = new Dictionary<string, List<Row>>(StringComparer.Ordinal);
                foreach (var row in rows.Values)
                {
                    Tick(); activeId = row.Event.Id;
                    if (row.Event.RecurrenceParentId is not { } parent) continue;
                    if (!rows.TryGetValue(parent, out var master) || master.Event.RecurrenceParentId is not null)
                        Fail(CalendarOccurrenceStatus.Conflict, CalendarOccurrenceObservationCode.MissingParent);
                    if (!string.Equals(row.Event.SourceAccountId, master.Event.SourceAccountId, StringComparison.Ordinal) ||
                        row.Event.ExternalUid is not null && master.Event.ExternalUid is not null &&
                        !string.Equals(row.Event.ExternalUid, master.Event.ExternalUid, StringComparison.Ordinal)) Conflict();
                    if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                    list.Add(row);
                }
                foreach (var master in rows.Values)
                {
                    Tick(); activeId = master.Event.Id;
                    if (master.Event.RecurrenceParentId is not null) continue;
                    ExpandMaster(master, children.TryGetValue(master.Event.Id, out var list) ? list : []);
                }
                token.ThrowIfCancellationRequested();
                ChargeSort(output.Count); ChargeSort(cancellations.Count);
                var sorted = output.OrderBy(x => x.Timing.StartsAt).ThenBy(x => x.Timing.EndsAt)
                    .ThenBy(x => x.OccurrenceKey, StringComparer.Ordinal).ToArray();
                var held = cancellations.OrderBy(x => x.OriginalTiming.StartsAt).ThenBy(x => x.OccurrenceKey, StringComparer.Ordinal).ToArray();
                token.ThrowIfCancellationRequested();
                return new(CalendarOccurrenceStatus.Complete, Array.AsReadOnly(sorted), Array.AsReadOnly(held), sorted.Length,
                    Array.AsReadOnly(observations.ToArray()), observationCount);
            }
            catch (CalendarOccurrenceFailure failure)
            {
                Observe(failure.Code, failure.EventId ?? activeId);
                return new(failure.Status, Array.Empty<CalendarOccurrence>(), Array.Empty<CalendarOccurrenceCancellation>(), null,
                    Array.AsReadOnly(observations.ToArray()), observationCount);
            }
            catch (ArgumentOutOfRangeException)
            {
                Observe(CalendarOccurrenceObservationCode.RangeOutsideSupportedDomain, activeId);
                return new(CalendarOccurrenceStatus.Unsupported, Array.Empty<CalendarOccurrence>(), Array.Empty<CalendarOccurrenceCancellation>(), null,
                    Array.AsReadOnly(observations.ToArray()), observationCount);
            }
        }

        private Row Capture(CalendarEvent source)
        {
            foreach (var text in new[] { source.Id, source.Summary, source.Location, source.OrganizerEmail, source.RecurrenceRule,
                         source.TimeZoneId, source.AvailabilityStatus, source.RecurrenceParentId, source.RecurrenceExceptionKind,
                         source.SourceAccountId, source.ExternalUid }) Text(text);
            if (string.IsNullOrWhiteSpace(source.Id) || source.Summary is null || source.EndsAt < source.StartsAt ||
                source.SourceAccountId is not null && string.IsNullOrWhiteSpace(source.SourceAccountId) ||
                source.RecurrenceParentId is not null && string.IsNullOrWhiteSpace(source.RecurrenceParentId)) Invalid();
            if (source.AttendeeEmails is null || source.AttendeeEmails.Count is < 0 or > 256) Invalid();
            var attendeeCount = source.AttendeeEmails.Count;
            var attendees = new string[attendeeCount];
            for (var i = 0; i < attendeeCount; i++) { Tick(); var attendee = source.AttendeeEmails[i]; Text(attendee); attendees[i] = attendee; }
            var reminderCount = source.ReminderOffsetsMinutesBefore?.Count ?? 0;
            if (reminderCount is < 0 or > 64) Invalid();
            var reminders = new int[reminderCount];
            for (var i = 0; i < reminderCount; i++) { Tick(); reminders[i] = source.ReminderOffsetsMinutesBefore![i]; }
            if (source.AttendeeEmails.Count != attendeeCount || (source.ReminderOffsetsMinutesBefore?.Count ?? 0) != reminderCount) Invalid();
            if (source.ReminderMinutesBefore is < 0 or > 10080 || reminders.Any(x => x is < 0 or > 10080) ||
                attendees.Any(x => string.IsNullOrWhiteSpace(x)) || reminders.Distinct().Count() != reminders.Length ||
                source.ReminderOffsetsMinutesBefore is not null && source.ReminderMinutesBefore is { } primary && !reminders.Contains(primary)) Invalid();
            var copy = source with { AttendeeEmails = Array.AsReadOnly(attendees),
                ReminderOffsetsMinutesBefore = source.ReminderOffsetsMinutesBefore is null ? null : Array.AsReadOnly(reminders) };
            if (source.Temporal is not null)
            {
                ChargeTemporal(source.Temporal);
                CalendarTemporalMetadata temporal;
                try { temporal = source.Temporal.ValidateAndSnapshot(token); }
                catch (ArgumentException) { Invalid(); throw; }
                var canonical = Resolve(temporal, TimeZoneInfo.Utc);
                if (canonical.StartsAt != source.StartsAt || canonical.EndsAt != source.EndsAt ||
                    canonical.RecurrenceOriginalStartsAt != source.RecurrenceOriginalStartsAt) Invalid();
                if (temporal.Start.Kind == CalendarTemporalKind.Zoned && !string.Equals(source.TimeZoneId, temporal.Start.TimeZoneId, StringComparison.Ordinal) ||
                    (temporal.Start.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating) && source.TimeZoneId is not null ||
                    temporal.Start.Kind == CalendarTemporalKind.Utc && !UtcCompatibility(source.TimeZoneId)) Invalid();
                if ((source.RecurrenceParentId is null) != (temporal.RecurrenceId is null)) Invalid();
                return new(copy with { Temporal = temporal }, temporal, false);
            }
            CalendarTemporalValue start;
            // Only a legacy recurring master requires inferred civil authority. One-offs and edited actual
            // intervals retain known cached instants; RID membership remains independently validated.
            if (source.TimeZoneId is null || string.IsNullOrWhiteSpace(source.RecurrenceRule))
                start = new(CalendarTemporalKind.Utc, source.StartsAt.UtcDateTime);
            else
            {
                var system = TimeZoneInfo.Utc;
                if (source.TimeZoneId.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters ||
                    source.TimeZoneId != source.TimeZoneId.Trim() || source.TimeZoneId.IndexOfAny([';', ':', '\r', '\n']) >= 0 ||
                    !CalendarTimeZoneIds.TryFind(source.TimeZoneId, out system))
                    Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.TemporalResolutionFailed);
                var local = TimeZoneInfo.ConvertTime(source.StartsAt, system).DateTime;
                start = new(CalendarTemporalKind.Zoned, DateTime.SpecifyKind(local, DateTimeKind.Unspecified), source.TimeZoneId);
            }
            // Legacy instants may retain subsecond duration: store exact elapsed separately through the row.
            var endValue = start;
            var legacy = new CalendarTemporalMetadata(1, start, endValue, null,
                CalendarTemporalEndForm.ExplicitEnd, null, Array.Empty<CalendarTimeZoneDefinition>(),
                Array.Empty<CalendarTemporalValue>(), Array.Empty<CalendarTemporalValue>());
            if (source.RecurrenceParentId is not null && source.RecurrenceOriginalStartsAt is null) Conflict();
            return new(copy, legacy, true);
        }

        private void ChargeTemporal(CalendarTemporalMetadata metadata)
        {
            if (metadata.TimeZones is null || metadata.RecurrenceDates is null || metadata.ExclusionDates is null ||
                metadata.TimeZones.Count is < 0 or > CalendarTemporalLimits.MaximumTimeZones ||
                metadata.RecurrenceDates.Count is < 0 or > CalendarTemporalLimits.MaximumRecurrenceValues ||
                metadata.ExclusionDates.Count is < 0 or > CalendarTemporalLimits.MaximumRecurrenceValues) Invalid();
            Text(metadata.Start?.TimeZoneId); Text(metadata.End?.TimeZoneId); Text(metadata.RecurrenceId?.TimeZoneId);
            var zoneCount = metadata.TimeZones!.Count;
            for (var index = 0; index < zoneCount; index++)
            {
                Tick(); var definition = metadata.TimeZones[index]; if (definition is null) Invalid();
                Text(definition.SourceScope); Text(definition.TimeZoneId); Text(definition.ComponentText, CalendarTemporalLimits.MaximumTimeZoneCharacters);
            }
            foreach (var values in new[] { metadata.RecurrenceDates!, metadata.ExclusionDates! })
            {
                var count = values.Count;
                for (var index = 0; index < count; index++) { Tick(); var value = values[index]; if (value is null) Invalid(); Text(value.TimeZoneId); }
                if (values.Count != count) Invalid();
            }
            if (metadata.TimeZones.Count != zoneCount) Invalid();
        }
        private void Text(string? value, int maximum = 65536)
        {
            Tick(); if (value is null) return;
            if (value.Length > maximum || value.Length > limits.MaximumRetainedCharacters - retainedCharacters) Limit();
            retainedCharacters += value.Length;
        }
        private void ChargeSort(int count)
        {
            var logarithm = 1;
            for (var value = count; value > 1; value >>= 1) logarithm++;
            // Conservative comparison charge includes fixed-size hashed-key tie comparisons.
            Charge((long)count * logarithm * 128);
        }
        private void Tick() => Charge(1);
        private void Charge(long amount)
        { token.ThrowIfCancellationRequested(); if (amount < 0 || amount > limits.MaximumWorkUnits - work) Limit(); work += amount; }
        private static bool UtcCompatibility(string? id)
        {
            if (id is null) return true;
            if (id.Length == 0 || id.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters || id != id.Trim()) return false;
            foreach (var ch in id) if (char.IsControl(ch) || char.IsSurrogate(ch) || ch is ';' or ':') return false;
            return string.Equals(CalendarTimeZoneIds.Normalize(id), "UTC", StringComparison.Ordinal);
        }
        private void Candidate() { Tick(); if (++candidates > limits.MaximumCandidates) Limit(); }
        private void Output() { Tick(); if (output.Count + cancellations.Count >= limits.MaximumOutputItems) Limit(); }
        private void Observe(CalendarOccurrenceObservationCode code, string? id)
        { observationCount++; if (observations.Count < limits.MaximumDiagnostics) observations.Add(new(code, id)); }
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Fail(CalendarOccurrenceStatus status, CalendarOccurrenceObservationCode code) => throw new CalendarOccurrenceFailure(status, code, activeId);
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Invalid() => Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.InvalidSource);
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Conflict() => Fail(CalendarOccurrenceStatus.Conflict, CalendarOccurrenceObservationCode.ConflictingException);
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        private void Limit() => Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.ResourceLimit);
    }
}
