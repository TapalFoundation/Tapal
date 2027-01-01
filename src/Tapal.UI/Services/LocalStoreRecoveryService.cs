using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.Services;

public sealed class LocalStoreRecoveryService(SqliteLocalMailStore store)
{
    public Task<LocalStoreRecoveryResult> PreserveAndRebuildAsync(
        CancellationToken cancellationToken) =>
        store.PreserveAndRebuildAsync(cancellationToken);

    public Task<LocalStoreRecoveryResult> ArchiveMissingKeyCacheAndStartFreshAsync(
        CancellationToken cancellationToken) =>
        store.ArchiveMissingKeyCacheAndStartFreshAsync(cancellationToken);

    public Task<LocalStoreRecoveryResult> RestorePreMigrationSnapshotAsync(
        string snapshotPath,
        string? expectedSha384,
        CancellationToken cancellationToken) =>
        store.RestorePreMigrationSnapshotAsync(snapshotPath, expectedSha384, cancellationToken);
}
