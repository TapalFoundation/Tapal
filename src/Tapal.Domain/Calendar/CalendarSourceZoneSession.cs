namespace Tapal.Core.Calendar;

/// <summary>Local execution policy, not iCalendar maxima. A session never resets or evicts to regain budget.</summary>
public sealed record CalendarSourceZoneLimits(int MaximumDefinitions, int MaximumSourceCharacters,
    int MaximumObservances, int MaximumDatesPerObservance, int MaximumDatesPerDefinition,
    int MaximumOffsets, int MaximumTransitions, long MaximumWorkUnits)
{
    public int MaximumAnnualRuleParts { get; init; } = 16;
    public int MaximumAnnualListValues { get; init; } = 512;
    public int MaximumAnnualCandidatesPerYear { get; init; } = 16384;
    public int MaximumAnnualPeriods { get; init; } = 32768;
    public static CalendarSourceZoneLimits Default { get; } = new(32, 2 * 1024 * 1024, 1024, 4096, 16384, 256, 32768, 8_000_000);
    public void Validate()
    {
        foreach (var value in new[] { MaximumDefinitions, MaximumSourceCharacters, MaximumObservances,
                     MaximumDatesPerObservance, MaximumDatesPerDefinition, MaximumOffsets, MaximumTransitions,
                     MaximumAnnualRuleParts, MaximumAnnualListValues, MaximumAnnualCandidatesPerYear, MaximumAnnualPeriods })
            if (value <= 0 || value > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(CalendarSourceZoneLimits));
        if (MaximumDefinitions > CalendarTemporalLimits.MaximumTimeZones ||
            MaximumSourceCharacters > CalendarTemporalLimits.MaximumAggregateTimeZoneCharacters || MaximumWorkUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(CalendarSourceZoneLimits));
    }
}

/// <summary>
/// Ephemeral, non-thread-safe source-zone cache and aggregate execution budget.
/// Share across one import/query/write operation. Work counts source scans, cache
/// comparisons, token work, transition insertion/comparison and resolution probes;
/// it does not measure the separate Domain snapshot validation or wall-clock time.
/// </summary>
public sealed class CalendarSourceZoneSession
{
    private readonly List<(CalendarTimeZoneDefinition Source, CalendarSourceZoneAnnualExpansion Compiled)> cache;
    private readonly Action<long>? admitOwnedMemory;
    private int sourceCharacters, transitions, annualPeriods;
    private bool exhausted;
    internal CalendarSourceZoneLimits Limits { get; }
    public long WorkUnitsConsumed { get; private set; }

    public CalendarSourceZoneSession(CalendarSourceZoneLimits? limits = null, Action<long>? admitOwnedMemory = null)
    {
        this.admitOwnedMemory = admitOwnedMemory;
        AdmitOwnedMemory(4096); // Fixed session/limits/cache controls, before their factories.
        Limits = (limits ?? CalendarSourceZoneLimits.Default) with { };
        Limits.Validate();
        cache = new();
    }

    // Pure capacity callback; the original owner retains every charge until its
    // physical retirement. Null callers retain the original execution policy.
    internal void AdmitOwnedMemory(long bytes) => admitOwnedMemory?.Invoke(bytes);

    internal void Charge(long amount, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (exhausted || amount < 0 || amount > Limits.MaximumWorkUnits - WorkUnitsConsumed)
        {
            exhausted = true;
            throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneResourceLimit);
        }
        WorkUnitsConsumed += amount;
    }

    internal void AddTransition(CancellationToken token)
    {
        Charge(1, token);
        if (transitions >= Limits.MaximumTransitions) throw ResourceFailure();
        transitions++;
    }

    internal void AddAnnualPeriod(CancellationToken token)
    {
        Charge(1, token);
        if (annualPeriods >= Limits.MaximumAnnualPeriods) throw ResourceFailure();
        annualPeriods++;
    }

    internal CalendarSourceZoneFailure ResourceFailure()
    {
        exhausted = true;
        return new(CalendarTemporalObservationCode.CustomZoneResourceLimit);
    }

    private CalendarSourceZoneAnnualExpansion Get(CalendarTimeZoneDefinition definition, CancellationToken token)
    {
        // Linear bounded lookup charges each actual content comparison, avoiding
        // hidden hash-collision chains. Immutable same-instance keys need no scan.
        Charge(1, token);
        foreach (var entry in cache)
        {
            Charge(1, token);
            if (ReferenceEquals(entry.Source, definition)) return entry.Compiled;
            Charge((long)definition.ComponentText.Length + entry.Source.ComponentText.Length +
                definition.TimeZoneId.Length + entry.Source.TimeZoneId.Length +
                definition.SourceScope.Length + entry.Source.SourceScope.Length, token);
            if (entry.Source == definition) return entry.Compiled;
        }
        if (cache.Count >= Limits.MaximumDefinitions || definition.ComponentText.Length > Limits.MaximumSourceCharacters - sourceCharacters)
            throw ResourceFailure();
        // Source-correlated parser text, property/selector dictionaries, bounded
        // source controls and cache growth. Expanded annual vectors are admitted
        // separately at their actual destination factories, never by a maximum.
        if (admitOwnedMemory is not null)
            AdmitOwnedMemory(checked(65536L + 128L * definition.ComponentText.Length +
                64L * (definition.SourceScope.Length + definition.TimeZoneId.Length)));
        sourceCharacters += definition.ComponentText.Length;
        var compiled = new CalendarSourceZoneAnnualExpansion(CalendarSourceZoneParser.Parse(definition, this, token));
        cache.Add((definition, compiled));
        return compiled;
    }

    internal CalendarTemporalValueResolution Resolve(CalendarTimeZoneDefinition definition, DateTime local, CancellationToken token)
    {
        AdmitOwnedMemory(1024); // Actual resolution/observation/exception destinations.
        try
        {
            var compiled = Get(definition, token).Through(local.Ticks + TimeSpan.TicksPerDay + 1L, this, token);
            return compiled.Resolve(local, this, token);
        }
        catch (CalendarSourceZoneFailure failure)
        { return Failure(failure.Code, definition.TimeZoneId); }
    }

    internal CalendarTemporalCivilResolution ResolveCivil(CalendarTimeZoneDefinition definition,
        DateTimeOffset instant, CancellationToken token)
    {
        AdmitOwnedMemory(1024); // Actual civil-resolution/result destinations.
        try { return Get(definition, token).Through(instant.UtcTicks + 1L, this, token).ResolveCivil(instant, this, token); }
        catch (CalendarSourceZoneFailure failure)
        {
            return new(CalendarTemporalResolutionStatus.Unsupported, default,
                Array.AsReadOnly(new[] { new CalendarTemporalObservation(failure.Code, definition.TimeZoneId) }));
        }
    }

    internal CalendarTemporalObservation? CheckCoverage(CalendarTimeZoneDefinition definition,
        DateTimeOffset first, DateTimeOffset last, CancellationToken token)
    {
        AdmitOwnedMemory(1024); // Actual coverage/observation/exception destinations.
        try
        {
            if (last < first) return new(CalendarTemporalObservationCode.CustomZoneOutsideValidity, definition.TimeZoneId);
            var compiled = Get(definition, token).Through(last.UtcTicks + 1L, this, token);
            Charge(1, token);
            return compiled.Contains(first.UtcTicks) && compiled.Contains(last.UtcTicks) && last >= first
                ? null : new(CalendarTemporalObservationCode.CustomZoneOutsideValidity, definition.TimeZoneId);
        }
        catch (CalendarSourceZoneFailure failure) { return new(failure.Code, definition.TimeZoneId); }
    }

    private static CalendarTemporalValueResolution Failure(CalendarTemporalObservationCode code, string id) =>
        new(CalendarTemporalResolutionStatus.Unsupported, default, Array.AsReadOnly(new[] { new CalendarTemporalObservation(code, id) }));
}

internal sealed class CalendarSourceZoneFailure(CalendarTemporalObservationCode code) : Exception
{
    internal CalendarTemporalObservationCode Code { get; } = code;
}

internal sealed record CalendarSourceZoneTransition(long UtcTicks, int OffsetFromSeconds, int OffsetToSeconds, bool IsDaylight);

internal sealed record CalendarSourceZoneDefinition(string TimeZoneId, long ValidFrom, long? ValidUntil,
    IReadOnlyList<CalendarSourceZoneTransition> Transitions)
{
    // Source validity and generated knowledge must not share one upper bound.
    // Finite explicit programs are complete through the representable domain.
    internal long CertifiedThrough { get; init; } = DateTime.MaxValue.Ticks + 1L;
    internal bool Contains(long utcTicks) => utcTicks >= ValidFrom && utcTicks < CertifiedThrough &&
        (ValidUntil is null || utcTicks < ValidUntil);

    internal CalendarTemporalCivilResolution ResolveCivil(DateTimeOffset instant,
        CalendarSourceZoneSession session, CancellationToken token)
    {
        session.Charge(1, token);
        var ticks = instant.UtcTicks;
        if (!Contains(ticks)) throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneOutsideValidity);
        var low = 0; var high = Transitions.Count;
        while (low < high)
        {
            session.Charge(1, token);
            var middle = low + (high - low) / 2;
            if (Transitions[middle].UtcTicks <= ticks) low = middle + 1; else high = middle;
        }
        if (low == 0) throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneOutsideValidity);
        var local = ticks + Transitions[low - 1].OffsetToSeconds * TimeSpan.TicksPerSecond;
        if (local < DateTime.MinValue.Ticks || local > DateTime.MaxValue.Ticks)
            throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.OutOfRange);
        return new(CalendarTemporalResolutionStatus.Resolved, new DateTime(local, DateTimeKind.Unspecified),
            Array.Empty<CalendarTemporalObservation>());
    }

    internal CalendarTemporalValueResolution Resolve(DateTime local, CalendarSourceZoneSession session, CancellationToken token)
    {
        var wall = local.Ticks;
        // Complete inverse search is required, including a possibly earlier
        // occurrence beyond a truncated boundary. Our finite exports pad by 2d.
        var margin = TimeSpan.TicksPerDay;
        if (wall < DateTime.MinValue.Ticks + margin || wall > DateTime.MaxValue.Ticks - margin ||
            wall - margin < ValidFrom || wall + margin >= CertifiedThrough ||
            (ValidUntil is { } until && wall + margin >= until))
            throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneOutsideValidity);
        long? earliest = null;
        var matches = 0;
        long? gapCandidate = null;
        for (var index = 0; index < Transitions.Count; index++)
        {
            session.Charge(1, token);
            var transition = Transitions[index];
            var end = index + 1 < Transitions.Count ? Transitions[index + 1].UtcTicks
                : Math.Min(ValidUntil ?? DateTime.MaxValue.Ticks, CertifiedThrough);
            var candidate = wall - transition.OffsetToSeconds * TimeSpan.TicksPerSecond;
            if (candidate >= transition.UtcTicks && candidate < end && Contains(candidate))
            {
                if (earliest is null || candidate < earliest) earliest = candidate;
                matches++;
            }
            if (transition.OffsetToSeconds <= transition.OffsetFromSeconds) continue;
            var gapStart = transition.UtcTicks + transition.OffsetFromSeconds * TimeSpan.TicksPerSecond;
            var gapEnd = transition.UtcTicks + transition.OffsetToSeconds * TimeSpan.TicksPerSecond;
            if (wall < gapStart || wall >= gapEnd) continue;
            var interpreted = wall - transition.OffsetFromSeconds * TimeSpan.TicksPerSecond;
            if (gapCandidate is not null && gapCandidate != interpreted)
                throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneConflict);
            gapCandidate = interpreted;
        }
        if (earliest is { } found)
        {
            if (gapCandidate is not null) throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneConflict);
            return Success(found, matches > 1 ? CalendarTemporalObservationCode.AmbiguousFirstOccurrence : null);
        }
        if (gapCandidate is { } gap && Contains(gap)) return Success(gap, CalendarTemporalObservationCode.NonexistentPreTransitionOffset);
        throw new CalendarSourceZoneFailure(CalendarTemporalObservationCode.CustomZoneOutsideValidity);

        CalendarTemporalValueResolution Success(long ticks, CalendarTemporalObservationCode? observation) =>
            new(CalendarTemporalResolutionStatus.Resolved, new DateTimeOffset(ticks, TimeSpan.Zero),
                observation is null ? Array.Empty<CalendarTemporalObservation>() :
                    Array.AsReadOnly(new[] { new CalendarTemporalObservation(observation.Value, TimeZoneId) }));
    }
}
