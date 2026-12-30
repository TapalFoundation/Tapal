using System.Security.Cryptography;

namespace Tapal.Platform;

/// <summary>
/// Dedicated user transfer/recovery key. This API has no secret-store or profile-key route.
/// A caller must never pass an app encryption key. User handoff and loss policy are separate UI work.
/// </summary>
public sealed class ProfileTransferKey : IDisposable
{
    private readonly object gate = new();
    private byte[]? bytes;
    private ProfileTransferKey(byte[] ownedBytes) => bytes = ownedBytes;
    public static ProfileTransferKey GenerateForUserRecovery()
    {
        var generated = RandomNumberGenerator.GetBytes(32);
        try { var owner = new ProfileTransferKey(generated); generated = null!; return owner; }
        finally { if (generated is not null) CryptographicOperations.ZeroMemory(generated); }
    }
    public static ProfileTransferKey FromExplicitUserRecoveryKey(ReadOnlySpan<byte> borrowedBytes)
    {
        if (borrowedBytes.Length != 32)
            throw new InvalidDataException("A transfer recovery key must contain exactly 256 bits.");
        var copy = borrowedBytes.ToArray();
        try { var owner = new ProfileTransferKey(copy); copy = null!; return owner; }
        finally { if (copy is not null) CryptographicOperations.ZeroMemory(copy); }
    }
    /// <summary>Caller owns this recovery copy and must zero it after explicit user handoff.</summary>
    public byte[] CopyForExplicitUserHandoff() => CopyOwnedBytes();
    internal byte[] CopyOwnedBytes()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(bytes is null, this);
            return bytes!.ToArray();
        }
    }
    public void Dispose()
    {
        lock (gate)
        {
            var retiring = bytes; bytes = null;
            if (retiring is not null) CryptographicOperations.ZeroMemory(retiring);
        }
    }
}
