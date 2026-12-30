using Tapal.Core.Contracts;

namespace Tapal.Data.Store;

/// <summary>One-time binding from the account configuration issuer to its actual local store.</summary>
public interface IQueueCreationIdentityIssuerBinding
{
    void BindQueueCreationIdentityIssuer(
        IRetainedQueueCreationIdentityIssuer issuer, ProviderAccountWriter writer);
}
