using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>
/// Resolves only a base interval in an explicit context. Civil metadata remains
/// authoritative. Source-zone execution uses a bounded complete-prefix session;
/// event recurrence expansion remains a separate capability.
/// </summary>
public static class CalendarTemporalResolver
{
    public static CalendarTemporalResolution Resolve(CalendarTemporalMetadata metadata,
        TimeZoneInfo contextTimeZone, CancellationToken cancellationToken = default) =>
        Resolve(metadata, contextTimeZone, new CalendarSourceZoneSession(), cancellationToken);

    public static CalendarTemporalResolution Resolve(CalendarTemporalMetadata metadata,
        TimeZoneInfo contextTimeZone, CalendarSourceZoneSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(contextTimeZone);
        var snapshot = metadata.ValidateAndSnapshot(cancellationToken);
        var observations = new List<CalendarTemporalObservation>();
        if (snapshot.RecurrenceDates.Count > 0 || snapshot.ExclusionDates.Count > 0)
            observations.Add(new(CalendarTemporalObservationCode.RecurrenceSetExpansionRequired));
        var start = ResolveValueCore(snapshot.Start, snapshot.TimeZones, contextTimeZone, session, cancellationToken);
        observations.AddRange(start.Observations);
        if (!start.IsResolved) return Failure(observations);
        DateTimeOffset end;
        if (snapshot.EndForm == CalendarTemporalEndForm.ExplicitEnd)
        {
            var resolved = ResolveValueCore(snapshot.End!, snapshot.TimeZones, contextTimeZone, session, cancellationToken);
            observations.AddRange(resolved.Observations);
            if (!resolved.IsResolved) return Failure(observations);
            end = resolved.Instant;
            if (end <= start.Instant)
            {
                observations.Add(new(CalendarTemporalObservationCode.EndNotAfterStart));
                return Failure(observations);
            }
        }
        else
        {
            var duration = snapshot.Duration ?? new CalendarTemporalDuration(
                snapshot.Start.Kind == CalendarTemporalKind.Date ? 1 : 0, 0);
            try
            {
                var dayBase = start.Instant;
                if (duration.NominalDays != 0)
                {
                    var civilEnd = snapshot.Start with { Value = snapshot.Start.Value.AddDays(duration.NominalDays) };
                    var resolved = ResolveValueCore(civilEnd, snapshot.TimeZones, contextTimeZone, session, cancellationToken);
                    observations.AddRange(resolved.Observations);
                    if (!resolved.IsResolved) return Failure(observations);
                    dayBase = resolved.Instant;
                }
                end = dayBase.AddSeconds(duration.ElapsedSeconds);
                if (end < start.Instant)
                {
                    observations.Add(new(CalendarTemporalObservationCode.EndNotAfterStart));
                    return Failure(observations);
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                observations.Add(new(CalendarTemporalObservationCode.OutOfRange));
                return Failure(observations);
            }
        }
        // An elapsed duration can leave source validity after its civil base
        // resolved successfully. Coverage also extends every annual observance
        // through the final endpoint before certifying the derived interval.
        if (snapshot.EndForm != CalendarTemporalEndForm.ExplicitEnd && snapshot.Start.Kind == CalendarTemporalKind.Zoned)
        {
            foreach (var definition in snapshot.TimeZones)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(definition.TimeZoneId, snapshot.Start.TimeZoneId, StringComparison.Ordinal)) continue;
                var problem = session.CheckCoverage(definition, start.Instant, end, cancellationToken);
                if (problem is not null) { observations.Add(problem); return Failure(observations); }
                break;
            }
        }
        DateTimeOffset? original = null;
        if (snapshot.RecurrenceId is not null)
        {
            var resolved = ResolveValueCore(snapshot.RecurrenceId, snapshot.TimeZones, contextTimeZone, session, cancellationToken);
            observations.AddRange(resolved.Observations);
            if (!resolved.IsResolved) return Failure(observations);
            original = resolved.Instant;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(CalendarTemporalResolutionStatus.Resolved, start.Instant, end, original,
            Array.AsReadOnly(observations.ToArray()));
    }

    public static CalendarTemporalValueResolution ResolveValue(CalendarTemporalValue value,
        IReadOnlyList<CalendarTimeZoneDefinition> timeZones, TimeZoneInfo contextTimeZone,
        CancellationToken cancellationToken = default) =>
        ResolveValue(value, timeZones, contextTimeZone, new CalendarSourceZoneSession(), cancellationToken);

    public static CalendarTemporalValueResolution ResolveValue(CalendarTemporalValue value,
        IReadOnlyList<CalendarTimeZoneDefinition> timeZones, TimeZoneInfo contextTimeZone,
        CalendarSourceZoneSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(contextTimeZone);
        CalendarTemporalValidation.ValidateValue(value, cancellationToken);
        var zones = CalendarTemporalValidation.SnapshotZones(timeZones, cancellationToken);
        return ResolveValueCore(value, zones, contextTimeZone, session, cancellationToken);
    }

    /// <summary>Projects a known instant into the exemplar's source/contextual civil form without host fallback.</summary>
    public static CalendarTemporalCivilResolution ResolveCivilTime(CalendarTemporalValue exemplar,
        IReadOnlyList<CalendarTimeZoneDefinition> timeZones, DateTimeOffset instant,
        TimeZoneInfo contextTimeZone, CalendarSourceZoneSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextTimeZone);
        ArgumentNullException.ThrowIfNull(session);
        CalendarTemporalValidation.ValidateValue(exemplar, cancellationToken);
        var zones = CalendarTemporalValidation.SnapshotZones(timeZones, cancellationToken);
        if (exemplar.Kind == CalendarTemporalKind.Utc)
            return new(CalendarTemporalResolutionStatus.Resolved, instant.UtcDateTime, Array.Empty<CalendarTemporalObservation>());
        var zone = contextTimeZone;
        var observations = new List<CalendarTemporalObservation>();
        if (exemplar.Kind == CalendarTemporalKind.Zoned)
        {
            foreach (var definition in zones)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(definition.TimeZoneId, exemplar.TimeZoneId, StringComparison.Ordinal))
                    return session.ResolveCivil(definition, instant, cancellationToken);
            }
            if (exemplar.TimeZoneId!.IndexOfAny([';', ':', '\r', '\n']) >= 0 ||
                !CalendarTimeZoneIds.TryFind(exemplar.TimeZoneId, out zone))
                return CivilFailure(CalendarTemporalObservationCode.UnknownTimeZone, exemplar.TimeZoneId);
        }
        else observations.Add(new(exemplar.Kind == CalendarTemporalKind.Date
            ? CalendarTemporalObservationCode.DateContext : CalendarTemporalObservationCode.FloatingContext, zone.Id));
        cancellationToken.ThrowIfCancellationRequested();
        var ticks = instant.UtcTicks + zone.GetUtcOffset(instant).Ticks;
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
            return CivilFailure(CalendarTemporalObservationCode.OutOfRange, exemplar.TimeZoneId ?? zone.Id);
        var local = new DateTime(ticks, DateTimeKind.Unspecified);
        if (exemplar.Kind == CalendarTemporalKind.Date) local = local.Date;
        return new(CalendarTemporalResolutionStatus.Resolved, local, Array.AsReadOnly(observations.ToArray()));

        static CalendarTemporalCivilResolution CivilFailure(CalendarTemporalObservationCode code, string? id) =>
            new(CalendarTemporalResolutionStatus.Unsupported, default,
                Array.AsReadOnly(new[] { new CalendarTemporalObservation(code, id) }));
    }

    /// <summary>
    /// Validates a known descriptor and its stable UTC-context compatibility cache.
    /// The returned metadata owns collection snapshots. It grants no creation ownership.
    /// </summary>
    public static CalendarTemporalMetadata ValidateCompatibilityProjection(CalendarEvent calendarEvent,
        CancellationToken cancellationToken = default) =>
        ValidateCompatibilityProjection(calendarEvent, new CalendarSourceZoneSession(), cancellationToken);

    public static CalendarTemporalMetadata ValidateCompatibilityProjection(CalendarEvent calendarEvent,
        CalendarSourceZoneSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(calendarEvent);
        ArgumentNullException.ThrowIfNull(calendarEvent.Temporal);
        var snapshot = calendarEvent.Temporal.ValidateAndSnapshot(cancellationToken);
        var compatibleZone = snapshot.Start.Kind switch
        {
            CalendarTemporalKind.Zoned => string.Equals(calendarEvent.TimeZoneId, snapshot.Start.TimeZoneId, StringComparison.Ordinal),
            CalendarTemporalKind.Utc => calendarEvent.TimeZoneId is null || IsUtcCompatibilityZone(calendarEvent.TimeZoneId),
            _ => calendarEvent.TimeZoneId is null
        };
        if (!compatibleZone)
            throw new ArgumentException("Calendar compatibility timezone does not match the temporal start descriptor.", nameof(calendarEvent));
        var resolved = Resolve(snapshot, TimeZoneInfo.Utc, session, cancellationToken);
        if (!resolved.IsResolved || calendarEvent.StartsAt != resolved.StartsAt ||
            calendarEvent.EndsAt != resolved.EndsAt || calendarEvent.RecurrenceOriginalStartsAt != resolved.RecurrenceOriginalStartsAt)
            throw new ArgumentException("Calendar compatibility instants do not match the temporal descriptor in the explicit UTC context.", nameof(calendarEvent));
        return snapshot;
    }

    private static bool IsUtcCompatibilityZone(string zone)
    {
        if (zone.Length == 0 || zone.Length > CalendarTemporalLimits.MaximumTimeZoneIdCharacters ||
            !string.Equals(zone, zone.Trim(), StringComparison.Ordinal)) return false;
        foreach (var character in zone)
            if (char.IsControl(character) || char.IsSurrogate(character) || character is ';' or ':') return false;
        return string.Equals(CalendarTimeZoneIds.Normalize(zone), "UTC", StringComparison.Ordinal);
    }

    private static CalendarTemporalValueResolution ResolveValueCore(CalendarTemporalValue value,
        IReadOnlyList<CalendarTimeZoneDefinition> timeZones, TimeZoneInfo context,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.Kind == CalendarTemporalKind.Utc)
            return Success(new DateTimeOffset(value.Value), []);
        var observations = new List<CalendarTemporalObservation>();
        TimeZoneInfo zone;
        string? observedZone;
        if (value.Kind == CalendarTemporalKind.Zoned)
        {
            // A retained source definition wins over all system-zone aliases.
            foreach (var definition in timeZones)
            {
                token.ThrowIfCancellationRequested();
                if (string.Equals(definition.TimeZoneId, value.TimeZoneId, StringComparison.Ordinal))
                    return session.Resolve(definition, value.Value, token);
            }
            if (value.TimeZoneId!.IndexOfAny([';', ':', '\r', '\n']) >= 0 ||
                !CalendarTimeZoneIds.TryFind(value.TimeZoneId, out zone))
                return ValueFailure(CalendarTemporalObservationCode.UnknownTimeZone, value.TimeZoneId);
            observedZone = value.TimeZoneId;
        }
        else
        {
            zone = context;
            observedZone = context.Id;
            observations.Add(new(value.Kind == CalendarTemporalKind.Date
                ? CalendarTemporalObservationCode.DateContext : CalendarTemporalObservationCode.FloatingContext, observedZone));
        }
        var local = value.Value;
        TimeSpan offset;
        if (zone.IsAmbiguousTime(local))
        {
            offset = zone.GetAmbiguousTimeOffsets(local).Max();
            observations.Add(new(CalendarTemporalObservationCode.AmbiguousFirstOccurrence, observedZone));
        }
        else if (zone.IsInvalidTime(local))
        {
            var before = local;
            var found = false;
            for (var index = 0; index < 2880 && before > DateTime.MinValue.AddMinutes(1); index++)
            {
                token.ThrowIfCancellationRequested();
                before = before.AddMinutes(-1);
                if (zone.IsInvalidTime(before)) continue;
                found = true;
                break;
            }
            if (!found)
            {
                observations.Add(new(CalendarTemporalObservationCode.DiscontinuityUnsupported, observedZone));
                return new(CalendarTemporalResolutionStatus.Unsupported, default, Array.AsReadOnly(observations.ToArray()));
            }
            offset = zone.IsAmbiguousTime(before) ? zone.GetAmbiguousTimeOffsets(before).Max() : zone.GetUtcOffset(before);
            observations.Add(new(CalendarTemporalObservationCode.NonexistentPreTransitionOffset, observedZone));
        }
        else offset = zone.GetUtcOffset(local);
        token.ThrowIfCancellationRequested();
        try { return Success(new DateTimeOffset(local, offset).ToUniversalTime(), observations); }
        catch (ArgumentException)
        {
            observations.Add(new(CalendarTemporalObservationCode.OutOfRange, observedZone));
            return new(CalendarTemporalResolutionStatus.Unsupported, default, Array.AsReadOnly(observations.ToArray()));
        }
    }

    private static CalendarTemporalValueResolution Success(DateTimeOffset instant, IEnumerable<CalendarTemporalObservation> observations) =>
        new(CalendarTemporalResolutionStatus.Resolved, instant, Array.AsReadOnly(observations.ToArray()));

    private static CalendarTemporalValueResolution ValueFailure(CalendarTemporalObservationCode code, string? zone) =>
        new(CalendarTemporalResolutionStatus.Unsupported, default, Array.AsReadOnly(new[] { new CalendarTemporalObservation(code, zone) }));

    private static CalendarTemporalResolution Failure(List<CalendarTemporalObservation> observations) =>
        new(CalendarTemporalResolutionStatus.Unsupported, default, default, null, Array.AsReadOnly(observations.ToArray()));
}
