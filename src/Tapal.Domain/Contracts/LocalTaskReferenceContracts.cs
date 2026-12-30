using Tapal.Core.Domain;

namespace Tapal.Core.Contracts;

/// <summary>A persisted lifetime claim, never permission to read or navigate.</summary>
public sealed record LocalTaskReference(string TaskStoreIncarnationId, string TaskId, long Incarnation);

/// <summary>Optional authority supplied by the existing original task owner.</summary>
public interface ILocalTaskReferenceStore
{
    // The original store read must settle before matching the supplied claim.
    // Missing, legacy, recreated and different-store rows return null.
    Task<LocalTaskItem?> ObserveReferenceAsync(LocalTaskReference reference, CancellationToken cancellationToken);

    // Explicit adoption of an actually observed CURRENT row. The full immutable
    // row must still match under the original mutation lock/transaction. This
    // never upgrades a historical claim or changes task content/reminders.
    Task<LocalTaskItem?> TryAdoptReferenceIfCurrentAsync(LocalTaskItem expected, CancellationToken cancellationToken);
}

/// <summary>Pure bounded claim copying and comparison; no storage or authority issuance.</summary>
public static class LocalTaskReferenceIdentity
{
    // Closed task storage/transfer grammar, shared by original owners and codecs.
    public const string StoreMetadataKey = "task-store-incarnation-v1";
    public const string CounterMetadataKey = "task-row-incarnation-last-v1";
    public const string RowIncarnationColumn = "task_incarnation";
    public const string IncarnationIndex = "ux_local_tasks_incarnation";
    public const string PortableBindingCategory = "TaskLifetimeBinding";

    public static LocalTaskReference Capture(LocalTaskReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (!IsNamespace(reference.TaskStoreIncarnationId) || reference.Incarnation <= 0 ||
            string.IsNullOrWhiteSpace(reference.TaskId) || reference.TaskId.Length > 1_000 || reference.TaskId.Contains('\0'))
            throw new ArgumentException("The task lifetime claim is invalid.", nameof(reference));
        return reference with { };
    }

    public static LocalTaskReference? TryCapture(LocalTaskItem actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        if (!IsNamespace(actual.TaskStoreIncarnationId) || actual.TaskIncarnation is not > 0 ||
            string.IsNullOrWhiteSpace(actual.Id) || actual.Id.Length > 1_000 || actual.Id.Contains('\0')) return null;
        return new(actual.TaskStoreIncarnationId!, actual.Id, actual.TaskIncarnation.Value);
    }

    public static bool Matches(LocalTaskReference reference, LocalTaskItem? actual) =>
        actual is not null && TryCapture(actual) is { } current && current == reference;

    public static bool IsNamespace(string? value) => value is { Length: 32 } &&
        value.All(char.IsAsciiHexDigitLower) && value.Any(c => c != '0');
}
