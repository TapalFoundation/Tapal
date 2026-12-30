// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Runtime.ExceptionServices;
using Avalonia.Threading;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;
using Tapal.Core.Contracts;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Product DATA and original caller/task bindings only. The shared coalescer
    // is the sole checkpoint scheduler; the existing encrypted adapter and
    // profile participant remain the sole document producer/retirement owners.
    private sealed record CalendarAutomaticCheckpointCapture(CalendarRawReceivedFrame Received,
        CalendarUnfinishedOwnerCapture Owner, CalendarUnfinishedWorkPayload Payload,
        CalendarUnfinishedWorkService Service, CalendarUnfinishedMutationAssociation? Mutation,
        CalendarAutomaticObservation Observation, CalendarAcknowledgedResultReport? ResultReport, MainWindowViewModel OriginalForm, CalendarEditorViewModel OriginalEditor, object OriginalProfile)
    {
        internal readonly CalendarAutomaticCheckpointOperations Original = new();
        internal long? OfferVersion;
        internal bool AcceptReturned, MemoryResolved, KnownPreBodyRefusal;
        internal CalendarAutomaticManualCompletion? DeferredByManual;
    }
    private sealed record CalendarAutomaticObservation(CalendarRawReceivedFrame Input,
        CalendarEditSession? Session, CalendarEditSession? Review, CalendarUnfinishedMutationAssociation? Mutation,
        CalendarUnfinishedMutationFacts? MutationFacts, CalendarUnfinishedMutationAttempt? RecoveredFacts,
        bool Coherent, bool Loading, bool Busy, bool Held, string Status)
    {
        internal bool Same(CalendarAutomaticObservation other) => ReferenceEquals(Input, other.Input) &&
            ReferenceEquals(Session, other.Session) && ReferenceEquals(Review, other.Review) &&
            ReferenceEquals(Mutation, other.Mutation) && ReferenceEquals(MutationFacts, other.MutationFacts) &&
            ReferenceEquals(RecoveredFacts, other.RecoveredFacts) && Coherent == other.Coherent && Loading == other.Loading &&
            Busy == other.Busy && Held == other.Held && string.Equals(Status, other.Status, StringComparison.Ordinal);
    }
    private enum CalendarLocalResolutionKind { AcknowledgedMutation, ExplicitLiveDiscard, ExplicitResultReportDismissal }
    private sealed record CalendarAutomaticLocalResolution(CalendarLocalResolutionKind Kind,
        CalendarRawReceivedFrame Input, CalendarUnfinishedMutationAssociation? Mutation,
        CalendarUnfinishedMutationFacts? MutationFacts, object ActualAction, object ActualResult,
        MainWindowViewModel Form, CalendarEditorViewModel Editor, object Profile,
        CalendarUnfinishedWorkService? Service, StatusPresentationActorBinding? Actor,
        IPersonalInformationService Source);
    private CalendarAutomaticLocalResolution? calendarAutomaticLocalResolution;

    // The verified ACK already disposed its editable input. This is a separate
    // inert report of the SAME original completed result, never a live edit,
    // replay permission or physical retirement receipt.
    private sealed class CalendarAcknowledgedResultReport(CalendarRawReceivedFrame input,
        CalendarAutomaticLocalResolution? originalInputDisposition,
        CalendarUnfinishedMutationAssociation? mutation, CalendarUnfinishedMutationAttempt? historical,
        MainWindowViewModel form, CalendarEditorViewModel editor, object profile,
        CalendarUnfinishedWorkService? service, StatusPresentationActorBinding? actor,
        IPersonalInformationService source, IObservedDocumentState<CalendarUnfinishedWorkPayload>? originalCheckpoint = null)
    {
        internal readonly IObservedDocumentState<CalendarUnfinishedWorkPayload>? OriginalCheckpoint = originalCheckpoint;
        internal readonly CalendarRawReceivedFrame Input = input;
        internal readonly CalendarAutomaticLocalResolution? OriginalInputDisposition = originalInputDisposition;
        internal readonly CalendarUnfinishedMutationAssociation? Mutation = mutation;
        internal readonly CalendarUnfinishedMutationAttempt? Historical = historical;
        internal readonly MainWindowViewModel Form = form;
        internal readonly CalendarEditorViewModel Editor = editor;
        internal readonly object Profile = profile;
        internal readonly CalendarUnfinishedWorkService? Service = service;
        internal readonly StatusPresentationActorBinding? Actor = actor;
        internal readonly IPersonalInformationService Source = source;
        internal CalendarUnfinishedMutationFacts? Facts;
        internal Exception? AvailabilityFailure;
        // Receipt of this managed availability attempt and immutable facts only:
        // neither success of every subscriber nor original full-Task/physical close.
        internal bool PublicationReturned;
    }
    private sealed record CalendarAcknowledgedResultDismissal(CalendarAcknowledgedResultReport Report,
        CalendarUnfinishedOwnerCapture Input);
    private CalendarAcknowledgedResultReport? calendarAcknowledgedResultReport;
    private CalendarAcknowledgedResultDismissal? calendarAcknowledgedResultDismissal;
    private sealed record CalendarAcknowledgedResultProtection(CalendarAcknowledgedResultReport Report,
        IObservedDocumentState<CalendarUnfinishedWorkPayload> ActualPublished);
    private CalendarAcknowledgedResultProtection? calendarAcknowledgedResultProtection;
    private void BindCalendarAcknowledgedResultProtection(CalendarAcknowledgedResultReport? originalReport,
        IObservedDocumentState<CalendarUnfinishedWorkPayload> actualPublished)
    {
        if (originalReport is not null && IsCurrentCalendarAcknowledgedResultReport(originalReport) &&
            !IsCalendarAcknowledgedResultReportDismissed(originalReport))
            calendarAcknowledgedResultProtection = new(originalReport, actualPublished);
    }
    private bool IsExactCalendarAcknowledgedResultCheckpoint(CalendarAcknowledgedResultReport report,
        IObservedDocumentState<CalendarUnfinishedWorkPayload> expected) =>
        ReferenceEquals(report.OriginalCheckpoint, expected) ||
        calendarAcknowledgedResultProtection is { } protection && ReferenceEquals(protection.Report, report) &&
        ReferenceEquals(protection.ActualPublished, expected);

    private bool OwnsCalendarAcknowledgedResultReport(CalendarAcknowledgedResultReport report) =>
        ReferenceEquals(report, calendarAcknowledgedResultReport) && ReferenceEquals(report.Form, this) &&
        ReferenceEquals(report.Editor, CalendarEditor) && ReferenceEquals(report.Profile, localStore) &&
        ReferenceEquals(report.Service, calendarUnfinishedWorkService) && ReferenceEquals(report.Actor, statusPresentationActor) &&
        ReferenceEquals(report.Source, personalInformationService) && ReferenceEquals(report.Input, CalendarEditor.UnfinishedRawReceived) &&
        calendarEditSession is null && calendarSeriesDeleteReview is null &&
        (report.Mutation is { AcknowledgementVerified: true, Completed: true } mutation &&
            ReferenceEquals(mutation, calendarUnfinishedMutation) &&
            ReferenceEquals(report.OriginalInputDisposition, calendarAutomaticLocalResolution) && HasExactCalendarLocalResolution(report.Input) ||
         report.Mutation is null && report.Historical is { AcknowledgementVerified: true, LocalApplyFinallyReached: true } &&
            ReferenceEquals(report.Historical, calendarRecoveredMutationFacts) && calendarUnfinishedMutation is null);
    private bool IsCurrentCalendarAcknowledgedResultReport(CalendarAcknowledgedResultReport report) =>
        report.PublicationReturned && OwnsCalendarAcknowledgedResultReport(report) &&
        (report.Mutation is null || ReferenceEquals(report.Facts, report.Mutation.AutomaticRecoveryObservation));
    private bool IsCalendarAcknowledgedResultReportDismissed(CalendarAcknowledgedResultReport report) =>
        IsCurrentCalendarAcknowledgedResultReport(report) &&
        calendarAcknowledgedResultDismissal is { } actual && ReferenceEquals(actual.Report, report);
    private bool HasPendingCalendarAcknowledgedResultReport => calendarAcknowledgedResultReport is { } report &&
        OwnsCalendarAcknowledgedResultReport(report) && !ReferenceEquals(calendarAcknowledgedResultDismissal?.Report, report);
    private bool HasLiveCalendarAcknowledgedCleanupDebt =>
        calendarUnfinishedMutation is { AcknowledgementVerified: true, AcknowledgedCleanupException: not null };
    private bool HasExactCalendarDismissedAcknowledgedResult(CalendarRawReceivedFrame input) =>
        calendarAcknowledgedResultReport is { } report && ReferenceEquals(report.Input, input) &&
        IsCalendarAcknowledgedResultReportDismissed(report) && !HasLiveCalendarAcknowledgedCleanupDebt;
    public bool HasCalendarAcknowledgedResultReport => HasPendingCalendarAcknowledgedResultReport;
    public bool CanDismissCalendarAcknowledgedResultReport => IsCalendarRecoveryActor && IsCalendarWorkspaceVisible &&
        !calendarOrdinaryClosePreparing && !calendarRecoveryBusy && !calendarMutationBusy && !calendarEditLoading &&
        !CalendarInputHasCaptureDebt && calendarAcknowledgedResultReport is { } report &&
        OwnsCalendarAcknowledgedResultReport(report) && !ReferenceEquals(calendarAcknowledgedResultDismissal?.Report, report);
    public string CalendarKeepActionLabel => CalendarRecoveryText(
        HasPendingCalendarAcknowledgedResultReport ? "keep-result-report" : "keep");

    private Exception? NotifyCalendarAcknowledgedResultAvailability(CalendarAcknowledgedResultReport report)
    {
        // Fixed product bindings only. One earlier property callback failure
        // cannot hide every later independent report/command availability notice.
        Exception? first = null;
        foreach (var property in new[] { nameof(HasCalendarAcknowledgedResultReport),
            nameof(CanDismissCalendarAcknowledgedResultReport), nameof(CalendarKeepActionLabel), nameof(CanKeepCalendar),
            nameof(CanStartCalendarEdit), nameof(CanResumeKeptCalendar), nameof(CanDiscardCalendarEdit) })
        {
            if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
            try { OnPropertyChanged(property); } catch (Exception error) { first ??= error; }
        }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { KeepCalendarCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { DismissCalendarAcknowledgedResultReportCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { NewCalendarEventCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { NewCalendarWorkspaceEventCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { DiscardCalendarEditCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { EditSelectedCalendarEventCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { EditSelectedCalendarSeriesCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { ReviewSelectedCalendarCancellationCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { ResumeKeptCalendarCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        if (!OwnsCalendarAcknowledgedResultReport(report)) return first;
        try { DiscardKeptCalendarCommand.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; }
        return first;
    }

    private void RetainCalendarAcknowledgedResultReport(CalendarUnfinishedMutationAssociation attempt)
    {
        if (attempt is not { Completed: true, AcknowledgementVerified: true } ||
            calendarAutomaticLocalResolution is not { Kind: CalendarLocalResolutionKind.AcknowledgedMutation } input ||
            !ReferenceEquals(input.Mutation, attempt) || !HasExactCalendarLocalResolution(input.Input) ||
            HasOnlyKnownCleanCalendarMutation) return;
        // Reserve before the added report-availability callbacks. Reentrant
        // actions can see the report but cannot consume its unfinished facts.
        var report = new CalendarAcknowledgedResultReport(input.Input, input, attempt, null,
            input.Form, input.Editor, input.Profile, input.Service, input.Actor, input.Source);
        calendarAcknowledgedResultReport = report;
        report.AvailabilityFailure = NotifyCalendarAcknowledgedResultAvailability(report);
        attempt.FinalNotificationFailure ??= report.AvailabilityFailure;
        // The SAME original facts now include all original and added managed
        // notice failures. No callback follows snapshot/return assignment here.
        var facts = attempt.Observe();
        attempt.AutomaticRecoveryObservation = facts;
        report.Facts = facts;
        report.PublicationReturned = true;
    }

    private sealed class CalendarAutomaticManualCompletion(MainWindowViewModel form, CalendarEditorViewModel editor,
        object profile, CalendarUnfinishedWorkService? service, StatusPresentationActorBinding? actor,
        IPersonalInformationService source, CalendarRawReceivedFrame? input,
        CalendarAutomaticPreparation? preparation, CalendarAutomaticCheckpointReader? reader)
    {
        internal readonly MainWindowViewModel Form = form;
        internal readonly CalendarEditorViewModel Editor = editor;
        internal readonly object Profile = profile;
        internal readonly CalendarUnfinishedWorkService? Service = service;
        internal readonly StatusPresentationActorBinding? Actor = actor;
        internal readonly IPersonalInformationService Source = source;
        internal readonly CalendarRawReceivedFrame? Input = input;
        internal readonly CalendarAutomaticPreparation? Preparation = preparation;
        internal readonly CalendarAutomaticCheckpointReader? Reader = reader;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? ActualTask, Tail, Dispatch, OriginalReaderTask, OriginalReaderTailTask;
        internal CalendarAutomaticConditional? Conditional;
        internal CalendarAutomaticManualPolicy? Policy;
        internal Exception? OriginalFailure, TailFailure;
        internal bool BusyEntered, BusyReturned, FullJoined, FullReturned, ReaderJoined;
        internal bool StartEntered, StartReturned, StartResult;
    }
    private enum CalendarAutomaticManualPolicyKind { ProtectedInput, DisposedInput, RemovedBlockingDocument }
    private sealed record CalendarAutomaticManualPolicy(CalendarAutomaticManualPolicyKind Kind,
        CalendarRawReceivedFrame OriginalInput, object ActualAction, object ActualResult,
        CalendarAutomaticConditional? Conditional, CalendarAutomaticLocalResolution? LocalResolution,
        CalendarUnfinishedMutationAssociation? Mutation = null);

    // These are the original product's actual conditional sequence and result,
    // not a second document owner or authority reconstructed from a boolean.
    private sealed class CalendarAutomaticConditional(object receiver,
        ProfileDocumentMutationOwnership.MutationSettlement settlement)
    {
        internal readonly object Receiver = receiver;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Settlement = settlement;
        internal Task? ActualTask;
        internal object? Outcome;
        internal Exception? FirstFailure;
        internal bool FullReturned;
    }

    // One record per ACTUAL source Run/preparation ordinal. A same-capture
    // reoffer receives another record; its old read is never reset or replayed.
    private sealed class CalendarAutomaticPreparation(
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run,
        CalendarAutomaticCheckpointCapture capture, CalendarAutomaticPreparation? previous)
    {
        internal readonly OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run Run = run;
        internal readonly CalendarAutomaticCheckpointCapture Capture = capture;
        internal readonly CalendarAutomaticPreparation? Previous = previous;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long? Ordinal, ReofferOrdinal;
        internal Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationOutcome?>? ActualTask;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationOutcome? Outcome;
        internal IOriginalDocumentOperation<DocumentReadOutcome<CalendarUnfinishedWorkPayload>>? ReadReceiver;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement ReadSettlement = new();
        internal Task<DocumentReadOutcome<CalendarUnfinishedWorkPayload>>? ReadTask;
        internal DocumentReadOutcome<CalendarUnfinishedWorkPayload>? ReadOutcome;
        internal IObservedDocumentState<CalendarUnfinishedWorkPayload>? ForeignObservation;
        internal Task? SourceBody, SourceParent, SourceObserver, SourceJoin;
        internal CalendarAutomaticCheckpointReader? Reader;
        internal CalendarAutomaticManualCompletion? PolicyCompletion;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUse? ResolutionUse;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPendingResolutionState ResolutionState;
        internal Exception? FirstFailure, ResolutionFailure;
        internal bool StartEntered, StartReturned, StartResult, ReadEntered, ReadReturned;
        internal bool SourceClassified, Refused, LogicalResolved, ResolutionEntered, ResolutionReturned;
        internal bool ReofferEntered, ReofferReturned;
    }
    private CalendarAutomaticPreparation? calendarAutomaticPreparation;
    private bool HasUnresolvedCalendarAutomaticPreparation => calendarAutomaticPreparation is { } preparation &&
        (!preparation.SourceClassified || preparation.Refused && !preparation.LogicalResolved);

    private sealed class CalendarAutomaticCheckpointOperations
    {
        internal CalendarAutomaticCheckpointParent? Parent;
        internal IOriginalDocumentOperation<DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>? PublishReceiver;
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement PublishSettlement = new();
        internal Task<DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>? PublishTask;
        internal DocumentChangeOutcome<CalendarUnfinishedWorkPayload>? PublishOutcome;
        internal Exception? FirstFailure, ReceiptFailure, PresentationFailure;
        internal bool PublishEntered, ResolutionEntered, ResolutionReturned;
        internal object? ResolutionReceiver, ResolutionResult;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUse? ResolutionUse;
    }
    private sealed class CalendarAutomaticCheckpointParent(bool final)
    {
        internal readonly bool Final = final;
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CalendarEditMutationRun? OriginalRun;
        internal Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>? FullTask;
        internal Task? Dispatch, Body;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run? Run;
        internal Func<Task>? PreparedBody;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUse? Reader, Cleanup, Presentation;
        internal CalendarAutomaticCheckpointClose? Close;
        internal Exception? FirstFailure;
        internal bool BeforeBackgroundCut, BodyEntered, BodyReturned, RolesReturned, FullReturned, KnownPreBodyRefusal;
        internal bool StartEntered, StartReturned, StartResult;
    }
    private sealed class CalendarAutomaticCheckpointReader
    {
        internal readonly TaskCompletionSource Start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CalendarEditMutationRun? OriginalRun;
        internal Task? FullTask, Dispatch, ActualParent, ActualJoin, Retirement, Tail, ActualPredecessor;
        internal CalendarAutomaticCheckpointReader? Predecessor;
        internal OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUse? Use;
        internal Exception? FirstFailure;
        internal bool FullReturned, RenewalNeeded, StartEntered, StartReturned, StartResult;
    }
    private sealed class CalendarAutomaticDiscardPublication(CalendarUnfinishedOwnerCapture originalInput,
        CalendarAutomaticCheckpointCapture? originalOffer, long? originalVersion,
        CalendarRawReceivedFrame? originalReceived, Exception? originalCaptureFailure,
        CalendarEditorViewModel originalEditor, object originalProfile, CalendarUnfinishedWorkService? originalService)
    {
        internal readonly CalendarUnfinishedOwnerCapture OriginalInput = originalInput;
        internal readonly CalendarAutomaticCheckpointCapture? OriginalOffer = originalOffer;
        internal readonly long? OriginalVersion = originalVersion;
        internal readonly CalendarRawReceivedFrame? OriginalReceived = originalReceived;
        internal readonly Exception? OriginalCaptureFailure = originalCaptureFailure;
        internal readonly CalendarEditorViewModel OriginalEditor = originalEditor;
        internal readonly object OriginalProfile = originalProfile;
        internal readonly CalendarUnfinishedWorkService? OriginalService = originalService;
        internal CalendarRawReceivedFrame? ResetInput;
        internal bool ResetReturned;
    }
    private CalendarAutomaticDiscardPublication? calendarAutomaticDiscardProjection;

    private enum CalendarFinalDecisionKind { ExactPreparedBody, ProvenCleanNoBody, HeldNoBody }
    private sealed record CalendarFinalDecision(CalendarAutomaticCheckpointClose Close,
        CalendarAutomaticCheckpointParent Parent, CalendarEditMutationRun OriginalRun,
        CalendarFinalDecisionKind Kind, CalendarRawReceivedFrame Input,
        CalendarAutomaticCheckpointCapture? Offer, long? OfferVersion,
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run? Run, Func<Task>? PreparedBody,
        Exception? OriginalFailure);
    private sealed class CalendarAutomaticCheckpointClose(StatusPresentationActorBinding? actor,
        CalendarEditorViewModel editor, CalendarUnfinishedWorkService? service, object profile,
        IPersonalInformationService source)
    {
        internal readonly StatusPresentationActorBinding? OriginalActor = actor;
        internal readonly CalendarEditorViewModel OriginalEditor = editor;
        internal readonly CalendarUnfinishedWorkService? OriginalService = service;
        internal readonly object OriginalProfile = profile;
        internal readonly IPersonalInformationService OriginalSource = source;
        internal readonly TaskCompletionSource<CalendarFinalDecision> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Drive = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly CalendarAutomaticCheckpointParent Parent = new(final: true);
        internal readonly CalendarAutomaticCheckpointReader Reader = new();
        internal CalendarFinalDecision? ReceivedDecision, ConflictingDecision;
        internal CalendarRawReceivedFrame? PreparedInput, SealedInput;
        internal CalendarAutomaticCheckpointCapture? PreparedOffer;
        internal Task? Join;
        internal Exception? FirstFailure, PreflightFailure, ReleaseFailure;
        internal bool SignalEntered, SignalReturned, SignalResult, Released, Committed, Joined, SetupReturned;
        internal bool DriveEntered, DriveReturned, DriveResult;
    }

    private OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>? calendarAutomaticCheckpoints;
    private CalendarAutomaticCheckpointCapture? calendarAutomaticAcceptedOffer;
    private CalendarAutomaticCheckpointParent? calendarAutomaticParent;
    private CalendarAutomaticCheckpointReader? calendarAutomaticReader;
    private CalendarAutomaticManualCompletion? calendarAutomaticManualAction;
    private CalendarAutomaticCheckpointClose? calendarAutomaticClose;
    private CalendarRawReceivedFrame? calendarAutomaticBaseline, calendarAutomaticResolvedInput;
    private Action? calendarAutomaticInputReceiver;
    private Action<CalendarRawReceivedFrame?>? calendarAutomaticInputSettledReceiver;
    private Exception? calendarAutomaticCaptureFailure, calendarAutomaticEntryFailure;
    private Exception? calendarAutomaticEnteredSetupFailure;
    private CalendarRawReceivedFrame? calendarAutomaticEnteredSetupInput;
    private CalendarAutomaticCheckpointCapture? calendarAutomaticEnteredSetupOffer;
    private bool calendarAutomaticConstructionEntered, calendarAutomaticConstructionReturned;
    private CalendarRawReceivedFrame? calendarAutomaticCaptureFailureInput;
    private bool calendarAutomaticCaptureFailureBeforeWork, calendarAutomaticCaptureFailureResolved;
    private object? calendarAutomaticCaptureFailureResolutionAction, calendarAutomaticCaptureFailureResolutionResult;
    private bool HasCalendarAutomaticEnteredSetupDebt => calendarAutomaticEnteredSetupFailure is not null ||
        calendarAutomaticEnteredSetupInput is not null || calendarAutomaticEnteredSetupOffer is not null ||
        calendarAutomaticConstructionEntered && !calendarAutomaticConstructionReturned;
    private bool HasUnresolvedCalendarAutomaticCaptureFailure =>
        HasCalendarAutomaticEnteredSetupDebt ||
        calendarAutomaticCaptureFailure is not null && !calendarAutomaticCaptureFailureResolved;
    private Task? calendarAutomaticFinalJoin;
    private bool calendarAutomaticRawOnlyHeld, calendarAutomaticProductionClosed;
    private readonly AsyncLocal<Innvt.Framework.Core.Lifetime.InvocationMarker<CalendarAutomaticCheckpointParent>?>
        currentCalendarAutomaticParent = new();

    private void RequireIndependentCalendarAutomaticJoin()
    {
        if (currentCalendarAutomaticParent.Value?.IsActive == true)
            throw new InvalidOperationException("Calendar checkpoint work cannot join its own encompassing parent.");
    }

    private void BindCalendarAutomaticInput()
    {
        // Called exactly after the original constructor Reset, before any added
        // callback. Never infer a baseline from later arbitrary getter values.
        var receiver = OnCalendarUnfinishedRawPublished;
        var settled = OnCalendarUnfinishedRawSettled;
        calendarAutomaticInputReceiver = receiver;
        calendarAutomaticInputSettledReceiver = settled;
        calendarAutomaticBaseline = CalendarEditor.BindUnfinishedRawInput(receiver, settled);
    }

    private bool HasLiveCalendarAutomaticUiDispatcher =>
        global::Avalonia.Application.Current is not null && statusPresentationActor?.IsHeadless != true;

    private bool IsCalendarAutomaticUi => HasLiveCalendarAutomaticUiDispatcher && Dispatcher.UIThread.CheckAccess() &&
        !disposed && IsStartupComplete && statusPresentationActor is not { IsCurrentActor: false };

    private bool OwnsCalendarFinalLineage(CalendarAutomaticCheckpointClose close) => IsCalendarAutomaticUi &&
        ReferenceEquals(close.OriginalActor, statusPresentationActor) && ReferenceEquals(close.OriginalEditor, CalendarEditor) &&
        ReferenceEquals(close.OriginalService, calendarUnfinishedWorkService) && ReferenceEquals(close.OriginalProfile, localStore) &&
        ReferenceEquals(close.OriginalSource, personalInformationService);

    private void OnCalendarUnfinishedRawPublished()
    {
        // No editor/storage write or normalization. The editor already retained
        // the actually accepted component before its original callback frontier.
        try
        {
            if (!IsCalendarAutomaticUi || calendarUnfinishedPreparationDepth != 0) return;
            RetainCalendarAutomaticOffer();
            RequestCalendarAutomaticCheckpoint();
        }
        catch (Exception error)
        {
            // New recovery capture/setup must not replace the original setter
            // or preparation FIRST. Actual partial admission remains on its
            // original owner; this is retained debt, not a successful ACK.
            calendarAutomaticEntryFailure ??= error;
        }
    }

    private void OnCalendarUnfinishedRawSettled(CalendarRawReceivedFrame? exactLatest)
    {
        bool Current() => IsCalendarAutomaticUi && exactLatest is not null &&
            ReferenceEquals(exactLatest, CalendarEditor.UnfinishedRawReceived) &&
            !CalendarEditor.IsUnfinishedRawPublicationInProgress &&
            !CalendarEditor.IsUnfinishedRawPreparationInProgress && calendarUnfinishedPreparationDepth == 0;
        if (Current()) NotifyCalendarMutationChanged(Current);
    }

    private bool CalendarInputHasCaptureDebt => CalendarEditor.HasUnfinishedRawCaptureDebt ||
        CalendarEditor.HasUnfinishedRawPublicationDebt || CalendarEditor.IsUnfinishedRawPublicationInProgress ||
        calendarUnfinishedPreparationDepth != 0 || CalendarEditor.IsUnfinishedRawPreparationInProgress;

    private bool HasCalendarUnresolvedRawWithoutSession => calendarEditSession is null &&
        (CalendarEditor.HasUnreceivedUnfinishedRaw || CalendarEditor.HasUnfinishedRawCaptureDebt ||
         CalendarEditor.UnfinishedRawReceived is { } input && !HasExactCalendarLocalResolution(input) &&
         (!input.TranslationReturned || calendarAutomaticBaseline is not { } baseline || !input.SameRawAndBaseline(baseline)));

    private bool HasOnlyKnownCleanCalendarMutation => calendarUnfinishedMutation is null ||
        calendarUnfinishedMutation is { Completed: true, AcknowledgementVerified: true,
            AcknowledgedCleanupException: null, OriginalEffectFailure: null, BoundaryOrPresentationFailure: null,
            AuditFailure: null, RefreshFailure: null, StatusNotificationFailure: null,
            FinalNotificationFailure: null, CleanupAuditOrRefreshAttention: false };

    private bool IsCurrentCalendarAutomaticObservation(CalendarAutomaticObservation exact) =>
        ReferenceEquals(exact.Input, CalendarEditor.UnfinishedRawReceived) &&
        ReferenceEquals(exact.Session, calendarEditSession) && ReferenceEquals(exact.Review, calendarSeriesDeleteReview) &&
        ReferenceEquals(exact.Mutation, calendarUnfinishedMutation) &&
        ReferenceEquals(exact.MutationFacts, calendarUnfinishedMutation?.AutomaticRecoveryObservation) &&
        ReferenceEquals(exact.RecoveredFacts, calendarRecoveredMutationFacts) &&
        exact.Coherent == (calendarUnfinishedPreparationDepth == 0 && calendarUnfinishedPreparationCoherent &&
            CalendarEditor.IsUnfinishedRawCaptureCoherent) && exact.Loading == calendarEditLoading &&
        exact.Busy == calendarMutationBusy && exact.Held == calendarMutationHeld &&
        string.Equals(exact.Status, calendarMutationStatus, StringComparison.Ordinal);

    private bool HasExactCalendarLocalResolution(CalendarRawReceivedFrame exact) =>
        ReferenceEquals(exact, calendarAutomaticResolvedInput) && calendarAutomaticLocalResolution is { } resolution &&
        ReferenceEquals(exact, resolution.Input) && ReferenceEquals(resolution.Form, this) &&
        ReferenceEquals(resolution.Editor, CalendarEditor) && ReferenceEquals(resolution.Profile, localStore) &&
        ReferenceEquals(resolution.Service, calendarUnfinishedWorkService) && ReferenceEquals(resolution.Actor, statusPresentationActor) &&
        ReferenceEquals(resolution.Source, personalInformationService) && ReferenceEquals(resolution.Mutation, calendarUnfinishedMutation) &&
        calendarEditSession is null && (resolution.Kind == CalendarLocalResolutionKind.ExplicitLiveDiscard &&
            resolution.ActualAction is CalendarAutomaticDiscardPublication { ResetReturned: true } discarded &&
            ReferenceEquals(discarded.ResetInput, exact) && ReferenceEquals(resolution.ActualResult, exact) ||
            resolution.Kind == CalendarLocalResolutionKind.ExplicitResultReportDismissal &&
            resolution.ActualAction is CalendarAcknowledgedResultDismissal dismissed &&
            ReferenceEquals(dismissed.Report.Input, exact) && ReferenceEquals(resolution.ActualResult, dismissed.Report) &&
            ReferenceEquals(calendarAcknowledgedResultDismissal, dismissed) ||
            resolution.Kind == CalendarLocalResolutionKind.AcknowledgedMutation &&
            resolution.Mutation is { AcknowledgementVerified: true } acknowledged &&
            ReferenceEquals(resolution.ActualAction, acknowledged) && ReferenceEquals(resolution.ActualResult, acknowledged.ReturnedResult));

    private bool HasExactCalendarVerifiedRefusalDiscard(CalendarRawReceivedFrame exact) =>
        HasExactCalendarLocalResolution(exact) && calendarAutomaticLocalResolution is
            { Kind: CalendarLocalResolutionKind.ExplicitLiveDiscard } resolution &&
        ReferenceEquals(resolution.MutationFacts, calendarUnfinishedMutation?.AutomaticRecoveryObservation) &&
        (resolution.Mutation is null || resolution.MutationFacts is
            { InvocationAttempted: true, ReturnedNormally: true, ReturnedResult: not null,
              RefusalVerified: true, Completed: true, OriginalEffectFailure: null, AcknowledgedCleanupException: null });

    private void RecordCalendarLocalResolution(CalendarLocalResolutionKind kind, CalendarRawReceivedFrame exact,
        object actualAction, object actualResult, CalendarUnfinishedOwnerCapture originalInput,
        CalendarEditorViewModel originalEditor, object originalProfile, CalendarUnfinishedWorkService? originalService)
    {
        // Called only after original ACK verification or exact coherent Reset.
        // This retires local input, never a task/profile/native/scheduler debt.
        if (!ReferenceEquals(exact, CalendarEditor.UnfinishedRawReceived) || calendarEditSession is not null ||
            !ReferenceEquals(originalEditor, CalendarEditor) || !ReferenceEquals(originalProfile, localStore) ||
            !ReferenceEquals(originalService, calendarUnfinishedWorkService) ||
            !ReferenceEquals(originalInput.Actor, statusPresentationActor) ||
            !ReferenceEquals(originalInput.ActualSource, personalInformationService)) return;
        var resolution = new CalendarAutomaticLocalResolution(kind, exact, calendarUnfinishedMutation,
            calendarUnfinishedMutation?.AutomaticRecoveryObservation, actualAction, actualResult,
            this, originalEditor, originalProfile, originalService, originalInput.Actor, originalInput.ActualSource);
        calendarAutomaticLocalResolution = resolution;
        calendarAutomaticResolvedInput = exact;
    }

    private bool IsCleanCalendarAutomaticInput(CalendarRawReceivedFrame exact) =>
        ReferenceEquals(exact, CalendarEditor.UnfinishedRawReceived) && exact.TranslationReturned &&
        !CalendarInputHasCaptureDebt && calendarUnfinishedPreparationCoherent && CalendarEditor.IsUnfinishedRawCaptureCoherent &&
        !HasUnresolvedCalendarAutomaticCaptureFailure && !calendarAutomaticRawOnlyHeld && calendarEditSession is null && calendarSeriesDeleteReview is null &&
        !calendarMutationBusy && !calendarEditLoading &&
        (HasOnlyKnownCleanCalendarMutation || HasExactCalendarVerifiedRefusalDiscard(exact) ||
            HasExactCalendarDismissedAcknowledgedResult(exact)) && !HasLiveCalendarAcknowledgedCleanupDebt &&
        !HasUnsettledCalendarRecovery && !calendarRecoveryRetirementDebt && !calendarRecoveryWriteDebt &&
        calendarAutomaticCheckpoints?.Held != true && calendarAutomaticEntryFailure is null &&
        !HasUnresolvedCalendarAutomaticPreparation &&
        (HasExactCalendarLocalResolution(exact) ||
            calendarAutomaticBaseline is { } baseline && exact.SameRawAndBaseline(baseline) &&
            calendarAutomaticAcceptedOffer is null && calendarUnfinishedMutation is null && calendarRecoveredMutationFacts is null);

    private void RetainCalendarAutomaticOffer(CalendarAutomaticCheckpointClose? originalClose = null)
    {
        var afterCut = Volatile.Read(ref backgroundOwnedWorkClosed);
        if (!IsCalendarAutomaticUi || afterCut &&
            !(originalClose is { Committed: true, Released: false, Parent: { BeforeBackgroundCut: true, OriginalRun.BindingSucceeded: true } } &&
                ReferenceEquals(originalClose, calendarAutomaticClose) && OwnsCalendarFinalLineage(originalClose)) ||
            CalendarEditor.UnfinishedRawReceived is not { } received) return;
        if (calendarUnfinishedPreparationDepth != 0 || CalendarEditor.HasUnreceivedUnfinishedRaw) return;
        // Never retry or erase an entered/unreceived constructor/Accept graph.
        // A returned carrier is rooted here even when the constructor field
        // assignment never occurred. Later pre-work DATA cannot replace it.
        if (HasCalendarAutomaticEnteredSetupDebt) return;
        if (calendarAutomaticDiscardProjection is { ResetReturned: true, ResetInput: { } reset } && ReferenceEquals(reset, received)) return;
        // Only an exact original ACK/live-Discard receipt disposes local input.
        // Keep protects DATA; new session/result observations still need offers.
        var resultReport = calendarAcknowledgedResultReport is { } candidate &&
            IsCurrentCalendarAcknowledgedResultReport(candidate) && !IsCalendarAcknowledgedResultReportDismissed(candidate)
                ? candidate : null;
        if (HasExactCalendarLocalResolution(received) && resultReport is null) return;
        var beforeSchedulerWork = true;
        try
        {
            if (calendarAutomaticBaseline is { } baseline && received.TranslationReturned && received.SameRawAndBaseline(baseline) &&
                calendarEditSession is null && calendarAutomaticAcceptedOffer is null && calendarUnfinishedMutation is null)
            { calendarAutomaticCaptureFailure = null; return; }
            if (calendarUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service)
                throw new InvalidOperationException("Calendar draft recovery is unavailable. Keep this window open to retain its input.");
            var owner = CaptureCalendarUnfinishedInput();
            var mutation = calendarUnfinishedMutation;
            if (mutation is { Completed: false } || calendarMutationBusy || calendarEditLoading)
                return; // Actual action/preparation completion owns its later offer.
            var raw = received.ToOriginalData(); // Strict null/empty distinction; no repair.
            var coherent = owner.PreparationCoherent;
            var facts = mutation?.AutomaticRecoveryObservation;
            if (mutation is not null && facts is null)
                throw new InvalidOperationException("The original completed Calendar result observation was not retained.");
            var observation = new CalendarAutomaticObservation(received, owner.Session, owner.SeriesDeleteReview,
                mutation, facts, calendarRecoveredMutationFacts, coherent, owner.WasLoading, owner.WasBusy, owner.WasHeld, owner.StatusText);
            if (calendarAutomaticAcceptedOffer is { } previous && previous.Observation.Same(observation)) return;
            var historical = owner with { Editor = raw,
                Session = coherent ? owner.Session : null, SeriesDeleteReview = coherent ? owner.SeriesDeleteReview : null,
                WasHeld = owner.WasHeld || !coherent || !received.TranslationReturned || owner.Session is null };
            var payload = CaptureCalendarUnfinishedPayload(historical, facts);
            if (!ReferenceEquals(received, CalendarEditor.UnfinishedRawReceived) ||
                !ReferenceEquals(mutation, calendarUnfinishedMutation) ||
                (!afterCut && !OwnsCalendarOrdinaryCapture(owner)) ||
                afterCut && !ReferenceEquals(originalClose?.SealedInput, received)) return;
            if (calendarAutomaticCheckpoints is null)
            {
                var plan = new OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                    DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalTypedPreparationCohortPlan(
                        2, 32, 16, 16, 343, 2132, 2, 32, PrepareCalendarAutomaticCheckpointTypedAsync);
                beforeSchedulerWork = false;
                calendarAutomaticConstructionEntered = true; // Before actual constructor entry.
                calendarAutomaticCheckpoints = new(this, this, this, EnterCalendarAutomaticCheckpoint,
                    OwnsCalendarAutomaticDataContext, PublishCalendarAutomaticCheckpointAsync, ObserveCalendarAutomaticCheckpoint,
                    NotifyCalendarAutomaticDrain, _ => RequireIndependentCalendarAutomaticJoin(), long.MaxValue, plan);
                calendarAutomaticConstructionReturned = true;
            }
            if (historical.Session is null && historical.WasHeld && resultReport is null) calendarAutomaticRawOnlyHeld = true;
            var capture = new CalendarAutomaticCheckpointCapture(received, owner, payload, service, mutation,
                observation, resultReport, this, CalendarEditor, localStore);
            calendarAutomaticAcceptedOffer = capture; // Before actual nullable Accept receipt.
            if (calendarAutomaticParent is { FullReturned: false } active) capture.Original.Parent = active;
            beforeSchedulerWork = false; // Before the actual Accept call, including unreceived receipt.
            var version = calendarAutomaticCheckpoints.Accept(capture);
            capture.OfferVersion = version; capture.AcceptReturned = true;
            calendarAutomaticCaptureFailure = null;
        }
        catch (Exception error)
        {
            if (!beforeSchedulerWork && calendarAutomaticEnteredSetupFailure is null)
            {
                calendarAutomaticEnteredSetupInput = received;
                calendarAutomaticEnteredSetupOffer = calendarAutomaticAcceptedOffer;
                calendarAutomaticEnteredSetupFailure = error; // SAME raw carrier/FIRST, not a rebuilt exception.
            }
            calendarAutomaticCaptureFailure = error;
            calendarAutomaticCaptureFailureInput = received;
            calendarAutomaticCaptureFailureBeforeWork = beforeSchedulerWork;
            calendarAutomaticCaptureFailureResolved = false;
            calendarAutomaticCaptureFailureResolutionAction = calendarAutomaticCaptureFailureResolutionResult = null;
            calendarRecoveryStatus = CalendarRecoveryText("unsupported");
            // SAME received frame stays live. This is no durable ACK and no
            // failure of the independently authorized ordinary domain command.
        }
    }

    private bool OwnsCalendarAutomaticDataContext(CalendarAutomaticCheckpointCapture capture)
    {
        var parent = capture.Original.Parent;
        if (!IsCalendarAutomaticUi || parent is not { BeforeBackgroundCut: true, BodyEntered: true, OriginalRun: { } original, FullTask: { } full } ||
            !ReferenceEquals(original.ActualTask, full) || !original.BindingSucceeded ||
            !ReferenceEquals(capture.OriginalForm, this) || !ReferenceEquals(capture.OriginalEditor, CalendarEditor) ||
            !ReferenceEquals(capture.OriginalProfile, localStore) ||
            !ReferenceEquals(capture.Service, calendarUnfinishedWorkService) || !capture.Service.IsConfiguredForCurrentProfile ||
            !ReferenceEquals(capture.Mutation, calendarUnfinishedMutation) ||
            capture.ResultReport is { } report && (!IsCurrentCalendarAcknowledgedResultReport(report) ||
                IsCalendarAcknowledgedResultReportDismissed(report))) return false;
        var owner = capture.Owner;
        // Already admitted immutable recovery DATA may finish on this exact
        // original lifetime after a navigation/range PROJECTION change. Its old
        // range/snapshot remain retained DATA, never a new currentness grant.
        // Accepted input/session and SaveACK/Discard ordering remain distinct.
        return ReferenceEquals(owner.Actor, statusPresentationActor) && ReferenceEquals(owner.ActualSource, personalInformationService) &&
            ReferenceEquals(owner.Session, calendarEditSession) && ReferenceEquals(owner.SeriesDeleteReview, calendarSeriesDeleteReview);
    }

    private bool OwnsCalendarAutomaticCheckpointContext(CalendarAutomaticCheckpointCapture capture)
    {
        if (!OwnsCalendarAutomaticDataContext(capture)) return false;
        var owner = capture.Owner;
        // The complete original UI witness still guards every derived notice.
        // Ordinary Save/provider/effect predicates are unchanged elsewhere.
        return owner.EditLoadGeneration == Interlocked.Read(ref calendarEditLoadGeneration) &&
            ReferenceEquals(owner.Navigation, selectedNavigationItem) && ReferenceEquals(owner.Companion, selectedCompanionItem) &&
            owner.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            owner.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            ReferenceEquals(owner.RangeRequest, calendarRangeCurrent) && ReferenceEquals(owner.SourceSnapshot, calendarRangeCurrent?.SourceSnapshot) &&
            OwnsCalendarRangeSelection(owner.Selection);
    }

    private Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationOutcome?> PrepareCalendarAutomaticCheckpointTypedAsync(
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run, CalendarAutomaticCheckpointCapture capture)
    {
        CalendarAutomaticPreparation? received = null;
        try
        {
            // SAME actual argument/Run is retained before the guarded ordinal
            // read, Task creation, start delivery or storage/currentness callout.
            received = new(run, capture, calendarAutomaticPreparation);
            calendarAutomaticPreparation = received;
            received.Ordinal = run.OriginalPreparationOfferVersion;
            if (!ReferenceEquals(run.PreparationCapture, capture) || received.Ordinal is null)
                throw new InvalidOperationException("The source did not supply this Calendar preparation identity.");
            var actual = RunCalendarAutomaticPreparationAsync(received);
            received.ActualTask = actual;
            received.StartEntered = true;
            received.StartResult = received.Start.TrySetResult(); received.StartReturned = true;
            if (!received.StartResult) throw new InvalidOperationException("The Calendar preparation start was not returned.");
            return actual; // SAME typed Task, not a wrapper of an old nullable Task.
        }
        catch (Exception error)
        {
            if (received is not null) received.FirstFailure ??= error;
            capture.Original.FirstFailure ??= error;
            throw;
        }
    }

    private async Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationOutcome?>
        RunCalendarAutomaticPreparationAsync(CalendarAutomaticPreparation original)
    {
        await original.Start.Task; // Actual original serialized body context.
        var capture = original.Capture;
        try
        {
            if (currentCalendarAutomaticParent.Value is { IsActive: true } active) capture.Original.Parent = active.Owner;
            if (!OwnsCalendarAutomaticDataContext(capture) || HasUnsettledCalendarRecovery) return null;
            IObservedDocumentState<CalendarUnfinishedWorkPayload>? expected = calendarRecoveryBoundCheckpoint;
            if (expected is not null && !ReferenceEquals(calendarRecoveryObservation, expected)) expected = null;
            if (expected is null)
            {
                if (original.ReadEntered) throw new InvalidOperationException("The same Calendar preparation read cannot be replayed.");
                original.ReadEntered = true;
                var receiver = capture.Service.Store.ReserveRead(); original.ReadReceiver = receiver;
                var actual = RunCalendarRecoveryOperationAsync(receiver, original.ReadSettlement);
                original.ReadTask = actual;
                try { original.ReadOutcome = await actual; original.ReadReturned = true; }
                finally { original.ReadOutcome ??= receiver.ActualOutcome; }
                if (!OwnsCalendarAutomaticDataContext(capture)) return null;
                if (original.ReadOutcome is not { Disposition: DocumentReadDisposition.Observed, Observation: { } observed }) return null;
                if (observed.Record.State == VersionedDocumentState.Active && !ReferenceEquals(observed, calendarRecoveryBoundCheckpoint))
                {
                    if (!original.ReadReturned || !original.ReadSettlement.ManagedWriterRetirementConfirmed ||
                        original.ReadSettlement.BodyFailure is not null || HasUnsettledCalendarRecovery) return null;
                    original.ForeignObservation = observed;
                    if (OwnsCalendarAutomaticCheckpointContext(capture)) calendarRecoveryStatus = CalendarRecoveryText("other");
                    return original.Outcome = new(this,
                        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationDisposition.RefusedBeforePublication,
                        null, original);
                }
                expected = observed;
            }
            if (!OwnsCalendarAutomaticDataContext(capture) || expected is null) return null;
            var prepared = new CalendarCheckpointPreparation(capture.Service, expected,
                expected.Record.State == VersionedDocumentState.Active ? expected.Record.RecordIdentity! : Guid.NewGuid().ToString("N"), original);
            return original.Outcome = new(this,
                OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                    DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalPreparationDisposition.Prepared, prepared, original);
        }
        catch (Exception error) { original.FirstFailure ??= error; capture.Original.FirstFailure ??= error; throw; }
    }

    private void ObserveCalendarAutomaticPreparation(CalendarAutomaticCheckpointReader reader,
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUse use)
    {
        // A genuine newer no-body Run can follow an earlier prepared Run. Copy
        // every actually used preparation, not just CurrentRun. All guarded
        // views precede this PRE-CUT reader's actual ReturnSourceUseOnce.
        for (var index = 0; index < use.RetainedRunCount; index++)
        {
            var run = use.GetRetainedRun(index);
            var original = calendarAutomaticPreparation;
            while (original is not null && !ReferenceEquals(original.Run, run)) original = original.Previous;
            if (original is null)
            {
                if (run.PreparationEntered) throw new InvalidOperationException("The original Calendar preparation record is missing.");
                continue; // Genuine parent no-body: no typed preparation Task exists.
            }
            original.Reader = reader;
            if (!ReferenceEquals(run.PreparationCapture, original.Capture) || run.OriginalPreparationOfferVersion != original.Ordinal ||
                !ReferenceEquals(run.OriginalTypedPreparationTask, original.ActualTask) ||
                !ReferenceEquals(run.OriginalTypedPreparationOutcome, original.Outcome) || !run.OriginalPreparationClassificationFinal)
                throw new InvalidOperationException("The original Calendar typed preparation correspondence is incomplete.");
            original.SourceBody = run.BodyTask; original.SourceParent = run.ActualParentTask;
            original.SourceObserver = run.ParentObserverTask; original.SourceJoin = run.JoinTask;
            original.Refused = run.OriginalPreparationRefused;
            original.LogicalResolved = run.OriginalPreparationRefusalResolved;
            original.SourceClassified = true;
        }
    }

    private async Task<DocumentChangeOutcome<CalendarUnfinishedWorkPayload>> PublishCalendarAutomaticCheckpointAsync(
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run, CalendarAutomaticCheckpointCapture capture,
        CalendarCheckpointPreparation prepared)
    {
        var original = capture.Original;
        if (!OwnsCalendarAutomaticDataContext(capture) || HasUnsettledCalendarRecovery || original.PublishEntered)
            throw new InvalidOperationException("This Calendar checkpoint cannot enter publication.");
        original.PublishEntered = true; calendarRecoveryWriteDebt = true;
        var receiver = prepared.Service.Store.ReserveReplace(prepared.Expected, prepared.RecordIdentity, capture.Payload);
        original.PublishReceiver = receiver;
        var actual = RunCalendarRecoveryOperationAsync(receiver, original.PublishSettlement);
        original.PublishTask = actual;
        try { return original.PublishOutcome = await actual; }
        catch (Exception error) { original.FirstFailure ??= error; throw; }
        finally { original.PublishOutcome ??= receiver.ActualOutcome; }
    }

    private CalendarCheckpointPreparation? ObserveCalendarAutomaticCheckpoint(
        OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run, CalendarAutomaticCheckpointCapture capture,
        CalendarCheckpointPreparation prepared, DocumentChangeOutcome<CalendarUnfinishedWorkPayload> outcome)
    {
        var original = capture.Original;
        if (!ReferenceEquals(outcome, original.PublishOutcome) || original.FirstFailure is not null ||
            prepared.AutomaticOriginal is { ReadReceiver: not null } preparation &&
                !preparation.ReadSettlement.ManagedWriterRetirementConfirmed ||
            !original.PublishSettlement.ManagedWriterRetirementConfirmed || !OwnsCalendarAutomaticDataContext(capture)) return null;
        var published = ObserveCalendarCheckpointPublication(prepared, outcome);
        if (published is null) { if (OwnsCalendarAutomaticCheckpointContext(capture)) calendarRecoveryStatus = CalendarRecoveryText("changed"); return null; }
        calendarRecoveryObservation = calendarRecoveryBoundCheckpoint = published;
        calendarRecoveryBoundSession = capture.Owner.Session;
        calendarRecoveryWriteDebt = false;
        if (OwnsCalendarAutomaticCheckpointContext(capture)) calendarRecoveryStatus = CalendarRecoveryText("kept");
        BindCalendarAcknowledgedResultProtection(capture.ResultReport, published);
        capture.MemoryResolved = true; // Durable checkpoint correspondence, not local input disposition.
        return new(prepared.Service, published, prepared.RecordIdentity);
    }

    private void NotifyCalendarAutomaticDrain(OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture,
        CalendarCheckpointPreparation, DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run)
    {
        if (run.LastOutcomeCapture is not { } capture || !OwnsCalendarAutomaticCheckpointContext(capture)) return;
        try { NotifyCalendarMutationChanged(() => OwnsCalendarAutomaticCheckpointContext(capture)); }
        catch (Exception error) { capture.Original.PresentationFailure ??= error; throw; }
    }

    private Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>
        EnterCalendarAutomaticCheckpoint(OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.Run run, Func<Task> originalBody)
    {
        if (Volatile.Read(ref backgroundOwnedWorkClosed))
        {
            var close = calendarAutomaticClose ?? throw new InvalidOperationException("No pre-cut Calendar parent exists.");
            var parent = close.Parent;
            if (!close.Committed || parent.Run is not null || close.ReceivedDecision is not null)
                throw new InvalidOperationException("The exact final Calendar parent was already supplied or is not admitted.");
            var input = close.SealedInput ?? throw new InvalidOperationException("The final Calendar input was not retained.");
            parent.Run = run; parent.PreparedBody = originalBody; calendarAutomaticParent = parent;
            var decision = new CalendarFinalDecision(close, parent, parent.OriginalRun!, CalendarFinalDecisionKind.ExactPreparedBody,
                input, calendarAutomaticAcceptedOffer, calendarAutomaticAcceptedOffer?.OfferVersion, run, originalBody, null);
            ReceiveCalendarFinalDecision(close, decision);
            return parent.FullTask!;
        }
        var normal = new CalendarAutomaticCheckpointParent(final: false) { Run = run, PreparedBody = originalBody };
        return StartCalendarCheckpointParentOwned(normal);
    }

    private Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>
        StartCalendarCheckpointParentOwned(CalendarAutomaticCheckpointParent parent, bool releaseStart = true)
    {
        Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
            DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome> actual;
        lock (calendarEditMutationOwnershipGate)
        {
            if (calendarAutomaticProductionClosed || Volatile.Read(ref backgroundOwnedWorkClosed))
                throw new InvalidOperationException("No new Calendar checkpoint parent may enter after the final source cut.");
            if (!TryReserveCalendarEditMutationRun(out var original, out var refused))
                throw refused ?? new InvalidOperationException("Calendar checkpoint admission is closed.");
            parent.OriginalRun = original;
            parent.BeforeBackgroundCut = true;
            actual = RunCalendarCheckpointParentMarkedAsync(original!, parent);
            parent.FullTask = actual;
            if (!parent.Final) calendarAutomaticParent = parent;
            RetainAndBindCalendarEditMutationTask(original!, actual);
        }
        if (releaseStart) ReleaseCalendarParentStart(parent);
        return actual;
    }

    private async Task<OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionOutcome>
        RunCalendarCheckpointParentMarkedAsync(CalendarEditMutationRun originalRun, CalendarAutomaticCheckpointParent parent)
    {
        await parent.Start.Task.ConfigureAwait(false);
        var prior = currentBackgroundOwnedWork.Value;
        Innvt.Framework.Core.Lifetime.InvocationMarker<MainWindowViewModel>? invocation = null;
        var priorParent = currentCalendarAutomaticParent.Value;
        Innvt.Framework.Core.Lifetime.InvocationMarker<CalendarAutomaticCheckpointParent>? parentInvocation = null;
        try
        {
            invocation = new(this); currentBackgroundOwnedWork.Value = invocation;
            parentInvocation = new(parent); currentCalendarAutomaticParent.Value = parentInvocation;
            CalendarFinalDecision? decision = null;
            if (parent.Final) decision = await parent.Close!.Decision.Task.ConfigureAwait(false);
            if (decision is { Kind: not CalendarFinalDecisionKind.ExactPreparedBody })
            {
                if (decision.OriginalFailure is { } refusal) ExceptionDispatchInfo.Capture(refusal).Throw();
                parent.FullReturned = true;
                return new(this, OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                    DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.RefusedBeforeCheckpointBody, decision);
            }
            var actual = InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, async () =>
            {
                var scheduler = calendarAutomaticCheckpoints ?? throw new InvalidOperationException("The original Calendar checkpoint owner is unavailable.");
                parent.Reader = scheduler.AcquireOriginalCohortReader(parent);
                var run = parent.Run ?? throw new InvalidOperationException("The original Calendar run was not supplied.");
                var initial = run.InitialCapture ?? throw new InvalidOperationException("The original Calendar capture was not received.");
                initial.Original.Parent = parent;
                if (!IsCalendarAutomaticUi || calendarRecoveryBusy || calendarMutationBusy || calendarEditLoading ||
                    HasUnsettledCalendarRecovery)
                {
                    parent.KnownPreBodyRefusal = initial.KnownPreBodyRefusal = true;
                    if (IsCalendarAutomaticUi && calendarRecoveryBusy && !calendarMutationBusy && !calendarEditLoading &&
                        !HasUnsettledCalendarRecovery && calendarAutomaticManualAction is { BusyEntered: true, BusyReturned: false } manual &&
                        OwnsCalendarAutomaticManualSource(manual)) initial.DeferredByManual = manual;
                    parent.Reader.ReturnSourceUseOnce();
                    parent.RolesReturned = true;
                    return;
                }
                parent.Cleanup = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUseKind.Cleanup);
                parent.Presentation = scheduler.EnrollOriginalDependentUse(parent,
                    OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                        DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalCohortUseKind.Presentation);
                calendarRecoveryBusy = true;
                try
                {
                    parent.BodyEntered = true;
                    var body = parent.PreparedBody!(); parent.Body = body;
                    await body; parent.BodyReturned = true;
                    // Same original lower body, never this encompassing T.
                    parent.Presentation.ReceiveOriginalTask(body); parent.Presentation.ReceiveOriginalResult(initial.Original.PublishOutcome);
                    parent.Presentation.ReturnSourceUseOnce();
                    parent.Cleanup.ReceiveOriginalTask(body); parent.Cleanup.ReceiveOriginalResult(initial.Original.PublishOutcome);
                    parent.Cleanup.ReturnSourceUseOnce();
                    parent.Reader.ReceiveOriginalTask(body); parent.Reader.ReturnSourceUseOnce();
                    parent.RolesReturned = true;
                }
                catch (Exception error)
                {
                    parent.FirstFailure ??= error;
                    throw; // Issued roles remain genuinely held on failure.
                }
                finally
                {
                    calendarRecoveryBusy = false;
                    // Snapshot-only availability must be published after the
                    // actual busy state ends, through the SAME original owner.
                    if (OwnsCalendarAutomaticCheckpointContext(initial))
                        try { NotifyCalendarMutationChanged(() => OwnsCalendarAutomaticCheckpointContext(initial)); }
                        catch (Exception error)
                        {
                            initial.Original.PresentationFailure ??= error;
                            if (parent.FirstFailure is null) { parent.FirstFailure = error; throw; }
                        }
                }
            });
            parent.Dispatch = actual;
            await actual.ConfigureAwait(false);
            parent.FullReturned = true;
            return new(this, parent.KnownPreBodyRefusal
                ? OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                    DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.RefusedBeforeCheckpointBody
                : OriginalCheckpointCoalescer<CalendarAutomaticCheckpointCapture, CalendarCheckpointPreparation,
                    DocumentChangeOutcome<CalendarUnfinishedWorkPayload>>.OriginalParentAdmissionDisposition.CheckpointBodyCompleted, parent);
        }
        catch (Exception error)
        { parent.FirstFailure ??= error; RememberCalendarEditMutationOriginal(originalRun, error); throw; }
        finally
        {
            parentInvocation?.End(); currentCalendarAutomaticParent.Value = priorParent;
            invocation?.End(); currentBackgroundOwnedWork.Value = prior;
        }
    }

    private bool OwnsCalendarAutomaticManualSource(CalendarAutomaticManualCompletion completion) =>
        IsCalendarAutomaticUi && ReferenceEquals(completion.Form, this) &&
        ReferenceEquals(completion.Editor, CalendarEditor) && ReferenceEquals(completion.Profile, localStore) &&
        ReferenceEquals(completion.Service, calendarUnfinishedWorkService) &&
        (completion.Service is null || completion.Service.IsConfiguredForCurrentProfile) &&
        ReferenceEquals(completion.Actor, statusPresentationActor) && ReferenceEquals(completion.Source, personalInformationService);

    private Task StartCalendarAutomaticManualOwned(Func<CalendarAutomaticManualCompletion, Task> producer)
    {
        CalendarAutomaticManualCompletion? completion = null;
        var actual = StartCalendarEditMutationOwned(() =>
        {
            completion = new(this, CalendarEditor, localStore, calendarUnfinishedWorkService, statusPresentationActor,
                personalInformationService, CalendarEditor.UnfinishedRawReceived, calendarAutomaticPreparation, calendarAutomaticReader);
            return producer(completion); // Preserve the original immediate producer prelude.
        });
        if (completion is not null)
        {
            completion.ActualTask = actual;
            // New direct commands need no UI/checkpoint tail on an untouched
            // construction/headless route. Original recovery-busy tails remain.
            if (completion.Preparation is not null || completion.BusyEntered)
                StartCalendarAutomaticAfterManualReturn(completion, actual);
        }
        return actual; // The public command returns its SAME original encompassing Task.
    }

    private CalendarAutomaticConditional RetainCalendarManualConditional(CalendarAutomaticManualCompletion completion,
        object receiver, ProfileDocumentMutationOwnership.MutationSettlement settlement)
    {
        if (completion.Conditional is not null) throw new InvalidOperationException("This Calendar manual conditional operation is already retained.");
        var received = new CalendarAutomaticConditional(receiver, settlement);
        completion.Conditional = received;
        return received;
    }

    private void RecordCalendarPreparationPolicy(CalendarAutomaticManualCompletion completion,
        CalendarAutomaticManualPolicyKind kind, CalendarRawReceivedFrame? originalInput, object action, object result,
        CalendarUnfinishedMutationAssociation? mutation = null)
    {
        if (completion.Preparation is not { } preparation || originalInput is null ||
            !ReferenceEquals(originalInput, completion.Input) || !ReferenceEquals(originalInput, preparation.Capture.Received) ||
            !OwnsCalendarAutomaticManualSource(completion)) return;
        var policy = new CalendarAutomaticManualPolicy(kind, originalInput, action, result,
            completion.Conditional, calendarAutomaticLocalResolution, mutation);
        completion.Policy = policy; // Immutable SAME action/result before optional notices.
        preparation.PolicyCompletion = completion;
    }

    private void ResolveCalendarPreparationAfterManualReturn(CalendarAutomaticManualCompletion completion)
    {
        var preparation = completion.Preparation;
        if (preparation is null || preparation.LogicalResolved || preparation.ResolutionEntered ||
            !preparation.SourceClassified || !preparation.Refused || completion.Policy is not { } policy ||
            !completion.FullJoined || !completion.FullReturned || !completion.ReaderJoined ||
            !ReferenceEquals(preparation.Reader, completion.Reader) ||
            completion.ActualTask is null || !OwnsCalendarAutomaticManualSource(completion) ||
            calendarAutomaticCheckpoints is not { Held: false } scheduler || preparation.FirstFailure is not null ||
            preparation.ForeignObservation is null || !preparation.ReadReturned ||
            !preparation.ReadSettlement.ManagedWriterRetirementConfirmed || preparation.ReadSettlement.BodyFailure is not null ||
            HasUnsettledCalendarRecovery || calendarRecoveryWriteDebt || calendarRecoveryRetirementDebt ||
            HasLiveCalendarAcknowledgedCleanupDebt || HasCalendarAutomaticEnteredSetupDebt || calendarAutomaticEntryFailure is not null ||
            calendarEditMutationSetupFailure is not null || calendarEditMutationOriginalFailure is not null ||
            calendarEditMutationCloseFailure is not null || calendarEditMutationCloseUnconfirmed) return;
        if (policy.Conditional is { } conditional && (!conditional.FullReturned || conditional.FirstFailure is not null ||
            conditional.ActualTask is null || !conditional.Settlement.ManagedWriterRetirementConfirmed ||
            conditional.Settlement.BodyFailure is not null)) return;
        if (policy.Kind == CalendarAutomaticManualPolicyKind.ProtectedInput &&
            policy.ActualResult is not IObservedDocumentState<CalendarUnfinishedWorkPayload>) return;
        if (policy.Mutation is { } mutation && (!mutation.Completed || !mutation.AcknowledgementVerified ||
            !ReferenceEquals(mutation.ReturnedResult, policy.ActualResult) || mutation.AcknowledgedCleanupException is not null ||
            mutation.OriginalEffectFailure is not null || mutation.BoundaryOrPresentationFailure is not null)) return;
        if (policy.Kind == CalendarAutomaticManualPolicyKind.ProtectedInput &&
            (policy.Conditional?.Outcome is not DocumentChangeOutcome<CalendarUnfinishedWorkPayload>
                { Disposition: DocumentChangeDisposition.ReplacedVerified } kept ||
             !ReferenceEquals(kept.PublishedAndVerified, policy.ActualResult))) return;
        if (policy.Kind == CalendarAutomaticManualPolicyKind.RemovedBlockingDocument &&
            (policy.Conditional?.Outcome is not DocumentChangeOutcome<CalendarUnfinishedWorkPayload>
                { Disposition: DocumentChangeDisposition.RetiredVerified or DocumentChangeDisposition.AlreadyRetiredVerified } removed ||
             !ReferenceEquals(removed, policy.ActualResult) || !ReferenceEquals(removed.MatchedOriginal, policy.ActualAction))) return;
        if (policy.Kind == CalendarAutomaticManualPolicyKind.DisposedInput &&
            policy.ActualAction is CalendarAutomaticDiscardPublication discarded &&
            (policy.LocalResolution is not { Kind: CalendarLocalResolutionKind.ExplicitLiveDiscard } local ||
             !ReferenceEquals(local.ActualAction, discarded) || !ReferenceEquals(local.ActualResult, policy.ActualResult) ||
             !discarded.ResetReturned || !ReferenceEquals(discarded.ResetInput, policy.ActualResult) ||
             local.Mutation is not null && local.MutationFacts is not
                { InvocationAttempted: true, ReturnedNormally: true, ReturnedResult: not null,
                  RefusalVerified: true, Completed: true, OriginalEffectFailure: null, AcknowledgedCleanupException: null })) return;
        if (policy.Kind == CalendarAutomaticManualPolicyKind.DisposedInput &&
            policy.ActualAction is CalendarAcknowledgedResultDismissal dismissed &&
            (!ReferenceEquals(dismissed.Report.Input, policy.OriginalInput) ||
             !ReferenceEquals(dismissed.Report, policy.ActualResult) || !dismissed.Report.PublicationReturned ||
             dismissed.Report.Mutation is { AcknowledgedCleanupException: not null })) return;

        // Removing a foreign checkpoint did not save/discard the live raw DATA.
        // Preserve it at a NEW actual ordinal BEFORE resolving the old triple.
        // Never overwrite newer accepted input or mutate the old preparation ordinal.
        if (policy.Kind == CalendarAutomaticManualPolicyKind.RemovedBlockingDocument &&
            ReferenceEquals(calendarAutomaticAcceptedOffer, preparation.Capture) &&
            preparation.Capture.OfferVersion == preparation.Ordinal && !preparation.Capture.MemoryResolved)
        {
            if (!OwnsCalendarAutomaticDataContext(preparation.Capture) || preparation.ReofferEntered) return;
            preparation.ReofferEntered = true;
            var version = scheduler.Accept(preparation.Capture);
            preparation.ReofferOrdinal = version; preparation.ReofferReturned = true;
            preparation.Capture.OfferVersion = version; preparation.Capture.AcceptReturned = true;
            if (version is null) throw new InvalidOperationException("The Calendar reoffer ordinal was not received.");
        }
        preparation.ResolutionEntered = true;
        var use = scheduler.AcquireOriginalPendingResolutionUse(policy.ActualAction);
        preparation.ResolutionUse = use;
        try
        {
            use.ReceiveOriginalTask(completion.ActualTask); // Already genuinely joined full outer Task.
            use.ReceiveOriginalResult(policy);
            _ = use.ResolvePreparationRefusalExact(preparation.Run, preparation.Capture,
                preparation.Ordinal ?? throw new InvalidOperationException("The original Calendar preparation ordinal is unavailable."));
            preparation.ResolutionState = use.ReadPendingResolutionState();
            use.ReturnSourceUseOnce();
            preparation.ResolutionReturned = true;
            preparation.LogicalResolved = preparation.ResolutionState.Matched && preparation.ResolutionState.LogicalRefusalResolved;
            if (!preparation.LogicalResolved)
                throw new InvalidOperationException("The exact original Calendar preparation refusal was not resolved.");
            // Cleared is separate. Newer pending (even the same capture with a
            // new ordinal) survives; this is no input/save/native receipt.
        }
        catch (Exception error)
        { preparation.ResolutionFailure ??= error; use.RetainOriginalFailure(error, null); throw; }
    }

    private void StartCalendarAutomaticAfterManualReturn(CalendarAutomaticManualCompletion completion, Task originalActualTask)
    {
        completion.ActualTask = originalActualTask; // SAME encompassing manual action, before any tail callback.
        try
        {
            // A separate original admitted Calendar task joins the actual manual
            // task. Neither its body/finally nor a busy=false flag is full return.
            lock (calendarEditMutationOwnershipGate)
            {
                if (calendarAutomaticProductionClosed || Volatile.Read(ref backgroundOwnedWorkClosed)) return;
                completion.Tail = StartCalendarEditMutationOwned(async () =>
                {
                    try
                    {
                        await completion.Start.Task.ConfigureAwait(false);
                        var actual = completion.ActualTask ?? throw new InvalidOperationException("The original Calendar manual Task was not retained.");
                        try { await actual.ConfigureAwait(false); completion.FullReturned = true; }
                        catch (Exception error) { completion.OriginalFailure ??= error; }
                        finally { completion.FullJoined = true; }
                        if (!completion.FullReturned) return; // Original fault/physical debt is not forgiven.
                        if (completion.Reader?.FullTask is { } readerTask)
                        {
                            completion.OriginalReaderTask = readerTask;
                            await readerTask.ConfigureAwait(false);
                        }
                        if (completion.Reader?.Tail is { } readerTail)
                        {
                            completion.OriginalReaderTailTask = readerTail;
                            if (ReferenceEquals(readerTail, completion.ActualTask) || ReferenceEquals(readerTail, completion.Tail))
                                throw new InvalidOperationException("The Calendar reader tail cannot contain this manual completion.");
                            await readerTail.ConfigureAwait(false);
                        }
                        if (completion.Preparation is { Refused: true, SourceClassified: true } preparation)
                        {
                            // Exact tasks copied through the actual pre-cut Reader;
                            // no post-cut Reader acquisition or raw Run getter.
                            await (preparation.SourceBody ?? throw new InvalidOperationException("The original Calendar body Task was not received.")).ConfigureAwait(false);
                            await (preparation.SourceParent ?? throw new InvalidOperationException("The original Calendar parent Task was not received.")).ConfigureAwait(false);
                            await (preparation.SourceObserver ?? throw new InvalidOperationException("The original Calendar observer Task was not received.")).ConfigureAwait(false);
                            await (preparation.SourceJoin ?? throw new InvalidOperationException("The original Calendar join Task was not received.")).ConfigureAwait(false);
                        }
                        completion.ReaderJoined = true;
                        var dispatch = InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, () =>
                        {
                            if (OwnsCalendarAutomaticManualSource(completion) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
                                !calendarAutomaticProductionClosed && !calendarRecoveryBusy && !HasUnsettledCalendarRecovery &&
                                !calendarRecoveryWriteDebt && !calendarRecoveryRetirementDebt)
                            {
                                // This is the independent full-return tail, never
                                // the containing body/finally or a fabricated Task.
                                var policyCompletion = completion.Preparation?.PolicyCompletion;
                                if (policyCompletion is not null) ResolveCalendarPreparationAfterManualReturn(policyCompletion);
                                RequestCalendarAutomaticCheckpoint();
                            }
                            return Task.CompletedTask;
                        });
                        completion.Dispatch = dispatch;
                        await dispatch.ConfigureAwait(false);
                    }
                    catch (Exception error)
                    { completion.TailFailure ??= error; calendarAutomaticEntryFailure ??= error; throw; }
                });
            }
            completion.StartEntered = true;
            completion.StartResult = completion.Start.TrySetResult(); completion.StartReturned = true;
            if (!completion.StartResult) throw new InvalidOperationException("The Calendar manual completion tail start was not returned.");
        }
        catch (Exception error)
        { completion.TailFailure ??= error; calendarAutomaticEntryFailure ??= error; }
    }

    private void RequestCalendarAutomaticCheckpoint()
    {
        if (!IsCalendarAutomaticUi || calendarAutomaticProductionClosed || Volatile.Read(ref backgroundOwnedWorkClosed) || calendarOrdinaryClosePreparing ||
            calendarAutomaticEntryFailure is not null || HasUnresolvedCalendarAutomaticCaptureFailure ||
            HasUnresolvedCalendarAutomaticPreparation || calendarAutomaticReader is { FullReturned: false } || calendarAutomaticCheckpoints is not { Held: false } ||
            calendarAutomaticAcceptedOffer is not { AcceptReturned: true, OfferVersion: not null, MemoryResolved: false } offer ||
            offer.KnownPreBodyRefusal && offer.DeferredByManual is not { FullJoined: true, FullReturned: true } ||
            calendarMutationBusy || calendarEditLoading || calendarRecoveryBusy) return;
        var reader = new CalendarAutomaticCheckpointReader { Predecessor = calendarAutomaticReader };
        calendarAutomaticReader = reader;
        StartCalendarAutomaticReaderOwned(reader, null);
        // A distinct original tail joins this very reader only after its full
        // task returned, before requesting a bounded next cohort/start. It owns
        // no borrowed role and never joins a task that contains itself.
        var tail = StartCalendarEditMutationOwned(async () =>
        {
            await reader.Start.Task.ConfigureAwait(false);
            var actual = reader.FullTask ?? throw new InvalidOperationException("The Calendar reader Task was not received.");
            await actual.ConfigureAwait(false);
            if (!Volatile.Read(ref backgroundOwnedWorkClosed))
                await InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, () =>
                {
                    if (ReferenceEquals(calendarAutomaticReader, reader) && reader.FullReturned)
                        RequestCalendarAutomaticCheckpoint();
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
        });
        reader.Tail = tail;
        ReleaseCalendarReaderStart(reader);
    }

    private void StartCalendarAutomaticReaderOwned(CalendarAutomaticCheckpointReader reader, CalendarAutomaticCheckpointClose? close)
    {
        lock (calendarEditMutationOwnershipGate)
        {
            if (calendarAutomaticProductionClosed || Volatile.Read(ref backgroundOwnedWorkClosed))
                throw new InvalidOperationException("No new Calendar checkpoint reader may enter after the final source cut.");
            if (!TryReserveCalendarEditMutationRun(out var original, out var failure))
                throw failure ?? new InvalidOperationException("Calendar checkpoint reader admission is closed.");
            reader.OriginalRun = original;
            var actual = RunCalendarAutomaticReaderMarkedAsync(original!, reader, close);
            reader.FullTask = actual;
            RetainAndBindCalendarEditMutationTask(original!, actual);
        }
    }

    private async Task RunCalendarAutomaticReaderMarkedAsync(CalendarEditMutationRun original,
        CalendarAutomaticCheckpointReader reader, CalendarAutomaticCheckpointClose? close)
    {
        await reader.Start.Task.ConfigureAwait(false);
        var prior = currentBackgroundOwnedWork.Value;
        Innvt.Framework.Core.Lifetime.InvocationMarker<MainWindowViewModel>? invocation = null;
        try
        {
            invocation = new(this); currentBackgroundOwnedWork.Value = invocation;
            if (close is not null)
            {
                await close.Drive.Task.ConfigureAwait(false);
                if (close.Released)
                {
                    if (close.ReceivedDecision is null) SignalCalendarNoBody(close, clean: false, close.FirstFailure);
                    await close.Parent.FullTask!.ConfigureAwait(false);
                    reader.FullReturned = true;
                    return;
                }
            }
            var dispatch = InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, () => RunCalendarAutomaticReaderOnUiAsync(reader, close));
            reader.Dispatch = dispatch;
            await dispatch.ConfigureAwait(false);
            reader.FullReturned = true;
        }
        catch (Exception error)
        {
            reader.FirstFailure ??= error; calendarAutomaticEntryFailure ??= error;
            RememberCalendarEditMutationOriginal(original, error);
            // A positively unissued factory/body must not leave T waiting for
            // a signal that can never arrive. This is refusal, never clean.
            if (close is not null && close.ReceivedDecision is null && !close.SignalEntered &&
                close.Parent.Run is null && close.Parent.PreparedBody is null)
            {
                try { SignalCalendarNoBody(close, clean: false, error); }
                catch (Exception later) { close.FirstFailure ??= later; }
            }
            throw;
        }
        finally { invocation?.End(); currentBackgroundOwnedWork.Value = prior; }
    }

    private async Task RunCalendarAutomaticReaderOnUiAsync(CalendarAutomaticCheckpointReader reader, CalendarAutomaticCheckpointClose? close)
    {
        if (!IsCalendarAutomaticUi) throw new InvalidOperationException("The original Calendar UI owner is unavailable.");
        if (close is { Released: true })
        {
            SignalCalendarNoBody(close, clean: false, null);
            await close.Parent.FullTask!;
            return; // Genuine uncommitted admission cancellation, not storage health.
        }
        // The exact predecessor is retained before this reader is installed;
        // a body-return flag alone never certifies its encompassing task tail.
        if (reader.Predecessor is { FullTask: { } predecessorTask })
        {
            reader.ActualPredecessor = predecessorTask;
            await predecessorTask;
            reader.Predecessor = null; // Only after the real full join.
        }
        if (close is null && (calendarAutomaticProductionClosed || Volatile.Read(ref backgroundOwnedWorkClosed)))
            return;
        if (close is not null && !OwnsCalendarFinalLineage(close))
            throw new InvalidOperationException("The original Calendar close source or actor changed. No newer actor was borrowed.");
        if (close is { Committed: true, SealedInput: null })
        {
            close.SealedInput = CalendarEditor.UnfinishedRawReceived;
            CalendarEditor.SealUnfinishedRawInput();
            RetainCalendarAutomaticOffer(close);
            close.PreparedOffer = calendarAutomaticAcceptedOffer;
        }
        if (close is not null)
        {
            if (!close.Committed || close.SealedInput is not { } input || !ReferenceEquals(input, CalendarEditor.UnfinishedRawReceived))
                throw new InvalidOperationException("The exact final Calendar input seal is missing or changed.");
            if (IsCleanCalendarAutomaticInput(input) || IsExactCalendarAutomaticInputKept(input))
            {
                SignalCalendarNoBody(close, clean: true, null);
                await close.Parent.FullTask!;
                return;
            }
        }
        var scheduler = calendarAutomaticCheckpoints;
        if (scheduler is null)
        {
            if (close is not null)
            {
                var refusal = calendarAutomaticCaptureFailure ?? new InvalidOperationException("Calendar input has no verified checkpoint. Close remains held.");
                SignalCalendarNoBody(close, clean: false, refusal);
                await close.Parent.FullTask!;
            }
            return;
        }
        // Join the actual previous reader before a fresh acquisition/retirement;
        // the final reader is distinct, preadmitted, and is not that predecessor.
        if (close is null)
        {
            // Exactly one original clean retirement/preparation, before issuing
            // this reader's role. All previous uses/tasks remain on that cohort.
            scheduler.CloseCurrentCohortInput();
            var retirement = scheduler.RetireCurrentCohortAsync(); reader.Retirement = retirement;
            await retirement;
            scheduler.PrepareNextCohortOnce();
            calendarAutomaticPreparation = null; // Only AFTER genuine retirement and once renewal.
        }
        var use = scheduler.AcquireOriginalCohortReader(reader); reader.Use = use;
        try
        {
            var actual = scheduler.StartPending(use); reader.ActualParent = actual;
            if (actual is not null)
            {
                use.ReceiveOriginalTask(actual);
                if (close is not null && !ReferenceEquals(actual, close.Parent.FullTask))
                {
                    // Old actual task is retained/joined independently. Its
                    // presence is never a clean/no-body certificate for T.
                    await actual;
                    if (close.ReceivedDecision is null)
                    {
                        if (close.SealedInput is { } sealedInput &&
                            (IsCleanCalendarAutomaticInput(sealedInput) || IsExactCalendarAutomaticInputKept(sealedInput)))
                            SignalCalendarNoBody(close, clean: true, null);
                        else SignalCalendarNoBody(close, clean: false,
                            new InvalidOperationException("The final Calendar offer was not entered or verified. Its input remains held."));
                    }
                }
                else await actual;
                var join = scheduler.JoinPendingAsync(use); reader.ActualJoin = join;
                await join;
            }
            else if (close is not null && close.ReceivedDecision is null)
            {
                var input = close.SealedInput!;
                SignalCalendarNoBody(close, IsCleanCalendarAutomaticInput(input) || IsExactCalendarAutomaticInputKept(input),
                    IsCleanCalendarAutomaticInput(input) || IsExactCalendarAutomaticInputKept(input) ? null :
                    new InvalidOperationException("Calendar did not receive a final checkpoint body. Null return does not protect its input."));
            }
            ObserveCalendarAutomaticPreparation(reader, use);
            reader.RenewalNeeded = use.RenewalNeeded;
            use.ReturnSourceUseOnce();
        }
        catch (Exception error) { reader.FirstFailure ??= error; use.RetainOriginalFailure(error, null); throw; }
        if (close is not null) await close.Parent.FullTask!;
    }

    private bool IsExactCalendarAutomaticInputKept(CalendarRawReceivedFrame input) =>
        ReferenceEquals(input, CalendarEditor.UnfinishedRawReceived) && !CalendarInputHasCaptureDebt &&
        !HasUnresolvedCalendarAutomaticCaptureFailure && calendarAutomaticEntryFailure is null &&
        !HasLiveCalendarAcknowledgedCleanupDebt && !HasUnsettledCalendarRecovery && !calendarRecoveryWriteDebt && !calendarRecoveryRetirementDebt &&
        calendarAutomaticCheckpoints?.Held != true && !HasUnresolvedCalendarAutomaticPreparation &&
        calendarAutomaticAcceptedOffer is { AcceptReturned: true, OfferVersion: not null, MemoryResolved: true } offer &&
        ReferenceEquals(offer.Received, input) && IsCurrentCalendarAutomaticObservation(offer.Observation) &&
        ReferenceEquals(offer.Service, calendarUnfinishedWorkService) && offer.Service.IsConfiguredForCurrentProfile &&
        ReferenceEquals(offer.Owner.Session, calendarEditSession) && ReferenceEquals(offer.Mutation, calendarUnfinishedMutation) &&
        calendarRecoveryObservation is not null && ReferenceEquals(calendarRecoveryObservation, calendarRecoveryBoundCheckpoint);

    private void ReceiveCalendarFinalDecision(CalendarAutomaticCheckpointClose close, CalendarFinalDecision decision)
    {
        if (!ReferenceEquals(decision.Close, close) || !ReferenceEquals(decision.Parent, close.Parent) ||
            !ReferenceEquals(decision.OriginalRun, close.Parent.OriginalRun))
            throw new InvalidOperationException("The Calendar final decision has another original owner.");
        if (close.ReceivedDecision is not null)
        { close.ConflictingDecision ??= decision; throw new InvalidOperationException("Calendar final decision was already supplied."); }
        close.ReceivedDecision = decision;
        close.SignalEntered = true;
        var raw = close.Decision.TrySetResult(decision);
        close.SignalResult = raw; close.SignalReturned = true;
        if (!raw) throw new InvalidOperationException("Calendar final decision return was not received.");
    }

    private void SignalCalendarNoBody(CalendarAutomaticCheckpointClose close, bool clean, Exception? refusal)
    {
        var input = close.SealedInput ?? close.PreparedInput ?? CalendarEditor.UnfinishedRawReceived ??
            throw new InvalidOperationException("The original final Calendar input was not retained.");
        var decision = new CalendarFinalDecision(close, close.Parent, close.Parent.OriginalRun!,
            clean ? CalendarFinalDecisionKind.ProvenCleanNoBody : CalendarFinalDecisionKind.HeldNoBody,
            input, close.PreparedOffer, close.PreparedOffer?.OfferVersion, null, null, refusal);
        ReceiveCalendarFinalDecision(close, decision);
    }

    private void ResolveCalendarCaptureOnlyFailure(CalendarRawReceivedFrame? exactReceived, Exception? exactFailure,
        object actualOriginalAction, object actualReturnedResult)
    {
        // This is only a known pre-constructor/pre-Accept DATA-capture refusal.
        // Actual scheduler/native/document/receipt debt is independently held.
        if (exactReceived is null || exactFailure is null || !calendarAutomaticCaptureFailureBeforeWork ||
            calendarAutomaticCaptureFailureResolved || !ReferenceEquals(exactFailure, calendarAutomaticCaptureFailure) ||
            !ReferenceEquals(exactReceived, calendarAutomaticCaptureFailureInput)) return;
        calendarAutomaticCaptureFailureResolutionAction = actualOriginalAction;
        calendarAutomaticCaptureFailureResolutionResult = actualReturnedResult;
        calendarAutomaticCaptureFailureResolved = true; // Raw exception/provenance remain retained above.
    }

    private void ResolveCalendarAutomaticOriginalOffer(CalendarAutomaticCheckpointCapture? capture, long? exactVersion,
        object actualOriginalAction, object? actualReturnedResult)
    {
        if (capture is null || exactVersion is null || capture.OfferVersion != exactVersion || !capture.AcceptReturned ||
            calendarAutomaticCheckpoints is not { } scheduler || capture.Original.ResolutionEntered) return;
        var original = capture.Original;
        original.ResolutionReceiver = actualOriginalAction; original.ResolutionResult = actualReturnedResult;
        original.ResolutionEntered = true;
        var use = scheduler.AcquireOriginalPendingResolutionUse(actualOriginalAction);
        original.ResolutionUse = use;
        try
        {
            var matched = use.ResolvePendingExact(capture, exactVersion.Value);
            use.ReceiveOriginalResult(actualReturnedResult);
            use.ReturnSourceUseOnce();
            original.ResolutionReturned = true;
            // A false pending-pointer match never erases newer memory. The real
            // original Keep/ACK/Discard remains independent of that pointer.
            if (matched) capture.MemoryResolved = true;
        }
        catch (Exception error)
        {
            original.ReceiptFailure ??= error;
            use.RetainOriginalFailure(error, null);
            throw;
        }
    }

    private void ResolveCalendarManualKeep(CalendarUnfinishedOwnerCapture actualInput,
        IObservedDocumentState<CalendarUnfinishedWorkPayload> actualPublished,
        CalendarAutomaticCheckpointCapture? originalOffer, long? originalVersion)
    {
        if (originalOffer is not { } offer || !ReferenceEquals(offer, calendarAutomaticAcceptedOffer) ||
            !offer.AcceptReturned || originalVersion is null || originalVersion != offer.OfferVersion ||
            !ReferenceEquals(offer.Received, CalendarEditor.UnfinishedRawReceived) ||
            offer.Owner.RawInputIntent != actualInput.RawInputIntent || !ReferenceEquals(offer.Owner.Session, actualInput.Session) ||
            actualPublished.Record.ImmutablePayload is not { } payload) return;
        byte[]? first = null, second = null;
        try
        {
            first = CalendarUnfinishedWorkCodec.Encode(offer.Payload);
            second = CalendarUnfinishedWorkCodec.Encode(payload);
            if (!first.AsSpan().SequenceEqual(second) || !OwnsCalendarUnfinishedCapture(actualInput)) return;
            ResolveCalendarAutomaticOriginalOffer(offer, originalVersion, actualInput, actualPublished);
            offer.MemoryResolved = true; // Keep protects DATA; it never consumes the live draft.
        }
        finally { if (first is not null) Array.Clear(first); if (second is not null) Array.Clear(second); }
    }

    private CalendarAutomaticCheckpointClose? BeginCalendarAutomaticCheckpointBeforeBackgroundCut(bool actualBackgroundClose = true)
    {
        RequireIndependentBackgroundOwnedWorkClose();
        CalendarAutomaticCheckpointClose close;
        Exception? setupFailure = null;
        lock (calendarEditMutationOwnershipGate)
        {
            // No new monitor/registry: the original Calendar admission gate
            // serializes this one setup. All tasks below stop at real barriers;
            // no producer, dispatch, notification or other callout runs here.
            if (actualBackgroundClose && calendarAutomaticClose is null && calendarAutomaticBaseline is { } baseline &&
                !calendarEditMutationEverReserved && calendarEditMutationOriginalFailure is null &&
                calendarEditMutationSetupFailure is null && calendarEditMutationCloseFailure is null &&
                !calendarEditMutationCloseUnconfirmed && calendarAutomaticCheckpoints is null &&
                calendarAutomaticAcceptedOffer is null && calendarAutomaticParent is null && calendarAutomaticReader is null &&
                calendarAutomaticEntryFailure is null && calendarAutomaticCaptureFailure is null &&
                calendarUnfinishedMutation is null && calendarRecoveredMutationFacts is null &&
                calendarEditSession is null && calendarSeriesDeleteReview is null && !calendarMutationBusy && !calendarEditLoading &&
                calendarUnfinishedPreparationDepth == 0 && calendarUnfinishedPreparationCoherent &&
                !HasUnsettledCalendarRecovery && !calendarRecoveryWriteDebt && !calendarRecoveryRetirementDebt &&
                CalendarEditor.TrySealUntouchedConstructionInput(baseline))
            { calendarAutomaticProductionClosed = true; return null; }
            if (actualBackgroundClose && !HasLiveCalendarAutomaticUiDispatcher && calendarAutomaticClose is null &&
                calendarAutomaticCheckpoints is null && calendarAutomaticAcceptedOffer is null &&
                calendarAutomaticParent is null && calendarAutomaticReader is null)
            {
                CalendarEditor.SealUnfinishedRawInput();
                calendarAutomaticProductionClosed = true;
                return null;
            }
            if (calendarAutomaticClose is { Released: false } existing)
            {
                if (!existing.SetupReturned) throw existing.FirstFailure ?? new InvalidOperationException("The original Calendar final setup is unconfirmed.");
                if (actualBackgroundClose)
                {
                    existing.Reader.Predecessor = calendarAutomaticReader;
                    calendarAutomaticProductionClosed = true;
                }
                return existing;
            }
            if (Volatile.Read(ref backgroundOwnedWorkClosed))
                throw new InvalidOperationException("Calendar cannot create a new final producer after close admission.");
            if (calendarAutomaticClose is { Released: true, Joined: false })
                throw new InvalidOperationException("The previous Calendar close preparation has not fully returned.");
            close = new CalendarAutomaticCheckpointClose(statusPresentationActor, CalendarEditor,
                calendarUnfinishedWorkService, localStore, personalInformationService);
            calendarAutomaticClose = close; // Actual partial graph before reservation.
            close.Parent.Close = close;
            close.Reader.Predecessor = calendarAutomaticReader;
            close.PreparedInput = CalendarEditor.UnfinishedRawReceived;
            try
            {
                StartCalendarCheckpointParentOwned(close.Parent, releaseStart: false);
                StartCalendarAutomaticReaderOwned(close.Reader, close);
                close.Join = JoinCalendarFinalOriginalAsync(close);
                close.SetupReturned = true;
                if (actualBackgroundClose) calendarAutomaticProductionClosed = true;
            }
            catch (Exception error)
            {
                close.FirstFailure ??= error;
                calendarAutomaticEntryFailure ??= error;
                // No factory/body was issued. Actual acquired tasks are still
                // retained and released below into their own refused tails.
                // Any genuinely unreceived task remains original setup debt.
                setupFailure = error;
                close.Released = true;
            }
        }
        if (setupFailure is not null && close.Parent.FullTask is not null)
        {
            try { SignalCalendarNoBody(close, clean: false, setupFailure); }
            catch (Exception later) { close.FirstFailure ??= later; }
        }
        if (close.Parent.FullTask is not null) ReleaseCalendarParentStart(close.Parent);
        if (close.Reader.FullTask is not null)
        {
            ReleaseCalendarReaderStart(close.Reader);
            if (setupFailure is not null) ReleaseCalendarCloseDrive(close);
        }
        if (setupFailure is not null) ExceptionDispatchInfo.Capture(setupFailure).Throw();
        return close;
    }

    private bool TryCommitCalendarAutomaticBackgroundCut(CalendarAutomaticCheckpointClose? close)
    {
        // Called only at the original first background-cut assignment. No
        // callback, allocation, UI/profile read or Task/status inference.
        lock (calendarEditMutationOwnershipGate)
        {
            if (close is null)
                return calendarAutomaticClose is null && calendarAutomaticProductionClosed &&
                    ((!calendarEditMutationEverReserved && calendarUnfinishedPreparationDepth == 0 &&
                      calendarUnfinishedPreparationCoherent && calendarAutomaticBaseline is { } baseline &&
                      CalendarEditor.TrySealUntouchedConstructionInput(baseline)) ||
                     (!HasLiveCalendarAutomaticUiDispatcher && calendarAutomaticCheckpoints is null &&
                      calendarAutomaticAcceptedOffer is null && calendarAutomaticParent is null &&
                      calendarAutomaticReader is null));
            if (!ReferenceEquals(calendarAutomaticClose, close) || close.Released || !close.SetupReturned ||
                close.Parent.OriginalRun is not { BindingSucceeded: true } ||
                close.Reader.OriginalRun is not { BindingSucceeded: true } ||
                !ReferenceEquals(close.Parent.OriginalRun.ActualTask, close.Parent.FullTask) ||
                !ReferenceEquals(close.Reader.OriginalRun.ActualTask, close.Reader.FullTask)) return false;
            calendarAutomaticProductionClosed = true;
            close.Committed = true;
            return true;
        }
    }

    private void AbandonCalendarAutomaticCloseBeforeBackgroundCut(CalendarAutomaticCheckpointClose? close, Exception originalFailure)
    {
        lock (calendarEditMutationOwnershipGate)
        {
            if (Volatile.Read(ref backgroundOwnedWorkClosed)) return;
            calendarAutomaticProductionClosed = false;
            if (close is not null)
            {
                close.PreflightFailure ??= originalFailure;
                // No drive/factory/body was issued from this final holder.
                if (close.DriveEntered || close.Parent.Run is not null || close.Parent.PreparedBody is not null) return;
                close.Released = true;
            }
        }
        if (close is not null) ReleaseCalendarCloseDrive(close);
        else if (!calendarOrdinaryCloseConsumed) CalendarEditor.ReleaseUnfinishedRawInputSeal();
    }

    private void ReleaseCalendarParentStart(CalendarAutomaticCheckpointParent parent)
    {
        parent.StartEntered = true;
        var raw = parent.Start.TrySetResult(); parent.StartResult = raw; parent.StartReturned = true;
        if (!raw) throw new InvalidOperationException("The original Calendar parent start signal was not accepted.");
    }
    private void ReleaseCalendarReaderStart(CalendarAutomaticCheckpointReader reader)
    {
        reader.StartEntered = true;
        var raw = reader.Start.TrySetResult(); reader.StartResult = raw; reader.StartReturned = true;
        if (!raw) throw new InvalidOperationException("The original Calendar reader start signal was not accepted.");
    }
    private void ReleaseCalendarCloseDrive(CalendarAutomaticCheckpointClose close)
    {
        if (close.DriveEntered)
        {
            if (close.DriveReturned && close.DriveResult) return; // SAME actual positive signal; no second call.
            throw close.FirstFailure ?? new InvalidOperationException("The original Calendar close drive remains unconfirmed.");
        }
        close.DriveEntered = true;
        var raw = close.Drive.TrySetResult(); close.DriveResult = raw; close.DriveReturned = true;
        if (!raw) throw new InvalidOperationException("The original Calendar close drive signal was not accepted.");
    }

    private async Task JoinCalendarFinalOriginalAsync(CalendarAutomaticCheckpointClose close)
    {
        Exception? first = null;
        try { await close.Reader.FullTask!; }
        catch (Exception error) { close.FirstFailure ??= error; first = error; }
        try { await close.Parent.FullTask!; }
        catch (Exception error) { close.FirstFailure ??= error; first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        close.Joined = true;
    }

    private Task JoinCalendarAutomaticCheckpointAndCloseEditAsync(CalendarAutomaticCheckpointClose close)
    {
        if (calendarAutomaticFinalJoin is not null) return calendarAutomaticFinalJoin;
        var actual = RunAsync(); calendarAutomaticFinalJoin = actual; return actual;
        async Task RunAsync()
        {
            Exception? first = null;
            try { await close.Join!.ConfigureAwait(false); }
            catch (Exception error) { first = error; }
            // The original Calendar drain is cut only after the pre-cut T and
            // independent reader. Its full original repairs/FIRST remain intact.
            try { await CloseCalendarEditMutationOwnershipAsync().ConfigureAwait(false); }
            catch (Exception error) { first ??= error; }
            if (calendarAutomaticCheckpoints is { } scheduler)
            {
                try
                {
                    await InvokeTapalLiveUiTaskAsync(Dispatcher.UIThread, async () =>
                    {
                        scheduler.CloseCurrentCohortInput();
                        await scheduler.RetireCurrentCohortAsync();
                    }).ConfigureAwait(false);
                }
                catch (Exception error) { first ??= error; }
            }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
