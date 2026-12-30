using System.Security.Cryptography;

namespace Tapal.Providers.Gmail;

/// <summary>
/// Optional single-response raw-content capability. Admit the provider fetch
/// ticket before calling; this transport capability creates no local authority.
/// Existing full-message and operation-replay callers remain separate.
/// </summary>
public interface IGmailRawMimeClient
{
    Task<GmailRawMimeContent> GetRawMimeAsync(GmailAccountSettings settings, string accessToken,
        string messageId, CancellationToken cancellationToken);
}

/// <summary>
/// Owns the decoded raw bytes of one Gmail format=raw response with an exact
/// matching returned ID. RawMime is borrowed until Dispose; await all consumers
/// first. Single-consumer, not thread-safe. No SMTP-wire or remote-revision proof.
/// </summary>
public sealed class GmailRawMimeContent : IDisposable
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    private readonly byte[] bytes;
    private bool disposed;

    internal GmailRawMimeContent(string requestedMessageId, byte[] bytes)
    {
        RequestedMessageId = requestedMessageId;
        this.bytes = bytes;
    }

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
