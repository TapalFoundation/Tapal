using System.Security.Cryptography;

namespace Tapal.Platform;

/// <summary>
/// Immutable v2 binding/publication record. Encoding a fresh binding does not establish
/// ownership, provision storage, authorize a reset, or retire an uncertain native write.
/// </summary>
internal readonly record struct NativeSecretRegistryRecord(
    Guid TargetGeneration,
    Guid PublicationGeneration,
    bool Pending)
{
    internal const int Length = 73;
    private const int PayloadLength = 41;
    private const int TargetOffset = 9;
    private const int PublicationOffset = 25;
    private const int GuidLength = 16;
    private static ReadOnlySpan<byte> Magic => "TPLREG02"u8;

    internal static NativeSecretRegistryRecord Decode(ReadOnlySpan<byte> bytes)
    {
        // Reject v1, trailing bytes, unknown state and truncated records. There is
        // deliberately no fallback, missing-record default or implicit migration.
        if (bytes.Length != Length || !bytes[..Magic.Length].SequenceEqual(Magic) || bytes[8] > 1)
        {
            throw RecoveryFailure();
        }

        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes[..PayloadLength], digest);
        if (!CryptographicOperations.FixedTimeEquals(digest, bytes[PayloadLength..]))
        {
            throw RecoveryFailure();
        }

        // Persist the .NET Guid binary layout used by TryWriteBytes (not textual or
        // network-order UUID encoding); the inverse constructor uses that same layout.
        var target = new Guid(bytes.Slice(TargetOffset, GuidLength));
        var publication = new Guid(bytes.Slice(PublicationOffset, GuidLength));
        RequireGenerations(target, publication);
        return new NativeSecretRegistryRecord(target, publication, bytes[8] == 1);
    }

    internal byte[] Encode()
    {
        // Also reject default(record) and invalid values constructed directly by a caller.
        RequireGenerations(TargetGeneration, PublicationGeneration);
        var bytes = new byte[Length];
        Magic.CopyTo(bytes);
        bytes[8] = Pending ? (byte)1 : (byte)0;
        if (!TargetGeneration.TryWriteBytes(bytes.AsSpan(TargetOffset, GuidLength)) ||
            !PublicationGeneration.TryWriteBytes(bytes.AsSpan(PublicationOffset, GuidLength)))
        {
            throw RecoveryFailure();
        }

        SHA256.HashData(bytes.AsSpan(0, PayloadLength), bytes.AsSpan(PayloadLength));
        return bytes;
    }

    // Pure generation only. The caller must separately establish exclusive authority,
    // explicit reset intent and persistence before any use of this new native target.
    internal static NativeSecretRegistryRecord CreateFreshBinding() =>
        new(NewNonzeroGeneration(), NewNonzeroGeneration(), Pending: false);

    private static Guid NewNonzeroGeneration()
    {
        Guid generation;
        do { generation = Guid.NewGuid(); } while (generation == Guid.Empty);
        return generation;
    }

    private static void RequireGenerations(Guid target, Guid publication)
    {
        if (target == Guid.Empty || publication == Guid.Empty)
        {
            throw RecoveryFailure();
        }
    }

    private static InvalidOperationException RecoveryFailure() =>
        new("Helper registrations require recovery before secure registry access can continue.");
}
