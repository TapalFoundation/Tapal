namespace Tapal.Core.Domain;

public sealed class ProviderDestinationNotFoundException : InvalidOperationException
{
    public ProviderDestinationNotFoundException(
        string providerId,
        string providerDisplayName,
        Exception? innerException = null)
        : base($"{providerDisplayName} no longer has the destination required by this action.", innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    public string ProviderId { get; }
}
