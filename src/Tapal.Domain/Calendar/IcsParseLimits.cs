namespace Tapal.Core.Calendar;

/// <summary>Local source policy, not iCalendar format maxima.</summary>
public sealed record IcsParseLimits(
    int MaximumInputCharacters, int MaximumPhysicalLines, int MaximumLogicalLineCharacters,
    int MaximumComponentDepth, int MaximumComponents, int MaximumCalendars, int MaximumEvents,
    int MaximumPropertiesPerComponent, int MaximumParametersPerProperty, int MaximumAttendeesPerEvent,
    int MaximumAlarmsPerEvent, int MaximumFieldCharacters, int MaximumRetainedCharacters, long MaximumWorkUnits)
{
    public static IcsParseLimits LocalFileDefault { get; } = new(
        16 * 1024 * 1024, 100_000, 1024 * 1024, 64, 50_000, 256, 10_000,
        256, 32, 256, 64, 64 * 1024, 32 * 1024 * 1024, 512L * 1024 * 1024);

    public void Validate()
    {
        foreach (var limit in new[] { MaximumInputCharacters, MaximumPhysicalLines, MaximumLogicalLineCharacters,
                     MaximumComponentDepth, MaximumComponents, MaximumCalendars, MaximumEvents,
                     MaximumPropertiesPerComponent, MaximumParametersPerProperty, MaximumAttendeesPerEvent,
                     MaximumAlarmsPerEvent, MaximumFieldCharacters, MaximumRetainedCharacters })
            if (limit <= 0 || limit > Array.MaxLength) throw new ArgumentOutOfRangeException(nameof(IcsParseLimits));
        if (MaximumLogicalLineCharacters > MaximumInputCharacters || MaximumFieldCharacters > MaximumRetainedCharacters ||
            MaximumWorkUnits <= 0) throw new ArgumentOutOfRangeException(nameof(IcsParseLimits));
    }
}

public enum IcsParseFailureReason { InvalidStructure, UnsupportedFeature, LimitExceeded }

public enum CalendarImportProjectionGap
{
    ParticipantDisplayMetadata,
    ParticipantSchedulingParameters,
    TextLanguageMetadata,
    RevisionTimestamps,
    EventStatus,
    EndTimeZoneIdentity,
    EmbeddedTimeZoneDefinition,
    RecurrenceExpansion,
    NominalDurationForm,
    NonexistentWallTime
}

/// <summary>A complete-source hold; no event prefix is returned.</summary>
public sealed class IcsParseException(IcsParseFailureReason reason, string message) : FormatException(message)
{
    public IcsParseFailureReason Reason { get; } = reason;
}
