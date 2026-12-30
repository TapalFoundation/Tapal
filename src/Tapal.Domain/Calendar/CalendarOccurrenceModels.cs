using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

public enum CalendarOccurrenceStatus { Complete, Unsupported, Invalid, Conflict, ResourceLimit }
public enum CalendarOccurrenceDurationKind { ExactElapsed, Nominal, CivilDateSpan, Zero }
public enum CalendarOccurrenceObservationCode
{
    LegacyCompatibility, UnsupportedRule, InvalidRule, InvalidSource, InvalidRange,
    TemporalResolutionFailed, SourceZoneResourceLimit, SourceZoneConflict, ResourceLimit,
    MissingParent, ConflictingException, IncompatibleRecurrenceIdentity, ExcludedEditedException,
    UnsynchronizedStart, RangeOutsideSupportedDomain
}
public sealed record CalendarOccurrenceObservation(CalendarOccurrenceObservationCode Code, string? EventId = null);
public sealed record CalendarOccurrenceQuery(DateTimeOffset RangeStart, DateTimeOffset RangeEnd,
    TimeZoneInfo ContextTimeZone, string? Text = null);
public sealed record CalendarOccurrenceLimits(
    int MaximumSourceRows, long MaximumWorkUnits, int MaximumCandidates,
    int MaximumCandidatesPerPeriod, int MaximumOutputItems, int MaximumDiagnostics,
    int MaximumRetainedCharacters)
{
    public CalendarSourceZoneLimits SourceZoneLimits { get; init; } = CalendarSourceZoneLimits.Default;
    // Optional owned receiver capacity, invoked before source-zone factories.
    // Null preserves ordinary callers. It grants no input, mutation or provider authority.
    public Action<long>? SourceZoneMemoryAdmission { get; init; }
    public static CalendarOccurrenceLimits Default { get; } = new(4096, 1_000_000, 100_000, 4096, 10_000, 128, 16 * 1024 * 1024);
    public void Validate()
    {
        foreach (var n in new[] { MaximumSourceRows, MaximumCandidates, MaximumCandidatesPerPeriod,
                     MaximumOutputItems, MaximumDiagnostics, MaximumRetainedCharacters })
            if (n <= 0 || n > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(CalendarOccurrenceLimits));
        if (MaximumWorkUnits <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumWorkUnits));
        ArgumentNullException.ThrowIfNull(SourceZoneLimits);
        SourceZoneLimits.Validate();
    }
}
/// <summary>View projection only. Civil End must not be re-resolved to discard a selected overlap instant.</summary>
public sealed record CalendarOccurrenceTiming(CalendarTemporalValue Start, CalendarTemporalValue End,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, CalendarOccurrenceDurationKind DurationKind,
    CalendarTemporalDuration? NominalDuration, IReadOnlyList<CalendarTimeZoneDefinition> TimeZones);
public sealed record CalendarOccurrence(string OccurrenceKey, string MasterEventId, string SourceEventId,
    string? SourceAccountId, CalendarTemporalValue OriginalStart, CalendarOccurrenceTiming Timing,
    bool IsSeriesMember, bool IsSeriesStart, bool IsOverride, CalendarEvent SourceEvent)
{
    /// <summary>Master authority for OriginalStart, independently of an override's actual time zones.</summary>
    public IReadOnlyList<CalendarTimeZoneDefinition> OriginalTimeZones { get; init; } = Array.Empty<CalendarTimeZoneDefinition>();
}
public sealed record CalendarOccurrenceCancellation(string OccurrenceKey, string MasterEventId,
    string SourceEventId, string? SourceAccountId, CalendarTemporalValue OriginalStart,
    CalendarOccurrenceTiming OriginalTiming, CalendarEvent SourceEvent);
/// <summary>Only Complete grants actionable items or a Total. No prefix is returned after failure.</summary>
public sealed record CalendarOccurrenceResult(CalendarOccurrenceStatus Status,
    IReadOnlyList<CalendarOccurrence> Occurrences, IReadOnlyList<CalendarOccurrenceCancellation> Cancellations,
    int? Total, IReadOnlyList<CalendarOccurrenceObservation> Observations, int ObservationCount)
{
    public bool IsComplete => Status == CalendarOccurrenceStatus.Complete;
}
internal sealed class CalendarOccurrenceFailure(CalendarOccurrenceStatus status,
    CalendarOccurrenceObservationCode code, string? eventId = null) : Exception
{
    internal CalendarOccurrenceStatus Status { get; } = status;
    internal CalendarOccurrenceObservationCode Code { get; } = code;
    internal string? EventId { get; } = eventId;
}
