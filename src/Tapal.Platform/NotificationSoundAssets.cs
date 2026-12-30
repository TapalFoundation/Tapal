using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// Apple local-notification audio assets. The picker owns the supplied stream;
/// this helper reads it once and never reopens an untrusted picker path. Imported
/// files are retained: a pending OS request can still refer to their leaf name.
/// </summary>
public static partial class NotificationSoundAssets
{
    private const int MaximumWaveBytes = 8 * 1024 * 1024;
    private const int HeaderBytes = 44;
    private const string Prefix = "tapal-imported-";
    private static readonly SemaphoreSlim ImportGate = new(1, 1);

    public static string GetAppleLibraryDirectory()
    {
        RequireApple();
        var bytes = new byte[4096];
        var error = OperatingSystem.IsIOS() ? LibraryIos(bytes, bytes.Length) : LibraryMac(bytes, bytes.Length);
        if (error != 0) throw new IOException($"The Apple notification sound library is unavailable ({error}).");
        var terminator = Array.IndexOf(bytes, (byte)0);
        if (terminator < 2 || bytes[0] != (byte)'/')
            throw new IOException("The Apple notification sound library path is invalid.");
        return new UTF8Encoding(false, true).GetString(bytes, 0, terminator);
    }

    public static async Task<NotificationSoundImportResult> ImportWaveAsync(
        Stream source, string appContainerLibraryDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(appContainerLibraryDirectory);
        RequireApple();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var input = await ReadBoundedAsync(source, cancellationToken).ConfigureAwait(false);
            var canonical = CanonicalizeWave(input);
            var digest = SHA256.HashData(canonical);
            var leaf = Prefix + Convert.ToHexStringLower(digest.AsSpan(0, 16)) + ".wav";
            await ImportGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var directory = OpenDirectory(appContainerLibraryDirectory, create: true);
                if (ReadAdmitted(directory, leaf, out var alreadyAdmitted) &&
                    CryptographicOperations.FixedTimeEquals(alreadyAdmitted, canonical))
                    return new NotificationSoundImportResult(true,
                        new NotificationSoundSelection(NotificationSoundMode.Imported, leaf),
                        "The local sound is already retained for Apple notifications.");
                RequireCapacity(directory, canonical.Length);
                try
                {
                    using var capture = UnixOwnedCaptureFile.CreateNew(directory, leaf, canonical.Length, cancellationToken);
                    for (var offset = 0; offset < canonical.Length; offset += UnixOwnedCaptureFile.MaximumWriteBytes)
                        capture.Write(canonical.AsSpan(offset, Math.Min(UnixOwnedCaptureFile.MaximumWriteBytes,
                            canonical.Length - offset)), cancellationToken);
                    capture.Verify(cancellationToken);
                    var readback = new byte[canonical.Length];
                    for (var offset = 0; offset < readback.Length; offset += UnixOwnedCaptureFile.MaximumWriteBytes)
                        capture.ReadExact(offset, readback.AsSpan(offset, Math.Min(UnixOwnedCaptureFile.MaximumWriteBytes,
                            readback.Length - offset)), cancellationToken);
                    if (!CryptographicOperations.FixedTimeEquals(readback, canonical))
                        throw new IOException("The imported sound did not match the admitted bytes.");
                    capture.Flush(cancellationToken);
                }
                catch (UnixOwnedCaptureFile.CaptureException collision) when (collision.Collision)
                {
                    // Only complete matching bytes permit reuse after a racing create.
                    if (!ReadAdmitted(directory, leaf, out var existing) ||
                        !CryptographicOperations.FixedTimeEquals(existing, canonical))
                        throw new IOException("The imported sound name is occupied by different or incomplete bytes.", collision);
                }
                if (!ReadAdmitted(directory, leaf, out var final) ||
                    !CryptographicOperations.FixedTimeEquals(final, canonical))
                    throw new IOException("The imported sound could not be verified after publication.");
                return new NotificationSoundImportResult(true,
                    new NotificationSoundSelection(NotificationSoundMode.Imported, leaf),
                    "The local sound was imported for Apple notifications.");
            }
            finally { ImportGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (SoundInputException error)
        {
            return new NotificationSoundImportResult(false, null, $"Unsupported sound file: {error.Message}");
        }
        catch (SoundCapacityException)
        {
            return new NotificationSoundImportResult(false, null,
                "The retained custom-sound limit is reached (8 sounds or 16 MiB).");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or OperationCanceledException or NotSupportedException or
            DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or InvalidDataException)
        {
            return new NotificationSoundImportResult(false, null,
                "The local sound could not be imported on this device.");
        }
    }

    /// <summary>Checks current bytes and name edge; does not promise future OS playback.</summary>
    public static bool IsAdmittedImportedSound(string assetName, string appContainerLibraryDirectory)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS()) return false;
        if (!IsImportedLeaf(assetName) || string.IsNullOrWhiteSpace(appContainerLibraryDirectory)) return false;
        try
        {
            using var directory = OpenDirectory(appContainerLibraryDirectory, create: false);
            if (!ReadAdmitted(directory, assetName, out var bytes)) return false;
            var canonical = CanonicalizeWave(bytes);
            return CryptographicOperations.FixedTimeEquals(bytes, canonical) &&
                string.Equals(Prefix + Convert.ToHexStringLower(SHA256.HashData(bytes).AsSpan(0, 16)) + ".wav",
                    assetName, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static bool ReadAdmitted(SafeFileHandle directory, string leaf, out byte[] bytes)
    {
        bytes = [];
        var parent = checked((int)directory.DangerousGetHandle());
        var error = OperatingSystem.IsIOS()
            ? OpenImportedIos(parent, leaf, out var fd, out var length)
            : OpenImportedMac(parent, leaf, out fd, out length);
        if (fd < 0) return false;
        using var handle = new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
        if (error != 0 || length is < HeaderBytes or > MaximumWaveBytes) return false;
        using var stream = new FileStream(handle, FileAccess.Read);
        bytes = new byte[checked((int)length)];
        try { stream.ReadExactly(bytes); }
        catch { return false; }
        error = OperatingSystem.IsIOS()
            ? VerifyImportedIos(parent, fd, leaf, length)
            : VerifyImportedMac(parent, fd, leaf, length);
        return error == 0;
    }

    private static void RequireCapacity(SafeFileHandle directory, int incomingBytes)
    {
        var parent = checked((int)directory.DangerousGetHandle());
        var error = OperatingSystem.IsIOS()
            ? CapacityIos(parent, incomingBytes)
            : CapacityMac(parent, incomingBytes);
        if (error == 28) throw new SoundCapacityException();
        if (error != 0) throw new IOException("The retained custom-sound capacity could not be verified.");
    }

    private static SafeFileHandle OpenDirectory(string library, bool create)
    {
        var error = OperatingSystem.IsIOS()
            ? OpenDirectoryIos(library, create ? 1 : 0, out var fd)
            : OpenDirectoryMac(library, create ? 1 : 0, out fd);
        if (error != 0 || fd < 0)
            throw new IOException($"The private Apple notification sound directory is unavailable ({error}).");
        return new SafeFileHandle(new IntPtr(fd), ownsHandle: true);
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream source, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await source.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) return buffer.ToArray();
            if (read > MaximumWaveBytes - buffer.Length)
                throw new SoundInputException("A notification sound must be no larger than 8 MiB.");
            buffer.Write(chunk, 0, read);
        }
    }

    private static byte[] CanonicalizeWave(ReadOnlySpan<byte> input)
    {
        if (input.Length < 44 || input.Length > MaximumWaveBytes || !input[..4].SequenceEqual("RIFF"u8) ||
            !input.Slice(8, 4).SequenceEqual("WAVE"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(4, 4)) != input.Length - 8)
            throw new SoundInputException("The sound must be a complete RIFF/WAVE file.");
        var offset = 12;
        var haveFormat = false;
        var haveData = false;
        ushort channels = 0, bits = 0, alignment = 0;
        uint rate = 0, byteRate = 0;
        ReadOnlySpan<byte> data = default;
        while (offset < input.Length)
        {
            if (input.Length - offset < 8) throw new SoundInputException("The WAVE chunk header is incomplete.");
            var tag = input.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 4, 4));
            offset += 8;
            if (size > input.Length - offset || ((size & 1) != 0 && size == input.Length - offset))
                throw new SoundInputException("The WAVE chunk is incomplete.");
            var chunk = input.Slice(offset, checked((int)size));
            if (tag.SequenceEqual("fmt "u8))
            {
                if (haveFormat || size != 16 || BinaryPrimitives.ReadUInt16LittleEndian(chunk) != 1)
                    throw new SoundInputException("Only one uncompressed PCM format chunk is supported.");
                haveFormat = true;
                channels = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(2, 2));
                rate = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(4, 4));
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(8, 4));
                alignment = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(12, 2));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(14, 2));
            }
            else if (tag.SequenceEqual("data"u8))
            {
                if (haveData) throw new SoundInputException("Multiple sound data chunks are unsupported.");
                haveData = true; data = chunk;
            }
            offset += checked((int)size + (int)(size & 1));
        }
        if (!haveFormat || !haveData || data.IsEmpty || channels is < 1 or > 2 || bits != 16 ||
            rate is not (8000 or 11025 or 16000 or 22050 or 32000 or 44100 or 48000) ||
            alignment != channels * 2 || byteRate != rate * alignment ||
            data.Length % alignment != 0 || (long)data.Length >= (long)rate * alignment * 30 ||
            data.Length > MaximumWaveBytes - HeaderBytes)
            throw new SoundInputException("Use mono/stereo 16-bit PCM WAVE shorter than 30 seconds.");
        var output = new byte[HeaderBytes + data.Length];
        "RIFF"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), checked((uint)(output.Length - 8)));
        "WAVEfmt "u8.CopyTo(output.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(22, 2), channels);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), rate);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(28, 4), byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(32, 2), alignment);
        BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(34, 2), bits);
        "data"u8.CopyTo(output.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(40, 4), checked((uint)data.Length));
        data.CopyTo(output.AsSpan(HeaderBytes));
        return output;
    }

    private static bool IsImportedLeaf(string? value)
    {
        if (value is null || value.Length != 51 || !value.StartsWith(Prefix, StringComparison.Ordinal) ||
            !value.EndsWith(".wav", StringComparison.Ordinal)) return false;
        foreach (var character in value.AsSpan(15, 32))
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }

    private static void RequireApple()
    {
        if (!OperatingSystem.IsIOS() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Imported notification sounds require Apple Library/Sounds.");
    }

    // Only this helper may construct these exceptions. Picker streams and native
    // APIs can throw exceptions with arbitrary private details in their messages.
    private sealed class SoundInputException(string message) : Exception(message) { }
    private sealed class SoundCapacityException : IOException { }

    [DllImport("tapal_source", EntryPoint = "tapal_sound_capacity_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CapacityMac(int parent, long incoming);
    [DllImport("__Internal", EntryPoint = "tapal_sound_capacity_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CapacityIos(int parent, long incoming);

    [DllImport("tapal_source", EntryPoint = "tapal_sound_library_path_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int LibraryMac([Out] byte[] bytes, int capacity);
    [DllImport("__Internal", EntryPoint = "tapal_sound_library_path_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int LibraryIos([Out] byte[] bytes, int capacity);
    [DllImport("tapal_source", EntryPoint = "tapal_sound_open_directory_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenDirectoryMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int create, out int descriptor);
    [DllImport("__Internal", EntryPoint = "tapal_sound_open_directory_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenDirectoryIos([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int create, out int descriptor);
    [DllImport("tapal_source", EntryPoint = "tapal_sound_open_imported_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenImportedMac(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        out int descriptor, out long length);
    [DllImport("__Internal", EntryPoint = "tapal_sound_open_imported_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int OpenImportedIos(int parent, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        out int descriptor, out long length);
    [DllImport("tapal_source", EntryPoint = "tapal_sound_verify_imported_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VerifyImportedMac(int parent, int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        long expectedLength);
    [DllImport("__Internal", EntryPoint = "tapal_sound_verify_imported_v1", CallingConvention = CallingConvention.Cdecl)]
    private static extern int VerifyImportedIos(int parent, int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string leaf,
        long expectedLength);
}
