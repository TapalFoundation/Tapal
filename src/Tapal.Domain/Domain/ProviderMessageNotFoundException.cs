namespace Tapal.Core.Domain;

public sealed class ProviderMessageNotFoundException : InvalidOperationException
{
    public ProviderMessageNotFoundException(string providerId, string providerDisplayName)
        : base($"{providerDisplayName} no longer has the message required by this action.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    public string ProviderId { get; }
}
