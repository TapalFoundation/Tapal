namespace Tapal.Core.Domain;

public sealed class ProviderMessageIdentityChangedException : InvalidOperationException
{
    public ProviderMessageIdentityChangedException(string providerId, string providerDisplayName)
        : base($"{providerDisplayName} changed the mailbox message identity. Tapal stopped this action before modifying a different message.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        ProviderId = providerId;
    }

    public string ProviderId { get; }
}
