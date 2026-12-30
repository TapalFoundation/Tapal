using Tapal.Core.Domain;

namespace Tapal.Providers.Graph;

public sealed partial class GraphMailSyncService
{
    /// <summary>
    /// Forms an offline queue witness from previously admitted saved settings.
    /// The caller must hold the current account writer and verify local lifetime;
    /// replay still authenticates the selected token before provider effects.
    /// </summary>
    public static QueueCreationIdentity CreateOfflineQueueCreationIdentity(GraphAccountSettings settings) =>
        CanonicalGraphQueueCreationIdentity(settings);
}
