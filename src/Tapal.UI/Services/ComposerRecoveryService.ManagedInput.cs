// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed partial class ComposerRecoveryService
{
    // Called only after the original main path/lifecycle exclusion was admitted.
    // File.Exists(false), plaintext/null Load, parent absence and inaccessible or
    // linked paths never constitute this strict original absence observation.
    private bool ObserveMainAbsentUnderOwnedExclusion()
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw Held();
            return false;
        }
        catch (FileNotFoundException) { return true; }
    }

    internal sealed partial class PreservedInputCheckOperation
    {
        internal ManagedInputAction? ManagedAction { get; private set; }

        // The SAME original Check owns action admission and closure. A partial
        // memory-capture failure remains reachable from it, before any producer.
        internal ManagedInputAction ReserveManagedAction(ComposerManagedInputIntent intent,
            ComposerPreservedInputSlotToken? selected, ComposerRecoverySnapshot? rawCurrent,
            CancellationToken token)
        {
            lock (gate)
            {
                RequireManagementAdmission();
                var action = new ManagedInputAction(this);
                ManagedAction = action;
                action.PrepareNew(intent, selected, rawCurrent, token);
                return action;
            }
        }

        internal ManagedInputAction ReserveManagedContinuation(CancellationToken token)
        {
            lock (gate)
            {
                RequireManagementAdmission();
                var action = new ManagedInputAction(this);
                ManagedAction = action;
                action.PrepareContinuation(token);
                return action;
            }
        }

        private void RequireManagementAdmission()
        {
            if (closing || ManagedAction is not null || editorReview is not null ||
                full?.IsCompletedSuccessfully != true || owner.attachmentLifetime is null ||
                observedArchive is null || PublicationTask is not null || Acknowledgement?.SelectionTask is not null)
                throw Held();
        }

        // Advisory, data-only classification before consuming this Check's
        // one action. A false result has created no action or durable effect;
        // the actual action still captures and repeats this SAME decision.
        internal bool HasManagedResumeCapacity(ComposerPreservedInputSlotToken selected,
            ComposerRecoverySnapshot rawCurrent, CancellationToken token)
        {
            lock (gate)
            {
                RequireManagementAdmission();
                token.ThrowIfCancellationRequested();
                if (observedArchive?.Record is not { State: VersionedDocumentState.Active,
                        ImmutablePayload: ComposerPreservedInputArchive.Managed archive } ||
                    !ComposerPreservedInputArchiveWire.Matches(archive, selected) ||
                    ComposerPreservedInputArchiveWire.GetSlot(archive, selected.Slot).State != ComposerPreservedInputSlotState.Active)
                    throw Held();
                return ManagedInputAction.TryChooseResumeGuard(Main, rawCurrent, archive, token, out _);
            }
        }

        internal sealed record ManagedInputResult(ComposerManagedInputIntent Intent,
            ComposerRecoverySnapshot Main, ComposerPreservedInputArchive.Managed Archive);

        // A product action within the existing Check; no new queue, controller,
        // registry, store, draft identity, autosave or provider replay is added.
        internal sealed class ManagedInputAction
        {
            private readonly PreservedInputCheckOperation origin;
            private ComposerRecoveryService Owner => origin.owner;
            private ComposerRecoveryCodec.Captured? guardCapture, finalCapture;
            private bool prepared, continuation;
            private Exception? firstCaptureFailure;
            private readonly Exception?[] captureRetirementFailures = new Exception?[2];
            private string? expectedMainSha256;
            private ComposerManagedInputReference? reference, readyReference;
            private ComposerPreservedInputArchive.Managed? targetArchive;
            private Task<ManagedInputResult>? full, actualStartTask, actualAttachmentTask;
            private Task? startSettlement, contextRetirement, closeSettlement;
            private Task? close;
            private IObservedDocumentState<ComposerPreservedInputArchive>? actualTarget;
            internal Task<ComposerRecoverySnapshot>? GuardTask { get; private set; }
            internal Task<IObservedDocumentState<ComposerPreservedInputArchive>>? ArchiveTask { get; private set; }
            internal Task<ComposerRecoverySnapshot>? FinalTask { get; private set; }
            internal ComposerRecoverySnapshot? KnownGuard { get; private set; }
            internal ComposerRecoverySnapshot? KnownFinal { get; private set; }
            internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveRead { get; private set; }
            internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveReadTask { get; private set; }
            internal IOriginalDocumentOperation<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChange { get; private set; }
            internal Task<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChangeTask { get; private set; }
            internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? FinalArchiveRead { get; private set; }
            internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? FinalArchiveReadTask { get; private set; }
            internal Task<ManagedInputResult>? FullTask => full;
            private ComposerManagedInputReference Reference => reference ?? throw Held();
            private ComposerPreservedInputArchive.Managed TargetArchive => targetArchive ?? throw Held();
            internal ManagedInputAction(PreservedInputCheckOperation origin) => this.origin = origin;

            internal void PrepareNew(ComposerManagedInputIntent intent, ComposerPreservedInputSlotToken? selected,
                ComposerRecoverySnapshot? rawCurrent, CancellationToken token)
            {
                ComposerRecoveryCodec.Captured? rawCapture = null, fallback = null;
                try
                {
                    token.ThrowIfCancellationRequested();
                    var observed = origin.observedArchive ?? throw Held();
                    var archive = observed.Record.ImmutablePayload ?? throw Held();
                    if (observed.Record.State != VersionedDocumentState.Active || observed.Record.Revision is not { } archiveRevision ||
                        archiveRevision == long.MaxValue || observed.Record.RecordIdentity is null ||
                        origin.Main is { } initialMain && initialMain.Revision > long.MaxValue - 2) throw Held();
                    if (origin.Main?.PreservedInput is not null && origin.full!.Result.Disposition is not
                        (PreservedInputCheckDisposition.PairVerified or PreservedInputCheckDisposition.ManagedReady)) throw Held();
                    if (intent == ComposerManagedInputIntent.UpgradeLegacy)
                    {
                        if (archive is not ComposerPreservedInputArchive.Legacy || selected is not null || rawCurrent is not null) throw Held();
                    }
                    else if (intent is not (ComposerManagedInputIntent.RetireCopy or ComposerManagedInputIntent.KeepCurrent or
                        ComposerManagedInputIntent.ResumeCopy) || archive is not ComposerPreservedInputArchive.Managed || selected is null)
                        throw Held();

                    string? pending = null;
                    int? pendingVersion = null;
                    ComposerRecoverySnapshot? current = null, resumeGuard = null;
                    if (intent is ComposerManagedInputIntent.KeepCurrent or ComposerManagedInputIntent.ResumeCopy)
                    {
                        if (rawCurrent is null) throw Held();
                        rawCapture = Owner.CaptureForActualServiceOperation(rawCurrent, token);
                        current = rawCapture.Snapshot;
                        if (intent == ComposerManagedInputIntent.KeepCurrent)
                        {
                            var canonical = ComposerRecoveryCodec.CaptureManagedSnapshotText(current, current.Revision, token);
                            pending = ComposerRecoveryCodec.EncodePendingSnapshotText(canonical);
                            pendingVersion = current.SchemaVersion;
                        }
                        if (intent == ComposerManagedInputIntent.ResumeCopy)
                        {
                            var managed = (ComposerPreservedInputArchive.Managed)archive;
                            if (!ComposerPreservedInputArchiveWire.Matches(managed, selected!)) throw Held();
                            var chosen = ComposerPreservedInputArchiveWire.GetSlot(managed, selected!.Slot);
                            if (chosen.State != ComposerPreservedInputSlotState.Active) throw Held();
                            // Protect whichever D/C input is not already a
                            // durable copy. The same entered D/C preserves D's
                            // full original metadata; a generated builder time
                            // is not a new user-entered value. Four genuinely
                            // distinct inputs require an explicit disposition.
                            if (!TryChooseResumeGuard(origin.Main, current, archive, token, out resumeGuard)) throw Held();
                            pending = ComposerRecoveryCodec.EncodePendingSnapshotText(chosen.Snapshot!);
                            pendingVersion = chosen.ContentSchemaVersion;
                        }
                    }
                    else if (rawCurrent is not null) throw Held();

                    ComposerRecoverySnapshot guardSource;
                    if (intent == ComposerManagedInputIntent.ResumeCopy) guardSource = resumeGuard ?? throw Held();
                    else if (origin.Main is not null) guardSource = origin.Main;
                    else if (intent == ComposerManagedInputIntent.KeepCurrent) guardSource = current!;
                    else
                    {
                        // A genuine immutable existing copy supplies the absent
                        // guard's body and identity; no new draft ID is minted.
                        var source = FirstActive(archive);
                        fallback = Owner.CapturePreservedSnapshotText(source.Text, source.Version, null, null, token);
                        guardSource = fallback.Snapshot;
                    }
                    ComposerRecoveryCodec.Identity(guardSource.RecoveryId);
                    if (origin.Main is { RecoveryId: null } || origin.Main is { Revision: <= 0 } ||
                        origin.Main is { IsRetired: true } retired && !guardSource.IsRetired &&
                        retired.RecoveryId == guardSource.RecoveryId) throw Held();
                    expectedMainSha256 = origin.Main is null ? null :
                        ComposerRecoveryCodec.ManagedGuardSnapshotSha256(origin.Main, origin.Main.Revision, token);
                    var transition = new ComposerManagedInputTransition(Guid.NewGuid().ToString("N"), intent,
                        origin.Main?.RecoveryId, origin.Main?.Revision, origin.Main?.IsRetired ?? false,
                        guardSource.Revision,
                        ComposerRecoveryCodec.ManagedGuardSnapshotSha256(guardSource, guardSource.Revision, token),
                        new string('0', 64), checked(archiveRevision + 1), selected, pendingVersion, pending);
                    // This provisional immutable value exists only to compute
                    // the successor; it is never exposed, admitted or written.
                    var provisional = new ComposerManagedInputReference(ComposerManagedInputReferenceContract.SchemaVersion,
                        observed.Record.RecordIdentity, archiveRevision,
                        ComposerRecoveryCodec.ManagedArchiveSha256(archive, token),
                        archive is ComposerPreservedInputArchive.Legacy ? ComposerPreservedArchiveFormat.LegacyPair :
                            ComposerPreservedArchiveFormat.ManagedSlots, transition);
                    targetArchive = ComposerRecoveryCodec.BuildManagedArchiveTarget(guardSource, provisional, archive, token);
                    reference = provisional with { Transition = transition with
                    { TargetArchivePayloadSha256 = ComposerRecoveryCodec.ManagedArchiveSha256(targetArchive, token) } };
                    var guard = ComposerRecoveryAttachmentOutput.BindAlias(guardSource, guardSource with
                    { Revision = checked((origin.Main?.Revision ?? 0) + 1), PreservedInput = reference });
                    guardCapture = Owner.CaptureForActualServiceOperation(guard, token);
                    ValidatePreparedMarkers(guardCapture.Snapshot);
                    prepared = true;
                }
                catch (Exception body)
                {
                    firstCaptureFailure ??= body;
                    rawCapture?.RecordBodyFailure(body); fallback?.RecordBodyFailure(body); guardCapture?.RecordBodyFailure(body);
                }
                finally
                {
                    // Keep the raw first body/cleanup failure while every actual
                    // captured owner gets its original retirement attempt. Each
                    // failed physical owner remains in the existing lifetime.
                    try { fallback?.Dispose(); }
                    catch (Exception error) { captureRetirementFailures[0] = error; firstCaptureFailure ??= error; }
                    if (firstCaptureFailure is { } prior) rawCapture?.RecordBodyFailure(prior);
                    try { rawCapture?.Dispose(); }
                    catch (Exception error) { captureRetirementFailures[1] = error; firstCaptureFailure ??= error; }
                }
                if (firstCaptureFailure is { } first)
                {
                    prepared = false;
                    guardCapture?.RecordBodyFailure(first);
                    ExceptionDispatchInfo.Capture(first).Throw();
                }
            }

            internal void PrepareContinuation(CancellationToken token)
            {
                try
                {
                    if (origin.Main?.PreservedInput is not ComposerManagedInputReference { Transition: not null } staged ||
                        origin.full!.Result.Disposition is not (PreservedInputCheckDisposition.ManagedStagedExpected or
                            PreservedInputCheckDisposition.ManagedStagedTarget) || origin.observedArchive is null) throw Held();
                    var relation = ComposerRecoveryCodec.ValidateManagedPreservedLink(origin.Main, origin.observedArchive.Record, token);
                    reference = staged;
                    targetArchive = relation == ComposerRecoveryCodec.ManagedPreservedArchiveRelation.ExpectedArchive
                        ? ComposerRecoveryCodec.BuildManagedArchiveTarget(origin.Main, staged,
                            origin.observedArchive.Record.ImmutablePayload!, token)
                        : origin.observedArchive.Record.ImmutablePayload as ComposerPreservedInputArchive.Managed ?? throw Held();
                    guardCapture = Owner.CaptureForActualServiceOperation(origin.Main, token);
                    continuation = true;
                    prepared = true;
                }
                catch (Exception body) { firstCaptureFailure ??= body; guardCapture?.RecordBodyFailure(body); throw; }
            }

            internal static bool TryChooseResumeGuard(ComposerRecoverySnapshot? saved,
                ComposerRecoverySnapshot current, ComposerPreservedInputArchive archive, CancellationToken token,
                out ComposerRecoverySnapshot? guard)
            {
                guard = null;
                token.ThrowIfCancellationRequested();
                if (saved is null || saved.IsRetired && IsEmptyRetiredPayload(saved)) { guard = current; return true; }
                if (saved.IsRetired || saved.PreparedSend is not null || saved.PreparedDraft is not null ||
                    saved.PreparedScheduledSend is not null) throw Held();
                if (ComposerRecoveryCodec.SameUnpreparedEnteredInput(saved, current)) { guard = saved; return true; }
                if (ComposerRecoveryCodec.ManagedArchiveContainsSnapshot(archive, saved, token)) { guard = current; return true; }
                if (ComposerRecoveryCodec.ManagedArchiveContainsSnapshot(archive, current, token, enteredInputOnly: true))
                { guard = saved; return true; }
                return false; // Four distinct inputs; no capacity was consumed.
            }

            private static (string Text, int Version) FirstActive(ComposerPreservedInputArchive archive) => archive switch
            {
                ComposerPreservedInputArchive.Legacy legacy => (legacy.Pair.OriginalSnapshot, legacy.Pair.OriginalSchemaVersion),
                ComposerPreservedInputArchive.Managed { First: { State: ComposerPreservedInputSlotState.Active } first }
                    => (first.Snapshot!, first.ContentSchemaVersion),
                ComposerPreservedInputArchive.Managed { Second: { State: ComposerPreservedInputSlotState.Active } second }
                    => (second.Snapshot!, second.ContentSchemaVersion),
                _ => throw Held()
            };

            internal Task<ManagedInputResult> StartAsync(CancellationToken token)
            {
                lock (origin.gate)
                {
                    if (origin.closing || !ReferenceEquals(origin.ManagedAction, this) || !prepared || firstCaptureFailure is not null)
                        throw Held();
                    if (full is not null) return full;
                    var completion = new TaskCompletionSource<ManagedInputResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    full = completion.Task;
                    startSettlement = SettleOriginalTaskAsync(RunOriginalAsync,
                        actual => actualStartTask = actual, completion);
                    return full;
                }
                async Task<ManagedInputResult> RunOriginalAsync()
                {
                    Exception? first = null;
                    ManagedInputResult? result = null;
                    try
                    {
                        var actual = Owner.attachmentLifetime!.RunProducerWithContextObservationAsync(() =>
                            ProfileDocumentMutationOwnership.RunAsync(Owner, () => StartCoreAsync(token), token),
                            retained => contextRetirement = retained);
                        actualAttachmentTask = actual;
                        result = await actual;
                    }
                    catch (Exception body) { first = body; }
                    try { if (contextRetirement is not null) await contextRetirement; }
                    catch (Exception error) { first ??= error; }
                    if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
                    return result ?? throw Held();
                }
            }

            private async Task<ManagedInputResult> StartCoreAsync(CancellationToken token)
            {
                if (!Owner.preservedInputDocument.IsConfiguredForCurrentProfile || guardCapture is null) throw Held();
                if (continuation) KnownGuard = guardCapture.Snapshot;
                else
                {
                    GuardTask = ProfileDocumentMutationOwnership.RunAsync(Owner, () =>
                        Owner.CompareExchangeCoreAsync(origin.Main?.RecoveryId, origin.Main?.Revision,
                            guardCapture, token,
                            allowUnpreparedReplacement: origin.Main is { IsRetired: false } &&
                                origin.Main.RecoveryId != guardCapture.Snapshot.RecoveryId,
                            preservation: new(PreservedCommitKind.ManagedStage, ManagedAction: this)), token);
                    KnownGuard = await GuardTask;
                }
                // Separate original child writers avoid reusing a physical loan
                // retired by the preceding main lifecycle lease.
                ArchiveTask = ProfileDocumentMutationOwnership.RunAsync(Owner, () =>
                    Owner.WithPreservedMainExclusionAsync(KnownGuard, () => PublishArchiveCoreAsync(token), token), token);
                actualTarget = await ArchiveTask;
                readyReference = Reference with
                { ArchiveRevision = actualTarget.Record.Revision!.Value,
                    ArchivePayloadSha256 = Reference.Transition!.TargetArchivePayloadSha256,
                    ArchiveFormat = ComposerPreservedArchiveFormat.ManagedSlots, Transition = null };
                if (Reference.Transition.Intent == ComposerManagedInputIntent.ResumeCopy)
                    finalCapture = Owner.CapturePreservedSnapshotText(
                        ComposerRecoveryCodec.RecoverPendingManagedSnapshotText(Reference, token),
                        Reference.Transition.PendingTargetContentSchemaVersion!.Value,
                        checked(KnownGuard.Revision + 1), readyReference, token);
                else
                {
                    var final = ComposerRecoveryAttachmentOutput.BindAlias(KnownGuard, KnownGuard with
                    { Revision = checked(KnownGuard.Revision + 1), PreservedInput = readyReference });
                    finalCapture = Owner.CaptureForActualServiceOperation(final, token);
                }
                FinalTask = ProfileDocumentMutationOwnership.RunAsync(Owner, () => Owner.CompareExchangeCoreAsync(
                    KnownGuard.RecoveryId, KnownGuard.Revision, finalCapture, token,
                    allowUnpreparedReplacement: !KnownGuard.IsRetired && finalCapture.Snapshot.RecoveryId != KnownGuard.RecoveryId,
                    preservation: new(PreservedCommitKind.ManagedFinish, ManagedAction: this)), token);
                KnownFinal = await FinalTask;
                return new(Reference.Transition.Intent, KnownFinal, TargetArchive);
            }

            private async Task<IObservedDocumentState<ComposerPreservedInputArchive>> PublishArchiveCoreAsync(CancellationToken token)
            {
                ArchiveRead = Owner.preservedInputDocument.Store.ReserveRead();
                ArchiveReadTask = ArchiveRead.StartAsync(token);
                var read = await ArchiveReadTask;
                RequireClean(ArchiveRead, ArchiveReadTask);
                var expected = RequireObserved(read);
                var relation = ComposerRecoveryCodec.ValidateManagedPreservedLink(KnownGuard!, expected.Record, token);
                if (relation == ComposerRecoveryCodec.ManagedPreservedArchiveRelation.TargetArchive) return expected;
                if (relation != ComposerRecoveryCodec.ManagedPreservedArchiveRelation.ExpectedArchive) throw Held();
                ArchiveChange = Owner.preservedInputDocument.Store.ReserveReplace(expected, Reference.ArchiveRecordIdentity, TargetArchive);
                ArchiveChangeTask = ArchiveChange.StartAsync(token);
                var changed = await ArchiveChangeTask;
                RequireClean(ArchiveChange, ArchiveChangeTask);
                if (changed.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                    !ReferenceEquals(changed.MatchedOriginal, expected) || changed.PublishedAndVerified is not { } target ||
                    ComposerRecoveryCodec.ValidateManagedPreservedLink(KnownGuard!, target.Record, token) !=
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.TargetArchive) throw Held();
                return target;
            }

            internal ComposerRecoveryPreservedState ResolveOriginalCommit(ComposerRecoveryService service,
                ComposerRecoverySnapshot? current, ComposerRecoverySnapshot replacement, bool finish)
            {
                if (!ReferenceEquals(Owner, service) || !ReferenceEquals(origin.ManagedAction, this) || full is null ||
                    !prepared || origin.full?.IsCompletedSuccessfully != true) throw Held();
                if (!finish)
                {
                    if (continuation || replacement.PreservedInput != Reference ||
                        current?.PreservedInput != origin.Main?.PreservedInput ||
                        (current is null ? origin.Main is not null :
                            origin.Main is null || ComposerRecoveryCodec.ManagedGuardSnapshotSha256(current,
                                current.Revision, CancellationToken.None) != expectedMainSha256)) throw Held();
                    return Reference;
                }
                if (KnownGuard is null || readyReference is null ||
                    current is null || current.RecoveryId != KnownGuard.RecoveryId || current.Revision != KnownGuard.Revision ||
                    current.PreservedInput != Reference || replacement.PreservedInput != readyReference) throw Held();
                return readyReference;
            }

            internal void RetainKnownGuard(ComposerRecoverySnapshot exact) => KnownGuard = exact;
            internal void RetainKnownFinal(ComposerRecoverySnapshot exact) => KnownFinal = exact;

            internal async Task RequireFreshTargetArchiveAsync(ComposerRecoverySnapshot currentGuard, CancellationToken token)
            {
                if (actualTarget is null || !ReferenceEquals(origin.ManagedAction, this)) throw Held();
                FinalArchiveRead = Owner.preservedInputDocument.Store.ReserveRead();
                FinalArchiveReadTask = FinalArchiveRead.StartAsync(token);
                var result = await FinalArchiveReadTask;
                RequireClean(FinalArchiveRead, FinalArchiveReadTask);
                var fresh = RequireObserved(result);
                if (fresh.Record.RecordIdentity != actualTarget.Record.RecordIdentity || fresh.Record.Revision != actualTarget.Record.Revision ||
                    ComposerRecoveryCodec.ValidateManagedPreservedLink(currentGuard, fresh.Record, token) !=
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.TargetArchive) throw Held();
            }

            internal Task CloseOwnedAsync()
            {
                Owner.attachmentLifetime?.RequireNotCurrentProducerOrReader();
                lock (origin.gate)
                {
                    // Original Check has already sealed all action admission.
                    // Publish this same cleanup promise before invoking a body
                    // which could synchronously complete or reenter retirement.
                    if (close is not null) return close;
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = completion.Task;
                    closeSettlement = SettleOriginalTaskAsync(async () =>
                    { await CloseCoreAsync(); return true; }, static _ => { }, completion);
                    return close;
                }
            }
            private async Task CloseCoreAsync()
            {
                var failures = new List<Exception>();
                if (firstCaptureFailure is not null) failures.Add(firstCaptureFailure);
                foreach (var retirement in captureRetirementFailures)
                    if (retirement is not null && !ReferenceEquals(retirement, firstCaptureFailure)) failures.Add(retirement);
                if (full is not null) try { await full; } catch (Exception error) { failures.Add(error); }
                if (FinalArchiveRead is not null) try { await FinalArchiveRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
                if (ArchiveChange is not null) try { await ArchiveChange.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
                if (ArchiveRead is not null) try { await ArchiveRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
                if (finalCapture is not null) try { finalCapture.Dispose(); } catch (Exception error) { failures.Add(error); }
                if (guardCapture is not null) try { guardCapture.Dispose(); } catch (Exception error) { failures.Add(error); }
                if (KnownFinal is not null && full?.IsCompletedSuccessfully != true)
                    try { ComposerRecoveryCodec.ClearAttachments(KnownFinal); } catch (Exception error) { failures.Add(error); }
                if (KnownGuard is not null) try { ComposerRecoveryCodec.ClearAttachments(KnownGuard); } catch (Exception error) { failures.Add(error); }
                ThrowFailures(failures);
            }
        }
    }
}
