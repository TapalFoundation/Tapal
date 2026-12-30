using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    internal enum PhotoContentPhase { Inventory, AuthenticatedContent, CopiedRecord }
    internal enum PhotoContentKind { Directory, Image, AuthenticatedSidecar, UnqualifiedEntry }
    // Private retained source observation. ActualMetadata/Entry never enter the
    // portable codec; a later real union must consume scoped raw keys while held.
    internal sealed record PhotoContentObservation(ProfileManagedBlobSourceRead.CensusEntry Entry,
        PhotoContentKind Kind, PhotoContentPhase Phase = PhotoContentPhase.Inventory, ProfileTransferPhotoArchiveData? PortableMetadata = null,
        ContactProviderPhotoCacheMetadata? ActualMetadata = null, string? ImageContentType = null,
        long? PlaintextLength = null, string? PlaintextSha256 = null,
        ProfileTransferAssetRecordReference? Record = null, ProfileTransferAssetRecordTerminal? Terminal = null);

    internal Task<ProfileManagedBlobSourceRead.CensusObservation> CaptureProfilePhotoContentAsync(
        ProfileMutationReadLease actualRead, ProfileManagedBlobSourceRead.CensusBudget suppliedBudget,
        ProfileExportOutputRegistry actualRegistry,
        Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer?> actualReservedRecord,
        Func<PhotoContentObservation, CancellationToken, Task> actualAwaitedConsumer, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualReservedRecord);
        ArgumentNullException.ThrowIfNull(actualAwaitedConsumer);
        PhotoSource source; lock (profilePhotoGate) source = profilePhotoSource ?? throw PhotoHeld();
        return source.CaptureContentAsync(actualRead, suppliedBudget, actualRegistry, actualReservedRecord, actualAwaitedConsumer, token);
    }

    private sealed partial class PhotoSource
    {
        internal async Task<ProfileManagedBlobSourceRead.CensusObservation> CaptureContentAsync(ProfileMutationReadLease read,
            ProfileManagedBlobSourceRead.CensusBudget budget, ProfileExportOutputRegistry registry,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer?> recordForLeaf,
            Func<PhotoContentObservation, CancellationToken, Task> consumer, CancellationToken token)
        {
            read.RequireCurrentOwnership(participant, owner);
            var child = new CensusPhysical(this, read); Retain(child); Exception? first = null;
            ProfileManagedBlobSourceRead.CensusObservation? result = null;
            try
            {
                read.RetainPhysicalOwner(child); // The exact child precedes reservation/native factories.
                child.Reserve(root, budget);
                result = await read.RunRetainedAsync(participant, owner,
                    () => child.RunContentAsync(registry, recordForLeaf, consumer, token), token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; child.ObserveBody(error); }
            finally { child.FinishReservation(); }
            try { await child.DisposeAsync().ConfigureAwait(false); Retire(child); }
            catch (Exception error) { first ??= error; child.ObserveRetirement(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result ?? throw PhotoHeld();
        }
    }
    private sealed partial class CensusPhysical
    {
        internal Task<ProfileManagedBlobSourceRead.CensusObservation> RunContentAsync(ProfileExportOutputRegistry registry,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer?> recordForLeaf,
            Func<PhotoContentObservation, CancellationToken, Task> consumer, CancellationToken token) =>
            RunAsync(async (entry, file, leaf, cancellation) =>
            {
                var kind = PhotoContent.Classify(entry);
                if (kind is PhotoContentKind.Directory or PhotoContentKind.UnqualifiedEntry)
                {
                    // Truthful inventory only. Unqualified shapes are not silently
                    // copied or accepted as complete source/global coverage.
                    await consumer(new(entry, kind), cancellation).ConfigureAwait(false);
                    if (kind == PhotoContentKind.UnqualifiedEntry) throw PhotoHeld();
                    return;
                }
                if (file is null || census is null) throw PhotoHeld();
                var record = recordForLeaf(entry) ?? throw PhotoHeld(); record.RequireRegistry(registry);
                var expectedType = kind == PhotoContentKind.Image ? ProfileTransferAssetType.PhotoImage :
                    ProfileTransferAssetType.AuthenticatedPhotoSidecar;
                if (record.Reference.Root != ProfileTransferAssetRootKind.ContactPhotoCache || record.Reference.Type != expectedType) throw PhotoHeld();
                var input = census.ReserveBorrowedLeaf(entry, file, leaf);
                var content = new PhotoContent(source, read, entry, input, record, kind);
                leaf.Retain(content); // Before provider, AES/hash/parser/record/stream effects.
                var fact = await content.CaptureAsync(consumer, cancellation).ConfigureAwait(false);
                await consumer(fact, cancellation).ConfigureAwait(false);
                // Census leaf retirement closes the content, copied record and
                // exact strategy. Never close the enclosing read/Registry here.
            }, token);
    }

    private sealed partial class PhotoContent : IAsyncDisposable
    {
        private readonly PhotoSource source;
        private readonly ProfileMutationReadLease read;
        private readonly ProfileManagedBlobSourceRead.CensusEntry entry;
        private readonly ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input;
        private readonly ProfileExportOutputRegistry.AssetPackProducer.RecordProducer output;
        private readonly PhotoContentKind kind;
        private readonly object gate = new();
        private static readonly AsyncLocal<ContentFrame?> current = new();
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private readonly CryptoSlot<AesGcm> aes;
        private readonly CryptoSlot<IncrementalHash> hash;
        private readonly ProfileTransferDocumentProjection projection;
        private Task<PhotoContentObservation>? producer;
        private Task? recordCreate, recordWrite, actualObservationConsumer;
        private Task<long>? canonicalWrite;
        private Task<ProfileTransferAssetRecordTerminal>? recordFinish;
        private PlatformSecretReadOperation? keyRead;
        private Task<string?>? keyProducer;
        private EncryptedPrivateJsonFileStore.PhotoAuthenticatedContext? context;
        private EncryptedPrivateJsonDocument? envelope;
        private ContactProviderPhotoCacheMetadata? metadata;
        private PhotoContentObservation? known;
        private byte[]? wire, key, nonce, cipher, tag, plain, aad, digest, trailing, presence;
        private Exception? body, retirement; private bool closing;
        internal PhotoContent(PhotoSource source, ProfileMutationReadLease read, ProfileManagedBlobSourceRead.CensusEntry entry,
            ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer output, PhotoContentKind kind)
        {
            this.source = source; this.read = read; this.entry = entry; this.input = input; this.output = output; this.kind = kind;
            aes = new(this); hash = new(this); projection = new(ObserveBody, ObserveRetirement, ObserveRetirement);
            closeRunner = CloseAsync(); // Blocked actual cached close before any factory.
        }
        internal static PhotoContentKind Classify(ProfileManagedBlobSourceRead.CensusEntry entry)
        {
            if (entry.Directory) return PhotoContentKind.Directory;
            if (entry.RelativeComponents.Count != 2 || !LowerHex(entry.RelativeComponents[0], 64)) return PhotoContentKind.UnqualifiedEntry;
            var name = entry.RelativeComponents[1].AsSpan(); var sidecar = name.EndsWith(".json", StringComparison.Ordinal);
            var image = sidecar ? name[..^5] : name;
            if (image.Length < 101 || image[64] != '.' || image[97] != '.' || !LowerHex(image[..64], 64) ||
                !LowerHex(image.Slice(65, 32), 32) || !(image[98..].SequenceEqual("jpg") || image[98..].SequenceEqual("png") ||
                image[98..].SequenceEqual("gif") || image[98..].SequenceEqual("webp") || image[98..].SequenceEqual("bmp")))
                return PhotoContentKind.UnqualifiedEntry;
            return sidecar ? PhotoContentKind.AuthenticatedSidecar : PhotoContentKind.Image;
        }
        private static bool LowerHex(ReadOnlySpan<char> value, int count)
        { if (value.Length != count) return false; foreach (var c in value) if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false; return true; }
        private sealed class ContentFrame(PhotoContent owner, ContentFrame? parent)
        { internal readonly PhotoContent Owner = owner; internal readonly ContentFrame? Parent = parent; internal bool Live; internal Task? Actual; }
        internal Task<PhotoContentObservation> CaptureAsync(Func<PhotoContentObservation, CancellationToken, Task> consumer, CancellationToken token)
        {
            input.RequireCurrent(); RequireNotCurrent(); if (metadataOnly) throw PhotoHeld();
            TaskCompletionSource start; Task<PhotoContentObservation> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (producer is not null || closing) throw PhotoHeld();
                var frame = new ContentFrame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(frame, start.Task, consumer, token); frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<PhotoContentObservation> ProduceAsync(ContentFrame frame, Task start, Func<PhotoContentObservation, CancellationToken, Task> consumer, CancellationToken token)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame; RequireCurrent();
                input.ResetToBeginning(); var length = input.PhysicalLength;
                if (length < 0 || length > Array.MaxLength || entry.PhysicalLength != length ||
                    kind == PhotoContentKind.Image && (length <= 0 || length > MaxPhotoBytes)) throw PhotoHeld();
                Allocate(ref wire, checked((int)length)); Allocate(ref trailing, 1); Allocate(ref digest, 32);
                var offset = 0;
                while (offset < wire!.Length)
                {
                    var count = await input.ReadAsync(wire.AsMemory(offset, Math.Min(65536, wire.Length - offset)), token).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("The actual photo source ended before its observed length."); offset += count;
                }
                if (await input.ReadAsync(trailing!, token).ConfigureAwait(false) != 0) throw new InvalidDataException("The actual photo source has trailing bytes.");
                var hasher = await hash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
                string? contentType = null; ProfileTransferPhotoArchiveData? portable = null;
                if (kind == PhotoContentKind.Image)
                {
                    contentType = ContactPhotoImageAdmission.Admit(wire, DeclaredContentType(entry.RelativeComponents[1]));
                    hasher.AppendData(wire); if (hasher.GetHashAndReset(digest!) != 32) throw PhotoHeld();
                }
                else
                {
                    // Exact image-derived AAD. Never use a sidecar path, sibling
                    // reopen, OAuth store, plaintext migration or key creation.
                    var imageCharacters = entry.RelativeComponents[1].Length - 5;
                    input.ReserveWorkingBytes(checked(4L * entry.RelativeComponents[0].Length + 6L * imageCharacters + 80));
                    var imageName = entry.RelativeComponents[1][..^5];
                    context = ReservePhotoCaptureContext(entry.RelativeComponents[0] + "/" + imageName, source.ActualOwner);
                    input.ReserveWorkingBytes(checked(2L * wire.Length)); // Returned envelope string payload, not CLR heap/SDK transients.
                    envelope = context.ReadEnvelope(wire);
                    Decode(ref nonce, envelope.Nonce, 12); Decode(ref cipher, envelope.Ciphertext, null); Decode(ref tag, envelope.Tag, 16);
                    keyRead = PlatformSecretReadAccess.Reserve(context.Store, context.KeyName); // Genuine issued receiver before read effects.
                    keyProducer = keyRead.ReadAsync(token); var encoded = await keyProducer.ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(encoded)) throw new InvalidDataException("The photo metadata key is unavailable. Existing content was left unchanged.");
                    Decode(ref key, encoded, 32); Allocate(ref plain, cipher!.Length);
                    Allocate(ref aad, Encoding.UTF8.GetByteCount(context.Context)); Encoding.UTF8.GetBytes(context.Context.AsSpan(), aad);
                    var actualAes = await aes.CreateAsync(() => new AesGcm(key!, 16)).ConfigureAwait(false);
                    actualAes.Decrypt(nonce!, cipher!, tag!, plain!, aad!);
                    Allocate(ref presence, 13); input.ReserveWorkingBytes(checked(2L * plain!.Length + 2L * 13 * IntPtr.Size));
                    metadata = context.ReadMetadata(plain, presence!);
                    portable = ProjectMetadata(metadata, presence!); // Exact immutable data before later cleanup.
                    hasher.AppendData(plain); if (hasher.GetHashAndReset(digest!) != 32) throw PhotoHeld();
                }
                input.ReserveWorkingBytes(128); // Retained exact SHA text payload.
                var observedSha = Convert.ToHexStringLower(digest!);
                if (portable is not null) projection.RememberActualProducedData(portable);
                known = new(entry, kind, PhotoContentPhase.AuthenticatedContent, portable, metadata, contentType, portable is null ? wire!.Length : plain!.Length,
                    observedSha, output.Reference); // Actual content/data before any later output or cleanup B.
                actualObservationConsumer = consumer(known, token) ?? throw PhotoHeld();
                await actualObservationConsumer.ConfigureAwait(false);
                if (portable is not null) _ = ProfileTransferPhotoArchiveCodec.Measure(portable, token); // Before Record.Create/header IO.
                // Actual independent record/chunk ownership is pre-reserved and
                // charged before its factories. No stage/Registry close here.
                input.ReserveWorkingBytes(65536 + 32);
                recordCreate = output.CreateAsync(token); await recordCreate.ConfigureAwait(false);
                if (portable is null)
                {
                    for (var position = 0; position < wire!.Length; position += 65536)
                    { recordWrite = output.WriteAsync(wire.AsMemory(position, Math.Min(65536, wire.Length - position)), token); await recordWrite.ConfigureAwait(false); }
                }
                else
                {
                    input.ReserveWorkingBytes(65536); // Exact canonical writer output array, independent of full source AES buffers.
                    canonicalWrite = ProfileTransferPhotoArchiveCodec.WriteStreamingAsync(projection, portable, CopyToRecordAsync, token);
                    await canonicalWrite.ConfigureAwait(false);
                }
                recordFinish = output.FinishAsync(token); var terminal = await recordFinish.ConfigureAwait(false);
                if (portable is null && (terminal.ActualPlaintextLength != wire!.Length || terminal.PlaintextSha256 != observedSha)) throw PhotoHeld();
                if (portable is not null && terminal.ActualPlaintextLength != ProfileTransferPhotoArchiveCodec.Measure(portable, token)) throw PhotoHeld();
                known = known with { Phase = PhotoContentPhase.CopiedRecord, Terminal = terminal };
            }
            catch (Exception error) { first = error; ObserveBody(error); }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; ObserveRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known ?? throw PhotoHeld();
        }
        private static EncryptedPrivateJsonFileStore.PhotoAuthenticatedContext ReservePhotoCaptureContext(string image, ContactProviderPhotoService owner) =>
            EncryptedPrivateJsonFileStore.ReservePhotoAuthenticatedContext(owner.platformServices, image);
        private async Task CopyToRecordAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
        { RequireCurrent(); recordWrite = output.WriteAsync(bytes, token); await recordWrite.ConfigureAwait(false); }
        private void Allocate(ref byte[]? destination, int count)
        {
            RequireCurrent(); if (destination is not null || count < 0) throw PhotoHeld();
            if (metadataOnly)
            {
                var next = checked(metadataAllocatedBytes + count);
                if (next > metadataArrayCeiling) throw PhotoHeld();
                metadataAllocatedBytes = next; // Exact preadmitted mode-owned arrays.
            }
            else input.ReserveWorkingBytes(count);
            destination = new byte[count];
        }
        private void Decode(ref byte[]? destination, string encoded, int? exact)
        {
            var letters = 0; var padding = 0; var sawPadding = false;
            foreach (var c in encoded)
            {
                if (c is ' ' or '\t' or '\r' or '\n') continue;
                if (c == '=') { sawPadding = true; padding++; }
                else if (sawPadding || !(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/')) throw InvalidBase64();
                letters = checked(letters + 1);
            }
            if (letters % 4 != 0 || padding > 2) throw InvalidBase64();
            var count = checked(letters / 4 * 3 - padding); Allocate(ref destination, count);
            if (!Convert.TryFromBase64Chars(encoded, destination, out var written) || written != count) throw InvalidBase64();
            if (exact is { } required && count != required) throw new InvalidDataException("The authenticated photo envelope or key has an invalid decoded length.");
        }
        private static FormatException InvalidBase64() => new("The input is not a valid Base-64 string as it contains a non-base 64 character, more than two padding characters, or an illegal character among the padding characters.");
        private static string DeclaredContentType(string name)
        {
            var extension = name.AsSpan(name.LastIndexOf('.') + 1);
            if (extension.SequenceEqual("jpg")) return "image/jpeg";
            if (extension.SequenceEqual("png")) return "image/png";
            if (extension.SequenceEqual("gif")) return "image/gif";
            if (extension.SequenceEqual("webp")) return "image/webp";
            if (extension.SequenceEqual("bmp")) return "image/bmp";
            throw PhotoHeld();
        }
        private static string PhotoFieldName(int i) => i switch
        { 0 => "AccountId", 1 => "ProviderProfileId", 2 => "ContactId", 3 => "ExternalUid", 4 => "ContentType", 5 => "ByteLength",
            6 => "CachedAtUtc", 7 => "ExpiresAtUtc", 8 => "ContentSha256", 9 => "AccountIncarnationId", 10 => "WriterGeneration",
            11 => "ProviderPrincipalWitness", 12 => "SourcePhotoUri", _ => throw PhotoHeld() };
        private static ProfileTransferPhotoArchiveData ProjectMetadata(ContactProviderPhotoCacheMetadata value, byte[] states)
        {
            var fields = new ProfileTransferPhotoArchiveField[13];
            for (var i = 0; i < fields.Length; i++)
            {
                var presence = (ProfileTransferPhotoPresence)states[i];
                fields[i] = i switch
                {
                    5 => new(PhotoFieldName(i), ProfileTransferPhotoFieldKind.Integer, presence, Integer: value.ByteLength),
                    6 => new(PhotoFieldName(i), ProfileTransferPhotoFieldKind.Timestamp, presence, Timestamp: value.CachedAtUtc),
                    7 => new(PhotoFieldName(i), ProfileTransferPhotoFieldKind.Timestamp, presence, Timestamp: value.ExpiresAtUtc),
                    >= 9 => new(PhotoFieldName(i), ProfileTransferPhotoFieldKind.Excluded, presence),
                    _ => new(PhotoFieldName(i), ProfileTransferPhotoFieldKind.Text, presence, i switch
                        { 0 => value.AccountId, 1 => value.ProviderProfileId, 2 => value.ContactId, 3 => value.ExternalUid, 4 => value.ContentType, 8 => value.ContentSha256, _ => null })
                };
            }
            return new(fields);
        }
        private void RequireCurrent()
        {
            read.RequireCurrentOwnership(source.ActualParticipant, source.ActualOwner); input.RequireCurrent();
            for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) return;
            throw PhotoHeld();
        }
        private void RequireNotCurrent()
        { for (var frame = current.Value; frame is not null; frame = frame.Parent) if (frame.Live && ReferenceEquals(frame.Owner, this)) throw PhotoHeld(); }
        private void ObserveBody(Exception error) { lock (gate) body ??= error; try { read.RecordBodyFailure(error); } catch { } }
        private void ObserveRetirement(Exception error) { lock (gate) retirement ??= error; try { read.RecordRetirementFailure(error); } catch { } }
        public ValueTask DisposeAsync()
        { RequireNotCurrent(); lock (gate) closing = true; closeStart.TrySetResult(); return new(closeCompletion.Task); }
        private async Task CloseAsync()
        {
            if (metadataOnly) { await CloseMetadataOnlyAsync().ConfigureAwait(false); return; }
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                if (keyProducer is not null) try { await keyProducer.ConfigureAwait(false); } catch { }
                await output.DisposeAsync().ConfigureAwait(false); await input.DisposeAsync().ConfigureAwait(false);
                if (keyRead is not null) await keyRead.DisposeAsync().ConfigureAwait(false);
                Exception? crypto = null;
                try { await aes.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { crypto ??= error; ObserveRetirement(error); }
                try { await hash.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { crypto ??= error; ObserveRetirement(error); }
                if (crypto is not null) ExceptionDispatchInfo.Capture(crypto).Throw();
                await projection.DisposeAsync().ConfigureAwait(false);
                lock (gate) if (retirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                Zero(ref wire); Zero(ref key); Zero(ref nonce); Zero(ref cipher); Zero(ref tag); Zero(ref plain);
                Zero(ref aad); Zero(ref digest); Zero(ref trailing); Zero(ref presence);
                envelope = null; metadata = null; context = null; known = null;
            }
            catch (Exception error) { first = error; ObserveRetirement(error); }
            if (first is null) closeCompletion.TrySetResult(); else closeCompletion.TrySetException(first);
        }
        private static void Zero(ref byte[]? bytes) { if (bytes is { } actual) CryptographicOperations.ZeroMemory(actual); bytes = null; }
        private sealed class CryptoSlot<T> : IAsyncDisposable where T : class, IDisposable
        {
            private readonly PhotoContent owner; private readonly object gate = new();
            private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task closeRunner;
            private Task<T>? factory; private T? actual; private bool attempted, returned;
            internal CryptoSlot(PhotoContent owner) { this.owner = owner; closeRunner = CloseAsync(); }
            internal Task<T> CreateAsync(Func<T> actualFactory)
            {
                TaskCompletionSource start; Task<T> result;
                lock (gate)
                {
                    if (factory is not null || closeStart.Task.IsCompleted) throw PhotoHeld();
                    start = new(TaskCreationOptions.RunContinuationsAsynchronously); result = ProduceAsync(start.Task, actualFactory); factory = result;
                }
                start.TrySetResult(); return result;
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
                    else if (attempted && !returned) throw PhotoHeld();
                    completion.TrySetResult();
                }
                catch (Exception error) { owner.ObserveRetirement(error); completion.TrySetException(error); }
            }
        }
    }
}
