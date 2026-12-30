using System.Runtime.ExceptionServices;
using System.Buffers.Binary;
using Tapal.Core.Contracts;
using System.Security.Cryptography;
using System.Text;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Data.Store.Blob;

public sealed partial class AttachmentBlobStore
{
    internal string CaptureSelectedWriterFileName(string value) => SafeFileName(value);
    internal string CaptureSelectedWriterMessageId(string value) => SafePathSegment(value);
    internal StagingPublication ReserveStagingPublication(SqliteLocalMailStore.SelectedStagingWriter issuer,
        MemoryStream input, string generatedStageLeaf, string generatedFinalKey)
    {
        issuer.RequireExactBlobStore(this);
        lock (profileBindingGate)
            if (profileParticipant is null) throw new InvalidOperationException("The selected Blob writer has no configured participant.");
        return new(this, issuer, input, generatedStageLeaf, generatedFinalKey);
    }

    // The same native/AES-GCM writer, issued only by a retained original
    // target slot. It never weakens the original selected-message route.
    internal StagingPublication ReserveRestoreStagingPublication(SqliteLocalMailStore.SelectedStagingWriter issuer,
        string generatedStageLeaf, string generatedFinalKey)
    {
        issuer.RequireExactBlobStore(this);
        if (!issuer.IsRestore || !encryptAtRest || secretStore is null) throw new InvalidOperationException("Restore quarantine requires its actual encrypted target store.");
        ProfileManagedBlobStagingWrite.RequireSupportedBackend();
        return new(this, issuer, null, generatedStageLeaf, generatedFinalKey);
    }
    internal string RestoreStagingKeyConfiguration => encryptAtRest && secretStore is not null
        ? encryptionKeyName : throw new InvalidOperationException("The encrypted target configuration is unavailable.");
    internal long RestoreStagingReceiverCharge(int writers, int manifestItems)
    {
        if (writers < 0 || writers > 129 || manifestItems < 1 || manifestItems > ProfileTransferEnvelopeLimits.MaximumItems) throw new InvalidDataException("Invalid target receiver roster.");
        if (writers != 0)
        {
            // Backend/key admission precedes even the durable SQL intent.
            // A held backend cannot imply a usable quarantine attempt.
            ProfileManagedBlobStagingWrite.RequireSupportedBackend();
            if (!encryptAtRest || secretStore is null) throw new InvalidOperationException("The encrypted target configuration is unavailable.");
        }
        var provider = PlatformHistoricalKeyInputBudget.RestoreReceiverAllowance;
        // All root/name UTF16 destinations cost TWO bytes per character;
        // six original UTF8+NUL Name destinations precede Native.Reserve.
        // Full Q slots/metadata/control graphs are charged before factories.
        var names = checked(48L * blobRoot.Length + 6L * (Encoding.UTF8.GetByteCount(blobRoot) + 128L) +
            2L * encryptionKeyName.Length + 24576L + 4096L * IntPtr.Size);
        // Actual Windows-only name/native destinations are funded cumulatively,
        // before the original target creates any key/native/SQL/File receiver.
        var backend = writers == 0 ? 0 : ProfileManagedBlobStagingWrite.AdditionalRestoreReservationByteCharge(blobRoot);
        return checked(3584L + manifestItems * 4096L + writers * (196805L + provider + 76L + names + backend) +
            2L * writers * IntPtr.Size);
    }
    // Comparison only; the actual source-row issuer retains and recognizes the
    // result. No boolean/hash supplied by a caller grants file or key access.
    internal bool MatchesCapturedWriterConfiguration(long mode,ReadOnlySpan<byte> actual,
        ProfileLogicalSqlTextEncoding encoding)
    {
        // This pure comparison sees the same retained SQL row BEFORE authority
        // omission. It does not read a key, open a source, or issue permission.
        return mode==2 && encryptAtRest && CapturedTextEquals(actual,encoding,encryptionKeyName);
    }
    internal static bool CapturedTextEquals(ReadOnlySpan<byte> actual,ProfileLogicalSqlTextEncoding encoding,string expected)
    {
        var matched = true; var target = expected.AsSpan(); var position = 0;
        Span<char> chars=stackalloc char[2];
        while (!actual.IsEmpty)
        {
            Rune rune; int consumed;
            if (encoding == ProfileLogicalSqlTextEncoding.Utf8)
            {
                if (Rune.DecodeFromUtf8(actual,out rune,out consumed) != System.Buffers.OperationStatus.Done) throw new InvalidDataException("Malformed captured writer configuration.");
            }
            else
            {
                if (encoding is not (ProfileLogicalSqlTextEncoding.Utf16LittleEndian or ProfileLogicalSqlTextEncoding.Utf16BigEndian) || actual.Length < 2) throw new InvalidDataException("Malformed captured writer configuration.");
                var first = (char)(encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(actual) : BinaryPrimitives.ReadUInt16BigEndian(actual));
                if (char.IsHighSurrogate(first))
                {
                    if (actual.Length < 4) throw new InvalidDataException("Malformed captured writer configuration.");
                    var second = (char)(encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(actual[2..]) : BinaryPrimitives.ReadUInt16BigEndian(actual[2..]));
                    if (!Rune.TryCreate(first,second,out rune)) throw new InvalidDataException("Malformed captured writer configuration."); consumed=4;
                }
                else { if (!Rune.TryCreate(first,out rune)) throw new InvalidDataException("Malformed captured writer configuration."); consumed=2; }
            }
            if (rune.Value == 0) throw new InvalidDataException("Malformed captured writer configuration.");
            var count=rune.EncodeToUtf16(chars);
            if (position > target.Length-count || !target.Slice(position,count).SequenceEqual(chars[..count])) matched=false;
            position=checked(position+count); actual=actual[consumed..];
        }
        return matched && position==target.Length;
    }
    internal bool MatchesCapturedWriterConfiguration(long mode, string? capturedKey)
    {
        return mode == 0 ? !encryptAtRest && capturedKey is null :
            mode == 2 && encryptAtRest && string.Equals(capturedKey, encryptionKeyName, StringComparison.Ordinal);
    }

    internal CapturedStagingSourceBinding ReserveCapturedStagingSourceBinding(SqliteLocalMailStore.ProfileManagedAssetCapture issuer,object leaf,
        ConfiguredManagedRootCensus census,ProfileMutationReadLease read,ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,
        ProfileManagedBlobSourceRead.Census.LeafResources resources,ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,int mode,string finalKey,ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input)
    {
        input.RequireCurrent(); issuer.RequireCapturedStagingLeaf(leaf,this,census,read,entry,file,resources,record,mode,finalKey,input);
        return new(issuer,leaf,this,census,read,entry,file,resources,record,mode,finalKey,input);
    }
    internal sealed class CapturedStagingSourceBinding(SqliteLocalMailStore.ProfileManagedAssetCapture issuer,object leaf,
        AttachmentBlobStore store,ConfiguredManagedRootCensus census,ProfileMutationReadLease read,
        ProfileManagedBlobSourceRead.CensusEntry entry,FileStream file,ProfileManagedBlobSourceRead.Census.LeafResources resources,
        ProfileExportOutputRegistry.AssetPackProducer.RecordProducer record,int mode,string finalKey,ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input)
    {
        internal ProfileManagedBlobSourceRead.Census.BorrowedLeafRead Input => input;
        internal int Mode => mode;
        internal string FinalKey => finalKey;
        internal void RequireActual(ConfiguredManagedRootCensus exactCensus,AttachmentBlobStore exactStore,ProfileMutationReadLease exactRead,
            ProfileManagedBlobSourceRead.CensusEntry exactEntry,FileStream exactFile,ProfileManagedBlobSourceRead.Census.LeafResources exactResources,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer exactRecord)
        {
            if (!ReferenceEquals(census,exactCensus) || !ReferenceEquals(store,exactStore) || !ReferenceEquals(read,exactRead) ||
                !ReferenceEquals(entry,exactEntry) || !ReferenceEquals(file,exactFile) || !ReferenceEquals(resources,exactResources) || !ReferenceEquals(record,exactRecord))
                throw new InvalidOperationException("The actual captured staging leaf is not bound.");
            input.RequireCurrent(); issuer.RequireCapturedStagingLeaf(leaf,store,census,read,entry,file,resources,record,mode,finalKey,input);
        }
    }
    internal sealed class StagingPublication : IAsyncDisposable
    {
        private readonly AttachmentBlobStore store;
        private readonly SqliteLocalMailStore.SelectedStagingWriter issuer;
        private readonly MemoryStream? input;
        private readonly string finalKey;
        private readonly object gate = new();
        private static readonly AsyncLocal<Frame?> current = new();
        internal readonly ProfilePhysicalResourceLoan Physical;
        internal readonly ProfileManagedBlobStagingWrite Native;
        internal readonly CryptoSlot<IncrementalHash> ContentHash, BindingHash;
        internal readonly CryptoSlot<AesGcm> Cipher;
        internal readonly byte[] Plaintext = new byte[65536], Ciphertext = new byte[65536];
        internal readonly byte[] Header = new byte[20], Integer = new byte[4], NoncePrefix = new byte[8], Nonce = new byte[12];
        internal readonly byte[] Aad = new byte[40], BindingDigest = new byte[32], ContentDigest = new byte[32], Tag = new byte[16], Terminal = [0];
        private byte[]? key;
        private Task? create, write, production, publish, close, closeRunner;
        private Task<AuthenticatedBlobWriteResult>? producer;
        private Task<string?>? keyProducer;
        private PlatformSecretReadOperation? restoreKeyRead;
        private Task? restoreKeyProducer;
        private AesGcm? preparedRestoreCipher;
        private ReadInvocation? inputRead;
        private Exception? body, retirement;
        internal AuthenticatedBlobWriteResult? KnownContent;
        internal bool Encrypted => store.encryptAtRest;
        internal string? KeyConfiguration => Encrypted ? store.encryptionKeyName : null;
        internal bool KnownPublished => Native.KnownPublished;
        internal StagingPublication(AttachmentBlobStore store, SqliteLocalMailStore.SelectedStagingWriter issuer,
            MemoryStream? input, string stageLeaf, string finalKey)
        {
            this.store = store; this.issuer = issuer; this.input = input; this.finalKey = finalKey;
            Physical = new(RecordRetirement);
            Native = ProfileManagedBlobStagingWrite.Reserve(store.blobRoot, stageLeaf, finalKey, RecordBody, RecordRetirement);
            ContentHash = new(this); BindingHash = new(this); Cipher = new(this);
            Physical.Retain(Native); Physical.Retain(ContentHash); Physical.Retain(BindingHash); Physical.Retain(Cipher);
        }
        internal Task<AuthenticatedBlobWriteResult> CaptureAsync(CancellationToken token)
        {
            RequireNotCurrent(); TaskCompletionSource start; Task<AuthenticatedBlobWriteResult> actual;
            lock (gate)
            {
                if (producer is not null || close is not null) throw Held();
                var frame = new Frame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = CaptureActualAsync(frame, start.Task, token); frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<AuthenticatedBlobWriteResult> CaptureActualAsync(Frame frame, Task start, CancellationToken token)
        {
            Exception? first = null; AuthenticatedBlobWriteResult? known = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame; RequireCurrent();
                // Target key/provider destinations were precharged by the
                // exact retained slot before Native.Reserve. Retire the genuine
                // mutable key producer/output BEFORE creating a native file.
                if (issuer.IsRestore) preparedRestoreCipher = await PrepareCipherAsync(token).ConfigureAwait(false);
                create = Native.CreateAsync(token); await create.ConfigureAwait(false);
                known = await AuthenticatedBlobFileCodec.WriteOwnedStagingAsync(this, token).ConfigureAwait(false);
                KnownContent = known;
                production = Native.FinishProductionAsync(token); await production.ConfigureAwait(false);
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; RecordRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known ?? throw Held();
        }
        internal Task PublishAsync(CancellationToken token)
        {
            RequireNotCurrent(); issuer.RequireActive();
            lock (gate)
            {
                if (producer is not { IsCompletedSuccessfully: true } || production is not { IsCompletedSuccessfully: true } ||
                    close is not null || publish is not null || retirement is not null) throw Held();
                publish = Native.PublishNoOverwriteAsync(token); return publish;
            }
        }
        internal async Task WriteCopiedAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        { RequireCurrent(); write = Native.WriteCopiedAsync(bytes, token); await write.ConfigureAwait(false); }
        internal Task<int> ReadActualInputAsync(CancellationToken token) => ReadActualInputAsync(0, token);
        internal Task<int> ReadActualInputAsync(int offset, CancellationToken token)
        {
            RequireCurrent(); if (offset < 0 || offset >= Plaintext.Length) throw Held();
            inputRead = new(this, offset, token); return inputRead.Start();
        }
        internal bool IsRestore => issuer.IsRestore;
        private sealed class ReadInvocation
        {
            private readonly StagingPublication owner; private readonly CancellationToken token; private readonly int offset;
            private readonly TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task<int> actual; private ValueTask<int> read;
            internal ReadInvocation(StagingPublication owner, int offset, CancellationToken token)
            { this.owner = owner; this.offset = offset; this.token = token; actual = RunAsync(); }
            internal Task<int> Start() { start.TrySetResult(); return actual; }
            internal Task<int> Producer => actual;
            private async Task<int> RunAsync()
            {
                await start.Task.ConfigureAwait(false);
                try { owner.RequireCurrent();
                    if (owner.issuer.IsRestore) return await owner.issuer.ReadRestoreCopiedInputAsync(owner.Plaintext.AsMemory(offset), token).ConfigureAwait(false);
                    read = owner.input!.ReadAsync(owner.Plaintext.AsMemory(offset), token); return await read.ConfigureAwait(false); }
                catch (Exception error) { owner.RecordBody(error); throw; }
            }
        }
        internal async Task<AesGcm> PrepareCipherAsync(CancellationToken token)
        {
            RequireCurrent();
            if (store.secretStore is null) throw new InvalidOperationException("Encrypted Tapal store requires an ISecretStore for mailbox blobs.");
            if (issuer.IsRestore)
            {
                if (preparedRestoreCipher is not null) return preparedRestoreCipher;
                await ReadBoundedRestoreKeyAsync(token).ConfigureAwait(false);
            }
            else
            {
            keyProducer = ProfileSecretRead.ReadAsync(store.secretStore, store.encryptionKeyName, Physical, token, RecordBody);
            var encoded = await keyProducer.ConfigureAwait(false);
            // InitializeCore already preserves the original selected key-creation
            // policy. This writer never guesses/replaces a missing established key.
            if (string.IsNullOrWhiteSpace(encoded)) throw new InvalidDataException("The mailbox blob encryption key is unavailable. Existing blobs were left unchanged.");
            try
            {
                var lengths = BlobCaptureOwner.DecodeLengths(encoded); key = new byte[lengths.ResultLength];
                if (!Convert.TryFromBase64Chars(encoded.AsSpan(0, lengths.InputLength), key, out _)) throw BlobCaptureOwner.InvalidBase64();
                if (key.Length != EncryptionKeySize) throw new InvalidDataException("The mailbox blob encryption key has an invalid length.");
            }
            catch (FormatException error) { throw new InvalidDataException("The mailbox blob encryption key is invalid.", error); }
            }
            var cipherKey = key ?? throw Held();
            var binding = BindingForStorageKey(finalKey); // Exact generated final key, never the temporary filename.
            var hash = await BindingHash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
            var count = Encoding.UTF8.GetBytes(binding, Plaintext); hash.AppendData(Plaintext.AsSpan(0, count));
            if (hash.GetHashAndReset(BindingDigest) != 32) throw Held();
            return await Cipher.CreateAsync(() => new AesGcm(cipherKey, 16)).ConfigureAwait(false);
        }
        private async Task ReadBoundedRestoreKeyAsync(CancellationToken token)
        {
            Exception? first = null; byte[]? encoded = null;
            try
            {
                var budget = new PlatformHistoricalKeyInputBudget(store.secretStore!, store.encryptionKeyName,
                    issuer.ReserveRestoreKeyOwnership);
                restoreKeyRead = PlatformSecretReadAccess.ReserveMutable(store.secretStore!, store.encryptionKeyName, budget);
                Physical.Retain(restoreKeyRead); // Retain actual provider before Start.
                restoreKeyProducer = restoreKeyRead.ProduceMutableAsync(token); await restoreKeyProducer.ConfigureAwait(false);
                using (var borrowed = restoreKeyRead.BorrowCompletedMutableOutput())
                {
                    if (borrowed.IsNullOrWhiteSpace() || borrowed.GetCanonicalUtf8ByteCount() != 44) throw Held();
                    // Exact fixed canonical receiver/decoded destination are in
                    // the slot's prepaid76 bytes; no provider immutable string.
                    encoded = new byte[44]; key = new byte[32]; borrowed.CopyCanonicalUtf8To(encoded);
                    if (!System.Buffers.Text.Base64.IsValid(encoded) ||
                        System.Buffers.Text.Base64.DecodeFromUtf8(encoded, key, out var consumed, out var written) != System.Buffers.OperationStatus.Done ||
                        consumed != 44 || written != 32) throw Held();
                    Span<byte> canonical = stackalloc byte[44];
                    if (System.Buffers.Text.Base64.EncodeToUtf8(key, canonical, out consumed, out written) != System.Buffers.OperationStatus.Done ||
                        consumed != 32 || written != 44 || !canonical.SequenceEqual(encoded)) throw Held();
                } // Same-thread mutable borrow settles before provider close.
            }
            catch (Exception error) { first = error; RecordBody(error); }
            finally
            {
                if (encoded is not null) CryptographicOperations.ZeroMemory(encoded);
                if (restoreKeyRead is not null)
                    try { await Physical.RetireAsync(restoreKeyRead).ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        internal void RequireCurrent()
        {
            issuer.RequireActive();
            for (var frame = current.Value; frame is not null; frame = frame.Parent)
                if (frame.Live && ReferenceEquals(frame.Owner, this)) return;
            throw Held();
        }
        private void RequireNotCurrent()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw Held(); }
        internal void RecordBody(Exception error) { body ??= error; issuer.RecordBody(error); }
        internal void RecordRetirement(Exception error) { retirement ??= error; issuer.RecordRetirement(error); }
        public ValueTask DisposeAsync()
        {
            RequireNotCurrent(); TaskCompletionSource start; Task actual;
            lock (gate)
            {
                if (close is not null) return new(closeRunner ?? close);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously); actual = CloseAsync(start.Task); close = actual; closeRunner = actual;
            }
            start.TrySetResult(); return new(actual);
        }
        private async Task CloseAsync(Task start)
        {
            try
            {
                await start.ConfigureAwait(false);
                if (producer is not null) try { await producer.ConfigureAwait(false); } catch { }
                if (publish is not null) try { await publish.ConfigureAwait(false); } catch { }
                if (inputRead is not null) try { await inputRead.Producer.ConfigureAwait(false); } catch { }
                if (keyProducer is not null) try { await keyProducer.ConfigureAwait(false); } catch { }
                if (restoreKeyProducer is not null) try { await restoreKeyProducer.ConfigureAwait(false); } catch { }
                if (restoreKeyRead is not null) try { await Physical.RetireAsync(restoreKeyRead).ConfigureAwait(false); }
                    catch (Exception error) { RecordRetirement(error); }
                Exception? copiedDebt = null;
                if (issuer.IsRestore)
                    try { await issuer.SettleRestoreCopiedInputAsync().ConfigureAwait(false); }
                    catch (Exception error) { copiedDebt = error; RecordRetirement(error); }
                // Full actual file/parent/ACL close is the first lower barrier.
                // The general loan's unordered order cannot zero crypto before it.
                await Physical.RetireAsync(Native).ConfigureAwait(false);
                // The native close is independent. Unconfirmed source
                // memory retains crypto and buffers rather than zeroing a
                // destination still held by the original copied receiver.
                if (copiedDebt is not null) ExceptionDispatchInfo.Capture(copiedDebt).Throw();
                if (issuer.RetirementFailure is { } sqlDebt) ExceptionDispatchInfo.Capture(sqlDebt).Throw();
                await Physical.DisposeAsync().ConfigureAwait(false);
                if (retirement is not null) ExceptionDispatchInfo.Capture(retirement).Throw();
                if (key is not null) CryptographicOperations.ZeroMemory(key);
                foreach (var bytes in new[] { Plaintext, Ciphertext, Header, Integer, NoncePrefix, Nonce, Aad, BindingDigest, ContentDigest, Tag, Terminal })
                    CryptographicOperations.ZeroMemory(bytes);
                key = null;
            }
            catch (Exception error) { RecordRetirement(error); throw; }
        }
        private sealed class Frame(StagingPublication owner, Frame? parent)
        { internal readonly StagingPublication Owner = owner; internal readonly Frame? Parent = parent; internal Task? Actual; internal bool Live; }
        internal sealed class CryptoSlot<T> : IAsyncDisposable where T : class, IDisposable
        {
            private readonly StagingPublication owner;
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task close;
            private Task<T>? factory; private T? actual; private bool attempted, returned;
            internal CryptoSlot(StagingPublication owner) { this.owner = owner; close = CloseAsync(); }
            internal Task<T> CreateAsync(Func<T> actualFactory)
            {
                if (closeStart.Task.IsCompleted) throw Held();
                if (factory is not null) return factory;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                factory = ProduceAsync(start.Task, actualFactory); start.TrySetResult(); return factory;
            }
            private async Task<T> ProduceAsync(Task start, Func<T> actualFactory)
            {
                await start.ConfigureAwait(false);
                try { attempted = true; actual = actualFactory(); ArgumentNullException.ThrowIfNull(actual); returned = true; return actual; }
                catch (Exception error) { owner.RecordBody(error); throw; }
            }
            public ValueTask DisposeAsync()
            { if (factory is not null) { owner.RequireNotCurrent(); owner.issuer.RequireNotCurrentBody(); }
              closeStart.TrySetResult(); return new(close); }
            private async Task CloseAsync()
            {
                await closeStart.Task.ConfigureAwait(false);
                if (factory is not null) try { actual ??= await factory.ConfigureAwait(false); } catch { }
                try
                {
                    if (actual is not null) { actual.Dispose(); actual = null; }
                    else if (attempted && !returned) throw new IOException("The reached crypto factory did not return qualified physical outputs.");
                }
                catch (Exception error) { owner.RecordRetirement(error); throw; }
            }
        }
        private static InvalidOperationException Held() => new("The exact selected staging writer or physical child is held.");
    }
}
