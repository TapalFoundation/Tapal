using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Platform;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    /// <summary>Privately Store-issued source-facing content custody. Known facts
    /// are data; this child never closes a Census, Read, Stage, Registry or Domain.</summary>
    public sealed class BorrowedManagedBlobContent : IAsyncDisposable, AuthenticatedBlobFileCodec.IProfileCaptureInput
    {
        private readonly AttachmentBlobStore store;
        private readonly ProfileMutationReadLease read;
        private readonly IProfileMutationParticipant participant;
        private readonly ProfileManagedBlobSourceRead.CensusEntry entry;
        private readonly FileStream file;
        private readonly ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input;
        private readonly ProfileExportOutputRegistry.AssetPackProducer.RecordProducer output;
        private readonly long maximum;
        private readonly long? expected;
        private readonly string? expectedSha;
        private readonly CapturedStagingSourceBinding? staging;
        private readonly ConfiguredManagedRootCensus? actualCensus;
        private readonly ProfileManagedBlobSourceRead.Census.LeafResources? actualResources;
        private readonly bool strictHistoryBody;
        private readonly SqliteLocalMailStore.ProfileRecoveryRootCapture? historicalRoot;
        private readonly SqliteLocalMailStore.ProfileManagedAssetCapture.CapturedManagedAssetUnion.LeafAssociation? historicalStagingLeaf;
        private bool sharedKey;
        private readonly object gate = new();
        private static readonly AsyncLocal<ContentFrame?> current = new();
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private Task<ManagedBlobCaptureFact>? producer;
        private Task? recordCreate, recordWrite;
        private Task<ProfileTransferAssetRecordTerminal>? recordFinish;
        private Task<string?>? keyProducer;
        private Exception? body, retirement;
        private bool closing;
        private readonly ProfilePhysicalResourceLoan provider;
        private readonly CryptoSlot<IncrementalHash> hash, bindingHash;
        private readonly CryptoSlot<AesGcm> aes;
        private byte[]? key, prefix, integer, noncePrefix, nonce, aad, bindingBytes, bindingDigest, cipher, plain, tag, trailing, digest;
        private string? storageKey, binding;
        public ManagedBlobCaptureFact? KnownContent { get; private set; }
        public ProfileTransferAssetRecordTerminal? KnownRecord { get; private set; }
        internal BorrowedManagedBlobContent(AttachmentBlobStore store, ProfileMutationReadLease read,
            IProfileMutationParticipant participant, ProfileManagedBlobSourceRead.CensusEntry entry, FileStream file,
            ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer output, long maximum, long? expected, string? expectedSha,CapturedStagingSourceBinding? staging=null,
            ConfiguredManagedRootCensus? actualCensus=null,ProfileManagedBlobSourceRead.Census.LeafResources? actualResources=null,bool strictHistoryBody=false,
            SqliteLocalMailStore.ProfileRecoveryRootCapture? historicalRoot=null,
            SqliteLocalMailStore.ProfileManagedAssetCapture.CapturedManagedAssetUnion.LeafAssociation? historicalStagingLeaf=null)
        {
            this.store = store; this.read = read; this.participant = participant; this.entry = entry; this.file = file;
            this.input = input; this.output = output; this.maximum = maximum; this.expected = expected; this.expectedSha = expectedSha;
            this.staging=staging; this.actualCensus=actualCensus; this.actualResources=actualResources;this.strictHistoryBody=strictHistoryBody;
            this.historicalRoot=historicalRoot;this.historicalStagingLeaf=historicalStagingLeaf;
            provider = new(ObserveRetirement); hash = new(this); bindingHash = new(this); aes = new(this);
            closeRunner = CloseAsync(); // Real blocked close before publication or any source effect.
        }
        private sealed class ContentFrame(BorrowedManagedBlobContent owner, ContentFrame? parent)
        { internal readonly BorrowedManagedBlobContent Owner = owner; internal readonly ContentFrame? Parent = parent; internal bool Live; internal Task? Actual; }
        public Task<ManagedBlobCaptureFact> CaptureAsync(CancellationToken token)
        {
            RequireNotCurrentProducer(); input.RequireCurrent();
            historicalRoot?.RequireHistoricalBorrowedBlobContent(this, entry, file, actualResources!, output);
            TaskCompletionSource start; Task<ManagedBlobCaptureFact> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (closing || producer is not null) throw Held();
                var frame = new ContentFrame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, token); frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<ManagedBlobCaptureFact> ProduceAsync(ContentFrame frame, Task start, CancellationToken token)
        {
            Exception? first = null; ManagedBlobCaptureFact? fact = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame; RequireCurrent(); token.ThrowIfCancellationRequested();
                var historicalFinalKey=historicalStagingLeaf?.RequireHistoricalStagingBinding(historicalRoot ?? throw Held(),
                    entry,file,actualResources!,output,input,expected,expectedSha);
                var keyCharacters = checked(entry.RelativeComponents.Sum(static part => (long)part.Length) + entry.RelativeComponents.Count - 1);
                input.ReserveWorkingBytes(historicalRoot is null
                    ? checked(131225L + 2 * keyCharacters + 2 * (staging?.FinalKey.Length ?? keyCharacters) + 2)
                    : checked(131225L + 32 * keyCharacters + 1024 + (historicalFinalKey is null ? 0 : 2L * historicalFinalKey.Length + 2))); // Historical full-join/strip/AAD normalization overlap; CLR/private heap remains separately qualified.
                storageKey = string.Join('/', entry.RelativeComponents);
                var componentOffset = historicalRoot is null ? 0 : 2;
                var componentCount = entry.RelativeComponents.Count - componentOffset;
                if (historicalRoot is not null)
                    storageKey = storageKey[(entry.RelativeComponents[0].Length + entry.RelativeComponents[1].Length + 2)..];
                if (staging is null && historicalStagingLeaf is null && !(componentCount == 2 && entry.RelativeComponents[componentOffset] == "raw" && entry.RelativeComponents[componentOffset + 1].EndsWith(".eml", StringComparison.Ordinal) ||
                    componentCount == 3 && entry.RelativeComponents[componentOffset] == "attachments" ||
                    componentCount == 1 && IsLegacyWindowsStorageKey(storageKey))) throw Held();
                if (staging is null && historicalStagingLeaf is null && entry.RelativeComponents.Any(static part => part == ".staging")) throw Held();
                if (staging is not null) staging.RequireActual(actualCensus!,store,read,entry,file,actualResources!,output);
                binding = BindingForStorageKey(historicalFinalKey ?? staging?.FinalKey ?? storageKey);
                // Same real record header, before content helper/reader factories.
                recordCreate = output.CreateAsync(token); await recordCreate.ConfigureAwait(false);
                prefix = new byte[8]; integer = new byte[4]; noncePrefix = new byte[8]; nonce = new byte[12]; aad = new byte[40];
                bindingDigest = new byte[32]; cipher = new byte[65536]; plain = new byte[65536]; tag = new byte[16]; trailing = new byte[1]; digest = new byte[32];
                var actualHash = await hash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
                fact = await AuthenticatedBlobFileCodec.CopyBorrowedProfileCaptureAsync(this, file, binding, historicalRoot is not null || (staging is null ? store.encryptAtRest : staging.Mode==2), actualHash, token).ConfigureAwait(false);
                KnownContent = fact;
                if (expectedSha is not null && !string.Equals(expectedSha, fact.PlaintextSha256, StringComparison.Ordinal)) throw new InvalidDataException("The actual Blob plaintext conflicts with captured source metadata.");
                recordFinish = output.FinishAsync(token); KnownRecord = await recordFinish.ConfigureAwait(false);
                if (KnownRecord.ActualPlaintextLength != fact.PlaintextLength || !string.Equals(KnownRecord.PlaintextSha256, fact.PlaintextSha256, StringComparison.Ordinal))
                    throw new InvalidDataException("The copied Blob pack record differs from its actual source.");
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; ObserveRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return fact ?? throw Held();
        }
        private void RequireCurrent()
        {
            if (historicalRoot is { } actualRoot)
            {
                actualRoot.RequireHistoricalBorrowedBlobContent(this, entry, file, actualResources!, output);
                historicalStagingLeaf?.RequireHistoricalStagingBinding(actualRoot,entry,file,actualResources!,output,input,expected,expectedSha);
            }
            else read.RequireCurrentOwnership(participant, store);
            input.RequireCurrent();
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) return;
            throw Held();
        }
        private void RequireNotCurrentProducer()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held(); }
        private void ObserveBody(Exception error)
        { lock (gate) body ??= error; try { read.RecordBodyFailure(error); } catch { } }
        private void ObserveRetirement(Exception error)
        { lock (gate) retirement ??= error; try { read.RecordRetirementFailure(error); } catch { } }
        long? AuthenticatedBlobFileCodec.IProfileCaptureInput.ExpectedLength => expected;
        long AuthenticatedBlobFileCodec.IProfileCaptureInput.MaximumLength => maximum;
        bool AuthenticatedBlobFileCodec.IProfileCaptureInput.ZeroConsumedChunks => false;
        bool AuthenticatedBlobFileCodec.IProfileCaptureInput.RequireCurrentAuthenticatedFormat => historicalRoot is not null || staging?.Mode==2 || strictHistoryBody;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Prefix => prefix!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Integer => integer!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.NoncePrefix => noncePrefix!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Nonce => nonce!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Aad => aad!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.BindingDigest => bindingDigest!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Ciphertext => cipher!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Plaintext => plain!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Tag => tag!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Trailing => trailing!;
        byte[] AuthenticatedBlobFileCodec.IProfileCaptureInput.Digest => digest!;
        ManagedBlobCaptureFact? AuthenticatedBlobFileCodec.IProfileCaptureInput.KnownContent { set => KnownContent = value; }
        void AuthenticatedBlobFileCodec.IProfileCaptureInput.RequireSource(FileStream exact) { RequireCurrent(); if (!ReferenceEquals(file, exact)) throw Held(); }
        long AuthenticatedBlobFileCodec.IProfileCaptureInput.SourceLength(FileStream exact) { RequireCurrent(); if (!ReferenceEquals(file, exact)) throw Held(); return input.PhysicalLength; }
        void AuthenticatedBlobFileCodec.IProfileCaptureInput.ResetSource(FileStream exact) { RequireCurrent(); if (!ReferenceEquals(file, exact)) throw Held(); input.ResetToBeginning(); }
        Task<int> AuthenticatedBlobFileCodec.IProfileCaptureInput.ReadAsync(FileStream exact, Memory<byte> destination, CancellationToken token)
        { RequireCurrent(); if (!ReferenceEquals(file, exact)) throw Held(); return input.ReadAsync(destination, token); }
        async Task AuthenticatedBlobFileCodec.IProfileCaptureInput.WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        { RequireCurrent(); recordWrite = output.WriteAsync(bytes, token); await recordWrite.ConfigureAwait(false); }
        void AuthenticatedBlobFileCodec.IProfileCaptureInput.RecordBody(Exception error) => ObserveBody(error);
        void AuthenticatedBlobFileCodec.IProfileCaptureInput.RecordRetirement(Exception error) => ObserveRetirement(error);
        async Task<AesGcm> AuthenticatedBlobFileCodec.IProfileCaptureInput.ReadExistingCipherAsync(string actualBinding, CancellationToken token)
        {
            RequireCurrent(); if (!string.Equals(binding, actualBinding, StringComparison.Ordinal)) throw Held();
            if (historicalRoot is { } actualRoot)
            {
                key = await actualRoot.BorrowHistoricalBlobKeyAsync(this, entry, file, actualResources!, output, token).ConfigureAwait(false);
                sharedKey = true; RequireCurrent();
            }
            else
            {
                if (store.secretStore is null) throw new InvalidOperationException("Encrypted Tapal store requires an ISecretStore for mailbox blobs.");
                if(actualCensus?.UsesSharedBodyKey==true)
                { key=actualCensus.BorrowBodyKey();sharedKey=true; }
                else
                {
                keyProducer = ProfileSecretRead.ReadAsync(store.secretStore, store.encryptionKeyName, provider, token, ObserveBody);
                var encoded = await keyProducer.ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(encoded)) throw new InvalidDataException("The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
                try
                {
                    var (inputLength, resultLength) = BlobCaptureOwner.DecodeLengths(encoded);
                    input.ReserveWorkingBytes(resultLength); key = new byte[resultLength];
                    if (!Convert.TryFromBase64Chars(encoded.AsSpan(0, inputLength), key, out _)) throw BlobCaptureOwner.InvalidBase64();
                    if (key.Length != EncryptionKeySize) throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
                }
                catch (FormatException error) { throw new InvalidDataException("The mailbox blob encryption key is invalid.", error); }
                }
            }
            var encoding = Encoding.UTF8; var count = encoding.GetByteCount(actualBinding);
            input.ReserveWorkingBytes(count); bindingBytes = new byte[count]; encoding.GetBytes(actualBinding.AsSpan(), bindingBytes);
            var bindingHasher = await bindingHash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
            bindingHasher.AppendData(bindingBytes); if (bindingHasher.GetHashAndReset(bindingDigest!) != 32) throw Held();
            return await aes.CreateAsync(() => new AesGcm(key!, 16)).ConfigureAwait(false);
        }
        internal void RequireConfirmedPhysicalRetirement()
        {
            lock (gate)
                if (!closing || !closeCompletion.Task.IsCompletedSuccessfully || retirement is not null) throw Held();
        }
        public ValueTask DisposeAsync()
        { RequireNotCurrentProducer(); lock (gate) closing = true; closeStart.TrySetResult(); return new(closeCompletion.Task); }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                Task? actual; lock (gate) actual = producer; if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                if (keyProducer is not null) try { await keyProducer.ConfigureAwait(false); } catch { }
                // Both independent copies and exact input strategy retire before
                // dependent native-facing arrays. No parent/callback joins occur.
                await output.DisposeAsync().ConfigureAwait(false);
                await input.DisposeAsync().ConfigureAwait(false);
                await provider.DisposeAsync().ConfigureAwait(false);
                Exception? crypto = null;
                try { await aes.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { crypto ??= error; ObserveRetirement(error); }
                try { await hash.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { crypto ??= error; ObserveRetirement(error); }
                try { await bindingHash.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { crypto ??= error; ObserveRetirement(error); }
                if (crypto is not null) ExceptionDispatchInfo.Capture(crypto).Throw();
                lock (gate) if (retirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                if(sharedKey)key=null;else Zero(ref key); Zero(ref prefix); Zero(ref integer); Zero(ref noncePrefix); Zero(ref nonce); Zero(ref aad);
                Zero(ref bindingBytes); Zero(ref bindingDigest); Zero(ref cipher); Zero(ref plain); Zero(ref tag); Zero(ref trailing); Zero(ref digest);
            }
            catch (Exception error) { first = error; ObserveRetirement(error); }
            if (first is null) closeCompletion.TrySetResult(); else closeCompletion.TrySetException(first);
        }
        private static void Zero(ref byte[]? slot)
        { if (slot is { } actual) CryptographicOperations.ZeroMemory(actual); slot = null; }
        private sealed class CryptoSlot<T> : IAsyncDisposable where T : class, IDisposable
        {
            private readonly BorrowedManagedBlobContent owner;
            private readonly object gate = new();
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task runner;
            private T? actual;
            private Task<T>? factory;
            private bool attempted, returned;
            internal CryptoSlot(BorrowedManagedBlobContent owner) { this.owner = owner; runner = CloseAsync(); }
            internal Task<T> CreateAsync(Func<T> actualFactory)
            {
                TaskCompletionSource start; Task<T> produced;
                lock (gate)
                {
                    if (factory is not null || closeStart.Task.IsCompleted) throw Held();
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously); produced = ProduceAsync(start.Task, actualFactory); factory = produced;
                }
                start.TrySetResult(); return produced;
            }
            private async Task<T> ProduceAsync(Task start, Func<T> actualFactory)
            {
                await start.ConfigureAwait(false);
                try { attempted = true; actual = actualFactory(); ArgumentNullException.ThrowIfNull(actual); returned = true; return actual; }
                catch (Exception error) { owner.ObserveBody(error); throw; }
            }
            public ValueTask DisposeAsync() { closeStart.TrySetResult(); return new(completion.Task); }
            private async Task CloseAsync()
            {
                try
                {
                    await closeStart.Task.ConfigureAwait(false); if (factory is not null) try { actual ??= await factory.ConfigureAwait(false); } catch { }
                    if (actual is { } resource) { resource.Dispose(); actual = null; }
                    else if (attempted && !returned) throw Held();
                    completion.TrySetResult();
                }
                catch (Exception error) { owner.ObserveRetirement(error); completion.TrySetException(error); }
            }
        }
        private static InvalidOperationException Held() => new("The actual borrowed managed Blob content or physical dependency is held.");
    }
}
