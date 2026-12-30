using System.Security.Cryptography;
using System.Text;
using System.Runtime.ExceptionServices;
using Tapal.Platform;

namespace Tapal.App.Services;

internal static class OwnerOnlyFileWriter
{
    public static async Task WriteAllTextAtomicAsync(
        string path,
        string content,
        CancellationToken cancellationToken)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                await WriteAllTextAtomicAsyncWithOwnedBuffers(path, content, cancellationToken, buffers);
                return;
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        try
        {
            await WriteBytesCoreAsync(
                fullPath,
                temporaryPath,
                bytes,
                cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    // Inbox mode admission and the final rename share one short lock. The
    // callbacks are private service bookkeeping only; no UI observer runs here.
    internal static async Task<bool> WriteAllTextAtomicGuardedAsync(
        string path,
        string content,
        CancellationToken cancellationToken,
        object publicationGate,
        Func<bool> canPublish,
        Action beforeMove,
        Action afterMove,
        bool overwrite = true,
        RestoreTemporaryCustody? restoreCustody = null)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        if (buffers is not null)
        {
            try
            {
                return await WriteAllTextAtomicGuardedAsyncWithOwnedBuffers(path, content, cancellationToken, publicationGate, canPublish, beforeMove, afterMove, buffers, overwrite, restoreCustody);
            }
            catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(publicationGate);
        ArgumentNullException.ThrowIfNull(canPublish);
        ArgumentNullException.ThrowIfNull(beforeMove);
        ArgumentNullException.ThrowIfNull(afterMove);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        restoreCustody?.ReserveTemporaryPath(temporaryPath);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        var createdTemporaryFile = false;
        try
        {
            restoreCustody?.ObserveFactoryAttempted();
            var creation = await CreatePrivateTemporaryFileAsync(temporaryPath, cancellationToken,
                () => { createdTemporaryFile = true; restoreCustody?.ObserveCreated(); }).ConfigureAwait(false);
            await using (var streamOwner = creation)
            {
                var stream = streamOwner.Actual;
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (publicationGate)
            {
                if (!canPublish()) return false;
                beforeMove();
                File.Move(temporaryPath, fullPath, overwrite);
                createdTemporaryFile = false; restoreCustody?.ObservePathGone();
                afterMove();
                return true;
            }
        }
        catch (Exception body) when (restoreCustody is not null)
        { restoreCustody.RecordBody(body); throw; }
        finally
        {
            if (restoreCustody is not null) RetireRestoreGuardedWrite(bytes, null, temporaryPath, createdTemporaryFile, restoreCustody);
            else
            {
            CryptographicOperations.ZeroMemory(bytes);
            if (createdTemporaryFile)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           System.Security.SecurityException) { }
            }
            }
        }
    }

    // Private target bookkeeping only. The actual target retains this before
    // the writer/native factory; no source, path or observation issues authority.
    internal sealed class RestoreTemporaryCustody(Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        internal string? TemporaryPath { get; private set; }
        internal bool Created { get; private set; }
        internal bool FactoryAttempted { get; private set; }
        internal bool PendingPath { get; private set; }
        internal Exception? FirstBodyFailure { get; private set; }
        internal Exception? FirstRetirementFailure { get; private set; }
        internal void ReserveTemporaryPath(string actual) { TemporaryPath = actual; PendingPath = true; }
        internal void ObserveFactoryAttempted() => FactoryAttempted = true;
        internal void ObserveNeverInvokedFactory() { if (!FactoryAttempted) PendingPath = false; }
        internal void ObserveCreated() { Created = true; PendingPath = true; }
        internal void ObservePathGone() => PendingPath = false;
        internal void RecordBody(Exception error)
        { FirstBodyFailure ??= error; try { recordBody(error); } catch { /* Original A already held. */ } }
        internal void RecordRetirement(Exception error)
        { FirstRetirementFailure ??= error; try { recordRetirement(error); } catch { /* Actual B/path retained. */ } }
    }
    private static void RetireRestoreGuardedWrite(byte[] bytes, ProfileDocumentBufferScope? buffers,
        string actualTemporary, bool created, RestoreTemporaryCustody custody)
    {
        Exception? first = null;
        try { if (buffers is null) CryptographicOperations.ZeroMemory(bytes); else buffers.Clear(bytes); }
        catch (Exception error) { first = error; custody.RecordRetirement(error); }
        // Independent deletion still runs after buffer/native failure. The exact
        // originally exclusive temporary path remains held when deletion fails.
        if (created)
            try { File.Delete(actualTemporary); custody.ObservePathGone(); }
            catch (Exception error) { first ??= error; custody.RecordRetirement(error); }
        if (first is not null && custody.FirstBodyFailure is null) ExceptionDispatchInfo.Capture(first).Throw();
    }

    public static Task WriteAllBytesAtomicAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken) =>
        WriteAtomicAsync(path, (stream, token) => stream.WriteAsync(content, token).AsTask(), cancellationToken);

    public static Task WriteAllBytesAtomicCreateNewAsync(
        string path,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken) =>
        WriteAtomicAsync(path, (stream, token) => stream.WriteAsync(content, token).AsTask(),
            cancellationToken, overwrite: false);

    internal static async Task<string?> BackupDamagedFileBeforeResetAsync(
        string path,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            return null;
        }

        var info = new FileInfo(fullPath);
        if (info.LinkTarget is not null ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new InvalidDataException("A damaged settings file cannot be backed up from a directory or symbolic link.");
        }

        const int maximumBackupBytes = 4 * 1024 * 1024;
        if (info.Length > maximumBackupBytes)
        {
            throw new InvalidDataException("The damaged settings file exceeds the pre-reset backup size limit.");
        }

        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidDataException("Target directory is required.");
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = Path.GetFileName(fullPath);
        }

        var backupPath = Path.Combine(
            directory,
            $"{stem}-damaged-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.bak");

        byte[] bytes;
        await using (var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 4096, useAsync: true))
        {
            var length = checked((int)source.Length);
            bytes = new byte[length];
            var read = 0;
            while (read < length)
            {
                var step = await source.ReadAsync(bytes.AsMemory(read, length - read), cancellationToken);
                if (step == 0)
                {
                    break;
                }
                read += step;
            }

            if (read != length)
            {
                bytes = bytes[..read];
            }
        }

        try
        {
            await WriteAllBytesAtomicCreateNewAsync(backupPath, bytes, cancellationToken);
            return backupPath;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static Task WriteAtomicAsync(
        string path,
        Func<Stream, CancellationToken, Task> writeContent,
        CancellationToken cancellationToken,
        bool overwrite = true,
        Func<bool>? canPublish = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeContent);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        return WriteContentCoreAsync(fullPath, temporaryPath, writeContent, cancellationToken,
            overwrite, canPublish);
    }

    internal static Task<bool> WriteAtomicGuardedAsync(
        string path,
        Func<Stream, CancellationToken, Task> writeContent,
        CancellationToken cancellationToken,
        object publicationGate,
        Func<bool> canPublish,
        Action? beforeMove = null,
        Action? afterMove = null,
        bool overwrite = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(writeContent);
        ArgumentNullException.ThrowIfNull(publicationGate);
        ArgumentNullException.ThrowIfNull(canPublish);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        return WriteContentGuardedCoreAsync(fullPath, temporaryPath, writeContent, cancellationToken,
            publicationGate, canPublish, beforeMove, afterMove, overwrite);
    }

    private static Task WriteBytesCoreAsync(
        string fullPath,
        string temporaryPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken) =>
        WriteContentCoreAsync(fullPath, temporaryPath,
            (stream, token) => stream.WriteAsync(content, token).AsTask(), cancellationToken);

    private static async Task WriteContentCoreAsync(
        string fullPath,
        string temporaryPath,
        Func<Stream, CancellationToken, Task> writeContent,
        CancellationToken cancellationToken,
        bool overwrite = true,
        Func<bool>? canPublish = null)
    {
        var createdTemporaryFile = false;
        try
        {
            var creation = await CreatePrivateTemporaryFileAsync(temporaryPath, cancellationToken,
                () => createdTemporaryFile = true).ConfigureAwait(false);
            await using (var streamOwner = creation)
            {
                var stream = streamOwner.Actual;
                try
                {
                    await writeContent(stream, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (canPublish is not null && !canPublish())
                throw new InvalidOperationException("The private export source changed before publication.");
            // The temporary file was restricted before content was written. Renaming it
            // within this directory preserves its mode; do not add a fallible step after publication.
            File.Move(temporaryPath, fullPath, overwrite);
            createdTemporaryFile = false;
        }
        finally
        {
            if (createdTemporaryFile)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           System.Security.SecurityException)
                {
                }
            }
        }
    }

    private static async Task<bool> WriteContentGuardedCoreAsync(
        string fullPath,
        string temporaryPath,
        Func<Stream, CancellationToken, Task> writeContent,
        CancellationToken cancellationToken,
        object publicationGate,
        Func<bool> canPublish,
        Action? beforeMove,
        Action? afterMove,
        bool overwrite)
    {
        var createdTemporaryFile = false;
        try
        {
            var creation = await CreatePrivateTemporaryFileAsync(temporaryPath, cancellationToken,
                () => createdTemporaryFile = true).ConfigureAwait(false);
            await using (var streamOwner = creation)
            {
                var stream = streamOwner.Actual;
                try
                {
                    await writeContent(stream, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (publicationGate)
            {
                if (!canPublish())
                {
                    return false;
                }

                beforeMove?.Invoke();
                File.Move(temporaryPath, fullPath, overwrite);
                createdTemporaryFile = false;
                afterMove?.Invoke();
                return true;
            }
        }
        finally
        {
            if (createdTemporaryFile)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           System.Security.SecurityException)
                {
                }
            }
        }
    }

    private static async Task<ProfileDocumentPhysicalScope<FileStream>> CreatePrivateTemporaryFileAsync(
        string path, CancellationToken token, Action recordCreated)
    {
        var loan = Tapal.Data.Store.ProfileMutationDomain.CurrentPhysicalResources;
        if (OperatingSystem.IsWindows() && loan is not null)
        {
            var actual = await WindowsOwnerOnlyTemporaryFile.CreateOwnedAsync(path,
                loan.Retain, resource => new ValueTask(loan.RetireAsync(resource)), token, recordCreated).ConfigureAwait(false);
            return ProfileDocumentPhysicalScope<FileStream>.FromAlreadyRetained(actual, loan);
        }
        var created = false;
        try { return CreatePrivateTemporaryFile(path, ref created); }
        finally { if (created) recordCreated(); }
    }

    private static ProfileDocumentPhysicalScope<FileStream> CreatePrivateTemporaryFile(string path, ref bool createdTemporaryFile)
    {
        if (OperatingSystem.IsWindows())
        {
            var created = false;
            try
            {
                return ProfileDocumentPhysicalScope<FileStream>.Acquire(() =>
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException("A Windows owner-only temporary file requires Windows.");
                    return WindowsOwnerOnlyTemporaryFile.Create(path, ref created);
                });
            }
            finally { createdTemporaryFile = created; }
        }

        var streamOwner = ProfileDocumentPhysicalScope<FileStream>.Acquire(() => new FileStream(
            path,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 16 * 1024,
            FileOptions.Asynchronous | FileOptions.WriteThrough));
        createdTemporaryFile = true;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return streamOwner;
        }
        catch (Exception body)
        {
            streamOwner.RecordBodyFailure(body);
            streamOwner.Dispose();
            throw;
        }
    }
    private static async Task WriteAllTextAtomicAsyncWithOwnedBuffers(
        string path, string content, CancellationToken cancellationToken, ProfileDocumentBufferScope buffers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = buffers.Produce(() => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
        try
        {
            await WriteBytesCoreAsync(
                fullPath,
                temporaryPath,
                bytes,
                cancellationToken);
        }
        catch (Exception body) { buffers.RecordBodyFailure(body); throw; }
        finally
        {
            buffers.Clear(bytes);
        }
    }

    private static async Task<bool> WriteAllTextAtomicGuardedAsyncWithOwnedBuffers(
        string path, string content, CancellationToken cancellationToken, object publicationGate,
        Func<bool> canPublish, Action beforeMove, Action afterMove, ProfileDocumentBufferScope buffers,
        bool overwrite = true, RestoreTemporaryCustody? restoreCustody = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(publicationGate);
        ArgumentNullException.ThrowIfNull(canPublish);
        ArgumentNullException.ThrowIfNull(beforeMove);
        ArgumentNullException.ThrowIfNull(afterMove);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath) ??
            throw new InvalidOperationException("The private export path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        restoreCustody?.ReserveTemporaryPath(temporaryPath);
        var bytes = buffers.Produce(() => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));
        var createdTemporaryFile = false;
        try
        {
            restoreCustody?.ObserveFactoryAttempted();
            var creation = await CreatePrivateTemporaryFileAsync(temporaryPath, cancellationToken,
                () => { createdTemporaryFile = true; restoreCustody?.ObserveCreated(); }).ConfigureAwait(false);
            await using (var streamOwner = creation)
            {
                var stream = streamOwner.Actual;
                try
                {
                    await stream.WriteAsync(bytes, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }
                catch (Exception body) { streamOwner.RecordBodyFailure(body); throw; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            lock (publicationGate)
            {
                if (!canPublish()) return false;
                beforeMove();
                File.Move(temporaryPath, fullPath, overwrite);
                createdTemporaryFile = false; restoreCustody?.ObservePathGone();
                afterMove();
                return true;
            }
        }
        catch (Exception body) { restoreCustody?.RecordBody(body); buffers.RecordBodyFailure(body); throw; }
        finally
        {
            if (restoreCustody is not null) RetireRestoreGuardedWrite(bytes, buffers, temporaryPath, createdTemporaryFile, restoreCustody);
            else
            {
            buffers.Clear(bytes);
            if (createdTemporaryFile)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                           System.Security.SecurityException) { }
            }
            }
        }
    }

}
