// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Innvt.Framework.Abstractions.Persistence;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class ComposerRecoveryService
{
    // Reached only by the original distinct-target receiver, after its source
    // callbacks have transferred complete typed inputs into actual target custody.
    // This does not accept a DTO as write authority or import into a live profile.
    private async Task RestoreOriginalFreshTargetCoreAsync(OriginalComposerRestoreTarget actual,
        CancellationToken token)
    {
        actual.RequireCurrent();
        if (!ReferenceEquals(actual.Store, this) || attachmentLifetime is null ||
            !preservedInputDocument.IsConfiguredForCurrentProfile) throw Held();
        var execution = new OriginalFreshComposerRestoreExecution(this, actual);
        actual.RetainCoreExecution(execution); // Whole frame before any factory or wait.
        Exception? first = null;
        try
        {
            var source = actual.Main;
            var reference = source.PreservedInput;
            if (!IsSupportedSnapshot(source) || (source.IsRetired && reference is not ComposerManagedInputReference) ||
                source.PreparedSend is not null ||
                source.PreparedDraft is not null || source.PreparedScheduledSend is not null ||
                source.TrackRepliesForPreparedSend || (reference is not null) != actual.HasPreservedInput) throw Held();
            ComposerPreservedInputArchive? archivePayload = null;
            ComposerRecoveryPreservedState? targetReference = null;
            ComposerRecoveryCodec.ManagedPreservedArchiveRelation? managedRelation = null;
            if (reference is not null)
            {
                var archived = actual.Archive;
                if (archived.State != VersionedDocumentState.Active || archived.ImmutablePayload is not { } actualArchive)
                    throw Held();
                archivePayload = actualArchive;
                if (reference is ComposerPreservedInputReference legacy)
                {
                    if (actualArchive is not ComposerPreservedInputArchive.Legacy legacyArchive ||
                        archived.RecordIdentity != legacy.ArchiveRecordIdentity ||
                        archived.Revision != checked((legacy.ExpectedArchiveRevision ?? 0) + 1) ||
                        !ComposerRecoveryCodec.PreservedPairMatchesReference(legacyArchive.Pair, legacy, token) ||
                        legacy.Phase == ComposerPreservedInputPhase.Staged &&
                        ComposerRecoveryCodec.RecoverStagedPreservedPair(source, token) != legacyArchive.Pair) throw Held();
                    targetReference = legacy with
                    { ExpectedArchiveRecordIdentity = null, ExpectedArchiveRevision = null };
                }
                else if (reference is ComposerManagedInputReference managed)
                {
                    managedRelation = ComposerRecoveryCodec.ValidateManagedPreservedLink(source, archived, token);
                    // The fresh target's exact Absence publishes archive revision1.
                    // Expected staging still plans its next real target revision2;
                    // Target staging retains all historical expected-source facts.
                    targetReference = managedRelation.Value switch
                    {
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.Ready => managed with { ArchiveRevision = 1 },
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.ExpectedArchive => managed with
                        { ArchiveRevision = 1, Transition = managed.Transition! with { TargetArchiveRevision = 2 } },
                        ComposerRecoveryCodec.ManagedPreservedArchiveRelation.TargetArchive => managed with
                        { Transition = managed.Transition! with { TargetArchiveRevision = 1 } },
                        _ => throw Held()
                    };
                }
                else throw Held();
                ComposerRecoveryPreservedStateContract.Validate(targetReference, token);
            }

            // Exact ordinary1..5 keeps its own logical version, raw identity,
            // revision and timestamp. Main6 keeps full raw current/pending data,
            // including a managed retired main; only real archive linkage rebinds.
            var targetMain = reference is null ? source : ComposerRecoveryAttachmentOutput.BindAlias(source, source with
            { PreservedInput = targetReference });
            if (targetReference is ComposerManagedInputReference managedTarget)
            {
                // Pure planned record facts qualify the rebind BEFORE effects.
                // This is never the original read observation/CAS expected value.
                var plannedRecord = new DocumentRecord<ComposerPreservedInputArchive>(
                    VersionedDocumentState.Active, managedTarget.ArchiveRecordIdentity, 1, archivePayload);
                if (ComposerRecoveryCodec.ValidateManagedPreservedLink(targetMain, plannedRecord, token) != managedRelation)
                    throw Held();
            }

            execution.MainLockTask = pathLock.WaitAsync(token);
            await execution.MainLockTask;
            execution.MainLockAcquired = true;
            execution.MainLeaseTask = ProfileDocumentMutationOwnership.AcquireDocumentLifecycleAsync(
                path, this, token, requireExistingParent: true);
            execution.MainLease = await execution.MainLeaseTask;
            actual.RequireCurrent();
            // Strict read-only metadata observation inside the real main
            // exclusion. Only FileNotFound is absence. A lost directory, ACL/IO
            // failure, link, directory, empty file or any existing bytes refuses.
            // The original main lifecycle already rejects symbolic-link paths;
            // this observation supplies no parent-edge or write authority.
            token.ThrowIfCancellationRequested();
            try
            {
                execution.MainPathAttributes = File.GetAttributes(path);
                if ((execution.MainPathAttributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("The distinct Composer target path is not a regular absent document.");
                throw Held();
            }
            catch (FileNotFoundException absent)
            {
                execution.MainAbsenceObservation = absent;
                execution.MainAbsenceObserved = true;
            }

            execution.ArchiveRead = preservedInputDocument.Store.ReserveRead();
            execution.ArchiveReadTask = execution.ArchiveRead.StartAsync(token);
            var archiveRead = await execution.ArchiveReadTask;
            RequireClean(execution.ArchiveRead, execution.ArchiveReadTask);
            var expected = RequireObserved(archiveRead);
            if (expected.Record.State != VersionedDocumentState.Absent) throw Held();
            actual.RequireCurrent();
            token.ThrowIfCancellationRequested();

            // Publish through the same original service/key path. Main6 stays
            // first when a pair exists; ordinary1..5 publishes no archive/ref.
            // Every interrupted import stays fenced, with source backup intact.
            // There is no two-file atomicity, source retirement or target selection.
            actual.ObservePublication(SupportedRestoreComposerPublicationState.MainGuardUnknown);
            execution.MainWriteTask = SaveCoreAsync(targetMain, token);
            await execution.MainWriteTask;
            execution.MainReadbackTask = LoadCoreAsync(token, requireAuthenticated: true);
            execution.MainReadback = await execution.MainReadbackTask;
            if (execution.MainReadback is not { } readback ||
                readback.SchemaVersion != targetMain.SchemaVersion || readback.RecoveryId != targetMain.RecoveryId ||
                readback.Revision != targetMain.Revision || !readback.UpdatedAtUtc.EqualsExact(targetMain.UpdatedAtUtc) ||
                readback.PreservedInput != targetReference || readback.IsRetired != targetMain.IsRetired ||
                readback.PreparedSend is not null || readback.PreparedDraft is not null ||
                readback.PreparedScheduledSend is not null || readback.TrackRepliesForPreparedSend ||
                !ComposerRecoveryCodec.SameEditorPayload(readback, targetMain)) throw Held();
            actual.ObservePublication(SupportedRestoreComposerPublicationState.MainGuardVerified);
            actual.RequireCurrent();

            if (targetReference is not null && archivePayload is not null)
            {
                var facts = ComposerRecoveryTransferRestoreProjection.ArchiveFacts(targetReference);
                execution.ArchiveChange = preservedInputDocument.Store.ReserveReplace(expected,
                    facts.Identity, archivePayload);
                actual.ObservePublication(SupportedRestoreComposerPublicationState.ArchiveUnknown);
                execution.ArchiveChangeTask = execution.ArchiveChange.StartAsync(token);
                var changed = await execution.ArchiveChangeTask;
                RequireClean(execution.ArchiveChange, execution.ArchiveChangeTask);
                if (changed.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                    !ReferenceEquals(changed.MatchedOriginal, expected) || changed.PublishedAndVerified is not { } publication ||
                    publication.Record.RecordIdentity != facts.Identity || publication.Record.Revision != 1 ||
                    publication.Record.State != VersionedDocumentState.Active || publication.Record.ImmutablePayload != archivePayload)
                    throw Held();
                if (targetReference is ComposerManagedInputReference)
                {
                    if (ComposerRecoveryCodec.ValidateManagedPreservedLink(targetMain, publication.Record, token) != managedRelation)
                        throw Held();
                }
                else if (targetReference is not ComposerPreservedInputReference legacy ||
                    archivePayload is not ComposerPreservedInputArchive.Legacy legacyArchive ||
                    !ComposerRecoveryCodec.PreservedPairMatchesReference(legacyArchive.Pair, legacy, token)) throw Held();
                execution.KnownArchivePublication = publication;
                actual.ObservePublication(SupportedRestoreComposerPublicationState.ArchiveVerified);
            }
        }
        catch (Exception error)
        {
            first = error;
            actual.RecordBody(error);
            try { execution.RecordBody(error); }
            catch (Exception retirement) { actual.RecordRetirement(retirement); }
        }
        finally
        {
            try { await execution.DisposeAsync(); }
            catch (Exception error) { first ??= error; }
        }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        // The receiver joins this entire task and its enclosing original writer/
        // attachment context before reporting component settlement to its Root.
    }

    private sealed class OriginalFreshComposerRestoreExecution(ComposerRecoveryService owner,
        OriginalComposerRestoreTarget target) : IAsyncDisposable
    {
        private readonly object gate = new();
        private Task? close, closeSettlement, actualCloseTask;
        private Exception? firstBody;
        internal Task? MainLockTask, MainWriteTask;
        internal bool MainLockAcquired, MainAbsenceObserved;
        internal Task<ProfileOwnedDatabaseLease>? MainLeaseTask;
        internal ProfileOwnedDatabaseLease? MainLease;
        internal FileAttributes? MainPathAttributes;
        internal FileNotFoundException? MainAbsenceObservation;
        internal Task<ComposerRecoverySnapshot?>? MainReadbackTask;
        internal ComposerRecoverySnapshot? MainReadback;
        internal IOriginalDocumentOperation<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveRead;
        internal Task<DocumentReadOutcome<ComposerPreservedInputArchive>>? ArchiveReadTask;
        internal IOriginalDocumentOperation<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChange;
        internal Task<DocumentChangeOutcome<ComposerPreservedInputArchive>>? ArchiveChangeTask;
        internal IObservedDocumentState<ComposerPreservedInputArchive>? KnownArchivePublication;

        internal void RecordBody(Exception error)
        {
            firstBody ??= error;
            MainLease?.RecordBodyFailure(error);
        }

        public ValueTask DisposeAsync()
        {
            lock (gate)
            {
                if (close is not null) return new(close);
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                close = completion.Task;
                closeSettlement = SettleOriginalTaskAsync(async () =>
                {
                    actualCloseTask = CloseResourcesAsync();
                    await actualCloseTask;
                    return true;
                }, static _ => { }, completion);
                return new(close);
            }
        }

        private async Task CloseResourcesAsync()
        {
            var failures = new List<Exception>();
            if (ArchiveChange is not null)
                try { await ArchiveChange.DisposeAsync(); }
                catch (Exception error) { ObserveOriginalOperationFailure(ArchiveChange, error, failures); }
            if (ArchiveRead is not null)
                try { await ArchiveRead.DisposeAsync(); }
                catch (Exception error) { ObserveOriginalOperationFailure(ArchiveRead, error, failures); }
            if (MainReadback is not null)
                try { ComposerRecoveryCodec.ClearAttachments(MainReadback); MainReadback = null; }
                catch (Exception error) { RetireFailure(error, failures); }
            if (MainLease is not null)
            {
                if (firstBody is { } body)
                    try { MainLease.RecordBodyFailure(body); }
                    catch (Exception error) { RetireFailure(error, failures); }
                try { await MainLease.DisposeAsync(); }
                catch (Exception error) { RetireFailure(error, failures); }
            }
            if (MainLockAcquired)
                try { owner.pathLock.Release(); MainLockAcquired = false; }
                catch (Exception error) { RetireFailure(error, failures); }
            ThrowFailures(failures);
        }

        private void ObserveOriginalOperationFailure<T>(IOriginalDocumentOperation<T> operation,
            Exception error, List<Exception> failures) where T : class
        {
            failures.Add(error);
            if (error is DocumentOperationFailureException original && ReferenceEquals(original.Evidence, operation.Evidence) &&
                operation.Evidence.CloseDisposition == DocumentCloseDisposition.OriginalManagedSequenceReturned &&
                !operation.Evidence.Failures.Any(failure => failure.Kind == DocumentFailureKind.Cleanup))
                target.RecordBody(error); // Rejoined original producer A, not invented physical debt.
            else target.RecordRetirement(error);
        }
        private void RetireFailure(Exception error, List<Exception> failures)
        { failures.Add(error); target.RecordRetirement(error); }
    }
}
