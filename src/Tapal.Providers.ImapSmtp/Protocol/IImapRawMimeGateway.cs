using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>
/// Optional raw acquisition for an exact pre-admitted mailbox/UID/UIDVALIDITY.
/// Does not parse MIME or create local publication authority. The existing full
/// message and operation-replay APIs remain separate.
/// </summary>
public interface IImapRawMimeGateway
{
    Task<ImapRawMimeContent> FetchRawMimeAsync(ImapSmtpAccountSettings settings, string secret,
        RemoteMessageLocation expected, CancellationToken cancellationToken);
}

/// <summary>
/// Owns bytes returned by MailKit's UID message stream. The requested mailbox's
/// positive epoch matched before and after acquisition; this is not independent
/// SMTP-wire provenance or proof of subsequent remote freshness. Await consumers
/// before Dispose; RawMime is borrowed, single-consumer and not thread-safe.
/// </summary>
public sealed class ImapRawMimeContent : IDisposable
{
    public const int MaximumRawBytes = 64 * 1024 * 1024;
    private readonly byte[] bytes;
    private bool disposed;

    internal ImapRawMimeContent(RemoteMessageLocation requestedLocation, byte[] bytes)
    {
        RequestedLocation = requestedLocation with { };
        this.bytes = bytes;
    }

    public RemoteMessageLocation RequestedLocation { get; }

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
