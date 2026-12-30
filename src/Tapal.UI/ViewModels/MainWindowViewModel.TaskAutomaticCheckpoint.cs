// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Product captures and decisions use the shared original checkpoint drain.
    // Source adoption does not establish native, compiler or runtime qualification.
    private sealed record TaskAutomaticCheckpointCapture(LocalTaskUnfinishedOwnerCapture Owner, TaskUnfinishedWorkPayload Payload,
        TaskUnfinishedWorkService Service, long OriginalSaveAdmission, LocalTaskUnfinishedSaveFacts? OriginalSave, TaskUnfinishedSaveAttempt? OriginalSaveAttempt, TaskUnfinishedSaveAttempt? RecoveredSaveAttempt)
    {
        // Original live receiver cells, never part of the portable Payload.
        internal readonly TaskAutomaticCheckpointOperations Original = new();
        internal long? OfferVersion;
        internal bool AcceptReturned, MemoryResolved, KnownPreBodyRefusal;
    }

    private sealed class TaskAutomaticCheckpointOperations
    {
        internal TaskAutomaticCheckpointParent? Parent;
        internal bool ReadInvocationEntered, PublishInvocationEntered;
        internal IOriginalDocumentOperation<DocumentReadOutcome<TaskUnfinishedWorkPayload>>? ReadReceiver;
        internal IOriginalDocumentOperation<DocumentChangeOutcome<TaskUnfinishedWorkPayload>>? PublishReceiver;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement ReadSettlement = new();
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement PublishSettlement = new();
        internal Task<DocumentReadOutcome<TaskUnfinishedWorkPayload>>? ReadTask;
        internal Task<DocumentChangeOutcome<TaskUnfinishedWorkPayload>>? PublishTask;
        internal DocumentReadOutcome<TaskUnfinishedWorkPayload>? ReadOutcome;
        internal DocumentChangeOutcome<TaskUnfinishedWorkPayload>? PublishOutcome;
        internal Exception? FirstFailure, ReceiptProjectionFailure, PresentationFailure;
    }

    // Stable original domain/context/action ownership deliberately excludes current
    // raw spelling/intent so an older CAS may return while a newer immutable offer
    // remains pending. Exact-submission and manual-action predicates are unchanged.
    private bool OwnsTaskAutomaticCheckpointContext(TaskAutomaticCheckpointCapture capture)
    {
        var parent = capture.Original.Parent;
        if (parent?.ActualAdmission is not { } admitted ||
            admitted != Volatile.Read(ref localTaskSaveAdmissionRevision) ||
            !(ReferenceEquals(parent.InitialCapture, capture)
                ? capture.OriginalSaveAdmission == parent.Intake.SaveAdmission
                : capture.OriginalSaveAdmission == admitted)) return false;
        return CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed &&
            ReferenceEquals(capture.Service, taskUnfinishedWorkService) && capture.Service.IsConfiguredForCurrentProfile &&
            ReferenceEquals(capture.Owner.Actor, statusPresentationActor) &&
            ReferenceEquals(capture.Owner.Store, localTaskStore) && ReferenceEquals(capture.Owner.Profile, localStore) &&
            capture.Owner.SourceCapture == Volatile.Read(ref localTaskSourceCaptureRevision) &&
            ReferenceEquals(capture.Owner.Selection, selectedLocalTask) && ReferenceEquals(capture.Owner.Item, selectedLocalTask?.Item) &&
            (capture.Owner.Selection is null || LocalTasks.Contains(capture.Owner.Selection)) &&
            ReferenceEquals(capture.Owner.Catalogue, localTaskLists) && capture.Owner.CatalogueRevision == localTaskCatalogueRevision &&
            capture.Owner.EditorEpoch == localTaskEditorEpoch &&
            capture.Owner.ListMutation == Interlocked.Read(ref localTaskListMutationRevision) &&
            capture.Owner.QueryRevision == taskListQueryRevision && capture.Owner.ReadRevision == Volatile.Read(ref taskListReadRevision) &&
            ReferenceEquals(capture.Owner.Navigation, selectedNavigationItem) && ReferenceEquals(capture.Owner.Companion, selectedCompanionItem) &&
            capture.Owner.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            capture.Owner.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            ReferenceEquals(capture.OriginalSave, localTaskUnfinishedSaveFacts) &&
            ReferenceEquals(capture.OriginalSaveAttempt, localTaskUnfinishedSaveFacts?.Attempt) &&
            ReferenceEquals(capture.RecoveredSaveAttempt, taskRecoveredSaveAttempt);
    }

    private async Task<IObservedDocumentState<TaskUnfinishedWorkPayload>?> PrepareTaskAutomaticCheckpointAsync(
        OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture, IObservedDocumentState<TaskUnfinishedWorkPayload>, DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run, TaskAutomaticCheckpointCapture capture)
    {
        if (!OwnsTaskAutomaticCheckpointContext(capture) || HasUnsettledTaskRecovery) return null;
        // A newer accepted empty/closed editor can supersede an older dirty
        // offer. It remains an exact bounded description, never a domain Save.
        // Initial idle input creates no owner; original manual decisions still
        // resolve only their captured offer through the dedicated source role.
        IObservedDocumentState<TaskUnfinishedWorkPayload>? bound = BoundTaskCheckpoint(capture.Owner);
        if (bound?.Record.State == VersionedDocumentState.Active) return bound;
        var original = capture.Original;
        if (original.ReadInvocationEntered) throw new InvalidOperationException("The same automatic read cannot be invoked twice.");
        original.ReadInvocationEntered = true;
            taskRecoveryCloseProofInvalidated = true;
        try
        {
            var receiver = capture.Service.Store.ReserveRead();
            original.ReadReceiver = receiver; // exact receiver before its original Start
            var actual = RunTaskRecoveryOperationAsync(receiver, () => OwnsTaskAutomaticCheckpointContext(capture), original.ReadSettlement, original);
            original.ReadTask = actual;
            var outcome = await actual;
            original.ReadOutcome = outcome; // real nullable/refused outcome before projection
            if (!OwnsTaskAutomaticCheckpointContext(capture)) return null;
            if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
            { taskRecoveryStatus = TaskRecoveryText("held"); return null; }
            // An existing Active checkpoint without this actual binding is foreign
            // to unattended work, even if copied payload/record labels are equal.
            if (observed.Record.State == VersionedDocumentState.Active)
            { taskRecoveryStatus = TaskRecoveryText("other"); return null; }
            return observed;
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            taskRecoveryFailure ??= error;
            try { run.RetainFailure(OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture, IObservedDocumentState<TaskUnfinishedWorkPayload>, DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Phase.Preparation,
                (object?)original.ReadReceiver ?? capture.Service, error, original.ReadTask); }
            catch (Exception later) { original.ReceiptProjectionFailure ??= later; }
            throw; // preserve original A; separate receipt-projection B stays retained
        }
    }

    private async Task<DocumentChangeOutcome<TaskUnfinishedWorkPayload>> PublishTaskAutomaticCheckpointAsync(
        OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture, IObservedDocumentState<TaskUnfinishedWorkPayload>, DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run, TaskAutomaticCheckpointCapture capture, IObservedDocumentState<TaskUnfinishedWorkPayload> prepared)
    {
        var original = capture.Original;
        if (!OwnsTaskAutomaticCheckpointContext(capture) || HasUnsettledTaskRecovery || original.PublishInvocationEntered)
            throw new InvalidOperationException("This original automatic checkpoint cannot enter publication.");
        original.PublishInvocationEntered = true;
            taskRecoveryWriteAttemptDebt = true;
        try
        {
            var identity = prepared.Record.State == VersionedDocumentState.Active
                ? prepared.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
            var receiver = capture.Service.Store.ReserveReplace(prepared, identity, capture.Payload);
            original.PublishReceiver = receiver;
            var actual = RunTaskRecoveryOperationAsync(receiver, () => OwnsTaskAutomaticCheckpointContext(capture), original.PublishSettlement, original);
            original.PublishTask = actual;
            var outcome = await actual;
            original.PublishOutcome = outcome;
            return outcome;
        }
        catch (Exception error)
        {
            original.FirstFailure ??= error;
            taskRecoveryFailure ??= error;
            try { run.RetainFailure(OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture, IObservedDocumentState<TaskUnfinishedWorkPayload>, DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Phase.Publication,
                (object?)original.PublishReceiver ?? capture.Service, error, original.PublishTask); }
            catch (Exception later) { original.ReceiptProjectionFailure ??= later; }
            throw;
        }
    }

    private IObservedDocumentState<TaskUnfinishedWorkPayload>? ObserveTaskAutomaticCheckpoint(
        OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture, IObservedDocumentState<TaskUnfinishedWorkPayload>, DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run, TaskAutomaticCheckpointCapture capture, IObservedDocumentState<TaskUnfinishedWorkPayload> prepared,
        DocumentChangeOutcome<TaskUnfinishedWorkPayload> outcome)
    {
        var original = capture.Original;
        if (!ReferenceEquals(outcome, original.PublishOutcome) || original.FirstFailure is not null ||
            original.ReceiptProjectionFailure is not null || original.PresentationFailure is not null ||
            original.ReadReceiver is not null && !original.ReadSettlement.ManagedWriterRetirementConfirmed ||
            !original.PublishSettlement.ManagedWriterRetirementConfirmed ||
            HasUnsettledTaskRecovery || !OwnsTaskAutomaticCheckpointContext(capture)) return null;
        if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified ||
            !ReferenceEquals(outcome.MatchedOriginal, prepared) ||
            outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
        { taskRecoveryStatus = TaskRecoveryText("changed"); return null; }
            taskRecoveryObservation = taskRecoveryBoundCheckpoint = published;
            taskRecoveryBoundOrigin = capture.Payload.Editor.Origin;
            taskRecoveryBoundEditorEpoch = capture.Owner.EditorEpoch;
            taskRecoveryWriteAttemptDebt = false; taskRecoveryCloseProofInvalidated = false;
            taskRecoveryUnsafeStoredInterpretation = false;
        taskRecoveryStatus = TaskRecoveryText("kept");
        capture.MemoryResolved = true; // Known same captured CAS only; later shared/parent failure remains held.
        return published; // actual issued next state, not a reconstructed observation
    }

    // Each body yields through the shared bounded-attempt policy. The original
    // independent starter tail requests a later deliberate Start after full return.
    private OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
        IObservedDocumentState<TaskUnfinishedWorkPayload>,
        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>? taskAutomaticCheckpoints;
    private TaskAutomaticCheckpointCapture? taskAutomaticAcceptedOffer;
    private TaskAutomaticCheckpointParent? taskAutomaticCheckpointParent;
    private TaskAutomaticCheckpointReader? taskAutomaticCheckpointStarter;
    private readonly AsyncLocal<Innvt.Framework.Core.Lifetime.InvocationMarker<TaskAutomaticCheckpointParent>?>
        currentTaskAutomaticCheckpointParent = new();
    private Exception? taskAutomaticCheckpointEntryFailure;
    private Task? taskAutomaticCheckpointCloseJoin, taskSourceCaptureIncludingAutomaticClose;
    private Task? taskAutomaticCohortRetirement;
    private TaskAutomaticCheckpointCohortRenewal? taskAutomaticCohortRenewal;

    private sealed class TaskAutomaticCheckpointCohortRenewal
    {
        internal Task? FullTask, OriginalStarterTask, RetirementTask;
        internal TaskAutomaticCheckpointReader? OriginalOldCohortBorrower;
        internal Exception? FirstFailure;
        internal bool CutEntered, CutReturned, RetirementRequested,
            RetirementAwaitReturned, PreparationEntered, PreparationReturned;
    }
    private bool taskAutomaticCheckpointInputClosed;

    private sealed class TaskAutomaticCheckpointReader
    {
        internal OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalCohortUse? Use;
        internal Task? FullTask, ActualParent, ActualJoin;
        internal TaskAutomaticCheckpointCohortRenewal? Renewal;
        internal Exception? FirstFailure;
        internal TaskAutomaticCheckpointStarterTail? Tail;
        internal bool NoRunObserved, FullAwaitReturned, OriginalReaderAcquisitionEntered,
            RenewalNeededObserved;
    }

    private sealed class TaskAutomaticCheckpointStarterTail(TaskAutomaticCheckpointReader originalStarter)
    {
        internal readonly TaskAutomaticCheckpointReader OriginalStarter = originalStarter;
        internal Task? FullTask;
        internal Exception? FirstFailure;
    }

    private sealed class TaskAutomaticCheckpointParent(
        LocalTaskUnfinishedOwnerCapture? intake, bool automatic)
    {
        internal LocalTaskUnfinishedOwnerCapture? ReceivedIntake = intake;
        internal LocalTaskUnfinishedOwnerCapture Intake => ReceivedIntake ??
            throw new InvalidOperationException("The original Task checkpoint input was not received.");
        internal readonly bool Automatic = automatic;
        internal OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run? Run;
        internal OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalCohortUse?
            ReaderUse, CleanupUse, PresentationUse, ResolutionUse;
        internal OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome? TypedOutcome;
        internal TaskAutomaticCheckpointCapture? InitialCapture, ManualOffer,
            OwnedProjectionOffer, ResolutionCapture;
        internal long? ManualOfferVersion, ResolutionVersion, ActualAdmission;
        internal LocalTaskUnfinishedCompletionPublication? Completion;
        internal Task? CoreTask, FullTask, IndependentJoin, ResolutionTask;
        internal TaskAutomaticCheckpointCohortRenewal? ResolutionRenewal;
        internal Exception? EntryFailure, CoreFailure, CompletionFailure, JoinFailure,
            EntryNotificationFailure, CorePublicationFailure,
            CorePublicationCallbackFailure, FinalPublicationDebt, SourceUseFailure,
            ResolutionFailure;
        internal bool Entered, BodyRequestAttempted, KnownPreBodyRefusal,
            FullAwaitReturned, CoreAwaitReturned, CompletionAwaitReturned,
            CompletionPublicationAccepted, KeepDecisionVerified,
            ExplicitLiveDiscardReturned, ExplicitDiscardRetirementReturned,
            ResolutionEntered, ResolutionReturned, ResolutionMatched;
        internal bool CorePublicationEntered, CoreActorSubmissionEntered,
            CorePublicationReturned, CorePublicationResult,
            CorePublicationActionEntered, CorePublicationActionReturned;
        internal StatusActorSubmission? CorePublicationSubmission;
        internal Task<StatusActorTurnOutcome>? CorePublicationTask;
        internal StatusActorTurnOutcome? CorePublicationOutcome;
        internal LocalTaskUnfinishedOwnerCapture? KeepDecisionOwner, ExplicitDiscardOwner;
        internal Innvt.Framework.Core.Lifetime.InvocationMarker<TaskAutomaticCheckpointParent>?
            Invocation, ParentInvocation;
    }

    private bool HasTaskAutomaticCheckpointCloseDebt =>
        taskAutomaticCheckpointEntryFailure is not null ||
        taskAutomaticCheckpoints is { Held: true } ||
        taskAutomaticAcceptedOffer is { MemoryResolved: false } ||
        taskAutomaticCheckpointParent is { FullAwaitReturned: false } ||
        taskAutomaticCheckpointStarter is { FullAwaitReturned: false };

    private void RequireIndependentTaskAutomaticCheckpointJoin(
        OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run) =>
        RequireIndependentTaskAutomaticCheckpointParent();

    private void RequireIndependentTaskAutomaticCheckpointParent()
    {
        // Distinct manual parents can join prior automatic work. Only an actual
        // automatic flowed parent/ancestor is excluded here; aggregate close
        // retains its existing broader original self-join guard.
        for (var marker = currentTaskAutomaticCheckpointParent.Value; marker is not null;
            marker = marker.Owner.ParentInvocation)
            if (marker.IsActive && marker.Owner.Automatic)
                throw new InvalidOperationException("Task checkpoint work cannot join its encompassing automatic parent.");
    }

    private void AcceptTaskAutomaticCheckpoint(LocalTaskUnfinishedOwnerCapture owner,
        TaskUnfinishedWorkPayload payload, TaskAutomaticCheckpointParent? originalDecisionProjection = null)
    {
        if (taskAutomaticCheckpointInputClosed ||
            taskUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service) return;
        if (taskAutomaticCheckpoints is null && !payload.Editor.WasOpen &&
            payload.PriorSaveAttempt is null) return;
        if (taskAutomaticAcceptedOffer is { MemoryResolved: true } &&
            IsExactTaskInputKept(owner)) return;
        try
        {
            if (taskAutomaticCheckpoints is null)
            {
                // Fixed source roster only, not physical funding or elapsed-time
                // bounds. The explicit body budget is enforced by the same shared
                // drain before another retained attempt is selected.
                var plan = new OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                    IObservedDocumentState<TaskUnfinishedWorkPayload>,
                    DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalCohortPlan(
                        2, 32, 16, 16, 343, 2087, 2, 32);
                taskAutomaticCheckpoints = new(this, this, this,
                    EnterTaskAutomaticCheckpoint, OwnsTaskAutomaticCheckpointContext,
                    PrepareTaskAutomaticCheckpointAsync, PublishTaskAutomaticCheckpointAsync,
                    ObserveTaskAutomaticCheckpoint, NotifyTaskAutomaticCheckpointDrain,
                    RequireIndependentTaskAutomaticCheckpointJoin,
                    2, 32, 16, long.MaxValue, plan);
            }
            var detached = TaskUnfinishedWorkContract.Capture(payload);
            var offer = new TaskAutomaticCheckpointCapture(owner, detached, service,
                owner.SaveAdmission, localTaskUnfinishedSaveFacts,
                localTaskUnfinishedSaveFacts?.Attempt, taskRecoveredSaveAttempt);
            taskAutomaticAcceptedOffer = offer; // Exact holder BEFORE Accept's fallible return.
            if (taskAutomaticCheckpointParent is { FullAwaitReturned: false } active)
                offer.Original.Parent = active;
            var returnedVersion = taskAutomaticCheckpoints.Accept(offer);
            offer.OfferVersion = returnedVersion; offer.AcceptReturned = true;
            var manual = originalDecisionProjection;
            if (manual is { Automatic: false } &&
                manual.Invocation is { IsActive: true } && manual.FullTask is not null &&
                manual.ActualAdmission == owner.SaveAdmission &&
                owner.ProjectionOwner != 0 && owner.ProjectionOwner == owner.EditorIntent &&
                ReferenceEquals(owner.Actor, manual.Intake.Actor) &&
                ReferenceEquals(owner.Store, manual.Intake.Store) &&
                ReferenceEquals(owner.Profile, manual.Intake.Profile))
                manual.OwnedProjectionOffer = offer; // Explicit original decision projection, before its callbacks.
        }
        catch (Exception failure)
        {
            taskAutomaticCheckpointEntryFailure ??= failure;
            taskRecoveryCloseProofInvalidated = true;
        }
    }

    private void StartPendingTaskAutomaticCheckpoint()
    {
        if (taskAutomaticCheckpointInputClosed || taskAutomaticCheckpointEntryFailure is not null ||
            taskAutomaticCheckpoints is not { } scheduler || scheduler.Held ||
            taskAutomaticCheckpointStarter is { FullAwaitReturned: false } ||
            taskAutomaticCohortRenewal?.FullTask is { IsCompleted: false } ||
            taskAutomaticCheckpointParent is { FullAwaitReturned: false } ||
            taskAutomaticAcceptedOffer is not { AcceptReturned: true, OfferVersion: not null,
                MemoryResolved: false, KnownPreBodyRefusal: false } ||
            localTaskSaveInFlight || localTaskMutationInFlight ||
            Volatile.Read(ref localTaskEditorProjectionOwner) != 0 ||
            !CanAdmitTaskSourceCaptureActor || localTaskSourceCaptureClosed) return;
        var original = new TaskAutomaticCheckpointReader();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        original.FullTask = actual; taskAutomaticCheckpointStarter = original;
        localTaskEditorOperationJoin = Task.WhenAll(localTaskEditorOperationJoin, actual);
        RetainTaskAutomaticCheckpointStarterTail(original);
        start.TrySetResult();
        async Task RunAsync()
        {
            await start.Task;
            try
            {
                // Proactive same-owner retirement precedes this fresh reader,
                // even at zero/one Run. Returned uses are never reused. The
                // factory can use three roles for each of the two fixed Runs;
                // the starter is the seventh use, within the declared 16.
                original.Renewal = BeginTaskAutomaticCleanCohortRenewal(original);
                if (original.Renewal?.FullTask is { } renewal) await renewal;
                original.OriginalReaderAcquisitionEntered = true;
                var use = scheduler.AcquireOriginalCohortReader(original);
                original.Use = use;
                try
                {
                    var parent = scheduler.StartPending(use);
                    original.ActualParent = parent; // Real nullable returned parent.
                    if (parent is not null)
                    {
                        use.ReceiveOriginalTask(parent);
                        await parent;
                        var join = scheduler.JoinPendingAsync(use);
                        original.ActualJoin = join;
                        await join; // Same original parent-observer/body graph.
                    }
                    else original.NoRunObserved = use.CurrentRun is null;
                    // Read only through this same still-active original reader.
                    // A descriptive cut is not parent/borrower retirement credit.
                    original.RenewalNeededObserved = use.RenewalNeeded;
                    use.ReturnSourceUseOnce();
                }
                catch (Exception failure)
                {
                    original.FirstFailure ??= failure;
                    use.RetainOriginalFailure(failure, null);
                    throw;
                }
                original.FullAwaitReturned = true;
            }
            catch (Exception failure)
            {
                original.FirstFailure ??= failure;
                taskAutomaticCheckpointEntryFailure ??= failure;
                taskRecoveryCloseProofInvalidated = true;
                throw;
            }
        }
    }

    private void RetainTaskAutomaticCheckpointStarterTail(TaskAutomaticCheckpointReader original)
    {
        // The original starter is stopped on its own unreleased signal. This
        // distinct tail receives its full Task before that signal can run any
        // product callback; it never claims return from a flag or method tail.
        var tail = new TaskAutomaticCheckpointStarterTail(original);
        original.Tail = tail;
        var actual = RunAsync(); tail.FullTask = actual;
        localTaskEditorOperationJoin = Task.WhenAll(localTaskEditorOperationJoin, actual);
        async Task RunAsync()
        {
            try
            {
                var starter = tail.OriginalStarter.FullTask ??
                    throw new InvalidOperationException("The original Task checkpoint starter was not received.");
                await starter;
                if (tail.OriginalStarter.RenewalNeededObserved &&
                    ReferenceEquals(taskAutomaticCheckpointStarter, tail.OriginalStarter) &&
                    !taskAutomaticCheckpointInputClosed)
                {
                    // A body yield preserves the pending input. This is only a
                    // new product request, not another drain or a self-join.
                    // The new starter independently observes the returned prior
                    // starter and cached retirement, then prepares once before
                    // acquiring a fresh real reader and deliberately starting.
                    StartPendingTaskAutomaticCheckpoint();
                }
            }
            catch (Exception failure)
            {
                tail.FirstFailure ??= failure;
                taskAutomaticCheckpointEntryFailure ??= failure;
                taskRecoveryCloseProofInvalidated = true;
                throw;
            }
        }
    }

    private void FinishTaskAutomaticAcceptedInputTail(TaskAutomaticCheckpointCapture? originalProjection = null)
    {
        if (!CanAdmitTaskSourceCaptureActor || Volatile.Read(ref localTaskEditorProjectionOwner) != 0) return;
        var accepted = Volatile.Read(ref localTaskUnfinishedRawCapture);
        if (accepted is null || accepted.EditorIntent != localTaskEditorIntentRevision ||
            accepted.EditorEpoch != localTaskEditorEpoch ||
            !ReferenceEquals(accepted.Actor, statusPresentationActor) ||
            !ReferenceEquals(accepted.Store, localTaskStore) ||
            !ReferenceEquals(accepted.Profile, localStore)) return;
        // Preserve only that exact successful projection's own offer. Equal,
        // ABA or newer callback input changes the pointer/intent and instead
        // takes its own ordinary capture; it cannot borrow this receipt.
        if (originalProjection is null ||
            !ReferenceEquals(originalProjection, taskAutomaticAcceptedOffer) ||
            originalProjection.Owner.EditorIntent != accepted.EditorIntent ||
            originalProjection.Owner.EditorEpoch != accepted.EditorEpoch)
            RetainLocalTaskUnfinishedRawCapture();
        StartPendingTaskAutomaticCheckpoint();
    }

    private TaskAutomaticCheckpointCohortRenewal? BeginTaskAutomaticCleanCohortRenewal(
        TaskAutomaticCheckpointReader? originalStarter = null)
    {
        RequireIndependentTaskAutomaticCheckpointParent();
        if (taskAutomaticCheckpoints is not { } scheduler || scheduler.Held ||
            taskAutomaticCheckpointEntryFailure is not null) return null;
        if (taskAutomaticCohortRenewal is { FullTask: { IsCompleted: false } } existing)
            return existing; // SAME actual transition; no concurrent second preparation.
        var receipt = new TaskAutomaticCheckpointCohortRenewal();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync(); receipt.FullTask = actual;
        taskAutomaticCohortRenewal = receipt;
        localTaskEditorOperationJoin = Task.WhenAll(localTaskEditorOperationJoin, actual);
        start.TrySetResult();
        return receipt;
        async Task RunAsync()
        {
            await start.Task;
            try
            {
                // A queued prefix has not borrowed the old cohort. It may
                // await this exact renewal to enter the next cohort; joining
                // it here would create R -> S -> R. A different starter that
                // already crossed its original reader-acquisition boundary
                // used the old cohort and no longer requests renewal. Retain
                // and await that actual encompassing borrower before the cut.
                if (taskAutomaticCheckpointStarter is
                    { OriginalReaderAcquisitionEntered: true } starter &&
                    !ReferenceEquals(starter, originalStarter) && starter.FullTask is { } prior)
                {
                    receipt.OriginalOldCohortBorrower = starter;
                    receipt.OriginalStarterTask = prior;
                    await prior;
                }
                // This boundary is not cleanup credit. Shared retirement
                // still checks every real parent/observer/body Task, returned
                // use and original error/cleanup fact before once preparation.
                receipt.CutEntered = true;
                scheduler.CloseCurrentCohortInput(); receipt.CutReturned = true;
                receipt.RetirementRequested = true;
                var retirement = scheduler.RetireCurrentCohortAsync();
                receipt.RetirementTask = taskAutomaticCohortRetirement = retirement;
                await retirement; receipt.RetirementAwaitReturned = true;
                receipt.PreparationEntered = true;
                scheduler.PrepareNextCohortOnce(); receipt.PreparationReturned = true;
            }
            catch (Exception failure)
            {
                receipt.FirstFailure = failure;
                taskAutomaticCheckpointEntryFailure ??= failure;
                taskRecoveryCloseProofInvalidated = true;
                throw; // Actual old/new graph and returned/faulted Task stay retained.
            }
        }
    }

    private Task<OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
        IObservedDocumentState<TaskUnfinishedWorkPayload>,
        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>
        EnterTaskAutomaticCheckpoint(
            OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                IObservedDocumentState<TaskUnfinishedWorkPayload>,
                DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run,
            Func<Task> originalBody)
    {
        var parent = new TaskAutomaticCheckpointParent(null, automatic: true) { Run = run };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync();
        parent.FullTask = actual; taskAutomaticCheckpointParent = parent;
        localTaskEditorOperationJoin = Task.WhenAll(localTaskEditorOperationJoin, actual);
        start.TrySetResult();
        return actual; // SAME typed full parent received before delayed body entry.
        async Task<OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome> RunAsync()
        {
            await start.Task;
            var scheduler = taskAutomaticCheckpoints ?? throw new InvalidOperationException("Task checkpoint owner missing.");
            var prior = currentTaskAutomaticCheckpointParent.Value;
            parent.Invocation = new(parent); parent.ParentInvocation = prior;
            currentTaskAutomaticCheckpointParent.Value = parent.Invocation;
            try
            {
                // Genuine prefunded reader before all Run reference views,
                // including an internally entered successor factory.
                parent.ReaderUse = scheduler.AcquireOriginalCohortReader(parent);
                var initial = run.InitialCapture ?? throw new InvalidOperationException("Task checkpoint input missing.");
                parent.InitialCapture = initial; parent.ReceivedIntake = initial.Owner;
                initial.Original.Parent = parent;
                parent.CleanupUse = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                        IObservedDocumentState<TaskUnfinishedWorkPayload>,
                        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalCohortUseKind.Cleanup);
                parent.PresentationUse = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                        IObservedDocumentState<TaskUnfinishedWorkPayload>,
                        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalCohortUseKind.Presentation);
                try
                {
                    var core = StartLocalTaskEditorOperation(admission =>
                    {
                        parent.ActualAdmission = admission; parent.Entered = true;
                        parent.BodyRequestAttempted = true;
                        return originalBody();
                    }, recoveryOnly: true,
                        recoveryAdmission: () => OwnsTaskAutomaticPreAdmission(initial),
                        originalAutomaticParent: parent);
                    parent.CoreTask = core;
                }
                catch (Exception failure) { parent.EntryFailure = failure; throw; }
                await JoinTaskAutomaticOriginalParentAsync(parent);
                // Report/return source roles in actual ambient LIFO order.
                // Never report this very FullTask from its own tail.
                parent.PresentationUse.ReceiveOriginalTask(parent.Completion?.Runner ?? parent.CoreTask);
                parent.PresentationUse.ReceiveOriginalResult(parent.Completion?.Outcome);
                parent.PresentationUse.ReturnSourceUseOnce();
                parent.CleanupUse.ReceiveOriginalTask(parent.CoreTask);
                parent.CleanupUse.ReceiveOriginalResult(parent.InitialCapture.Original.PublishOutcome);
                parent.CleanupUse.ReturnSourceUseOnce();
                parent.ReaderUse.ReceiveOriginalTask(parent.CoreTask);
                parent.ReaderUse.ReturnSourceUseOnce();
                var disposition = parent.Entered
                    ? OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                        IObservedDocumentState<TaskUnfinishedWorkPayload>,
                        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted
                    : parent.KnownPreBodyRefusal && !parent.BodyRequestAttempted && parent.Completion is null
                    ? OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                        IObservedDocumentState<TaskUnfinishedWorkPayload>,
                        DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.RefusedBeforeCheckpointBody
                    : throw new InvalidOperationException("The original Task parent did not establish a complete body or known pre-body refusal.");
                if (!parent.Entered) initial.KnownPreBodyRefusal = true;
                var returned = new OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
                    IObservedDocumentState<TaskUnfinishedWorkPayload>,
                    DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome(this, disposition, parent);
                parent.TypedOutcome = returned; parent.FullAwaitReturned = true;
                return returned;
            }
            catch (Exception failure)
            {
                parent.SourceUseFailure ??= failure;
                // Failed/unknown uses remain retained; no fabricated normal return.
                throw;
            }
            finally
            {
                parent.Invocation?.End();
                currentTaskAutomaticCheckpointParent.Value = prior;
            }
        }
    }

    private bool OwnsTaskAutomaticPreAdmission(TaskAutomaticCheckpointCapture capture) =>
        OwnsLocalTaskUnfinishedOwner(capture.Owner) &&
        ReferenceEquals(capture.Service, taskUnfinishedWorkService) &&
        capture.Service.IsConfiguredForCurrentProfile && !HasUnsettledTaskRecovery;

    private async Task JoinTaskAutomaticOriginalParentAsync(TaskAutomaticCheckpointParent parent)
    {
        Exception? first = parent.EntryFailure;
        try
        {
            var core = parent.CoreTask ?? throw new InvalidOperationException("The original Task core Task was not returned.");
            await core; parent.CoreAwaitReturned = true;
        }
        catch (Exception failure) { parent.CoreFailure = first = failure; }
        if (parent.Completion?.Runner is { } completion)
            try { await completion; parent.CompletionAwaitReturned = true; }
            catch (Exception failure)
            {
                parent.CompletionFailure = failure;
                first = first is null ? failure : ReferenceEquals(first, failure)
                    ? first : new AggregateException(first, failure);
            }
        if (parent.Entered)
        {
            var c = parent.Completion;
            parent.CompletionPublicationAccepted = parent.CompletionAwaitReturned &&
                c is { OriginalSettlementFailure: null, PublicationFailure: null,
                    ClosedBeforePublication: false, OwnerChanged: false, NotificationReturned: true,
                    Outcome: StatusActorTurnOutcome.Completed } &&
                c.Admission is { Admission: StatusActorAdmission.Accepted, Receipt: not null };
            parent.FinalPublicationDebt ??= parent.EntryNotificationFailure ??
                parent.CorePublicationCallbackFailure ?? parent.CorePublicationFailure ??
                c?.OriginalSettlementFailure ?? c?.PublicationFailure;
            if (parent.FinalPublicationDebt is null &&
                (!parent.CorePublicationEntered || !parent.CorePublicationReturned ||
                 !parent.CorePublicationResult || !parent.CorePublicationActionEntered ||
                 !parent.CorePublicationActionReturned || !parent.CompletionPublicationAccepted))
                parent.FinalPublicationDebt = new InvalidOperationException(
                    "The Task checkpoint publication was refused or did not return; its actual CAS remains retained.");
            first ??= parent.FinalPublicationDebt;
        }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    private void NotifyTaskAutomaticCheckpointDrain(
        OriginalCheckpointCoalescer<TaskAutomaticCheckpointCapture,
            IObservedDocumentState<TaskUnfinishedWorkPayload>,
            DocumentChangeOutcome<TaskUnfinishedWorkPayload>>.Run run)
    {
        if (run.LastOutcomeCapture is not { } capture || !OwnsTaskAutomaticCheckpointContext(capture)) return;
        NotifyTaskRecoveryAvailability(() => OwnsTaskAutomaticCheckpointContext(capture));
    }

    private async Task JoinTaskAutomaticCheckpointForIndependentActionAsync()
    {
        RequireIndependentTaskAutomaticCheckpointParent(); // Before source-use enrollment.
        if (taskAutomaticCheckpoints is not { } scheduler) return;
        var receiver = new TaskAutomaticCheckpointReader();
        receiver.Renewal = BeginTaskAutomaticCleanCohortRenewal();
        if (receiver.Renewal?.FullTask is { } renewal) await renewal;
        var use = scheduler.AcquireOriginalCohortReader(receiver);
        receiver.Use = use;
        try
        {
            // A genuine no-Run observation is not a fabricated empty Join Task.
            var run = use.CurrentRun;
            if (run is null) receiver.NoRunObserved = true;
            else
            {
                var actual = scheduler.JoinPendingAsync(use);
                receiver.ActualJoin = actual; use.ReceiveOriginalTask(actual);
                await actual;
            }
            use.ReturnSourceUseOnce(); receiver.FullAwaitReturned = true;
        }
        catch (Exception failure)
        {
            receiver.FirstFailure = failure; use.RetainOriginalFailure(failure, null);
            throw;
        }
    }

    private Task StartTaskActionAfterAutomaticCheckpointAsync(
        Func<long, Task> operation, bool recoveryOnly, Func<bool>? recoveryAdmission)
    {
        var original = CaptureLocalTaskUnfinishedOwner();
        var capturedOffer = taskAutomaticAcceptedOffer;
        var capturedVersion = capturedOffer?.OfferVersion;
        var parent = new TaskAutomaticCheckpointParent(original, automatic: false)
            { ManualOffer = capturedOffer, ManualOfferVersion = capturedVersion };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = currentTaskAutomaticCheckpointParent.Value;
        parent.Invocation = new(parent); parent.ParentInvocation = prior;
        currentTaskAutomaticCheckpointParent.Value = parent.Invocation;
        Task actual;
        try { actual = RunAsync(); }
        finally { currentTaskAutomaticCheckpointParent.Value = prior; }
        parent.FullTask = actual;
        localTaskEditorOperationJoin = Task.WhenAll(localTaskEditorOperationJoin, actual);
        start.TrySetResult();
        return actual;
        async Task RunAsync()
        {
            await start.Task;
            try
            {
                try
                {
                    parent.IndependentJoin = JoinTaskAutomaticCheckpointForIndependentActionAsync();
                    await parent.IndependentJoin;
                }
                catch (Exception failure)
                {
                    parent.JoinFailure = failure;
                    for (var own = currentTaskAutomaticCheckpointParent.Value; own is not null;
                        own = own.Owner.ParentInvocation)
                        if (own.IsActive && own.Owner.Automatic) throw;
                    // Original ordinary action may continue independently while
                    // automatic source debt remains a separate close/update hold.
                }
                if (!OwnsLocalTaskUnfinishedOwner(original)) return;
                var core = StartLocalTaskEditorOperation(operation, recoveryOnly,
                    recoveryAdmission, originalAutomaticParent: parent, afterAutomaticJoin: true);
                parent.CoreTask = core;
                try { await core; parent.CoreAwaitReturned = true; }
                catch (Exception failure) { parent.CoreFailure = failure; }
                if (parent.Completion?.Runner is { } completion)
                    try { await completion; parent.CompletionAwaitReturned = true; }
                    catch (Exception failure) { parent.CompletionFailure = failure; }
                if (parent.CoreFailure is { } first)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                        parent.CompletionFailure is { } later && !ReferenceEquals(first, later)
                            ? new AggregateException(first, later) : first).Throw();
                if (parent.CompletionFailure is { } completionFailure)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(completionFailure).Throw();
                var resolution = ResolveTaskAutomaticOfferAfterOriginalDecisionAsync(parent);
                parent.ResolutionTask = resolution;
                await resolution;
                parent.FullAwaitReturned = true;
            }
            finally
            {
                parent.Invocation?.End();
                // Genuine raw/projection tails already retained their offers.
                // Do not offer the resolved same input again merely because
                // this distinct original manual action finished.
                StartPendingTaskAutomaticCheckpoint();
            }
        }
    }

    private void RetainTaskAutomaticOriginalKeep(LocalTaskUnfinishedOwnerCapture owner)
    {
        var parent = currentTaskAutomaticCheckpointParent.Value?.Owner;
        if (parent is null || parent.Automatic || parent.ActualAdmission != owner.SaveAdmission ||
            !OwnsLocalTaskUnfinishedOwner(owner) || !IsExactTaskInputKept(owner)) return;
        parent.KeepDecisionOwner = owner; parent.KeepDecisionVerified = true;
    }

    private void RetainTaskAutomaticOriginalDiscard(LocalTaskUnfinishedOwnerCapture owner, bool retired)
    {
        var parent = currentTaskAutomaticCheckpointParent.Value?.Owner;
        if (parent is null || parent.Automatic || parent.ActualAdmission != owner.SaveAdmission) return;
        parent.ExplicitDiscardOwner = owner;
        parent.ExplicitLiveDiscardReturned = true;
        parent.ExplicitDiscardRetirementReturned = retired;
    }

    private async Task ResolveTaskAutomaticOfferAfterOriginalDecisionAsync(TaskAutomaticCheckpointParent parent)
    {
        if (taskAutomaticCheckpoints is not { } scheduler || parent.Automatic ||
            parent.ManualOffer is not { } before || parent.ManualOfferVersion is not { } beforeVersion ||
            parent.ActualAdmission is not { } admitted || !parent.CoreAwaitReturned ||
            parent.CoreFailure is not null || parent.CompletionFailure is not null) return;
        // Bound BEFORE callbacks/action. Do not read a newer latest tuple here.
        if (before.OfferVersion != beforeVersion ||
            before.Owner.EditorIntent != parent.Intake.EditorIntent ||
            before.Owner.EditorEpoch != parent.Intake.EditorEpoch ||
            !ReferenceEquals(before.Owner.Actor, parent.Intake.Actor) ||
            !ReferenceEquals(before.Owner.Store, parent.Intake.Store) ||
            !ReferenceEquals(before.Owner.Profile, parent.Intake.Profile)) return;
        var acknowledged = localTaskUnfinishedSaveFacts is { } facts &&
            facts.Admission == admitted && facts.Attempt.Phase == TaskUnfinishedSavePhase.Acknowledged &&
            facts.Attempt.Acknowledgement?.Kind == TaskUnfinishedAcknowledgementKind.OriginalStoreReturnedTask &&
            facts.AcknowledgedRetirementOwner is { } ack && OwnsLocalTaskUnfinishedOwner(ack) &&
            facts.OriginalOperation is { IsCompletedSuccessfully: true } &&
            facts.OriginalSettlement is { IsCompletedSuccessfully: true };
        var kept = parent.KeepDecisionVerified && parent.KeepDecisionOwner is { } keptOwner &&
            OwnsLocalTaskUnfinishedOwner(keptOwner) && IsExactTaskInputKept(keptOwner);
        var discarded = parent.ExplicitLiveDiscardReturned;
        if (!acknowledged && !kept && !discarded) return;
        var target = (acknowledged || discarded) && parent.OwnedProjectionOffer is { } projected
            ? projected : before;
        if (target.MemoryResolved || target.OfferVersion is not { } version) return;
        bool OwnsDecision() => ReferenceEquals(target, taskAutomaticAcceptedOffer) &&
            CanAdmitTaskSourceCaptureActor && !localTaskSourceCaptureClosed &&
            admitted == Volatile.Read(ref localTaskSaveAdmissionRevision) &&
            OwnsLocalTaskUnfinishedOwner(target.Owner with
                { SaveAdmission = admitted, ProjectionOwner = 0 }) &&
            target.Owner.EditorIntent == localTaskEditorIntentRevision &&
            target.Owner.EditorEpoch == localTaskEditorEpoch &&
            ReferenceEquals(parent.Intake.Actor, statusPresentationActor) &&
            ReferenceEquals(parent.Intake.Store, localTaskStore) &&
            ReferenceEquals(parent.Intake.Profile, localStore) &&
            parent.Intake.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            parent.Intake.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        if (!OwnsDecision()) return;
        parent.ResolutionCapture = target; parent.ResolutionVersion = version;
        try
        {
            // Exact tuple is retained above, before this actual await. Held
            // graphs cannot renew: memory-only resolution leaves their debt.
            parent.ResolutionRenewal = BeginTaskAutomaticCleanCohortRenewal();
            if (parent.ResolutionRenewal?.FullTask is { } renewal) await renewal;
            if (!OwnsDecision()) return;
            var use = scheduler.AcquireOriginalPendingResolutionUse(parent);
            parent.ResolutionUse = use; parent.ResolutionEntered = true;
            var actual = use.ResolvePendingExact(target, version);
            parent.ResolutionMatched = actual; parent.ResolutionReturned = true;
            use.ReceiveOriginalResult(actual);
            if (actual) target.MemoryResolved = true;
            use.ReturnSourceUseOnce();
            // Only the exact memory pointer was resolved. No held graph,
            // failed stored retirement or original domain history is cleared.
        }
        catch (Exception failure)
        {
            parent.ResolutionFailure = failure;
            taskAutomaticCheckpointEntryFailure ??= failure;
            // Original domain/Keep/Discard result remains its original result;
            // this memory bookkeeping fault stays a separate close/update hold.
        }
    }

    private Task CloseTaskAutomaticCheckpointInputAsync()
    {
        if (taskAutomaticCheckpointCloseJoin is not null) return taskAutomaticCheckpointCloseJoin;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync(); taskAutomaticCheckpointCloseJoin = actual;
        start.TrySetResult(); return actual;
        async Task RunAsync()
        {
            await start.Task;
            RetainLocalTaskUnfinishedRawCapture(); // Final real typed offer before any cut.
            StartPendingTaskAutomaticCheckpoint();
            taskAutomaticCheckpointInputClosed = true;
            if (taskAutomaticCheckpointStarter is { } finalStarter)
            {
                if (finalStarter.FullTask is { } pendingStart) await pendingStart;
                if (finalStarter.Tail?.FullTask is { } pendingTail) await pendingTail;
            }
            if (taskAutomaticCheckpoints is not { } scheduler) return;
            await JoinTaskAutomaticCheckpointForIndependentActionAsync();
            scheduler.CloseCurrentCohortInput();
            var retirement = scheduler.RetireCurrentCohortAsync();
            taskAutomaticCohortRetirement = retirement;
            await retirement;
            if (HasTaskAutomaticCheckpointCloseDebt)
                throw new InvalidOperationException("The final Task checkpoint input or original work remains unresolved.");
        }
    }

    private Task CloseTaskSourceCaptureAfterAutomaticCheckpoint()
    {
        for (var own = currentTaskAutomaticCheckpointParent.Value; own is not null;
            own = own.Owner.ParentInvocation)
            if (own.IsActive)
                throw new InvalidOperationException("An original Task action cannot close the source join that includes itself.");
        if (taskSourceCaptureIncludingAutomaticClose is { } existing) return existing;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = RunAsync(); taskSourceCaptureIncludingAutomaticClose = actual;
        start.TrySetResult(); return actual;
        async Task RunAsync()
        {
            await start.Task;
            Exception? first = null;
            try { await CloseTaskAutomaticCheckpointInputAsync(); }
            catch (Exception failure) { first = failure; }
            try { await CloseTaskSourceCaptureOwnershipCore(); }
            catch (Exception failure)
            {
                first = first is null ? failure : ReferenceEquals(first, failure)
                    ? first : new AggregateException(first, failure);
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
