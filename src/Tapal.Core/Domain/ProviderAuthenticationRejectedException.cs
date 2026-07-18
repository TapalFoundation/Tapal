namespace Tapal.Core.Domain;

public sealed class ProviderAuthenticationRejectedException : InvalidOperationException
{
    public ProviderAuthenticationRejectedException(string providerId, string providerDisplayName)
        : base($"{providerDisplayName} rejected the current sign-in session.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    public string ProviderId { get; }
}
