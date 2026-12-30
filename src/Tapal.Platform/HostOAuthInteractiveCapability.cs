using Tapal.Core.Contracts;

namespace Tapal.Platform;

/// <summary>
/// The release has no approved mobile OAuth registration or callback route.
/// This host hold must remain effective even when a caller bypasses Bootstrap.
/// </summary>
public sealed class HostOAuthInteractiveCapability : IOAuthInteractiveCapability
{
    public const string MobileUnavailableMessage =
        "Secure Gmail and Microsoft sign-in is unavailable on this mobile build until provider-approved app registration and callback handling are configured. Mobile sign-in was not attempted.";

    public const string MobileProviderAccessUnavailableMessage =
        "Gmail and Microsoft provider access is unavailable on this mobile build until approved app registration and callback handling are configured.";

    public static HostOAuthInteractiveCapability Instance { get; } = new();

    private HostOAuthInteractiveCapability() { }

    public static bool IsMobileUnavailable =>
        OperatingSystem.IsIOS() || OperatingSystem.IsAndroid() || OperatingSystem.IsMacCatalyst();

    public static void RequireProviderAccess(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsMobileUnavailable)
            throw new MobileOAuthProviderUnavailableException();
    }

    public OAuthInteractiveCapability GetAvailability() => IsMobileUnavailable
        ? new OAuthInteractiveCapability(false, MobileUnavailableMessage)
        : new OAuthInteractiveCapability(true, string.Empty);
}

/// <summary>A fixed host hold before reading a saved Gmail or Microsoft bearer token.</summary>
public sealed class MobileOAuthProviderUnavailableException : InvalidOperationException
{
    public MobileOAuthProviderUnavailableException()
        : base(HostOAuthInteractiveCapability.MobileProviderAccessUnavailableMessage)
    {
    }
}
