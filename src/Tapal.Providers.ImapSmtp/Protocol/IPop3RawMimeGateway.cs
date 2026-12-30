using System.Security.Cryptography;
using Tapal.Core.Domain;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.Providers.ImapSmtp.Protocol;

/// <summary>
/// Unselected transport capability. A session binds one authenticated connection;
/// it creates no durable source identity, active configuration or publication authority.
/// </summary>
public interface IPop3RawMimeGateway
{
    Task<IPop3RawMimeSession> OpenRawSessionAsync(ImapSmtpAccountSettings settings, string secret,
        Pop3RawSessionLimits limits, CancellationToken cancellationToken);
}

/// <summary>Exact captured configuration spelling; no secret, generation or host canonicalization.</summary>
public sealed record Pop3RawSessionScope(string AccountId, string Host, int Port,
    MailTransportSecurity Security, MailAuthenticationKind AuthenticationKind, string Principal);

/// <summary>Bounds Tapal's admitted/retained data, not MailKit's internal protocol buffering.</summary>
public sealed record Pop3RawSessionLimits(int MaximumMaildropEntries, int MaximumSelectedTargets,
    int MaximumUidlCharacters, int MaximumAggregateUidlCharacters, int MaximumRawBytes, long MaximumSessionRawBytes)
{
    public static Pop3RawSessionLimits Default { get; } = new(10_000, 1_000, 512, 2 * 1024 * 1024,
        64 * 1024 * 1024, 256L * 1024 * 1024);

    public void Validate()
    {
        if (MaximumMaildropEntries is <= 0 or > 10_000 || MaximumSelectedTargets <= 0 ||
            MaximumSelectedTargets > 1_000 || MaximumSelectedTargets > MaximumMaildropEntries ||
            MaximumUidlCharacters is <= 0 or > 512 || MaximumAggregateUidlCharacters is <= 0 or > 2 * 1024 * 1024 ||
            MaximumUidlCharacters > MaximumAggregateUidlCharacters || MaximumRawBytes is <= 0 or > 64 * 1024 * 1024 ||
            MaximumSessionRawBytes < MaximumRawBytes || MaximumSessionRawBytes > 256L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(Pop3RawSessionLimits), "The POP raw session limits are unsupported.");
    }
}

public enum Pop3RawDiscoveryKind { Complete, UidlUnsupported, Invalid, ResourceLimit }

/// <summary>Complete selected tail after all admitted UIDLs were validated; noncomplete results have no targets.</summary>
public sealed record Pop3RawDiscovery(Pop3RawDiscoveryKind Kind, int? MaildropCount,
    IReadOnlyList<Pop3RawTarget> SelectedTargets);

/// <summary>
/// Minted only by its owning session. Index is valid only on that connection;
/// exact UIDL is opaque and is not a MIME Message-ID or a durable admission ticket.
/// </summary>
public sealed class Pop3RawTarget
{
    internal Pop3RawTarget(object owner, Pop3RawSessionScope scope, int index, string uidl)
    { Owner = owner; Scope = scope; Index = index; Uidl = uidl; }
    internal object Owner { get; }
    public Pop3RawSessionScope Scope { get; }
    public int Index { get; }
    public string Uidl { get; }
}

/// <summary>
/// One operation at a time; concurrent operations are rejected. Discovery runs
/// once, and each selected target can be fetched once. An admitted operation failure
/// poisons the session. Dispose requests cancellation and cooperatively awaits
/// its active operation before closing; there is no hard deadline or reconnect.
/// Dispose every returned raw owner independently, even after session disposal.
/// </summary>
public interface IPop3RawMimeSession : IAsyncDisposable
{
    Pop3RawSessionScope Scope { get; }
    Task<Pop3RawDiscovery> DiscoverAsync(CancellationToken cancellationToken);
    Task<Pop3RawMimeContent> FetchRawAsync(Pop3RawTarget target, CancellationToken cancellationToken);
}

/// <summary>
/// Owns the bytes captured from MailKit's returned POP stream. No fresh UIDL wire
/// recheck or SMTP-wire provenance is asserted. RawMime is borrowed until Dispose;
/// await consumers first. Single-consumer and not thread-safe.
/// </summary>
public sealed class Pop3RawMimeContent : IDisposable
{
    private readonly byte[] bytes;
    private bool disposed;
    internal Pop3RawMimeContent(Pop3RawTarget requestedTarget, byte[] bytes)
    { RequestedTarget = requestedTarget; this.bytes = bytes; }
    public Pop3RawTarget RequestedTarget { get; }
    public ReadOnlyMemory<byte> RawMime
    { get { ObjectDisposedException.ThrowIf(disposed, this); return bytes; } }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(bytes);
    }
}
