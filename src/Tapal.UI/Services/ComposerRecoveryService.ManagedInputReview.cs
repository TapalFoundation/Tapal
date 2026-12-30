// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;
using Innvt.Framework.Abstractions.Persistence;

namespace Tapal.App.Services;

public sealed partial class ComposerRecoveryService
{
    internal sealed partial class PreservedInputCheckOperation
    {
        // Pure bounded memory projection from this exact completed observation.
        // The original parser and attachment output own every temporary; callers
        // retain only inert raw text/attachment metadata, then dispose the copy.
        internal ComposerRecoveryCodec.Captured CaptureManagedCopyForReview(
            ComposerPreservedInputSlotToken selected, CancellationToken token)
        {
            lock (gate)
            {
                if (closing || full?.IsCompletedSuccessfully != true || ManagedAction is not null || editorReview is not null ||
                    observedArchive?.Record.ImmutablePayload is not ComposerPreservedInputArchive.Managed archive ||
                    !ComposerPreservedInputArchiveWire.Matches(archive, selected)) throw Held();
                var slot = ComposerPreservedInputArchiveWire.GetSlot(archive, selected.Slot);
                if (slot.State != ComposerPreservedInputSlotState.Active) throw Held();
                return owner.CapturePreservedSnapshotText(slot.Snapshot!, slot.ContentSchemaVersion, null, null, token);
            }
        }
    }
}

public sealed partial class ComposerRecoveryService
{
    internal sealed partial class PreservedInputCheckOperation
    {
        private ManagedEditorReview? editorReview;
        internal ManagedEditorReview ReserveManagedEditorReview(ComposerRecoverySnapshot rawCurrent, CancellationToken token)
        {
            lock (gate)
            {
                RequireManagementAdmission();
                if (Main is not { IsRetired: false, PreparedDraft: null, PreparedSend: null, PreparedScheduledSend: null,
                        PreservedInput: ComposerManagedInputReference { Transition: null } }) throw Held();
                var review = new ManagedEditorReview(this);
                editorReview = review; // Exact original owner before capture can fail.
                review.Prepare(rawCurrent, token);
                return review;
            }
        }

        // This is one bounded continuation of the original Check. It observes
        // current main/archive under the SAME main-first exclusion and grants
        // no write permission, archive lock or provider work. UI runs only after
        // the full actual body, lifecycle and attachment context have retired.
        internal sealed class ManagedEditorReview(PreservedInputCheckOperation origin)
        {
            private ComposerRecoveryCodec.Captured? capture;
            private Task<ComposerRecoverySnapshot>? full, actualStart, actualAttachment;
            private Task? settlement, contextRetirement, close, closeSettlement;
            private Exception? preparationFailure;
            private IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? archiveRead;
            private Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? archiveTask;
            internal void Prepare(ComposerRecoverySnapshot rawCurrent, CancellationToken token)
            {
                try { capture = origin.owner.CaptureForActualServiceOperation(rawCurrent, token); }
                catch (Exception error) { preparationFailure = error; capture?.RecordBodyFailure(error); throw; }
            }
            internal Task<ComposerRecoverySnapshot> StartAsync(CancellationToken token)
            {
                lock (origin.gate)
                {
                    if (origin.closing || !ReferenceEquals(origin.editorReview, this) ||
                        preparationFailure is not null || capture is null) throw Held();
                    if (full is not null) return full;
                    var completion = new TaskCompletionSource<ComposerRecoverySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
                    full = completion.Task;
                    settlement = SettleOriginalTaskAsync(RunOriginalAsync, actual => actualStart = actual, completion);
                    return full;
                }
                async Task<ComposerRecoverySnapshot> RunOriginalAsync()
                {
                    Exception? first = null;
                    ComposerRecoverySnapshot? result = null;
                    try
                    {
                        actualAttachment = origin.owner.attachmentLifetime!.RunProducerWithContextObservationAsync(() =>
                            ProfileDocumentMutationOwnership.RunAsync(origin.owner, () => ObserveCoreAsync(token), token),
                            actual => contextRetirement = actual);
                        result = await actualAttachment;
                    }
                    catch (Exception error) { first = error; }
                    try { if (contextRetirement is not null) await contextRetirement; }
                    catch (Exception error) { first ??= error; }
                    if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
                    return result ?? throw Held();
                }
            }
            private Task<ComposerRecoverySnapshot> ObserveCoreAsync(CancellationToken token)
            {
                var main = origin.Main ?? throw Held();
                var raw = capture?.Snapshot ?? throw Held();
                return origin.owner.WithPreservedMainExclusionAsync(main, async () =>
                {
                    archiveRead = origin.owner.preservedInputDocument.Store.ReserveRead();
                    archiveTask = archiveRead.StartAsync(token);
                    var read = await archiveTask;
                    RequireClean(archiveRead, archiveTask);
                    var current = RequireObserved(read);
                    if (ComposerRecoveryCodec.ValidateManagedPreservedLink(main, current.Record, token) !=
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.Ready ||
                        !ComposerRecoveryCodec.SameUnpreparedEnteredInput(main, raw) &&
                        !ComposerRecoveryCodec.ManagedArchiveContainsSnapshot(current.Record.ImmutablePayload!, raw,
                            token, enteredInputOnly: true)) throw Held();
                    return main; // The original Check still owns its exact bytes.
                }, token);
            }
            internal Task CloseOwnedAsync()
            {
                origin.owner.attachmentLifetime?.RequireNotCurrentProducerOrReader();
                lock (origin.gate)
                {
                    if (close is not null) return close;
                    var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    close = completion.Task;
                    closeSettlement = SettleOriginalTaskAsync(async () =>
                    {
                        var failures = new List<Exception>();
                        if (preparationFailure is not null) failures.Add(preparationFailure);
                        if (full is not null) try { await full; } catch (Exception error) { failures.Add(error); }
                        if (archiveRead is not null) try { await archiveRead.DisposeAsync(); } catch (Exception error) { failures.Add(error); }
                        if (capture is not null)
                        {
                            if (failures.Count != 0)
                                try { capture.RecordBodyFailure(failures[0]); } catch (Exception error) { failures.Add(error); }
                            try { capture.Dispose(); } catch (Exception error) { failures.Add(error); }
                        }
                        ThrowFailures(failures);
                        return true;
                    }, static _ => { }, completion);
                    return close;
                }
            }
        }
    }
}
