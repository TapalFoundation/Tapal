using System.Globalization;
using Innvt.Framework.Abstractions.Persistence;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private CalendarEditSession? calendarEditSession;
    private CalendarEditSession? calendarSeriesDeleteReview;
    private int calendarSeriesDeleteReviewTransitionDepth;
    private LocalCalendarMutationRequest? calendarSubmittedMutation;
    private LocalCalendarMutationResult? calendarAcknowledgedMutation;

    // Product facts only. The original mutation action still owns submission,
    // returned verification and close. These references are not serialized or
    // restored as edit authority; the live result/Exception remain intact.
    private sealed record CalendarUnfinishedOwnerCapture(CalendarEditorRawObservation Editor,
        CalendarEditSession? Session, CalendarEditSession? SeriesDeleteReview,
        CalendarRangeSelectionWitness Selection, CalendarRangeRequest? RangeRequest,
        CalendarOccurrenceSourceSnapshot? SourceSnapshot, IPersonalInformationService ActualSource,
        StatusPresentationActorBinding? Actor, ShellNavigationItem Navigation,
        CompanionRailItemViewModel? Companion, long NavigationIntent, long CompanionIntent,
        long EditLoadGeneration, long RawInputIntent, bool WasLoading, bool WasBusy, bool WasHeld, string StatusText, bool PreparationCoherent);

    private sealed record CalendarUnfinishedMutationFacts(CalendarUnfinishedOwnerCapture InputBeforeSubmission,
        CalendarEditSession OriginalSession, LocalCalendarMutationRequest OriginalRequest,
        bool InvocationAttempted, bool ReturnedNormally, LocalCalendarMutationResult? ReturnedResult,
        LocalCalendarMutationAcknowledgedException? AcknowledgedCleanupException,
        bool AcknowledgementVerified, bool RefusalVerified, bool Completed,
        bool CleanupAuditOrRefreshAttention, Exception? OriginalEffectFailure,
        Exception? BoundaryOrPresentationFailure, Exception? AuditFailure, Exception? RefreshFailure,
        Exception? StatusNotificationFailure, Exception? FinalNotificationFailure);

    private sealed class CalendarUnfinishedMutationAssociation(CalendarUnfinishedOwnerCapture input,
        CalendarEditSession session, LocalCalendarMutationRequest request)
    {
        public readonly CalendarUnfinishedOwnerCapture Input = input;
        public readonly CalendarEditSession Session = session;
        public readonly LocalCalendarMutationRequest Request = request;
        public bool InvocationAttempted, ReturnedNormally, AcknowledgementVerified, RefusalVerified, Completed;
        public bool CleanupAuditOrRefreshAttention;
        public LocalCalendarMutationResult? ReturnedResult;
        public LocalCalendarMutationAcknowledgedException? AcknowledgedCleanupException;
        public Exception? OriginalEffectFailure, BoundaryOrPresentationFailure, AuditFailure, RefreshFailure;
        public Exception? StatusNotificationFailure, FinalNotificationFailure;
        public CalendarUnfinishedMutationFacts? AutomaticRecoveryObservation;
        public CalendarUnfinishedMutationFacts Observe() => new(Input, Session, Request,
            InvocationAttempted, ReturnedNormally, ReturnedResult, AcknowledgedCleanupException,
            AcknowledgementVerified, RefusalVerified, Completed, CleanupAuditOrRefreshAttention,
            OriginalEffectFailure, BoundaryOrPresentationFailure, AuditFailure, RefreshFailure,
            StatusNotificationFailure, FinalNotificationFailure);
    }

    private CalendarUnfinishedMutationAssociation? calendarUnfinishedMutation;

    private CalendarUnfinishedOwnerCapture CaptureCalendarUnfinishedInput() => new(
        CalendarEditor.CaptureUnfinishedRawEditor(), calendarEditSession, calendarSeriesDeleteReview,
        CaptureCalendarRangeSelection(), calendarRangeCurrent, calendarRangeCurrent?.SourceSnapshot,
        personalInformationService, statusPresentationActor, selectedNavigationItem, selectedCompanionItem,
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
        Interlocked.Read(ref calendarEditLoadGeneration), CalendarEditor.UnfinishedRawInputIntent, calendarEditLoading, calendarMutationBusy,
        calendarMutationHeld, calendarMutationStatus, calendarUnfinishedPreparationDepth == 0 &&
        calendarUnfinishedPreparationCoherent && CalendarEditor.IsUnfinishedRawCaptureCoherent);

    // A future used product codec/participant consumes these declared facts on
    // the actual original actor. Current input and old submitted input stay
    // separate; no pending request or old row claim may be replayed from them.
    private (CalendarUnfinishedOwnerCapture Current, CalendarUnfinishedMutationFacts? LastMutation)
        ObserveCalendarUnfinishedWork()
    {
        var current = CaptureCalendarUnfinishedInput();
        return (current, calendarUnfinishedMutation?.Observe());
    }
    // Product coherence is the completed ORIGINAL preparation boundary, not an
    // inference from three presentation flags. Reentrant preparations remain
    // held for wire capture; their live text and ordinary actions stay intact.
    private int calendarUnfinishedPreparationDepth;
    private bool calendarUnfinishedPreparationReentered;
    private bool calendarUnfinishedPreparationCoherent = true;
    private void BeginCalendarUnfinishedPreparation()
    {
        if (calendarUnfinishedPreparationDepth++ == 0)
        { calendarUnfinishedPreparationCoherent = false; calendarUnfinishedPreparationReentered = false; }
        else calendarUnfinishedPreparationReentered = true;
    }
    private void EndCalendarUnfinishedPreparation(bool completed)
    {
        if (--calendarUnfinishedPreparationDepth != 0) return;
        calendarUnfinishedPreparationCoherent = completed && !calendarUnfinishedPreparationReentered;
        // The ORIGINAL outer preparation owns the session/family publication.
        // No half-built preparation is paired with a recovery offer.
        OnCalendarUnfinishedRawPublished();
        try { OnCalendarUnfinishedRawSettled(CalendarEditor.UnfinishedRawReceived); }
        catch (Exception failure) { calendarAutomaticEntryFailure ??= failure; }
    }

    // Recovery coherence qualifies a protected payload, not permission for
    // the independently authorized original Save or live-input Discard.
    private bool OwnsCalendarUnfinishedCapture(CalendarUnfinishedOwnerCapture capture) =>
        OwnsCalendarOrdinaryCapture(capture) && OwnsCalendarUnfinishedPreparation(capture);

    private bool OwnsCalendarUnfinishedClaims(CalendarUnfinishedOwnerCapture capture) =>
        OwnsCalendarOrdinaryClaims(capture) && OwnsCalendarUnfinishedPreparation(capture);

    private bool OwnsCalendarUnfinishedPreparation(CalendarUnfinishedOwnerCapture capture) =>
        capture.PreparationCoherent && calendarUnfinishedPreparationDepth == 0 && calendarUnfinishedPreparationCoherent &&
        CalendarEditor.IsUnfinishedRawCaptureCoherent;

    private bool OwnsCalendarOrdinaryCapture(CalendarUnfinishedOwnerCapture capture) =>
        OwnsCalendarOrdinaryClaims(capture) && capture.WasLoading == calendarEditLoading &&
        capture.WasBusy == calendarMutationBusy && capture.WasHeld == calendarMutationHeld &&
        capture.StatusText == calendarMutationStatus;

    private bool OwnsCalendarOrdinaryClaims(CalendarUnfinishedOwnerCapture capture) =>
        !disposed && !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        IsStartupComplete && (global::Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) &&
        statusPresentationActor is not { IsCurrentActor: false } && statusPresentationActor?.IsHeadless != true &&
        ReferenceEquals(capture.Actor, statusPresentationActor) && ReferenceEquals(capture.ActualSource, personalInformationService) &&
        ReferenceEquals(capture.Navigation, selectedNavigationItem) && ReferenceEquals(capture.Companion, selectedCompanionItem) &&
        capture.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        capture.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
        capture.EditLoadGeneration == Interlocked.Read(ref calendarEditLoadGeneration) &&
        capture.RawInputIntent == CalendarEditor.UnfinishedRawInputIntent &&
        ReferenceEquals(capture.Session, calendarEditSession) && ReferenceEquals(capture.SeriesDeleteReview, calendarSeriesDeleteReview) &&
        ReferenceEquals(capture.RangeRequest, calendarRangeCurrent) && ReferenceEquals(capture.SourceSnapshot, calendarRangeCurrent?.SourceSnapshot) &&
        OwnsCalendarRangeSelection(capture.Selection) && capture.Editor == CalendarEditor.CaptureUnfinishedRawEditor();

    // Exact product CaptureImmutablePayload input for a future configured
    // Calendar participant. No checkpoint is written by this callback-free map.
    private CalendarUnfinishedWorkPayload CaptureCalendarUnfinishedPayload()
    {
        var observed = ObserveCalendarUnfinishedWork();
        var current = observed.Current;
        var attempt = calendarUnfinishedMutation;
        if (!OwnsCalendarUnfinishedCapture(current) || observed.LastMutation is { InputBeforeSubmission.PreparationCoherent: false })
            throw new InvalidDataException("The Calendar editor is still preparing or changed. Keep its original text.");
        var payload = CaptureCalendarUnfinishedPayload(current, observed.LastMutation);
        // The original bounded copy can refuse or encounter a reentrant borrowed
        // source. Neither may publish a stale current editor or newer result.
        if (!OwnsCalendarUnfinishedCapture(current) || !ReferenceEquals(attempt, calendarUnfinishedMutation) ||
            attempt?.Observe() != observed.LastMutation)
            throw new InvalidDataException("The Calendar observation changed during capture. Keep its original input and result.");
        return payload;
    }

    private CalendarUnfinishedWorkPayload CaptureCalendarUnfinishedPayload(
        CalendarUnfinishedOwnerCapture current, CalendarUnfinishedMutationFacts? originalFacts)
    {
        CalendarUnfinishedMutationAttempt? prior = calendarRecoveredMutationFacts;
        if (originalFacts is { } facts)
        {
            prior = new(MapCalendarUnfinishedEditor(facts.InputBeforeSubmission), MapCalendarUnfinishedSession(facts.OriginalSession)!,
                CalendarUnfinishedRequest.FromOriginal(facts.OriginalRequest), facts.InvocationAttempted, facts.ReturnedNormally,
                facts.AcknowledgedCleanupException is not null, facts.ReturnedResult is not null,
                CalendarUnfinishedWorkContract.CaptureReturned(facts.ReturnedResult), facts.AcknowledgementVerified,
                facts.RefusalVerified, facts.Completed, facts.CleanupAuditOrRefreshAttention,
                facts.OriginalEffectFailure is not null, facts.BoundaryOrPresentationFailure is not null,
                facts.AuditFailure is not null, facts.RefreshFailure is not null,
                facts.StatusNotificationFailure is not null, facts.FinalNotificationFailure is not null);
        }
        return CalendarUnfinishedWorkCodec.CaptureImmutablePayload(new(CalendarUnfinishedWorkContract.CurrentSchemaVersion,
            MapCalendarUnfinishedEditor(current), MapCalendarUnfinishedSession(current.Session),
            MapCalendarUnfinishedSession(current.SeriesDeleteReview), prior));
    }

    private static CalendarUnfinishedEditor MapCalendarUnfinishedEditor(CalendarUnfinishedOwnerCapture capture)
    {
        var raw = capture.Editor;
        return new(raw.Fields, raw.EventId, raw.Uid, raw.RecurrenceParentId, raw.RecurrenceOriginalStartsAt,
            new(raw.LoadedTemporalSource, raw.LoadedStartText, raw.LoadedEndText, raw.LoadedZoneText,
                raw.LoadedAllDay, raw.LoadedFloating, raw.TemporalLoadError),
            new(capture.SourceSnapshot?.Scope, capture.SourceSnapshot?.DatabaseEpoch, MapCalendarUnfinishedSelectedItem(capture.Selection.Event, capture.Selection.EventKey),
                MapCalendarUnfinishedSelectedItem(capture.Selection.Cancellation, capture.Selection.CancellationKey)),
            capture.WasLoading, capture.WasBusy, capture.WasHeld, capture.StatusText);
    }
    private static CalendarUnfinishedSelectedItem? MapCalendarUnfinishedSelectedItem(CalendarEventViewModel? item, string? key) =>
        item is null ? null : new(item.Id, key ?? throw new InvalidDataException("The Calendar selection has no captured key."),
            item.Event.SourceAccountId, item.OriginalRowObservation, item.DisplayTimeZone.Id);
    private static CalendarUnfinishedSession? MapCalendarUnfinishedSession(CalendarEditSession? source) =>
        source is null ? null : new(source.Intent, source.ProposedId, source.Source, source.Context,
            source.Original, source.ExpectedExistingChildId, source.Fields);

    private IObservedDocumentState<CalendarUnfinishedWorkPayload>? calendarRecoveryObservation;
    private IObservedDocumentState<CalendarUnfinishedWorkPayload>? calendarRecoveryBoundCheckpoint;
    private CalendarEditSession? calendarRecoveryBoundSession;
    private CalendarUnfinishedMutationAttempt? calendarRecoveredMutationFacts;
    private IAsyncDisposable? calendarRecoveryRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? calendarRecoveryRetainedSettlement;
    private Exception? calendarRecoveryStorageFailure;
    private bool calendarRecoveryBusy, calendarOrdinaryClosePreparing, calendarOrdinaryCloseConsumed, calendarPreStartupCleanOrdinaryClosePrepared;
    private bool calendarRecoveryRetirementDebt, calendarRecoveryWriteDebt;
    private CalendarUnfinishedOwnerCapture? calendarOrdinaryCloseCapture;
    private string calendarRecoveryStatus = "";

    public bool IsCalendarRecoveryConfigured => calendarUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public bool HasKeptCalendar => calendarRecoveryObservation?.Record.State == VersionedDocumentState.Active;
    public string CalendarRecoveryStatus => calendarRecoveryStatus;
    private bool HasUnsettledCalendarRecovery => calendarRecoveryStorageFailure is not null || calendarRecoveryRetainedOperation is not null;
    private bool IsCalendarRecoveryActor => !disposed && IsStartupComplete &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && statusPresentationActor?.IsHeadless != true &&
        statusPresentationActor is not { IsCurrentActor: false } &&
        !calendarEditMutationOwnershipClosed;

    private bool CanAdmitPreStartupCleanCalendarOrdinaryClose =>
        !IsStartupComplete && !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() && statusPresentationActor?.IsHeadless != true &&
        statusPresentationActor is not { IsCurrentActor: false } &&
        !calendarEditMutationOwnershipClosed &&
        !calendarOrdinaryClosePreparing && !calendarRecoveryBusy &&
        !calendarMutationBusy && !calendarEditLoading &&
        !HasUnsettledCalendarRecovery && !calendarRecoveryRetirementDebt &&
        calendarEditSession is null &&
        calendarUnfinishedMutation is not { Completed: false } &&
        calendarAutomaticReader is null &&
        !CalendarInputHasCaptureDebt &&
        calendarAcknowledgedResultReport is not { PublicationReturned: false };
    public bool CanCheckKeptCalendar => IsCalendarRecoveryActor && IsCalendarWorkspaceVisible &&
        !calendarRecoveryBusy && !calendarMutationBusy && !calendarEditLoading &&
        !calendarOrdinaryClosePreparing && !CalendarInputHasCaptureDebt && IsCalendarRecoveryConfigured && !HasUnsettledCalendarRecovery;
    public bool CanKeepCalendar => CanCheckKeptCalendar &&
        (calendarEditSession is not null || HasPendingCalendarAcknowledgedResultReport) &&
        calendarUnfinishedPreparationDepth == 0 && calendarUnfinishedPreparationCoherent && CalendarEditor.IsUnfinishedRawCaptureCoherent;
    public bool CanResumeKeptCalendar => CanCheckKeptCalendar && !HasPendingCalendarAcknowledgedResultReport && !HasLiveCalendarAcknowledgedCleanupDebt && calendarEditSession is null &&
        !calendarAutomaticRawOnlyHeld && !HasCalendarUnresolvedRawWithoutSession;
    public bool CanDiscardKeptCalendar => CanResumeKeptCalendar && HasKeptCalendar;

    private async Task<TResult> RunCalendarRecoveryOperationAsync<TResult>(IOriginalDocumentOperation<TResult> operation,
        ProfileDocumentMutationOwnership.MutationSettlement? originalSettlement = null)
        where TResult : class
    {
        // Retain the SAME Core receiver and original settlement before producer
        // admission. The sole shared App helper owns Start/Dispose/enrollment.
        calendarRecoveryRetainedOperation = operation;
        var settlement = originalSettlement ?? new ProfileDocumentMutationOwnership.MutationSettlement();
        calendarRecoveryRetainedSettlement = settlement;
        try
        {
            var outcome = await ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                calendarUnfinishedWorkService, operation, settlement);
            calendarRecoveryRetainedOperation = null; calendarRecoveryRetainedSettlement = null;
            return outcome;
        }
        catch (Exception error)
        {
            calendarRecoveryStorageFailure = error; // Preserve real body/close facts.
            throw;
        }
    }

    private Task StartCalendarRecoveryAction(Func<Func<bool>, CalendarAutomaticManualCompletion, Task> action, bool allowClose = false)
    {
        return StartCalendarAutomaticManualOwned(async completion =>
        {
            if (!IsCalendarRecoveryActor || !IsCalendarRecoveryConfigured || calendarRecoveryBusy || HasUnsettledCalendarRecovery ||
                calendarMutationBusy || calendarEditLoading || !allowClose && calendarOrdinaryClosePreparing) return;
            var capture = CaptureCalendarUnfinishedInput();
            if (!OwnsCalendarUnfinishedCapture(capture) || calendarUnfinishedMutation is { Completed: false }) return;
            var service = calendarUnfinishedWorkService;
            var mutation = calendarUnfinishedMutation;
            calendarAutomaticManualAction = completion; // SAME admitted manual owner before its first callout.
            completion.BusyEntered = true;
            calendarRecoveryBusy = true;
            bool Current() => IsCalendarRecoveryActor && service?.IsConfiguredForCurrentProfile == true &&
                !HasUnsettledCalendarRecovery && ReferenceEquals(service, calendarUnfinishedWorkService) && calendarRecoveryBusy &&
                ReferenceEquals(mutation, calendarUnfinishedMutation) && OwnsCalendarUnfinishedCapture(capture);
            Exception? first = null;
            try { NotifyCalendarRecoveryChanged(); if (Current()) await action(Current, completion); }
            catch (Exception error)
            {
                first = error;
                if (Current()) calendarRecoveryStatus = CalendarRecoveryText("held");
            }
            finally
            {
                completion.BusyReturned = true;
                calendarRecoveryBusy = false;
                if (IsCalendarRecoveryActor)
                    try { NotifyCalendarRecoveryChanged(); } catch (Exception error) { first ??= error; }
                if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
            }
        });
    }

    private string CalendarRecoveryText(string name) => ShellLocalization["calendar.recovery." + name].Text;
    private void NotifyCalendarRecoveryChanged() => NotifyCalendarMutationChanged();

    private async Task<IObservedDocumentState<CalendarUnfinishedWorkPayload>?> ReadCalendarCheckpointAsync(Func<bool> current)
    {
        if (!current() || calendarUnfinishedWorkService is not { } service) return null;
        var outcome = await RunCalendarRecoveryOperationAsync(service.Store.ReserveRead());
        if (!current()) return null;
        if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
        { calendarRecoveryStatus = CalendarRecoveryText("held"); return null; }
        calendarRecoveryObservation = observed;
        calendarRecoveryStatus = CalendarRecoveryText(observed.Record.State == VersionedDocumentState.Active ? "found" : "empty");
        return observed;
    }

    [RelayCommand(CanExecute = nameof(CanCheckKeptCalendar))]
    private Task CheckKeptCalendarAsync()
    {
        if (!CanCheckKeptCalendar) return Task.CompletedTask;
        return StartCalendarRecoveryAction(async (current, completion) =>
            { _ = await ReadCalendarCheckpointAsync(current); });
    }

    [RelayCommand(CanExecute = nameof(CanKeepCalendar))]
    private Task KeepCalendarAsync()
    {
        if (!CanKeepCalendar || HasPendingCalendarAcknowledgedResultReport &&
            calendarAcknowledgedResultReport is not { PublicationReturned: true }) return Task.CompletedTask;
        return KeepCalendarInputAsync(CaptureCalendarUnfinishedInput());
    }

    private Task KeepCalendarInputAsync(CalendarUnfinishedOwnerCapture capture, bool allowClose = false)
    {
        if (!OwnsCalendarUnfinishedCapture(capture) || calendarUnfinishedMutation is { Completed: false }) return Task.CompletedTask;
        var originalOffer = calendarAutomaticAcceptedOffer;
        var originalVersion = originalOffer?.OfferVersion;
        var originalReport = calendarAcknowledgedResultReport is { } report && IsCurrentCalendarAcknowledgedResultReport(report)
            ? report : null;
        CalendarUnfinishedWorkPayload payload;
        try
        {
            // Session-null acknowledged reports are inert held DATA, not a
            // resurrected edit session or permission to repeat the event.
            payload = originalReport is null ? CaptureCalendarUnfinishedPayload() :
                CaptureCalendarUnfinishedPayload(capture with { WasHeld = true }, originalReport.Facts);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        {
            calendarRecoveryStatus = CalendarRecoveryText("unsupported");
            NotifyCalendarRecoveryChanged(); return Task.CompletedTask;
        }
        if (!OwnsCalendarUnfinishedCapture(capture)) return Task.CompletedTask;
        return StartCalendarRecoveryAction(async (current, completion) =>
        {
            var prepared = await PrepareCalendarCheckpointAsync(capture, current);
            if (prepared is null) return;
            var outcome = await PublishCalendarCheckpointAsync(prepared, payload, completion);
            if (completion.Conditional is { } original) { original.Outcome = outcome; original.FullReturned = true; }
            BindCalendarCheckpointPublication(capture, prepared, outcome, current, originalOffer, originalVersion, originalReport, completion);
        }, allowClose);
    }

    // Product preparation retains the exact source and issued expected object.
    // It grants no edit/provider/native authority and contains no scheduler.
    private sealed record CalendarCheckpointPreparation(CalendarUnfinishedWorkService Service,
        IObservedDocumentState<CalendarUnfinishedWorkPayload> Expected, string RecordIdentity,
        CalendarAutomaticPreparation? AutomaticOriginal = null);

    private async Task<CalendarCheckpointPreparation?> PrepareCalendarCheckpointAsync(
        CalendarUnfinishedOwnerCapture capture, Func<bool> current)
    {
        if (!current() || !OwnsCalendarUnfinishedCapture(capture)) return null;
        var expected = calendarRecoveryObservation ?? await ReadCalendarCheckpointAsync(current);
        if (!current() || !OwnsCalendarUnfinishedCapture(capture) || expected is null ||
            calendarUnfinishedWorkService is not { } service) return null;
        if (expected.Record.State == VersionedDocumentState.Active &&
            !ReferenceEquals(expected, calendarRecoveryBoundCheckpoint))
        { calendarRecoveryStatus = CalendarRecoveryText("other"); return null; }
        var identity = expected.Record.State == VersionedDocumentState.Active
            ? expected.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
        return new(service, expected, identity);
    }

    private Task<DocumentChangeOutcome<CalendarUnfinishedWorkPayload>> PublishCalendarCheckpointAsync(
        CalendarCheckpointPreparation prepared, CalendarUnfinishedWorkPayload payload, CalendarAutomaticManualCompletion completion)
    {
        calendarRecoveryWriteDebt = true; // before actual reservation/producer.
        var receiver = prepared.Service.Store.ReserveReplace(prepared.Expected, prepared.RecordIdentity, payload);
        var settlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        var original = RetainCalendarManualConditional(completion, receiver, settlement);
        var actual = RunCalendarRecoveryOperationAsync(receiver, settlement); original.ActualTask = actual;
        return actual; // Preserve the original returned ProfileDocument sequence Task.
    }

    private static IObservedDocumentState<CalendarUnfinishedWorkPayload>? ObserveCalendarCheckpointPublication(
        CalendarCheckpointPreparation prepared, DocumentChangeOutcome<CalendarUnfinishedWorkPayload> outcome) =>
        outcome.Disposition == DocumentChangeDisposition.ReplacedVerified &&
        ReferenceEquals(outcome.MatchedOriginal, prepared.Expected) &&
        outcome.PublishedAndVerified is { Record.State: VersionedDocumentState.Active } published
            ? published : null;

    private void BindCalendarCheckpointPublication(CalendarUnfinishedOwnerCapture capture,
        CalendarCheckpointPreparation prepared, DocumentChangeOutcome<CalendarUnfinishedWorkPayload> outcome,
        Func<bool> current, CalendarAutomaticCheckpointCapture? originalOffer, long? originalVersion,
        CalendarAcknowledgedResultReport? originalReport, CalendarAutomaticManualCompletion completion)
    {
        if (!current() || !OwnsCalendarUnfinishedCapture(capture)) return;
        var published = ObserveCalendarCheckpointPublication(prepared, outcome);
        if (published is null)
        { calendarRecoveryStatus = CalendarRecoveryText("changed"); return; }
        calendarRecoveryObservation = calendarRecoveryBoundCheckpoint = published;
        calendarRecoveryBoundSession = capture.Session;
        calendarRecoveryWriteDebt = false; // same captured input and genuine verified publication above.
        calendarRecoveryStatus = CalendarRecoveryText("kept");
        BindCalendarAcknowledgedResultProtection(originalReport, published);
        ResolveCalendarManualKeep(capture, published, originalOffer, originalVersion);
        if (originalOffer is { MemoryResolved: true } && ReferenceEquals(originalOffer, completion.Preparation?.Capture))
            RecordCalendarPreparationPolicy(completion, CalendarAutomaticManualPolicyKind.ProtectedInput,
                completion.Input, capture, published);
    }

    private static bool SameCalendarRecoveryGuard(CalendarMutationGuard left, CalendarMutationGuard right) =>
        left.Root == right.Root && left.DirectChildren.SequenceEqual(right.DirectChildren);

    private async Task<CalendarMutationContext?> ReadFreshCalendarRecoveryFamilyAsync(CalendarUnfinishedSession session,
        Func<bool> current)
    {
        if (session.Family is not { } old || session.Source is not { } selected ||
            string.IsNullOrEmpty(old.DatabaseEpoch)) return null;
        var result = await personalInformationService.ReadLocalCalendarMutationContextAsync(old.SelectedEventId,
            CalendarEditReadLimits, CancellationToken.None);
        if (!current() || result is not { Status: CalendarMutationContextStatus.Complete, Failure: null, Context: { } borrowed }) return null;
        var fresh = CaptureCalendarEditContext(borrowed, old.SelectedEventId);
        return fresh.DatabaseEpoch == old.DatabaseEpoch && SameCalendarRecoveryGuard(fresh.Guard, old.Guard) ? fresh : null;
    }

    [RelayCommand(CanExecute = nameof(CanResumeKeptCalendar))]
    private Task ResumeKeptCalendarAsync()
    {
        if (!CanResumeKeptCalendar) return Task.CompletedTask;
        return StartCalendarRecoveryAction(async (current, completion) =>
        {
            var observed = await ReadCalendarCheckpointAsync(current);
            if (!current() || observed?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } borrowed }) return;
            var payload = CalendarUnfinishedWorkCodec.CaptureImmutablePayload(borrowed);
            if (payload.Session is null && payload.Editor.WasHeld && payload.SeriesDeleteReview is null)
            {
                if (!current()) return;
                BeginCalendarUnfinishedPreparation(); var rawCompleted = false;
                try
                {
                    calendarEditLoadGeneration++;
                    var rawIntent = CalendarEditor.RestoreUnfinishedRawEditor(payload.Editor);
                    calendarEditSession = null; calendarSeriesDeleteReview = null;
                    calendarSubmittedMutation = null; calendarAcknowledgedMutation = null;
                    calendarUnfinishedMutation = null; calendarRecoveredMutationFacts = payload.PriorMutation;
                    calendarAutomaticRawOnlyHeld = true; calendarMutationHeld = true;
                    if (payload.PriorMutation is { AcknowledgementVerified: true, LocalApplyFinallyReached: true } historicalResult &&
                        CalendarEditor.UnfinishedRawReceived is { } restoredReportInput)
                    {
                        var report = new CalendarAcknowledgedResultReport(restoredReportInput, null, null, historicalResult,
                            this, CalendarEditor, localStore, calendarUnfinishedWorkService, statusPresentationActor, personalInformationService, observed);
                        report.PublicationReturned = true;
                        calendarAcknowledgedResultReport = report;
                    }
                    calendarMutationStatus = payload.Editor.StatusText;
                    calendarRecoveryObservation = calendarRecoveryBoundCheckpoint = observed;
                    calendarRecoveryBoundSession = null;
                    calendarRecoveryStatus = CalendarRecoveryText("resumed-held");
                    var rawCapture = CaptureCalendarUnfinishedInput();
                    bool OwnsRestored() => OwnsCalendarOrdinaryCapture(rawCapture) &&
                        CalendarEditor.UnfinishedRawInputIntent == rawIntent && calendarAutomaticRawOnlyHeld;
                    CalendarEditor.NotifyUnfinishedRawEditorRestored(OwnsRestored);
                    if (OwnsRestored()) { NotifyCalendarMutationChanged(OwnsRestored); rawCompleted = OwnsRestored(); }
                }
                finally { EndCalendarUnfinishedPreparation(rawCompleted); }
                // Historical data has no session/ID/family or Save permission.
                return;
            }
            if (payload.Session is not { } retained || payload.SeriesDeleteReview is not null ||
                payload.Editor.WasLoading || payload.Editor.WasBusy ||
                payload.PriorMutation is { LocalApplyFinallyReached: false })
            { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
            CalendarMutationContext? fresh = null;
            var holdMutation = payload.Editor.WasHeld;
            if (retained.Intent == CalendarEditIntent.NewRoot)
            {
                if (retained.Source is not null || retained.Family is not null || retained.OriginalSlot is not null ||
                    retained.ExpectedExistingChildId is not null || payload.Editor.RawEventId.Length != 0)
                { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                var epoch = payload.Editor.Selection.ObservedDatabaseEpoch;
                if (string.IsNullOrEmpty(epoch)) { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                var result = await personalInformationService.ReadCalendarOccurrenceSourcesAsync(
                    new(CalendarOccurrenceAccountScope.SelectedAccounts, [], true), CalendarEditReadLimits, CancellationToken.None);
                if (!current() || result is not { Status: CalendarSourceReadStatus.Complete, Failure: null, Snapshot: { } source } ||
                    source.DatabaseEpoch != epoch)
                { if (current()) calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                // Existing ID is never a creation ACK. Retain the raw editor as
                // held rather than adopting the occupant or replaying New.
                if (source.Events is null || result.RowsExamined < 0 || source.Events.Count != result.RowsExamined ||
                    source.Events.Count > CalendarEditReadLimits.MaximumRows || source.Scope is null ||
                    source.Scope.AccountScope != CalendarOccurrenceAccountScope.SelectedAccounts ||
                    !source.Scope.IncludeLocal || source.Scope.AccountIds is null || source.Scope.AccountIds.Count != 0)
                { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                var count = source.Events.Count;
                for (var index = 0; index < count; index++)
                {
                    var item = source.Events[index];
                    if (item is null || item.SourceAccountId is not null)
                    { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                    holdMutation |= item.Id == retained.ProposedId;
                }
                if (!current() || source.Events.Count != count) return;
                holdMutation |= payload.PriorMutation is { InvocationAttempted: true };
            }
            else
            {
                fresh = await ReadFreshCalendarRecoveryFamilyAsync(retained, current);
                if (!current()) return;
                if (fresh is null) { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
                holdMutation |= payload.PriorMutation is { InvocationAttempted: true, RefusalVerified: false };
            }
            if (!current()) return;
            // A proposed occurrence exception is not an existing child. Its
            // historical derived source is retained only after the SAME fresh
            // family guard/epoch verified; it does not adopt a new occupant.
            var freshSource = fresh is null ? null : retained.Intent == CalendarEditIntent.Occurrence &&
                retained.ExpectedExistingChildId is null ? retained.Source :
                retained.Source?.Id == fresh.RootEvent.Id ? fresh.RootEvent :
                fresh.DirectChildren.SingleOrDefault(item => item.Id == retained.Source?.Id);
            if (retained.Intent != CalendarEditIntent.NewRoot && freshSource is null)
            { calendarRecoveryStatus = CalendarRecoveryText("original-held"); return; }
            var session = new CalendarEditSession(Guid.NewGuid(), retained.Intent, retained.ProposedId,
                freshSource, fresh, retained.OriginalSlot, retained.ExpectedExistingChildId, retained.BaselineFields);
            // One callback-free domain publication. Historical facts are not
            // reconstructed Tasks, Exceptions, ACKs or mutable saved events.
            calendarEditLoadGeneration++;
            var restoredInputIntent = CalendarEditor.RestoreUnfinishedRawEditor(payload.Editor);
            calendarEditSession = session; calendarSeriesDeleteReview = null;
            calendarSubmittedMutation = null; calendarAcknowledgedMutation = null;
            calendarUnfinishedMutation = null; calendarRecoveredMutationFacts = payload.PriorMutation;
            calendarMutationHeld = holdMutation; calendarMutationStatus = payload.Editor.StatusText;
            calendarRecoveryObservation = calendarRecoveryBoundCheckpoint = observed;
            calendarRecoveryBoundSession = session;
            calendarRecoveryStatus = CalendarRecoveryText(holdMutation ? "resumed-held" : "resumed");
            var restored = CaptureCalendarUnfinishedInput();
            if (restored.RawInputIntent != restoredInputIntent) return;
            CalendarEditor.NotifyUnfinishedRawEditorRestored(() => OwnsCalendarUnfinishedCapture(restored));
            if (OwnsCalendarUnfinishedCapture(restored))
            {
                NotifyCalendarMutationChanged(() => OwnsCalendarUnfinishedCapture(restored));
                if (OwnsCalendarUnfinishedCapture(restored)) OnCalendarUnfinishedRawPublished();
            }
        });
    }

    private async Task<bool> RetireCalendarCheckpointAsync(IObservedDocumentState<CalendarUnfinishedWorkPayload> expected,
        Func<bool> current, CalendarAutomaticManualCompletion? completion = null)
    {
        if (!current() || HasUnsettledCalendarRecovery || calendarUnfinishedWorkService is not { } service) return false;
        calendarRecoveryRetirementDebt = true; // actual retirement attempt retained even if currentness is revoked after its return.
        var receiver = service.Store.ReserveRetire(expected);
        var settlement = new ProfileDocumentMutationOwnership.MutationSettlement();
        var original = completion is null ? null : RetainCalendarManualConditional(completion, receiver, settlement);
        var actual = RunCalendarRecoveryOperationAsync(receiver, settlement);
        if (original is not null) original.ActualTask = actual;
        DocumentChangeOutcome<CalendarUnfinishedWorkPayload> outcome;
        try
        {
            outcome = await actual;
            if (original is not null) { original.Outcome = outcome; original.FullReturned = true; }
        }
        catch (Exception error) { if (original is not null) original.FirstFailure ??= error; throw; }
        if (!current()) return false;
        var verified = (outcome.Disposition is DocumentChangeDisposition.RetiredVerified or DocumentChangeDisposition.AlreadyRetiredVerified) &&
            ReferenceEquals(outcome.MatchedOriginal, expected) &&
            outcome.PublishedAndVerified is { Record.State: VersionedDocumentState.Retired };
        if (!verified) { calendarRecoveryRetirementDebt = true; calendarRecoveryStatus = CalendarRecoveryText("changed"); return false; }
        calendarRecoveryObservation = outcome.PublishedAndVerified;
        calendarRecoveryBoundCheckpoint = null; calendarRecoveryBoundSession = null;
        calendarRecoveryRetirementDebt = false; calendarRecoveryWriteDebt = false;
        calendarRecoveryStatus = CalendarRecoveryText("retired");
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanDiscardKeptCalendar))]
    private Task DiscardKeptCalendarAsync()
    {
        if (!CanDiscardKeptCalendar) return Task.CompletedTask;
        return StartCalendarRecoveryAction(async (current, completion) =>
        {
            var expected = await ReadCalendarCheckpointAsync(current);
            if (current() && expected?.Record.State == VersionedDocumentState.Active &&
                await RetireCalendarCheckpointAsync(expected, current, completion) && current() &&
                completion.Conditional?.Outcome is { } actualResult)
                RecordCalendarPreparationPolicy(completion, CalendarAutomaticManualPolicyKind.RemovedBlockingDocument,
                    completion.Input, expected, actualResult);
        });
    }

    private bool IsExactCalendarInputKept(CalendarUnfinishedOwnerCapture capture)
    {
        if (!OwnsCalendarUnfinishedCapture(capture) || HasUnsettledCalendarRecovery || calendarRecoveryWriteDebt || calendarRecoveryBusy ||
            calendarRecoveryBoundCheckpoint?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } kept } ||
            !ReferenceEquals(calendarRecoveryObservation, calendarRecoveryBoundCheckpoint) ||
            !ReferenceEquals(capture.Session, calendarRecoveryBoundSession)) return false;
        byte[]? actual = null, expected = null;
        try
        {
            actual = CalendarUnfinishedWorkCodec.Encode(CaptureCalendarUnfinishedPayload());
            expected = CalendarUnfinishedWorkCodec.Encode(kept);
            return actual.AsSpan().SequenceEqual(expected) && OwnsCalendarUnfinishedCapture(capture);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return false; }
        finally { if (actual is not null) Array.Clear(actual); if (expected is not null) Array.Clear(expected); }
    }

    internal async Task<bool> PrepareCalendarOrdinaryDesktopCloseAsync()
    {
        if (CanAdmitPreStartupCleanCalendarOrdinaryClose)
        {
            calendarPreStartupCleanOrdinaryClosePrepared = true;
            calendarOrdinaryClosePreparing = true;
            calendarOrdinaryCloseConsumed = false;
            return true;
        }
        if (calendarAcknowledgedResultReport is { PublicationReturned: false })
        { ReportCalendarOrdinaryDesktopCloseHeld(); return false; }
        if (!IsCalendarRecoveryActor || calendarOrdinaryClosePreparing || calendarRecoveryBusy ||
            calendarMutationBusy || calendarEditLoading || HasUnsettledCalendarRecovery || calendarRecoveryRetirementDebt ||
            calendarUnfinishedMutation is { Completed: false } || CalendarInputHasCaptureDebt)
        { ReportCalendarOrdinaryDesktopCloseHeld(); return false; }
        var close = BeginCalendarAutomaticCheckpointBeforeBackgroundCut(actualBackgroundClose: false)!;
        calendarOrdinaryClosePreparing = true; calendarOrdinaryCloseConsumed = false;
        var ready = false; Exception? first = null;
        try
        {
            // Actual pre-cut T, reader and receipt holder precede disable notices.
            // Raw setters remain accepting until the final pure consume below;
            // a delayed value receives its own exact frame and revokes this proof.
            NotifyCalendarMutationChanged(() => IsCalendarRecoveryActor && ReferenceEquals(calendarAutomaticClose, close));
            if (!IsCalendarRecoveryActor || !ReferenceEquals(calendarAutomaticClose, close) || !OwnsCalendarFinalLineage(close)) return false;
            RetainCalendarAutomaticOffer();
            if (calendarAutomaticReader is { FullTask: { } previous }) await previous;
            if (!IsCalendarRecoveryActor || !ReferenceEquals(calendarAutomaticClose, close) || !OwnsCalendarFinalLineage(close)) return false;
            var input = CalendarEditor.UnfinishedRawReceived;
            if (input is null || CalendarInputHasCaptureDebt) return ReportCalendarAutomaticCloseHeld(close);
            if (!IsCleanCalendarAutomaticInput(input) && !IsExactCalendarAutomaticInputKept(input))
            {
                if (calendarAutomaticCaptureFailure is not null || !IsCalendarRecoveryConfigured || HasUnresolvedCalendarAutomaticPreparation)
                    return ReportCalendarAutomaticCloseHeld(close);
                // Original independently retained reader and actual typed parent;
                // ordinary close preparation may drive before the permanent cut.
                var reader = new CalendarAutomaticCheckpointReader { Predecessor = calendarAutomaticReader };
                calendarAutomaticReader = reader; StartCalendarAutomaticReaderOwned(reader, null);
                ReleaseCalendarReaderStart(reader);
                await reader.FullTask!;
            }
            if (!IsCalendarRecoveryActor || !OwnsCalendarFinalLineage(close) || !ReferenceEquals(input, CalendarEditor.UnfinishedRawReceived) ||
                !(IsCleanCalendarAutomaticInput(input) || IsExactCalendarAutomaticInputKept(input)))
                return ReportCalendarAutomaticCloseHeld(close);
            close.PreparedInput = input; close.PreparedOffer = calendarAutomaticAcceptedOffer;
            calendarOrdinaryCloseCapture = CaptureCalendarUnfinishedInput();
            ready = true; return true;
        }
        catch (Exception error) { close.PreflightFailure ??= error; first = error; throw; }
        finally
        {
            if (!ready)
                try { ReleaseCalendarOrdinaryDesktopClose(); }
                catch (Exception later) { close.ReleaseFailure ??= later; if (first is null) throw; }
        }
    }

    internal void ReportCalendarOrdinaryDesktopCloseHeld()
    {
        if (!IsCalendarRecoveryActor) return;
        _ = ReportCalendarAutomaticCloseHeld(calendarAutomaticClose);
    }

    private bool ReportCalendarAutomaticCloseHeld(CalendarAutomaticCheckpointClose? close)
    {
        var input = CalendarEditor.UnfinishedRawReceived;
        var source = personalInformationService;
        var actor = statusPresentationActor;
        var intent = CalendarEditor.UnfinishedRawInputIntent;
        var expectedStatus = unchecked(Interlocked.Read(ref forwardStatusAssignmentVersion) + 1);
        bool Owns() => IsCalendarRecoveryActor && ReferenceEquals(calendarAutomaticClose, close) &&
            ReferenceEquals(input, CalendarEditor.UnfinishedRawReceived) && intent == CalendarEditor.UnfinishedRawInputIntent &&
            ReferenceEquals(source, personalInformationService) && ReferenceEquals(actor, statusPresentationActor);
        if (!Owns()) return false;
        calendarRecoveryStatus = CalendarRecoveryText("held");
        Exception? first = null;
        try { NotifyCalendarMutationChanged(Owns); }
        catch (Exception error) { first = error; }
        try
        {
            if (Owns()) SetStatusText(CalendarRecoveryText("held"), assignment => assignment == expectedStatus && Owns());
        }
        catch (Exception error)
        { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        return false;
    }

    internal bool TryConsumeCalendarOrdinaryDesktopClose()
    {
        if (calendarPreStartupCleanOrdinaryClosePrepared)
        {
            if (IsStartupComplete || disposed ||
                Volatile.Read(ref startupShutdownRequested) || Volatile.Read(ref backgroundOwnedWorkClosed) ||
                !Avalonia.Threading.Dispatcher.UIThread.CheckAccess() ||
                statusPresentationActor?.IsHeadless == true || statusPresentationActor is { IsCurrentActor: false } ||
                calendarEditMutationOwnershipClosed ||
                !calendarOrdinaryClosePreparing || calendarOrdinaryCloseConsumed ||
                calendarEditSession is not null || calendarMutationBusy || calendarEditLoading ||
                calendarRecoveryBusy || HasUnsettledCalendarRecovery || calendarRecoveryRetirementDebt ||
                calendarUnfinishedMutation is { Completed: false } || calendarAutomaticReader is not null ||
                CalendarInputHasCaptureDebt || calendarAcknowledgedResultReport is { PublicationReturned: false })
                return false;
            CalendarEditor.SealUnfinishedRawInput();
            calendarOrdinaryCloseConsumed = true;
            return true;
        }
        // Callback-free final admission cut adjacent to the actual App commit.
        // An ENTERED later setter explicitly refuses before accepting its offer.
        if (!IsCalendarRecoveryActor || !calendarOrdinaryClosePreparing || calendarOrdinaryCloseConsumed ||
            calendarMutationBusy || calendarEditLoading || calendarRecoveryBusy || HasUnsettledCalendarRecovery ||
            calendarRecoveryRetirementDebt || CalendarInputHasCaptureDebt || calendarAutomaticClose is not { Released: false } close ||
            !OwnsCalendarFinalLineage(close) ||
            close.PreparedInput is not { } input || !ReferenceEquals(input, CalendarEditor.UnfinishedRawReceived) ||
            calendarOrdinaryCloseCapture is not { } capture || !OwnsCalendarOrdinaryCapture(capture) ||
            !(IsCleanCalendarAutomaticInput(input) || IsExactCalendarAutomaticInputKept(input))) return false;
        close.SealedInput = input;
        CalendarEditor.SealUnfinishedRawInput();
        calendarOrdinaryCloseConsumed = true;
        return true;
    }
    internal void ReleaseCalendarOrdinaryDesktopClose()
    {
        if (calendarPreStartupCleanOrdinaryClosePrepared)
        {
            calendarPreStartupCleanOrdinaryClosePrepared = false;
            calendarOrdinaryClosePreparing = false;
            calendarOrdinaryCloseConsumed = false;
            CalendarEditor.ReleaseUnfinishedRawInputSeal();
            return;
        }
        var close = calendarAutomaticClose;
        var originalActor = statusPresentationActor;
        if (close?.Committed == true) return; // The actual global cut is permanent.
        CalendarEditor.ReleaseUnfinishedRawInputSeal();
        calendarOrdinaryClosePreparing = false; calendarOrdinaryCloseConsumed = false; calendarOrdinaryCloseCapture = null;
        if (close is { Released: false })
        {
            close.Released = true;
            ReleaseCalendarCloseDrive(close); // Actual preadmitted reader supplies its no-body decision.
        }
        if (IsCalendarRecoveryActor)
            try { NotifyCalendarMutationChanged(); }
            catch (Exception error) { if (close is not null) close.ReleaseFailure ??= error; throw; }
        if (IsCalendarRecoveryActor && ReferenceEquals(originalActor, statusPresentationActor) &&
            !calendarAutomaticProductionClosed) OnCalendarUnfinishedRawPublished();
    }

    private long calendarEditLoadGeneration;
    private bool calendarEditLoading, calendarMutationBusy, calendarMutationHeld;
    private string calendarMutationStatus = "Selection is a preview. Choose New or Edit / review to prepare a local change.";
    private static CalendarSourceReadLimits CalendarEditReadLimits => CalendarSourceReadLimits.Default with { MaximumRows = 4096 };

    public string CalendarMutationStatus => calendarMutationStatus;
    public bool CanStartCalendarEdit => AllowsAppEffect(TapalAppEffect.PersonalInformation) && !HasPendingCalendarAcknowledgedResultReport && !HasLiveCalendarAcknowledgedCleanupDebt && !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarEditLoading && !calendarMutationBusy && !calendarAutomaticRawOnlyHeld && !HasCalendarUnresolvedRawWithoutSession && calendarEditSession is null;
    public bool CanEditSelectedCalendarEvent => CanStartCalendarEdit && SelectedCalendarEvent?.Event.SourceAccountId is null && SelectedCalendarEvent is not null;
    public bool CanEditSelectedCalendarSeries => CanEditSelectedCalendarEvent && SelectedCalendarEvent?.IsSeriesMember == true;
    public bool CanReviewCalendarCancellation => CanStartCalendarEdit && SelectedCalendarCancelledOccurrence?.Event.SourceAccountId is null && SelectedCalendarCancelledOccurrence is not null;
    public bool CanDiscardCalendarEdit => !HasPendingCalendarAcknowledgedResultReport && !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarEditLoading && !calendarMutationBusy &&
        (calendarEditSession is not null || calendarAutomaticRawOnlyHeld || HasCalendarUnresolvedRawWithoutSession);
    public bool CanEditCalendarFields => AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && !calendarOrdinaryClosePreparing &&
        !calendarOrdinaryCloseConsumed && !Volatile.Read(ref backgroundOwnedWorkClosed) && !calendarAutomaticRawOnlyHeld &&
        !calendarEditLoading && !calendarMutationBusy && !calendarMutationHeld &&
        calendarSeriesDeleteReview is null && calendarEditSession is { Intent: not CalendarEditIntent.Restore };
    public bool CanSaveCalendarEdit => !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && CanEditCalendarFields &&
        CalendarEditor.UnfinishedRawReceived is { TranslationReturned: true } && !CalendarInputHasCaptureDebt &&
        calendarUnfinishedPreparationCoherent && CalendarEditor.IsUnfinishedRawCaptureCoherent &&
        string.IsNullOrEmpty(CalendarEditor.TemporalLoadError);
    public bool CanDeleteCalendarEdit => AllowsAppEffect(TapalAppEffect.PersonalInformation) && !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarEditLoading && !calendarMutationBusy && !calendarMutationHeld &&
        calendarSeriesDeleteReview is null && calendarEditSession is { Context: not null, Intent: CalendarEditIntent.ReplaceRow or CalendarEditIntent.Occurrence };
    public bool CanEditCalendarTimeZone => CanEditCalendarFields && CalendarEditor.CanEditTimeZone;
    public string CalendarEditHeading => calendarEditSession?.Intent switch
    {
        CalendarEditIntent.NewRoot => ShellLocalization["calendar.editor.heading.new"].Text,
        CalendarEditIntent.Occurrence => ShellLocalization["calendar.editor.heading.occurrence"].Text,
        CalendarEditIntent.Series => ShellLocalization["calendar.editor.heading.series"].Text,
        CalendarEditIntent.Restore => ShellLocalization["calendar.editor.heading.restore"].Text,
        CalendarEditIntent.ReplaceRow => ShellLocalization["calendar.editor.heading.event"].Text,
        _ => ShellLocalization["calendar.editor.heading.preview"].Text
    };
    public bool CanRestoreCalendarEdit => !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarEditLoading && !calendarMutationBusy && !calendarMutationHeld &&
        calendarSeriesDeleteReview is null && calendarEditSession is { Intent: CalendarEditIntent.Restore };
    public bool CanReviewCalendarSeriesDelete => !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarEditLoading && !calendarMutationBusy && !calendarMutationHeld &&
        calendarSeriesDeleteReview is null && calendarEditSession is { Intent: CalendarEditIntent.Series, Context: not null };
    public bool IsCalendarSeriesDeleteReviewOpen => calendarSeriesDeleteReview is not null;
    public bool CanConfirmCalendarSeriesDelete => !disposed && !calendarRecoveryBusy && !calendarOrdinaryClosePreparing && !calendarMutationBusy && !calendarEditLoading && !calendarMutationHeld &&
        calendarSeriesDeleteReview is { } review && ReferenceEquals(review, calendarEditSession);
    public string CalendarSeriesDeleteDetail => calendarSeriesDeleteReview?.Context is { } context
        ? $"Delete the captured local series ‘{context.RootEvent.Summary}’ and its {context.DirectChildren.Count} stored exception(s)? Newer changes will stop this request. Provider calendars are not changed."
        : string.Empty;
    public string CalendarDeleteActionLabel => ShellLocalization[
        calendarEditSession?.Intent == CalendarEditIntent.Occurrence
            ? "calendar.editor.delete-occurrence" : "calendar.editor.delete-event"].Text;

    [RelayCommand(CanExecute = nameof(CanStartCalendarEdit))]
    private void NewCalendarEvent()
    {
        if (!CanStartCalendarEdit) return;
        calendarEditLoadGeneration++;
        PrepareNewCalendarEvent(DateTimeOffset.UtcNow.AddHours(1));
    }

    private CalendarEditSession? PrepareNewCalendarEvent(DateTimeOffset startsAt, DateOnly? date = null,
        TimeZoneInfo? context = null, Func<CalendarEditSession?, bool>? continuation = null)
    {
        BeginCalendarUnfinishedPreparation(); var completed = false;
        try
        {
            var result = PrepareNewCalendarEventCore(startsAt, date, context, continuation);
            completed = result is not null; return result;
        }
        finally { EndCalendarUnfinishedPreparation(completed); }
    }

    private CalendarEditSession? PrepareNewCalendarEventCore(DateTimeOffset startsAt, DateOnly? date,
        TimeZoneInfo? context, Func<CalendarEditSession?, bool>? continuation)
    {
        CalendarEditSession? session = null;
        bool Current() => continuation?.Invoke(session) ?? true;
        if (!Current()) return null;
        CalendarEditor.Reset(startsAt);
        if (!Current()) return null;
        if (date is { } selected)
        {
            // Both dates come from the same original Reset before either civil setter.
            // These setters retain clock spelling and precision; no instant round-trip
            // may normalize a browsed civil gap or choose another side of a fold.
            if (context is null || CalendarEditor.IsAllDay || CalendarEditor.IsFloatingTime ||
                CalendarEditor.StartDate is not { } originalStart || CalendarEditor.EndDate is not { } originalEnd)
                return null;
            var endDay = (long)selected.DayNumber + (DateOnly.FromDateTime(originalEnd).DayNumber - DateOnly.FromDateTime(originalStart).DayNumber);
            if (endDay < DateOnly.MinValue.DayNumber || endDay > DateOnly.MaxValue.DayNumber) return null;
            var selectedEnd = DateOnly.FromDayNumber((int)endDay);
            var fields = CalendarEditorFields.Capture(CalendarEditor);
            bool OwnsFields() => Current() && CalendarEditor.EventId.Length == 0 && CalendarEditor.Uid.Length == 0 &&
                !CalendarEditor.IsAllDay && !CalendarEditor.IsFloatingTime && CalendarEditorFields.Capture(CalendarEditor) == fields;
            if (fields.StartsAt.Length <= 10 || fields.StartsAt[10] != ' ' || fields.EndsAt.Length <= 10 || fields.EndsAt[10] != ' ' ||
                !OwnsFields()) return null;
            var next = fields with { StartsAt = selected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + fields.StartsAt[10..] };
            CalendarEditor.StartDate = selected.ToDateTime(TimeOnly.MinValue);
            fields = next;
            if (!OwnsFields()) return null;
            next = fields with { EndsAt = selectedEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + fields.EndsAt[10..] };
            CalendarEditor.EndDate = selectedEnd.ToDateTime(TimeOnly.MinValue);
            fields = next;
            if (!OwnsFields()) return null;
            next = fields with { Zone = context.Id };
            CalendarEditor.TimeZoneId = context.Id;
            fields = next;
            if (!OwnsFields()) return null;
        }
        if (!Current()) return null;
        var id = $"event-{Guid.NewGuid():N}";
        CalendarEditor.Uid = $"tapal-{id}";
        if (!Current() || continuation is not null &&
            (CalendarEditor.Uid != $"tapal-{id}" || CalendarEditor.EventId.Length != 0)) return null;
        var proposed = new CalendarEditSession(Guid.NewGuid(), CalendarEditIntent.NewRoot, id, null, null, null, null,
            CalendarEditorFields.Capture(CalendarEditor));
        if (!Current()) return null;
        calendarMutationHeld = continuation is not null;
        calendarEditSession = session = proposed;
        const string status = "New local event. Its proposed identity is retained until this draft is saved or discarded.";
        if (continuation is null) SetCalendarMutationStatus(status);
        else
        {
            if (!Current()) return null;
            calendarMutationStatus = status;
            if (!Current()) return null;
            StatusText = status;
            if (!Current()) return null;
            NotifyCalendarMutationChanged(Current);
            if (!Current()) return null;
        }
        return session;
    }

    [RelayCommand(CanExecute = nameof(CanDismissCalendarAcknowledgedResultReport))]
    private Task DismissCalendarAcknowledgedResultReportAsync() => StartCalendarAutomaticManualOwned(async completion =>
    {
        if (!CanDismissCalendarAcknowledgedResultReport || calendarAcknowledgedResultReport is not { PublicationReturned: true } report ||
            !IsCurrentCalendarAcknowledgedResultReport(report)) return;
        var input = CaptureCalendarUnfinishedInput();
        if (!OwnsCalendarUnfinishedCapture(input)) return;
        var action = new CalendarAcknowledgedResultDismissal(report, input);
        bool Current() => IsCalendarRecoveryActor && IsCurrentCalendarAcknowledgedResultReport(report) &&
            OwnsCalendarUnfinishedCapture(input) && !calendarRecoveryBusy && !calendarMutationBusy && !calendarEditLoading;
        var expected = calendarRecoveryBoundCheckpoint;
        if (expected is not null)
        {
            // Retire only the exact currently bound report through the original
            // conditional receiver. Foreign/unknown documents are never erased.
            if (!IsExactCalendarAcknowledgedResultCheckpoint(report, expected))
            { ReportCalendarOrdinaryDesktopCloseHeld(); return; }
            if (!Current() || HasUnsettledCalendarRecovery || !await RetireCalendarCheckpointAsync(expected, Current, completion)) return;
        }
        if (!Current()) return;
        var originalOffer = calendarAutomaticAcceptedOffer;
        if (ReferenceEquals(originalOffer?.ResultReport, report))
            ResolveCalendarAutomaticOriginalOffer(originalOffer, originalOffer?.OfferVersion, action, report);
        if (!Current()) return;
        // The immutable report/input tuple is still the SAME original action
        // source. Explicit local disposition may resolve only its current known
        // pre-constructor/pre-Accept capture refusal; setup/physical debt remains.
        ResolveCalendarCaptureOnlyFailure(report.Input, calendarAutomaticCaptureFailure, action, report);
        calendarAcknowledgedResultDismissal = action; // Local report DATA only.
        if (report.Historical is not null)
        {
            calendarAutomaticRawOnlyHeld = false;
            // Historical report dismissal grants no live ACK. Its exact loaded
            // input is dispositioned by the original explicit local action.
            RecordCalendarLocalResolution(CalendarLocalResolutionKind.ExplicitResultReportDismissal, report.Input, action, report,
                input, report.Editor, report.Profile, report.Service);
        }
        RecordCalendarPreparationPolicy(completion, CalendarAutomaticManualPolicyKind.DisposedInput,
            report.Input, action, report);
        calendarRecoveryStatus = CalendarRecoveryText(HasLiveCalendarAcknowledgedCleanupDebt || HasUnsettledCalendarRecovery ||
            calendarRecoveryWriteDebt || calendarRecoveryRetirementDebt ?
            "result-dismissed-cleanup-held" : "result-dismissed");
        NotifyCalendarMutationChanged(() => Current() && ReferenceEquals(calendarAcknowledgedResultDismissal, action));
    });

    [RelayCommand(CanExecute = nameof(CanDiscardCalendarEdit))]
    private Task DiscardCalendarEditAsync() => StartCalendarAutomaticManualOwned(async completion =>
    {
        if (!CanDiscardCalendarEdit) return;
        var capture = CaptureCalendarUnfinishedInput();
        if (!OwnsCalendarOrdinaryCapture(capture)) return;
        var publication = new CalendarAutomaticDiscardPublication(capture, calendarAutomaticAcceptedOffer,
            calendarAutomaticAcceptedOffer?.OfferVersion, CalendarEditor.UnfinishedRawReceived, calendarAutomaticCaptureFailure,
            CalendarEditor, localStore, calendarUnfinishedWorkService);
        var expected = ReferenceEquals(capture.Session, calendarRecoveryBoundSession) ? calendarRecoveryBoundCheckpoint : null;
        if (expected is not null)
        {
            if (!HasUnsettledCalendarRecovery && OwnsCalendarUnfinishedCapture(capture))
            {
                try { _ = await RetireCalendarCheckpointAsync(expected, () => OwnsCalendarUnfinishedCapture(capture), completion); }
                catch (Exception) { calendarRecoveryRetirementDebt = true; } // Actual operation/settlement/failure retained above.
            }
            else calendarRecoveryRetirementDebt = true;
            if (!OwnsCalendarOrdinaryCapture(capture)) return;
        }
        // Explicit live-input discard is not permission to erase a changed or
        // uncertain stored checkpoint. Original Reset/body remains below.
        calendarAutomaticDiscardProjection = publication;
        try
        {
            DiscardCalendarEditCore(publication);
            if (publication.ResetReturned && publication.ResetInput is { TranslationReturned: true } discarded &&
                ReferenceEquals(discarded, CalendarEditor.UnfinishedRawReceived) &&
                calendarUnfinishedPreparationCoherent && CalendarEditor.IsUnfinishedRawCaptureCoherent &&
                calendarEditSession is null && !calendarAutomaticRawOnlyHeld && !CalendarInputHasCaptureDebt)
            {
                ResolveCalendarAutomaticOriginalOffer(publication.OriginalOffer, publication.OriginalVersion, publication, discarded);
                ResolveCalendarCaptureOnlyFailure(publication.OriginalReceived, publication.OriginalCaptureFailure, publication, discarded);
                RecordCalendarLocalResolution(CalendarLocalResolutionKind.ExplicitLiveDiscard, discarded, publication, discarded,
                    publication.OriginalInput, publication.OriginalEditor, publication.OriginalProfile, publication.OriginalService);
                if (HasExactCalendarVerifiedRefusalDiscard(discarded))
                    RecordCalendarPreparationPolicy(completion, CalendarAutomaticManualPolicyKind.DisposedInput,
                        publication.OriginalReceived, publication, discarded);
            }
        }
        finally
        {
            if (ReferenceEquals(calendarAutomaticDiscardProjection, publication)) calendarAutomaticDiscardProjection = null;
        }
        // Reset's original notices ran before this exact local disposition.
        // Refresh availability only after its received-frame receipt is rooted
        // and the original projection has retired. No stale post-callback tail.
        if (publication.ResetReturned && publication.ResetInput is { } resolved && HasExactCalendarLocalResolution(resolved))
            OnCalendarUnfinishedRawSettled(resolved);
    });

    private void DiscardCalendarEditCore(CalendarAutomaticDiscardPublication publication)
    {
        if (!CanDiscardCalendarEdit) return;
        BeginCalendarUnfinishedPreparation(); var completed = false;
        try { DiscardCalendarEditResetCore(publication); completed = true; }
        finally { EndCalendarUnfinishedPreparation(completed); }
    }

    private void DiscardCalendarEditResetCore(CalendarAutomaticDiscardPublication publication)
    {
        if (!CanDiscardCalendarEdit) return;
        calendarEditLoadGeneration++;
        calendarEditSession = null; calendarSeriesDeleteReview = null; calendarSubmittedMutation = null; calendarAcknowledgedMutation = null;
        calendarMutationHeld = false; calendarAutomaticRawOnlyHeld = false;
        CalendarEditor.Reset(DateTimeOffset.UtcNow.AddHours(1));
        publication.ResetInput = CalendarEditor.UnfinishedRawReceived;
        publication.ResetReturned = true; // Actual Reset returned before status callbacks.
        SetCalendarMutationStatus("Draft discarded. Select an item and explicitly edit / review its current stored state.");
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedCalendarEvent))]
    private Task EditSelectedCalendarEventAsync() =>
        StartCalendarEditMutationOwned(() => LoadCalendarEditAsync(SelectedCalendarEvent, series: false, restore: false));

    [RelayCommand(CanExecute = nameof(CanEditSelectedCalendarSeries))]
    private Task EditSelectedCalendarSeriesAsync() =>
        StartCalendarEditMutationOwned(() => LoadCalendarEditAsync(SelectedCalendarEvent, series: true, restore: false));

    [RelayCommand(CanExecute = nameof(CanReviewCalendarCancellation))]
    private Task ReviewSelectedCalendarCancellationAsync() =>
        StartCalendarEditMutationOwned(() => LoadCalendarEditAsync(SelectedCalendarCancelledOccurrence, series: false, restore: true));

    private async Task LoadCalendarEditAsync(CalendarEventViewModel? selected, bool series, bool restore)
    {
        if (!CanStartCalendarEdit || selected is null || selected.Event.SourceAccountId is not null) return;
        BeginCalendarUnfinishedPreparation(); var completed = false;
        try { completed = await LoadCalendarEditCoreAsync(selected, series, restore); }
        finally { EndCalendarUnfinishedPreparation(completed); }
    }

    private async Task<bool> LoadCalendarEditCoreAsync(CalendarEventViewModel? selected, bool series, bool restore)
    {
        if (!CanStartCalendarEdit || selected is null || selected.Event.SourceAccountId is not null) return false;
        var generation = ++calendarEditLoadGeneration;
        var key = selected.OccurrenceKey;
        var selectedId = series ? selected.MasterEventId : selected.Id;
        calendarEditLoading = true;
        try
        {
            SetCalendarMutationStatus("Reading the complete local family for review…");
            var read = await personalInformationService.ReadLocalCalendarMutationContextAsync(selectedId, CalendarEditReadLimits, CancellationToken.None);
            if (read is null || !Enum.IsDefined(read.Status) || read.RowsExamined < 0)
                throw new InvalidOperationException("The calendar reader returned an invalid observation.");
            if (read.Status != CalendarMutationContextStatus.Complete)
            {
                if (read.Context is not null || read.Failure is not { } failure || !Enum.IsDefined(failure))
                    throw new InvalidOperationException("The calendar reader returned an incomplete observation.");
                if (!disposed && generation == calendarEditLoadGeneration)
                    SetCalendarMutationStatus($"Calendar editing is held: {read.Status}. No edit guard was acquired.");
                return false;
            }
            if (read.Failure is not null || read.Context is null)
                throw new InvalidOperationException("The calendar reader omitted the complete family.");
            var prepared = await Task.Run(() => PrepareCalendarEdit(read.Context, selectedId, selected, series, restore));
            if (disposed || generation != calendarEditLoadGeneration ||
                (restore ? SelectedCalendarCancelledOccurrence?.OccurrenceKey : SelectedCalendarEvent?.OccurrenceKey) != key) return false;
            if (selected.OriginalRowObservation is { } original)
            {
                // Compare only the admitted/capped/copied family; the borrowed
                // reader guard has no current edit authority before preparation.
                var selectedVersion = prepared.Context.Guard.Root.EventId == selected.Id ? prepared.Context.Guard.Root :
                    prepared.Context.Guard.DirectChildren.SingleOrDefault(version => version.EventId == selected.Id);
                if (!string.Equals(prepared.Context.DatabaseEpoch, original.DatabaseEpoch, StringComparison.Ordinal) ||
                    selectedVersion is null || !string.Equals(selectedVersion.Incarnation, original.Version.Incarnation, StringComparison.Ordinal))
                {
                    if (!disposed && generation == calendarEditLoadGeneration)
                        SetCalendarMutationStatus("The original selected event is no longer available in this profile. Reload before reviewing another event.");
                    return false;
                }
            }
            CalendarEditor.LoadSeries(prepared.Source, selected.DisplayTimeZone);
            if (disposed || generation != calendarEditLoadGeneration) return false;
            calendarEditSession = new(Guid.NewGuid(), prepared.Intent, prepared.Source.Id, prepared.Source,
                prepared.Context, prepared.Original, prepared.ExpectedChildId, CalendarEditorFields.Capture(CalendarEditor));
            calendarMutationHeld = true;
            SetCalendarMutationStatus(!string.IsNullOrEmpty(CalendarEditor.TemporalLoadError)
                ? CalendarEditor.TemporalLoadError + " The captured family remains available for explicit series deletion."
                : restore ? "Cancellation reviewed. Restore will check its original slot and independent exclusions."
                : series ? "Editing the captured entire local series. Save or explicit series deletion uses this original family guard."
                : "Editing the captured local event. Newer changes will stop the save; selection and refresh will preserve this draft.");
            calendarMutationHeld = false;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (calendarEditSession is not null) calendarMutationHeld = true;
            if (!disposed && generation == calendarEditLoadGeneration)
                SetCalendarMutationStatus(exception is OperationCanceledException
                    ? "Calendar edit loading was cancelled. No change was submitted."
                    : "The calendar family could not be prepared for editing. No change was submitted.");
            return false;
        }
        finally
        {
            calendarEditLoading = false;
            if (!disposed) { TryNotifyCalendarMutationChanged(); OnCalendarUnfinishedRawPublished(); }
        }
    }

    private sealed record CalendarEditPreparation(CalendarEvent Source, CalendarMutationContext Context,
        CalendarEditIntent Intent, CalendarSlotProbe? Original, string? ExpectedChildId);

    private static CalendarEditPreparation PrepareCalendarEdit(CalendarMutationContext borrowed, string selectedId,
        CalendarEventViewModel selected, bool series, bool restore)
    {
        var context = CaptureCalendarEditContext(borrowed, selectedId);
        if (series) return new(context.RootEvent, context, CalendarEditIntent.Series, null, null);
        var source = context.SelectedEventId == context.RootEvent.Id ? context.RootEvent :
            context.DirectChildren.Single(item => item.Id == context.SelectedEventId);
        if (!selected.IsSeriesMember)
        {
            if (source.RecurrenceParentId is not null || context.DirectChildren.Count != 0 || IsCalendarSeriesRoot(source))
                throw new InvalidOperationException("The selected event is now a series.");
            return new(source, context, CalendarEditIntent.ReplaceRow, null, null);
        }
        if (selected.OccurrenceProjection is null && selected.CancellationProjection is null)
            throw new InvalidOperationException("Legacy display indices do not identify an original occurrence.");
        var originalInstant = selected.CancellationProjection?.OriginalTiming.StartsAt ?? selected.OccurrenceProjection!.Timing.StartsAt;
        // Moved overrides use their original slot for the preview range, not their edited actual start.
        if (selected.OriginalStart is { } original)
        {
            var resolved = CalendarTemporalResolver.ResolveValue(original, context.RootEvent.Temporal?.TimeZones ?? [], selected.DisplayTimeZone);
            if (!resolved.IsResolved) throw new InvalidOperationException("The original slot cannot be resolved.");
            originalInstant = resolved.Instant;
        }
        var start = originalInstant == DateTimeOffset.MinValue ? originalInstant : originalInstant.AddTicks(-1);
        var end = originalInstant.AddTicks(1);
        var rows = new[] { context.RootEvent }.Concat(context.DirectChildren).ToArray();
        var snapshot = new CalendarOccurrenceSourceSnapshot(new(CalendarOccurrenceAccountScope.SelectedAccounts, [], true), Array.AsReadOnly(rows));
        var expanded = CalendarOccurrenceEngine.Expand(snapshot, new(start, end, selected.DisplayTimeZone), CalendarOccurrenceLimits.Default);
        if (!expanded.IsComplete) throw new InvalidOperationException("The captured recurrence is not available for editing.");
        if (restore)
        {
            var cancellation = expanded.Cancellations.SingleOrDefault(item => item.OccurrenceKey == selected.OccurrenceKey && item.SourceEventId == selected.Id)
                ?? throw new InvalidOperationException("The cancellation's original slot changed.");
            var zones = context.RootEvent.Temporal?.TimeZones ?? Array.Empty<CalendarTimeZoneDefinition>();
            return new(source, context, CalendarEditIntent.Restore,
                new(cancellation.OriginalStart, zones, cancellation.OccurrenceKey), source.Id);
        }
        // An edited occurrence may have moved outside the original-time preview. Its exact source is still
        // selected by shared family semantics rather than rebuilding an old display interval with a new guard.
        if (selected.IsRecurrenceException)
        {
            var family = CalendarOccurrenceEngine.AnalyzeLocalMutationFamilies(new(context.RootEvent, context.DirectChildren), null,
                null, null, selected.DisplayTimeZone, CalendarOccurrenceLimits.Default);
            var fact = family.Status == CalendarOccurrenceStatus.Complete
                ? family.Current!.ChildOriginals.SingleOrDefault(item => item.EventId == source.Id) : null;
            if (fact is null || fact.OccurrenceKey != selected.OccurrenceKey || source.RecurrenceExceptionKind != CalendarRecurrenceExceptionEdited)
                throw new InvalidOperationException("The stored override changed its original identity.");
            return new(source, context, CalendarEditIntent.Occurrence,
                new(fact.NormalizedOriginal, context.RootEvent.Temporal?.TimeZones ?? [], fact.OccurrenceKey), source.Id);
        }
        var occurrence = expanded.Occurrences.SingleOrDefault(item => item.OccurrenceKey == selected.OccurrenceKey && !item.IsOverride)
            ?? throw new InvalidOperationException("This slot changed or gained an override. Review it again.");
        var id = $"event-{Guid.NewGuid():N}";
        if (!CalendarEditorViewModel.TryCreateOccurrenceEditSource(new CalendarEventViewModel(occurrence, selected.DisplayTimeZone),
                out var proposed, out _, id)) throw new InvalidOperationException("The occurrence cannot be represented faithfully.");
        return new(proposed, context, CalendarEditIntent.Occurrence,
            new(occurrence.OriginalStart, occurrence.OriginalTimeZones, occurrence.OccurrenceKey), null);
    }

    private static bool IsCalendarSeriesRoot(CalendarEvent source) => !string.IsNullOrWhiteSpace(source.RecurrenceRule) ||
        source.Temporal?.RecurrenceDates.Count > 0 || source.Temporal?.ExclusionDates.Count > 0;

    [RelayCommand(CanExecute = nameof(CanSaveCalendarEdit))]
    private Task SaveCalendarEventAsync() => StartCalendarAutomaticManualOwned(SaveCalendarEventCoreAsync);

    private async Task SaveCalendarEventCoreAsync(CalendarAutomaticManualCompletion completion)
    {
        if (!CanSaveCalendarEdit || calendarEditSession is not { } session) return;
        var capture = CaptureCalendarUnfinishedInput();
        if (!OwnsCalendarOrdinaryCapture(capture)) return;
        var checkpoint = ReferenceEquals(session, calendarRecoveryBoundSession) ? calendarRecoveryBoundCheckpoint : null;
        if (!TryBuildCalendarEvent(out var proposed, out var error)) { SetCalendarMutationStatus(error); return; }
        if (!OwnsCalendarOrdinaryCapture(capture)) return;
        var decision = CalendarEditMutationPlanner.ForSave(session, proposed);
        await ApplyCalendarEditAsync(session, decision.Request, decision.Success, completion, checkpoint, capture);
    }

    [RelayCommand(CanExecute = nameof(CanDeleteCalendarEdit))]
    private Task DeleteCalendarEventAsync() => StartCalendarAutomaticManualOwned(DeleteCalendarEventCoreAsync);

    private async Task DeleteCalendarEventCoreAsync(CalendarAutomaticManualCompletion completion)
    {
        if (!CanDeleteCalendarEdit || calendarEditSession is not { Context: not null } session) return;
        var decision = CalendarEditMutationPlanner.ForDelete(session, CalendarRecurrenceExceptionCancelled);
        await ApplyCalendarEditAsync(session, decision.Request, decision.Success, completion);
    }

    [RelayCommand(CanExecute = nameof(CanRestoreCalendarEdit))]
    private Task RestoreSelectedCalendarCancellationAsync() => StartCalendarAutomaticManualOwned(RestoreSelectedCalendarCancellationCoreAsync);

    private async Task RestoreSelectedCalendarCancellationCoreAsync(CalendarAutomaticManualCompletion completion)
    {
        if (!CanRestoreCalendarEdit || calendarEditSession is not { Context: not null } session) return;
        var decision = CalendarEditMutationPlanner.ForRestore(session);
        await ApplyCalendarEditAsync(session, decision.Request, decision.Success, completion);
    }

    [RelayCommand(CanExecute = nameof(CanReviewCalendarSeriesDelete))]
    private void ReviewCalendarSeriesDelete()
    {
        if (calendarSeriesDeleteReviewTransitionDepth != 0 || !CanReviewCalendarSeriesDelete ||
            calendarEditSession is not { } session) return;
        calendarSeriesDeleteReviewTransitionDepth++;
        try
        {
            calendarSeriesDeleteReview = session;
            NotifyCalendarMutationChanged();
        }
        finally
        {
            // Keep the guard through every synchronous opening callback.
            calendarSeriesDeleteReviewTransitionDepth--;
        }
    }

    [RelayCommand(CanExecute = nameof(CanConfirmCalendarSeriesDelete))]
    private Task ConfirmCalendarSeriesDeleteAsync() => StartCalendarAutomaticManualOwned(ConfirmCalendarSeriesDeleteCoreAsync);

    private async Task ConfirmCalendarSeriesDeleteCoreAsync(CalendarAutomaticManualCompletion completion)
    {
        // An opening notification is not a second user confirmation.
        if (calendarSeriesDeleteReviewTransitionDepth != 0 || !CanConfirmCalendarSeriesDelete ||
            calendarSeriesDeleteReview is not { Context: not null } session) return;
        var decision = CalendarEditMutationPlanner.ForSeriesDelete(session);
        await ApplyCalendarEditAsync(session, decision.Request, decision.Success, completion);
    }

    [RelayCommand]
    private void CancelCalendarSeriesDelete()
    {
        if (calendarMutationBusy || calendarRecoveryBusy || calendarOrdinaryClosePreparing) return;
        calendarSeriesDeleteReview = null;
        NotifyCalendarMutationChanged();
    }

    private async Task ApplyCalendarEditAsync(CalendarEditSession session, LocalCalendarMutationRequest request, string success,
        CalendarAutomaticManualCompletion completion,
        IObservedDocumentState<CalendarUnfinishedWorkPayload>? saveCheckpoint = null,
        CalendarUnfinishedOwnerCapture? saveCapture = null)
    {
        if (disposed || calendarMutationBusy || calendarEditLoading || calendarMutationHeld || !ReferenceEquals(session, calendarEditSession) ||
            saveCapture is not null && !OwnsCalendarOrdinaryCapture(saveCapture)) return;
        // Capture before busy/status/notification callbacks. The request and
        // session are the SAME objects selected by the original Save/Delete/
        // Restore planner, not reconstructed from a later editor or selection.
        var input = ObserveCalendarUnfinishedWork().Current;
        var attempt = new CalendarUnfinishedMutationAssociation(input, session, request);
        var originalAutomaticOffer = calendarAutomaticAcceptedOffer;
        var originalAutomaticVersion = originalAutomaticOffer?.OfferVersion;
        var originalReceivedInput = CalendarEditor.UnfinishedRawReceived;
        var originalCaptureFailure = calendarAutomaticCaptureFailure;
        var originalCalendarEditor = CalendarEditor;
        var originalCalendarProfile = localStore;
        var originalCalendarService = calendarUnfinishedWorkService;
        calendarUnfinishedMutation = attempt;
        calendarMutationBusy = true; calendarSubmittedMutation = request;
        LocalCalendarMutationResult? acknowledged = null;
        var attention = false;
        var submitted = false;
        var status = "Calendar change was not submitted. Draft retained.";
        try
        {
            try
            {
                NotifyCalendarMutationChanged();
                if (disposed) return;
                LocalCalendarMutationResult result;
                submitted = true;
                calendarMutationHeld = true; // Remains held even if a nonrecoverable exception escapes after submission.
                attempt.InvocationAttempted = true; // original call boundary, not proof of SQL entry
                try
                {
                    result = await personalInformationService.ApplyLocalCalendarMutationAsync(request, CancellationToken.None);
                    attempt.ReturnedNormally = true;
                    attempt.ReturnedResult = result; // includes a real malformed/null return before validation
                }
                catch (LocalCalendarMutationAcknowledgedException exception)
                {
                    attempt.AcknowledgedCleanupException = exception;
                    attempt.ReturnedResult = exception.Result;
                    result = exception.Result; attention = true;
                }
                catch (Exception exception)
                { attempt.OriginalEffectFailure = exception; throw; }
                if (result is null || !Enum.IsDefined(result.Status)) throw new InvalidOperationException("Invalid mutation result.");
                if (result.Status is LocalCalendarMutationStatus.Applied or LocalCalendarMutationStatus.NoChange)
                {
                    // Retain acknowledgement before validating its injected boundary shape or presenting it.
                    acknowledged = result; calendarAcknowledgedMutation = result;
                    ValidateCalendarMutationAcknowledgement(session, request, result);
                    attempt.AcknowledgementVerified = true; // only the original verifier grants this fact
                    status = result.Status == LocalCalendarMutationStatus.NoChange ? "No calendar changes were needed." : success;
                    var clearOriginalEditor = saveCapture is null || OwnsCalendarOrdinaryClaims(input);
                    if (saveCheckpoint is not null && !HasUnsettledCalendarRecovery)
                    {
                        var actualService = calendarUnfinishedWorkService;
                        bool CurrentRetirement() => IsCalendarRecoveryActor && actualService?.IsConfiguredForCurrentProfile == true &&
                            ReferenceEquals(actualService, calendarUnfinishedWorkService) && ReferenceEquals(attempt, calendarUnfinishedMutation) &&
                            calendarMutationBusy && calendarMutationHeld && !calendarEditLoading && OwnsCalendarUnfinishedClaims(input);
                        if (CurrentRetirement())
                        {
                            try { _ = await RetireCalendarCheckpointAsync(saveCheckpoint, CurrentRetirement, completion); }
                            catch (Exception) { calendarRecoveryRetirementDebt = true; attention = true; }
                            // A newer editor/navigation during the newly introduced
                            // await must never be cleared by the old acknowledged Save.
                            clearOriginalEditor = OwnsCalendarOrdinaryClaims(input);
                        }
                        else
                        {
                            calendarRecoveryRetirementDebt = true; attention = true;
                            clearOriginalEditor = OwnsCalendarOrdinaryClaims(input);
                        }
                    }
                    else if (saveCheckpoint is not null)
                    { calendarRecoveryRetirementDebt = true; attention = true; }
                    if (clearOriginalEditor)
                    {
                        calendarEditSession = null; calendarSeriesDeleteReview = null; calendarMutationHeld = false;
                        if (originalReceivedInput is { TranslationReturned: true } &&
                            ReferenceEquals(originalReceivedInput, CalendarEditor.UnfinishedRawReceived) &&
                            CalendarEditor.UnfinishedRawInputIntent == input.RawInputIntent)
                        {
                            if (ReferenceEquals(originalAutomaticOffer?.Received, originalReceivedInput) &&
                                originalAutomaticOffer?.Owner.RawInputIntent == input.RawInputIntent)
                                ResolveCalendarAutomaticOriginalOffer(originalAutomaticOffer, originalAutomaticVersion, attempt, result);
                            ResolveCalendarCaptureOnlyFailure(originalReceivedInput, originalCaptureFailure, attempt, result);
                            RecordCalendarLocalResolution(CalendarLocalResolutionKind.AcknowledgedMutation, originalReceivedInput, attempt, result,
                                input, originalCalendarEditor, originalCalendarProfile, originalCalendarService);
                            if (HasExactCalendarLocalResolution(originalReceivedInput))
                                RecordCalendarPreparationPolicy(completion, CalendarAutomaticManualPolicyKind.DisposedInput,
                                    originalReceivedInput, attempt, result, attempt);
                        }
                    }
                    else
                    {
                        attention = true;
                        status = "The Calendar change was acknowledged. Newer input remains here; kept-draft retirement needs review. Do not replay the change.";
                    }
                    if (!disposed)
                    {
                        try { AddAudit("User", result.Status == LocalCalendarMutationStatus.NoChange ? "Calendar edit unchanged" : success, "Conditional local calendar change acknowledged"); }
                        catch (Exception exception) { attempt.AuditFailure = exception; attention = true; }
                    }
                }
                else
                {
                    if (result.Reason is not { } reason || !Enum.IsDefined(reason) || result.Context is not null ||
                        result.AffectedEventIds is null || result.AffectedEventIds.Count != 0)
                        throw new InvalidOperationException("Invalid calendar refusal.");
                    attempt.RefusalVerified = true; // after the original complete refusal shape checks
                    calendarMutationHeld = true; calendarSeriesDeleteReview = null;
                    status = result.Reason == LocalCalendarMutationReason.OriginalStillExcluded
                        ? "Restoration held: the original occurrence is still excluded. The captured draft and guard are retained."
                        : $"Calendar change held: {result.Status} ({result.Reason}). Draft and original guard retained. Discard only after reviewing, then explicitly reload.";
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                attempt.BoundaryOrPresentationFailure = exception;
                calendarMutationHeld = true; calendarSeriesDeleteReview = null;
                if (acknowledged is not null)
                {
                    attention = true;
                    status = "The store acknowledged a calendar outcome, but its returned evidence could not be verified. Draft and original guard retained; do not repeat the change. Review stored state.";
                }
                else if (!submitted) status = "Calendar change was not submitted. Draft retained; presentation needs attention.";
                else status = exception is NotSupportedException
                    ? "Conditional calendar changes are unavailable. Draft and original guard retained; no generic write was attempted."
                    : "Calendar outcome is unknown. The exact submitted draft and guard are retained. Do not repeat the change; review stored state before starting another edit.";
            }
            if (!disposed)
            {
                try
                {
                    var refresh = await LoadCalendarAsync(CancellationToken.None);
                    if (!refresh.IsComplete) attention = true;
                }
                catch (Exception exception) { attempt.RefreshFailure = exception; attention = true; }
            }
        }
        finally
        {
            // Release ownership even if observable subscribers or disposal interrupted presentation.
            calendarMutationBusy = false;
            calendarMutationStatus = status + (attention ? " Calendar cleanup, audit or view refresh needs attention." : string.Empty);
            attempt.CleanupAuditOrRefreshAttention = attention;
            attempt.Completed = true;
            if (!disposed)
            {
                try { StatusText = calendarMutationStatus; }
                catch (Exception exception) { attempt.StatusNotificationFailure = exception; }
                TryNotifyCalendarMutationChanged(attempt: attempt);
                // Same original completed result, after its original diagnostic
                // callbacks. This immutable observation feeds BOTH wire mapping
                // and correspondence; pure close getters never allocate one.
                attempt.AutomaticRecoveryObservation = attempt.Observe();
                RetainCalendarAcknowledgedResultReport(attempt);
                OnCalendarUnfinishedRawPublished();
            }
        }
    }

    private void TryNotifyCalendarMutationChanged(Func<bool>? continuation = null,
        CalendarUnfinishedMutationAssociation? attempt = null)
    {
        try { NotifyCalendarMutationChanged(continuation); }
        catch (Exception exception)
        {
            // Preserve original swallowed presentation behavior and the actual
            // action fault separately; neither can retain operation ownership.
            if (attempt is not null) attempt.FinalNotificationFailure ??= exception;
        }
    }

    private void OnCalendarEditorFieldsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    { if (!disposed) TryNotifyCalendarMutationChanged(); }

    private void SetCalendarMutationStatus(string text)
    { calendarMutationStatus = text; StatusText = text; NotifyCalendarMutationChanged(); }

    private void NotifyCalendarMutationChanged() => NotifyCalendarMutationChanged(null);

    private void NotifyCalendarMutationChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        foreach (var name in new[] { nameof(CalendarMutationStatus), nameof(IsCalendarRecoveryConfigured), nameof(HasKeptCalendar),
                     nameof(CalendarRecoveryStatus), nameof(CanCheckKeptCalendar), nameof(CanKeepCalendar),
                     nameof(HasCalendarAcknowledgedResultReport), nameof(CanDismissCalendarAcknowledgedResultReport), nameof(CalendarKeepActionLabel),
                     nameof(CanResumeKeptCalendar), nameof(CanDiscardKeptCalendar), nameof(CanStartCalendarEdit), nameof(CanEditSelectedCalendarEvent),
                     nameof(CanEditSelectedCalendarSeries), nameof(CanReviewCalendarCancellation), nameof(CanDiscardCalendarEdit),
                     nameof(CanEditCalendarFields), nameof(CanEditCalendarTimeZone), nameof(CalendarEditHeading), nameof(CanSaveCalendarEdit), nameof(CanDeleteCalendarEdit), nameof(CanRestoreCalendarEdit),
                     nameof(CanRestoreSelectedCalendarCancellation), nameof(CanReviewCalendarSeriesDelete), nameof(IsCalendarSeriesDeleteReviewOpen),
                     nameof(CanConfirmCalendarSeriesDelete), nameof(CalendarSeriesDeleteDetail), nameof(CalendarDeleteActionLabel) })
        {
            if (continuation is not null && !continuation()) return;
            OnPropertyChanged(name);
        }
        if (continuation is not null && !continuation()) return;
        NewCalendarEventCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        NewCalendarWorkspaceEventCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        DiscardCalendarEditCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        DismissCalendarAcknowledgedResultReportCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        EditSelectedCalendarEventCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        EditSelectedCalendarSeriesCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        ReviewSelectedCalendarCancellationCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        SaveCalendarEventCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        DeleteCalendarEventCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        RestoreSelectedCalendarCancellationCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        ReviewCalendarSeriesDeleteCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        ConfirmCalendarSeriesDeleteCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        CheckKeptCalendarCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        KeepCalendarCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        ResumeKeptCalendarCommand.NotifyCanExecuteChanged();
        if (continuation is not null && !continuation()) return;
        DiscardKeptCalendarCommand.NotifyCanExecuteChanged();
    }
}
