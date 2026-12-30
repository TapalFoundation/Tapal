// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Core.Lifetime;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // These are product receivers for the existing Journal action and encrypted
    // document. The shared coalescer owns selection, attempts and clean cohorts.
    private sealed class JournalAutoOffer(JournalUnfinishedOwnerCapture capture, JournalUnfinishedWorkService service,
        JournalUnfinishedWorkPayload? payload, IObservedDocumentState<JournalUnfinishedWorkPayload>? boundAtOffer)
    {
        internal readonly JournalUnfinishedOwnerCapture Capture = capture;
        internal readonly JournalUnfinishedWorkService Service = service;
        internal readonly JournalUnfinishedWorkPayload? Payload = payload;
        internal readonly IObservedDocumentState<JournalUnfinishedWorkPayload>? BoundAtOffer = boundAtOffer;
        internal JournalAutoParent? Parent;
        internal Task<DocumentChangeOutcome<JournalUnfinishedWorkPayload>>? PublishTask;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement PublishSettlement = new();
        internal DocumentChangeOutcome<JournalUnfinishedWorkPayload>? PublishOutcome;
        internal Exception? FirstFailure;
        internal long? Version;
        internal bool Accepted, MemoryResolved, KnownPreBodyRefusal, PublishEntered;
    }

    private sealed class JournalAutoParent
    {
        internal JournalAutoOffer? Initial;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run? Run;
        internal JournalAutoReader? Starter;
        internal JournalAutoPreparation? Preparation;
        internal Task<OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>? FullTask;
        internal Task? OriginalActionTask;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUse? Reader, Cleanup, Presentation;
        internal InvocationMarker<JournalAutoParent>? Invocation, PreviousInvocation;
        internal Exception? FirstFailure, LaterFailure;
        internal bool BodyEntered, BodyReturned, ActionReturned, FullReturned;
    }

    private sealed class JournalAutoReader
    {
        internal Task? FullTask, OriginalParentTask, OriginalJoinTask, TailTask;
        internal JournalAutoPreparation? Preparation;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run? LogicalRun;
        internal JournalAutoOffer? LogicalCapture;
        internal long LogicalOfferVersion;
        internal Task<OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome?>? LogicalTask;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome? LogicalOutcome;
        internal bool LogicalResolutionReturned;
        internal JournalAutoReader? Previous;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUse? Use;
        internal Exception? FirstFailure;
        internal bool Returned, RenewalNeeded;
    }

    // One actual preparation invocation, owned by its original Run/parent.
    // The returned typed Task and read receiver/result/settlement are retained
    // before entry; no offer-scoped once flag is reset to permit another read.
    private sealed class JournalAutoPreparation
    {
        internal required OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run Run;
        internal required JournalAutoOffer Offer;
        internal required long OfferVersion;
        internal Task<OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome?>? FullTask;
        internal IOriginalDocumentOperation<DocumentReadOutcome<JournalUnfinishedWorkPayload>>? ReadReceiver;
        internal Task<DocumentReadOutcome<JournalUnfinishedWorkPayload>>? ReadTask;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement ReadSettlement = new();
        internal DocumentReadOutcome<JournalUnfinishedWorkPayload>? ReadOutcome;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome? Outcome;
        internal Exception? FirstFailure, LaterFailure;
        internal bool Returned;
    }

    // One real manual invocation, retained by its existing Calendar-owned Full.
    // These are original input/result/source-use facts, never a second scheduler.
    private sealed class JournalAutoManualAction
    {
        internal JournalUnfinishedOwnerCapture? Capture;
        internal JournalAutoOffer? Offer;
        internal long OfferVersion;
        internal Task? FullTask;
        internal JournalExplicitSaveAssociation? Save;
        internal JournalDiscardResult? Discard;
        internal JournalAutoReader? PreparationReader;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPendingResolutionState ResolutionState;
        internal OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUse? ResolutionUse;
    }

    private sealed record JournalDiscardResult(JournalUnfinishedOwnerCapture OriginalCapture);

    private OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>? journalAutoCheckpoint;
    private JournalAutoOffer? journalAutoAccepted;
    private JournalAutoOffer? journalAutoLastPublishedOffer;
    private IObservedDocumentState<JournalUnfinishedWorkPayload>? journalAutoLastPublished;
    private JournalAutoReader? journalAutoReader;
    private JournalAutoParent? journalAutoParent;
    private Task? journalAutoRetirement, journalAutoClose;
    private Exception? journalAutoFailure;
    private bool journalAutoHeld, journalAutoInputClosed, journalAutoConstructionEntered;
    private readonly AsyncLocal<InvocationMarker<JournalAutoParent>?> currentJournalAutoParent = new();

    private JournalUnfinishedOwnerCapture? journalOrdinaryCloseCapture;
    private bool journalOrdinaryClosePreparing, journalOrdinaryCloseConsumed, journalOrdinaryCloseRefused;

    private bool HasJournalAutomaticRecoveryPending => journalAutoAccepted is
        { MemoryResolved: false } || journalAutoReader is { Returned: false } ||
        journalAutoCheckpoint is { Held: true } || journalAutoHeld || journalAutoFailure is not null;

    private bool OwnsJournalAutomaticRecoveryOrigin(JournalUnfinishedOwnerCapture capture,
        JournalUnfinishedWorkService service) =>
        Dispatcher.UIThread.CheckAccess() && ReferenceEquals(service, journalUnfinishedWorkService) &&
        service.IsConfiguredForCurrentProfile && ReferenceEquals(JournalStore, capture.Store) &&
        ReferenceEquals(statusPresentationActor, capture.Actor) && journal.EditorOpen &&
        ReferenceEquals(journalSelectedOriginal, capture.SelectedOriginal) &&
        capture.ReadProfileEpoch == journalReadProfileEpoch &&
        capture.Editor.Origin.DatabaseEpoch == journalDraftProfileEpoch &&
        capture.Editor.Origin.CreationOperationId == journalCreationOperation &&
        capture.RouteRevision == journalRouteRevision &&
        ReferenceEquals(selectedNavigationItem, capture.Navigation) &&
        ReferenceEquals(selectedCompanionItem, capture.Companion) &&
        capture.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        capture.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
        capture.WriteUncertain == journalWriteUncertain &&
        capture.Editor.OriginalNeedsReview == journalOriginalNeedsReview &&
        capture.LastExplicitSave == journalLastExplicitSave?.Observe() &&
        ReferenceEquals(capture.RecoveredSaveFacts, journalRecoveredSaveFacts);

    private void RequireIndependentJournalAutoParent()
    {
        for (var marker = currentJournalAutoParent.Value; marker is not null;
            marker = marker.Owner.PreviousInvocation)
            if (marker.IsActive) throw new InvalidOperationException(
                "A Journal checkpoint cannot join its own original action.");
    }

    private OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>> EnsureJournalAutoCheckpoint()
    {
        if (journalAutoCheckpoint is { } existing) return existing;
        if (journalAutoConstructionEntered)
            throw new InvalidOperationException("The original Journal checkpoint construction did not return.");
        journalAutoConstructionEntered = true; // Before constructor/partial graph work; never retried.
        // A true body cut, not a lifetime capacity workaround. Actual Task,
        // physical funding and original source-use retirement remain separate.
        var plan = new OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalTypedPreparationCohortPlan(
                2, 32, 16, 16, 343, 2132, 2, 32, PrepareJournalAutoAsync);
        var created = new OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>(
                this, this, this, EnterJournalAutoParentAsync,
                offer => OwnsJournalAutomaticRecoveryOrigin(offer.Capture, offer.Service),
                PublishJournalAutoAsync, ObserveJournalAuto,
                NotifyJournalAutoDrain, _ => RequireIndependentJournalAutoParent(),
                long.MaxValue, plan);
        journalAutoCheckpoint = created;
        return created;
    }

    private Task<OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome?> PrepareJournalAutoAsync(
        OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run run, JournalAutoOffer offer)
    {
        var parent = currentJournalAutoParent.Value?.Owner;
        if (parent is null || !ReferenceEquals(parent.Run, run) || parent.Starter is null ||
            parent.Preparation is not null || !ReferenceEquals(run.PreparationCapture, offer) ||
            run.OriginalPreparationOfferVersion is not { } ordinal || ordinal < 1)
            throw new InvalidOperationException("Journal preparation has no original assigned source identity.");
        var received = new JournalAutoPreparation { Run = run, Offer = offer, OfferVersion = ordinal };
        parent.Preparation = received;
        parent.Starter.Preparation = received;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync(); received.FullTask = actual; // SAME returned typed Task before callbacks/read.
        start.TrySetResult();
        return actual;

        async Task<OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome?> RunAsync()
        {
            await start.Task;
            try
            {
                if (!OwnsJournalAutomaticRecoveryOrigin(offer.Capture, offer.Service) || HasUnsettledJournalRecovery)
                    return null; // Opaque/currentness refusal stays held, never known logical settlement.
                if (offer.Payload is null)
                {
                    if (ReferenceEquals(journalAutoAccepted, offer))
                        journalRecoveryStatus = JournalText("recovery-unsupported-input");
                    return null;
                }
                if (offer.BoundAtOffer is { } bound &&
                    ReferenceEquals(CaptureBoundJournalCheckpoint(offer.Capture), bound))
                    return Receive(OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationDisposition.Prepared, bound);
                var operation = offer.Service.Store.ReserveRead();
                received.ReadReceiver = operation;
                var read = RunJournalRecoveryOperationAsync(operation, received.ReadSettlement);
                received.ReadTask = read;
                var outcome = await read;
                received.ReadOutcome = outcome;
                if (!received.ReadSettlement.ManagedWriterRetirementConfirmed)
                    throw new InvalidOperationException("The original Journal read writer did not confirm retirement.");
                if (!OwnsJournalAutomaticRecoveryOrigin(offer.Capture, offer.Service)) return null;
                if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
                {
                    if (ReferenceEquals(journalAutoAccepted, offer)) journalRecoveryStatus = JournalText("recovery-held");
                    return null;
                }
                if (observed.Record.State == VersionedDocumentState.Active)
                {
                    if (ReferenceEquals(journalAutoAccepted, offer)) journalRecoveryStatus = JournalText("recovery-other-note");
                    return Receive(OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationDisposition.RefusedBeforePublication, null);
                }
                return Receive(OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationDisposition.Prepared, observed);
            }
            catch (Exception error)
            {
                received.FirstFailure ??= error; offer.FirstFailure ??= error; journalRecoveryStorageFailure ??= error;
                try { run.RetainFailure(OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Phase.Preparation,
                    (object?)received.ReadReceiver ?? received, error, received.ReadTask); }
                catch (Exception later) { received.LaterFailure ??= later; parent.LaterFailure ??= later; }
                throw;
            }
        }

        OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome Receive(
            OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationDisposition disposition,
            IObservedDocumentState<JournalUnfinishedWorkPayload>? prepared)
        {
            var outcome = new OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationOutcome(this, disposition, prepared, received);
            received.Outcome = outcome; received.Returned = true;
            return outcome;
        }
    }

    private async Task<DocumentChangeOutcome<JournalUnfinishedWorkPayload>> PublishJournalAutoAsync(
        OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run run, JournalAutoOffer offer,
        IObservedDocumentState<JournalUnfinishedWorkPayload> prepared)
    {
        if (!OwnsJournalAutomaticRecoveryOrigin(offer.Capture, offer.Service) ||
            HasUnsettledJournalRecovery || offer.PublishEntered)
            throw new InvalidOperationException("The original Journal checkpoint publication is unavailable.");
        offer.PublishEntered = true;
        try
        {
            var payload = offer.Payload;
            if (payload is null)
            { if (ReferenceEquals(journalAutoAccepted, offer))
                    journalRecoveryStatus = JournalText("recovery-unsupported-input");
                throw new InvalidDataException("The captured Journal input is unsupported."); }
            var identity = prepared.Record.State == VersionedDocumentState.Active
                ? prepared.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
            var receiver = offer.Service.Store.ReserveReplace(prepared, identity, payload);
            var actual = RunJournalRecoveryOperationAsync(receiver, offer.PublishSettlement);
            offer.PublishTask = actual;
            var outcome = await actual;
            offer.PublishOutcome = outcome;
            if (!offer.PublishSettlement.ManagedWriterRetirementConfirmed)
                throw new InvalidOperationException("The original Journal publication writer did not confirm retirement.");
            return outcome;
        }
        catch (InvalidDataException) when (offer.Payload is null)
        { throw; } // known invalid input, not a storage failure
        catch (Exception error)
        {
            offer.FirstFailure ??= error; journalRecoveryStorageFailure ??= error;
            try { run.RetainFailure(OriginalCheckpointCoalescer<JournalAutoOffer,
                IObservedDocumentState<JournalUnfinishedWorkPayload>,
                DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Phase.Publication,
                (object?)offer.PublishTask ?? offer.Service, error, offer.PublishTask); }
            catch (Exception later) { if (offer.Parent is { } parent) parent.LaterFailure ??= later; else journalAutoFailure ??= later; }
            throw;
        }
    }

    private IObservedDocumentState<JournalUnfinishedWorkPayload>? ObserveJournalAuto(
        OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run run, JournalAutoOffer offer,
        IObservedDocumentState<JournalUnfinishedWorkPayload> prepared,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload> outcome)
    {
        if (!ReferenceEquals(outcome, offer.PublishOutcome) || offer.FirstFailure is not null ||
            offer.Parent is { LaterFailure: not null } || HasUnsettledJournalRecovery ||
            !OwnsJournalAutomaticRecoveryOrigin(offer.Capture, offer.Service)) return null;
        if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified ||
            !ReferenceEquals(outcome.MatchedOriginal, prepared) ||
            outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
        { if (ReferenceEquals(journalAutoAccepted, offer))
                journalRecoveryStatus = JournalText("recovery-changed");
            return null; }
        journalAutoLastPublished = published;
        journalAutoLastPublishedOffer = offer;
        journalRecoveryObservation = journalRecoveryBoundCheckpoint = published;
        journalRecoveryBoundOrigin = offer.Capture.Editor.Origin;
        offer.MemoryResolved = true;
        if (ReferenceEquals(journalAutoAccepted, offer))
            journalRecoveryStatus = JournalText("recovery-kept");
        return published;
    }

    private void NotifyJournalAutoLatestIfCurrent()
    {
        var latest = journalAutoAccepted;
        if (latest is not null && ReferenceEquals(journalAutoAccepted, latest) &&
            OwnsJournalAutomaticRecoveryOrigin(latest.Capture, latest.Service)) NotifyJournal();
    }

    private void NotifyJournalAutoDrain(OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run run)
    {
        // The original drain also runs when preparation returned no candidate
        // or failed before any publication outcome existed. Publish only the
        // current offer's status; an older outcome cannot repaint a newer one.
        NotifyJournalAutoLatestIfCurrent();
    }

    // The Calendar action is the genuine entered owner. Its returned Task is
    // observed before the typed parent reports either a body or a known refusal.
    private Task<OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>
        EnterJournalAutoParentAsync(
            OriginalCheckpointCoalescer<JournalAutoOffer,
                IObservedDocumentState<JournalUnfinishedWorkPayload>,
                DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.Run run, Func<Task> body)
    {
        var parent = new JournalAutoParent { Run = run, Starter = journalAutoReader };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = RunAsync(); parent.FullTask = full; journalAutoParent = parent;
        start.TrySetResult();
        return full;

        async Task<OriginalCheckpointCoalescer<JournalAutoOffer,
            IObservedDocumentState<JournalUnfinishedWorkPayload>,
            DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome> RunAsync()
        {
            await start.Task;
            var scheduler = journalAutoCheckpoint ?? throw new InvalidOperationException("Journal checkpoint source missing.");
            var prior = currentJournalAutoParent.Value;
            parent.Invocation = new(parent); parent.PreviousInvocation = prior;
            currentJournalAutoParent.Value = parent.Invocation;
            try
            {
                parent.Reader = scheduler.AcquireOriginalCohortReader(parent);
                var initial = run.InitialCapture ?? throw new InvalidOperationException("Journal checkpoint input missing.");
                parent.Initial = initial; initial.Parent = parent;
                parent.Cleanup = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<JournalAutoOffer,
                        IObservedDocumentState<JournalUnfinishedWorkPayload>,
                        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUseKind.Cleanup);
                parent.Presentation = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<JournalAutoOffer,
                        IObservedDocumentState<JournalUnfinishedWorkPayload>,
                        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUseKind.Presentation);
                var action = StartJournalActionOwned(async () =>
                {
                    parent.BodyEntered = true;
                    await body(); parent.BodyReturned = true;
                });
                parent.OriginalActionTask = action;
                await action; parent.ActionReturned = true;
                if (parent.BodyEntered && !parent.BodyReturned)
                    throw new InvalidOperationException("The original Journal body did not return.");
                // Observe the actual original action before returning source roles.
                parent.Presentation.ReceiveOriginalTask(action);
                parent.Presentation.ReceiveOriginalResult(initial.PublishOutcome);
                parent.Presentation.ReturnSourceUseOnce();
                parent.Cleanup.ReceiveOriginalTask(action);
                parent.Cleanup.ReceiveOriginalResult(initial.PublishOutcome);
                parent.Cleanup.ReturnSourceUseOnce();
                parent.Reader.ReceiveOriginalTask(action);
                parent.Reader.ReturnSourceUseOnce();
                var disposition = parent.BodyEntered
                    ? OriginalCheckpointCoalescer<JournalAutoOffer,
                        IObservedDocumentState<JournalUnfinishedWorkPayload>,
                        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted
                    : disposed || calendarEditMutationOwnershipClosed
                    ? OriginalCheckpointCoalescer<JournalAutoOffer,
                        IObservedDocumentState<JournalUnfinishedWorkPayload>,
                        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.RefusedBeforeCheckpointBody
                    : throw new InvalidOperationException("The original Journal action did not establish body admission.");
                if (!parent.BodyEntered)
                {
                    initial.KnownPreBodyRefusal = true;
                    if (ReferenceEquals(journalAutoAccepted, initial))
                    {
                        journalAutoHeld = true;
                        journalRecoveryStatus = JournalText("recovery-held");
                        // The shared no-body path has no drain notification.
                        // Publish the known refusal while this is still the
                        // latest source-owned offer; any callback fault stays
                        // in the original parent Full task.
                        NotifyJournalAutoLatestIfCurrent();
                    }
                }
                var returned = new OriginalCheckpointCoalescer<JournalAutoOffer,
                    IObservedDocumentState<JournalUnfinishedWorkPayload>,
                    DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome(
                        this, disposition, parent);
                parent.FullReturned = true;
                return returned;
            }
            catch (Exception failure)
            {
                parent.FirstFailure ??= failure;
                journalAutoFailure ??= failure;
                journalAutoHeld = true;
                throw;
            }
            finally
            {
                parent.Invocation?.End(); currentJournalAutoParent.Value = prior;
            }
        }
    }

    private void QueueJournalAutomaticRecovery(JournalUnfinishedOwnerCapture? captured = null)
    {
        if (!IsJournalActor || journalAutoInputClosed ||
            journalUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service ||
            journalRecoveryStorageFailure is not null ||
            (journalRecoveryRetainedOperation is { } retained &&
                !ReferenceEquals(retained, journalAutoReader?.Preparation?.ReadReceiver))) return;
        var capture = captured ?? CaptureJournalUnfinishedEditor();
        if (capture is null || !capture.Editor.WasDirty && !capture.WriteUncertain) return;
        if (!HasJournalAutomaticRecoveryPending && IsExactJournalInputKept(capture)) return;
        if (journalAutoAccepted is { Accepted: true, MemoryResolved: false } activeOffer &&
            (SameJournalAutoInput(activeOffer.Capture, capture) ||
             (activeOffer.Capture.Editor == capture.Editor &&
              activeOffer.Capture.EditorRevision == capture.EditorRevision &&
              activeOffer.Capture.WriteUncertain == capture.WriteUncertain &&
              activeOffer.Capture.NotificationDebt == capture.NotificationDebt &&
              ReferenceEquals(activeOffer.Capture.Store, capture.Store) &&
              ReferenceEquals(activeOffer.Capture.Actor, capture.Actor) &&
              activeOffer.Capture.RouteRevision == capture.RouteRevision &&
              capture.LastExplicitSave is { EffectReturnedNormally: false, CommitOutcomeUncertain: false,
                  ReturnedWithCleanupFailure: false, OriginalEffectFailure: null }))) return;
        JournalUnfinishedWorkPayload? payload;
        try { payload = CaptureJournalUnfinishedPayload(capture); }
        catch (ArgumentException) { payload = null; }
        catch (InvalidDataException) { payload = null; }
        var offer = new JournalAutoOffer(capture, service, payload, CaptureBoundJournalCheckpoint(capture));
        journalOrdinaryCloseRefused = false;
        journalAutoAccepted = offer; // original immutable input before a callback or gate
        try
        {
            if (journalAutoCheckpoint is null && journalAutoConstructionEntered)
            { journalAutoHeld = true; journalRecoveryStatus = JournalText("recovery-held"); return; }
            var scheduler = EnsureJournalAutoCheckpoint();
            offer.Version = scheduler.Accept(offer); offer.Accepted = offer.Version is not null;
            if (!offer.Accepted || scheduler.Held) journalAutoHeld = true;
            journalRecoveryStatus = JournalText(journalAutoHeld ? "recovery-held" : "recovery-pending");
            if (!journalAutoHeld) StartPendingJournalAutoCheckpoint();
        }
        catch (Exception failure)
        {
            journalAutoFailure ??= failure; journalAutoHeld = true;
            journalRecoveryStatus = JournalText("recovery-held");
        }
    }

    private void StartPendingJournalAutoCheckpoint()
    {
        if (journalAutoInputClosed || journalAutoHeld || journalAutoFailure is not null ||
            journalAutoCheckpoint is not { Held: false } scheduler ||
            HasUnresolvedJournalLogicalPreparation ||
            journalAutoReader is { Returned: false } ||
            journalAutoParent is { FullReturned: false } ||
            journalAutoRetirement is { IsCompleted: false } ||
            journalAutoAccepted is not { Accepted: true, Version: not null, MemoryResolved: false,
                KnownPreBodyRefusal: false } ||
            HasUnsettledJournalRecovery) return;
        var receiver = new JournalAutoReader { Previous = journalAutoReader };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = RunAsync(); receiver.FullTask = full; journalAutoReader = receiver;
        RetainJournalAutoStarterTail(receiver);
        start.TrySetResult();

        async Task RunAsync()
        {
            await start.Task;
            try
            {
                var renewal = BeginJournalAutoCleanCohortRenewal(receiver);
                if (renewal is not null) await renewal;
                var use = scheduler.AcquireOriginalCohortReader(receiver);
                receiver.Use = use;
                try
                {
                    var parent = scheduler.StartPending(use); receiver.OriginalParentTask = parent;
                    if (parent is not null)
                    {
                        use.ReceiveOriginalTask(parent);
                        await parent;
                        var join = scheduler.JoinPendingAsync(use);
                        receiver.OriginalJoinTask = join;
                        await join;
                    }
                    CaptureJournalLogicalPreparation(use, receiver);
                    receiver.RenewalNeeded = use.RenewalNeeded;
                    use.ReturnSourceUseOnce();
                }
                catch (Exception failure)
                { use.RetainOriginalFailure(failure, null); throw; }
                receiver.Returned = true;
            }
            catch (Exception failure)
            {
                receiver.FirstFailure ??= failure; journalAutoFailure ??= failure;
                journalAutoHeld = true; journalRecoveryStatus = JournalText("recovery-held");
                // Parent/use retirement may fail after the coalescer's final
                // drain callback. Keep that original fault and still publish
                // the held state for the latest source-owned offer.
                try { NotifyJournalAutoLatestIfCurrent(); }
                catch (Exception later) { throw new AggregateException(failure, later); }
                throw;
            }
        }
    }

    private void RetainJournalAutoStarterTail(JournalAutoReader receiver)
    {
        var full = RunAsync(); receiver.TailTask = full;
        async Task RunAsync()
        {
            try
            {
                await (receiver.FullTask ?? throw new InvalidOperationException("Journal checkpoint starter missing."));
                if (ReferenceEquals(journalAutoReader, receiver) && !journalAutoInputClosed &&
                    !HasUnresolvedJournalLogicalPreparation &&
                    (receiver.RenewalNeeded || journalAutoAccepted is { Accepted: true, MemoryResolved: false }))
                    StartPendingJournalAutoCheckpoint();
            }
            catch (Exception failure)
            { journalAutoFailure ??= failure; journalAutoHeld = true; throw; }
        }
    }

    private Task? BeginJournalAutoCleanCohortRenewal(JournalAutoReader? originalStarter = null)
    {
        RequireIndependentJournalAutoParent();
        if (journalAutoCheckpoint is not { Held: false } scheduler || journalAutoFailure is not null) return null;
        if (HasUnresolvedJournalLogicalPreparation) return null;
        if (journalAutoRetirement is { IsCompleted: false } active) return active;
        // A supplied starter with no predecessor is the first cohort. Do not
        // fall back to the current reader: it would await its own FullTask.
        var previous = originalStarter is null ? journalAutoReader : originalStarter.Previous;
        if (previous is null) return null;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = RunAsync(); journalAutoRetirement = full; start.TrySetResult();
        return full;
        async Task RunAsync()
        {
            await start.Task;
            try
            {
                if (previous.FullTask is { } prior) await prior;
                scheduler.CloseCurrentCohortInput();
                var retire = scheduler.RetireCurrentCohortAsync();
                await retire; scheduler.PrepareNextCohortOnce();
                if (originalStarter is not null) originalStarter.Previous = null;
            }
            catch (Exception failure)
            { journalAutoFailure ??= failure; journalAutoHeld = true; throw; }
        }
    }

    private bool HasUnresolvedJournalLogicalPreparation => journalAutoReader is
        { LogicalRun: not null, LogicalOutcome: not null, LogicalResolutionReturned: false };

    private static void CaptureJournalLogicalPreparation(
        OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalCohortUse use, JournalAutoReader reader)
    {
        // This Reader was actually enrolled BEFORE Start. Classification closes
        // new Reader enrollment. Copy all guarded facts before returning THIS use.
        var run = use.CurrentRun;
        if (run is null || !run.OriginalPreparationClassificationFinal || !run.OriginalPreparationRefused ||
            run.OriginalPreparationRefusalResolved) return;
        var capture = run.PreparationCapture;
        var ordinal = run.OriginalPreparationOfferVersion;
        var task = run.OriginalTypedPreparationTask;
        var outcome = run.OriginalTypedPreparationOutcome;
        if (capture is null || ordinal is not { } originalOrdinal || originalOrdinal < 1 ||
            reader.Preparation is not { Returned: true, FirstFailure: null, LaterFailure: null } preparation ||
            !ReferenceEquals(preparation.Run, run) || !ReferenceEquals(preparation.Offer, capture) ||
            originalOrdinal != preparation.OfferVersion || !ReferenceEquals(task, preparation.FullTask) ||
            !ReferenceEquals(outcome, preparation.Outcome) || !ReferenceEquals(outcome?.OriginalResult, preparation) ||
            outcome?.Disposition != OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPreparationDisposition.RefusedBeforePublication ||
            preparation.ReadTask is not { IsCompletedSuccessfully: true } ||
            !preparation.ReadSettlement.ManagedWriterRetirementConfirmed ||
            preparation.ReadOutcome is not { Disposition: DocumentReadDisposition.Observed,
                Observation.Record.State: VersionedDocumentState.Active })
            throw new InvalidOperationException("Journal logical refusal has no exact returned original read record.");
        reader.LogicalRun = run; reader.LogicalCapture = capture; reader.LogicalOfferVersion = originalOrdinal;
        reader.LogicalTask = task; reader.LogicalOutcome = outcome;
    }

    private async Task<JournalAutoReader?> JoinJournalAutoStarterAsync()
    {
        // Independent caller joins the SAME original starter and actual tail.
        // No new Reader/getter alias is acquired after typed refusal closes intake.
        var starter = journalAutoReader;
        Exception? first = null;
        async Task Join(Task? actual)
        {
            if (actual is null) return;
            try { await actual; }
            catch (Exception error) { first = first is null ? error : ReferenceEquals(first, error)
                ? first : new AggregateException(first, error); }
        }
        await Join(starter?.FullTask); await Join(starter?.TailTask);
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return starter;
    }

    private async Task<bool> JoinJournalAutomaticRecoveryAsync(JournalUnfinishedOwnerCapture capture,
        bool continueOrdinaryAction = false, JournalAutoManualAction? manual = null)
    {
        RequireIndependentJournalAutoParent();
        if (journalAutoCheckpoint is not null)
        {
            try
            {
                var renewal = journalAutoRetirement;
                if (renewal is not null) await renewal;
                var starter = await JoinJournalAutoStarterAsync();
                if (!ReferenceEquals(starter, journalAutoReader)) return false; // A genuine newer starter wins; no late recapture.
                if (manual is not null && starter is { Returned: true, LogicalRun: not null,
                        LogicalCapture: { Accepted: true } refused, LogicalResolutionReturned: false } &&
                    starter.LogicalOfferVersion > 0 && SameJournalAutoInput(refused.Capture, capture))
                {
                    manual.PreparationReader = starter;
                    manual.Offer = refused; manual.OfferVersion = starter.LogicalOfferVersion;
                }
            }
            catch (Exception failure) when (continueOrdinaryAction)
            {
                journalAutoFailure ??= failure; journalRecoveryStorageFailure ??= failure; journalAutoHeld = true;
                journalRecoveryStatus = JournalText("recovery-held");
            }
        }
        return OwnsJournalUnfinishedEditorCapture(capture, capture.OperationRevision);
    }

    private Task StartJournalManualActionOwned(Func<JournalAutoManualAction, Task> producer) =>
        StartJournalActionOwned(async () =>
        {
            var receiver = new JournalAutoManualAction();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // SAME original Calendar-owned inner and outer Full. Retain the
            // genuine inner Task before releasing its body/callback start.
            var actual = StartJournalActionOwned(async () => { await start.Task; await producer(receiver); });
            receiver.FullTask = actual; start.TrySetResult();
            await actual;
            await ResolveJournalLogicalPreparationAsync(receiver);
        });

    private bool OwnsJournalLogicalManualSource(JournalAutoManualAction manual, JournalAutoPreparation preparation) =>
        manual.Capture is { } capture && IsJournalActor && !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        !calendarEditMutationOwnershipClosed && !calendarEditMutationCloseUnconfirmed &&
        calendarEditMutationSetupFailure is null && calendarEditMutationCloseFailure is null &&
        !HasUnsettledJournalRecovery && !journalNotificationDebt && !journalWriteUncertain &&
        ReferenceEquals(JournalStore, capture.Store) && ReferenceEquals(statusPresentationActor, capture.Actor) &&
        ReferenceEquals(preparation.Offer.Service, journalUnfinishedWorkService) &&
        preparation.Offer.Service.IsConfiguredForCurrentProfile &&
        capture.ReadProfileEpoch == journalReadProfileEpoch &&
        capture.Editor.Origin.DatabaseEpoch == journalDraftProfileEpoch && capture.RouteRevision == journalRouteRevision &&
        ReferenceEquals(capture.Navigation, selectedNavigationItem) && ReferenceEquals(capture.Companion, selectedCompanionItem) &&
        capture.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        capture.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];

    private async Task ResolveJournalLogicalPreparationAsync(JournalAutoManualAction manual)
    {
        RequireIndependentJournalAutoParent();
        if (journalAutoFailure is not null || journalAutoHeld || journalAutoCheckpoint is not { Held: false } scheduler ||
            manual.FullTask is not { IsCompletedSuccessfully: true } full ||
            manual.Offer is not { Accepted: true } offer || manual.OfferVersion < 1 ||
            manual.PreparationReader is not { Returned: true, LogicalResolutionReturned: false, LogicalRun: { } logical,
                LogicalCapture: { } preparationCapture, LogicalTask: { } task, LogicalOutcome: { } outcome,
                Preparation: { Returned: true, FirstFailure: null, LaterFailure: null } preparation } reader ||
            manual.Capture is not { } capture || !ReferenceEquals(preparationCapture, offer) ||
            reader.LogicalOfferVersion != manual.OfferVersion || !SameJournalAutoInput(offer.Capture, capture) ||
            !ReferenceEquals(task, preparation.FullTask) || !ReferenceEquals(outcome, preparation.Outcome) ||
            !ReferenceEquals(outcome.OriginalResult, preparation) || !preparation.ReadSettlement.ManagedWriterRetirementConfirmed ||
            !OwnsJournalLogicalManualSource(manual, preparation)) return;
        object actualResult;
        if (manual.Save is { EffectReturnedNormally: true, OriginalEffectFailure: null,
                ReturnedWithCleanupFailure: false, CommitOutcomeUncertain: false,
                ReturnedResult: { Disposition: JournalMutationDisposition.Acknowledged, Entry: not null } saved } save &&
            ReferenceEquals(save.Capture, capture)) actualResult = saved;
        else if (manual.Discard is { } discarded && ReferenceEquals(discarded.OriginalCapture, capture)) actualResult = discarded;
        else return;
        try
        {
            var joined = await JoinJournalAutoStarterAsync();
            if (!ReferenceEquals(joined, reader) || !ReferenceEquals(journalAutoReader, reader) ||
                !OwnsJournalLogicalManualSource(manual, preparation)) return;
            // PendingResolution is the only post-cut role. It receives the SAME
            // already joined inner Full and actual domain/discard receipt.
            var use = scheduler.AcquireOriginalPendingResolutionUse(manual); manual.ResolutionUse = use;
            try
            {
                use.ReceiveOriginalTask(full); use.ReceiveOriginalResult(actualResult);
                _ = use.ResolvePreparationRefusalExact(logical, preparationCapture, manual.OfferVersion);
                manual.ResolutionState = use.ReadPendingResolutionState(); // Copy before returning this exact role.
                use.ReturnSourceUseOnce();
            }
            catch (Exception error) { use.RetainOriginalFailure(error, null); throw; }
            var state = manual.ResolutionState;
            if (!state.Returned || !state.Matched || !state.LogicalRefusalResolved ||
                state.Kind != OriginalCheckpointCoalescer<JournalAutoOffer,
        IObservedDocumentState<JournalUnfinishedWorkPayload>,
        DocumentChangeOutcome<JournalUnfinishedWorkPayload>>.OriginalPendingResolutionKind.PreparationRefusal ||
                !ReferenceEquals(state.RequestedRun, logical) || !ReferenceEquals(state.Capture, offer) ||
                state.OfferVersion != manual.OfferVersion) return;
            reader.LogicalResolutionReturned = true;
            offer.MemoryResolved = true; // ONLY A's genuine disposition. state.Cleared may be false when newer B is pending.
            var renewal = BeginJournalAutoCleanCohortRenewal();
            if (renewal is not null) await renewal; // SAME actual retirement joins ALL used source runs before next cohort.
            if (!journalAutoInputClosed && journalAutoFailure is null && !journalAutoHeld)
                StartPendingJournalAutoCheckpoint(); // A genuine B remains its own source-assigned offer/ordinal.
        }
        catch (Exception error)
        { journalAutoFailure ??= error; journalAutoHeld = true; journalRecoveryStorageFailure ??= error; throw; }
    }

    private void SatisfyJournalAutomaticCapture(JournalUnfinishedOwnerCapture capture)
    {
        if (HasUnsettledJournalRecovery || HasUnresolvedJournalLogicalPreparation || journalAutoCheckpoint is not { } scheduler ||
            journalAutoAccepted is not { Accepted: true, Version: { } version, MemoryResolved: false } accepted ||
            !SameJournalAutoInput(accepted.Capture, capture)) return;
        try
        {
            var use = scheduler.AcquireOriginalPendingResolutionUse(capture);
            var resolved = use.ResolvePendingExact(accepted, version);
            use.ReceiveOriginalResult(resolved);
            use.ReturnSourceUseOnce();
            if (resolved && journalAutoFailure is null && !scheduler.Held)
            { accepted.MemoryResolved = true; journalAutoHeld = false; }
        }
        catch (Exception failure)
        { journalAutoFailure ??= failure; journalAutoHeld = true; journalRecoveryStorageFailure ??= failure; throw; }
    }

    private static bool SameJournalAutoInput(JournalUnfinishedOwnerCapture first,
        JournalUnfinishedOwnerCapture second) =>
        first.Editor == second.Editor && first.EditorRevision == second.EditorRevision &&
        first.WriteUncertain == second.WriteUncertain &&
        first.WriteUncertaintyBelongsToLastExplicitSave == second.WriteUncertaintyBelongsToLastExplicitSave &&
        first.NotificationDebt == second.NotificationDebt &&
        first.LastExplicitSave == second.LastExplicitSave &&
        ReferenceEquals(first.RecoveredSaveFacts, second.RecoveredSaveFacts) &&
        ReferenceEquals(first.Store, second.Store) && ReferenceEquals(first.Actor, second.Actor) &&
        ReferenceEquals(first.SelectedOriginal, second.SelectedOriginal) &&
        first.ReadProfileEpoch == second.ReadProfileEpoch && first.RouteRevision == second.RouteRevision &&
        ReferenceEquals(first.Navigation, second.Navigation) &&
        ReferenceEquals(first.Companion, second.Companion) &&
        first.NavigationIntent == second.NavigationIntent && first.CompanionIntent == second.CompanionIntent;

    private bool IsExactJournalInputKept(JournalUnfinishedOwnerCapture capture)
    {
        var expected = CaptureBoundJournalCheckpoint(capture);
        if (expected?.Record.ImmutablePayload is not { } kept) return false;
        if (journalAutoLastPublished is { } actual && ReferenceEquals(expected, actual) &&
            journalAutoLastPublishedOffer?.Capture.Editor != capture.Editor) return false;
        try { return kept == CaptureJournalUnfinishedPayload(capture); }
        catch (ArgumentException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    private Task CloseJournalAutomaticCheckpointAsync()
    {
        RequireIndependentJournalAutoParent();
        if (journalAutoClose is { } existing) return existing;
        journalAutoInputClosed = true;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = RunAsync(); journalAutoClose = full; start.TrySetResult();
        return full;
        async Task RunAsync()
        {
            await start.Task;
            Exception? first = null;
            async Task Join(Task? actual)
            {
                if (actual is null) return;
                try { await actual; }
                catch (Exception failure) { first = first is null ? failure :
                    ReferenceEquals(first, failure) ? first : new AggregateException(first, failure); }
            }
            await Join(journalAutoReader?.FullTask);
            await Join(journalAutoReader?.TailTask);
            await Join(journalAutoParent?.FullTask);
            await Join(journalAutoRetirement);
            if (journalAutoCheckpoint is { } scheduler)
            {
                if (first is null && journalAutoAccepted is not { MemoryResolved: false } &&
                    !journalAutoHeld && journalAutoFailure is null && !scheduler.Held)
                {
                    try
                    {
                        scheduler.CloseCurrentCohortInput();
                        var retirement = scheduler.RetireCurrentCohortAsync();
                        journalAutoRetirement = retirement;
                        await Join(retirement);
                    }
                    catch (Exception failure) { first ??= failure; }
                }
                else first ??= journalAutoFailure ?? new InvalidOperationException(
                    "The Journal checkpoint still owns unresolved original input or publication work.");
            }
            else if (journalAutoAccepted is { MemoryResolved: false } || journalAutoFailure is not null || journalAutoHeld)
                first ??= journalAutoFailure ?? new InvalidOperationException(
                    "The Journal checkpoint source was not fully received or retired.");
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
