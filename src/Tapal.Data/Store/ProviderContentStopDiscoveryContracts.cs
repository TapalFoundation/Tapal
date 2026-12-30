namespace Tapal.Data.Store;

/// <summary>
/// Discovery observes retained Stop operation headers for one live account
/// incarnation. Complete means this page was read, not that any Stop settled.
/// No result or cursor grants an effect or retry capability.
/// </summary>
public enum ProviderContentStopDiscoveryReadKind
{
    Complete, Held, KeyUnavailable, Malformed
}

/// <summary>
/// An exact-scope position in the canonical (created time, operation ID) order.
/// It contains no fetch token and cannot be used as a Stop effect capability.
/// </summary>
public sealed record ProviderContentStopDiscoveryCursor(
    string AccountId, string AccountIncarnationId, DateTimeOffset CreatedAtUtc,
    Guid OperationId);

/// <summary>
/// A retained operation header only. Read the exact operation receipt to
/// inspect its ticket states; this header says nothing about settlement.
/// </summary>
public sealed record ProviderContentStopDiscoveredOperation(
    Guid OperationId, DateTimeOffset CreatedAtUtc, DateTimeOffset ReadyAtUtc,
    int TotalTickets);

public sealed class ProviderContentStopDiscoveryPage
{
    internal ProviderContentStopDiscoveryPage(string accountId, string accountIncarnationId,
        ProviderContentStopDiscoveredOperation[] operations, bool hasMore)
    {
        AccountId = accountId;
        AccountIncarnationId = accountIncarnationId;
        Operations = Array.AsReadOnly((ProviderContentStopDiscoveredOperation[])operations.Clone());
        HasMore = hasMore;
        NextCursor = hasMore
            ? new ProviderContentStopDiscoveryCursor(accountId, accountIncarnationId,
                operations[^1].CreatedAtUtc, operations[^1].OperationId)
            : null;
    }

    public string AccountId { get; }
    public string AccountIncarnationId { get; }
    public IReadOnlyList<ProviderContentStopDiscoveredOperation> Operations { get; }
    public bool HasMore { get; }
    public ProviderContentStopDiscoveryCursor? NextCursor { get; }
}

/// <summary>
/// Held includes absent/unverified schema, unavailable database, or a missing
/// exact live account incarnation. Malformed returns no partial page.
/// </summary>
public sealed record ProviderContentStopDiscoveryReadResult(
    ProviderContentStopDiscoveryReadKind Kind,
    ProviderContentStopDiscoveryPage? Page = null);

public interface IProviderContentStopOperationDiscovery
{
    Task<ProviderContentStopDiscoveryReadResult> DiscoverProviderContentStopOperationsAsync(
        string accountId, string accountIncarnationId,
        ProviderContentStopDiscoveryCursor? cursor, int limit,
        CancellationToken cancellationToken);
}
