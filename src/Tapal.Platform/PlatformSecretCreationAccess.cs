namespace Tapal.Platform;

/// <summary>Reserves a trusted actual desktop creation owner without generating a candidate.</summary>
public static class PlatformSecretCreationAccess
{
    public static PlatformSecretCreationOperation Reserve(ISecretStore actualStore, string name)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(name);
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new PlatformNotSupportedException("The fixed secret registry has no selected creation owner.");
        return actualStore switch
        {
            MacOSKeychainSecretStore actual => actual.ReservePhysicalCreation(name),
            WindowsCredentialManagerSecretStore actual => actual.ReservePhysicalCreation(name),
            FileDevelopmentSecretStore actual => actual.ReservePhysicalCreation(name),
            _ when PlatformSecretCreationProviderBridge.TryReserve(actualStore, name, out var issued) => issued!,
            _ => throw new PlatformNotSupportedException("The configured secret store has no qualified physical creation owner.")
        };
    }
}
