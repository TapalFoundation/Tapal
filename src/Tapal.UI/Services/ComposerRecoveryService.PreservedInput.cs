// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using System.Text;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class ComposerRecoveryService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<ComposerPreservedInputArchive> preservedInputDocument;
    private enum PreservedCommitKind { Stage, SelectCurrent, ManagedStage, ManagedFinish }
    private sealed record PreservedCommit(PreservedCommitKind Kind,
        PreservedInputOperation? Operation = null, PreservedInputAcknowledgement? Acknowledgement = null,
        PreservedInputCheckOperation.ManagedInputAction? ManagedAction = null);

    // Reservation captures raw strings and complete attachment contents before any
    // await. A/B then live in immutable canonical strings, not borrowed editor bytes.
    // No key, path, producer or implicit save is entered by this method.
    internal PreservedInputOperation ReservePreservedInputs(ComposerRecoverySnapshot original,
        ComposerRecoverySnapshot current, CancellationToken token)
    {
        var a = CaptureForActualServiceOperation(original, token);
        try
        {
            // The protocol needs guard r+1 and selected r+2. Refuse exhaustion
            // before any producer/write, retaining both original editor inputs.
            if (a.Snapshot.Revision > long.MaxValue - 2) throw Held();
            var b = CaptureForActualServiceOperation(current, token);
            try
            {
                var pair = ComposerRecoveryCodec.CapturePreservedPair(a.Snapshot, b.Snapshot, token);
                return new(this, pair, a.Snapshot.RecoveryId!, a.Snapshot.Revision);
            }
            catch (Exception body) { a.RecordBodyFailure(body); b.RecordBodyFailure(body); throw; }
            finally { b.Dispose(); }
        }
        catch (Exception body) { a.RecordBodyFailure(body); throw; }
        finally { a.Dispose(); }
    }

    internal PreservedInputCheckOperation ReservePreservedInputCheck() => new(this);

    internal sealed class PreservedInputAcknowledgement
    {
        private readonly IReceiptOrigin origin;
        private readonly ComposerRecoveryService owner;
        internal ComposerPreservedPair Pair { get; }
        internal ComposerPreservedInputReference Reference { get; }
        internal string GuardRecoveryId { get; }
        internal long GuardRevision { get; }
        internal string ArchiveRecordIdentity { get; }
        internal long ArchiveRevision { get; }
        // A later selection owns these actual original reads/tasks, including faults.
        internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? SelectionRead { get; private set; }
        internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? SelectionReadTask { get; private set; }
        internal Task<ComposerRecoverySnapshot>? SelectionTask { get; private set; }
        internal ComposerRecoverySnapshot? KnownSelected { get; private set; }
        internal void RetainKnownSelected(ComposerRecoverySnapshot value) => KnownSelected = value;
        private Task<ComposerRecoverySnapshot>? actualSelectionTask;
        private Task? selectionSettlement;

        internal PreservedInputAcknowledgement(ComposerRecoveryService owner, IReceiptOrigin origin,
            ComposerRecoverySnapshot guarded, ComposerPreservedPair pair,
            IObservedDocumentState<ComposerPreservedInputArchive> archive)
        {
            this.owner = owner; this.origin = origin; Pair = pair;
            Reference = guarded.PreservedInput as ComposerPreservedInputReference ?? throw Held();
            GuardRecoveryId = guarded.RecoveryId!; GuardRevision = guarded.Revision;
            ArchiveRecordIdentity = archive.Record.RecordIdentity!;
            ArchiveRevision = archive.Record.Revision!.Value;
        }

        internal void RequireOriginal(ComposerRecoveryService service)
        {
            if (!ReferenceEquals(owner, service) || !ReferenceEquals(origin.Acknowledgement, this) ||
                origin is not (PreservedInputOperation or PreservedInputCheckOperation) ||
                origin.FullTask?.IsCompletedSuccessfully != true) throw Held();
        }

        // This is a separately chosen action. Repeated calls join one actual task;
        // they cannot retry an uncertain selection or mint another draft identity.
        internal Task<ComposerRecoverySnapshot> SelectCurrentAsync(CancellationToken token)
        {
            lock (origin.AdmissionGate)
            {
                if (origin.IsClosing || !origin.AllowsLegacySelection) throw Held();
                RequireOriginal(owner);
                if (SelectionTask is not null) return SelectionTask;
                var completion = new TaskCompletionSource<ComposerRecoverySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                SelectionTask = completion.Task;
                selectionSettlement = SettleOriginalTaskAsync(() => owner.RunActualAttachmentProducerAsync(() =>
                    ProfileDocumentMutationOwnership.RunAsync(owner, () => owner.SelectPreservedCurrentCoreAsync(this, token), token)),
                    actual => actualSelectionTask = actual, completion);
                return SelectionTask;
            }
        }

        internal async Task RequireCurrentArchiveAsync(CancellationToken token)
        {
            RequireOriginal(owner);
            SelectionRead = owner.preservedInputDocument.Store.ReserveRead();
            SelectionReadTask = SelectionRead.StartAsync(token);
            var read = await SelectionReadTask;
            RequireClean(SelectionRead, SelectionReadTask);
            var actual = RequireObserved(read);
            if (actual.Record.State != VersionedDocumentState.Active ||
                actual.Record.RecordIdentity != ArchiveRecordIdentity || actual.Record.Revision != ArchiveRevision ||
                actual.Record.ImmutablePayload is not ComposerPreservedInputArchive.Legacy { Pair: var pair } || pair != Pair) throw Held();
        }
    }

    internal interface IReceiptOrigin
    {
        object AdmissionGate { get; }
        bool IsClosing { get; }
        bool AllowsLegacySelection { get; }
        Task? FullTask { get; }
        PreservedInputAcknowledgement? Acknowledgement { get; }
    }

    internal sealed class PreservedInputOperation : IAsyncDisposable, IReceiptOrigin
    {
        internal readonly ComposerRecoveryService owner;
        internal readonly ComposerPreservedPair pair;
        private readonly string originalId;
        private readonly long originalRevision;
        private readonly string archiveIdentity = Guid.NewGuid().ToString("N");
        private readonly object gate = new();
        private Task<PreservedInputAcknowledgement>? full;
        private Task<PreservedInputAcknowledgement>? actualStartTask;
        private Task? close;
        private bool closing;
        private Task? startSettlement, closeSettlement, actualCloseTask;
        internal ComposerRecoverySnapshot? KnownGuard { get; private set; }
        internal void RetainKnownGuard(ComposerRecoverySnapshot value) => KnownGuard = value;
        internal Task<ComposerRecoverySnapshot>? GuardTask { get; private set; }
        internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveRead { get; private set; }
        internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveReadTask { get; private set; }
        internal IOriginalDocumentOperation<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChange { get; private set; }
        internal Task<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChangeTask { get; private set; }
        internal PreservedInputAcknowledgement? Acknowledgement { get; private set; }
        object IReceiptOrigin.AdmissionGate => gate;
        bool IReceiptOrigin.IsClosing => closing;
        bool IReceiptOrigin.AllowsLegacySelection => true;
        Task? IReceiptOrigin.FullTask => full;
        PreservedInputAcknowledgement? IReceiptOrigin.Acknowledgement => Acknowledgement;

        internal PreservedInputOperation(ComposerRecoveryService owner, ComposerPreservedPair pair,
            string originalId, long originalRevision)
        { this.owner = owner; this.pair = pair; this.originalId = originalId; this.originalRevision = originalRevision; }

        internal Task<PreservedInputAcknowledgement> StartAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (closing || owner.attachmentLifetime is null) throw Held();
                if (full is not null) return full;
                var completion = new TaskCompletionSource<PreservedInputAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
                full = completion.Task;
                startSettlement = SettleOriginalTaskAsync(() => owner.RunActualAttachmentProducerAsync(() =>
                    ProfileDocumentMutationOwnership.RunAsync(owner, () => StartCoreAsync(token), token)),
                    actual => actualStartTask = actual, completion);
                return full;
            }
        }

        private async Task<PreservedInputAcknowledgement> StartCoreAsync(CancellationToken token)
        {
            if (!owner.preservedInputDocument.IsConfiguredForCurrentProfile) throw Held();
            ArchiveRead = owner.preservedInputDocument.Store.ReserveRead();
            ArchiveReadTask = ArchiveRead.StartAsync(token);
            var read = await ArchiveReadTask;
            RequireClean(ArchiveRead, ArchiveReadTask);
            var expectedArchive = RequireObserved(read);
            if (expectedArchive.Record.State == VersionedDocumentState.Active || expectedArchive.Record.Revision == long.MaxValue)
                throw Held(); // Never evict another pair or stage an exhausted archive revision.
            var reference = new ComposerPreservedInputReference(ComposerPreservedInputContract.ReferenceSchemaVersion,
                archiveIdentity, ComposerPreservedPairWire.ComputeSha256(pair), originalId, originalRevision,
                expectedArchive.Record.RecordIdentity, expectedArchive.Record.Revision,
                ComposerPreservedInputPhase.Staged, ComposerRecoveryCodec.EncodePendingCurrent(pair));
            GuardTask = ProfileDocumentMutationOwnership.RunAsync(owner, () =>
            {
                var captured = owner.CapturePairSnapshot(pair, original: true, reference, token);
                try { return owner.CompareExchangeCoreAsync(originalId, originalRevision, captured, token,
                    preservation: new(PreservedCommitKind.Stage, this)); }
                catch (Exception body) { captured.RecordBodyFailure(body); captured.Dispose(); throw; }
            }, token);
            KnownGuard = await GuardTask; // Full original main task, including its lease retirement.
            var published = await ProfileDocumentMutationOwnership.RunAsync(owner,
                () => owner.WithPreservedMainExclusionAsync(KnownGuard, async () =>
            {
                ArchiveChange = owner.preservedInputDocument.Store.ReserveReplace(expectedArchive, archiveIdentity, new ComposerPreservedInputArchive.Legacy(pair));
                ArchiveChangeTask = ArchiveChange.StartAsync(token);
                var changed = await ArchiveChangeTask;
                RequireClean(ArchiveChange, ArchiveChangeTask);
                if (changed.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                    !ReferenceEquals(changed.MatchedOriginal, expectedArchive) || changed.PublishedAndVerified is not { } actual ||
                    !MatchesPair(actual, reference, pair)) throw Held();
                return actual;
            }, token), token);
            // Guard-alone, known publication, and readback before failed cleanup
            // are deliberately not acknowledgements. Both encompassing tasks returned.
            return Acknowledgement = new(owner, this, KnownGuard, pair, published);
        }

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                // Original configured producer/reader ancestry refuses self or
                // ancestor joins before either origin close can have an effect.
                owner.attachmentLifetime?.RequireNotCurrentProducerOrReader();
                closing = true; // Admission closes before any reentrant cleanup/body call.
                if (close is not null) return new(close);
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                closeSettlement = SettleOriginalTaskAsync(async () =>
                {
                    actualCloseTask = CloseAsync();
                    await actualCloseTask;
                    return true;
                }, static _ => { }, completion);
                return new(close);
            }
        }

        private async Task CloseAsync()
        {
            var failures = new List<Exception>();
            if (full is not null) try { await full; } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement?.SelectionTask is { } selected)
                try { await selected; } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement is { KnownSelected: { } known } receipt && receipt.SelectionTask?.IsCompletedSuccessfully != true)
                try { ComposerRecoveryCodec.ClearAttachments(known); } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement?.SelectionRead is { } selectionRead)
                try { await selectionRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (ArchiveChange is not null)
                try { await ArchiveChange.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (ArchiveRead is not null)
                try { await ArchiveRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (KnownGuard is not null)
                try { ComposerRecoveryCodec.ClearAttachments(KnownGuard); } catch (Exception error) { failures.Add(error); }
            ThrowFailures(failures);
        }
    }

    internal enum PreservedInputCheckDisposition
    { ArchiveAbsent, ArchiveRetired, ArchiveOnly, StagedOnly, PairVerified, Conflict,
        ManagedReady, ManagedStagedExpected, ManagedStagedTarget }

    internal sealed record PreservedInputCheck(PreservedInputCheckDisposition Disposition,
        ComposerRecoverySnapshot? Main, ComposerPreservedPair? Pair,
        PreservedInputAcknowledgement? Acknowledgement,
        ComposerPreservedInputArchive? Archive = null);

    internal sealed partial class PreservedInputCheckOperation : IAsyncDisposable, IReceiptOrigin
    {
        private readonly ComposerRecoveryService owner;
        private readonly object gate = new();
        private Task<PreservedInputCheck>? full;
        private Task<PreservedInputCheck>? actualStartTask;
        private Task? close;
        private bool closing;
        private Task? startSettlement, closeSettlement, actualCloseTask;
        internal ComposerRecoverySnapshot? Main { get; private set; }
        private IObservedDocumentState<ComposerPreservedInputArchive>? observedArchive;
        private ComposerPreservedPair? stagedPair;
        internal Task<PreservedInputAcknowledgement>? PublicationTask { get; private set; }
        private Task<PreservedInputAcknowledgement>? actualPublicationTask;
        private Task? publicationSettlement;
        internal IOriginalDocumentOperation<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChange { get; private set; }
        internal Task<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChangeTask { get; private set; }
        internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveRead { get; private set; }
        internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveReadTask { get; private set; }
        internal PreservedInputAcknowledgement? Acknowledgement { get; private set; }
        object IReceiptOrigin.AdmissionGate => gate;
        bool IReceiptOrigin.IsClosing => closing;
        bool IReceiptOrigin.AllowsLegacySelection => ManagedAction is null && editorReview is null;
        Task? IReceiptOrigin.FullTask => PublicationTask ?? (Task?)full;
        PreservedInputAcknowledgement? IReceiptOrigin.Acknowledgement => Acknowledgement;

        internal PreservedInputCheckOperation(ComposerRecoveryService owner) => this.owner = owner;
        internal Task<PreservedInputCheck> StartAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (closing || owner.attachmentLifetime is null) throw Held();
                if (full is not null) return full;
                var completion = new TaskCompletionSource<PreservedInputCheck>(TaskCreationOptions.RunContinuationsAsynchronously);
                full = completion.Task;
                startSettlement = SettleOriginalTaskAsync(() => owner.RunActualAttachmentProducerAsync(() =>
                    ProfileDocumentMutationOwnership.RunAsync(owner, () => CheckCoreAsync(token), token)),
                    actual => actualStartTask = actual, completion);
                return full;
            }
        }

        private async Task<PreservedInputCheck> CheckCoreAsync(CancellationToken token)
        {
            // Discover the known archive even when main is absent, retired,
            // prepared or conflicting. This method never retries a write.
            ArchiveRead = owner.preservedInputDocument.Store.ReserveRead();
            ArchiveReadTask = ArchiveRead.StartAsync(token);
            var read = await ArchiveReadTask;
            RequireClean(ArchiveRead, ArchiveReadTask);
            var archive = observedArchive = RequireObserved(read);
            Main = await owner.RunActualAttachmentProducerAsync(() =>
                ProfileDocumentMutationOwnership.RunAsync(owner, () =>
                    owner.ReadStateAsyncProfileDocumentCore2(token, observationOnly: true), token));
            var payload = archive.Record.ImmutablePayload;
            var pair = (payload as ComposerPreservedInputArchive.Legacy)?.Pair;
            PreservedInputCheck Result(PreservedInputCheckDisposition disposition,
                ComposerPreservedPair? originalPair = null, PreservedInputAcknowledgement? acknowledgement = null)
                => new(disposition, Main, originalPair, acknowledgement, payload);
            if (Main?.PreservedInput is ComposerManagedInputReference)
            {
                try
                {
                    var relation = ComposerRecoveryCodec.ValidateManagedPreservedLink(Main, archive.Record, token);
                    return Result(relation switch
                    {
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.Ready => PreservedInputCheckDisposition.ManagedReady,
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.ExpectedArchive => PreservedInputCheckDisposition.ManagedStagedExpected,
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.TargetArchive => PreservedInputCheckDisposition.ManagedStagedTarget,
                        _ => throw Held()
                    });
                }
                catch (InvalidDataException) { return Result(PreservedInputCheckDisposition.Conflict); }
            }
            if (Main?.PreservedInput is null)
                return Result(archive.Record.State switch
                {
                    VersionedDocumentState.Active => PreservedInputCheckDisposition.ArchiveOnly,
                    VersionedDocumentState.Retired => PreservedInputCheckDisposition.ArchiveRetired,
                    _ => PreservedInputCheckDisposition.ArchiveAbsent
                }, pair);
            if (Main.PreservedInput is not ComposerPreservedInputReference reference)
                return Result(PreservedInputCheckDisposition.Conflict, pair);
            if (reference.Phase != ComposerPreservedInputPhase.Staged)
                return Result(pair is not null && MatchesPair(archive, reference, pair)
                    ? PreservedInputCheckDisposition.PairVerified : PreservedInputCheckDisposition.Conflict, pair);
            var staged = stagedPair = ComposerRecoveryCodec.RecoverStagedPreservedPair(Main, token);
            if (archive.Record.State == VersionedDocumentState.Absent || archive.Record.State == VersionedDocumentState.Retired)
                return Result(PreservedInputCheckDisposition.StagedOnly, staged);
            if (pair != staged || !MatchesPair(archive, reference, staged))
                return Result(PreservedInputCheckDisposition.Conflict, staged);
            Acknowledgement = new(owner, this, Main, staged, archive);
            return Result(PreservedInputCheckDisposition.PairVerified, staged, Acknowledgement);
        }

        // Explicit chosen continuation after a completed observation. It uses
        // the staged operation ID and original A/B, not the latest editor input.
        internal Task<PreservedInputAcknowledgement> PublishStagedAsync(CancellationToken token)
        {
            lock (gate)
            {
                if (closing || ManagedAction is not null || editorReview is not null || full?.IsCompletedSuccessfully != true ||
                    full.Result.Disposition != PreservedInputCheckDisposition.StagedOnly ||
                    Main is null || stagedPair is null || observedArchive is null) throw Held();
                if (PublicationTask is not null) return PublicationTask;
                var completion = new TaskCompletionSource<PreservedInputAcknowledgement>(TaskCreationOptions.RunContinuationsAsynchronously);
                PublicationTask = completion.Task;
                publicationSettlement = SettleOriginalTaskAsync(() => owner.RunActualAttachmentProducerAsync(() =>
                    ProfileDocumentMutationOwnership.RunAsync(owner, () => PublishStagedCoreAsync(token), token)),
                    actual => actualPublicationTask = actual, completion);
                return PublicationTask;
            }
        }

        private async Task<PreservedInputAcknowledgement> PublishStagedCoreAsync(CancellationToken token)
        {
            var reference = Main!.PreservedInput as ComposerPreservedInputReference ?? throw Held();
            var expected = observedArchive!;
            var pair = stagedPair!;
            if (expected.Record.State == VersionedDocumentState.Active ||
                expected.Record.RecordIdentity != reference.ExpectedArchiveRecordIdentity ||
                expected.Record.Revision != reference.ExpectedArchiveRevision) throw Held();
            var published = await owner.WithPreservedMainExclusionAsync(Main, async () =>
            {
                ArchiveChange = owner.preservedInputDocument.Store.ReserveReplace(expected, reference.ArchiveRecordIdentity, new ComposerPreservedInputArchive.Legacy(pair));
                ArchiveChangeTask = ArchiveChange.StartAsync(token);
                var changed = await ArchiveChangeTask;
                RequireClean(ArchiveChange, ArchiveChangeTask);
                if (changed.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                    !ReferenceEquals(changed.MatchedOriginal, expected) || changed.PublishedAndVerified is not { } actual ||
                    !MatchesPair(actual, reference, pair)) throw Held();
                return actual;
            }, token);
            return Acknowledgement = new(owner, this, Main, pair, published);
        }

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                // Original configured producer/reader ancestry refuses self or
                // ancestor joins before either origin close can have an effect.
                owner.attachmentLifetime?.RequireNotCurrentProducerOrReader();
                closing = true; // Admission closes before any reentrant cleanup/body call.
                if (close is not null) return new(close);
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                closeSettlement = SettleOriginalTaskAsync(async () =>
                {
                    actualCloseTask = CloseAsync();
                    await actualCloseTask;
                    return true;
                }, static _ => { }, completion);
                return new(close);
            }
        }
        private async Task CloseAsync()
        {
            var failures = new List<Exception>();
            if (full is not null) try { await full; } catch (Exception error) { failures.Add(error); }
            if (PublicationTask is not null) try { await PublicationTask; } catch (Exception error) { failures.Add(error); }
            if (ManagedAction is not null)
                try { await ManagedAction.CloseOwnedAsync(); } catch (Exception error) { failures.Add(error); }
            if (editorReview is not null)
                try { await editorReview.CloseOwnedAsync(); } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement?.SelectionTask is { } selected)
                try { await selected; } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement is { KnownSelected: { } known } receipt && receipt.SelectionTask?.IsCompletedSuccessfully != true)
                try { ComposerRecoveryCodec.ClearAttachments(known); } catch (Exception error) { failures.Add(error); }
            if (Acknowledgement?.SelectionRead is { } selectionRead)
                try { await selectionRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (ArchiveChange is not null)
                try { await ArchiveChange.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (ArchiveRead is not null)
                try { await ArchiveRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
            if (Main is not null)
                try { ComposerRecoveryCodec.ClearAttachments(Main); } catch (Exception error) { failures.Add(error); }
            ThrowFailures(failures);
        }
    }

    private async Task<ComposerRecoverySnapshot> SelectPreservedCurrentCoreAsync(
        PreservedInputAcknowledgement acknowledgement, CancellationToken token)
    {
        acknowledgement.RequireOriginal(this);
        var captured = CapturePairSnapshot(acknowledgement.Pair, original: false,
            acknowledgement.Reference with { Phase = ComposerPreservedInputPhase.CurrentSelected,
                PendingCurrentBase64 = null }, token);
        try
        {
            return await CompareExchangeCoreAsync(acknowledgement.GuardRecoveryId, acknowledgement.GuardRevision,
                captured, token, allowUnpreparedReplacement: captured.Snapshot.RecoveryId != acknowledgement.GuardRecoveryId,
                preservation: new(PreservedCommitKind.SelectCurrent, Acknowledgement: acknowledgement));
        }
        catch (Exception body) { captured.RecordBodyFailure(body); captured.Dispose(); throw; }
    }

    private ComposerRecoveryCodec.Captured CapturePairSnapshot(ComposerPreservedPair pair, bool original,
        ComposerPreservedInputReference reference, CancellationToken token) =>
        CapturePreservedSnapshotText(original ? pair.OriginalSnapshot : pair.CurrentSnapshot,
            original ? pair.OriginalSchemaVersion : null,
            checked(reference.OriginalRevision + (original ? 1 : 2)), reference, token);

    private ComposerRecoveryCodec.Captured CapturePreservedSnapshotText(string canonicalText,
        int? contentVersion, long? revision, ComposerRecoveryPreservedState? reference, CancellationToken token)
    {
        using var buffers = ProfileDocumentBufferScope.ReserveOptional();
        byte[]? bytes = null;
        ComposerRecoverySnapshot? parsed = null;
        try
        {
            bytes = buffers is null ? Encoding.UTF8.GetBytes(canonicalText) :
                buffers.Produce(() => Encoding.UTF8.GetBytes(canonicalText));
            var document = buffers is null ? ComposerRecoveryCodec.ReadDocument(bytes, token) : ReadOwnedAttachmentDocument(bytes, token, buffers);
            if (document.Encrypted is { } envelope) { envelope.Dispose(); throw Held(); }
            parsed = document.Snapshot ?? throw Held();
            var replacement = ComposerRecoveryAttachmentOutput.BindAlias(parsed, parsed with
            {
                SchemaVersion = contentVersion ?? parsed.SchemaVersion,
                Revision = revision ?? parsed.Revision,
                PreservedInput = reference
            });
            return CaptureForActualServiceOperation(replacement, token);
        }
        catch (Exception body) { buffers?.RecordBodyFailure(body); throw; }
        finally
        {
            if (parsed is not null) ComposerRecoveryCodec.ClearAttachments(parsed);
            if (bytes is not null)
                if (buffers is null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); else buffers.Clear(bytes);
        }
    }

    private ComposerRecoveryPreservedState? ResolvePreservedCommit(ComposerRecoverySnapshot? current,
        ComposerRecoverySnapshot replacement, PreservedCommit? commit)
    {
        if (commit is { ManagedAction: { } managed })
        {
            if (commit.Kind is not (PreservedCommitKind.ManagedStage or PreservedCommitKind.ManagedFinish)) throw Held();
            return managed.ResolveOriginalCommit(this, current, replacement, commit.Kind == PreservedCommitKind.ManagedFinish);
        }
        if (commit is { Kind: PreservedCommitKind.Stage, Operation: { } operation })
        {
            if (!ReferenceEquals(operation.owner, this) || current is null || current.PreservedInput is not null ||
                current.IsRetired || current.PreparedSend is not null || current.PreparedDraft is not null ||
                current.PreparedScheduledSend is not null || replacement.IsRetired ||
                replacement.PreparedSend is not null || replacement.PreparedDraft is not null || replacement.PreparedScheduledSend is not null ||
                replacement.SchemaVersion != current.SchemaVersion || replacement.UpdatedAtUtc != current.UpdatedAtUtc ||
                replacement.RecoveryId != current.RecoveryId || replacement.Revision != checked(current.Revision + 1) ||
                !ComposerRecoveryCodec.SameEditorPayload(replacement, current) ||
                replacement.PreservedInput is not ComposerPreservedInputReference { Phase: ComposerPreservedInputPhase.Staged } staged ||
                staged.OriginalRecoveryId != current.RecoveryId || staged.OriginalRevision != current.Revision ||
                ComposerRecoveryCodec.RecoverStagedPreservedPair(replacement, CancellationToken.None) != operation.pair) throw Held();
            return staged;
        }
        if (commit is { Kind: PreservedCommitKind.SelectCurrent, Acknowledgement: { } acknowledgement })
        {
            acknowledgement.RequireOriginal(this);
            if (current is null || current.PreservedInput != acknowledgement.Reference ||
                current.RecoveryId != acknowledgement.GuardRecoveryId || current.Revision != acknowledgement.GuardRevision ||
                replacement.PreservedInput != (acknowledgement.Reference with
                { Phase = ComposerPreservedInputPhase.CurrentSelected, PendingCurrentBase64 = null })) throw Held();
            return replacement.PreservedInput;
        }
        // Every old save/retire/replace caller obeys the sticky capability. Staged
        // A/B cannot be overwritten by autosave, retirement, or a caller-built DTO.
        if (current?.PreservedInput is { } existing)
        {
            if (existing is ComposerPreservedInputReference { Phase: ComposerPreservedInputPhase.Staged } ||
                existing is ComposerManagedInputReference { Transition: not null } ||
                replacement.PreservedInput is not null && replacement.PreservedInput != existing) throw Held();
            return existing;
        }
        if (replacement.PreservedInput is not null) throw Held();
        return null;
    }

    // All new active archive mutations enter MAIN first (managed path lock and
    // the existing cross-instance lifecycle lock), then archive's original CAS.
    // Selection checks archive inside that same main-owned interval. No store is
    // exposed to callers; a historical acknowledgement is never used as a lock.
    private async Task<T> WithPreservedMainExclusionAsync<T>(ComposerRecoverySnapshot expected,
        Func<Task<T>> originalArchiveOperation, CancellationToken token)
    {
        await pathLock.WaitAsync(token);
        ProfileOwnedDatabaseLease? lease = null;
        ComposerRecoverySnapshot? current = null;
        Exception? first = null;
        T result = default!;
        try
        {
            lease = await ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(path, this, token);
            current = await LoadCoreAsync(token, requireAuthenticated: true);
            if (current is null || current.RecoveryId != expected.RecoveryId || current.Revision != expected.Revision ||
                current.PreservedInput != expected.PreservedInput) throw Held();
            result = await originalArchiveOperation();
        }
        catch (Exception error) { first = error; }
        finally
        {
            try { if (current is not null) ComposerRecoveryCodec.ClearAttachments(current); }
            catch (Exception error) { first ??= error; }
            try { await DisposeRecoveryLeaseAsync(lease, first); }
            catch (Exception error) { first ??= error; }
            try { pathLock.Release(); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        return result;
    }

    private static IObservedDocumentState<ComposerPreservedInputArchive> RequireObserved(DocumentReadOutcome<ComposerPreservedInputArchive> read)
        => read is { Disposition: DocumentReadDisposition.Observed, Refusal: null, Observation: { } observed } ? observed : throw Held();

    private static bool MatchesPair(IObservedDocumentState<ComposerPreservedInputArchive> observed,
        ComposerPreservedInputReference reference, ComposerPreservedPair pair) =>
        observed.Record.State == VersionedDocumentState.Active &&
        observed.Record.RecordIdentity == reference.ArchiveRecordIdentity &&
        observed.Record.Revision == checked((reference.ExpectedArchiveRevision ?? 0) + 1) &&
        observed.Record.ImmutablePayload is ComposerPreservedInputArchive.Legacy { Pair: var stored } && stored == pair &&
        ComposerRecoveryCodec.PreservedPairMatchesReference(pair, reference, CancellationToken.None);

    private static void RequireClean<T>(IOriginalDocumentOperation<T> operation, Task<T> fullTask) where T : class
    {
        if (!fullTask.IsCompletedSuccessfully || operation.Evidence.FirstFailure is not null ||
            operation.Evidence.CloseDisposition != DocumentCloseDisposition.OriginalManagedSequenceReturned) throw Held();
    }

    private static async Task SettleOriginalTaskAsync<T>(Func<Task<T>> originalProducer,
        Action<Task<T>> retainActualTask, TaskCompletionSource<T> completion)
    {
        try
        {
            var actual = originalProducer() ?? throw Held();
            retainActualTask(actual);
            completion.TrySetResult(await actual);
        }
        catch (Exception original) { completion.TrySetException(original); }
    }

    private static InvalidOperationException Held() => new(
        "Both inputs remain held. Check the original recovery and preserved-input operations before choosing another action.");

    private static void ThrowFailures(List<Exception> failures)
    {
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures.Count > 1) throw new AggregateException(failures);
    }
}
