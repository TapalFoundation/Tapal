using System.Runtime.CompilerServices;

namespace Tapal.Platform;

/// <summary>
/// Internal registration by the reviewed mobile assemblies for their exact
/// sealed store objects. No public interface, callback, flag or returned value
/// can register a provider or confirm physical retirement.
/// </summary>
internal static class PlatformSecretCreationProviderBridge
{
    private static readonly ConditionalWeakTable<ISecretStore, Registration> providers = new();

    internal static void Register(ISecretStore exactStore,
        Func<string, PlatformSecretCreationOperation> actualReserve)
    {
        ArgumentNullException.ThrowIfNull(exactStore);
        ArgumentNullException.ThrowIfNull(actualReserve);
        // Add rejects duplicate registration for this same actual object.
        // Constructors call this only after their ordinary memory/context setup.
        providers.Add(exactStore, new Registration(actualReserve));
    }

    internal static bool TryReserve(ISecretStore exactStore, string name,
        out PlatformSecretCreationOperation? issued)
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
            throw new InvalidOperationException("The registered secret provider did not reserve an actual creation owner.");
        return true;
    }

    private sealed class Registration(Func<string, PlatformSecretCreationOperation> actualReserve)
    {
        internal PlatformSecretCreationOperation Reserve(string name) => actualReserve(name);
    }
}
