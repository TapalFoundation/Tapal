namespace Tapal.Core.Calendar;

public enum CalendarTemporalKind { Utc, Zoned, Floating, Date }
public enum CalendarTemporalEndForm { ExplicitEnd, ExplicitDuration, DerivedDefault }

/// <summary>Authoritative civil/UTC value. Unspecified civil values never imply the host local zone.</summary>
public sealed record CalendarTemporalValue(CalendarTemporalKind Kind, DateTime Value, string? TimeZoneId = null);

/// <summary>Nominal calendar days followed by elapsed seconds; both quantities are nonnegative.</summary>
public sealed record CalendarTemporalDuration(int NominalDays, long ElapsedSeconds);

/// <summary>SourceScope is an opaque lowercase SHA-256 identifier, never a filesystem path.</summary>
public sealed record CalendarTimeZoneDefinition(string SourceScope, string TimeZoneId, string ComponentText);

public static class CalendarTemporalLimits
{
    public const int CurrentVersion = 1;
    public const int MaximumTimeZones = 32;
    public const int MaximumTimeZoneCharacters = 256 * 1024;
    public const int MaximumAggregateTimeZoneCharacters = 2 * 1024 * 1024;
    public const int MaximumRecurrenceValues = 4096;
    public const int MaximumTimeZoneIdCharacters = 1024;
    public const int MaximumAggregateValueTimeZoneIdCharacters = 512 * 1024;
    public const int SourceScopeCharacters = 64;
    public const int MaximumTimeZoneLines = 4096;
    public const int MaximumTimeZoneLogicalLineCharacters = 65536;
    public const long MaximumElapsedSeconds = 315537897599L;
}

/// <summary>
/// Versioned source authority. End is present only for ExplicitEnd; a duration
/// is resolved in context, never replaced by a precomputed floating civil end.
/// Call ValidateAndSnapshot before retaining borrowed collection arguments.
/// </summary>
public sealed record CalendarTemporalMetadata(
    int Version,
    CalendarTemporalValue Start,
    CalendarTemporalValue? End,
    CalendarTemporalValue? RecurrenceId,
    CalendarTemporalEndForm EndForm,
    CalendarTemporalDuration? Duration,
    IReadOnlyList<CalendarTimeZoneDefinition> TimeZones,
    IReadOnlyList<CalendarTemporalValue> RecurrenceDates,
    IReadOnlyList<CalendarTemporalValue> ExclusionDates)
{
    public CalendarTemporalMetadata ValidateAndSnapshot(CancellationToken cancellationToken = default) =>
        CalendarTemporalValidation.Snapshot(this, cancellationToken);
}

public enum CalendarTemporalResolutionStatus { Resolved, Unsupported }
public enum CalendarTemporalObservationCode
{
    FloatingContext,
    DateContext,
    AmbiguousFirstOccurrence,
    NonexistentPreTransitionOffset,
    CustomTimeZoneUnsupported,
    UnknownTimeZone,
    DiscontinuityUnsupported,
    OutOfRange,
    EndNotAfterStart,
    RecurrenceSetExpansionRequired,
    InvalidCustomDefinition,
    UnsupportedCustomRule,
    CustomZoneOutsideValidity,
    CustomZoneResourceLimit,
    CustomZoneConflict
}

public sealed record CalendarTemporalObservation(CalendarTemporalObservationCode Code, string? TimeZoneId = null);

/// <summary>Instant is meaningful only when IsResolved is true.</summary>
public sealed record CalendarTemporalValueResolution(
    CalendarTemporalResolutionStatus Status,
    DateTimeOffset Instant,
    IReadOnlyList<CalendarTemporalObservation> Observations)
{
    public bool IsResolved => Status == CalendarTemporalResolutionStatus.Resolved;
}

/// <summary>
/// A base interval, not recurrence expansion. StartsAt/EndsAt are meaningful only
/// when IsResolved is true. Civil metadata remains authoritative after resolution.
/// </summary>
public sealed record CalendarTemporalResolution(
    CalendarTemporalResolutionStatus Status,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    DateTimeOffset? RecurrenceOriginalStartsAt,
    IReadOnlyList<CalendarTemporalObservation> Observations)
{
    public bool IsResolved => Status == CalendarTemporalResolutionStatus.Resolved;
}

/// <summary>
/// Forward projection of a known instant. LocalTime is meaningful only when
/// resolved: UTC kind for Utc; Unspecified for civil forms; Date is midnight.
/// </summary>
public sealed record CalendarTemporalCivilResolution(
    CalendarTemporalResolutionStatus Status,
    DateTime LocalTime,
    IReadOnlyList<CalendarTemporalObservation> Observations)
{
    public bool IsResolved => Status == CalendarTemporalResolutionStatus.Resolved;
}
