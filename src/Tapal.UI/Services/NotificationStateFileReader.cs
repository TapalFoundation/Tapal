using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.App.Services;

internal static class NotificationStateFileReader
{
    // The largest retained notification ledger has 2,048 short records. Leave
    // ample room for historical JSON while bounding allocation before parse.
    private const int MaximumStateFileBytes = 8 * 1024 * 1024;
    private const int ReadBufferBytes = 64 * 1024;
    private const string UnavailableMessage =
        "Private notification state is unavailable. Existing data was retained and notifications are held until storage is repaired.";

    public static async Task<string?> ReadExistingTextAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        if (!ExactEntryPresent(directory, cancellationToken)) return null;
        try
        {
            var directoryAttributes = File.GetAttributes(directory);
            if ((directoryAttributes & FileAttributes.Directory) == 0 ||
                (directoryAttributes & FileAttributes.ReparsePoint) != 0)
                throw Unavailable();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            NotSupportedException or System.Security.SecurityException)
        {
            throw Unavailable();
        }

        if (!ExactEntryPresent(path, cancellationToken)) return null;

        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw Unavailable();
            var text = await ReadBoundedTextAsync(path, cancellationToken);
            return string.IsNullOrWhiteSpace(text) ? throw Unavailable() : text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            NotSupportedException or System.Security.SecurityException)
        {
            throw Unavailable();
        }
    }

    private static Task<string> ReadBoundedTextAsync(string path, CancellationToken cancellationToken)
        => Tapal.Data.Store.ProfileMutationDomain.CurrentPhysicalResources is null
            ? ReadBoundedTextOrdinaryAsync(path, cancellationToken)
            : ReadBoundedTextSelectedAsync(path, cancellationToken);

    private static async Task<string> ReadBoundedTextSelectedAsync(string path, CancellationToken cancellationToken)
    {
        await using var sourceOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
            new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan
            }));
        var source = sourceOwner.Actual;
        try
        {
            if (source.Length > MaximumStateFileBytes) throw Unavailable();
            using var bytesOwner = ProfileDocumentPhysicalScope<SelectedMemoryBuffer>.Acquire(
                static () => new SelectedMemoryBuffer());
            try
            {
                // Retain the real memory owner before its stream/backing array factory.
                bytesOwner.Actual.Create((int)source.Length);
                var bytes = bytesOwner.Actual.Stream;
                using var bufferOwner = ProfileDocumentPhysicalScope<PooledReadBuffer>.Acquire(
                    static () => new PooledReadBuffer());
                try
                {
                    bufferOwner.Actual.Rent(ReadBufferBytes);
                    var readBuffer = bufferOwner.Actual.Bytes;
                    while (true)
                    {
                        var read = await source.ReadAsync(readBuffer.AsMemory(0, ReadBufferBytes), cancellationToken);
                        if (read == 0) break;
                        if (bytes.Length > MaximumStateFileBytes - read) throw Unavailable();
                        bytes.Write(readBuffer, 0, read);
                    }
                    bytes.Position = 0;
                    using var readerOwner = ProfileDocumentPhysicalScope<StreamReader>.Acquire(() =>
                        new StreamReader(bytes, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true));
                    try { return await readerOwner.Actual.ReadToEndAsync(cancellationToken); }
                    catch (Exception body) { readerOwner.RecordBodyFailure(body); throw; }
                }
                catch (Exception body) { bufferOwner.RecordBodyFailure(body); throw; }
            }
            catch (Exception body) { bytesOwner.RecordBodyFailure(body); throw; }
        }
        catch (Exception body) { sourceOwner.RecordBodyFailure(body); throw; }
    }

    private sealed class PooledReadBuffer : IDisposable
    {
        private byte[]? bytes;
        internal byte[] Bytes => bytes ?? throw new InvalidOperationException("The notification read buffer is not rented.");

        internal void Rent(int length)
        {
            if (bytes is not null) throw new InvalidOperationException("The notification read buffer is already rented.");
            bytes = ArrayPool<byte>.Shared.Rent(length);
        }

        public void Dispose()
        {
            if (bytes is not { } actual) return;
            // Retain the actual array if either zero or pool return fails. The
            // genuine surrounding loan keeps that exact cached retirement debt.
            CryptographicOperations.ZeroMemory(actual);
            ArrayPool<byte>.Shared.Return(actual);
            bytes = null;
        }
    }

    private sealed class SelectedMemoryBuffer : IDisposable
    {
        private MemoryStream? stream;
        private byte[]? backingBuffer;
        internal MemoryStream Stream => stream ?? throw new InvalidOperationException("The notification memory stream is not established.");

        internal void Create(int capacity)
        {
            if (stream is not null) throw new InvalidOperationException("The notification memory stream is already established.");
            stream = new MemoryStream(capacity);
        }

        public void Dispose()
        {
            if (stream is not { } actual) return;
            backingBuffer ??= actual.GetBuffer(); // strong reference before zero starts
            CryptographicOperations.ZeroMemory(backingBuffer);
            actual.Dispose(); // a failed zero never closes/releases the actual stream
            stream = null;
            backingBuffer = null;
        }
    }

    private static async Task<string> ReadBoundedTextOrdinaryAsync(
        string path, CancellationToken cancellationToken)
    {
        await using var source = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
        if (source.Length > MaximumStateFileBytes) throw Unavailable();

        using var bytes = new MemoryStream((int)source.Length);
        var readBuffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(readBuffer.AsMemory(0, ReadBufferBytes), cancellationToken);
                if (read == 0) break;
                // Length may grow after the initial check; never write past the
                // same cap, even when another process changes this file.
                if (bytes.Length > MaximumStateFileBytes - read) throw Unavailable();
                bytes.Write(readBuffer, 0, read);
            }

            bytes.Position = 0;
            using var reader = new StreamReader(bytes, Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            return await reader.ReadToEndAsync(cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(readBuffer);
            ArrayPool<byte>.Shared.Return(readBuffer);
            CryptographicOperations.ZeroMemory(bytes.GetBuffer());
        }
    }

    private static bool ExactEntryPresent(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(path);
        if (parent is null)
        {
            try
            {
                // Directory.Exists collapses an inaccessible root to false,
                // which would mistake unavailable storage for first use.
                var isDirectory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                cancellationToken.ThrowIfCancellationRequested();
                return isDirectory;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                NotSupportedException or System.Security.SecurityException)
            {
                throw Unavailable();
            }
        }
        var name = Path.GetFileName(path);
        try
        {
            var exact = false;
            if (Tapal.Data.Store.ProfileMutationDomain.CurrentPhysicalResources is null)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(parent))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entryName = Path.GetFileName(entry);
                    if (!string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // A differently cased entry may resolve through this path on
                    // APFS/Windows. Even when the exact entry also exists on a
                    // case-sensitive volume, ambiguous aliases are held.
                    if (!string.Equals(entryName, name, StringComparison.Ordinal))
                        throw Unavailable();
                    exact = true;
                }
            }
            else
            {
                using var enumerationOwner = ProfileDocumentPhysicalScope<IEnumerator<string>>.Acquire(
                    () => Directory.EnumerateFileSystemEntries(parent).GetEnumerator());
                try
                {
                    while (enumerationOwner.Actual.MoveNext())
                    {
                        var entry = enumerationOwner.Actual.Current;
                        cancellationToken.ThrowIfCancellationRequested();
                        var entryName = Path.GetFileName(entry);
                        if (!string.Equals(entryName, name, StringComparison.OrdinalIgnoreCase))
                            continue;

                        // A differently cased entry may resolve through this path on
                        // APFS/Windows. Even when the exact entry also exists on a
                        // case-sensitive volume, ambiguous aliases are held.
                        if (!string.Equals(entryName, name, StringComparison.Ordinal))
                            throw Unavailable();
                        exact = true;
                    }
                }
                catch (Exception body)
                {
                    enumerationOwner.RecordBodyFailure(body);
                    throw;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return exact;
        }
        catch (DirectoryNotFoundException)
        {
            // An absent parent is first use only if no entry at that parent
            // name exists. A broken directory link or case alias is held.
            if (ExactEntryPresent(parent, cancellationToken)) throw Unavailable();
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            NotSupportedException or System.Security.SecurityException)
        {
            throw Unavailable();
        }
    }

    public static InvalidDataException Unavailable() => new(UnavailableMessage);
}
