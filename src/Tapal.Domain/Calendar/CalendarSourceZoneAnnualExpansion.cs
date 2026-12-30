namespace Tapal.Core.Calendar;

// Source validity, rule exhaustion and generated coverage are separate facts.
// The parser owns these immutable inputs; a session owns evaluated prefixes.
internal sealed record CalendarSourceZoneProgram(string TimeZoneId, long ValidFrom, long? ValidUntil,
    IReadOnlyList<CalendarSourceZoneTransition> ExplicitTransitions,
    IReadOnlyList<CalendarSourceZoneAnnualObservance> AnnualObservances,
    CalendarSourceZoneDefinition? FiniteDefinition);

internal sealed record CalendarSourceZoneAnnualObservance(DateTime Start, int OffsetFromSeconds,
    int OffsetToSeconds, bool IsDaylight, CalendarSourceZoneYearlyRule Rule);

internal sealed class CalendarSourceZoneAnnualExpansion(CalendarSourceZoneProgram program)
{
    private static readonly long DomainEnd = DateTime.MaxValue.Ticks + 1L;
    private sealed record Cursor(int NextYear, int Emitted, bool Exhausted,
        IReadOnlyList<CalendarSourceZoneTransition> Generated);
    private sealed record Published(Cursor[] Cursors, long CertifiedThrough, CalendarSourceZoneDefinition Definition);
    private Published? published;

    internal CalendarSourceZoneDefinition Through(long exclusiveUtcTicks,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        session.Charge(1, token);
        // Preserve the existing full-chain compilation and range policy for
        // purely explicit definitions, including its treatment of domain edges.
        if (program.FiniteDefinition is { } finite) return finite;
        if (exclusiveUtcTicks <= program.ValidFrom || exclusiveUtcTicks > DomainEnd ||
            program.ValidUntil is { } upper && exclusiveUtcTicks > upper)
            throw Outside();
        if (published is { } prior && exclusiveUtcTicks <= prior.CertifiedThrough) return prior.Definition;

        var count = program.AnnualObservances.Count;
        session.Charge(count, token);
        session.AdmitOwnedMemory(checked(256L + 8L * count));
        var pending = new Cursor[count];
        for (var index = 0; index < count; index++)
        {
            session.Charge(1, token);
            var observance = program.AnnualObservances[index];
            if (published is null) session.AdmitOwnedMemory(128);
            var cursor = published?.Cursors[index] ?? new(observance.Start.Year, 0, false, Array.Empty<CalendarSourceZoneTransition>());
            pending[index] = Extend(observance, cursor, exclusiveUtcTicks, session, token);
        }

        var certificate = program.ValidUntil ?? DomainEnd;
        for (var index = 0; index < count; index++)
        {
            session.Charge(1, token);
            certificate = Math.Min(certificate, Boundary(program.AnnualObservances[index], pending[index]));
        }
        if (certificate < exclusiveUtcTicks) throw Outside();

        var merged = Prefix(program.ExplicitTransitions, certificate, session, token);
        foreach (var cursor in pending)
        {
            session.Charge(1, token);
            merged = Merge(merged, cursor.Generated, certificate, session, token);
        }
        if (merged.Count == 0 || merged[0].UtcTicks != program.ValidFrom) throw Conflict();
        var offset = merged[0].OffsetToSeconds;
        for (var index = 1; index < merged.Count; index++)
        {
            session.Charge(1, token);
            if (merged[index].OffsetFromSeconds != offset) throw Conflict();
            offset = merged[index].OffsetToSeconds;
        }
        session.Charge(merged.Count, token);
        session.AdmitOwnedMemory(checked(512L + 8L * merged.Count));
        var definition = new CalendarSourceZoneDefinition(program.TimeZoneId, program.ValidFrom,
            program.ValidUntil, Array.AsReadOnly(merged.ToArray())) { CertifiedThrough = certificate };
        token.ThrowIfCancellationRequested();
        // All copies, cursor advances, COUNT updates and chain validation are
        // pending until this point. A failed extension never publishes a horizon.
        published = new(pending, certificate, definition);
        return definition;
    }

    private static Cursor Extend(CalendarSourceZoneAnnualObservance observance, Cursor prior,
        long requested, CalendarSourceZoneSession session, CancellationToken token)
    {
        var cursor = prior;
        List<CalendarSourceZoneTransition>? generated = null;
        while (!cursor.Exhausted && Boundary(observance, cursor) < requested)
        {
            session.Charge(1, token);
            if (observance.Rule.UntilUtcTicks is { } until && Boundary(observance, cursor) > until)
            { session.AdmitOwnedMemory(128); cursor = cursor with { Exhausted = true }; break; }
            if (cursor.NextYear > 9999)
                throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.OutOfRange);
            if (generated is null)
            {
                session.Charge(prior.Generated.Count, token);
                session.AdmitOwnedMemory(checked(256L + 8L * prior.Generated.Count));
                generated = new List<CalendarSourceZoneTransition>(prior.Generated.Count);
                foreach (var transition in prior.Generated) generated.Add(transition);
            }
            // Generate the full annual interval before DTSTART clipping or COUNT:
            // BYSETPOS depends on candidates preceding DTSTART in its first year.
            var candidates = observance.Rule.GenerateYear(observance.Start, cursor.NextYear, session, token);
            var emitted = cursor.Emitted;
            var done = false;
            foreach (var local in candidates)
            {
                session.Charge(1, token);
                if (local < observance.Start) continue;
                var ticks = local.Ticks - observance.OffsetFromSeconds * TimeSpan.TicksPerSecond;
                if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                    throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.OutOfRange);
                if (observance.Rule.UntilUtcTicks is { } bound && ticks > bound) { done = true; break; }
                if (observance.Rule.Count is { } maximum && emitted >= maximum) { done = true; break; }
                session.AddTransition(token); // Includes overlap with the explicit DTSTART/RDATE union.
                session.AdmitOwnedMemory(128);
                Add(generated, new(ticks, observance.OffsetFromSeconds, observance.OffsetToSeconds, observance.IsDaylight), session, token);
                emitted++;
                if (observance.Rule.Count is { } total && emitted == total) { done = true; break; }
            }
            var nextYear = (long)cursor.NextYear + observance.Rule.Interval;
            // Reaching DateTime's ceiling is not proof of rule exhaustion.
            // A positive OffsetFrom can map local year 10000 into late UTC 9999.
            session.AdmitOwnedMemory(128);
            cursor = new((int)Math.Min(nextYear, 10001L), emitted, done, prior.Generated);
            if (!done && observance.Rule.UntilUtcTicks is { } last && Boundary(observance, cursor) > last)
            { session.AdmitOwnedMemory(128); cursor = cursor with { Exhausted = true }; }
        }
        if (generated is null) return cursor;
        session.Charge(generated.Count, token);
        session.AdmitOwnedMemory(checked(384L + 8L * generated.Count));
        return cursor with { Generated = Array.AsReadOnly(generated.ToArray()) };
    }

    private static long Boundary(CalendarSourceZoneAnnualObservance observance, Cursor cursor)
    {
        if (cursor.Exhausted) return DomainEnd;
        // This is the earliest instant the unprocessed annual interval could
        // contribute. Fixed OffsetFrom avoids recursive zone interpretation.
        if (cursor.NextYear > 10000) return DomainEnd;
        var local = cursor.NextYear == 10000 ? DomainEnd : new DateTime(cursor.NextYear, 1, 1).Ticks;
        var ticks = local - observance.OffsetFromSeconds * TimeSpan.TicksPerSecond;
        return Math.Clamp(ticks, 0L, DomainEnd);
    }

    private static List<CalendarSourceZoneTransition> Prefix(IReadOnlyList<CalendarSourceZoneTransition> values,
        long certificate, CalendarSourceZoneSession session, CancellationToken token)
    {
        session.AdmitOwnedMemory(128);
        var result = new List<CalendarSourceZoneTransition>();
        foreach (var value in values)
        {
            session.Charge(1, token);
            if (value.UtcTicks >= certificate) break;
            Add(result, value, session, token);
        }
        return result;
    }

    private static List<CalendarSourceZoneTransition> Merge(IReadOnlyList<CalendarSourceZoneTransition> left,
        IReadOnlyList<CalendarSourceZoneTransition> right, long certificate,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        session.AdmitOwnedMemory(128);
        var result = new List<CalendarSourceZoneTransition>();
        var first = 0; var second = 0;
        while (first < left.Count || second < right.Count)
        {
            session.Charge(1, token);
            var haveLeft = first < left.Count && left[first].UtcTicks < certificate;
            var haveRight = second < right.Count && right[second].UtcTicks < certificate;
            if (!haveLeft && !haveRight) break;
            CalendarSourceZoneTransition next;
            if (haveLeft && haveRight && left[first].UtcTicks == right[second].UtcTicks)
            {
                if (left[first] != right[second]) throw Conflict();
                next = left[first++]; second++;
            }
            else if (haveLeft && (!haveRight || left[first].UtcTicks < right[second].UtcTicks)) next = left[first++];
            else next = right[second++];
            Add(result, next, session, token);
        }
        return result;
    }

    private static void Add(List<CalendarSourceZoneTransition> target, CalendarSourceZoneTransition value,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        session.Charge(1, token);
        if (target.Count >= session.Limits.MaximumTransitions) throw session.ResourceFailure();
        if (target.Count == target.Capacity)
        {
            var capacity = (int)Math.Min(session.Limits.MaximumTransitions, Math.Max(4L, (long)target.Capacity * 2));
            session.Charge(target.Count, token);
            session.AdmitOwnedMemory(checked(128L + 8L * capacity));
            target.Capacity = capacity;
        }
        target.Add(value);
    }

    private static CalendarSourceZoneFailure Outside() => new(CalendarTemporalObservationCode.CustomZoneOutsideValidity);
    private static CalendarSourceZoneFailure Conflict() => new(CalendarTemporalObservationCode.CustomZoneConflict);
}
