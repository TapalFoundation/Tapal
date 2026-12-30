namespace Tapal.Core.Calendar;

/// <summary>
/// Applies Tapal's local reminder offset policy while preserving input order.
/// </summary>
public static class CalendarReminderPolicy
{
    public static IReadOnlyList<int> Normalize(IEnumerable<int> offsets) =>
        offsets
            .Where(minutes => minutes is >= 0 and <= 10080)
            .Distinct()
            .ToArray();

    public static IReadOnlyList<int> Normalize(IReadOnlyList<int>? offsets, int? fallback) =>
        Normalize((offsets ?? [])
            .Concat(fallback is { } minutes ? [minutes] : []));
}
