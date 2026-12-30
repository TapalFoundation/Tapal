using Tapal.Core.Domain;

namespace Tapal.Core.Calendar;

/// <summary>Borrowed local family. Callers retain responsibility for complete source closure and row-version authority.</summary>
public sealed record CalendarFamilyInput(CalendarEvent Root, IReadOnlyList<CalendarEvent> DirectChildren);

/// <summary>An observed original slot and its observed key; never a refreshed or inferred write authorization.</summary>
public sealed record CalendarSlotProbe(CalendarTemporalValue OriginalStart,
    IReadOnlyList<CalendarTimeZoneDefinition> OriginalTimeZones, string ExpectedOccurrenceKey);

/// <summary>Membership, EXDATE and stored occupancy are independent. Nonmembers have no positive original/key.</summary>
public sealed record CalendarFamilySlotObservation(CalendarTemporalValue? NormalizedOriginal, string? OccurrenceKey,
    bool IsPositiveMember, bool IsExcluded, string? OccupyingChildId, string? OccupyingChildKind);

/// <summary>The child's positive original under the root's source authority, including that authority in its key.</summary>
public sealed record CalendarFamilyChildOriginal(string EventId, CalendarTemporalValue NormalizedOriginal, string OccurrenceKey);

public sealed record CalendarFamilySemanticResult(bool IsSeries, CalendarFamilySlotObservation? Slot,
    IReadOnlyList<CalendarFamilyChildOriginal> ChildOriginals);

/// <summary>Only Complete exposes family facts. These are semantic evidence, not storage ownership or commit acknowledgement.</summary>
public sealed record CalendarLocalFamilyAdmissionResult(CalendarOccurrenceStatus Status,
    CalendarFamilySemanticResult? Current, CalendarFamilySemanticResult? Prospective,
    IReadOnlyList<CalendarOccurrenceObservation> Observations, int ObservationCount);

public static partial class CalendarOccurrenceEngine
{
    /// <summary>
    /// Analyzes a bounded prefix through all explicit references and probes using one shared operation/session.
    /// Each family contains at most 4096 rows. Source-row, text, work and candidate budgets are cumulative across both
    /// families (the default 4096-row limit is therefore shared); no partial facts escape failure.
    /// The explicit context governs date/floating resolution; this does not certify every future occurrence or other context.
    /// Inputs must not be concurrently mutated. Counts are captured/rechecked, not a lock over caller collections.
    /// Text limits bound admitted text and work charges copied references; these are not a total-heap or deadline guarantee.
    /// </summary>
    public static CalendarLocalFamilyAdmissionResult AnalyzeLocalMutationFamilies(
        CalendarFamilyInput? current, CalendarFamilyInput? prospective,
        CalendarSlotProbe? currentProbe, CalendarSlotProbe? prospectiveProbe,
        TimeZoneInfo explicitContext, CalendarOccurrenceLimits limits, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(explicitContext);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return new Operation(null, explicitContext, limits, cancellationToken)
            .AnalyzeFamilies(current, prospective, currentProbe, prospectiveProbe);
    }
}
