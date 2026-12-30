using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;
using FrameWire = Tapal.Platform.ProfileExportPrivateContextFrame;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    internal sealed record PhotoAuthenticatedSidecarMaterialCaptureResult(
        ProfileManagedBlobSourceRead.CensusObservation ActualInventory,
        long ActualAuthenticatedSidecars, long PendingImages, long PendingOtherFiles,
        long SidecarsNeedingSourceUriRelation, long SidecarsWithoutImageDigest);

    // Copied comparison data under the genuine still-live sidecar child. This
    // view grants no source read, native access, output record or complete pair.
    internal interface IPhotoAuthenticatedSidecarBorrow
    {
        void RequireCurrent();
        ContactProviderPhotoCacheMetadata ActualMetadata { get; }
        ProfileTransferPhotoArchiveData ProjectedMetadata { get; }
        ProfileTransferPhotoPresence FieldPresence(int ordinal);
        void RequireActualSource(ProfileMutationReadLease exactRead, object exactPhotoOwner,
            ProfileExportOutputRegistry exactRegistry, PhotoContextSpool exactSpool);
        int ImageNativeComponentByteLength { get; }
        void CopyImageNativeComponents(Span<byte> admittedDestination);
        void ReserveComparisonWorkingDestinations(long payloadBytes, int referenceDestinations);
        void RetainActualComparison(IAsyncDisposable actualComparison);
        void RecordActualComparisonRetirement(IAsyncDisposable exactComparison, Exception actualError);
    }

    internal Task<PhotoAuthenticatedSidecarMaterialCaptureResult> CaptureProfileAuthenticatedSidecarMaterialsAsync(
        ProfileMutationReadLease actualRead, ProfileManagedBlobSourceRead.CensusBudget finiteBudget,
        ProfileExportOutputRegistry actualRegistry, PhotoContextSpool actualSpool,
        Func<IPhotoAuthenticatedSidecarBorrow, CancellationToken, Task> actualMetadataBorrower,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(finiteBudget);
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualSpool);
        ArgumentNullException.ThrowIfNull(actualMetadataBorrower);
        PhotoSource actual; lock (profilePhotoGate) actual = profilePhotoSource ?? throw PhotoHeld();
        return actual.CaptureDeferredSidecarsAsync(actualRead, finiteBudget, actualRegistry, actualSpool,
            actualMetadataBorrower, token);
    }
    private sealed partial class PhotoSource
    {
        internal async Task<PhotoAuthenticatedSidecarMaterialCaptureResult> CaptureDeferredSidecarsAsync(
            ProfileMutationReadLease read, ProfileManagedBlobSourceRead.CensusBudget budget,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            Func<IPhotoAuthenticatedSidecarBorrow, CancellationToken, Task> borrower, CancellationToken token)
        {
            read.RequireCurrentOwnership(participant, owner);
            registry.RequirePhotoContextSpool(spool);
            CensusPhysical? child = null;
            Exception? first = null;
            PhotoAuthenticatedSidecarMaterialCaptureResult? result = null;
            try
            {
                await spool.RunMaterialCaptureAsync(owner, async cancellation =>
                {
                    spool.ReserveMaterialSourceFrameDestinations(owner,
                        DeferredSidecarMaterial.SourceControlBytes, DeferredSidecarMaterial.SourceControlReferences);
                    child = new CensusPhysical(this, read);
                    Retain(child);
                    read.RetainPhysicalOwner(child);
                    child.Reserve(root, budget);
                    result = await read.RunRetainedAsync(participant, owner,
                        () => child.RunDeferredSidecarsAsync(registry, spool, borrower, cancellation),
                        cancellation).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first = error;
                if (child is not null)
                {
                    if (registry.IsRecordedCaptureRetirement(error)) child.ObserveRetirement(error);
                    else child.ObserveBody(error);
                }
            }
            finally { child?.FinishReservation(); }
            if (child is not null)
            {
                try { await child.DisposeAsync().ConfigureAwait(false); Retire(child); }
                catch (Exception error)
                {
                    child.ObserveRetirement(error);
                    registry.RecordRetirementFailure(error);
                    first ??= error;
                }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw PhotoHeld();
        }
    }
    private sealed partial class CensusPhysical
    {
        internal async Task<PhotoAuthenticatedSidecarMaterialCaptureResult> RunDeferredSidecarsAsync(
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            Func<IPhotoAuthenticatedSidecarBorrow, CancellationToken, Task> borrower, CancellationToken token)
        {
            long sidecars = 0, images = 0, other = 0, uri = 0, weak = 0;
            var inventory = await RunAsync(async (entry, file, leaf, cancellation) =>
            {
                if (entry.Directory) return;
                var kind = PhotoContent.Classify(entry);
                if (kind != PhotoContentKind.AuthenticatedSidecar)
                { if (kind == PhotoContentKind.Image) images = checked(images + 1); else other = checked(other + 1); return; }
                if (file is null || census is null) throw PhotoHeld();
                var input = census.ReserveBorrowedLeaf(entry, file, leaf);
                var length = input.PhysicalLength;
                if (length <= 0 || length > DeferredSidecarMaterial.MaximumCanonicalSidecarWireBytes || length != entry.PhysicalLength) throw PhotoHeld();
                var nativeLength = DeferredSidecarMaterial.MeasureNative(entry);
                var frameCeiling = checked(FrameWire.HeaderBytes + 14 * FrameWire.DescriptorBytes + nativeLength + length + 20);
                // Wire/cipher/plain, envelope/model strings, modeled immutable
                // fields, key/AAD, controls and private frame/copy overlaps.
                // The metadata-only constructor does not create a queued projection.
                var ownedPayload = checked(12 * length + frameCeiling + nativeLength +
                    DeferredSidecarMaterial.SourceControlBytes + 16384 + 20);
                input.ReserveWorkingBytes(checked(ownedPayload + DeferredSidecarMaterial.ReferenceDestinations * IntPtr.Size));
                spool.ReserveMaterialSourceFrameDestinations(source.ActualOwner, ownedPayload,
                    DeferredSidecarMaterial.ReferenceDestinations);
                var material = new DeferredSidecarMaterial(source, read, entry, input, registry, spool,
                    spool.ObserveNextMaterialFactOrdinal(source.ActualOwner), nativeLength, checked((int)frameCeiling),
                    checked(3 * length + 4096));
                leaf.Retain(material);
                var observed = await material.CaptureAsync(borrower, cancellation).ConfigureAwait(false);
                if (observed.Stored)
                {
                    sidecars = checked(sidecars + 1);
                    if (observed.SourceUriPresent) uri = checked(uri + 1);
                    if (observed.MissingDigest) weak = checked(weak + 1);
                }
            }, token).ConfigureAwait(false);
            if (inventory.ObservedFiles != checked(sidecars + images + other)) throw PhotoHeld();
            return new(inventory, sidecars, images, other, uri, weak);
        }
    }

    private sealed partial class PhotoContent
    {
        private readonly bool metadataOnly;
        private readonly long metadataArrayCeiling;
        private readonly ProfileExportOutputRegistry? metadataRegistry;
        private long metadataAllocatedBytes;
        // This exact private mode owns authentication only. Neither output nor
        // queued projection is constructed or invoked along this route.
        internal PhotoContent(PhotoSource source, ProfileMutationReadLease read,
            ProfileManagedBlobSourceRead.CensusEntry entry,
            ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input,
            ProfileExportOutputRegistry registry, long admittedArrayCeiling)
        {
            this.source = source; this.read = read; this.entry = entry; this.input = input;
            output = null!; projection = null!; kind = PhotoContentKind.AuthenticatedSidecar;
            metadataOnly = true; metadataArrayCeiling = admittedArrayCeiling; metadataRegistry = registry;
            aes = new(this); hash = new(this); closeRunner = CloseAsync();
        }
        internal Task<PhotoContentObservation> CaptureMetadataOnlyAsync(
            Func<PhotoContentObservation, CancellationToken, Task> actualBorrower, CancellationToken token)
        {
            input.RequireCurrent(); RequireNotCurrent(); ArgumentNullException.ThrowIfNull(actualBorrower);
            if (!metadataOnly) throw PhotoHeld();
            TaskCompletionSource start; Task<PhotoContentObservation> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (producer is not null || closing) throw PhotoHeld();
                var frame = new ContentFrame(this, current.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceMetadataOnlyAsync(frame, start.Task, actualBorrower, token);
                frame.Actual = actual; producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        internal void RequireActualMetadataObservation(PhotoContentObservation observed)
        {
            RequireCurrent();
            if (!metadataOnly || !ReferenceEquals(known, observed) ||
                observed.Phase != PhotoContentPhase.AuthenticatedContent ||
                observed.Kind != PhotoContentKind.AuthenticatedSidecar || !ReferenceEquals(observed.Entry, entry) ||
                !ReferenceEquals(observed.ActualMetadata, metadata) || observed.PortableMetadata is null ||
                observed.Record is not null || observed.Terminal is not null) throw PhotoHeld();
        }
        private async Task<PhotoContentObservation> ProduceMetadataOnlyAsync(ContentFrame frame, Task start,
            Func<PhotoContentObservation, CancellationToken, Task> actualBorrower, CancellationToken token)
        {
            Exception? first = null;
            try
            {
                await start.ConfigureAwait(false); frame.Live = true; current.Value = frame; RequireCurrent();
                input.ResetToBeginning(); var length = input.PhysicalLength;
                if (length <= 0 || length > DeferredSidecarMaterial.MaximumCanonicalSidecarWireBytes || entry.PhysicalLength != length || Classify(entry) != PhotoContentKind.AuthenticatedSidecar) throw PhotoHeld();
                Allocate(ref wire, checked((int)length)); Allocate(ref trailing, 1); Allocate(ref digest, 32);
                for (var offset = 0; offset < wire!.Length; )
                {
                    var count = await input.ReadAsync(wire.AsMemory(offset, Math.Min(65536, wire.Length - offset)), token).ConfigureAwait(false);
                    if (count == 0) throw new EndOfStreamException("The actual authenticated sidecar ended before its observed length.");
                    offset += count;
                }
                if (await input.ReadAsync(trailing!, token).ConfigureAwait(false) != 0) throw PhotoHeld();
                // AAD comes solely from the genuine configured census entry's
                // image-relative name. No sibling reopen or caller path exists.
                var imageName = entry.RelativeComponents[1][..^5];
                context = ReservePhotoCaptureContext(entry.RelativeComponents[0] + "/" + imageName, source.ActualOwner);
                envelope = context.ReadEnvelope(wire);
                DecodeMetadataExact(ref nonce, envelope.Nonce, 12); Decode(ref cipher, envelope.Ciphertext, null);
                DecodeMetadataExact(ref tag, envelope.Tag, 16);
                keyRead = PlatformSecretReadAccess.Reserve(context.Store, context.KeyName);
                keyProducer = keyRead.ReadAsync(token); string? encoded;
                try { encoded = await keyProducer.ConfigureAwait(false); }
                catch
                {
                    // Actual existing-key close distinguishes a returned producer
                    // restoration B from its separately retained provider body A.
                    try { await keyRead.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception debt) { ObserveMetadataRetirement(debt); }
                    throw;
                }
                if (string.IsNullOrWhiteSpace(encoded))
                    throw new InvalidDataException("The existing photo metadata key has an empty encoding.");
                DecodeMetadataExact(ref key, encoded, 32); Allocate(ref plain, cipher!.Length);
                var actualPlain = plain ?? throw PhotoHeld();
                Allocate(ref aad, Encoding.UTF8.GetByteCount(context.Context)); Encoding.UTF8.GetBytes(context.Context.AsSpan(), aad);
                var actualAes = await aes.CreateAsync(() => new AesGcm(key!, 16)).ConfigureAwait(false);
                actualAes.Decrypt(nonce!, cipher!, tag!, actualPlain, aad!);
                Allocate(ref presence, 13); metadata = context.ReadMetadata(actualPlain, presence!);
                var projected = ProjectMetadata(metadata, presence!);
                var hasher = await hash.CreateAsync(() => IncrementalHash.CreateHash(HashAlgorithmName.SHA256)).ConfigureAwait(false);
                hasher.AppendData(actualPlain); if (hasher.GetHashAndReset(digest!) != 32) throw PhotoHeld();
                known = new(entry, kind, PhotoContentPhase.AuthenticatedContent, projected, metadata,
                    PlaintextLength: actualPlain.Length, PlaintextSha256: Convert.ToHexStringLower(digest!));
                actualObservationConsumer = actualBorrower(known, token) ?? throw PhotoHeld();
                await actualObservationConsumer.ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first = error;
                if (metadataRegistry!.IsRecordedCaptureRetirement(error)) ObserveMetadataRetirement(error);
                else ObserveBody(error);
            }
            finally
            {
                try { current.Value = frame.Parent; } catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
                frame.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known ?? throw PhotoHeld();
        }
        private void DecodeMetadataExact(ref byte[]? destination, string encoded, int expected)
        {
            // Fixed nonce/tag/key destinations are bounded before allocation.
            var letters = 0; var padding = 0;
            foreach (var character in encoded)
            { if (character is ' ' or '\t' or '\r' or '\n') continue; letters = checked(letters + 1); if (character == '=') padding++; }
            if (letters % 4 != 0 || padding > 2 || checked(letters / 4 * 3 - padding) != expected) throw InvalidBase64();
            Decode(ref destination, encoded, expected);
        }
        private void ObserveMetadataRetirement(Exception error)
        { ObserveRetirement(error); metadataRegistry!.RecordRetirementFailure(error); }
        private async Task CloseMetadataOnlyAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { }
                actual = null;
                if (keyProducer is not null) try { await keyProducer.ConfigureAwait(false); } catch { }
                // All actual producers have settled. Independent closes are all
                // attempted; unknown B keeps every connected owned destination.
                try { await input.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
                if (keyRead is not null)
                    try { await keyRead.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
                try { await aes.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
                try { await hash.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
                lock (gate) first ??= retirement;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                Zero(ref wire); Zero(ref key); Zero(ref nonce); Zero(ref cipher); Zero(ref tag); Zero(ref plain);
                Zero(ref aad); Zero(ref digest); Zero(ref trailing); Zero(ref presence);
                envelope = null; metadata = null; context = null; known = null;
                keyRead = null; keyProducer = null; actualObservationConsumer = null; producer = null;
            }
            catch (Exception error) { first ??= error; ObserveMetadataRetirement(error); }
            if (first is null) closeCompletion.TrySetResult(); else closeCompletion.TrySetException(first);
        }
    }

    private sealed class DeferredSidecarMaterial : IAsyncDisposable
    {
        internal static readonly long MaximumCanonicalSidecarWireBytes = Array.MaxLength - 4096L;
        // Fixed controls plus the explicit model snapshot/field arrays and
        // existing-key operation resource roster; no 4096 queued backing slots.
        internal const int SourceControlBytes = 16384;
        internal const int SourceControlReferences = 512;
        internal const int ReferenceDestinations = SourceControlReferences + 512 + 2 * 13 + 2 * 14 + 8;
        private readonly object gate = new();
        private readonly PhotoSource source;
        private readonly ProfileMutationReadLease read;
        private readonly ProfileExportOutputRegistry registry;
        private readonly PhotoContextSpool spool;
        private ProfileManagedBlobSourceRead.CensusEntry? entry;
        private ProfileManagedBlobSourceRead.Census.BorrowedLeafRead? input;
        private PhotoContent? content;
        private PhotoContentObservation? observed;
        private readonly long ordinal, arrayCeiling;
        private readonly int nativeLength, frameCeiling;
        private byte[]? native, frame, cached, expires;
        private FrameWire.Field[]? fields;
        private MetadataBorrow? currentBorrow;
        private IAsyncDisposable? actualComparison;
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private static readonly AsyncLocal<SidecarFrame?> active = new();
        private Task<StoredSidecar>? producer;
        private Task? append, borrowed;
        private Exception? body, retirement;
        private bool closing;
        internal readonly record struct StoredSidecar(bool Stored, bool SourceUriPresent, bool MissingDigest);
        internal DeferredSidecarMaterial(PhotoSource source, ProfileMutationReadLease read,
            ProfileManagedBlobSourceRead.CensusEntry entry,
            ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool, long ordinal,
            int nativeLength, int frameCeiling, long arrayCeiling)
        {
            this.source = source; this.read = read; this.entry = entry; this.input = input; this.registry = registry; this.spool = spool;
            this.ordinal = ordinal; this.nativeLength = nativeLength; this.frameCeiling = frameCeiling; this.arrayCeiling = arrayCeiling;
            closeRunner = CloseAsync();
        }
        private sealed class SidecarFrame(DeferredSidecarMaterial owner, SidecarFrame? parent)
        { internal readonly DeferredSidecarMaterial Owner = owner; internal readonly SidecarFrame? Parent = parent; internal bool Live; }
        private sealed class MetadataBorrow(DeferredSidecarMaterial owner) : IPhotoAuthenticatedSidecarBorrow
        {
            internal readonly DeferredSidecarMaterial ActualOwner = owner;
            public void RequireCurrent()
            { ActualOwner.RequireCurrent(); if (!ReferenceEquals(ActualOwner.currentBorrow, this)) throw PhotoHeld(); ActualOwner.content!.RequireActualMetadataObservation(ActualOwner.observed!); }
            public ContactProviderPhotoCacheMetadata ActualMetadata
            { get { RequireCurrent(); return ActualOwner.observed!.ActualMetadata ?? throw PhotoHeld(); } }
            public ProfileTransferPhotoArchiveData ProjectedMetadata
            { get { RequireCurrent(); return ActualOwner.observed!.PortableMetadata ?? throw PhotoHeld(); } }
            public ProfileTransferPhotoPresence FieldPresence(int ordinal)
            { RequireCurrent(); if ((uint)ordinal >= 13) throw PhotoHeld(); return ProjectedMetadata.Fields[ordinal].Presence; }
            public void RequireActualSource(ProfileMutationReadLease exactRead, object exactPhotoOwner,
                ProfileExportOutputRegistry exactRegistry, PhotoContextSpool exactSpool)
            {
                RequireCurrent();
                if (!ReferenceEquals(ActualOwner.read, exactRead) || !ReferenceEquals(ActualOwner.source.ActualOwner, exactPhotoOwner) ||
                    !ReferenceEquals(ActualOwner.registry, exactRegistry) || !ReferenceEquals(ActualOwner.spool, exactSpool)) throw PhotoHeld();
                exactRegistry.RequirePhotoContextSpool(exactSpool);
            }
            public int ImageNativeComponentByteLength
            { get { RequireCurrent(); return MeasureNative(ActualOwner.entry ?? throw PhotoHeld()); } }
            public void CopyImageNativeComponents(Span<byte> admittedDestination)
            { RequireCurrent(); ActualOwner.CopyActualNativeComponents(admittedDestination); }
            public void ReserveComparisonWorkingDestinations(long payloadBytes, int referenceDestinations)
            {
                RequireCurrent();
                if (payloadBytes < 0 || referenceDestinations < 0) throw PhotoHeld();
                lock (ActualOwner.gate) if (ActualOwner.actualComparison is not null) throw PhotoHeld();
                ActualOwner.input!.ReserveWorkingBytes(checked(payloadBytes + (long)referenceDestinations * IntPtr.Size));
            }
            public void RetainActualComparison(IAsyncDisposable actual)
            {
                RequireCurrent(); ArgumentNullException.ThrowIfNull(actual);
                lock (ActualOwner.gate)
                {
                    if (ActualOwner.actualComparison is not null) throw PhotoHeld();
                    ActualOwner.actualComparison = actual; // Retain before comparison effects or copied destinations.
                }
            }
            public void RecordActualComparisonRetirement(IAsyncDisposable exact, Exception error)
            {
                RequireCurrent();
                lock (ActualOwner.gate) if (!ReferenceEquals(ActualOwner.actualComparison, exact)) throw PhotoHeld();
                ActualOwner.ObserveRetirement(error);
            }
        }
        internal static void RequireIssuedBorrow(IPhotoAuthenticatedSidecarBorrow borrowed,
            ProfileMutationReadLease exactRead, object exactPhotoOwner,
            ProfileExportOutputRegistry exactRegistry, PhotoContextSpool exactSpool)
        {
            if (borrowed is not MetadataBorrow actual) throw PhotoHeld();
            actual.RequireActualSource(exactRead, exactPhotoOwner, exactRegistry, exactSpool);
        }
        // A later exact row copy is admitted only for the privately installed
        // aggregate while this original metadata/source loan remains live.
        internal static void ReserveAdditionalComparisonDestinations(IPhotoAuthenticatedSidecarBorrow borrowed,
            IAsyncDisposable exactAggregate, long payloadBytes, int referenceDestinations)
        {
            if (borrowed is not MetadataBorrow actual || payloadBytes < 0 || referenceDestinations < 0) throw PhotoHeld();
            actual.RequireCurrent();
            lock (actual.ActualOwner.gate)
                if (!ReferenceEquals(actual.ActualOwner.actualComparison, exactAggregate)) throw PhotoHeld();
            actual.ActualOwner.input!.ReserveWorkingBytes(checked(payloadBytes + (long)referenceDestinations * IntPtr.Size));
        }
        internal static int MeasureNative(ProfileManagedBlobSourceRead.CensusEntry actual)
        {
            if (PhotoContent.Classify(actual) != PhotoContentKind.AuthenticatedSidecar) throw PhotoHeld();
            var length = 2;
            for (var index = 0; index < 2; index++)
            {
                var component = actual.RelativeComponents[index]; var end = index == 1 ? component.Length - 5 : component.Length;
                for (var character = 0; character < end; character++)
                    if (component[character] > 0x7f || component[character] == 0 || component[character] is '/' or '\\') throw PhotoHeld();
                length = checked(length + 4 + end);
            }
            return length;
        }
        internal Task<StoredSidecar> CaptureAsync(Func<IPhotoAuthenticatedSidecarBorrow, CancellationToken, Task> borrower, CancellationToken token)
        {
            RequireNotCurrent(); input!.RequireCurrent(); TaskCompletionSource start; Task<StoredSidecar> actual;
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); if (closing || producer is not null) throw PhotoHeld();
                var invocation = new SidecarFrame(this, active.Value); start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(invocation, start.Task, borrower, token); producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<StoredSidecar> ProduceAsync(SidecarFrame invocation, Task start,
            Func<IPhotoAuthenticatedSidecarBorrow, CancellationToken, Task> borrower, CancellationToken token)
        {
            Exception? first = null; StoredSidecar result = default;
            try
            {
                await start.ConfigureAwait(false); invocation.Live = true; active.Value = invocation; RequireCurrent();
                content = new(source, read, entry!, input!, registry, arrayCeiling);
                await content.CaptureMetadataOnlyAsync(async (actual, cancellation) => {
                    RequireCurrent(); content.RequireActualMetadataObservation(actual); observed = actual;
                    currentBorrow = new(this);
                    try { borrowed = borrower(currentBorrow, cancellation) ?? throw PhotoHeld(); await borrowed.ConfigureAwait(false); }
                    finally { currentBorrow = null; }
                    EncodeActualFrame();
                    append = spool.AppendDeferredSidecarAsync(source.ActualOwner, frame!, cancellation); await append.ConfigureAwait(false);
                    var data = actual.PortableMetadata!;
                    result = new(true, data.Fields[12].Presence == ProfileTransferPhotoPresence.Present,
                        data.Fields[8].Presence is ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Null);
                }, token).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                first = error;
                if (registry.IsRecordedCaptureRetirement(error)) ObserveRetirement(error); else ObserveBody(error);
            }
            finally
            {
                try { active.Value = invocation.Parent; } catch (Exception error) { ObserveRetirement(error); first ??= error; }
                invocation.Live = false;
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return result;
        }
        private void EncodeActualFrame()
        {
            RequireCurrent(); var actualEntry = entry ?? throw PhotoHeld(); var actual = observed ?? throw PhotoHeld();
            content!.RequireActualMetadataObservation(actual); var data = actual.PortableMetadata ?? throw PhotoHeld();
            if (data.Fields.Count != 13 ||
                data.Fields[6].Presence is not (ProfileTransferPhotoPresence.Absent or ProfileTransferPhotoPresence.Present) ||
                data.Fields[6].Presence == ProfileTransferPhotoPresence.Absent && data.Fields[6].Timestamp != default ||
                MeasureNative(actualEntry) != nativeLength) throw PhotoHeld();
            native = new byte[nativeLength]; fields = new FrameWire.Field[14];
            CopyActualNativeComponents(native); uint states = 0;
            for (var index = 0; index < 13; index++)
            {
                var value = data.Fields[index]; var presence = (byte)value.Presence; states |= (uint)presence << (2 * index);
                if (index == 5) fields[index] = FrameWire.Field.Integer(value.Integer, presence);
                else if (index is 6 or 7)
                {
                    byte[]? date = null;
                    if (presence == 3)
                    {
                        date = new byte[10]; BinaryPrimitives.WriteInt64LittleEndian(date, value.Timestamp.Ticks);
                        BinaryPrimitives.WriteInt16LittleEndian(date.AsSpan(8), checked((short)value.Timestamp.Offset.TotalMinutes));
                        if (index == 6) cached = date; else expires = date;
                    }
                    fields[index] = new(presence is 0 or 1 ? (byte)0 : (byte)5, presence, 0, 0, null, date is null ? ReadOnlyMemory<byte>.Empty : date);
                }
                else if (index >= 9) fields[index] = new(6, presence, 0, 0, null, default);
                else fields[index] = FrameWire.Field.TextValue(value.Text, presence);
            }
            fields[13] = FrameWire.Field.NativeComponents(native); var length = FrameWire.Measure(fields);
            if (length > frameCeiling) throw PhotoHeld(); frame = new byte[length];
            FrameWire.Begin(frame, (ushort)PhotoContextSpool.FactKind.DeferredSidecarMaterial, 14, ordinal, 0, 5);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(144), states); frame[148] = 1; // Actual AES-GCM source authentication only.
            spool.CopyMaterialCaptureNonce(source.ActualOwner, frame.AsSpan(32, 16)); FrameWire.WriteFields(frame, fields);
        }
        private void CopyActualNativeComponents(Span<byte> admittedDestination)
        {
            RequireCurrent(); var actual = entry ?? throw PhotoHeld();
            if (MeasureNative(actual) != admittedDestination.Length) throw PhotoHeld();
            BinaryPrimitives.WriteUInt16LittleEndian(admittedDestination, 2); var at = 2;
            for (var index = 0; index < 2; index++)
            {
                var component = actual.RelativeComponents[index];
                var end = index == 1 ? component.Length - 5 : component.Length;
                BinaryPrimitives.WriteUInt32LittleEndian(admittedDestination[at..], checked((uint)end)); at += 4;
                for (var character = 0; character < end; character++) admittedDestination[at++] = checked((byte)component[character]);
            }
            if (at != admittedDestination.Length) throw PhotoHeld();
        }
        private void RequireCurrent()
        {
            read.RequireCurrentOwnership(source.ActualParticipant, source.ActualOwner); input!.RequireCurrent();
            for (var item = active.Value; item is not null; item = item.Parent)
                if (item.Live && ReferenceEquals(item.Owner, this)) return;
            throw PhotoHeld();
        }
        private void RequireNotCurrent()
        { for (var item = active.Value; item is not null; item = item.Parent)
                if (item.Live && ReferenceEquals(item.Owner, this)) throw PhotoHeld(); }
        private void ObserveBody(Exception error)
        { lock (gate) body ??= error; read.RecordBodyFailure(error); registry.RecordBodyFailure(error); }
        private void ObserveRetirement(Exception error)
        { lock (gate) retirement ??= error; read.RecordRetirementFailure(error); registry.RecordRetirementFailure(error); }
        public ValueTask DisposeAsync()
        { RequireNotCurrent(); lock (gate) closing = true; closeStart.TrySetResult(); return new(closed.Task); }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false);
                Task? actual;
                lock (gate) actual = producer;
                if (actual is not null)
                    try { await actual.ConfigureAwait(false); } catch { }
                actual = null;
                if (append is not null)
                    try { await append.ConfigureAwait(false); } catch { }
                if (actualComparison is not null)
                    try { await actualComparison.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; ObserveRetirement(error); }
                try
                {
                    if (content is not null) await content.DisposeAsync().ConfigureAwait(false);
                    else if (input is not null) await input.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; ObserveRetirement(error); }
                lock (gate) first ??= retirement;
                if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                Zero(ref frame); Zero(ref native); Zero(ref cached); Zero(ref expires);
                if (fields is { } actualFields) Array.Clear(actualFields);
                fields = null;
                content = null; observed = null; currentBorrow = null; actualComparison = null; entry = null; input = null;
                producer = null; append = null; borrowed = null;
            }
            catch (Exception error) { first = error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
        private static void Zero(ref byte[]? actual)
        {
            if (actual is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            actual = null;
        }
    }
}
