namespace Tapal.Core.Calendar;

/// <summary>Bounded structural comparison of validated temporal snapshots, preserving sequence order.</summary>
public static class CalendarTemporalEquality
{
    public static bool AreEqual(CalendarTemporalMetadata? left, CalendarTemporalMetadata? right,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var first = left?.ValidateAndSnapshot(cancellationToken);
        var second = right?.ValidateAndSnapshot(cancellationToken);
        if (first is null || second is null) return first is null && second is null;
        if (first.Version != second.Version || first.Start != second.Start || first.End != second.End ||
            first.RecurrenceId != second.RecurrenceId || first.EndForm != second.EndForm ||
            first.Duration != second.Duration || first.TimeZones.Count != second.TimeZones.Count ||
            first.RecurrenceDates.Count != second.RecurrenceDates.Count ||
            first.ExclusionDates.Count != second.ExclusionDates.Count)
            return false;
        for (var index = 0; index < first.TimeZones.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (first.TimeZones[index] != second.TimeZones[index]) return false;
        }
        for (var index = 0; index < first.RecurrenceDates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (first.RecurrenceDates[index] != second.RecurrenceDates[index]) return false;
        }
        for (var index = 0; index < first.ExclusionDates.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (first.ExclusionDates[index] != second.ExclusionDates[index]) return false;
        }
        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }
}
