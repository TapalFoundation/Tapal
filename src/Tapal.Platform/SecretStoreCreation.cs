using System.Collections.Concurrent;

namespace Tapal.Platform;

internal static class SecretStoreCreation
{
    // Key names are deliberately shared across wrapper instances. This fallback
    // does not infer a persistent backend identity or claim cross-process safety.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    internal static async Task<string> GetOrCreateInProcessAsync(
        ISecretStore store,
        string name,
        string candidate,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(candidate);
        var gate = Gates.GetOrAdd(name, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await store.ReadAsync(name, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            await store.SaveAsync(name, candidate, cancellationToken).ConfigureAwait(false);
            return candidate;
        }
        finally
        {
            gate.Release();
        }
    }
}
