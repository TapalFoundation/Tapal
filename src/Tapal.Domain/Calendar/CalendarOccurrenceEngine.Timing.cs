namespace Tapal.Core.Calendar;

public static partial class CalendarOccurrenceEngine
{
    private sealed partial class Operation
    {
        private CalendarOccurrenceTiming Timing(Row row, CalendarTemporalValue actualStart, DateTimeOffset start)
        {
            Tick();
            var metadata = row.Temporal;
            DateTimeOffset end;
            CalendarTemporalValue endValue;
            CalendarOccurrenceDurationKind kind;
            CalendarTemporalDuration? nominal = null;
            if (actualStart.Kind == CalendarTemporalKind.Date)
            {
                var days = metadata.EndForm == CalendarTemporalEndForm.ExplicitEnd
                    ? (metadata.End!.Value.Date - metadata.Start.Value.Date).Days
                    : metadata.Duration?.NominalDays ?? 1;
                if (days <= 0) Invalid();
                endValue = actualStart with { Value = actualStart.Value.AddDays(days) };
                end = Value(endValue, metadata.TimeZones).Instant;
                kind = CalendarOccurrenceDurationKind.CivilDateSpan;
                // A context with a skipped whole date must not silently turn an all-day event into a point.
                if (end <= start) Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.TemporalResolutionFailed);
            }
            else if (metadata.EndForm == CalendarTemporalEndForm.ExplicitEnd)
            {
                var elapsed = row.Legacy ? row.Event.EndsAt - row.Event.StartsAt : BaseElapsed(metadata);
                end = start.AddTicks(elapsed.Ticks);
                kind = elapsed == TimeSpan.Zero ? CalendarOccurrenceDurationKind.Zero : CalendarOccurrenceDurationKind.ExactElapsed;
                endValue = CivilEnd(actualStart, metadata.TimeZones, start, end, row.Legacy ? actualStart : metadata.End, requireIntervalCoverage: false);
            }
            else
            {
                nominal = metadata.Duration ?? new CalendarTemporalDuration(0, 0);
                var moved = metadata with { Start = actualStart, RecurrenceId = null,
                    RecurrenceDates = Array.Empty<CalendarTemporalValue>(), ExclusionDates = Array.Empty<CalendarTemporalValue>() };
                var resolved = Resolve(moved, contextTimeZone);
                if (resolved.StartsAt != start) IdentityFailure();
                end = resolved.EndsAt;
                kind = nominal.NominalDays == 0 && nominal.ElapsedSeconds == 0
                    ? CalendarOccurrenceDurationKind.Zero : CalendarOccurrenceDurationKind.Nominal;
                endValue = CivilEnd(actualStart, metadata.TimeZones, start, end);
            }
            return new(actualStart, endValue, start, end, kind, nominal, metadata.TimeZones);
        }
        private TimeSpan BaseElapsed(CalendarTemporalMetadata metadata)
        {
            var baseInterval = Resolve(metadata, contextTimeZone);
            return baseInterval.EndsAt - baseInterval.StartsAt;
        }
        private CalendarTemporalValue CivilEnd(CalendarTemporalValue startValue,
            IReadOnlyList<CalendarTimeZoneDefinition> definitions, DateTimeOffset start, DateTimeOffset end, CalendarTemporalValue? endExemplar = null, bool requireIntervalCoverage = true)
        {
            foreach (var definition in requireIntervalCoverage ? definitions : Array.Empty<CalendarTimeZoneDefinition>())
            {
                Tick();
                if (startValue.Kind != CalendarTemporalKind.Zoned || !string.Equals(startValue.TimeZoneId, definition.TimeZoneId, StringComparison.Ordinal)) continue;
                var coverage = zones.CheckCoverage(definition, start, end, token);
                if (coverage is not null) Check(false, [coverage]);
                break;
            }
            var exemplar = endExemplar ?? startValue;
            var civil = CalendarTemporalResolver.ResolveCivilTime(exemplar, definitions, end, contextTimeZone, zones, token);
            Check(civil.IsResolved, civil.Observations);
            return exemplar with { Value = civil.LocalTime };
        }
        private CalendarTemporalValueResolution Value(CalendarTemporalValue value, IReadOnlyList<CalendarTimeZoneDefinition> definitions)
        {
            Tick();
            var result = CalendarTemporalResolver.ResolveValue(value, definitions, contextTimeZone, zones, token);
            Check(result.IsResolved, result.Observations);
            return result;
        }
        private CalendarTemporalResolution Resolve(CalendarTemporalMetadata metadata, TimeZoneInfo context)
        {
            Tick();
            var result = CalendarTemporalResolver.Resolve(metadata, context, zones, token);
            Check(result.IsResolved, result.Observations);
            return result;
        }
        private void Check(bool success, IReadOnlyList<CalendarTemporalObservation> details)
        {
            if (success) return;
            if (details.Any(x => x.Code == CalendarTemporalObservationCode.CustomZoneResourceLimit))
                Fail(CalendarOccurrenceStatus.ResourceLimit, CalendarOccurrenceObservationCode.SourceZoneResourceLimit);
            if (details.Any(x => x.Code == CalendarTemporalObservationCode.CustomZoneConflict))
                Fail(CalendarOccurrenceStatus.Conflict, CalendarOccurrenceObservationCode.SourceZoneConflict);
            Fail(CalendarOccurrenceStatus.Unsupported, CalendarOccurrenceObservationCode.TemporalResolutionFailed);
        }
    }
}
