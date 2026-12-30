using Tapal.Platform;

namespace Tapal.Providers.OAuth;

/// <summary>
/// Holds mobile interactive sign-in until provider-approved client/return routes
/// and native callback ownership are implemented for the release identity.
/// </summary>
public static class MobileOAuthAdmission
{
    public const string UnavailableMessage = HostOAuthInteractiveCapability.MobileUnavailableMessage;

    public static bool IsUnavailable => HostOAuthInteractiveCapability.IsMobileUnavailable;
}
