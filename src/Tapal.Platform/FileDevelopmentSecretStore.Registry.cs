using System.Text;

namespace Tapal.Platform;

public sealed partial class FileDevelopmentSecretStore
{
    // The registry's decoded document has the same independent UTF-16 and UTF-8
    // limits as its codec. A UTF-32 document can need four wire bytes per UTF-16
    // code unit, plus its BOM. This is a read ceiling, not a storage promise.
    private const int MaximumRegistryUtf16Units = 1_048_576;
    private const int MaximumRegistryUtf8Bytes = 1_048_576;
    private const int MaximumRegistryWireBytes = 4 * MaximumRegistryUtf16Units + 4;
    private static readonly UTF8Encoding StrictRegistryUtf8 = new(false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Le = new(false, false, true);
    private static readonly UnicodeEncoding StrictRegistryUtf16Be = new(true, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Le = new(false, false, true);
    private static readonly UTF32Encoding StrictRegistryUtf32Be = new(true, false, true);

    public async ValueTask<ISecretRegistryTransaction> AcquireRegistryAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsurePrivateDirectory();
        var path = PathFor(SecretRegistryStorage.Name);
        var ownership = await LocalSecretRegistryFileLease.AcquireAsync(path, cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new RegistryTransaction(this, path, ownership);
        }
        catch
        {
            await ownership.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static void RejectRegistryMutation(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new InvalidOperationException("Helper registry changes require a registry transaction.");
    }

    private sealed class RegistryTransaction(
        FileDevelopmentSecretStore owner,
        string registryPath,
        FileStream ownership) : ISecretRegistryTransaction
    {
        private readonly object lifetime = new();
        private readonly SemaphoreSlim operations = new(1, 1);
        private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool closing;
        private int admittedOperations;

        public Task<string?> ReadAsync(CancellationToken cancellationToken) =>
            RunAsync(() => ReadRegistryCoreAsync(registryPath, cancellationToken),
                cancellationToken);

        public Task PublishAsync(string value, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(value);
            return RunAsync(async () =>
            {
                RequireRegistryTextBounds(value);
                await owner.WriteAsync(SecretRegistryStorage.Name, value, overwrite: true,
                    cancellationToken, requireRoot: true).ConfigureAwait(false);
                return true;
            }, cancellationToken);
        }

        private async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(closing, this);
                cancellationToken.ThrowIfCancellationRequested();
                admittedOperations++;
            }

            var holdsOperationGate = false;
            try
            {
                await operations.WaitAsync(cancellationToken).ConfigureAwait(false);
                holdsOperationGate = true;
                cancellationToken.ThrowIfCancellationRequested();
                LocalSecretRegistryFileLease.ValidateHeldPaths(registryPath);
                // Retain the OS ownership handle through all awaited file work,
                // including cleanup on failure. Never race it against a timeout.
                return await operation().ConfigureAwait(false);
            }
            finally
            {
                if (holdsOperationGate) operations.Release();
                lock (lifetime)
                {
                    admittedOperations--;
                    if (closing && admittedOperations == 0) drained.TrySetResult();
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (lifetime)
            {
                if (closing) return new ValueTask(released.Task);
                closing = true;
                if (admittedOperations == 0) drained.TrySetResult();
            }

            _ = ReleaseAfterDrainAsync();
            return new ValueTask(released.Task);
        }

        private async Task ReleaseAfterDrainAsync()
        {
            try
            {
                await drained.Task.ConfigureAwait(false);
                await ownership.DisposeAsync().ConfigureAwait(false);
                operations.Dispose();
                released.TrySetResult();
            }
            catch (Exception exception)
            {
                released.TrySetException(exception);
            }
        }
    }

    private static async Task<string?> ReadRegistryCoreAsync(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = 4 * 1024,
                Options = FileOptions.Asynchronous
            };
            await using var file = new FileStream(path, options);
            if (file.Length > MaximumRegistryWireBytes) throw RegistryLimitFailure();

            // Preserve the historical BOM formats, but select a strict decoder:
            // StreamReader's automatic BOM detection switches to replacement
            // decoders and can normalize damaged registry bytes. The wrapper also
            // catches growth after the length observation without a whole-file copy.
            using var bounded = new BoundedRegistryReadStream(file);
            var encoding = await bounded.SelectStrictEncodingAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(bounded, encoding,
                detectEncodingFromByteOrderMarks: false, bufferSize: 4 * 1024);
            var characters = new char[4 * 1024];
            var text = new StringBuilder(capacity: 4 * 1024, maxCapacity: MaximumRegistryUtf16Units);
            while (true)
            {
                var count = await reader.ReadAsync(characters.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0) break;
                if (count > MaximumRegistryUtf16Units - text.Length) throw RegistryLimitFailure();
                text.Append(characters.AsSpan(0, count));
            }

            var completed = text.ToString();
            RequireRegistryTextBounds(completed);
            return completed;
        }
        catch (FileNotFoundException) { return null; }
        catch (DecoderFallbackException) { throw RegistryLimitFailure(); }
    }

    private static void RequireRegistryTextBounds(string value)
    {
        if (value.Length > MaximumRegistryUtf16Units) throw RegistryLimitFailure();
        try
        {
            if (StrictRegistryUtf8.GetByteCount(value) > MaximumRegistryUtf8Bytes)
                throw RegistryLimitFailure();
        }
        catch (EncoderFallbackException) { throw RegistryLimitFailure(); }
    }

    private static InvalidDataException RegistryLimitFailure() =>
        new("The helper registry exceeds its supported text or storage limit.");

    // StreamReader can read ahead. Count the actual bytes it requests rather than
    // trusting a file-length snapshot from before an uncooperative writer's race.
    private sealed class BoundedRegistryReadStream(Stream source) : Stream
    {
        private readonly byte[] prefix = new byte[4];
        private int consumed;
        private int prefixLength;
        private int replayPosition;
        private bool encodingSelected;

        internal async ValueTask<Encoding> SelectStrictEncodingAsync(CancellationToken cancellationToken)
        {
            if (encodingSelected) throw new InvalidOperationException("Registry encoding was already selected.");
            while (prefixLength < prefix.Length)
            {
                var count = await ReadSourceAsync(prefix.AsMemory(prefixLength), cancellationToken)
                    .ConfigureAwait(false);
                if (count == 0) break;
                prefixLength += count;
            }

            // Test UTF-32LE before UTF-16LE: both start with FF FE. The selected
            // encodings have no preamble so StreamReader cannot consume it again.
            Encoding encoding = StrictRegistryUtf8;
            if (prefixLength >= 4 && prefix[0] == 0xff && prefix[1] == 0xfe &&
                prefix[2] == 0x00 && prefix[3] == 0x00)
            {
                encoding = StrictRegistryUtf32Le;
                replayPosition = 4;
            }
            else if (prefixLength >= 4 && prefix[0] == 0x00 && prefix[1] == 0x00 &&
                     prefix[2] == 0xfe && prefix[3] == 0xff)
            {
                encoding = StrictRegistryUtf32Be;
                replayPosition = 4;
            }
            else if (prefixLength >= 3 && prefix[0] == 0xef && prefix[1] == 0xbb &&
                     prefix[2] == 0xbf)
            {
                replayPosition = 3;
            }
            else if (prefixLength >= 2 && prefix[0] == 0xff && prefix[1] == 0xfe)
            {
                encoding = StrictRegistryUtf16Le;
                replayPosition = 2;
            }
            else if (prefixLength >= 2 && prefix[0] == 0xfe && prefix[1] == 0xff)
            {
                encoding = StrictRegistryUtf16Be;
                replayPosition = 2;
            }

            encodingSelected = true;
            return encoding;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!encodingSelected) throw new InvalidOperationException("Registry encoding is not selected.");
            var replayed = ReplayPrefix(buffer);
            return replayed == buffer.Length
                ? replayed
                : replayed + Record(source.Read(buffer[replayed..PermittedEnd(buffer.Length, replayed)]));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (!encodingSelected) throw new InvalidOperationException("Registry encoding is not selected.");
            var replayed = ReplayPrefix(buffer.Span);
            return replayed == buffer.Length
                ? ValueTask.FromResult(replayed)
                : ReadTailAsync(buffer[replayed..], replayed, cancellationToken);
        }

        private async ValueTask<int> ReadTailAsync(Memory<byte> buffer, int replayed,
            CancellationToken cancellationToken) =>
            replayed + await ReadSourceAsync(buffer, cancellationToken).ConfigureAwait(false);

        private async ValueTask<int> ReadSourceAsync(Memory<byte> buffer,
            CancellationToken cancellationToken) =>
            Record(await source.ReadAsync(buffer[..PermittedCount(buffer.Length)], cancellationToken)
                .ConfigureAwait(false));

        private int ReplayPrefix(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, prefixLength - replayPosition);
            prefix.AsSpan(replayPosition, count).CopyTo(buffer);
            replayPosition += count;
            return count;
        }

        private int PermittedEnd(int bufferLength, int replayed) =>
            replayed + PermittedCount(bufferLength - replayed);

        private int PermittedCount(int requested) =>
            Math.Min(requested, MaximumRegistryWireBytes - consumed + 1);

        private int Record(int count)
        {
            consumed += count;
            if (consumed > MaximumRegistryWireBytes) throw RegistryLimitFailure();
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
