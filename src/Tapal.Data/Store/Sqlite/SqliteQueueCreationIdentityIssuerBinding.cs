using Tapal.Core.Contracts;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore : IQueueCreationIdentityIssuerBinding
{
    private IRetainedQueueCreationIdentityIssuer? boundQueueCreationIdentityIssuer;

    public void BindQueueCreationIdentityIssuer(
        IRetainedQueueCreationIdentityIssuer issuer, ProviderAccountWriter writer)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        if (!ReferenceEquals(writer, AccountWriter))
            throw new InvalidOperationException("The queue issuer is not bound to this mail store.");
        var prior = Interlocked.CompareExchange(ref boundQueueCreationIdentityIssuer, issuer, null);
        if (prior is not null && !ReferenceEquals(prior, issuer))
            throw new InvalidOperationException("This mail store already has a different queue issuer.");
    }
}
