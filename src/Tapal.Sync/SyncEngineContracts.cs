using Tapal.Core.Domain;

namespace Tapal.Sync;

public enum SyncState
{
    Idle,
    Discovering,
    Syncing,
    ReplayingOperations,
    Offline,
    Faulted
}

public sealed record SyncEngineStatus(
    SyncState State,
    DateTimeOffset? LastSuccessfulSync,
    string? CurrentAccountId,
    string? CurrentFolderId,
    string? ErrorMessage);

public interface ISyncEngine
{
    SyncEngineStatus CurrentStatus { get; }

    Task StartAsync(CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);

    Task EnqueueAsync(QueuedMailOperation operation, CancellationToken cancellationToken);
}
