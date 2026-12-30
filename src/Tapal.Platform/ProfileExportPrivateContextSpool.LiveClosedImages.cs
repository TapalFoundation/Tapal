using System.Security.Cryptography;
using Tapal.Core.Contracts;

namespace Tapal.Platform;

internal sealed partial class PhotoContextSpool
{
    private Task? liveClosedImageCheckpoint;
    private Frame? liveClosedImageCommand;
    private bool liveClosedImageCheckpointStarted, liveClosedImageDirectoryReady;
    private long liveClosedImagePrefixEnd, liveClosedImageCount;
    private int liveClosedImageDirectoryTape = -1;

    // One actual image-prefix checkpoint, after the image producer has joined.
    // Scratch2/3 carry its sorted directory; material4 remains appendable. The
    // final material freeze still resets both scratch tapes and builds tape5.
    internal Task PrepareLiveClosedImageDirectoryAsync(object exactPhotoOwner, CancellationToken token)
    {
        RequirePhotoOwner(exactPhotoOwner); RequireNotCurrentUse();
        Admission<bool> admitted;
        lock (gate)
        {
            if (liveClosedImageCheckpoint is not null) return liveClosedImageCheckpoint;
            RequireAdmission(token); RequireMaterialContextReadIdle();
            if (!created || !contextFrozen || materialFrozen ||
                consumer is { Active: true } || consumer?.Actual is { IsCompleted: false }) throw Held();
            schedule.ReservePhotoLiveClosedImageReadOwner(this); // Before all new command/control factories.
            admitted = ReserveCommandLocked(-1, frame => BuildLiveClosedImageDirectoryAsync(frame, token), token);
            liveClosedImageCheckpointStarted = true; liveClosedImageCheckpoint = admitted.Actual;
        }
        admitted.Start.TrySetResult(); return admitted.Actual;
    }

    private async Task<bool> BuildLiveClosedImageDirectoryAsync(Frame frame, CancellationToken token)
    {
        schedule.RequirePhotoLiveClosedImageReadOwner(this);
        long facts;
        lock (gate)
        {
            if (!ReferenceEquals(command, frame) || !IsCurrentCommand(frame) || materialFrozen || !contextFrozen) throw Held();
            liveClosedImagePrefixEnd = Tape(4).PrivateContextLength(this); facts = materialFacts;
            liveClosedImageCommand = frame;
        }
        try
        {
            await ResetScratchAsync(frame, 2, token).ConfigureAwait(false);
            await ResetScratchAsync(frame, 3, token).ConfigureAwait(false);
            long offset = 0, ordinal = 0, images = 0;
            while (offset < liveClosedImagePrefixEnd)
            {
                var h = await ReadPrefixAsync(frame, 4, offset, headerA!, token).ConfigureAwait(false);
                if (h.Ordinal != ordinal++ || (ushort)h.Kind < 32 || h.Length > liveClosedImagePrefixEnd - offset) throw Held();
                if (h.Kind == FactKind.ClosedImageMaterial)
                {
                    if (checked(images + 1) > budget.MaximumMaterialIndexes) throw Held();
                    EncodeIndex(indexA!, MakeIndex(h, headerA!, offset, 32, false));
                    await WriteTapeAsync(frame, 2, indexA!, token).ConfigureAwait(false); images++;
                }
                offset = checked(offset + h.Length);
            }
            if (offset != liveClosedImagePrefixEnd || ordinal != facts ||
                Tape(4).PrivateContextLength(this) != liveClosedImagePrefixEnd) throw Held();
            await FreezeTapeAsync(frame, 2, token).ConfigureAwait(false);
            var sorted = await SortDirectoryAsync(frame, 4, images, token).ConfigureAwait(false);
            // Reject duplicate image native keys in one source namespace rather
            // than selecting an arbitrary closed record from an equal group.
            for (long at = 1; at < images; at++)
            {
                await ReadFullyAsync(frame, sorted, checked((at - 1) * IndexBytes), indexA!, token).ConfigureAwait(false);
                await ReadFullyAsync(frame, sorted, checked(at * IndexBytes), indexB!, token).ConfigureAwait(false);
                var first = DecodeIndex(indexA!); var second = DecodeIndex(indexB!);
                if (first.Kind != 32 || second.Kind != 32 ||
                    await CompareIndexAsync(frame, 4, first, second, token).ConfigureAwait(false) >= 0 ||
                    first.Namespace == second.Namespace &&
                    await CompareNativeAsync(frame, 4, first.NativeOffset, first.NativeLength,
                        second.NativeOffset, second.NativeLength, token).ConfigureAwait(false) == 0) throw Held();
            }
            lock (gate)
            {
                liveClosedImageCount = images; liveClosedImageDirectoryTape = sorted;
                liveClosedImageDirectoryReady = true;
            }
            return true;
        }
        finally { lock (gate) liveClosedImageCommand = null; }
    }

    // Used only by Stage4's new bounded read command. Copied offsets/native
    // names cannot supply this retained actual frame/owner relationship.
    internal void RequireLiveClosedImageStageRead(ProfileExportPrivateStage exactStage, long exactPrefixEnd)
    {
        registry.RequirePhotoContextSpool(this); schedule.RequirePhotoLiveClosedImageReadOwner(this);
        lock (gate)
        {
            if (!ReferenceEquals(Tape(4), exactStage) || !contextFrozen || materialFrozen || closing ||
                !liveClosedImageCheckpointStarted || exactPrefixEnd != liveClosedImagePrefixEnd ||
                liveClosedImageCommand is not { Active: true, Command: true } actual ||
                !ReferenceEquals(command, actual) || !IsCurrentCommand(actual)) throw Held();
        }
    }

    private void RequireLiveClosedImageDirectory()
    {
        schedule.RequirePhotoLiveClosedImageReadOwner(this);
        if (!created || !contextFrozen || materialFrozen || closing || !liveClosedImageDirectoryReady ||
            liveClosedImageCheckpoint is not { IsCompletedSuccessfully: true } ||
            liveClosedImageDirectoryTape is not (2 or 3) ||
            Tape(liveClosedImageDirectoryTape).PrivateContextLength(this) != checked(liveClosedImageCount * IndexBytes) ||
            Tape(4).PrivateContextLength(this) < liveClosedImagePrefixEnd) throw Held();
    }

    internal sealed partial class ContextRead
    {
        // Current namespace only. False means no entry in this exact private
        // checkpoint; it is not an absent-source or output-disposition grant.
        internal Task<bool> LookupLiveClosedImageAsync(ReadOnlyMemory<byte> nativeComponents,
            Func<LiveClosedImageObservation, CancellationToken, Task> actualBorrower, CancellationToken token)
        {
            Require(); spool.RequireNotCurrentCommand(); ArgumentNullException.ThrowIfNull(actualBorrower);
            if (materialScope is null) throw Held();
            ValidateNative(nativeComponents.Span); spool.RequireLiveClosedImageDirectory();
            // Distinct copy high-water, additional to current source/comparison
            // and copied-fact pools. Admit the key before array/frame factories.
            spool.schedule.ReservePhotoLiveClosedImageLookupDestinations(spool, nativeComponents.Length, 1);
            return RunContextCommandAsync(-1, async command =>
            {
                Require(); spool.RequireLiveClosedImageDirectory();
                byte[]? ownedKey = null; LiveClosedImageObservation? observation = null;
                lock (spool.gate)
                {
                    if (!ReferenceEquals(spool.command, command) || !spool.IsCurrentCommand(command) ||
                        spool.liveClosedImageCommand is not null) throw Held();
                    spool.liveClosedImageCommand = command;
                }
                try
                {
                    ownedKey = new byte[nativeComponents.Length]; nativeComponents.Span.CopyTo(ownedKey);
                    ValidateNative(ownedKey);
                    var key = new LookupKey(32, 0, 0, ReadOnlyMemory<byte>.Empty, 0, ReadOnlyMemory<byte>.Empty, ownedKey);
                    long low = 0, high = spool.liveClosedImageCount;
                    while (low < high)
                    {
                        var middle = low + (high - low) / 2;
                        await spool.ReadFullyAsync(command, spool.liveClosedImageDirectoryTape,
                            checked(middle * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                        var candidate = DecodeIndex(spool.indexA!);
                        if (await spool.CompareLookupAsync(command, 4, candidate, key, token).ConfigureAwait(false) < 0)
                            low = middle + 1;
                        else high = middle;
                    }
                    if (low == spool.liveClosedImageCount) return false;
                    await spool.ReadFullyAsync(command, spool.liveClosedImageDirectoryTape,
                        checked(low * IndexBytes), spool.indexA!, token).ConfigureAwait(false);
                    var image = DecodeIndex(spool.indexA!);
                    if (await spool.CompareLookupAsync(command, 4, image, key, token).ConfigureAwait(false) != 0) return false;
                    if (image.Kind != 32 || image.Namespace != 0 || image.Offset < 0 ||
                        image.Length > spool.liveClosedImagePrefixEnd - image.Offset) throw Held();
                    ProfileTransferPhotoObservedMediaType? actualMedia = null;
                    var summaryRead = spool.ReadClosedImageSummaryAsync(command, image, token, value => actualMedia = value); command.Child = summaryRead;
                    var summary = await summaryRead.ConfigureAwait(false);
                    var reference = spool.registry.PackReference(ProfileTransferAssetRootKind.ContactPhotoCache,
                        summary.Header.RecordOrdinal, summary.Header.Type);
                    if (reference.ArchiveOperationNamespace != spool.archiveNamespace) throw Held();
                    observation = LiveClosedImageObservation.Reserve(this, command, image.Offset, reference, summary, actualMedia ?? throw Held());
                    var actual = actualBorrower(observation, token); command.Child = actual;
                    await actual.ConfigureAwait(false); return true;
                }
                finally
                {
                    observation?.Close(command);
                    if (ownedKey is not null) CryptographicOperations.ZeroMemory(ownedKey);
                    ownedKey = null;
                    lock (spool.gate) spool.liveClosedImageCommand = null;
                }
            }, token);
        }

        // Inert actual closed-record data, scoped to the true callback command.
        // This never replaces a source-facing RecordProducer/receipt issuer.
        internal sealed class LiveClosedImageObservation
        {
            private ContextRead? read;
            private readonly Frame command;
            private readonly long imageFactOffset;
            private ProfileTransferAssetRecordReference? reference;
            private ProfileTransferAssetRecordSummary? summary;
            private readonly ProfileTransferPhotoObservedMediaType observedMedia;
            private LiveClosedImageObservation(ContextRead read, Frame command, long imageFactOffset,
                ProfileTransferAssetRecordReference reference, ProfileTransferAssetRecordSummary summary,
                ProfileTransferPhotoObservedMediaType observedMedia)
            { this.read = read; this.command = command; this.imageFactOffset = imageFactOffset; this.reference = reference; this.summary = summary; this.observedMedia = observedMedia; }
            internal static LiveClosedImageObservation Reserve(ContextRead read, Frame command, long imageFactOffset,
                ProfileTransferAssetRecordReference reference, ProfileTransferAssetRecordSummary summary,
                ProfileTransferPhotoObservedMediaType observedMedia) =>
                new(read, command, imageFactOffset, reference, summary, observedMedia);
            internal void RequireCurrent()
            {
                var actual = read ?? throw Held(); actual.Require(); actual.spool.RequireLiveClosedImageDirectory();
                if (!ReferenceEquals(actual.spool.command, command) || !actual.spool.IsCurrentCommand(command) ||
                    !ReferenceEquals(actual.spool.liveClosedImageCommand, command)) throw Held();
            }
            internal void RequireActualRegistry(ProfileExportOutputRegistry exact)
            { RequireCurrent(); if (!ReferenceEquals(read!.spool.registry, exact)) throw Held(); }
            internal long ImageFactOffset { get { RequireCurrent(); return imageFactOffset; } }
            internal ProfileTransferPhotoObservedMediaType ObservedMediaType { get { RequireCurrent(); return observedMedia; } }
            internal ProfileTransferAssetRecordReference ImageReference { get { RequireCurrent(); return reference ?? throw Held(); } }
            internal ProfileTransferAssetRecordSummary CopyClosedSummary() { RequireCurrent(); return summary ?? throw Held(); }
            internal void Close(Frame exact)
            {
                if (!ReferenceEquals(command, exact)) throw Held();
                read = null; reference = null; summary = null;
            }
        }
    }
}
