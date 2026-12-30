using System.Security.Cryptography;
using System.Runtime.ExceptionServices;
using System.Text;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    internal async Task<long> CopyLocalArchiveAssetAsync(string storageKey, Stream destination, int maximumBytes,
        SqliteLocalMailStore.LocalArchiveReadOwner admission, CancellationToken token)
    {
        admission.RequireBlob(this);
        if (storageKey.Length is < 1 or > 16384 || Encoding.UTF8.GetByteCount(storageKey) > 16384 ||
            blobRoot.Length is < 1 or > 32760 || encryptionKeyName.Length is < 1 or > 16384) throw new InvalidDataException("The local archive blob reference is invalid.");
        // Two full supported namespace graphs, including path/string overlap,
        // native names, pins, Windows final-path storage and producer controls.
        admission.ReserveOwnership(checked(2L * (2048L * 4097L +
            8L * (blobRoot.Length + storageKey.Length) + 65536L + 262144L)), 2 * (64 * 4097 + 128));
        var actual = new LocalArchiveBlobRead(this, admission, destination, maximumBytes);
        admission.Physical.Retain(actual);
        Exception? first = null; long count = 0;
        try { count = await actual.RunAsync(storageKey, token).ConfigureAwait(false); }
        catch (Exception failure) { first = failure; admission.RecordBody(failure); }
        try { await admission.Physical.RetireAsync(actual).ConfigureAwait(false); }
        catch (Exception failure) { first ??= failure; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        admission.RequireRetirement(); return count;
    }

    private sealed class LocalArchiveBlobRead : IAsyncDisposable
    {
        private readonly AttachmentBlobStore store;
        private readonly SqliteLocalMailStore.LocalArchiveReadOwner admission;
        private readonly Stream destination;
        private readonly int maximumBytes;
        private readonly ProfileManagedBlobSourceRead?[] sources = new ProfileManagedBlobSourceRead?[2];
        private readonly Task<ArchiveCopiedLength?>?[] sourceProducers = new Task<ArchiveCopiedLength?>?[2];
        private readonly object gate = new();
        private static readonly AsyncLocal<LocalArchiveBlobRead?> current = new();
        private ProfileSecretRead.MutableKeyReceiver? keyReceiver;
        private byte[]? decodedKey;
        private Task<long>? producer;
        private Task? close;
        internal LocalArchiveBlobRead(AttachmentBlobStore store, SqliteLocalMailStore.LocalArchiveReadOwner admission,
            Stream destination, int maximumBytes)
        { this.store = store; this.admission = admission; this.destination = destination; this.maximumBytes = maximumBytes; }
        internal Task<long> RunAsync(string key, CancellationToken token)
        {
            TaskCompletionSource start;
            lock (gate)
            {
                if (producer is not null || close is not null) throw new InvalidOperationException("The local archive blob reader is already issued.");
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = ProduceAsync(start.Task, key, token);
            }
            start.TrySetResult(); return producer;
        }
        private async Task<long> ProduceAsync(Task start, string key, CancellationToken token)
        {
            await start.ConfigureAwait(false); var previous = current.Value; current.Value = this;
            try
            {
                admission.RequireBlob(store);
                var root = Path.GetFullPath(store.blobRoot);
                var candidates = ExistingBlobCandidates(root, key);
                for (var i = 0; i < candidates.Length; ++i)
                {
                    sources[i] = ProfileManagedBlobSourceRead.Reserve(root, candidates[i], admission.RecordBody, admission.RecordRetirement);
                    admission.Physical.Retain(sources[i]!); // Memory reservation, before rooted native read.
                }
                sourceProducers[0] = sources[0]!.RunExistingReadAsync<ArchiveCopiedLength>(async (file, cancellation) =>
                {
                    if (sources[1] is { } alternate)
                    {
                        sourceProducers[1] = alternate.RunExistingReadAsync<ArchiveCopiedLength>(
                            static (_, _) => Task.FromResult(new ArchiveCopiedLength(0)), cancellation);
                        if (await sourceProducers[1]!.ConfigureAwait(false) is not null)
                            throw new InvalidOperationException("The blob key resolves to multiple files.");
                    }
                    return new(await CopyActualAsync(file, key, cancellation).ConfigureAwait(false));
                }, token);
                var result = await sourceProducers[0]!.ConfigureAwait(false);
                if (result is null && sources[1] is { } fallback && sourceProducers[1] is null)
                {
                    sourceProducers[1] = fallback.RunExistingReadAsync<ArchiveCopiedLength>(async (file, cancellation) =>
                        new(await CopyActualAsync(file, key, cancellation).ConfigureAwait(false)), token);
                    result = await sourceProducers[1]!.ConfigureAwait(false);
                }
                return result?.Length ?? throw new FileNotFoundException("The original local archive blob is unavailable.");
            }
            catch (Exception failure) { admission.RecordBody(failure); throw; }
            finally { current.Value = previous; }
        }
        private async Task<long> CopyActualAsync(FileStream input, string storageKey, CancellationToken token)
        {
            admission.RequireBlob(store);
            admission.ReserveOwnership(checked(65537L + 8L + 8192L + 8L * storageKey.Length), 128);
            if (!store.encryptAtRest) return await CopySelectedPlaintextAsync(input, destination, maximumBytes, token).ConfigureAwait(false);
            var prefix = new byte[8];
            var encrypted = false;
            try
            {
                var filled = 0;
                while (filled < prefix.Length)
                {
                    var read = await input.ReadAsync(prefix.AsMemory(filled), token).ConfigureAwait(false);
                    if (read == 0) break; filled += read;
                }
                input.Position = 0;
                encrypted = filled == prefix.Length && AuthenticatedBlobFileCodec.HasRecognizedMagic(prefix);
            }
            finally { CryptographicOperations.ZeroMemory(prefix); }
            if (!encrypted) return await CopySelectedPlaintextAsync(input, destination, maximumBytes, token).ConfigureAwait(false);
            var actualStore = store.secretStore ?? throw new InvalidOperationException("The existing mailbox blob key is unavailable.");
            var inputBudget = admission.ReserveKeyBudget(actualStore, store.encryptionKeyName);
            admission.ReserveOwnership(16384, 256);
            keyReceiver = new(actualStore, store.encryptionKeyName, inputBudget, admission.Physical,
                admission.ReserveOwnership, admission.RecordBody, admission.RecordRetirement, 1048576);
            await keyReceiver.ProduceAsync(token).ConfigureAwait(false);
            var encodedBytes = keyReceiver.Bytes;
            DecodeExistingProfileBlobKey(encodedBytes, ref decodedKey, admission.ReserveOwnership);
            return await AuthenticatedBlobFileCodec.CopyAuthenticatedToAsync(input, destination, decodedKey,
                AttachmentBlobStore.BindingForStorageKey(storageKey), maximumBytes, token,
                admission.ReserveOwnership, admission.Physical).ConfigureAwait(false);
        }
        public ValueTask DisposeAsync()
        {
            if (ReferenceEquals(current.Value, this) && producer is { IsCompleted: false })
                throw new InvalidOperationException("The local archive blob producer cannot join itself.");
            TaskCompletionSource start;
            lock (gate)
            {
                if (close is not null) return new(close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); close = CloseAsync(start.Task);
            }
            start.TrySetResult(); return new(close);
        }
        private async Task CloseAsync(Task start)
        {
            await start.ConfigureAwait(false);
            Exception? first = null;
            if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch (Exception) { }
            for (var i = sources.Length - 1; i >= 0; --i)
                if (sources[i] is { } source)
                    try { await admission.Physical.RetireAsync(source).ConfigureAwait(false); }
                    catch (Exception failure) { first ??= failure; }
            try
            {
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                admission.RequireRetirement();
                if (keyReceiver is { } key) await key.DisposeAsync().ConfigureAwait(false);
                if (decodedKey is { } bytes) CryptographicOperations.ZeroMemory(bytes);
                decodedKey = null; keyReceiver = null; producer = null;
                Array.Clear(sources); Array.Clear(sourceProducers);
            }
            catch (Exception failure) { admission.RecordRetirement(failure); throw; }
        }
        private sealed record ArchiveCopiedLength(long Length);
    }

    /// <summary>
    /// Streams one already-authorized selected raw key into an unpublished
    /// destination. No migration, key creation, or pathname retry occurs.
    /// </summary>
    internal async Task<long> CopySelectedOriginalRawMimeAsync(
        string storageKey,
        Stream unpublishedDestination,
        int maximumPlaintextBytes,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        ArgumentNullException.ThrowIfNull(unpublishedDestination);
        if (!unpublishedDestination.CanWrite)
            throw new ArgumentException("The selected-original destination is not writable.",
                nameof(unpublishedDestination));
        ArgumentOutOfRangeException.ThrowIfNegative(maximumPlaintextBytes);
        cancellationToken.ThrowIfCancellationRequested();

        string path;
        try
        {
            path = ResolveStorageKey(storageKey);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException("The selected raw source reference is invalid.", exception);
        }

        FileStream input;
        try
        {
            input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException("The selected raw source is unavailable.", exception);
        }

        await using (input)
        {
            if (!encryptAtRest)
                return await CopySelectedPlaintextAsync(
                    input, unpublishedDestination, maximumPlaintextBytes, cancellationToken);

            var prefix = new byte[8];
            try
            {
                var filled = 0;
                while (filled < prefix.Length)
                {
                    var read = await input.ReadAsync(prefix.AsMemory(filled), cancellationToken);
                    if (read == 0) break;
                    filled += read;
                }
                input.Position = 0;
                if (filled != prefix.Length ||
                    !AuthenticatedBlobFileCodec.HasRecognizedMagic(prefix))
                {
                    // Pre-encryption raw files remain readable without writing a
                    // replacement or creating the store's encryption key.
                    return await CopySelectedPlaintextAsync(
                        input, unpublishedDestination, maximumPlaintextBytes, cancellationToken);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prefix);
            }

            var key = await ReadEncryptionKeyAsync(createIfMissing: false, cancellationToken);
            try
            {
                return await AuthenticatedBlobFileCodec.CopyAuthenticatedToAsync(
                    input, unpublishedDestination, key, BindingForStorageKey(storageKey),
                    maximumPlaintextBytes, cancellationToken);
            }
            catch (Exception exception) when (exception is CryptographicException or NotSupportedException)
            {
                throw new IOException("The selected raw source could not be authenticated.", exception);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
    }

    private static async Task<long> CopySelectedPlaintextAsync(
        FileStream input,
        Stream destination,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var expectedLength = input.Length;
        if (expectedLength > maximumBytes)
            throw new InvalidDataException("The selected raw source exceeds the recovery limit.");

        var buffer = new byte[64 * 1024];
        var trailingByte = new byte[1];
        try
        {
            long copied = 0;
            while (copied < expectedLength)
            {
                var count = (int)Math.Min(buffer.Length, expectedLength - copied);
                await input.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                copied += count;
                CryptographicOperations.ZeroMemory(buffer.AsSpan(0, count));
            }

            if (await input.ReadAsync(trailingByte.AsMemory(), cancellationToken) != 0)
                throw new InvalidDataException("The selected raw source changed length while being read.");
            return copied;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            CryptographicOperations.ZeroMemory(trailingByte);
        }
    }
}
