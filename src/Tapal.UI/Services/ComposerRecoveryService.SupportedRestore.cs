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
    private bool originalRestoreTargetCreated;

    public ISupportedRestoreComposerTarget CreateSupportedRestoreComposerTarget(
        ProfileMutationDomain actualDomain, Action<IAsyncDisposable> retainActualTarget,
        ProfilePhysicalResourceLoan actualRootPhysical, Func<ProfilePhysicalResourceLoan> actualProducerPhysical,
        Action requireCurrent, Action requireConfirmedHigherRetirement,
        Action<Exception> recordBody, Action<Exception> recordRetirement)
    {
        requireCurrent();
        actualDomain.RequireOriginalSupportedRestoreConfigDirectory(Path.GetDirectoryName(path)!);
        if (originalRestoreTargetCreated || attachmentDomain is not null || attachmentLifetime is not null)
            throw new InvalidOperationException("The original Composer restore target is unavailable.");
        var target = new OriginalComposerRestoreTarget(this, actualDomain, actualRootPhysical,
            actualProducerPhysical, requireCurrent, requireConfirmedHigherRetirement, recordBody, recordRetirement);
        retainActualTarget(target); // genuine Root owns partial binding construction before the first registry mutation
        originalRestoreTargetCreated = true;
        target.ConfigureActualBindings();
        return target;
    }

    private sealed class OriginalComposerRestoreTarget : ISupportedRestoreComposerTarget
    {
        private readonly ComposerRecoveryService store;
        private readonly ProfileMutationDomain domain;
        private ProfileDocumentMutationBindings? bindings;
        private object? coreExecution;
        private readonly ProfilePhysicalResourceLoan rootPhysical;
        private readonly Func<ProfilePhysicalResourceLoan> producerPhysical;
        private readonly Action requireCurrent, requireHigher;
        private readonly Action<Exception> recordBody, recordRetirement;
        private readonly object gate = new();
        private Task? producer, close, actualSourceConsumption, actualServiceImport, actualAttachmentContextRetirement;
        private TaskCompletionSource? physicalCompletion;
        private Exception? bodyFailure, retirementFailure;
        private bool closing;
        private ComposerRecoveryCodec.Captured? mainCapture;
        private DocumentRecord<ComposerPreservedInputArchive>? archive;
        private ComposerRecoveryPreservedState? publicationReference;
        private SupportedRestoreComposerCarrier? carrier;
        private SupportedRestoreComposerPublicationObservation? publication;
        private SupportedRestoreComposerPublicationObservation[]? publicationStates;

        internal OriginalComposerRestoreTarget(ComposerRecoveryService store, ProfileMutationDomain domain,
            ProfilePhysicalResourceLoan rootPhysical, Func<ProfilePhysicalResourceLoan> producerPhysical,
            Action requireCurrent, Action requireHigher, Action<Exception> recordBody, Action<Exception> recordRetirement)
        {
            this.store = store; this.domain = domain; this.rootPhysical = rootPhysical;
            this.producerPhysical = producerPhysical; this.requireCurrent = requireCurrent; this.requireHigher = requireHigher;
            this.recordBody = recordBody; this.recordRetirement = recordRetirement;
        }
        internal void ConfigureActualBindings()
        {
            RequireCurrent();
            if (bindings is not null) throw Held();
            bindings = ProfileDocumentMutationOwnership.CreateBindings(domain);
            var participant = domain.BindParticipant(store, ProfileMutationFamily.PrivateDocument);
            bindings.BindOwner(store, participant);
            store.ConfigureAttachmentLifetime(domain, participant);
            ProfileDocumentMutationOwnership.BindPath(store, store.path);
            ProfileDocumentMutationOwnership.BindPath(store,
                Path.Combine(Path.GetDirectoryName(store.path)!, ComposerPreservedInputContract.FileName));
        }
        internal ComposerRecoveryService Store => store;
        internal void RetainCoreExecution(object exactOriginal)
        {
            ArgumentNullException.ThrowIfNull(exactOriginal);
            lock (gate)
            {
                RequireCurrent();
                if (coreExecution is not null) throw Held();
                coreExecution = exactOriginal; // one original bounded owner, before any core native/file/key producer
            }
        }
        internal ComposerRecoverySnapshot Main => mainCapture?.Snapshot ?? throw Held();
        internal DocumentRecord<ComposerPreservedInputArchive> Archive => archive ?? throw Held();
        internal bool HasPreservedInput => carrier?.HasPreservedInput ?? throw Held();
        internal void RequireCurrent()
        {
            requireCurrent();
            domain.RequireOriginalSupportedRestoreConfigDirectory(Path.GetDirectoryName(store.path)!);
            if (closing || bodyFailure is not null || retirementFailure is not null || rootPhysical.FirstRetirementFailure is not null)
                throw Held();
        }
        internal void RecordBody(Exception error)
        { lock (gate) bodyFailure ??= error; try { recordBody(error); } catch { /* exact first body remains retained */ } }
        internal void RecordRetirement(Exception error)
        { lock (gate) retirementFailure ??= error; try { recordRetirement(error); } catch { /* exact physical debt remains retained */ } }
        internal void ObservePublication(SupportedRestoreComposerPublicationState state)
        {
            var states = publicationStates ?? throw Held();
            var index = (int)state - 1;
            if (index < 0 || index >= states.Length) throw Held();
            Volatile.Write(ref publication, states[index]); // no fallible receipt allocation after a partial publication
        }
        public SupportedRestoreComposerPublicationObservation? ActualPublication => Volatile.Read(ref publication);
        public Task? ActualPhysicalSettlement => physicalCompletion?.Task;

        public Task ImportOnceAsync(SupportedRestoreComposerCarrier sourceCarrier,
            Func<Func<ProfileTransferQueuedArchiveEntry, CancellationToken, Task>,
                Func<ProfileTransferDocumentArchiveEntry, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(sourceCarrier); ArgumentNullException.ThrowIfNull(consumeOriginal);
            lock (gate)
            {
                token.ThrowIfCancellationRequested(); RequireCurrent();
                if (producer is not null || sourceCarrier.ReceiverBytes <= 0) throw Held();
                carrier = sourceCarrier;
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                physicalCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                producer = RunActualAsync(start.Task, consumeOriginal, token);
                start.TrySetResult(); return producer;
            }
        }
        private async Task RunActualAsync(Task start,
            Func<Func<ProfileTransferQueuedArchiveEntry, CancellationToken, Task>,
                Func<ProfileTransferDocumentArchiveEntry, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
            CancellationToken token)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            try
            {
                var lifetime = store.attachmentLifetime ?? throw Held();
                actualServiceImport = lifetime.RunProducerWithContextObservationAsync(async () =>
                {
                    await RunActualCoreAsync(Task.CompletedTask, consumeOriginal, token).ConfigureAwait(false);
                    return true;
                }, context => actualAttachmentContextRetirement = context);
                await actualServiceImport.ConfigureAwait(false); // includes the original attachment producer context teardown
            }
            catch (Exception error) { first = error; RecordBody(error); mainCapture?.RecordBodyFailure(error); }
            finally
            {
                if (actualAttachmentContextRetirement is { } context)
                    try { await context.ConfigureAwait(false); }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                else if (actualServiceImport is not null)
                {
                    var error = new IOException("The original attachment context settlement is unconfirmed.");
                    first ??= error; RecordRetirement(error);
                }
                if (mainCapture is { } captured)
                    try { captured.Dispose(); mainCapture = null; }
                    catch (Exception error) { first ??= error; RecordRetirement(error); }
                try { requireHigher(); }
                catch (Exception error) { first ??= error; RecordRetirement(error); }
                if (first is null && bodyFailure is null && retirementFailure is null &&
                    actualServiceImport?.IsCompletedSuccessfully == true)
                    ObservePublication(SupportedRestoreComposerPublicationState.Completed);
                if (retirementFailure is { } debt) physicalCompletion!.TrySetException(debt);
                else physicalCompletion!.TrySetResult();
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }

        private async Task RunActualCoreAsync(Task start,
            Func<Func<ProfileTransferQueuedArchiveEntry, CancellationToken, Task>,
                Func<ProfileTransferDocumentArchiveEntry, CancellationToken, Task>, CancellationToken, Task> consumeOriginal,
            CancellationToken token)
        {
            await start.ConfigureAwait(false); Exception? first = null;
            try
            {
                RequireCurrent();
                if (!ReferenceEquals(producerPhysical(), ProfileMutationDomain.CurrentPhysicalResources)) throw Held();
                var mainSeen = 0; var archiveSeen = 0;
                actualSourceConsumption = consumeOriginal((model, ct) =>
                {
                    RequireCurrent(); ct.ThrowIfCancellationRequested();
                    if (++mainSeen != 1) throw Held();
                    var borrowed = ComposerRecoveryTransferRestoreProjection.BorrowUnpreparedMain(model, ct);
                    mainCapture = store.CaptureForActualServiceOperation(borrowed, ct);
                    publicationReference = mainCapture.Snapshot.PreservedInput;
                    if ((publicationReference is not null) != HasPreservedInput) throw Held();
                    return Task.CompletedTask; // attachment arrays were copied before the real source model retires
                }, (model, ct) =>
                {
                    RequireCurrent(); ct.ThrowIfCancellationRequested();
                    if (++archiveSeen != 1) throw Held();
                    archive = ComposerRecoveryTransferRestoreProjection.CaptureActiveArchive(model, ct);
                    return Task.CompletedTask; // immutable archive strings belong to the retained target now
                }, token) ?? throw Held();
                await actualSourceConsumption.ConfigureAwait(false);
                RequireCurrent();
                if (mainSeen != 1 || archiveSeen != (HasPreservedInput ? 1 : 0) || mainCapture is null ||
                    HasPreservedInput != (archive is not null)) throw Held();
                var facts = ComposerRecoveryTransferRestoreProjection.ArchiveFacts(publicationReference);
                var archivePayloadSha256 = publicationReference is ComposerManagedInputReference
                    ? ComposerRecoveryCodec.ManagedArchiveSha256(archive?.ImmutablePayload ?? throw Held(), token)
                    : string.Empty;
                var states = new SupportedRestoreComposerPublicationObservation[5];
                publicationStates = states; // retained before allocation of any individual observation
                for (var i = 0; i < states.Length; i++)
                    states[i] = new(carrier ?? throw Held(), (SupportedRestoreComposerPublicationState)(i + 1),
                        facts.Identity, facts.PairSha256) { ArchivePayloadSha256 = archivePayloadSha256 };
                await ProfileDocumentMutationOwnership.RunAsync(store,
                    () => store.RestoreOriginalFreshTargetCoreAsync(this, token), token).ConfigureAwait(false);
                RequireCurrent(); requireHigher();
            }
            catch (Exception error) { first = error; RecordBody(error); mainCapture?.RecordBodyFailure(error); }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
        public ValueTask DisposeAsync()
        {
            store.attachmentLifetime?.RequireNotCurrentProducerOrReader();
            lock (gate)
            {
                if (close is not null) return new(close);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                closing = true;
                close = CloseActualAsync(start.Task);
                start.TrySetResult(); return new(close);
            }
        }
        private async Task CloseActualAsync(Task start)
        {
            await start.ConfigureAwait(false);
            if (producer is { } actual) try { await actual.ConfigureAwait(false); } catch { /* exact A retained on original target */ }
            if (physicalCompletion is { } settlement) await settlement.Task.ConfigureAwait(false);
            // No Root close/reacquisition/release here. The original Root owns
            // the descriptors and closes this child before those lower owners.
            if (coreExecution is IAsyncDisposable core) await core.DisposeAsync().ConfigureAwait(false);
            if (bindings is { } actualBindings) await actualBindings.CloseProfileDocumentBindingsAsync().ConfigureAwait(false);
            else await domain.CloseProfileMutationDomainAsync().ConfigureAwait(false);
            if (store.attachmentLifetime is { } lifetime) await lifetime.DisposeAsync().ConfigureAwait(false);
            archive = null;
        }
    }
}
