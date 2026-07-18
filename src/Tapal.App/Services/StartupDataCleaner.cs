using Tapal.Data.Store.Sqlite;

namespace Tapal.App.Services;

public sealed class StartupDataCleaner
{
    private readonly SqliteLocalMailStore store;

    public StartupDataCleaner(SqliteLocalMailStore store)
    {
        this.store = store;
    }

    public Task PurgeDemoDataAsync(CancellationToken cancellationToken) =>
        store.PurgeKnownDemoDataAsync(cancellationToken);
}
