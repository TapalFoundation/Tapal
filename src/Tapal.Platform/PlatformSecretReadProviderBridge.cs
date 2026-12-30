using System.Runtime.CompilerServices;

namespace Tapal.Platform;

/// <summary>
/// Internal registration by the reviewed mobile assemblies for their exact
/// sealed store objects. No public interface, callback, flag or returned value
/// can register a provider or confirm physical retirement.
/// </summary>
internal static class PlatformSecretReadProviderBridge
{
    private static readonly ConditionalWeakTable<ISecretStore, Registration> providers = new();

    internal static void Register(ISecretStore exactStore,
        Func<string, PlatformSecretReadOperation> actualReserve,
        Func<string, PlatformHistoricalKeyInputBudget, PlatformSecretReadOperation> actualMutableReserve)
    {
        ArgumentNullException.ThrowIfNull(exactStore);
        ArgumentNullException.ThrowIfNull(actualReserve);
        ArgumentNullException.ThrowIfNull(actualMutableReserve);
        // Add rejects duplicate registration for this same actual object.
        // Constructors call this only after their ordinary memory/context setup.
        providers.Add(exactStore, new Registration(actualReserve, actualMutableReserve));
    }

    internal static bool TryReserve(ISecretStore exactStore, string name,
        out PlatformSecretReadOperation? issued)
    {
        if (!providers.TryGetValue(exactStore, out var actual))
        {
            issued = null;
            return false;
        }
        // The bound private factory is memory-only and keeps its issued owner
        // in that exact provider's strong registry before returning it. SDK
        // work starts only after the caller retains the actual operation.
        issued = actual.Reserve(name);
        if (issued is null)
            throw new InvalidOperationException("The registered secret provider did not reserve an actual read owner.");
        return true;
    }

    internal static bool TryReserveMutable(ISecretStore exactStore, string name,
        PlatformHistoricalKeyInputBudget actualBudget, out PlatformSecretReadOperation? issued)
    {
        if (!providers.TryGetValue(exactStore, out var actual)) { issued = null; return false; }
        issued = actual.ReserveMutable(name, actualBudget);
        if (issued is null || !issued.HasMutableCompletion)
            throw new InvalidOperationException("The registered provider did not reserve its actual mutable read owner.");
        return true;
    }

    private sealed class Registration(Func<string, PlatformSecretReadOperation> actualReserve,
        Func<string, PlatformHistoricalKeyInputBudget, PlatformSecretReadOperation> actualMutableReserve)
    {
        internal PlatformSecretReadOperation Reserve(string name) => actualReserve(name);
        internal PlatformSecretReadOperation ReserveMutable(string name, PlatformHistoricalKeyInputBudget budget)
            => actualMutableReserve(name, budget);
    }
}
