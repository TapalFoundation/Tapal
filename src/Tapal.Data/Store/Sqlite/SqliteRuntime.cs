using System.Runtime.CompilerServices;
using Tapal.Platform;

[assembly: InternalsVisibleTo("Tapal")]
[assembly: InternalsVisibleTo("Tapal.Platform.Android")]
[assembly: InternalsVisibleTo("Tapal.Platform.iOS")]

namespace Tapal.Data.Store.Sqlite;

public static class SqliteRuntime
{
    private static readonly object InitializationGate = new();
    private static Action? providerInitializer;
    private static int initialized;
    private static ProfileRecoveryEngineModule? profileModule;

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

    internal static ProfileRecoveryEngineModule? RetainedProfileModule
    {
        get { lock (InitializationGate) return profileModule; }
    }

    internal static void ConfigureProfileProvider(Action initializer, ProfileRecoveryEngineModule module)
    {
        ArgumentNullException.ThrowIfNull(initializer);
        ArgumentNullException.ThrowIfNull(module);
        lock (InitializationGate)
        {
            if (initialized != 0) return;
            if (providerInitializer is not null && providerInitializer != initializer)
                throw new InvalidOperationException("A different SQLite provider is already configured.");
            if (profileModule is not null && !ReferenceEquals(profileModule, module))
                throw new InvalidOperationException("A different SQLite profile module is already configured.");
            // An initializer configured through the public/custom route is not
            // retroactively certified by a host arriving later with the same action.
            if (providerInitializer is not null && profileModule is null) return;
            profileModule = module;
            providerInitializer = initializer;
        }
    }

    internal static ProfileRecoveryEngineModule RequireActualHistoricalEngine()
    {
        ProfileRecoveryEngineModule actual;
        lock (InitializationGate)
            actual = initialized != 0 && profileModule is { } registered
                ? registered : throw new InvalidOperationException("The actual initialized historical engine is unavailable.");
        Tapal.SqliteRecoveryBridge.ProviderInitializationBinding.AdmitObservedForRecovery(
            actual.RequireActualObservedInitialization());
        return actual;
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
            if (profileModule is null) initializer();
            else Tapal.SqliteRecoveryBridge.ProviderInitializationBinding.RunActual(
                profileModule.ReserveObservedInitialization(initializer));

            Volatile.Write(ref initialized, 1);
        }
    }
}
