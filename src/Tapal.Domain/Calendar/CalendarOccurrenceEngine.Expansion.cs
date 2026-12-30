using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public static partial class CalendarOccurrenceEngine
{
    private sealed partial class Operation
    {
        private void ExpandMaster(Row master, IReadOnlyList<Row> children)
        {
            var state = BuildFamilyState(master, children, query!.RangeEnd.UtcTicks, null);
            VisitFamilyTimings(state, project: true);
        }

        private void VisitFamilyTimings(FamilyState state, bool project)
        {
            var master = state.Master;
            var temporal = master.Temporal;
            var series = state.Series;
            var positive = state.Positive;
            var excluded = state.Excluded;
            var originalByChild = state.Children;
            foreach (var slot in positive.Values)
            {
                Tick(); activeId = master.Event.Id;
                originalByChild.TryGetValue(slot.Value.Value, out var child);
                if (child?.Event.RecurrenceExceptionKind == "Cancelled")
                {
                    var timing = Timing(master, slot.Value, slot.Instant);
                    if (project && Overlaps(timing))
                    {
                        Output(); cancellations.Add(new(Key(master, series, slot.Value), master.Event.Id, child.Event.Id,
                            master.Event.SourceAccountId, slot.Value, timing, child.Event));
                    }
                    continue;
                }
                if (excluded.Contains(slot.Value.Value)) continue;
                var effective = child ?? master;
                activeId = effective.Event.Id;
                var actualStart = child is null ? slot.Value : child.Temporal.Start;
                var actualInstant = child is null ? slot.Instant : Value(actualStart, child.Temporal.TimeZones).Instant;
                if (child?.Legacy == true && actualInstant != child.Event.StartsAt)
                    Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.IncompatibleRecurrenceIdentity);
                var actual = Timing(effective, actualStart, actualInstant);
                if (!project || !Overlaps(actual) || !MatchesText(effective.Event)) continue;
                Output(); output.Add(new(Key(master, series, slot.Value), master.Event.Id, effective.Event.Id,
                    master.Event.SourceAccountId, slot.Value, actual, series, slot.Value.Value == temporal.Start.Value,
                    child is not null, effective.Event) { OriginalTimeZones = master.Temporal.TimeZones });
            }
        }

        private void Generate(Row master, Slot first, long horizon, Dictionary<DateTime, Slot> positive)
        {
            var rule = CalendarOccurrenceRule.Parse(master.Event.RecurrenceRule!, master.Temporal.Start, Tick);
            var start = master.Temporal.Start;
            var period = rule.FirstPeriod(start.Value);
            var until = rule.Until?.Kind == CalendarTemporalKind.Utc
                ? new DateTimeOffset(rule.Until.Value) : (DateTimeOffset?)null;
            bool BeyondUntil(Slot slot) => rule.Until is { } civil && civil.Kind != CalendarTemporalKind.Utc
                ? slot.Value.Value > civil.Value : until is { } utc && slot.Instant > utc;
            if (BeyondUntil(first))
                Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.UnsynchronizedStart);
            var emitted = 0;
            var synchronized = false;
            while (true)
            {
                Tick();
                // At most one day of offset can precede a civil lower bound for supported source/host zones.
                // Validate DTSTART against the complete first period even when
                // the series starts after the requested window.
                if (synchronized && period.Ticks > horizon + TimeSpan.TicksPerDay) break;
                var valid = new List<Slot>();
                foreach (var date in rule.Dates(period, start.Value, Tick))
                {
                    Candidate();
                    if (valid.Count >= limits.MaximumCandidatesPerPeriod) Limit();
                    var candidate = start with { Value = DateTime.SpecifyKind(date, start.Value.Kind) };
                    if (rule.Positions.Length == 0 && candidate.Value != start.Value &&
                        (candidate.Value < start.Value || candidate.Value.Ticks > horizon + TimeSpan.TicksPerDay ||
                         rule.Until is { } civilUntil && civilUntil.Kind != CalendarTemporalKind.Utc && candidate.Value > civilUntil.Value ||
                         until is { } utcUntil && candidate.Value.Ticks > utcUntil.UtcTicks + Math.Min(TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks - utcUntil.UtcTicks))) continue;
                    var resolved = Value(candidate, master.Temporal.TimeZones);
                    // DTSTART is explicit. Every other generated DATE-TIME gap is absent before BYSETPOS.
                    if (candidate.Value != start.Value && candidate.Kind != CalendarTemporalKind.Date &&
                        resolved.Observations.Any(x => x.Code == CalendarTemporalObservationCode.NonexistentPreTransitionOffset)) continue;
                    valid.Add(new(candidate, resolved.Instant));
                }
                var selected = new SortedSet<int>();
                if (rule.Positions.Length == 0) for (var index = 0; index < valid.Count; index++) { Charge(16); selected.Add(index); }
                else foreach (var position in rule.Positions)
                {
                    Tick();
                    if (global::Innvt.Framework.Calendar.Core.CalendarCivilRecurrence.TryGetPositionIndex(
                            position, valid.Count, out var index)) { Charge(16); selected.Add(index); }
                }
                foreach (var index in selected)
                {
                    Tick(); var slot = valid[index];
                    if (slot.Value.Value < start.Value) continue;
                    if (!synchronized)
                    {
                        if (slot.Value.Value != start.Value)
                            Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.UnsynchronizedStart);
                        synchronized = true;
                    }
                    if (BeyondUntil(slot)) return;
                    emitted++;
                    if (!positive.ContainsKey(slot.Value.Value)) positive.Add(slot.Value.Value, slot);
                    if (rule.Count is { } count && emitted >= count) return;
                }
                if (!synchronized)
                    Fail(CalendarOccurrenceStatus.Invalid, CalendarOccurrenceObservationCode.UnsynchronizedStart);
                if (period.Ticks > horizon + TimeSpan.TicksPerDay) return;
                if (rule.Until is { } civilStop && civilStop.Kind != CalendarTemporalKind.Utc && period > civilStop.Value) return;
                if (until is { } lastUntil && period.Ticks > lastUntil.UtcTicks + Math.Min(TimeSpan.TicksPerDay, DateTime.MaxValue.Ticks - lastUntil.UtcTicks)) return;
                period = rule.NextPeriod(period);
            }
        }

        private Slot Normalize(Row master, CalendarTemporalValue source, IReadOnlyList<CalendarTimeZoneDefinition> definitions)
        {
            var target = master.Temporal.Start;
            if (target.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating)
            {
                if (source.Kind != target.Kind) IdentityFailure();
                var resolved = Value(source, definitions);
                return new(target with { Value = source.Value }, resolved.Instant);
            }
            if (source.Kind is CalendarTemporalKind.Date or CalendarTemporalKind.Floating) IdentityFailure();
            var instant = Value(source, definitions).Instant;
            if (source.Kind == target.Kind && string.Equals(source.TimeZoneId, target.TimeZoneId, StringComparison.Ordinal))
            {
                var sourceDefinition = definitions.FirstOrDefault(x => string.Equals(x.TimeZoneId, source.TimeZoneId, StringComparison.Ordinal));
                var masterDefinition = master.Temporal.TimeZones.FirstOrDefault(x => string.Equals(x.TimeZoneId, target.TimeZoneId, StringComparison.Ordinal));
                if (sourceDefinition is not null && masterDefinition is not null)
                    Charge(Math.Max(sourceDefinition.ComponentText.Length, masterDefinition.ComponentText.Length));
                var sameAuthority = source.Kind == CalendarTemporalKind.Utc ||
                    sourceDefinition is null && masterDefinition is null || sourceDefinition is not null && masterDefinition is not null &&
                    string.Equals(sourceDefinition.ComponentText, masterDefinition.ComponentText, StringComparison.Ordinal);
                if (sameAuthority)
                {
                    var preserved = target with { Value = source.Value };
                    if (Value(preserved, master.Temporal.TimeZones).Instant != instant) IdentityFailure();
                    return new(preserved, instant);
                }
            }
            var civil = CalendarTemporalResolver.ResolveCivilTime(target, master.Temporal.TimeZones, instant, contextTimeZone, zones, token);
            Check(civil.IsResolved, civil.Observations);
            var normalized = target with { Value = civil.LocalTime };
            var roundTrip = Value(normalized, master.Temporal.TimeZones);
            if (roundTrip.Instant != instant) IdentityFailure();
            return new(normalized, instant, FromInstant: true);
        }
        private string Key(Row master, bool series, CalendarTemporalValue slot)
        {
            Charge((long)master.Event.Id.Length + (master.Event.SourceAccountId?.Length ?? 0) + (slot.TimeZoneId?.Length ?? 0) + 128);
            foreach (var definition in master.Temporal.TimeZones)
            {
                Tick();
                if (slot.Kind == CalendarTemporalKind.Zoned && string.Equals(definition.TimeZoneId, slot.TimeZoneId, StringComparison.Ordinal))
                    Charge((long)definition.SourceScope.Length + definition.ComponentText.Length);
            }
            try
            {
                var result = CalendarOccurrenceIdentity.Create(master.Event.SourceAccountId, master.Event.Id, series, slot, master.Temporal.TimeZones);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (System.Text.EncoderFallbackException) { Invalid(); throw; }
        }
        private bool Overlaps(CalendarOccurrenceTiming timing) => timing.StartsAt == timing.EndsAt
            ? timing.StartsAt >= query!.RangeStart && timing.StartsAt < query!.RangeEnd
            : timing.EndsAt > query!.RangeStart && timing.StartsAt < query!.RangeEnd;
        private bool MatchesText(CalendarEvent value)
        {
            if (!string.IsNullOrEmpty(query!.Text))
                Charge(((long)value.Summary.Length + (value.Location?.Length ?? 0) + (value.OrganizerEmail?.Length ?? 0) +
                    value.AttendeeEmails.Sum(x => (long)x.Length)) * Math.Max(1, query!.Text.Length));
            return string.IsNullOrEmpty(query!.Text) ||
            value.Summary.Contains(query!.Text, StringComparison.OrdinalIgnoreCase) ||
            value.Location?.Contains(query!.Text, StringComparison.OrdinalIgnoreCase) == true ||
            value.OrganizerEmail?.Contains(query!.Text, StringComparison.OrdinalIgnoreCase) == true ||
            value.AttendeeEmails.Any(x => x.Contains(query!.Text, StringComparison.OrdinalIgnoreCase));
        }
        private void IdentityFailure() => Fail(CalendarOccurrenceStatus.Conflict, CalendarOccurrenceObservationCode.IncompatibleRecurrenceIdentity);
    }
}
