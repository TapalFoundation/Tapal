using Innvt.Framework.Abstractions.Security;

namespace Tapal.Platform;

/// <summary>
/// Reserves a supported actual existing-key producer without launching native work.
/// The receiving physical loan must retain the returned object before ReadAsync.
/// Unsupported providers remain unconfirmed; this is not credential authority.
/// </summary>
public static class PlatformSecretReadAccess
{
    /// <summary>
    /// Reserve only from the exact successful native observation already retained
    /// by the caller's original loan. Other backends refuse; never fall back to DeleteAsync.
    /// </summary>
    public static IConditionalSecureStorageRemoval ReserveRemoval(ISecretStore actualStore,
        PlatformSecretReadOperation originalRead, string originalName, string expectedValue, Action requireCurrent)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(originalRead);
        ArgumentNullException.ThrowIfNull(originalName);
        return originalRead.ReserveConditionalRemoval(actualStore, originalName, expectedValue, requireCurrent);
    }

    internal static PlatformSecretReadOperation ReserveMutable(ISecretStore actualStore,
        string actualConfiguredName, PlatformHistoricalKeyInputBudget actualBudget)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(actualConfiguredName);
        ArgumentNullException.ThrowIfNull(actualBudget);
        actualBudget.ReserveActualOperation(actualStore, actualConfiguredName);
        if (actualStore is MacOSKeychainSecretStore mac)
            return mac.ReservePhysicalRead(actualConfiguredName, actualBudget);
        if (actualStore is WindowsCredentialManagerSecretStore windows)
            return windows.ReservePhysicalRead(actualConfiguredName, actualBudget);
        if (actualStore is FileDevelopmentSecretStore file)
            return file.ReservePhysicalRead(actualConfiguredName, actualBudget);
        if (actualStore is LinuxSecretServiceSecretStore linux)
            return linux.ReservePhysicalRead(actualConfiguredName, actualBudget);
        if (PlatformSecretReadProviderBridge.TryReserveMutable(actualStore,
            actualConfiguredName, actualBudget, out var actual)) return actual!;
        throw new PlatformNotSupportedException("This secret provider has no qualified mutable physical read owner.");
    }

    public static PlatformSecretReadOperation Reserve(ISecretStore actualStore, string name)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(name);
        if (actualStore is MacOSKeychainSecretStore mac)
            return mac.ReservePhysicalRead(name);
        if (actualStore is WindowsCredentialManagerSecretStore windows)
            return windows.ReservePhysicalRead(name);
        if (actualStore is FileDevelopmentSecretStore file)
            return file.ReservePhysicalRead(name);
        if (actualStore is LinuxSecretServiceSecretStore linux)
            return linux.ReservePhysicalRead(name);
        if (PlatformSecretReadProviderBridge.TryReserve(actualStore, name, out var issued))
            return issued!;
        throw new PlatformNotSupportedException("This secret provider has no qualified selected physical read owner.");
    }
}
