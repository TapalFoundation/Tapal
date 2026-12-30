using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    /// <summary>Historical content data, never complete-profile or effect authority.</summary>
    public sealed record ManagedBlobCaptureFact(long PlaintextLength, string PlaintextSha256,
        int SourceFormat, bool Authenticated);

    /// <summary>
    /// Existing-only input under this configured Store's genuine capture read.
    /// The enclosing assembler retains the actual output registry before entry;
    /// this child never retires its encompassing registry or read. Expected length
    /// is bounded data from the real source plan, not permission or coverage.
    /// </summary>
    public Task<ManagedBlobCaptureFact?> CaptureManagedBlobAsync(ProfileMutationReadLease actualRead,
        string sourceStorageKey, bool requiredSource, long expectedPlaintextLength,
        ProfileExportOutputRegistry.StageProducer actualStage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(actualStage);
        IProfileMutationParticipant participant;
        lock (profileBindingGate) participant = profileParticipant ??
            throw new InvalidOperationException("Managed blob capture requires the actual configured Store.");
        actualRead.RequireCurrentOwnership(participant, this);
        if (expectedPlaintextLength < 0 || expectedPlaintextLength > ProfileTransferEnvelopeLimits.MaximumPayloadBytes)
            throw new InvalidDataException("The managed blob source exceeds the staged plaintext budget.");
        var owned = new BlobCaptureOwner(this, actualRead, participant, actualStage, expectedPlaintextLength);
        actualRead.RetainPhysicalOwner(owned); // Before opening, key, native, AES, hash or buffer factories.
        return actualRead.RunRetainedAsync(participant, this,
            () => FinishManagedBlobCaptureAsync(owned, sourceStorageKey, requiredSource, cancellationToken), cancellationToken);
    }

    private static async Task<ManagedBlobCaptureFact?> FinishManagedBlobCaptureAsync(BlobCaptureOwner owned,
        string storageKey, bool requiredSource, CancellationToken token)
    {
        Exception? first = null; ManagedBlobCaptureFact? value = null;
        try { value = await owned.RunAsync(storageKey, requiredSource, token).ConfigureAwait(false); }
        catch (Exception error) { first = error; owned.RecordBody(error); }
        try { await owned.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) { owned.RecordRetirement(error); first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return value;
    }

    internal sealed class NamedProfileCaptureInput(BlobCaptureOwner owner) : AuthenticatedBlobFileCodec.IProfileCaptureInput
    {
        public long? ExpectedLength => owner.ExpectedLength;
        public long MaximumLength => owner.ExpectedLength;
        public bool ZeroConsumedChunks => true;
        public byte[] Prefix => owner.Prefix!; public byte[] Integer => owner.Integer!;
        public byte[] NoncePrefix => owner.NoncePrefix!; public byte[] Nonce => owner.Nonce!;
        public byte[] Aad => owner.Aad!; public byte[] BindingDigest => owner.BindingDigest!;
        public byte[] Ciphertext => owner.Ciphertext!; public byte[] Plaintext => owner.Plaintext!;
        public byte[] Tag => owner.Tag!; public byte[] Trailing => owner.Trailing!; public byte[] Digest => owner.Digest!;
        public ManagedBlobCaptureFact? KnownContent { set => owner.KnownContent = value; }
        public void RequireSource(FileStream exact) => owner.RequireSource(exact);
        public long SourceLength(FileStream exact) { owner.RequireSource(exact); return exact.Length; }
        public void ResetSource(FileStream exact) { owner.RequireSource(exact); exact.Position = 0; }
        public Task<int> ReadAsync(FileStream exact, Memory<byte> destination, CancellationToken token) => owner.ReadAsync(exact, destination, token);
        public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => owner.WriteAsync(bytes, token);
        public Task<AesGcm> ReadExistingCipherAsync(string binding, CancellationToken token) => owner.ReadExistingCipherAsync(binding, token);
        public void RecordBody(Exception error) => owner.RecordBody(error);
        public void RecordRetirement(Exception error) => owner.RecordRetirement(error);
    }

    internal sealed class BlobCaptureOwner : IAsyncDisposable
    {
        internal readonly AttachmentBlobStore Store;
        internal readonly ProfileMutationReadLease Read;
        private readonly IProfileMutationParticipant participant;
        internal readonly ProfileExportOutputRegistry.StageProducer Stage;
        internal readonly long ExpectedLength;
        internal readonly ProfilePhysicalResourceLoan Provider;
        private readonly object gate = new();
        private static readonly AsyncLocal<Frame?> current = new();
        private readonly ProfileManagedBlobSourceRead?[] sources = new ProfileManagedBlobSourceRead?[2];
        private readonly Task<ManagedBlobCaptureFact?>?[] sourceProducers = new Task<ManagedBlobCaptureFact?>?[2];
        private readonly SdkSlot<IncrementalHash> hash;
        private readonly SdkSlot<AesGcm> aes;
        private Task? producer, close, closeRunner;
        private Task<string?>? keyProducer;
        private Task? stageProducer;
        private Task<ProfileExportPrivateStage.StageFact>? stageSeal;
        private ReadInvocation? actualRead;
        private FileStream? exactSource;
        private Exception? firstBody, firstRetirement;
        internal byte[]? Key, Prefix, Integer, NoncePrefix, Nonce, Aad, BindingBytes, BindingDigest,
            Ciphertext, Plaintext, Tag, Trailing, Digest;
        internal AuthenticatedBlobFileCodec.IProfileCaptureInput? CodecInput;
        internal ManagedBlobCaptureFact? KnownContent;
        internal ProfileExportPrivateStage.StageFact? KnownStage;

        internal BlobCaptureOwner(AttachmentBlobStore store, ProfileMutationReadLease read,
            IProfileMutationParticipant participant, ProfileExportOutputRegistry.StageProducer stage, long expected)
        {
            Store = store; Read = read; this.participant = participant; Stage = stage; ExpectedLength = expected;
            Provider = new(RecordRetirement); hash = new(this); aes = new(this);
        }

        internal Task<ManagedBlobCaptureFact?> RunAsync(string storageKey, bool required, CancellationToken token)
        {
            RequireNotCurrentProducer(); TaskCompletionSource start; Task<ManagedBlobCaptureFact?> actual;
            lock (gate)
            {
                if (producer is not null || close is not null) throw Held();
                var frame = new Frame(this, current.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, storageKey, required, token);
                frame.Active = true; frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ManagedBlobCaptureFact?> ProduceAsync(Frame frame, Task start,
            string storageKey, bool required, CancellationToken token)
        {
            Exception? first = null; ManagedBlobCaptureFact? result = null;
            try
            {
                await start.ConfigureAwait(false); current.Value = frame;
                RequireCurrent(); token.ThrowIfCancellationRequested();
                var root = Path.GetFullPath(Store.blobRoot);
                var candidates = ExistingBlobCandidates(root, storageKey);
                for (var i = 0; i < candidates.Length; i++)
                    sources[i] = ProfileManagedBlobSourceRead.Reserve(root, candidates[i], RecordBody, RecordRetirement);
                sourceProducers[0] = sources[0]!.RunExistingReadAsync<ManagedBlobCaptureFact>(async (file, cancellation) =>
                {
                    if (sources[1] is { } alternative)
                    {
                        // Probe the alternate within its real callback before
                        // copying any content. No borrowed alternate file escapes.
                        var presence = alternative.RunExistingReadAsync<ManagedBlobCaptureFact>(
                            static (_, _) => Task.FromResult(ExistingCandidate), cancellation);
                        sourceProducers[1] = presence;
                        if (await presence.ConfigureAwait(false) is not null)
                            throw new InvalidOperationException("The blob key resolves to multiple files.");
                    }
                    return await CopyActualAsync(file, storageKey, cancellation).ConfigureAwait(false);
                }, token);
                result = await sourceProducers[0]!.ConfigureAwait(false);
                if (result is null && sources[1] is { } fallback && sourceProducers[1] is null)
                {
                    sourceProducers[1] = fallback.RunExistingReadAsync<ManagedBlobCaptureFact>(
                        (file, cancellation) => CopyActualAsync(file, storageKey, cancellation), token);
                    result = await sourceProducers[1]!.ConfigureAwait(false);
                }
                if (result is null && required) throw new FileNotFoundException("A required managed blob source is missing.");
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { current.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                lock (gate) frame.Active = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result;
        }
        private static readonly ManagedBlobCaptureFact ExistingCandidate = new(0, string.Empty, 0, false);

        private async Task<ManagedBlobCaptureFact> CopyActualAsync(FileStream actualSource, string storageKey,
            CancellationToken token)
        {
            RequireCurrent(); exactSource = actualSource;
            stageProducer = Stage.CreateAsync(token); await stageProducer.ConfigureAwait(false);
            Prefix = new byte[8]; Integer = new byte[4]; NoncePrefix = new byte[8]; Nonce = new byte[12];
            Aad = new byte[40]; Ciphertext = new byte[65536]; Plaintext = new byte[65536];
            Tag = new byte[16]; Trailing = new byte[1]; Digest = new byte[32];
            var actualHash = await hash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
            var fact = await AuthenticatedBlobFileCodec.CopyProfileCaptureAsync(this, actualSource,
                AttachmentBlobStore.BindingForStorageKey(storageKey), Store.encryptAtRest, actualHash, token).ConfigureAwait(false);
            KnownContent = fact; // Real bytes/EOF/hash, before later stage or physical B; not whole coverage.
            stageSeal = Stage.SealAsync(token); KnownStage = await stageSeal.ConfigureAwait(false);
            if (KnownStage.PlaintextLength != fact.PlaintextLength ||
                !string.Equals(KnownStage.PlaintextSha256, fact.PlaintextSha256, StringComparison.Ordinal))
                throw new InvalidDataException("The managed blob copied stage does not match its authenticated source.");
            return fact;
        }

        internal async Task<AesGcm> ReadExistingCipherAsync(string binding, CancellationToken token)
        {
            RequireCurrent();
            if (Store.secretStore is null) throw new InvalidOperationException("Encrypted Tapal store requires an ISecretStore for mailbox blobs.");
            keyProducer = ProfileSecretRead.ReadAsync(Store.secretStore, Store.encryptionKeyName, Provider, token, RecordBody);
            var encoded = await keyProducer.ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(encoded)) throw new InvalidDataException("The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
            try
            {
                var (inputLength, resultLength) = ExistingBlobKeyDecodeLengths(encoded.AsSpan());
                Key = new byte[resultLength]; // Actual destination precedes any partial decoder output.
                if (!Convert.TryFromBase64Chars(encoded.AsSpan(0, inputLength), Key, out _)) throw InvalidBase64();
                if (Key.Length != EncryptionKeySize) throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
            }
            catch (FormatException error) { throw new InvalidDataException("The mailbox blob encryption key is invalid.", error); }
            var encoding = System.Text.Encoding.UTF8;
            BindingBytes = new byte[encoding.GetByteCount(binding)]; encoding.GetBytes(binding.AsSpan(), BindingBytes);
            BindingDigest = new byte[32]; SHA256.HashData(BindingBytes, BindingDigest);
            return await aes.CreateAsync(() => new AesGcm(Key!, 16)).ConfigureAwait(false);
        }

        internal Task<int> ReadAsync(FileStream source, Memory<byte> destination, CancellationToken token)
        {
            RequireSource(source);
            // The concrete bridge is held before ReadAsync can begin. There is
            // no post-effect AsTask conversion, and its actual ValueTask is
            // consumed once by this one retained producer.
            var invocation = new ReadInvocation(this, source, destination, token);
            actualRead = invocation;
            return invocation.Start();
        }
        private sealed class ReadInvocation
        {
            private readonly BlobCaptureOwner owner;
            private readonly FileStream source;
            private readonly Memory<byte> destination;
            private readonly CancellationToken token;
            private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task<int> producer;
            private ValueTask<int> actual;
            internal ReadInvocation(BlobCaptureOwner owner, FileStream source, Memory<byte> destination, CancellationToken token)
            { this.owner = owner; this.source = source; this.destination = destination; this.token = token;
              producer = ProduceAsync(); }
            internal Task<int> Start() { start.TrySetResult(); return producer; }
            internal Task<int> ActualProducer => producer;
            private async Task<int> ProduceAsync()
            {
                await start.Task.ConfigureAwait(false);
                try
                { owner.RequireSource(source); actual = source.ReadAsync(destination, token);
                  return await actual.ConfigureAwait(false); }
                catch (Exception error) { owner.RecordBody(error); throw; }
            }
        }
        internal async Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        {
            RequireCurrent();
            try { stageProducer = Stage.WriteAsync(bytes, token); await stageProducer.ConfigureAwait(false); }
            catch (Exception error) { RecordBody(error); throw; }
        }
        internal void RequireSource(FileStream source)
        { RequireCurrent(); if (!ReferenceEquals(exactSource, source)) throw Held(); }
        private void RequireCurrent()
        {
            Read.RequireCurrentOwnership(participant, Store);
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Active && ReferenceEquals(frame.Owner, this)) return;
            throw Held();
        }
        internal void RecordBody(Exception error)
        { lock (gate) firstBody ??= error; try { Read.RecordBodyFailure(error); } catch { } }
        internal void RecordRetirement(Exception error)
        { lock (gate) firstRetirement ??= error; try { Read.RecordRetirementFailure(error); } catch { } }
        private void RequireNotCurrentProducer()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent)
            if (frame.Active && ReferenceEquals(frame.Owner, this)) throw Held(); }

        public ValueTask DisposeAsync()
        {
            RequireNotCurrentProducer(); TaskCompletionSource admitted; Task? actual; Frame frame;
            lock (gate)
            {
                if (close is not null) return new(close);
                frame = new(this, current.Value) { Active = true };
                admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = producer; close = admitted.Task;
            }
            try { closeRunner = CloseAsync(actual, frame, admitted); }
            catch (Exception error) { RecordRetirement(error); admitted.TrySetException(error); }
            return new(admitted.Task);
        }
        private async Task CloseAsync(Task? actual, Frame frame, TaskCompletionSource completion)
        {
            Exception? first = null;
            try
            {
                current.Value = frame;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Historical A is separate. */ }
                if (actualRead is { } input) try { await input.ActualProducer.ConfigureAwait(false); } catch { }
                if (keyProducer is { } key) try { await key.ConfigureAwait(false); } catch { }
                // Same actual provider loan closes before any dependent byte is zeroed.
                await Provider.DisposeAsync().ConfigureAwait(false);
                for (var i = sources.Length - 1; i >= 0; i--)
                    if (sources[i] is { } source) await source.DisposeAsync().ConfigureAwait(false);
                Exception? cryptoFailure = null;
                try { await aes.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { cryptoFailure = error; RecordRetirement(error); }
                try { await hash.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { cryptoFailure ??= error; RecordRetirement(error); }
                if (cryptoFailure is not null) ExceptionDispatchInfo.Capture(cryptoFailure).Throw();
                lock (gate) if (firstRetirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                // The input, SDK helpers, provider and native producers all retired.
                Zero(ref Key); Zero(ref Prefix); Zero(ref Integer); Zero(ref NoncePrefix); Zero(ref Nonce);
                Zero(ref Aad); Zero(ref BindingBytes); Zero(ref BindingDigest); Zero(ref Ciphertext);
                Zero(ref Plaintext); Zero(ref Tag); Zero(ref Trailing); Zero(ref Digest);
                exactSource = null;
            }
            catch (Exception error) { RecordRetirement(error); lock (gate) first = firstRetirement ?? error; }
            finally
            {
                try { current.Value = frame.Parent; }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Active = false;
            }
            if (first is null) completion.TrySetResult(); else completion.TrySetException(first);
        }
        private static void Zero(ref byte[]? actual)
        { if (actual is { } value) CryptographicOperations.ZeroMemory(value); actual = null; }
        private sealed class Frame(BlobCaptureOwner owner, Frame? parent)
        { internal readonly BlobCaptureOwner Owner = owner; internal readonly Frame? Parent = parent;
          internal bool Active; internal Task? Actual; }

        private sealed class SdkSlot<T>(BlobCaptureOwner owner) : IAsyncDisposable where T : class, IDisposable
        {
            private readonly object gate = new();
            private T? actual;
            private Task<T>? factory;
            private Task? close, closeRunner;
            private Exception? factoryFailure;
            internal Task<T> CreateAsync(Func<T> actualFactory)
            {
                TaskCompletionSource start; Task<T> produced;
                lock (gate)
                {
                    if (factory is not null || close is not null) throw Held();
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    produced = ProduceAsync(start.Task, actualFactory); factory = produced;
                }
                start.TrySetResult(); return produced;
            }
            private async Task<T> ProduceAsync(Task start, Func<T> actualFactory)
            {
                await start.ConfigureAwait(false);
                try { actual = actualFactory(); ArgumentNullException.ThrowIfNull(actual); return actual; }
                catch (Exception error) { factoryFailure = error; owner.RecordBody(error); throw; }
            }
            public ValueTask DisposeAsync()
            {
                TaskCompletionSource admitted;
                lock (gate)
                { if (close is not null) return new(close); admitted = new(TaskCreationOptions.RunContinuationsAsynchronously); close = admitted.Task; }
                try { closeRunner = CloseAsync(admitted); }
                catch (Exception error) { owner.RecordRetirement(error); admitted.TrySetException(error); }
                return new(admitted.Task);
            }
            private async Task CloseAsync(TaskCompletionSource completion)
            {
                try
                {
                    if (factory is { } producer) try { actual ??= await producer.ConfigureAwait(false); } catch { }
                    if (actual is { } resource) { resource.Dispose(); actual = null; }
                    else if (factoryFailure is { } failure)
                        throw new InvalidOperationException("A started crypto factory did not return independently retireable ownership.", failure);
                    completion.TrySetResult();
                }
                catch (Exception error) { owner.RecordRetirement(error); completion.TrySetException(error); }
            }
        }

        private static InvalidOperationException Held() => new("The actual managed blob capture or physical prerequisite is held.");
        // Preserve original callers of this nested policy seam.
        internal static (int InputLength, int ResultLength) DecodeLengths(string encoded) =>
            ExistingBlobKeyDecodeLengths(encoded.AsSpan());
        internal static FormatException InvalidBase64() => ExistingBlobInvalidBase64();
    }

        // The original naming/legacy ambiguity policy is shared by both readers.
        private static string[][] ExistingBlobCandidates(string root, string storageKey)
        {
            var candidate = Path.GetFullPath(Path.Combine(root, storageKey));
            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("The blob key resolves outside the store root.");
            string[] Parts(string path) => Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
            if (OperatingSystem.IsWindows() || !storageKey.Contains('\\')) return [Parts(candidate)];
            if (!IsLegacyWindowsStorageKey(storageKey))
                throw new InvalidOperationException("The legacy Windows blob key has an unsupported shape.");
            var portable = storageKey.Replace('\\', '/');
            var second = Path.GetFullPath(Path.Combine(root, portable));
            if (!second.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("The blob key resolves outside the store root.");
            return [Parts(candidate), Parts(second)];
        }
    // The real field receives partially decoded bytes before validation can fail.
    // Both original and historical owners retain that field through physical close.
    internal static void DecodeExistingProfileBlobKey(ReadOnlySpan<byte> encodedBytes,
        [System.Diagnostics.CodeAnalysis.NotNull] ref byte[]? destination, Action<long, int> reserveOwnership)
    {
        ArgumentNullException.ThrowIfNull(reserveOwnership);
        if (destination is not null) throw new InvalidOperationException("The existing blob key destination is already issued.");
        var characterCount = Encoding.UTF8.GetCharCount(encodedBytes);
        reserveOwnership(checked(256L + 2L * characterCount + EncryptionKeySize), 8);
        var characters = new char[characterCount];
        try
        {
            Encoding.UTF8.GetChars(encodedBytes, characters);
            var (inputLength, resultLength) = ExistingBlobKeyDecodeLengths(characters);
            if (resultLength != EncryptionKeySize) throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
            destination = new byte[resultLength];
            if (!Convert.TryFromBase64Chars(characters.AsSpan(0, inputLength), destination, out var written) || written != resultLength)
                throw new InvalidDataException("The mailbox blob encryption key is invalid.");
        }
        finally { CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(characters.AsSpan())); }
    }

        private static (int InputLength, int ResultLength) ExistingBlobKeyDecodeLengths(ReadOnlySpan<char> encoded)
        {
            var length = encoded.Length;
            while (length > 0 && encoded[length - 1] is ' ' or '\n' or '\r' or '\t') length--;
            var useful = length; var padding = 0;
            for (var i = 0; i < length; i++)
            { if (encoded[i] <= ' ') useful--; else if (encoded[i] == '=') { useful--; padding++; } }
            var tail = padding switch { 0 => 0, 1 => 2, 2 => 1, _ => throw ExistingBlobInvalidBase64() };
            return (length, useful / 4 * 3 + tail);
        }
        private static FormatException ExistingBlobInvalidBase64()
        { try { _ = Convert.FromBase64String("==="); } catch (FormatException error) { return error; }
          throw new InvalidOperationException("The runtime Base64 validation contract changed."); }
}
