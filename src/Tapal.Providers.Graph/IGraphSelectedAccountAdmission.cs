using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.Providers.Graph;

/// <summary>Admits Graph sync and queued replay against the selected connection under its account writer.</summary>
public interface IGraphSelectedAccountAdmission
{
    Task<ProviderAccountWriterLease> AcquireSelectedGraphAccountOwnerAsync(
        string accountId, CancellationToken cancellationToken);

    Task<IDisposable> AdmitAndRetainSelectedGraphAccountAsync(
        GraphAccountSettings settings, ProviderAccountWriterLease owner,
        CancellationToken cancellationToken);

    /// <summary>Matches the full saved principal while the first-write queue admission owns its writer.</summary>
    Task RequireExactSelectedGraphQueuePrincipalAsync(
        GraphAccountSettings settings, IQueueCreationIdentityAdmission admission,
        CancellationToken cancellationToken);
}
