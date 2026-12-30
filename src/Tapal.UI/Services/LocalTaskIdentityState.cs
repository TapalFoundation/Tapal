using System.Globalization;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

// State belongs to the original document/SQL transaction, never a side store.
internal sealed record LocalTaskIdentityState(string StoreIncarnationId, long LastIncarnation)
{
    internal const string StoreMetadataKey = LocalTaskReferenceIdentity.StoreMetadataKey;
    internal const string CounterMetadataKey = LocalTaskReferenceIdentity.CounterMetadataKey;

    internal static LocalTaskIdentityState Create() => new(Guid.NewGuid().ToString("N"), 0);

    internal static LocalTaskIdentityState Parse(string? store, string? last)
    {
        if (!LocalTaskReferenceIdentity.IsNamespace(store) ||
            !long.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0 ||
            value.ToString(CultureInfo.InvariantCulture) != last)
            throw new InvalidDataException("The original task lifetime allocator is unavailable or malformed.");
        return new(store!, value);
    }

    internal static long ParseIncarnation(string raw)
    {
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value <= 0 ||
            value.ToString(CultureInfo.InvariantCulture) != raw)
            throw new InvalidDataException("The task row lifetime is malformed.");
        return value;
    }

    internal LocalTaskIdentityState Allocate() => this with { LastIncarnation = checked(LastIncarnation + 1) };

    internal LocalTaskItem Attach(LocalTaskItem task)
    {
        if (task.TaskIncarnation is null) return task with { TaskStoreIncarnationId = null };
        if (task.TaskIncarnation is not > 0 || task.TaskIncarnation > LastIncarnation)
            throw new InvalidDataException("The task row does not match its original lifetime allocator.");
        return task with { TaskStoreIncarnationId = StoreIncarnationId };
    }

    internal LocalTaskItem Assign(LocalTaskItem task) => task with
    {
        TaskStoreIncarnationId = StoreIncarnationId,
        TaskIncarnation = LastIncarnation
    };
}

// One observation adapter, delegating all actual read ownership to the store.
internal static class LocalTaskReferenceObservation
{
    internal static async Task<LocalTaskItem?> ObserveAsync(ILocalTaskStore original,
        LocalTaskReference reference, CancellationToken cancellationToken)
    {
        var captured = LocalTaskReferenceIdentity.Capture(reference);
        var actual = await original.GetAsync(captured.TaskId, cancellationToken);
        return LocalTaskReferenceIdentity.Matches(captured, actual) ? actual : null;
    }
}
