using System.Security.Cryptography;

namespace Tapal.Providers.Graph;

/// <summary>
/// Optional raw-content capability. No summary/attachment JSON or MIME projection
/// is required. A future publisher must admit its fetch ticket before this call.
/// Existing IGraphMailClient implementations and callers are unchanged.
/// </summary>
public interface IGraphRawMimeClient
{
    Task<GraphRawMimeContent> GetRawMimeAsync(GraphAccountSettings settings, string accessToken,
        string messageId, CancellationToken cancellationToken);
}

/// <summary>
/// Owns one successful Graph /$value response. RawMime is borrowed until Dispose;
/// finish all asynchronous consumers before disposal. Single-consumer and not
/// thread-safe. This is response content, not a claim of SMTP-wire identity,
/// current remote revision, successful MIME parsing or local write authority.
/// </summary>
public sealed class GraphRawMimeContent : IDisposable
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    private readonly byte[] bytes;
    private bool disposed;

    internal GraphRawMimeContent(string requestedMessageId, byte[] bytes)
    {
        RequestedMessageId = requestedMessageId;
        this.bytes = bytes;
    }

    /// <summary>The exact requested route ID; the byte response does not attest it independently.</summary>
    public string RequestedMessageId { get; }

    public ReadOnlyMemory<byte> RawMime
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return bytes; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(bytes);
    }
}
