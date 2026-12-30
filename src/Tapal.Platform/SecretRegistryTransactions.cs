namespace Tapal.Platform;

/// <summary>The fixed secret owned by the helper-registration protocol.</summary>
public static class SecretRegistryStorage
{
    public const string Name = "tapal.mcp.clients.v1";
}

/// <summary>
/// Acquires ownership of the helper registry in this provider's backing domain.
/// Implementations must bind ownership and recovery admission to the actual store,
/// exclude reserved-name primitive mutations, and retain ownership until publication
/// has settled or an enforced recovery condition excludes every subsequent owner.
/// A provider with uncertain outstanding publication must deny admission.
/// </summary>
public interface ISecretRegistryTransactionProvider
{
    ValueTask<ISecretRegistryTransaction> AcquireRegistryAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Name-bound registry access. Disposal rejects new work and waits for admitted work
/// before releasing ownership. Cancellation must not detach an admitted publication.
/// Repeated disposal must observe the same completed release. Implementations must
/// serialize operations or explicitly reject concurrent use.
/// </summary>
public interface ISecretRegistryTransaction : IAsyncDisposable
{
    Task<string?> ReadAsync(CancellationToken cancellationToken);

    Task PublishAsync(string value, CancellationToken cancellationToken);
}
