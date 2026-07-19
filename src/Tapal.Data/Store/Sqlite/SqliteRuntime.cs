namespace Tapal.Data.Store.Sqlite;

public static class SqliteRuntime
{
    private static readonly object InitializationGate = new();
    private static Action? providerInitializer;
    private static int initialized;

    public static void ConfigureProvider(Action initializer)
    {
        ArgumentNullException.ThrowIfNull(initializer);

        lock (InitializationGate)
        {
            if (initialized != 0)
            {
                return;
            }

            if (providerInitializer is not null && providerInitializer != initializer)
            {
                throw new InvalidOperationException("A different SQLite provider is already configured.");
            }

            providerInitializer = initializer;
        }
    }

    public static void Initialize()
    {
        if (Volatile.Read(ref initialized) != 0)
        {
            return;
        }

        lock (InitializationGate)
        {
            if (initialized != 0)
            {
                return;
            }

            var initializer = providerInitializer
                ?? throw new InvalidOperationException(
                    "The executable host must configure its SQLite provider before using local storage.");
            initializer();

            Volatile.Write(ref initialized, 1);
        }
    }
}
