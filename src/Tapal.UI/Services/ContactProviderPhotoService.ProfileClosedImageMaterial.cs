using System.Buffers.Binary;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;
using FrameWire = Tapal.Platform.ProfileExportPrivateContextFrame;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    // This result is image-only custody data. Other files are counted explicitly;
    // it never certifies sidecar authentication, pairing or complete-profile export.
    internal sealed record PhotoImageMaterialCaptureResult(
        ProfileManagedBlobSourceRead.CensusObservation ActualInventory,
        long ActualClosedImages, long PendingOtherFiles);

    // Only this service's configured root and genuine retained read may issue a
    // native image fact. A supplied path, census DTO or finished-record DTO cannot.
    // This prerequisite remains inactive until the export coordinator invokes it.
    internal Task<PhotoImageMaterialCaptureResult> CaptureProfileClosedImageMaterialsAsync(
        ProfileMutationReadLease actualRead, ProfileManagedBlobSourceRead.CensusBudget finiteBudget,
        ProfileExportOutputRegistry actualRegistry, PhotoContextSpool actualSpool,
        Func<ProfileManagedBlobSourceRead.CensusEntry,
            ProfileExportOutputRegistry.AssetPackProducer.RecordProducer> actualReservedRecord,
        CancellationToken token,
        Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,
            CancellationToken, Task>? actualClosedRecordBorrower = null,
        Func<ProfileManagedBlobSourceRead.CensusEntry, IReadOnlyList<string>, CancellationToken, Task>? actualBeforeRecord = null)
    {
        ArgumentNullException.ThrowIfNull(actualRead); ArgumentNullException.ThrowIfNull(finiteBudget);
        ArgumentNullException.ThrowIfNull(actualRegistry); ArgumentNullException.ThrowIfNull(actualSpool);
        ArgumentNullException.ThrowIfNull(actualReservedRecord);
        PhotoSource actual; lock (profilePhotoGate) actual = profilePhotoSource ?? throw PhotoHeld();
        return actual.CaptureClosedImagesAsync(actualRead, finiteBudget, actualRegistry, actualSpool,
            actualReservedRecord, actualClosedRecordBorrower, actualBeforeRecord, token);
    }

    private sealed partial class PhotoSource
    {
        internal int MeasureCapturedImageComparisonPath(ProfileMutationReadLease actualRead,
            ProfileManagedBlobSourceRead.CensusEntry actualEntry)
        {
            actualRead.RequireCurrentOwnership(participant, owner);
            _ = ClosedImageMaterial.MeasureActualNativeComponents(actualEntry);
            return checked(root.Length + 2 + actualEntry.RelativeComponents[0].Length + actualEntry.RelativeComponents[1].Length);
        }
        internal void CopyCapturedImageComparisonPath(ProfileMutationReadLease actualRead,
            ProfileManagedBlobSourceRead.CensusEntry actualEntry, Span<char> destination)
        {
            if (destination.Length != MeasureCapturedImageComparisonPath(actualRead, actualEntry)) throw PhotoHeld();
            root.AsSpan().CopyTo(destination); var at = root.Length;
            destination[at++] = Path.DirectorySeparatorChar;
            actualEntry.RelativeComponents[0].AsSpan().CopyTo(destination[at..]); at += actualEntry.RelativeComponents[0].Length;
            destination[at++] = Path.DirectorySeparatorChar;
            actualEntry.RelativeComponents[1].AsSpan().CopyTo(destination[at..]);
        }
        internal async Task<PhotoImageMaterialCaptureResult> CaptureClosedImagesAsync(
            ProfileMutationReadLease read, ProfileManagedBlobSourceRead.CensusBudget finiteBudget,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            Func<ProfileManagedBlobSourceRead.CensusEntry,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer> reserveRecord,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,
                CancellationToken, Task>? closedBorrower,
            Func<ProfileManagedBlobSourceRead.CensusEntry, IReadOnlyList<string>, CancellationToken, Task>? beforeRecord,
            CancellationToken token)
        {
            read.RequireCurrentOwnership(participant, owner);
            var child = new CensusPhysical(this, read); Retain(child);
            Exception? first = null; PhotoImageMaterialCaptureResult? result = null;
            try
            {
                read.RetainPhysicalOwner(child); // Before census/source/native factories.
                child.Reserve(root, finiteBudget);
                await spool.RunMaterialCaptureAsync(owner, async cancellation =>
                {
                    result = await read.RunRetainedAsync(participant, owner,
                        () => child.RunClosedImagesAsync(registry, spool, reserveRecord, closedBorrower, beforeRecord, cancellation),
                        cancellation).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
            }
            catch (Exception error) { first = error; if (registry.IsRecordedCaptureRetirement(error)) child.ObserveRetirement(error); else child.ObserveBody(error); }
            finally { child.FinishReservation(); }
            try { await child.DisposeAsync().ConfigureAwait(false); Retire(child); }
            catch (Exception error) { child.ObserveRetirement(error); first ??= error; }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return result ?? throw PhotoHeld();
        }
    }

    private sealed partial class CensusPhysical
    {
        internal async Task<PhotoImageMaterialCaptureResult> RunClosedImagesAsync(
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            Func<ProfileManagedBlobSourceRead.CensusEntry,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer> reserveRecord,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,
                CancellationToken, Task>? closedBorrower,
            Func<ProfileManagedBlobSourceRead.CensusEntry, IReadOnlyList<string>, CancellationToken, Task>? beforeRecord,
            CancellationToken token)
        {
            long copied = 0, pending = 0;
            var inventory = await RunAsync(async (entry, file, leaf, cancellation) =>
            {
                if (entry.Directory) return;
                if (PhotoContent.Classify(entry) != PhotoContentKind.Image)
                { pending = checked(pending + 1); return; }
                if (file is null || census is null) throw PhotoHeld();
                var input = census.ReserveBorrowedLeaf(entry, file, leaf);
                var ordinal = spool.ObserveNextMaterialFactOrdinal(source.ActualOwner);
                var nativeLength = ClosedImageMaterial.MeasureActualNativeComponents(entry);
                var physicalLength = input.PhysicalLength;
                if (physicalLength <= 0 || physicalLength > MaxPhotoBytes || physicalLength != entry.PhysicalLength)
                    throw PhotoHeld();
                // Fixed owned controls and the complete source/frame/copy overlap
                // are admitted before either helper or record factory. The existing
                // source owner separately charges its actual arrays as allocated.
                var frameCeiling = checked(FrameWire.HeaderBytes + 6 * FrameWire.DescriptorBytes + nativeLength + 10 + 32);
                var comparisonPayload = beforeRecord is null ? 0L : checked(32L + 2L * source.MeasureCapturedImageComparisonPath(read, entry));
                var extraPayload = checked(nativeLength + 32L + frameCeiling + 64L * 6 + ClosedImageMaterial.SummaryPayloadBytes + comparisonPayload);
                input.ReserveWorkingBytes(checked(extraPayload + ClosedImageMaterial.ReferenceDestinations * IntPtr.Size));
                spool.ReserveMaterialSourceFrameDestinations(source.ActualOwner,
                    checked(physicalLength + 1 + 32 + 128 + 65536 + 32 + extraPayload),
                    ClosedImageMaterial.ReferenceDestinations);
                var material = new ClosedImageMaterial(source, read, entry, input, registry, spool,
                    ordinal, nativeLength, frameCeiling);
                leaf.Retain(material); // Actual child custody before every content/output factory.
                if (await material.CaptureAsync(reserveRecord, closedBorrower, beforeRecord, cancellation).ConfigureAwait(false))
                    copied = checked(copied + 1);
                // Leaf retirement joins this exact child before traversal advances.
                // No retained list of RecordProducer objects is created per image.
            }, token).ConfigureAwait(false);
            if (inventory.ObservedFiles != checked(copied + pending)) throw PhotoHeld();
            return new(inventory, copied, pending);
        }
    }

    // Privately issued by the exact live image leaf. This only supplies the
    // full scalar comparison key used by the existing raw source index; it is
    // not a path/source/output grant and cannot outlive that real borrower.
    internal sealed class PhotoImageSourceKeyBorrow : IReadOnlyList<string>
    {
        private readonly ClosedImageMaterial actual;
        internal PhotoImageSourceKeyBorrow(object owner)
        { actual = owner as ClosedImageMaterial ?? throw PhotoHeld(); actual.RequireComparisonKeyIssue(); }
        public int Count { get { _ = actual.RequireCapturedComparisonKey(this); return 1; } }
        public string this[int index]
        { get { var key = actual.RequireCapturedComparisonKey(this); if (index != 0) throw PhotoHeld(); return key; } }
        public IEnumerator<string> GetEnumerator() { yield return this[0]; }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ClosedImageMaterial : IAsyncDisposable
    {
        // Logical scalar/reference destination bounds, not a CLR heap or GC proof.
        internal const long SummaryPayloadBytes = 64L * sizeof(char) + 4L * sizeof(long) + 2 + sizeof(int);
        // PhotoContent always constructs DocumentProjection -> ForComposer;
        // its queued owner eagerly allocates4096 invocation backing slots even
        // for this image route. Keep these in addition to the fixed controls.
        private const int ProjectionInvocationReferenceSlots = 4096;
        internal const int ReferenceDestinations = 272 + ProjectionInvocationReferenceSlots;
        private readonly object gate = new();
        private readonly PhotoSource source;
        private readonly ProfileMutationReadLease read;
        private readonly ProfileExportOutputRegistry registry;
        private readonly PhotoContextSpool spool;
        private ProfileManagedBlobSourceRead.CensusEntry? entry;
        private ProfileManagedBlobSourceRead.Census.BorrowedLeafRead? input;
        private ProfileExportOutputRegistry.AssetPackProducer.RecordProducer? output;
        private PhotoContent? content;
        private readonly long ordinal;
        private readonly int nativeLength, frameCeiling;
        private readonly TaskCompletionSource closeStart = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task closeRunner;
        private static readonly AsyncLocal<ImageFrame?> active = new();
        private Task<bool>? producer;
        private Task? recordClose, append, closedRecordBorrow, beforeRecordBorrow;
        private byte[]? native, digest, frame;
        private string? comparisonKey;
        private PhotoImageSourceKeyBorrow? sourceKeyBorrow;
        private FrameWire.Field[]? fields;
        private ProfileTransferAssetRecordSummary? actualSummary;
        private PhotoContentObservation? actualContent;
        private Exception? body, retirement;
        private bool closing;

        internal ClosedImageMaterial(PhotoSource source, ProfileMutationReadLease read,
            ProfileManagedBlobSourceRead.CensusEntry entry,
            ProfileManagedBlobSourceRead.Census.BorrowedLeafRead input,
            ProfileExportOutputRegistry registry, PhotoContextSpool spool,
            long ordinal, int nativeLength, int frameCeiling)
        {
            this.source = source; this.read = read; this.entry = entry; this.input = input;
            this.registry = registry; this.spool = spool; this.ordinal = ordinal;
            this.nativeLength = nativeLength; this.frameCeiling = frameCeiling;
            closeRunner = CloseAsync(); // Cached blocked close exists before factories.
        }
        private sealed class ImageFrame(ClosedImageMaterial owner, ImageFrame? parent)
        { internal readonly ClosedImageMaterial Owner = owner; internal readonly ImageFrame? Parent = parent; internal bool Live; }

        internal static int MeasureActualNativeComponents(ProfileManagedBlobSourceRead.CensusEntry actual)
        {
            if (actual.Directory || PhotoContent.Classify(actual) != PhotoContentKind.Image) throw PhotoHeld();
            var count = 2; var length = 2;
            for (var index = 0; index < count; index++)
            {
                var component = actual.RelativeComponents[index];
                foreach (var character in component) if (character > 0x7f || character == 0 || character is '/' or '\\') throw PhotoHeld();
                length = checked(length + 4 + component.Length);
            }
            return length;
        }
        internal Task<bool> CaptureAsync(
            Func<ProfileManagedBlobSourceRead.CensusEntry,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer> reserveRecord,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,
                CancellationToken, Task>? closedBorrower,
            Func<ProfileManagedBlobSourceRead.CensusEntry, IReadOnlyList<string>, CancellationToken, Task>? beforeRecord, CancellationToken token)
        {
            RequireNotCurrent(); (input ?? throw PhotoHeld()).RequireCurrent();
            TaskCompletionSource start; Task<bool> actual;
            lock (gate)
            {
                if (closing || producer is not null) throw PhotoHeld(); token.ThrowIfCancellationRequested();
                var invocation = new ImageFrame(this, active.Value);
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                actual = ProduceAsync(invocation, start.Task, reserveRecord, closedBorrower, beforeRecord, token); producer = actual;
            }
            start.TrySetResult(); return actual;
        }
        private async Task<bool> ProduceAsync(ImageFrame invocation, Task start,
            Func<ProfileManagedBlobSourceRead.CensusEntry,
                ProfileExportOutputRegistry.AssetPackProducer.RecordProducer> reserveRecord,
            Func<ProfileManagedBlobSourceRead.CensusEntry, ProfileExportOutputRegistry.AssetPackProducer.RecordProducer,
                CancellationToken, Task>? closedBorrower,
            Func<ProfileManagedBlobSourceRead.CensusEntry, IReadOnlyList<string>, CancellationToken, Task>? beforeRecord,
            CancellationToken token)
        {
            Exception? first = null; var copied = false;
            try
            {
                await start.ConfigureAwait(false); invocation.Live = true; active.Value = invocation;
                try
                {
                    RequireCurrent(); var actualEntry = entry ?? throw PhotoHeld();
                    if (beforeRecord is not null)
                    {
                        // The exact configured root and actual retained leaf
                        // issue the raw SQL comparison spelling. Both local and
                        // global credits were admitted before these factories.
                        comparisonKey = string.Create(source.MeasureCapturedImageComparisonPath(read, actualEntry), this,
                            static (destination, owner) => owner.source.CopyCapturedImageComparisonPath(owner.read, owner.entry!, destination));
                        sourceKeyBorrow = new PhotoImageSourceKeyBorrow(this);
                        beforeRecordBorrow = beforeRecord(actualEntry, sourceKeyBorrow, token) ?? throw PhotoHeld();
                        await beforeRecordBorrow.ConfigureAwait(false);
                    }
                    output = reserveRecord(actualEntry) ?? throw PhotoHeld(); output.RequireRegistry(registry);
                    if (output.Reference.Root != ProfileTransferAssetRootKind.ContactPhotoCache ||
                        output.Reference.Type != ProfileTransferAssetType.PhotoImage) throw PhotoHeld();
                    content = new(source, read, actualEntry, input!, output, PhotoContentKind.Image);
                    actualContent = await content.CaptureAsync(static (_, _) => Task.CompletedTask, token).ConfigureAwait(false);
                    if (actualContent.Phase != PhotoContentPhase.CopiedRecord || actualContent.Kind != PhotoContentKind.Image ||
                        !ReferenceEquals(actualContent.Entry, actualEntry) || !ReferenceEquals(actualContent.Record, output.Reference) ||
                        actualContent.Terminal is null || actualContent.ImageContentType is null) throw PhotoHeld();
                }
                catch (Exception error) { first = error; ObserveBody(error); }
                if (first is null)
                {
                    try
                    {
                        // Finish is body data; only the actual cached source-facing
                        // close qualifies the retained immutable header/terminal.
                        recordClose = CloseRecordAsync(output!); await recordClose.ConfigureAwait(false);
                    }
                    catch (Exception error) { ObserveRetirement(error); }
                }
                Exception? debt; lock (gate) debt = retirement;
                if (first is null && debt is null)
                {
                    try
                    {
                        RequireCurrent(); actualSummary = output!.RequireClosedSummary(registry);
                        if (actualSummary.Header.RecordOrdinal != output.Reference.RecordOrdinal ||
                            actualSummary.Header.Type != ProfileTransferAssetType.PhotoImage ||
                            actualSummary.Terminal != actualContent!.Terminal ||
                            actualSummary.Terminal.ActualPlaintextLength != actualContent.PlaintextLength ||
                            actualSummary.Terminal.PlaintextSha256 != actualContent.PlaintextSha256) throw PhotoHeld();
                        // The actual same retained leaf and genuine cached closed
                        // producer, not an inert summary, reach the existing receipt
                        // receiver. Retain/join this exact callback before retirement.
                        if (closedBorrower is not null)
                        {
                            closedRecordBorrow = closedBorrower(entry!, output, token) ?? throw PhotoHeld();
                            await closedRecordBorrow.ConfigureAwait(false);
                        }
                        EncodeActualFrame();
                        append = spool.AppendClosedImageAsync(source.ActualOwner, output, frame!, token);
                        await append.ConfigureAwait(false); copied = true;
                    }
                    catch (Exception error) { first = error; ObserveBody(error); }
                }
            }
            finally
            {
                try { active.Value = invocation.Parent; }
                catch (Exception error) { ObserveRetirement(error); }
                invocation.Live = false;
            }
            // Join-only B is owned by cached Dispose and the actual census leaf;
            // it does not replace the first content/copy A inside this producer.
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
            return copied;
        }
        private void EncodeActualFrame()
        {
            RequireCurrent(); var actualEntry = entry ?? throw PhotoHeld();
            if (MeasureActualNativeComponents(actualEntry) != nativeLength || actualSummary is null || actualContent is null)
                throw PhotoHeld();
            native = new byte[nativeLength]; digest = new byte[32]; fields = new FrameWire.Field[6];
            BinaryPrimitives.WriteUInt16LittleEndian(native, 2); var at = 2;
            foreach (var component in actualEntry.RelativeComponents)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(native.AsSpan(at), checked((uint)component.Length)); at += 4;
                foreach (var character in component) native[at++] = checked((byte)character);
            }
            if (at != native.Length) throw PhotoHeld();
            var sha = actualSummary.Terminal.PlaintextSha256;
            if (sha.Length != 64) throw PhotoHeld();
            for (var index = 0; index < digest.Length; index++) digest[index] = checked((byte)(Hex(sha[2 * index]) << 4 | Hex(sha[2 * index + 1])));
            var type = actualContent.ImageContentType;
            if (type is not ("image/jpeg" or "image/png" or "image/gif" or "image/webp" or "image/bmp")) throw PhotoHeld();
            fields[0] = FrameWire.Field.NativeComponents(native);
            fields[1] = FrameWire.Field.TextValue(type, 3);
            fields[2] = new(4, 3, 0, 0, null, digest);
            fields[3] = FrameWire.Field.Integer((byte)actualSummary.Header.ReferenceDisposition);
            fields[4] = FrameWire.Field.Integer(actualSummary.Header.PortableContentSchemaVersion);
            fields[5] = FrameWire.Field.Integer(actualSummary.Terminal.ActualContentChunkCount);
            var length = FrameWire.Measure(fields); if (length > frameCeiling) throw PhotoHeld();
            frame = new byte[length]; FrameWire.Begin(frame, (ushort)PhotoContextSpool.FactKind.ClosedImageMaterial, 6,
                ordinal, sourceNamespace: 0, sourceRole: 5);
            BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), 4u | 16u);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(112), actualSummary.Header.RecordOrdinal);
            BinaryPrimitives.WriteInt64LittleEndian(frame.AsSpan(128), actualSummary.Terminal.ActualPlaintextLength);
            spool.CopyMaterialCaptureNonce(source.ActualOwner, frame.AsSpan(32, 16));
            FrameWire.WriteFields(frame, fields);
        }
        private static int Hex(char value) => value is >= '0' and <= '9' ? value - '0' :
            value is >= 'a' and <= 'f' ? value - 'a' + 10 : throw PhotoHeld();
        internal void RequireComparisonKeyIssue()
        { RequireCurrent(); if (comparisonKey is null || sourceKeyBorrow is not null || closing) throw PhotoHeld(); }
        internal string RequireCapturedComparisonKey(PhotoImageSourceKeyBorrow exact)
        {
            RequireCurrent();
            if (!ReferenceEquals(sourceKeyBorrow, exact) || comparisonKey is null || closing) throw PhotoHeld();
            return comparisonKey;
        }
        private void RequireCurrent()
        {
            read.RequireCurrentOwnership(source.ActualParticipant, source.ActualOwner);
            (input ?? throw PhotoHeld()).RequireCurrent();
            for (var item = active.Value; item is not null; item = item.Parent)
                if (item.Live && ReferenceEquals(item.Owner, this)) return;
            throw PhotoHeld();
        }
        private void RequireNotCurrent()
        {
            for (var item = active.Value; item is not null; item = item.Parent)
                if (item.Live && ReferenceEquals(item.Owner, this)) throw PhotoHeld();
        }
        private void ObserveBody(Exception error)
        { if (registry.IsRecordedCaptureRetirement(error)) { ObserveRetirement(error); return; }
            lock (gate) body ??= error; try { read.RecordBodyFailure(error); } catch { } }
        private void ObserveRetirement(Exception error)
        { lock (gate) retirement ??= error; try { read.RecordRetirementFailure(error); } catch { } }
        public ValueTask DisposeAsync()
        { RequireNotCurrent(); lock (gate) closing = true; closeStart.TrySetResult(); return new(closed.Task); }
        private async Task CloseAsync()
        {
            Exception? first = null;
            try
            {
                await closeStart.Task.ConfigureAwait(false); Task? actual; lock (gate) actual = producer;
                if (actual is not null) try { await actual.ConfigureAwait(false); } catch { /* Actual A held separately. */ }
                if (beforeRecordBorrow is not null) try { await beforeRecordBorrow.ConfigureAwait(false); } catch { /* Actual A/B retained. */ }
                if (closedRecordBorrow is not null) try { await closedRecordBorrow.ConfigureAwait(false); } catch { /* Actual A/B retained. */ }
                if (append is not null) try { await append.ConfigureAwait(false); } catch { /* Actual copy task settled. */ }
                // The spool's stages copy source frames before SDK I/O and their
                // actual command settles before this zero. Native output buffers
                // remain their own stage custody through any later physical B.
                if (content is not null) await content.DisposeAsync().ConfigureAwait(false);
                else
                {
                    if (output is not null) { recordClose ??= CloseRecordAsync(output); await recordClose.ConfigureAwait(false); }
                    if (input is not null) await input.DisposeAsync().ConfigureAwait(false);
                }
                lock (gate) if (retirement is { } debt) ExceptionDispatchInfo.Capture(debt).Throw();
                Zero(ref frame); Zero(ref native); Zero(ref digest);
                if (fields is { } actualFields) Array.Clear(actualFields); fields = null;
                actualSummary = null; actualContent = null; content = null; output = null; entry = null; input = null;
                sourceKeyBorrow = null; comparisonKey = null;
            }
            catch (Exception error) { first = error; ObserveRetirement(error); }
            if (first is null) closed.TrySetResult(); else closed.TrySetException(first);
        }
        private static async Task CloseRecordAsync(ProfileExportOutputRegistry.AssetPackProducer.RecordProducer actual) =>
            await actual.DisposeAsync().ConfigureAwait(false);
        private static void Zero(ref byte[]? actual)
        { if (actual is { } bytes) CryptographicOperations.ZeroMemory(bytes); actual = null; }
    }
}
