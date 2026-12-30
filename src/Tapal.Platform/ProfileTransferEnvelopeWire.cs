using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal static class ProfileTransferEnvelopeWire
{
    internal const int HeaderBytes = 88, TagBytes = 16, RecordBytes = 24, FinalBytes = 88;
    internal static ReadOnlySpan<byte> Purpose => "com.tapal.profile-transfer.envelope.v1\0"u8;
    internal static byte[] Header(ProfileTransferManifest manifest, int manifestLength)
    {
        var totals = ProfileTransferManifestCodec.Totals(manifest);
        var bytes = new byte[HeaderBytes];
        "TPTX0001"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), 1); // envelope version
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(12), 1); // AES256GCM / HKDF-SHA256
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), ProfileTransferEnvelopeLimits.PlaintextChunkBytes);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), manifestLength);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(24), manifest.Items.Count);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(28), totals.Chunks);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), totals.Bytes);
        RandomNumberGenerator.Fill(bytes.AsSpan(40, 16)); // bundle ID is data, not a profile ID
        RandomNumberGenerator.Fill(bytes.AsSpan(56, 32)); // fresh 256-bit per-envelope derivation salt
        ValidateHeader(bytes);
        return bytes;
    }
    internal static (int ManifestBytes, int Items, int Chunks, long PlainBytes, long EncodedBytes) ValidateHeader(byte[] header)
    {
        if (header.Length != HeaderBytes || !header.AsSpan(0, 8).SequenceEqual("TPTX0001"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8)) != 1 ||
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12)) != 1 ||
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16)) != ProfileTransferEnvelopeLimits.PlaintextChunkBytes)
            throw new InvalidDataException("Unknown transfer envelope purpose, version or algorithm.");
        var manifestBytes = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20));
        var items = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(24));
        var chunks = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(28));
        var plain = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(32));
        if (manifestBytes is < 1 or > ProfileTransferEnvelopeLimits.MaximumManifestBytes ||
            items is < 1 or > ProfileTransferEnvelopeLimits.MaximumItems ||
            chunks is < 1 or > ProfileTransferEnvelopeLimits.MaximumChunks ||
            plain is < 1 or > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
            throw new InvalidDataException("The complete transfer envelope exceeds its finite bounds.");
        var encoded = checked((long)HeaderBytes + TagBytes + manifestBytes + TagBytes +
            (long)chunks * (RecordBytes + TagBytes) + plain + FinalBytes + TagBytes);
        if (encoded > ProfileTransferEnvelopeLimits.MaximumBundleBytes)
            throw new InvalidDataException("The complete encrypted bundle exceeds 64 GiB including framing.");
        return (manifestBytes, items, chunks, plain, encoded);
    }
    internal static byte[] DeriveOwnedEnvelopeKey(byte[] dedicatedUserKey, byte[] header)
    {
        // Standard HKDF-SHA256. A fresh random salt separates envelope keys; full header and
        // purpose form info. This is not a password KDF: user input must be a random 256-bit key.
        var info = new byte[Purpose.Length + HeaderBytes];
        var output = new byte[32];
        try
        {
            Purpose.CopyTo(info); header.CopyTo(info, Purpose.Length);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, dedicatedUserKey.AsSpan(), output.AsSpan(),
                header.AsSpan(56, 32), info.AsSpan());
            var result = output; output = null!; return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(info);
            if (output is not null) CryptographicOperations.ZeroMemory(output);
        }
    }

    internal static byte[] Aad(byte[] header, ReadOnlySpan<byte> manifestHash, ReadOnlySpan<byte> record)
    {
        var result = new byte[Purpose.Length + header.Length + manifestHash.Length + record.Length];
        var p = 0; Purpose.CopyTo(result); p += Purpose.Length;
        header.CopyTo(result, p); p += header.Length;
        manifestHash.CopyTo(result.AsSpan(p)); p += manifestHash.Length;
        record.CopyTo(result.AsSpan(p));
        return result;
    }
    internal static byte[] Nonce(int domain, long ordinal)
    {
        var result = new byte[12];
        BinaryPrimitives.WriteInt32BigEndian(result, domain);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(4), ordinal);
        return result;
    }
    internal static byte[] Record(int ordinal, int item, long offset, int length, bool last)
    {
        var result = new byte[RecordBytes];
        BinaryPrimitives.WriteInt32BigEndian(result, ordinal);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), item);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(8), offset);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(16), length);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(20), last ? 1 : 0);
        return result;
    }
    internal static byte[] Final(ProfileTransferManifest manifest, byte[] manifestHash, byte[] transcriptHash)
    {
        var totals = ProfileTransferManifestCodec.Totals(manifest);
        var result = new byte[FinalBytes]; "TPEND001"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(8), manifest.Items.Count);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), totals.Chunks);
        BinaryPrimitives.WriteInt64BigEndian(result.AsSpan(16), totals.Bytes);
        manifestHash.CopyTo(result, 24); transcriptHash.CopyTo(result, 56);
        return result;
    }
    internal static FileStream CreatePrivateStage()
    {
        // Generated local staging name is never supplied by an envelope item/path.
        // DeleteOnClose is logical removal, not a promise of physical disk erasure.
        var path = Path.Combine(Path.GetTempPath(), "tapal-transfer-stage-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) return ProfileTransferPrivateWindowsStage.Create(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            BufferSize = 4096, Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
        FileStream? candidate = null; Exception? first = null;
        try
        {
            candidate = new FileStream(path, options);
            if (File.GetUnixFileMode(candidate.SafeFileHandle) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
                throw new IOException("Private staging permissions could not be verified.");
            File.Delete(path); // Unix descriptor remains retained; no named plaintext backup entry.
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            if (first is not null)
            { var retiring = candidate; candidate = null; first = Retire(retiring, first); }
        }
        Throw(first);
        return candidate ?? throw new IOException("Private staging was not retained.");
    }

    internal static async Task ReadExactlyAsync(FileStream source, Memory<byte> destination)
    {
        var read = 0;
        while (read < destination.Length)
        {
            var actual = source.ReadAsync(destination[read..], CancellationToken.None);
            var amount = await actual; // admitted physical read is always joined
            if (amount == 0) throw new EndOfStreamException("The complete transfer envelope is truncated.");
            read += amount;
        }
    }
    internal static async Task WriteAsync(FileStream destination, ReadOnlyMemory<byte> bytes)
    { var actual = destination.WriteAsync(bytes, CancellationToken.None); await actual; }
    internal static async Task<Exception?> RetireAsync(IAsyncDisposable? owner, Exception? first)
    {
        if (owner is not null) try { await owner.DisposeAsync(); } catch (Exception error) { first ??= error; }
        return first;
    }
    internal static Exception? Retire(IDisposable? owner, Exception? first)
    { if (owner is not null) try { owner.Dispose(); } catch (Exception error) { first ??= error; } return first; }
    internal static void Throw(Exception? first)
    { if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); }
}
