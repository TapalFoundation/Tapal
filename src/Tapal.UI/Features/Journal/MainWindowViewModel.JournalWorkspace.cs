// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Globalization;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Design;
using Innvt.Framework.Core.Layout;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Modules.Calendar;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int JournalPageSize = 40;
    private JournalWorkspaceState journal = new(Array.Empty<JournalEntryRow>(), Array.Empty<JournalSourceRow>(),
        "", 0, 0, false, false, false, false, false);
    private JournalEntrySnapshot? journalSelectedOriginal;
    private JournalEntryRow? journalLinkTarget;
    private string journalDraftTitle = "", journalDraftBody = "", journalDraftDate = "";
    private string journalSearch = "", journalFrom = "", journalThrough = "";
    private string? journalCreationOperation;
    private JournalMailReference? journalInitialMailSource;
    private string? journalReadProfileEpoch, journalDraftProfileEpoch;
    private long journalRouteRevision, journalEditorRevision, journalOperationRevision, journalQueryInputRevision;
    private bool journalDirty, journalNotificationDebt, journalWriteUncertain, journalOriginalNeedsReview;
    private JournalMutationResult? journalAcknowledgedResult;
    private long journalAcknowledgedEditorRevision;
    private ILocalJournalStore? JournalStore => localStore as ILocalJournalStore;

    // Product capture only. A future checkpoint participant must copy this on
    // the original actor; these records issue no storage or replay authority.
    private sealed record JournalExplicitSaveObservation(JournalUnfinishedEditor SubmittedEditor,
        JournalEntryDraft SubmittedDraft, JournalMutationResult? ReturnedResult,
        bool EffectReturnedNormally, bool CommitOutcomeUncertain,
        bool ReturnedWithCleanupFailure, Exception? OriginalEffectFailure);
    private sealed record JournalUnfinishedOwnerCapture(JournalUnfinishedEditor Editor,
        JournalExplicitSaveObservation? LastExplicitSave, bool WriteUncertain,
        bool WriteUncertaintyBelongsToLastExplicitSave, ILocalJournalStore Store,
        StatusPresentationActorBinding Actor, ShellNavigationItem Navigation, CompanionRailItemViewModel? Companion,
        long NavigationIntent, long CompanionIntent, JournalEntrySnapshot? SelectedOriginal,
        string? ReadProfileEpoch, long RouteRevision, long EditorRevision, long OperationRevision,
        bool NotificationDebt, JournalUnfinishedSaveFacts? RecoveredSaveFacts);
    private sealed class JournalExplicitSaveAssociation(JournalUnfinishedOwnerCapture capture, JournalEntryDraft submittedDraft,
        IObservedDocumentState<JournalUnfinishedWorkPayload>? checkpointToRetire)
    {
        public readonly JournalUnfinishedOwnerCapture Capture = capture;
        public readonly JournalEntryDraft SubmittedDraft = submittedDraft;
        public readonly IObservedDocumentState<JournalUnfinishedWorkPayload>? CheckpointToRetire = checkpointToRetire;
        public JournalMutationResult? ReturnedResult;
        public Exception? OriginalEffectFailure;
        public bool EffectReturnedNormally, CommitOutcomeUncertain, ReturnedWithCleanupFailure;
        public JournalExplicitSaveObservation Observe() => new(Capture.Editor, SubmittedDraft, ReturnedResult,
            EffectReturnedNormally, CommitOutcomeUncertain, ReturnedWithCleanupFailure, OriginalEffectFailure);
    }
    // Retain one last submission, not an unbounded history. Non-Save mutation
    // and read uncertainty must not be relabelled as that submission's result.
    private JournalExplicitSaveAssociation? journalLastExplicitSave, journalUncertainExplicitSave;

    private JournalUnfinishedOwnerCapture? CaptureJournalUnfinishedEditor()
    {
        if (!IsJournalActor || statusPresentationActor is not { } actor || JournalStore is not { } store ||
            !journal.EditorOpen || journalDraftProfileEpoch is not { } epoch) return null;
        var original = journalSelectedOriginal; var creation = journalCreationOperation;
        if ((original is null) == (creation is null) || original is not null && original.Version.DatabaseEpoch != epoch)
            return null; // Hold an unavailable/inconsistent origin; never invent a new entry operation.
        var version = original is null ? null : original.Version with { };
        var origin = new JournalUnfinishedOrigin(epoch, creation, version);
        // Raw input is deliberately not parsed, trimmed or replaced here. The
        // adopted codec must separately hold malformed Unicode without loss.
        var editor = new JournalUnfinishedEditor(origin, journalDraftTitle, journalDraftBody, journalDraftDate,
            journalDirty, journalOriginalNeedsReview) { InitialMailSource = journalInitialMailSource };
        var last = journalLastExplicitSave;
        return new(editor, last?.Observe(), journalWriteUncertain,
            journalWriteUncertain && last is not null && ReferenceEquals(last, journalUncertainExplicitSave),
            store, actor, selectedNavigationItem, selectedCompanionItem,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem],
            original, journalReadProfileEpoch, journalRouteRevision, journalEditorRevision,
            journalOperationRevision, journalNotificationDebt, journalRecoveredSaveFacts);
    }

    private bool OwnsJournalUnfinishedEditorCapture(JournalUnfinishedOwnerCapture capture, long operation) =>
        IsJournalActor && ReferenceEquals(statusPresentationActor, capture.Actor) && ReferenceEquals(JournalStore, capture.Store) &&
        ReferenceEquals(selectedNavigationItem, capture.Navigation) && ReferenceEquals(selectedCompanionItem, capture.Companion) &&
        capture.NavigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
        capture.CompanionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
        journal.EditorOpen && ReferenceEquals(journalSelectedOriginal, capture.SelectedOriginal) &&
        capture.RouteRevision == journalRouteRevision && capture.EditorRevision == journalEditorRevision &&
        operation == journalOperationRevision && capture.ReadProfileEpoch == journalReadProfileEpoch &&
        capture.Editor.Origin.DatabaseEpoch == journalDraftProfileEpoch &&
        capture.Editor.Origin.CreationOperationId == journalCreationOperation &&
        capture.Editor.Title == journalDraftTitle && capture.Editor.Body == journalDraftBody &&
        capture.Editor.RawLocalDate == journalDraftDate && capture.Editor.WasDirty == journalDirty &&
        capture.Editor.InitialMailSource == journalInitialMailSource &&
        capture.Editor.OriginalNeedsReview == journalOriginalNeedsReview &&
        capture.WriteUncertain == journalWriteUncertain && capture.NotificationDebt == journalNotificationDebt &&
        ReferenceEquals(capture.RecoveredSaveFacts, journalRecoveredSaveFacts);
    // Callback-free product half of the future Keep/update participant. The
    // existing Save uses this same declared-facts mapping; validation/encoding
    // is deliberately separate so an unsupported checkpoint never erases or
    // changes the original explicit-Save input or result.
    private JournalUnfinishedWorkPayload CaptureJournalUnfinishedDeclaredFacts(JournalUnfinishedOwnerCapture capture)
    {
        var last = capture.LastExplicitSave;
        var facts = last is null ? capture.RecoveredSaveFacts : new JournalUnfinishedSaveFacts(last.SubmittedEditor, last.SubmittedDraft,
            last.EffectReturnedNormally, last.ReturnedResult is not null, last.ReturnedResult?.Disposition,
            last.ReturnedResult?.Entry is { } entry ? entry.Version with { } : null,
            last.OriginalEffectFailure switch
            {
                null => JournalUnfinishedEffectFailure.None,
                JournalAcknowledgedCleanupException => JournalUnfinishedEffectFailure.KnownCleanupFailure,
                JournalCommitUncertainException => JournalUnfinishedEffectFailure.CommitOutcomeUncertain,
                _ => JournalUnfinishedEffectFailure.OtherOriginalEffectFailure
            }, last.CommitOutcomeUncertain, last.ReturnedWithCleanupFailure);
        return new(JournalUnfinishedWorkContract.CurrentSchemaVersion, capture.Editor, facts,
            capture.WriteUncertain, capture.WriteUncertaintyBelongsToLastExplicitSave);
    }

    // Used by Keep after its one callback-free original editor capture. This
    // validates/copies product facts before admission; it performs no write,
    // issues no observation and preserves live input on format refusal.
    private JournalUnfinishedWorkPayload CaptureJournalUnfinishedPayload(JournalUnfinishedOwnerCapture capture) =>
        JournalUnfinishedWorkCodec.CaptureImmutablePayload(CaptureJournalUnfinishedDeclaredFacts(capture));

    private sealed record JournalLinkedSourceQuery(JournalSourceReference Source, string Title);
    private JournalLinkedSourceQuery? journalLinkedSourceQuery;
    public bool HasJournalLinkedSourceQuery => journalLinkedSourceQuery is not null;
    public string JournalLinkedSourceQueryCaption => journalLinkedSourceQuery is { } query
        ? ShellLocalization.Format("journal.linked-notes-title",
            [ShellLocalization[query.Source switch { JournalTaskReference => "journal.source-task",
                JournalMailReference => "journal.source-mail",
                JournalPeerConversationReference => "journal.source-peer-conversation", _ => "journal.source-calendar" }].Text,
             LanguageTags.IsolateDisplaySegment(query.Title)]).Text : "";
    public bool CanClearJournalLinkedSourceQuery => CanOpenJournalWorkspace && CanRefreshJournal &&
        !journalNotificationDebt && !journalWriteUncertain && !journal.EditorOpen && !journalDirty &&
        journalLinkedSourceQuery is not null;

    // Commit the one transient facet and retire rows from its previous query before callbacks.
    // Neither a relationship, original note nor unsaved editor input is written here.
    private void SetJournalLinkedSourceQuery(JournalLinkedSourceQuery? query)
    {
        checked { journalQueryInputRevision++; }
        journalLinkedSourceQuery = query;
        journalLinkTarget = null;
        journal = journal with { Entries = Array.Empty<JournalEntryRow>(), Sources = Array.Empty<JournalSourceRow>(),
            AppliedQuery = null, Offset = 0, Total = 0, HasMore = false };
    }

    private JournalQuery CaptureCurrentJournalQuery(bool deleted) => LocalJournalInput.Capture(
        new JournalQuery(journalSearch, ParseJournalOptionalDate(journalFrom), ParseJournalOptionalDate(journalThrough), deleted)
        {
            LinkedTask = (journalLinkedSourceQuery?.Source as JournalTaskReference)?.Source,
            LinkedCalendar = journalLinkedSourceQuery?.Source as JournalCalendarReference,
            LinkedMail = journalLinkedSourceQuery?.Source as JournalMailReference,
            LinkedPeerConversation = journalLinkedSourceQuery?.Source as JournalPeerConversationReference
        });

    private static bool JournalEntryMatchesLinkedSource(JournalEntrySnapshot entry, JournalQuery query) =>
        (query.LinkedTask is null || entry.Links.Any(link => link.Source is JournalTaskReference task && task.Source == query.LinkedTask)) &&
        (query.LinkedCalendar is null || entry.Links.Any(link => link.Source == query.LinkedCalendar)) &&
        (query.LinkedMail is null || entry.Links.Any(link => link.Source == query.LinkedMail)) &&
        (query.LinkedPeerConversation is not { } peer || entry.Links.Any(link =>
            link.Source is JournalPeerConversationReference conversation && conversation.Source == peer.Source ||
            link.Source is JournalPeerMessageReference message && message.Source.Conversation == peer.Source));

    [RelayCommand(CanExecute = nameof(CanClearJournalLinkedSourceQuery))]
    private Task ClearJournalLinkedSourceQueryAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanClearJournalLinkedSourceQuery || JournalStore is not { } store) return;
        var route = journalRouteRevision; var operation = journalOperationRevision; var editor = journalEditorRevision;
        var actor = statusPresentationActor; var account = selectedAccount;
        var accountIntent = selectedAccountSelectionIntentRevision; var epoch = journalReadProfileEpoch;
        var queryIntent = checked(journalQueryInputRevision + 1); var needsReview = journalOriginalNeedsReview;
        var search = journalSearch; var from = journalFrom; var through = journalThrough; var deleted = journal.DeletedOnly;
        var reading = false;
        SetJournalLinkedSourceQuery(null);
        NotifyJournal();
        bool Current() => IsJournalActor && IsJournalWorkspaceVisible && journalLinkedSourceQuery is null &&
            journalQueryInputRevision == queryIntent &&
            ReferenceEquals(statusPresentationActor, actor) && ReferenceEquals(JournalStore, store) &&
            ReferenceEquals(selectedAccount, account) && selectedAccountSelectionIntentRevision == accountIntent &&
            journalRouteRevision == route && journalEditorRevision == editor && !journal.EditorOpen && !journalDirty &&
            !journalWriteUncertain && journalOriginalNeedsReview == needsReview && journalSearch == search &&
            journalFrom == from && journalThrough == through && journal.DeletedOnly == deleted &&
            (reading ? journalOperationRevision == operation || journalOperationRevision == checked(operation+1) :
                journalOperationRevision == operation);
        if (journalNotificationDebt || !Current()) return;
        reading = true;
        await RunJournalReadAsync(0,deleted,reloadSelected: false,applyIf: Current,expectedDatabaseEpoch: epoch);
    });

    // Linked-source joins use the existing Journal operation slot and the same original
    // non-reading finally. The existing range reader owns its own complete read/fault cleanup.
    private Exception? FinishJournalLinkedSourceRead(bool reading, long operation, long route,
        Func<bool> current, Exception? first)
    {
        if (reading || journalOperationRevision != operation) return first;
        journal = journal with { IsBusy = false };
        try
        {
            NotifyJournal();
            if (journalRouteRevision != route && !current() && !journal.IsBusy && journalReadProfileEpoch is null)
                LoadCurrentJournalWorkspaceRoute(selectedNavigationItem);
        }
        catch (Exception error) { first ??= error; }
        return first;
    }

    // One passive, VM-lived choice. Its retained original row is not a new read,
    // edit session or permission to link after another actor/profile/selection wins.
    private sealed record JournalCalendarPreview(CalendarEventViewModel Row,
        JournalCalendarReference Source, CalendarRangeRequest Request, CalendarRangeSelectionWitness Selection,
        CalendarOccurrenceSourceSnapshot SourceSnapshot, ILocalJournalStore Store, StatusPresentationActorBinding Actor,
        AccountNodeViewModel? Account, long AccountIntent, ShellNavigationItem JournalRoute,
        long RouteRevision, long CalendarRouteRevision, long NavigationIntent, long CompanionIntent);
    private JournalCalendarPreview? journalCalendarPreview;

    public bool HasJournalCalendarPreview => journalCalendarPreview is not null;
    public string JournalCalendarPreviewCaption => journalCalendarPreview?.Row.Summary ?? "";
    public bool IsJournalCalendarPreviewCurrent => journalCalendarPreview is { } choice &&
        OwnsJournalCalendarPreview(choice) && (journalReadProfileEpoch is null || journalReadProfileEpoch == choice.Source.DatabaseEpoch);
    public bool CanClearJournalCalendarPreview => CanRefreshJournal && journalCalendarPreview is not null;
    public bool CanLinkChosenJournalCalendar => CanLinkJournalDate && journalCalendarPreview is { } choice &&
        OwnsJournalCalendarPreview(choice) && choice.Source.DatabaseEpoch == journalReadProfileEpoch;
    public bool CanFindJournalCalendarNotes => CanOpenJournalWorkspace && CanRefreshJournal &&
        !journalNotificationDebt && !journalWriteUncertain && !journal.EditorOpen && !journalDirty &&
        !journalOriginalNeedsReview && journalCalendarPreview is { } choice &&
        OwnsJournalCalendarPreview(choice) &&
        (journalReadProfileEpoch is null || choice.Source.DatabaseEpoch == journalReadProfileEpoch);

    private bool CanOpenCalendarDayJournal(CalendarPresentationSnapshot? snapshot)
    {
        if (!CanOpenJournalWorkspace || JournalStore is null || journal.IsBusy || journalDirty ||
            journalWriteUncertain || journalOriginalNeedsReview ||
            snapshot is not { State: CalendarPresentationState.Ready, Scope: CalendarWorkspaceScope scope } ||
            !(scope.Mode == CalendarViewMode.Day || scope.SingleDay) ||
            !ReferenceEquals(snapshot, calendarWorkspaceSnapshot) || !IsCurrentCalendarWorkspaceScope(scope) ||
            calendarWorkspaceData is not { } data || !ReferenceEquals(data.Scope, scope) ||
            calendarRangeCurrent is not { SourceSnapshot: { DatabaseEpoch: { } epoch } } request ||
            !ReferenceEquals(request.Workspace, scope) || !IsLatestCalendarRange(request) ||
            journalDraftProfileEpoch is not null && journalDraftProfileEpoch != epoch) return false;
        try { LocalJournalInput.Hex(epoch); }
        catch (ArgumentException) { return false; }
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanOpenCalendarDayJournal))]
    private Task OpenCalendarDayJournalAsync(CalendarPresentationSnapshot? snapshot) => StartJournalActionOwned(async () =>
    {
        if (!CanOpenCalendarDayJournal(snapshot) || JournalStore is not { } store ||
            statusPresentationActor is not { } actor) return;
        var scope = (CalendarWorkspaceScope)snapshot!.Scope;
        var request = calendarRangeCurrent!; var source = request.SourceSnapshot!;
        var epoch = source.DatabaseEpoch!; var selection = CaptureCalendarRangeSelection();
        var query = LocalJournalInput.Capture(new JournalQuery("", scope.Anchor, scope.Anchor, false));
        var date = scope.Anchor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var nextNavigationIntent = checked(navigationIntent + 1); var nextCompanionIntent = checked(companionIntent + 1);
        var route = journalRouteRevision; var nextRoute = checked(route + 1);
        var calendarRoute = calendarWorkspaceRouteRevision; var nextCalendarRoute = checked(calendarRoute + 1);
        var editor = journalEditorRevision; var original = journalSelectedOriginal; var creation = journalCreationOperation;
        var oldSearch = journalSearch; var oldFrom = journalFrom; var oldThrough = journalThrough;
        var oldSourceQuery = journalLinkedSourceQuery;
        var queryIntent = journalQueryInputRevision; var nextQueryIntent = checked(queryIntent + 1);
        var operation = journalOperationRevision; var handoffOperation = checked(operation + 1);
        var readOperation = checked(handoffOperation + 1);
        var targetRoute = NavigationItems.First(item => item.Section == ShellSection.Journal);
        var marked = false; var clearingPane = false; var reserved = false; var projected = false; var reading = false;
        bool Current()
        {
            if (!IsJournalActor || !ReferenceEquals(statusPresentationActor, actor) || !ReferenceEquals(JournalStore, store) ||
                !IsLatestCalendarRange(request) || !ReferenceEquals(request.SourceSnapshot, source) ||
                !OwnsCalendarRangeSelection(selection) || editor != journalEditorRevision ||
                !ReferenceEquals(journalSelectedOriginal, original) || journalCreationOperation != creation ||
                journalDirty || journalWriteUncertain || journalOriginalNeedsReview ||
                journalDraftProfileEpoch is not null && journalDraftProfileEpoch != epoch ||
                (reading ? journalOperationRevision != handoffOperation && journalOperationRevision != readOperation :
                    journalOperationRevision != (reserved ? handoffOperation : operation)) ||
                !ReferenceEquals(journalLinkedSourceQuery,projected ? null : oldSourceQuery) ||
                journalQueryInputRevision != (projected ? nextQueryIntent : queryIntent) ||
                journalSearch != (projected ? "" : oldSearch) || journalFrom != (projected ? date : oldFrom) ||
                journalThrough != (projected ? date : oldThrough)) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var originalPane = ReferenceEquals(selectedCompanionItem, companion) &&
                (pane == companionIntent || clearingPane && pane == nextCompanionIntent);
            var clearedPane = clearingPane && selectedCompanionItem is null && pane == nextCompanionIntent;
            if (ReferenceEquals(selectedNavigationItem, navigation) && journalRouteRevision == route &&
                calendarWorkspaceRouteRevision == calendarRoute && IsCurrentCalendarWorkspaceScope(scope) &&
                ReferenceEquals(calendarWorkspaceSnapshot, snapshot))
                return (nav == navigationIntent || marked && nav == nextNavigationIntent) &&
                    (marked ? clearedPane : originalPane || clearedPane);
            return marked && clearedPane && nav == nextNavigationIntent &&
                ReferenceEquals(selectedNavigationItem, targetRoute) && IsJournalWorkspaceVisible &&
                journalRouteRevision == nextRoute && calendarWorkspaceRouteRevision == nextCalendarRoute;
        }
        void MarkCompanionClear() { if (!clearingPane && Current()) clearingPane = true; }
        void MarkHandoff()
        {
            if (!marked && Current() && selectedCompanionItem is null &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == nextCompanionIntent)
                marked = true;
        }
        // Ready can precede physical cleanup. This is the actual captured range receipt.
        var receipt = await request.Completion.Task;
        if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current()) return;
        Exception? first = null;
        journalOperationRevision = handoffOperation; reserved = true;
        // The original route callback skips its ordinary auto-load while this existing slot is busy.
        journal = journal with { IsBusy = true };
        try
        {
            NotifyJournal();
            if (!Current()) return;
            OpenJournalWorkspaceOwned(Current, MarkHandoff, MarkCompanionClear);
            if (!marked || !Current() || !IsJournalWorkspaceVisible) return;
            // Close only clean presentation; retain every original draft, creation and ACK field.
            journalSearch = ""; journalFrom = journalThrough = date;
            SetJournalLinkedSourceQuery(null); projected = true;
            journal = journal with { EditorOpen = false, Sources = Array.Empty<JournalSourceRow>() };
            NotifyJournal(nameof(JournalSearch), nameof(JournalFrom), nameof(JournalThrough), nameof(JournalLinkTarget));
            if (!Current()) return;
            journal = journal with { IsBusy = false };
            // No callbacks occur between admitting this one successor and the original read capture.
            reading = true;
            await RunJournalReadAsync(0, false, reloadSelected: false, appliedQuery: query,
                applyIf: Current, expectedDatabaseEpoch: epoch);
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (!reading && journalOperationRevision == handoffOperation)
            {
                journal = journal with { IsBusy = false };
                if (IsJournalActor && IsJournalWorkspaceVisible)
                    try
                    {
                        var superseded = !Current();
                        NotifyJournal();
                        // A newer route whose ordinary load was held by this slot resumes
                        // through that existing route owner, never through the captured day query.
                        if (superseded && journalOperationRevision == handoffOperation &&
                            !journal.IsBusy && journalReadProfileEpoch is null)
                            LoadCurrentJournalWorkspaceRoute(selectedNavigationItem);
                    }
                    catch (Exception error) { first ??= error; }
            }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    });

    // The configured supplier, not this presentation owner, authenticates the
    // observation and owns the existing-key all-writer interval. These fields
    // retain actual receivers/outcomes; equal record labels grant no authority.
    private IObservedDocumentState<JournalUnfinishedWorkPayload>? journalRecoveryObservation;
    private IObservedDocumentState<JournalUnfinishedWorkPayload>? journalRecoveryBoundCheckpoint;
    private JournalUnfinishedOrigin? journalRecoveryBoundOrigin;
    private JournalUnfinishedSaveFacts? journalRecoveredSaveFacts;
    private IAsyncDisposable? journalRecoveryRetainedOperation;
    private ProfileDocumentMutationOwnership.MutationSettlement? journalRecoveryRetainedSettlement;
    private Exception? journalRecoveryStorageFailure;
    private string journalRecoveryStatus = "";

    public bool IsJournalRecoveryConfigured => journalUnfinishedWorkService?.IsConfiguredForCurrentProfile == true;
    public bool HasKeptJournal => journalRecoveryObservation?.Record.State == VersionedDocumentState.Active;
    // Explicit manual inspection remains available while an automatic source
    // is held. Its point result cannot hide an older, still-owned checkpoint
    // failure or turn shutdown uncertainty into a success message.
    public string JournalRecoveryStatus => journalOrdinaryCloseRefused
        ? JournalText("recovery-close-held")
        : (journalAutoHeld || journalAutoFailure is not null || journalAutoCheckpoint is { Held: true } ||
            HasUnsettledJournalRecovery)
            ? JournalText("recovery-held") : journalRecoveryStatus;
    private bool HasUnsettledJournalRecovery =>
        journalRecoveryStorageFailure is not null || journalRecoveryRetainedOperation is not null;
    public bool CanCheckKeptJournal => CanRefreshJournal && !journalNotificationDebt &&
        journalAutoReader is not { Returned: false } &&
        IsJournalRecoveryConfigured && !HasUnsettledJournalRecovery;
    public bool CanKeepJournal => CanCheckKeptJournal && journal.EditorOpen;
    public bool CanResumeKeptJournal => CanCheckKeptJournal && !journal.EditorOpen && !journalDirty && !journalWriteUncertain;
    public bool CanDiscardKeptJournal => CanResumeKeptJournal && HasKeptJournal;

    private IObservedDocumentState<JournalUnfinishedWorkPayload>? CaptureBoundJournalCheckpoint(JournalUnfinishedOwnerCapture capture) =>
        ReferenceEquals(journalRecoveryObservation, journalRecoveryBoundCheckpoint) &&
        journalRecoveryObservation?.Record.State == VersionedDocumentState.Active &&
        journalRecoveryBoundOrigin == capture.Editor.Origin ? journalRecoveryBoundCheckpoint : null;

    private void UnbindJournalRecoveryEditor()
    {
        journalRecoveryBoundCheckpoint = null; journalRecoveryBoundOrigin = null;
        journalRecoveredSaveFacts = null;
    }

    // The original UI action owns the whole coalesced update. Enroll this SAME
    // exact Core operation in its real product participant BEFORE Start; only
    // this protected operation enters the original writer/queue/close sequence.
    private async Task<TResult> RunJournalRecoveryOperationAsync<TResult>(IOriginalDocumentOperation<TResult> operation,
        ProfileDocumentMutationOwnership.MutationSettlement? originalSettlement = null)
        where TResult : class
    {
        journalRecoveryRetainedOperation = operation;
        var settlement = originalSettlement ?? new ProfileDocumentMutationOwnership.MutationSettlement();
        journalRecoveryRetainedSettlement = settlement;
        try
        {
            var returned = await ProfileDocumentMutationOwnership.RunConditionalDocumentOperationAsync(
                journalUnfinishedWorkService, operation, settlement);
            journalRecoveryRetainedOperation = null; journalRecoveryRetainedSettlement = null;
            return returned;
        }
        catch (Exception error)
        {
            journalRecoveryStorageFailure = error;
            throw;
        }
    }

    internal async Task<bool> PrepareJournalOrdinaryDesktopCloseAsync()
    {
        RequireIndependentBackgroundOwnedWorkClose(); // never join the action that called us
        if (!Dispatcher.UIThread.CheckAccess() || journalOrdinaryClosePreparing) return false;
        if (!HasJournalAutomaticRecoveryPending && (!journal.EditorOpen || !journalDirty && !journalWriteUncertain))
        { journalOrdinaryCloseRefused = false; journalOrdinaryClosePreparing = true;
            journalOrdinaryCloseConsumed = false; return true; }
        if (!IsJournalActor || journal.IsBusy || CaptureJournalUnfinishedEditor() is not { } capture) return false;
        journalOrdinaryCloseRefused = false;
        journalOrdinaryClosePreparing = true;
        journalOrdinaryCloseConsumed = false;
        journalOrdinaryCloseCapture = capture;
        var ready = false;
        try
        {
            NotifyJournal(); // show the same original editor guard before the real await
            QueueJournalAutomaticRecovery(capture);
            if (!await JoinJournalAutomaticRecoveryAsync(capture)) return false;
            ready = IsExactJournalInputKept(capture) && !HasJournalAutomaticRecoveryPending;
            return ready;
        }
        finally
        {
            if (!ready)
            {
                journalOrdinaryClosePreparing = false; journalOrdinaryCloseCapture = null;
                journalOrdinaryCloseRefused = true;
                journalRecoveryStatus = JournalText("recovery-close-held");
                if (IsJournalActor) NotifyJournal();
            }
        }
    }

    // Callback-free final consumption on the same UI actor, immediately before
    // the App's existing shared shutdown admission. It grants no native close.
    internal bool TryConsumeJournalOrdinaryDesktopClose()
    {
        if (!Dispatcher.UIThread.CheckAccess() || !journalOrdinaryClosePreparing || journalOrdinaryCloseConsumed) return false;
        var ready = journalOrdinaryCloseCapture is not { } capture
            ? !HasJournalAutomaticRecoveryPending && (!journal.EditorOpen || !journalDirty && !journalWriteUncertain)
            : OwnsJournalUnfinishedEditorCapture(capture, capture.OperationRevision) &&
                IsExactJournalInputKept(capture) && !HasJournalAutomaticRecoveryPending;
        if (ready) journalOrdinaryCloseConsumed = true;
        return ready;
    }

    internal void ReleaseJournalOrdinaryDesktopClose()
    {
        journalOrdinaryClosePreparing = false; journalOrdinaryCloseConsumed = false; journalOrdinaryCloseCapture = null;
        if (IsJournalActor) NotifyJournal();
    }

    private async Task RunJournalRecoveryActionAsync(Func<Func<bool>, Task> action)
    {
        if (!CanCheckKeptJournal || journalUnfinishedWorkService is not { } service ||
            JournalStore is not { } store || statusPresentationActor is not { } actor) return;
        var route = journalRouteRevision; var edit = journalEditorRevision;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var original = journalSelectedOriginal; var creation = journalCreationOperation;
        var epoch = journalDraftProfileEpoch; var readEpoch = journalReadProfileEpoch;
        var title = journalDraftTitle; var body = journalDraftBody; var date = journalDraftDate;
        var initialMail = journalInitialMailSource;
        var dirty = journalDirty; var uncertain = journalWriteUncertain; var review = journalOriginalNeedsReview;
        var open = journal.EditorOpen; var lastSave = journalLastExplicitSave; var recovered = journalRecoveredSaveFacts;
        var operation = checked(++journalOperationRevision);
        bool Current() => IsJournalActor && IsJournalWorkspaceVisible && service.IsConfiguredForCurrentProfile &&
            ReferenceEquals(service, journalUnfinishedWorkService) && ReferenceEquals(store, JournalStore) &&
            ReferenceEquals(actor, statusPresentationActor) && route == journalRouteRevision && edit == journalEditorRevision &&
            operation == journalOperationRevision && journal.IsBusy && !journalNotificationDebt &&
            ReferenceEquals(navigation, selectedNavigationItem) && ReferenceEquals(companion, selectedCompanionItem) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            ReferenceEquals(original, journalSelectedOriginal) && creation == journalCreationOperation &&
            epoch == journalDraftProfileEpoch && readEpoch == journalReadProfileEpoch &&
            title == journalDraftTitle && body == journalDraftBody && date == journalDraftDate && initialMail == journalInitialMailSource &&
            dirty == journalDirty && uncertain == journalWriteUncertain && review == journalOriginalNeedsReview &&
            open == journal.EditorOpen && ReferenceEquals(lastSave, journalLastExplicitSave) &&
            ReferenceEquals(recovered, journalRecoveredSaveFacts);
        Exception? first = null;
        journalOrdinaryCloseRefused = false;
        journal = journal with { IsBusy = true };
        try { NotifyJournal(); if (Current()) await action(Current); }
        catch (Exception error)
        {
            first = error;
            if (IsJournalActor && route == journalRouteRevision) journalRecoveryStatus = JournalText("recovery-held");
        }
        finally
        {
            if (operation == journalOperationRevision) journal = journal with { IsBusy = false };
            if (IsJournalActor && IsJournalWorkspaceVisible)
                try { NotifyJournal(); } catch (Exception error) { first ??= error; }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private async Task<IObservedDocumentState<JournalUnfinishedWorkPayload>?> ReadJournalCheckpointAsync(Func<bool> current)
    {
        if (!current() || journalUnfinishedWorkService is not { } service) return null;
        var operation = service.Store.ReserveRead();
        var outcome = await RunJournalRecoveryOperationAsync(operation);
        if (!current()) return null;
        if (outcome.Disposition != DocumentReadDisposition.Observed || outcome.Observation is not { } observed)
        { journalRecoveryStatus = JournalText("recovery-held"); return null; }
        journalRecoveryObservation = observed;
        journalRecoveryStatus = JournalText(observed.Record.State == VersionedDocumentState.Active ? "recovery-found" : "recovery-empty");
        return observed;
    }

    [RelayCommand(CanExecute = nameof(CanCheckKeptJournal))]
    private Task CheckKeptJournalAsync() => StartJournalActionOwned(() => RunJournalRecoveryActionAsync(async current =>
    { _ = await ReadJournalCheckpointAsync(current); }));

    [RelayCommand(CanExecute = nameof(CanKeepJournal))]
    private Task KeepJournalAsync()
    {
        if (!CanKeepJournal || CaptureJournalUnfinishedEditor() is not { } capture) return Task.CompletedTask;
        JournalUnfinishedWorkPayload payload;
        try { payload = CaptureJournalUnfinishedPayload(capture); }
        catch (ArgumentException) { journalRecoveryStatus = JournalText("recovery-unsupported-input"); NotifyJournal(); return Task.CompletedTask; }
        catch (InvalidDataException) { journalRecoveryStatus = JournalText("recovery-unsupported-input"); NotifyJournal(); return Task.CompletedTask; }
        // Capture raw input before the original action's first notification.
        return StartJournalActionOwned(() => RunJournalRecoveryActionAsync(async current =>
        {
            var expected = journalRecoveryObservation ?? await ReadJournalCheckpointAsync(current);
            if (!current() || expected is null || journalUnfinishedWorkService is not { } service) return;
            if (expected.Record.State == VersionedDocumentState.Active &&
                expected.Record.ImmutablePayload?.Editor.Origin != payload.Editor.Origin &&
                !ReferenceEquals(expected, journalRecoveryBoundCheckpoint))
            { journalRecoveryStatus = JournalText("recovery-other-note"); return; }
            var identity = expected.Record.State == VersionedDocumentState.Active ? expected.Record.RecordIdentity! : Guid.NewGuid().ToString("N");
            var operation = service.Store.ReserveReplace(expected, identity, payload);
            var outcome = await RunJournalRecoveryOperationAsync(operation);
            if (!current()) return;
            if (outcome.Disposition != DocumentChangeDisposition.ReplacedVerified ||
                !ReferenceEquals(outcome.MatchedOriginal, expected) || outcome.PublishedAndVerified is not { Record.State: VersionedDocumentState.Active } published)
            { journalRecoveryStatus = JournalText("recovery-changed"); return; }
            journalRecoveryObservation = journalRecoveryBoundCheckpoint = published;
            journalRecoveryBoundOrigin = payload.Editor.Origin;
            SatisfyJournalAutomaticCapture(capture);
            journalRecoveryStatus = JournalText("recovery-kept");
        }));
    }

    private sealed record JournalRecoveryResumeSource(JournalEntrySnapshot? Original, string? CreationOperation);

    private async Task<JournalRecoveryResumeSource?> ObserveJournalResumeSourceAsync(JournalUnfinishedWorkPayload payload,
        ILocalJournalStore store, Func<bool> current)
    {
        var origin = payload.Editor.Origin;
        if (payload.WriteUncertain && !payload.WriteUncertaintyBelongsToLastExplicitSave) return null;
        // This is the ordinary original transaction/startup route, not a cold
        // or nonmigrating open. The same-read profile also covers empty ranges.
        var profile = await store.ReadJournalRangeAsync(new JournalQuery(), new PageRequest(0, 1), CancellationToken.None);
        if (!current() || profile.DatabaseEpoch != origin.DatabaseEpoch) return null;
        var save = payload.LastExplicitSave is { } submitted && submitted.SubmittedEditor.Origin == origin ? submitted : null;
        if (origin.OriginalEntry is { } version)
        {
            var fresh = await store.GetJournalEntryAsync(version.EntryId, CancellationToken.None);
            if (!current() || fresh is null || fresh.Entry.DeletedAtUtc is not null ||
                fresh.Version.DatabaseEpoch != origin.DatabaseEpoch || fresh.Entry.Incarnation != version.Incarnation) return null;
            var knownReturnedVersion = save is { ReturnedDisposition: JournalMutationDisposition.Acknowledged } ? save.ReturnedEntryVersion : null;
            return fresh.Version == version || knownReturnedVersion is not null && fresh.Version == knownReturnedVersion
                ? new(fresh, null) : null;
        }
        var creation = origin.CreationOperationId!;
        if (save is null)
        {
            var existing = await store.GetJournalEntryAsync("journal-" + creation, CancellationToken.None);
            return current() && existing is null ? new(null, creation) : null;
        }
        var submittedMail = save.SubmittedEditor.InitialMailSource;
        if (submittedMail is not null && store is not ILocalJournalInitialMailSourceStore) return null;
        var relation = submittedMail is null
            ? await store.ObserveJournalCreationAsync(origin.DatabaseEpoch, creation, save.SubmittedDraft, CancellationToken.None)
            : await ((ILocalJournalInitialMailSourceStore)store).ObserveJournalCreationWithInitialMailSourceAsync(
                origin.DatabaseEpoch, creation, save.SubmittedDraft, submittedMail, CancellationToken.None);
        if (!current() || relation.DatabaseEpoch != origin.DatabaseEpoch || relation.CreationOperationId != creation ||
            relation.SubmittedDraft != save.SubmittedDraft || relation.InitialMailSource != submittedMail) return null;
        if (relation.Disposition == JournalCreationReadDisposition.Absent && relation.Entry is null) return new(null, creation);
        if (relation.Disposition != JournalCreationReadDisposition.ExactSubmissionPresent || relation.Entry is not { } original ||
            original.Entry.DeletedAtUtc is not null) return null;
        var knownVersion = save.ReturnedDisposition == JournalMutationDisposition.Acknowledged ? save.ReturnedEntryVersion : null;
        // A pending initial link may become a saved link only when the same actual creation retained it.
        // Do not drop a different recovered current source or demand that the once-saved Mail still exists.
        if (payload.Editor.InitialMailSource is { } currentMail &&
            (currentMail != submittedMail || !original.Links.Any(link => link.Source == currentMail))) return null;
        var unchangedSubmission = original.Version.Revision == 0 && original.Entry.LocalDate == save.SubmittedDraft.LocalDate &&
            original.Entry.Title == save.SubmittedDraft.Title && original.Entry.Body == save.SubmittedDraft.Body;
        return knownVersion is not null && original.Version == knownVersion || unchangedSubmission ? new(original, null) : null;
    }

    [RelayCommand(CanExecute = nameof(CanResumeKeptJournal))]
    private Task ResumeKeptJournalAsync()
    {
        if (!CanResumeKeptJournal) return Task.CompletedTask;
        return StartJournalActionOwned(() => RunJournalRecoveryActionAsync(async current =>
        {
        var observed = await ReadJournalCheckpointAsync(current);
        if (!current() || observed?.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } borrowed } ||
            JournalStore is not { } store) return;
        var payload = JournalUnfinishedWorkCodec.CaptureImmutablePayload(borrowed);
        var source = await ObserveJournalResumeSourceAsync(payload, store, current);
        if (!current()) return;
        if (source is null) { journalRecoveryStatus = JournalText("recovery-original-changed"); return; }
        if (source.Original is { } original) LoadJournalDraft(original);
        else
        {
            journalSelectedOriginal = null; journalCreationOperation = source.CreationOperation;
            journalDraftProfileEpoch = payload.Editor.Origin.DatabaseEpoch;
        }
        // One callback-free publication. It does not create a Journal entry,
        // reconstruct an ACK/Exception, or replay any submitted change.
        journalDraftTitle = payload.Editor.Title; journalDraftBody = payload.Editor.Body; journalDraftDate = payload.Editor.RawLocalDate;
        journalInitialMailSource = source.Original is null ? payload.Editor.InitialMailSource : null;
        checked { journalEditorRevision++; }
        journalReadProfileEpoch = payload.Editor.Origin.DatabaseEpoch;
        journalDirty = payload.Editor.WasDirty || source.Original is null ||
            source.Original.Entry.Title != journalDraftTitle || source.Original.Entry.Body != journalDraftBody ||
            source.Original.Entry.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) != journalDraftDate;
        journalOriginalNeedsReview = payload.Editor.OriginalNeedsReview;
        journalWriteUncertain = false; journalUncertainExplicitSave = null;
        journalAcknowledgedResult = null; journalLastExplicitSave = null;
        journalRecoveredSaveFacts = payload.LastExplicitSave;
        journalRecoveryBoundCheckpoint = observed;
        journalRecoveryBoundOrigin = new(payload.Editor.Origin.DatabaseEpoch, source.CreationOperation,
            source.Original is { } selected ? selected.Version with { } : null);
        journal = journal with { EditorOpen = true, HasSavedEntry = source.Original is not null, Sources = Array.Empty<JournalSourceRow>() };
        journalRecoveryStatus = JournalText("recovery-resumed");
        var route = journalRouteRevision; var edit = journalEditorRevision; var operation = journalOperationRevision;
        PublishJournalSourceClaims(() => IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision &&
            edit == journalEditorRevision && operation == journalOperationRevision && ReferenceEquals(source.Original, journalSelectedOriginal));
        NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
        }));
    }

    private async Task<bool> RetireJournalCheckpointAsync(IObservedDocumentState<JournalUnfinishedWorkPayload> expected, Func<bool> current)
    {
        if (!current() || journalUnfinishedWorkService is not { IsConfiguredForCurrentProfile: true } service ||
            HasUnsettledJournalRecovery) return false;
        var operation = service.Store.ReserveRetire(expected);
        var outcome = await RunJournalRecoveryOperationAsync(operation);
        // Retain the real result even if presentation was revoked while awaiting.
        var retired = (outcome.Disposition is DocumentChangeDisposition.RetiredVerified or DocumentChangeDisposition.AlreadyRetiredVerified) &&
            ReferenceEquals(outcome.MatchedOriginal, expected) && outcome.PublishedAndVerified is { Record.State: VersionedDocumentState.Retired };
        if (current())
        {
            if (retired)
            {
                journalRecoveryObservation = outcome.PublishedAndVerified;
                journalRecoveryBoundCheckpoint = null; journalRecoveryBoundOrigin = null;
                journalRecoveryStatus = JournalText("recovery-retired");
            }
            else journalRecoveryStatus = JournalText("recovery-changed");
        }
        return retired;
    }

    [RelayCommand(CanExecute = nameof(CanDiscardKeptJournal))]
    private Task DiscardKeptJournalAsync()
    {
        if (!CanDiscardKeptJournal) return Task.CompletedTask;
        return StartJournalActionOwned(() => RunJournalRecoveryActionAsync(async current =>
        {
            var expected = journalRecoveryObservation;
            if (current() && expected?.Record.State == VersionedDocumentState.Active)
                _ = await RetireJournalCheckpointAsync(expected, current);
        }));
    }

    private bool CanChooseJournalCalendarPreview(CalendarPresentationSnapshot? snapshot)
    {
        if (!CanOpenJournalWorkspace || JournalStore is null || journal.IsBusy || calendarEditLoading ||
            calendarMutationBusy || calendarMutationHeld || snapshot is not { State: CalendarPresentationState.Ready,
                Scope: CalendarWorkspaceScope scope, SelectedEntryPayload: CalendarEventViewModel row } ||
            !ReferenceEquals(snapshot, calendarWorkspaceSnapshot) || !IsCurrentCalendarWorkspaceScope(scope) ||
            !ReferenceEquals(row, SelectedCalendarEvent) || calendarWorkspaceData is not { } data ||
            !ReferenceEquals(data.Scope, scope) || !data.Rows.Any(item => ReferenceEquals(item, row)) ||
            row.OriginalRowObservation is not { } original ||
            calendarRangeCurrent is not { SourceSnapshot: { RowVersions: { } versions, DatabaseEpoch: { } epoch } source } request ||
            !ReferenceEquals(request.Workspace, scope) || !IsLatestCalendarRange(request) ||
            original.DatabaseEpoch != epoch || versions.Count != source.Events.Count) return false;
        try { LocalJournalInput.Identity(original.Version.EventId); LocalJournalInput.Hex(original.Version.Incarnation); }
        catch (ArgumentException) { return false; }
        // The display row and version must come from the original complete same-read source.
        for (var index = 0; index < source.Events.Count; index++)
            if (string.Equals(source.Events[index].Id, original.Version.EventId, StringComparison.Ordinal) &&
                versions[index] == original.Version) return true;
        return false;
    }

    private bool JournalCalendarSourceUnchanged(JournalCalendarPreview choice) => IsJournalActor &&
        ReferenceEquals(statusPresentationActor, choice.Actor) && ReferenceEquals(JournalStore, choice.Store) &&
        ReferenceEquals(selectedAccount, choice.Account) && selectedAccountSelectionIntentRevision == choice.AccountIntent &&
        ReferenceEquals(choice.Request.SourceSnapshot, choice.SourceSnapshot) &&
        IsLatestCalendarRange(choice.Request) && OwnsCalendarRangeSelection(choice.Selection);

    private bool OwnsJournalCalendarPreview(JournalCalendarPreview choice) =>
        ReferenceEquals(journalCalendarPreview, choice) && JournalCalendarSourceUnchanged(choice) &&
        IsJournalWorkspaceVisible && ReferenceEquals(selectedNavigationItem, choice.JournalRoute) &&
        journalRouteRevision == choice.RouteRevision && calendarWorkspaceRouteRevision == choice.CalendarRouteRevision &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] == choice.NavigationIntent &&
        selectedCompanionItem is null &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == choice.CompanionIntent;

    [RelayCommand(CanExecute = nameof(CanChooseJournalCalendarPreview))]
    private Task ChooseJournalCalendarPreviewAsync(CalendarPresentationSnapshot? snapshot) => StartJournalActionOwned(async () =>
    {
        if (!CanChooseJournalCalendarPreview(snapshot) || JournalStore is not { } store ||
            statusPresentationActor is not { } actor) return;
        var row = (CalendarEventViewModel)snapshot!.SelectedEntryPayload!;
        var original = row.OriginalRowObservation!;
        var source = new JournalCalendarReference(original.DatabaseEpoch, original.Version.EventId, original.Version.Incarnation);
        var request = calendarRangeCurrent!; var selection = CaptureCalendarRangeSelection();
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var route = journalRouteRevision; var calendarRoute = calendarWorkspaceRouteRevision;
        var priorChoice = journalCalendarPreview;
        var choice = new JournalCalendarPreview(row, source, request, selection, request.SourceSnapshot!, store, actor,
            selectedAccount, selectedAccountSelectionIntentRevision,
            NavigationItems.First(item => item.Section == ShellSection.Journal), checked(route + 1),
            checked(calendarRoute + 1), checked(navigationIntent + 1), checked(companionIntent + 1));
        var marked = false; var clearingPane = false;
        bool Current()
        {
            if (!ReferenceEquals(journalCalendarPreview, priorChoice) || !JournalCalendarSourceUnchanged(choice)) return false;
            var nav = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var pane = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            var originalPane = ReferenceEquals(selectedCompanionItem, companion) &&
                (pane == companionIntent || clearingPane && pane == choice.CompanionIntent);
            var clearedPane = clearingPane && selectedCompanionItem is null && pane == choice.CompanionIntent;
            if (ReferenceEquals(selectedNavigationItem, navigation) && journalRouteRevision == route &&
                calendarWorkspaceRouteRevision == calendarRoute && CanChooseJournalCalendarPreview(snapshot))
                return (nav == navigationIntent || marked && nav == choice.NavigationIntent) &&
                    (marked ? clearedPane : originalPane || clearedPane);
            // Only the original one navigation write may outlive Calendar's presentation close.
            return marked && clearedPane && nav == choice.NavigationIntent &&
                ReferenceEquals(selectedNavigationItem, choice.JournalRoute) && IsJournalWorkspaceVisible &&
                journalRouteRevision == choice.RouteRevision && calendarWorkspaceRouteRevision == choice.CalendarRouteRevision;
        }
        void MarkCompanionClear()
        {
            if (!clearingPane && Current()) clearingPane = true;
        }
        void MarkHandoff()
        {
            if (!marked && Current() && selectedCompanionItem is null &&
                filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == choice.CompanionIntent)
                marked = true;
        }
        // Ready presentation can precede physical finally. Wait only this original
        // request's complete receipt; no latest replacement or synthetic Task is used.
        var receipt = await request.Completion.Task;
        if (!receipt.IsComplete || !ReferenceEquals(receipt.Request, request) || !Current()) return;
        OpenJournalWorkspaceOwned(Current, MarkHandoff, MarkCompanionClear);
        if (!marked || !Current() || !ReferenceEquals(selectedNavigationItem, choice.JournalRoute)) return;
        SetJournalCalendarPreview(choice);
    });

    private void SetJournalCalendarPreview(JournalCalendarPreview? choice)
    {
        journalCalendarPreview = choice;
        // Use the existing notification-shape receipt, including nested choice changes.
        journal = journal with { };
        NotifyJournal();
    }

    [RelayCommand(CanExecute = nameof(CanClearJournalCalendarPreview))]
    private void ClearJournalCalendarPreview()
    {
        if (CanClearJournalCalendarPreview) SetJournalCalendarPreview(null);
    }

    [RelayCommand(CanExecute = nameof(CanFindJournalCalendarNotes))]
    private Task FindJournalCalendarNotesAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanFindJournalCalendarNotes || journalCalendarPreview is not { } captured) return;
        JournalQuery query;
        try
        {
            query = LocalJournalInput.Capture(new JournalQuery(journalSearch, ParseJournalOptionalDate(journalFrom),
                ParseJournalOptionalDate(journalThrough), journal.DeletedOnly) { LinkedCalendar = captured.Source });
        }
        catch (ArgumentException)
        { journal = journal with { Status = JournalText("invalid-input") }; NotifyJournal(); return; }
        var choice = new JournalLinkedSourceQuery(query.LinkedCalendar!, captured.Row.Summary);
        var previous = journalLinkedSourceQuery;
        var queryIntent = journalQueryInputRevision; var nextQueryIntent = checked(queryIntent + 1);
        var route = journalRouteRevision; var editor = journalEditorRevision;
        var original = journalSelectedOriginal; var creation = journalCreationOperation;
        var search = journalSearch; var from = journalFrom; var through = journalThrough;
        var operation = checked(journalOperationRevision + 1); var readOperation = checked(operation + 1);
        var projected = false; var reading = false;
        bool Current() => CanOpenJournalWorkspace && OwnsJournalCalendarPreview(captured) && journalRouteRevision == route &&
            journalEditorRevision == editor && ReferenceEquals(journalSelectedOriginal, original) &&
            journalCreationOperation == creation && !journal.EditorOpen && !journalDirty &&
            !journalWriteUncertain && !journalOriginalNeedsReview && journalSearch == search &&
            journalFrom == from && journalThrough == through && journal.DeletedOnly == query.DeletedOnly &&
            ReferenceEquals(journalLinkedSourceQuery, projected ? choice : previous) &&
            journalQueryInputRevision == (projected ? nextQueryIntent : queryIntent) &&
            (journalReadProfileEpoch is null || journalReadProfileEpoch == captured.Source.DatabaseEpoch) &&
            (reading ? journalOperationRevision == operation || journalOperationRevision == readOperation :
                journalOperationRevision == operation);
        journalOperationRevision = operation;
        journal = journal with { IsBusy = true };
        Exception? first = null;
        try
        {
            NotifyJournal();
            if (!Current()) return;
            var observed = await captured.Store.ObserveJournalSourceAsync(query.LinkedCalendar!, CancellationToken.None);
            if (!Current()) return;
            if (observed.Source != query.LinkedCalendar || observed.Disposition != JournalSourceDisposition.Available)
            { journal = journal with { Status = JournalText("calendar-notes-unavailable") }; NotifyJournal(); return; }
            SetJournalLinkedSourceQuery(choice); projected = true;
            NotifyJournal(nameof(JournalLinkTarget));
            if (!Current()) return;
            journal = journal with { IsBusy = false };
            reading = true;
            await RunJournalReadAsync(0, query.DeletedOnly, reloadSelected: false, appliedQuery: query,
                applyIf: Current, expectedDatabaseEpoch: captured.Source.DatabaseEpoch);
        }
        catch (Exception error) { first = error; }
        finally
        {
            first = FinishJournalLinkedSourceRead(reading, operation, route, Current, first);
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    });

    [RelayCommand(CanExecute = nameof(CanLinkChosenJournalCalendar))]
    private Task LinkChosenJournalCalendarAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanLinkChosenJournalCalendar || journalCalendarPreview is not { } choice || journalSelectedOriginal is not { } original) return;
        await LinkJournalCalendarSourceAsync(original, choice.Source,
            () => OwnsJournalCalendarPreview(choice) && journalReadProfileEpoch == choice.Source.DatabaseEpoch,
            CanLinkChosenJournalCalendar);
    });


    public JournalWorkspaceState Journal => journal;
    public bool IsJournalSection => selectedNavigationItem.Section == ShellSection.Journal;
    public bool IsJournalWorkspaceVisible => IsJournalSection && IsStartupComplete && IsMailWorkspaceVisible;
    public bool IsJournalRailItemActive => IsJournalSection;
    public bool IsJournalRailItemVisible => true;
    public Thickness JournalWorkspaceMargin => new(DesignMetrics.GapMedium);
    public double JournalBodyMaximumHeight => AdaptiveLayoutBreakpoints.Default.BaseScrollableContentHeight;
    public string JournalCountCaption => ShellLocalization.Format("journal.count",
        [SafeTextFormatter.Value(journal.Total, CultureInfo.CurrentCulture, "N0")]).Text;
    private bool IsJournalActor => statusPresentationActor is { IsCurrentActor: true, IsHeadless: false } &&
        Dispatcher.UIThread.CheckAccess() && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed);
    public bool CanOpenJournalWorkspace => AllowsAppEffect(TapalAppEffect.LocalTaskJournal) && IsJournalActor && IsStartupComplete && !IsFirstRunOnboardingActive;
    public bool CanRefreshJournal => IsJournalActor && IsJournalWorkspaceVisible && JournalStore is not null && !journal.IsBusy && !journalOrdinaryClosePreparing;
    public bool CanChangeJournal => CanRefreshJournal && !journalNotificationDebt && !journalWriteUncertain && journalReadProfileEpoch is not null;
    public bool CanSaveJournal => CanChangeJournal && !journalOriginalNeedsReview && journal.EditorOpen && journalSelectedOriginal?.Entry.DeletedAtUtc is null &&
        journalDraftProfileEpoch is not null && journalDraftProfileEpoch == journalReadProfileEpoch;
    public bool CanDeleteJournal => CanChangeJournal && journal.EditorOpen && !journalOriginalNeedsReview && journalSelectedOriginal is { Entry.DeletedAtUtc: null } original &&
        original.Version.DatabaseEpoch == journalReadProfileEpoch && !journalDirty;
    public bool CanRestoreJournal => CanChangeJournal && journal.EditorOpen && !journalOriginalNeedsReview && journalSelectedOriginal is { Entry.DeletedAtUtc: not null } original &&
        original.Version.DatabaseEpoch == journalReadProfileEpoch && !journalDirty;
    public bool CanNewJournal => CanChangeJournal && !journalDirty && journalReadProfileEpoch is not null;
    public bool CanNewJournalFromSelectedMail => CanNewJournal && CaptureTaskMailSelection() is not null;
    public bool CanFindJournalMailNotes => CanOpenJournalWorkspace && CanChangeJournal && !journal.EditorOpen &&
        !journalDirty && !journalOriginalNeedsReview && CaptureTaskMailSelection() is not null;
    public bool HasJournalPendingMailSource => journal.EditorOpen && journalInitialMailSource is not null;
    public bool CanRemoveJournalInitialMailSource => CanChangeJournal && journal.EditorOpen &&
        journalSelectedOriginal is null && journalInitialMailSource is not null;
    public bool CanPreviousJournalPage => CanChangeJournal && journal.AppliedQuery is not null && journal.Offset > 0;
    public bool CanNextJournalPage => CanChangeJournal && journal.AppliedQuery is not null && journal.HasMore;
    public bool CanDiscardJournal => CanRefreshJournal && journal.EditorOpen && !journalWriteUncertain;
    public bool CanCloseJournalEditor => CanRefreshJournal && journal.EditorOpen && !journalDirty && !journalWriteUncertain;
    public bool CanLinkJournalDate => CanChangeJournal && journal.EditorOpen && !journalOriginalNeedsReview && journalSelectedOriginal is { Entry.DeletedAtUtc: null } original &&
        original.Version.DatabaseEpoch == journalReadProfileEpoch && !journalDirty;
    public bool CanLinkJournalMail => CanLinkJournalDate && CaptureTaskMailSelection() is not null;
    public bool CanLinkReviewedJournalCalendar => CanLinkJournalDate && CaptureJournalCalendarReference() is not null;
    public bool CanLinkJournalEntry => CanLinkJournalDate && journalLinkTarget is { Deleted: false } target &&
        journal.Entries.Any(item => ReferenceEquals(item, target));
    public bool IsJournalEntryDeleted => journalSelectedOriginal?.Entry.DeletedAtUtc is not null;
    public JournalEntryRow? JournalLinkTarget
    {
        get => journalLinkTarget;
        set
        {
            if (!CanChangeJournal || value is not null && !journal.Entries.Any(item => ReferenceEquals(item, value))) return;
            journalLinkTarget = value; NotifyJournal(nameof(JournalLinkTarget));
        }
    }
    public string JournalDraftTitle { get => journalDraftTitle; set => StoreJournalText(ref journalDraftTitle, value, nameof(JournalDraftTitle), editor: true); }
    public string JournalDraftBody { get => journalDraftBody; set => StoreJournalText(ref journalDraftBody, value, nameof(JournalDraftBody), editor: true); }
    public string JournalDraftDate { get => journalDraftDate; set => StoreJournalText(ref journalDraftDate, value, nameof(JournalDraftDate), editor: true); }
    public string JournalSearch { get => journalSearch; set => StoreJournalText(ref journalSearch, value, nameof(JournalSearch)); }
    public string JournalFrom { get => journalFrom; set => StoreJournalText(ref journalFrom, value, nameof(JournalFrom)); }
    public string JournalThrough { get => journalThrough; set => StoreJournalText(ref journalThrough, value, nameof(JournalThrough)); }

    // Native pickers project the original civil-date text. Null/equal binding echoes
    // leave that text intact; removing a filter requires its explicit Clear action.
    public DateTime? JournalDraftDay
    {
        get => JournalDay(journalDraftDate);
        set { if (ChangedJournalDay(value, journalDraftDate) is { } text) JournalDraftDate = text; }
    }
    public DateTime? JournalFromDay
    {
        get => JournalDay(journalFrom);
        set { if (ChangedJournalDay(value, journalFrom) is { } text) JournalFrom = text; }
    }
    public DateTime? JournalThroughDay
    {
        get => JournalDay(journalThrough);
        set { if (ChangedJournalDay(value, journalThrough) is { } text) JournalThrough = text; }
    }

    private static DateTime? JournalDay(string text)
    {
        try { return ParseJournalOptionalDate(text)?.ToDateTime(TimeOnly.MinValue); }
        catch (ArgumentException) { return null; }
    }

    private static string? ChangedJournalDay(DateTime? value, string current)
    {
        if (value is not { } selected || JournalDay(current) == selected.Date) return null;
        return DateOnly.FromDateTime(selected).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private bool CanClearJournalDateFilter(string text) => CanRefreshJournal &&
        !journalNotificationDebt && !journalWriteUncertain && text.Length != 0;
    public bool CanClearJournalFrom => CanClearJournalDateFilter(journalFrom);
    public bool CanClearJournalThrough => CanClearJournalDateFilter(journalThrough);

    [RelayCommand(CanExecute = nameof(CanClearJournalFrom))]
    private void ClearJournalFrom()
    {
        if (CanClearJournalFrom) JournalFrom = "";
    }

    [RelayCommand(CanExecute = nameof(CanClearJournalThrough))]
    private void ClearJournalThrough()
    {
        if (CanClearJournalThrough) JournalThrough = "";
    }

    private string JournalText(string key) => ShellLocalization["journal." + key].Text;

    private void StoreJournalText(ref string field, string? value, string property, bool editor = false)
    {
        if (!CanRefreshJournal || journalNotificationDebt || journalWriteUncertain) return;
        value ??= "";
        var maximum = property switch
        {
            nameof(JournalDraftBody) => LocalJournalInput.MaximumBodyCharacters,
            nameof(JournalDraftTitle) => LocalJournalInput.MaximumTitleCharacters,
            nameof(JournalSearch) => LocalJournalInput.MaximumSearchCharacters,
            _ => 10 // The three invariant civil-date input fields.
        };
        // A changed rejected query input is also newer intent; raw text still obeys its original bound.
        // Equal native binding echoes remain no-op, including their intent revision.
        if (!editor && field != value) checked { journalQueryInputRevision++; }
        if (value.Length > maximum)
        { journal = journal with { Status = JournalText("invalid-input") }; NotifyJournal(property); return; }
        if (field == value) return;
        field = value;
        if (editor)
        {
            checked { journalEditorRevision++; } journalDirty = true;
            QueueJournalAutomaticRecovery(); // raw assignment/capture precedes the original notification
        }
        NotifyJournal(property);
    }

    private void NotifyJournal(params string[] properties) => NotifyJournalCore(recover: false, properties);

    private void NotifyJournalCore(bool recover, params string[] properties)
    {
        // Commit the owned shape before callbacks. Any failed/equal reentrant notification
        // keeps effects held until the explicit Refresh re-publishes the current shape.
        var priorDebt = journalNotificationDebt;
        journalNotificationDebt = true;
        var route = journalRouteRevision; var edit = journalEditorRevision;
        var operation = journalOperationRevision; var shape = journal;
        Exception? first = null;
        foreach (var property in properties.Concat([nameof(Journal), nameof(IsJournalEntryDeleted), nameof(JournalCountCaption),
            nameof(JournalDraftDay), nameof(JournalFromDay), nameof(JournalThroughDay),
            nameof(HasJournalCalendarPreview), nameof(JournalCalendarPreviewCaption), nameof(IsJournalCalendarPreviewCurrent),
            nameof(HasJournalLinkedSourceQuery), nameof(JournalLinkedSourceQueryCaption), nameof(IsJournalRecoveryConfigured),
            nameof(HasKeptJournal), nameof(JournalRecoveryStatus), nameof(CanRefreshJournal), nameof(HasJournalPendingMailSource)]))
            try { OnPropertyChanged(property); } catch (Exception error) { first ??= error; }
        if (first is null && IsJournalActor && route == journalRouteRevision && edit == journalEditorRevision &&
            operation == journalOperationRevision && ReferenceEquals(shape, journal) && (!priorDebt || recover))
            journalNotificationDebt = false;
        foreach (var command in new IRelayCommand[]
        {
            OpenJournalWorkspaceCommand, RefreshJournalCommand, SaveJournalCommand, DeleteJournalCommand, RestoreJournalCommand,
            NewJournalCommand, NewJournalFromSelectedMailCommand, FindJournalMailNotesCommand, RemoveJournalInitialMailSourceCommand,
            DiscardJournalCommand, LinkJournalDateCommand, LinkJournalMailCommand,
            ChooseJournalTaskCommand, LinkJournalTaskCommand, ChooseJournalPeerChatCommand,
            FindTaskJournalNotesCommand, FindPeerChatJournalNotesCommand, ClearJournalLinkedSourceQueryCommand,
            OpenCalendarDayJournalCommand, ChooseJournalCalendarPreviewCommand, FindJournalCalendarNotesCommand,
            LinkChosenJournalCalendarCommand, ClearJournalCalendarPreviewCommand,
            LinkReviewedJournalCalendarCommand, LinkJournalEntryCommand, OpenJournalEntryCommand,
            OpenJournalSourceCommand, UnlinkJournalSourceCommand, SearchJournalCommand, ShowDeletedJournalCommand,
            PreviousJournalPageCommand, NextJournalPageCommand, CloseJournalEditorCommand,
            ClearJournalFromCommand, ClearJournalThroughCommand, CheckKeptJournalCommand, KeepJournalCommand,
            ResumeKeptJournalCommand, DiscardKeptJournalCommand
        })
            try { command.NotifyCanExecuteChanged(); } catch (Exception error) { first ??= error; journalNotificationDebt = true; }
        if (!IsJournalActor || route != journalRouteRevision || edit != journalEditorRevision ||
            operation != journalOperationRevision || !ReferenceEquals(shape, journal)) journalNotificationDebt = true;
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    // Delegate to the one installed full local-action accounting/close owner.
    // It supplies custody only; every Journal actor, route, draft and source check remains here.
    private Task StartJournalActionOwned(Func<Task> producer) => StartCalendarEditMutationOwned(producer);

    [RelayCommand(CanExecute = nameof(CanOpenJournalWorkspace))]
    private void OpenJournalWorkspace() => OpenJournalWorkspaceOwned();

    private void OpenJournalWorkspaceOwned(Func<bool>? current = null, Action? beforeNavigation = null,
        Action? beforeCompanionClear = null)
    {
        bool MayOpen() => CanOpenJournalWorkspace && (current?.Invoke() ?? true) && CanOpenJournalWorkspace;
        if (!MayOpen()) return;
        EnsureContentWorkspaceVisible();
        if (!MayOpen()) return;
        beforeCompanionClear?.Invoke();
        if (!MayOpen()) return;
        if (current is null) SelectedCompanionItem = null;
        else if (!SetFilesSurfaceProperty(ref selectedCompanionItem, null,
                     FilesSurfaceProperty.SelectedCompanionItem, nameof(SelectedCompanionItem),
                     OnSelectedCompanionItemChanged, current)) return;
        if (!MayOpen() || SelectedCompanionItem is not null) return;
        var route = NavigationItems.First(item => item.Section == ShellSection.Journal);
        if (ReferenceEquals(selectedNavigationItem, route)) _ = RefreshJournalAsync();
        else
        {
            beforeNavigation?.Invoke();
            if (!MayOpen() || SelectedCompanionItem is not null) return;
            if (current is null) SelectedNavigationItem = route;
            else _ = SetFilesSurfaceProperty(ref selectedNavigationItem, route,
                FilesSurfaceProperty.SelectedNavigationItem, nameof(SelectedNavigationItem),
                OnSelectedNavigationItemChanged, current);
        }
    }

    private void AdvanceJournalWorkspaceRoute()
    {
        checked { journalRouteRevision++; }
        // Keep private unsaved draft/acknowledgment data. Closed presentation loses borrowed rows/actions.
        journal = journal with { Entries = Array.Empty<JournalEntryRow>(), Sources = Array.Empty<JournalSourceRow>(), AppliedQuery = null };
        journalLinkTarget = null;
        journalReadProfileEpoch = null;
        journalNotificationDebt = true;
    }

    private void NotifyJournalWorkspaceRoute() => NotifyJournal(nameof(IsJournalSection), nameof(IsJournalWorkspaceVisible),
        nameof(CanOpenJournalWorkspace), nameof(IsJournalRailItemActive), nameof(JournalLinkTarget));

    private void LoadCurrentJournalWorkspaceRoute(ShellNavigationItem route)
    {
        if (ReferenceEquals(route, selectedNavigationItem) && IsJournalWorkspaceVisible && initialized && !journal.IsBusy)
            _ = RefreshJournalAsync();
    }

    [RelayCommand(CanExecute = nameof(CanRefreshJournal))]
    private Task RefreshJournalAsync() => StartJournalActionOwned(() => RunJournalReadAsync(journal.Offset, journal.DeletedOnly, reloadSelected: true));

    [RelayCommand(CanExecute = nameof(CanChangeJournal))]
    private Task SearchJournalAsync() => StartJournalActionOwned(() => RunJournalReadAsync(0, journal.DeletedOnly, reloadSelected: false));

    [RelayCommand(CanExecute = nameof(CanChangeJournal))]
    private Task ShowDeletedJournalAsync() => StartJournalActionOwned(() => RunJournalReadAsync(0, !journal.DeletedOnly, reloadSelected: false));

    [RelayCommand(CanExecute = nameof(CanPreviousJournalPage))]
    private Task PreviousJournalPageAsync() => StartJournalActionOwned(() => CanPreviousJournalPage && journal.AppliedQuery is { } query
        ? RunJournalReadAsync(Math.Max(0, journal.Offset - JournalPageSize), query.DeletedOnly, reloadSelected: false, appliedQuery: query) : Task.CompletedTask);

    [RelayCommand(CanExecute = nameof(CanNextJournalPage))]
    private Task NextJournalPageAsync() => StartJournalActionOwned(() => CanNextJournalPage && journal.AppliedQuery is { } query
        ? RunJournalReadAsync(checked(journal.Offset + JournalPageSize), query.DeletedOnly, reloadSelected: false, appliedQuery: query) : Task.CompletedTask);

    private async Task RunJournalReadAsync(int offset, bool deleted, bool reloadSelected, JournalQuery? appliedQuery = null,
        Func<bool>? applyIf = null, string? expectedDatabaseEpoch = null)
    {
        if (!CanRefreshJournal || applyIf?.Invoke() == false || JournalStore is not { } store) return;
        JournalQuery query;
        try { query = appliedQuery is not null ? LocalJournalInput.Capture(appliedQuery) : CaptureCurrentJournalQuery(deleted); }
        catch (ArgumentException) { journal = journal with { Status = JournalText("invalid-input") }; NotifyJournal(); return; }
        // Search/Refresh apply current filters. A different query starts at the first page;
        // Previous/Next retain only the query that produced their existing rows and offset.
        if (appliedQuery is null && query != journal.AppliedQuery) offset = 0;
        var route = journalRouteRevision; var operation = checked(++journalOperationRevision); var editor = journalEditorRevision;
        var queryIntent = journalQueryInputRevision;
        var reloadOpenEditor = reloadSelected && journal.EditorOpen;
        var selected = journalAcknowledgedResult is { Disposition: JournalMutationDisposition.Acknowledged, Entry: { } acknowledged }
            ? acknowledged : journalSelectedOriginal;
        var submittedDraftWasAcknowledged = journalAcknowledgedResult?.Disposition == JournalMutationDisposition.Acknowledged &&
            journalAcknowledgedEditorRevision == editor;
        var originalEpoch = selected?.Version.DatabaseEpoch ?? journalDraftProfileEpoch;
        var page = new PageRequest(offset, JournalPageSize);
        var expectedReadEpoch = expectedDatabaseEpoch ?? query.LinkedCalendar?.DatabaseEpoch ?? query.LinkedMail?.DatabaseEpoch ??
            query.LinkedPeerConversation?.Source.Account.OriginalStoreEpoch;
        Exception? first = null;
        bool Current() => IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision &&
            operation == journalOperationRevision && queryIntent == journalQueryInputRevision && (applyIf?.Invoke() ?? true);
        journalReadProfileEpoch = null;
        journal = journal with { IsBusy = true, Status = JournalText("loading") };
        try
        {
            NotifyJournal();
            if (!Current()) return;
            var read = await store.ReadJournalRangeAsync(query, page, CancellationToken.None);
            LocalJournalInput.Hex(read.DatabaseEpoch);
            if (expectedReadEpoch is not null && read.DatabaseEpoch != expectedReadEpoch)
                throw new InvalidDataException("The original local profile changed before the Journal read.");
            var result = read.Page;
            if (result.Offset != page.Offset || result.Limit != page.Limit || result.Total < 0 ||
                result.Items.Count > page.Limit || result.HasMore && result.Items.Count != page.Limit)
                throw new InvalidDataException("The journal store returned an incomplete range observation.");
            if (!result.Items.All(item => JournalEntryMatchesLinkedSource(item, query)))
                throw new InvalidDataException("The Journal range does not match its captured linked-source query.");
            if (!Current()) return;
            JournalEntrySnapshot? fresh = null;
            var expectedId = selected?.Entry.Id ?? (journalWriteUncertain && journalCreationOperation is not null ? "journal-" + journalCreationOperation : null);
            if (reloadOpenEditor && expectedId is not null) fresh = await store.GetJournalEntryAsync(expectedId, CancellationToken.None);
            if (!Current()) return;
            journalReadProfileEpoch = read.DatabaseEpoch;
            var rows = Array.AsReadOnly(result.Items.Select(item => new JournalEntryRow(item, JournalText("untitled"))).ToArray());
            journal = journal with { Entries = rows, Offset = result.Offset, Total = result.Total, HasMore = result.HasMore,
                AppliedQuery = query, DeletedOnly = query.DeletedOnly, Status = result.Total == 0 ? JournalText(query.LinkedTask is null && query.LinkedCalendar is null && query.LinkedMail is null && query.LinkedPeerConversation is null ? "empty" : "linked-notes-empty") : JournalText("ready") };
            journalLinkTarget = null;
            // Ordinary refresh never destroys unsaved content. Unknown writes require this explicit fresh read.
            if (reloadOpenEditor && journal.EditorOpen && editor == journalEditorRevision && (!journalDirty || journalWriteUncertain || submittedDraftWasAcknowledged))
            {
                var sameProfile = originalEpoch is null || read.DatabaseEpoch == originalEpoch;
                var sameOriginal = fresh is not null && sameProfile && fresh.Version.DatabaseEpoch == read.DatabaseEpoch &&
                    (selected is null || fresh.Entry.Incarnation == selected.Entry.Incarnation);
                if (sameOriginal) LoadJournalDraft(fresh!);
                else if (fresh is not null)
                { journal = journal with { Status = JournalText("original-changed") }; journalWriteUncertain = true; journalUncertainExplicitSave = null; }
                else if (!sameProfile) { journal = journal with { Status = JournalText("original-changed") }; }
                else if (journalWriteUncertain) { journalSelectedOriginal = null; journalAcknowledgedResult = null; }
                if (sameProfile && (fresh is null || sameOriginal))
                { journalWriteUncertain = false; journalUncertainExplicitSave = null; }
            }
            if (reloadOpenEditor && journal.EditorOpen && selected is not null && journalDirty && !journalWriteUncertain &&
                (fresh is null || fresh.Version != selected.Version)) journalOriginalNeedsReview = true;
            if (journal.EditorOpen && journalDraftProfileEpoch is not null && journalDraftProfileEpoch != journalReadProfileEpoch)
                journalOriginalNeedsReview = true;
            if (journalOriginalNeedsReview) journal = journal with { Status = JournalText("original-changed") };
            if (journal.EditorOpen) PublishJournalSourceClaims(Current);
            if (Current()) NotifyJournalCore(recover: true, nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
        }
        catch (Exception error)
        {
            first = error;
            if (Current()) { journal = journal with { Entries = Array.Empty<JournalEntryRow>(), AppliedQuery = null, Status = JournalText("held") }; }
        }
        finally
        {
            if (operation == journalOperationRevision) journal = journal with { IsBusy = false };
            if (IsJournalActor && IsJournalWorkspaceVisible) try
            {
                NotifyJournal(nameof(JournalLinkTarget));
                if (route != journalRouteRevision && !journal.IsBusy && journalReadProfileEpoch is null)
                    LoadCurrentJournalWorkspaceRoute(selectedNavigationItem);
            }
            catch (Exception error) { first ??= error; }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    private static DateOnly ParseJournalDate(string text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : throw new ArgumentException("Use a complete date in YYYY-MM-DD format.");
    private static DateOnly? ParseJournalOptionalDate(string text) => text.Length == 0 ? null : ParseJournalDate(text);

    private bool CanOpenJournalEntry(JournalEntryRow? row) => CanChangeJournal && !journal.EditorOpen && !journalDirty &&
        row is not null && journal.Entries.Any(item => ReferenceEquals(item, row));

    [RelayCommand(CanExecute = nameof(CanOpenJournalEntry))]
    private Task OpenJournalEntryAsync(JournalEntryRow? row) => StartJournalActionOwned(async () =>
    {
        if (!CanOpenJournalEntry(row) || JournalStore is not { } store) return;
        var route = journalRouteRevision; var edit = journalEditorRevision;
        var appliedQuery = journal.AppliedQuery; var queryIntent = journalQueryInputRevision;
        var fresh = await store.GetJournalEntryAsync(row!.Original.Entry.Id, CancellationToken.None);
        if (!IsJournalActor || !IsJournalWorkspaceVisible || route != journalRouteRevision || edit != journalEditorRevision ||
            queryIntent != journalQueryInputRevision || !ReferenceEquals(journal.AppliedQuery, appliedQuery) || !CanOpenJournalEntry(row)) return;
        if (fresh is null || fresh.Version.DatabaseEpoch != row.Original.Version.DatabaseEpoch || fresh.Entry.Incarnation != row.Original.Entry.Incarnation)
        { journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); return; }
        if (appliedQuery is not null && !JournalEntryMatchesLinkedSource(fresh, appliedQuery))
        { journal = journal with { Status = JournalText("linked-notes-changed") }; NotifyJournal(); return; }
        LoadJournalDraft(fresh);
        journalAcknowledgedResult = null;
        PublishJournalSourceClaims(() => IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision && ReferenceEquals(journalSelectedOriginal, fresh));
        NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
    });

    [RelayCommand(CanExecute = nameof(CanNewJournal))]
    private void NewJournal()
    {
        if (!CanNewJournal) return;
        OpenNewJournalDraft(null);
    }

    // Pure field mapping only. Each original caller retains its own capture, validation and authority boundary.
    private static JournalMailReference BuildJournalMailReference(string databaseEpoch, MailSourceCaptureRequest capturedRequest) =>
        new(databaseEpoch, new(capturedRequest.AccountId, capturedRequest.ExpectedAccountIncarnationId,
            capturedRequest.MessageId, capturedRequest.ExpectedMessageLocalIncarnationToken));

    [RelayCommand(CanExecute = nameof(CanFindJournalMailNotes))]
    private Task FindJournalMailNotesAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanFindJournalMailNotes || CaptureTaskMailSelection() is not { } source ||
            JournalStore is not { } store || journalReadProfileEpoch is not { } epoch) return;
        // Copy the original Mail and Journal owners before validation, callback or async source observation.
        var actor = statusPresentationActor; var route = journalRouteRevision; var editor = journalEditorRevision;
        var original = journalSelectedOriginal; var creation = journalCreationOperation; var initialMail = journalInitialMailSource;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var previous = journalLinkedSourceQuery;
        var queryIntent = journalQueryInputRevision; var nextQueryIntent = checked(queryIntent + 1);
        var search = journalSearch; var from = journalFrom; var through = journalThrough; var deleted = journal.DeletedOnly;
        var previousOperation = journalOperationRevision; var operation = checked(previousOperation + 1);
        var readOperation = checked(operation + 1); var reserved = false; var projected = false; var reading = false;
        JournalLinkedSourceQuery? choice = null;
        bool Current() => CanOpenJournalWorkspace && IsJournalWorkspaceVisible &&
            ReferenceEquals(actor, statusPresentationActor) && ReferenceEquals(store, JournalStore) &&
            OwnsTaskMailSelection(source, checkEditor: false) && selectedAccountSelectionIntentRevision == accountIntent &&
            ReferenceEquals(selectedNavigationItem, navigation) && ReferenceEquals(selectedCompanionItem, companion) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            journalRouteRevision == route && journalEditorRevision == editor && ReferenceEquals(journalSelectedOriginal, original) &&
            journalCreationOperation == creation && journalInitialMailSource == initialMail && !journal.EditorOpen && !journalDirty &&
            !journalWriteUncertain && !journalOriginalNeedsReview && !journalNotificationDebt &&
            journalSearch == search && journalFrom == from && journalThrough == through && journal.DeletedOnly == deleted &&
            ReferenceEquals(journalLinkedSourceQuery, projected ? choice : previous) &&
            journalQueryInputRevision == (projected ? nextQueryIntent : queryIntent) &&
            (reading ? journalReadProfileEpoch is null || journalReadProfileEpoch == epoch : journalReadProfileEpoch == epoch) &&
            (reading ? journalOperationRevision == operation || journalOperationRevision == readOperation :
                journalOperationRevision == (reserved ? operation : previousOperation));
        if (!Current()) return;
        JournalMailReference mail;
        try
        {
            var request = source.Request;
            mail = (JournalMailReference)LocalJournalInput.Capture(BuildJournalMailReference(epoch, request));
        }
        catch (ArgumentException)
        {
            if (!Current()) return;
            var unavailable = JournalText("mail-notes-unavailable");
            if (!Current()) return;
            journal = journal with { Status = unavailable }; NotifyJournal(); return;
        }
        JournalQuery query;
        try
        {
            query = LocalJournalInput.Capture(new JournalQuery(search, ParseJournalOptionalDate(from),
                ParseJournalOptionalDate(through), deleted) { LinkedMail = mail });
        }
        catch (ArgumentException)
        {
            if (!Current()) return;
            var invalid = JournalText("invalid-input");
            if (!Current()) return;
            journal = journal with { Status = invalid }; NotifyJournal(); return;
        }
        // Friendly text belongs to the same captured row. The internal source IDs remain typed data only.
        choice = new JournalLinkedSourceQuery(query.LinkedMail!, source.Subject);
        if (!Current()) return;
        journalOperationRevision = operation; reserved = true;
        journal = journal with { IsBusy = true };
        Exception? first = null;
        try
        {
            NotifyJournal();
            if (!Current()) return;
            var observed = await store.ObserveJournalSourceAsync(mail, CancellationToken.None);
            if (!Current()) return;
            if (observed.Source != mail || observed.Disposition != JournalSourceDisposition.Available)
            { journal = journal with { Status = JournalText("mail-notes-unavailable") }; NotifyJournal(); return; }
            SetJournalLinkedSourceQuery(choice); projected = true;
            NotifyJournal(nameof(JournalLinkTarget));
            if (!Current()) return;
            journal = journal with { IsBusy = false };
            reading = true;
            await RunJournalReadAsync(0, deleted, reloadSelected: false, appliedQuery: query,
                applyIf: Current, expectedDatabaseEpoch: epoch);
        }
        catch (Exception error) { first = error; }
        finally
        {
            first = FinishJournalLinkedSourceRead(reading, operation, route, Current, first);
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    });

    [RelayCommand(CanExecute = nameof(CanNewJournalFromSelectedMail))]
    private void NewJournalFromSelectedMail()
    {
        if (!CanNewJournal || CaptureTaskMailSelection() is not { } source ||
            JournalStore is not { } store || journalReadProfileEpoch is not { } epoch) return;
        // Capture both original product owners before any callback-capable editor publication.
        var actor = statusPresentationActor; var route = journalRouteRevision; var edit = journalEditorRevision;
        var operation = journalOperationRevision; var original = journalSelectedOriginal; var creation = journalCreationOperation;
        var request = source.Request;
        bool Owns() => CanNewJournal && OwnsTaskMailSelection(source, checkEditor: false) &&
            ReferenceEquals(actor, statusPresentationActor) && ReferenceEquals(store, JournalStore) &&
            route == journalRouteRevision && edit == journalEditorRevision && operation == journalOperationRevision &&
            ReferenceEquals(original, journalSelectedOriginal) && creation == journalCreationOperation && epoch == journalReadProfileEpoch;
        if (!Owns()) return;
        JournalMailReference pending;
        try
        {
            pending = (JournalMailReference)LocalJournalInput.Capture(BuildJournalMailReference(epoch, request));
        }
        catch (ArgumentException)
        {
            // Expected local-note identity refusal occurs before any new draft identity/raw/source store.
            if (!Owns()) return;
            var unavailable = JournalText("source-unavailable");
            if (!Owns()) return;
            journal = journal with { Status = unavailable };
            NotifyJournal();
            return;
        }
        if (!Owns()) return;
        OpenNewJournalDraft(pending);
    }

    [RelayCommand(CanExecute = nameof(CanRemoveJournalInitialMailSource))]
    private void RemoveJournalInitialMailSource()
    {
        if (!CanRemoveJournalInitialMailSource) return;
        journalInitialMailSource = null;
        checked { journalEditorRevision++; }
        journalDirty = true;
        QueueJournalAutomaticRecovery();
        NotifyJournal();
    }

    private void OpenNewJournalDraft(JournalMailReference? initialMailSource)
    {
        UnbindJournalRecoveryEditor();
        // Use the successful displayed day, never unsubmitted date-filter text.
        var date = journal.AppliedQuery is { DeletedOnly: false,
            FromInclusive: { } from, ThroughInclusive: { } through } && from == through
            ? from : DateOnly.FromDateTime(DateTime.Now);
        journalSelectedOriginal = null; journalAcknowledgedResult = null; journalOriginalNeedsReview = false;
        journalDraftProfileEpoch = journalReadProfileEpoch;
        journalCreationOperation = Guid.NewGuid().ToString("N");
        journalInitialMailSource = initialMailSource;
        journalDraftTitle = journalDraftBody = "";
        journalDraftDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        checked { journalEditorRevision++; }
        journalDirty = initialMailSource is not null;
        journal = journal with { EditorOpen = true, HasSavedEntry = false, Sources = Array.Empty<JournalSourceRow>(), Status = JournalText("draft") };
        if (initialMailSource is not null) QueueJournalAutomaticRecovery();
        NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
    }

    private void LoadJournalDraft(JournalEntrySnapshot original)
    {
        UnbindJournalRecoveryEditor();
        journalSelectedOriginal = original; journalCreationOperation = null; journalInitialMailSource = null;
        journalDraftProfileEpoch = original.Version.DatabaseEpoch;
        journalDraftTitle = original.Entry.Title; journalDraftBody = original.Entry.Body;
        journalDraftDate = original.Entry.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        checked { journalEditorRevision++; } journalDirty = false; journalOriginalNeedsReview = false;
        journal = journal with { EditorOpen = true, HasSavedEntry = true, Sources = Array.Empty<JournalSourceRow>() };
    }

    [RelayCommand(CanExecute = nameof(CanDiscardJournal))]
    private Task DiscardJournalAsync() => StartJournalManualActionOwned(async manual =>
    {
        if (!CanDiscardJournal) return;
        var capture = CaptureJournalUnfinishedEditor();
        manual.Capture = capture;
        if (capture is not null && !await JoinJournalAutomaticRecoveryAsync(capture, continueOrdinaryAction: true, manual: manual)) return;
        var expected = capture is null ? null : CaptureBoundJournalCheckpoint(capture);
        if (expected is null || HasUnsettledJournalRecovery)
        {
            if (capture is not null) SatisfyJournalAutomaticCapture(capture);
            DiscardJournalCore(manual: manual); return;
        }
        await RunJournalRecoveryActionAsync(async current =>
        {
            if (await RetireJournalCheckpointAsync(expected, current) && current())
            {
                SatisfyJournalAutomaticCapture(capture!);
                DiscardJournalCore(current, manual);
            }
        });
    });

    private void DiscardJournalCore(Func<bool>? current = null, JournalAutoManualAction? manual = null)
    {
        if (current is null ? !CanDiscardJournal : !current()) return;
        UnbindJournalRecoveryEditor();
        if (journalSelectedOriginal is { } saved)
        {
            var sources = journal.Sources; LoadJournalDraft(saved);
            journal = journal with { Sources = sources };
        }
        else { journalDirty = false; journalOriginalNeedsReview = false; journalInitialMailSource = null;
            journal = journal with { EditorOpen = false }; checked { journalEditorRevision++; } }
        if (manual?.Capture is { } capture) manual.Discard = new(capture);
        NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
    }

    [RelayCommand(CanExecute = nameof(CanCloseJournalEditor))]
    private Task CloseJournalEditorAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanCloseJournalEditor) return;
        journalOriginalNeedsReview = false;
        journal = journal with { EditorOpen = false, Sources = Array.Empty<JournalSourceRow>() };
        NotifyJournal();
        await RunJournalReadAsync(journal.Offset, journal.DeletedOnly, reloadSelected: false);
    });

    [RelayCommand(CanExecute = nameof(CanSaveJournal))]
    private Task SaveJournalAsync() => StartJournalManualActionOwned(async manual =>
    {
        if (!CanSaveJournal || CaptureJournalUnfinishedEditor() is not { } capture) return;
        manual.Capture = capture;
        var productFacts = CaptureJournalUnfinishedDeclaredFacts(capture);
        JournalEntryDraft draft;
        try { draft = LocalJournalInput.Capture(new JournalEntryDraft(ParseJournalDate(productFacts.Editor.RawLocalDate), productFacts.Editor.Title, productFacts.Editor.Body)); }
        catch (ArgumentException) { journal = journal with { Status = JournalText("invalid-input") }; NotifyJournal(); return; }
        var original = capture.SelectedOriginal;
        var creation = capture.Editor.Origin.CreationOperationId;
        var epoch = capture.Editor.Origin.DatabaseEpoch;
        var initialMail = productFacts.Editor.InitialMailSource;
        if (initialMail is not null && (original is not null || capture.Store is not ILocalJournalInitialMailSourceStore))
        {
            journal = journal with { Status = JournalText("mail-draft-unsupported") };
            NotifyJournal(); return; // Preserve exact pending source/raw fields; never silently create a plain note.
        }
        // Join the actual accepted capture first. Never save newer form fields
        // or substitute an arbitrary latest checkpoint after an async boundary.
        // A completed recovery fault stays retained; the original domain store
        // still decides whether this independently explicit Save may enter.
        if (!await JoinJournalAutomaticRecoveryAsync(capture, continueOrdinaryAction: true, manual: manual)) return;
        var explicitSave = new JournalExplicitSaveAssociation(capture, draft, CaptureBoundJournalCheckpoint(capture));
        manual.Save = explicitSave;
        await RunJournalMutationAsync(store => original is not null
            ? store.EditJournalEntryAsync(original.Version, draft, CancellationToken.None)
            : initialMail is null
                ? store.CreateJournalEntryIfProfileCurrentAsync(epoch, creation ?? throw new InvalidOperationException("Open a new journal draft first."), draft, CancellationToken.None)
                : ((ILocalJournalInitialMailSourceStore)store).CreateJournalEntryWithInitialMailSourceIfProfileCurrentAsync(
                    epoch, creation ?? throw new InvalidOperationException("Open a new journal draft first."), draft, initialMail, CancellationToken.None), CanSaveJournal,
            explicitSave: explicitSave);
    });

    [RelayCommand(CanExecute = nameof(CanDeleteJournal))]
    private Task DeleteJournalAsync() => StartJournalActionOwned(() => RunJournalMutationAsync(
        store => store.SetJournalEntryDeletedAsync(journalSelectedOriginal!.Version, true, CancellationToken.None), CanDeleteJournal));

    [RelayCommand(CanExecute = nameof(CanRestoreJournal))]
    private Task RestoreJournalAsync() => StartJournalActionOwned(() => RunJournalMutationAsync(
        store => store.SetJournalEntryDeletedAsync(journalSelectedOriginal!.Version, false, CancellationToken.None), CanRestoreJournal));

    private async Task RunJournalMutationAsync(Func<ILocalJournalStore, Task<JournalMutationResult>> effect, bool allowed,
        Func<bool>? applyIf = null, JournalExplicitSaveAssociation? explicitSave = null)
    {
        // A specifically captured Journal source action may keep the saved note's
        // original authority during its deliberate source route. Default callers
        // retain the original visible-Journal eligibility and the same transaction.
        if (!allowed || (applyIf is null ? !CanChangeJournal : !applyIf()) || JournalStore is not { } store) return;
        if (explicitSave is not null && (!ReferenceEquals(store, explicitSave.Capture.Store) ||
            !OwnsJournalUnfinishedEditorCapture(explicitSave.Capture, explicitSave.Capture.OperationRevision))) return;
        var route = journalRouteRevision; var edit = journalEditorRevision; var operation = checked(++journalOperationRevision);
        Exception? first = null;
        journalOrdinaryCloseRefused = false;
        bool Current() => IsJournalActor && (applyIf?.Invoke() ?? IsJournalWorkspaceVisible) &&
            route == journalRouteRevision && edit == journalEditorRevision && operation == journalOperationRevision &&
            (explicitSave is null || OwnsJournalUnfinishedEditorCapture(explicitSave.Capture, operation));
        journal = journal with { IsBusy = true, Status = JournalText("saving") };
        try
        {
            NotifyJournal();
            if (!Current()) return;
            JournalMutationResult result;
            // This is the original call boundary, not proof SQL entered or permission to replay.
            if (explicitSave is not null) journalLastExplicitSave = explicitSave;
            try
            {
                result = await effect(store);
                if (explicitSave is not null) explicitSave.EffectReturnedNormally = true;
            }
            catch (Exception error)
            {
                if (explicitSave is not null) explicitSave.OriginalEffectFailure = error;
                if (error is JournalAcknowledgedCleanupException known)
                {
                    if (explicitSave is not null)
                    { explicitSave.ReturnedResult = known.Acknowledged; explicitSave.ReturnedWithCleanupFailure = true; }
                    journalAcknowledgedResult = known.Acknowledged; journalAcknowledgedEditorRevision = edit;
                    journalWriteUncertain = true; journalUncertainExplicitSave = explicitSave;
                }
                else if (error is JournalCommitUncertainException)
                {
                    if (explicitSave is not null) explicitSave.CommitOutcomeUncertain = true;
                    journalWriteUncertain = true; journalUncertainExplicitSave = explicitSave;
                }
                throw; // Preserve the real original effect fault and the original outer/finally owner.
            }
            if (explicitSave is not null) explicitSave.ReturnedResult = result;
            journalAcknowledgedResult = result; // Store real acknowledgment before callback-capable presentation.
            journalAcknowledgedEditorRevision = edit;
            if (!Current()) return;
            if (result.Disposition == JournalMutationDisposition.Acknowledged && result.Entry is { } original)
            {
                if (explicitSave?.CheckpointToRetire is { } checkpoint && !HasUnsettledJournalRecovery)
                {
                    _ = await RetireJournalCheckpointAsync(checkpoint, Current);
                    if (!Current()) return;
                }
                if (explicitSave is not null) SatisfyJournalAutomaticCapture(explicitSave.Capture);
                LoadJournalDraft(original);
                journal = journal with { Status = JournalText("saved") };
            }
            else
            {
                if (result.Disposition is JournalMutationDisposition.OriginalChanged or JournalMutationDisposition.CreationConflict)
                { journalOriginalNeedsReview = true; journalReadProfileEpoch = null; }
                journal = journal with { Status = JournalText(result.Disposition == JournalMutationDisposition.SourceUnavailable
                    ? "source-unavailable" : result.Disposition == JournalMutationDisposition.CreationConflict ? "creation-conflict" : "original-changed") };
            }
            PublishJournalSourceClaims(() => IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision && operation == journalOperationRevision);
            NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
        }
        catch (Exception error)
        {
            first = error;
            if (IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision)
                journal = journal with { Status = JournalText("held") };
        }
        finally
        {
            if (operation == journalOperationRevision) journal = journal with { IsBusy = false };
            if (explicitSave is not null && IsJournalActor && journal.EditorOpen && (journalDirty || journalWriteUncertain))
                QueueJournalAutomaticRecovery(); // keep actual returned/unknown Save facts distinct from newer raw input
            if (IsJournalActor && IsJournalWorkspaceVisible)
                try
                {
                    NotifyJournal();
                    if (route != journalRouteRevision && !journal.IsBusy && journalReadProfileEpoch is null)
                        LoadCurrentJournalWorkspaceRoute(selectedNavigationItem);
                }
                catch (Exception error) { first ??= error; }
            if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    [RelayCommand(CanExecute = nameof(CanLinkJournalDate))]
    private Task LinkJournalDateAsync() => StartJournalActionOwned(() => RunJournalMutationAsync(
        store => store.LinkJournalSourceAsync(journalSelectedOriginal!.Version,
            new JournalDateReference(ParseJournalDate(journalDraftDate)), CancellationToken.None), CanLinkJournalDate));

    [RelayCommand(CanExecute = nameof(CanLinkJournalMail))]
    private Task LinkJournalMailAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanLinkJournalMail || journalSelectedOriginal is not { } original || CaptureTaskMailSelection() is not { } source) return;
        // Reuse the original exact live Mail selection capture. Task editor fields do not authorize this link.
        if (!OwnsTaskMailSelection(source, checkEditor: false)) return;
        var request = source.Request;
        var target = BuildJournalMailReference(original.Version.DatabaseEpoch, request);
        await RunJournalMutationAsync(store => OwnsTaskMailSelection(source, checkEditor: false) && ReferenceEquals(journalSelectedOriginal, original)
            ? store.LinkJournalSourceAsync(original.Version, target, CancellationToken.None)
            : Task.FromResult(new JournalMutationResult(JournalMutationDisposition.SourceUnavailable, null)), CanLinkJournalMail);
    });

    private JournalCalendarReference? CaptureJournalCalendarReference()
    {
        if (calendarEditLoading || calendarMutationBusy || calendarMutationHeld ||
            journalSelectedOriginal is not { } original || calendarEditSession?.Context is not { DatabaseEpoch: { } epoch } context ||
            calendarEditSession.Source is not { } source) return null;
        var version = source.Id == context.RootEvent.Id ? context.Guard.Root :
            context.Guard.DirectChildren.SingleOrDefault(value => value.EventId == source.Id);
        return version is null || epoch != original.Version.DatabaseEpoch ? null : new(epoch, version.EventId, version.Incarnation);
    }

    [RelayCommand(CanExecute = nameof(CanLinkReviewedJournalCalendar))]
    private Task LinkReviewedJournalCalendarAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanLinkReviewedJournalCalendar || CaptureJournalCalendarReference() is not { } target || journalSelectedOriginal is not { } original) return;
        var session = calendarEditSession;
        await LinkJournalCalendarSourceAsync(original, target,
            () => ReferenceEquals(calendarEditSession, session) && CaptureJournalCalendarReference() == target,
            CanLinkReviewedJournalCalendar);
    });

    private Task LinkJournalCalendarSourceAsync(JournalEntrySnapshot original, JournalCalendarReference target,
        Func<bool> sourceCurrent, bool allowed) => RunJournalMutationAsync(store =>
            ReferenceEquals(journalSelectedOriginal, original) && sourceCurrent()
                ? store.LinkJournalSourceAsync(original.Version, target, CancellationToken.None)
                : Task.FromResult(new JournalMutationResult(JournalMutationDisposition.SourceUnavailable, null)), allowed,
            () => IsJournalWorkspaceVisible && ReferenceEquals(journalSelectedOriginal, original) && sourceCurrent());

    [RelayCommand(CanExecute = nameof(CanLinkJournalEntry))]
    private Task LinkJournalEntryAsync() => StartJournalActionOwned(async () =>
    {
        if (!CanLinkJournalEntry || journalSelectedOriginal is not { } original || journalLinkTarget is not { } target) return;
        var reference = new JournalEntryReference(target.Original.Version.DatabaseEpoch, target.Original.Entry.Id, target.Original.Entry.Incarnation);
        await RunJournalMutationAsync(store => journal.Entries.Any(item => ReferenceEquals(item, target)) && ReferenceEquals(journalSelectedOriginal, original)
            ? store.LinkJournalSourceAsync(original.Version, reference, CancellationToken.None)
            : Task.FromResult(new JournalMutationResult(JournalMutationDisposition.SourceUnavailable, null)), CanLinkJournalEntry);
    });

    private bool CanUnlinkJournalSource(JournalSourceRow? row) => CanLinkJournalDate && row is not null &&
        journal.Sources.Any(item => ReferenceEquals(item, row)) && journalSelectedOriginal!.Links.Any(link => ReferenceEquals(link, row.Original));

    [RelayCommand(CanExecute = nameof(CanUnlinkJournalSource))]
    private Task UnlinkJournalSourceAsync(JournalSourceRow? row) => StartJournalActionOwned(() => RunJournalMutationAsync(
        store => store.UnlinkJournalSourceAsync(journalSelectedOriginal!.Version, row!.Original.Id, CancellationToken.None), CanUnlinkJournalSource(row)));

    private void PublishJournalSourceClaims(Func<bool> owns)
    {
        if (journalSelectedOriginal is not { } original || !owns()) return;
        // Persisted link claims are original data, not present-day availability.
        // Avoid one profile transaction per displayed link; Open does its real fresh verification.
        var rows = new List<JournalSourceRow>(original.Links.Count);
        foreach (var link in original.Links)
        {
            var family = link.Source switch { JournalDateReference => "date", JournalMailReference => "mail", JournalCalendarReference => "calendar", JournalTaskReference => "task",
                JournalPeerConversationReference => "peer-conversation", JournalPeerMessageReference => "peer-message", _ => "entry" };
            rows.Add(new(link, JournalText("source-" + family), JournalText("source-unchecked")));
        }
        if (owns() && ReferenceEquals(journalSelectedOriginal, original)) journal = journal with { Sources = Array.AsReadOnly(rows.ToArray()) };
    }

    private bool CanOpenJournalSource(JournalSourceRow? row) => CanChangeJournal && journal.EditorOpen && !journalDirty && row is not null &&
        journal.Sources.Any(item => ReferenceEquals(item, row)) && journalSelectedOriginal is { } original &&
        original.Version.DatabaseEpoch == journalReadProfileEpoch &&
        original.Links.Any(link => ReferenceEquals(link, row.Original));

    [RelayCommand(CanExecute = nameof(CanOpenJournalSource))]
    private Task OpenJournalSourceAsync(JournalSourceRow? row) => StartJournalActionOwned(async () =>
    {
        if (!CanOpenJournalSource(row) || JournalStore is not { } store || journalSelectedOriginal is not { } original) return;
        var route = journalRouteRevision; var edit = journalEditorRevision; var operation = journalOperationRevision;
        var actor = statusPresentationActor; var navigation = selectedNavigationItem; var companion = selectedCompanionItem;
        var navigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
        var companionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
        var calendarRoute = NavigationItems.First(item => item.Section == ShellSection.Calendar);
        var nextNavigationIntent = checked(navigationIntent + 1); var nextCompanionIntent = checked(companionIntent + 1);
        var nextRoute = checked(route + 1); var handoffMarked = false;
        bool ClaimsUnchanged() => IsJournalActor && ReferenceEquals(actor, statusPresentationActor) && ReferenceEquals(JournalStore, store) &&
            ReferenceEquals(journalSelectedOriginal, original) && edit == journalEditorRevision && operation == journalOperationRevision &&
            !journalDirty && !journalWriteUncertain && journalDraftProfileEpoch == original.Version.DatabaseEpoch &&
            original.Links.Any(link => ReferenceEquals(link, row!.Original));
        bool Owns() => ClaimsUnchanged() && IsJournalWorkspaceVisible && route == journalRouteRevision &&
            ReferenceEquals(selectedNavigationItem, navigation) &&
            navigationIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] &&
            companionIntent == filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] &&
            ReferenceEquals(selectedCompanionItem, companion) && CanOpenJournalSource(row);
        bool OwnsCalendarHandoff()
        {
            if (!ClaimsUnchanged()) return false;
            var currentNavigationIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem];
            var currentCompanionIntent = filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem];
            // The original Open owner clears the companion once, including an equal-null setter.
            var originalCompanion = ReferenceEquals(selectedCompanionItem, companion) && currentCompanionIntent == companionIntent;
            var clearedCompanion = selectedCompanionItem is null && currentCompanionIntent == nextCompanionIntent;
            if (ReferenceEquals(selectedNavigationItem, navigation) && journalRouteRevision == route &&
                currentNavigationIntent == navigationIntent && IsJournalWorkspaceVisible &&
                journalReadProfileEpoch == original.Version.DatabaseEpoch && journal.Sources.Any(item => ReferenceEquals(item, row)))
                return !journalNotificationDebt && (handoffMarked ? clearedCompanion : originalCompanion || clearedCompanion);
            return handoffMarked && clearedCompanion && ReferenceEquals(selectedNavigationItem, calendarRoute) &&
                currentNavigationIntent == nextNavigationIntent && journalRouteRevision == nextRoute &&
                journalReadProfileEpoch is null && IsCalendarWorkspaceVisible;
        }
        void MarkOwnedCalendarHandoff()
        {
            // Called by the original Calendar owner immediately before its one navigation write.
            // No callback, route write, query or permission issuance belongs to this marker.
            if (!handoffMarked && OwnsCalendarHandoff() && ReferenceEquals(selectedNavigationItem, navigation) &&
                selectedCompanionItem is null && filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] == nextCompanionIntent)
                handoffMarked = true;
        }
        var target = row!.Original.Source;
        var currentOriginal = await store.GetJournalEntryAsync(original.Entry.Id, CancellationToken.None);
        if (!Owns()) return;
        if (currentOriginal is null || currentOriginal.Version != original.Version ||
            !currentOriginal.Links.Any(link => link == row.Original))
        {
            journalOriginalNeedsReview = true; journalReadProfileEpoch = null;
            journal = journal with { Status = JournalText("original-changed") }; NotifyJournal(); return;
        }
        if (target is JournalTaskReference task)
        {
            await ReturnToJournalTaskAsync(task,Owns,ClaimsUnchanged);
            return;
        }
        if (target is JournalPeerConversationReference or JournalPeerMessageReference)
        {
            var returned = await ReturnToJournalPeerChatAsync(target, Owns, ClaimsUnchanged);
            if (!returned && ClaimsUnchanged())
            {
                journal = journal with { Status = JournalText("source-unavailable") };
                if (IsJournalWorkspaceVisible) NotifyJournal();
            }
            return;
        }
        var observed = await store.ObserveJournalSourceAsync(target, CancellationToken.None);
        if (!Owns()) return;
        if (observed.Disposition != JournalSourceDisposition.Available || observed.Source != target)
        { journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); return; }
        switch (target)
        {
            case JournalEntryReference entry:
                var fresh = await store.GetJournalEntryAsync(entry.EntryId, CancellationToken.None);
                if (!Owns()) return;
                if (fresh is null || fresh.Version.DatabaseEpoch != entry.DatabaseEpoch || fresh.Entry.Incarnation != entry.Incarnation || fresh.Entry.DeletedAtUtc is not null)
                { journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); return; }
                LoadJournalDraft(fresh);
                journalAcknowledgedResult = null;
                PublishJournalSourceClaims(() => IsJournalActor && IsJournalWorkspaceVisible && route == journalRouteRevision && ReferenceEquals(journalSelectedOriginal, fresh));
                NotifyJournal(nameof(JournalDraftTitle), nameof(JournalDraftBody), nameof(JournalDraftDate));
                break;
            case JournalMailReference mail:
                var completed = await NavigateToVerifiedMailSourceAsync(mail.Source, Owns, ClaimsUnchanged, CancellationToken.None);
                if (Owns() && !OwnsSourceMailNavigationCompletion(completed))
                { journal = journal with { Status = JournalText("source-unavailable") }; NotifyJournal(); }
                break;
            case JournalDateReference date:
                if (!OwnsCalendarHandoff()) return;
                var day = new CalendarWorkspaceNavigationTarget(CalendarWorkspaceNavigationKind.Day, date.Date, CalendarViewMode.Agenda, true);
                OpenCalendarWorkspace(OwnsCalendarHandoff, MarkOwnedCalendarHandoff);
                if (!OwnsCalendarHandoff() || !IsCalendarWorkspaceVisible) return;
                var dateReceipt = await LoadCalendarAsync(CancellationToken.None, CalendarViewMode.Agenda, workspaceTarget: day);
                if (!dateReceipt.IsComplete && ClaimsUnchanged())
                {
                    journal = journal with { Status = JournalText("source-unavailable") };
                    if (IsJournalWorkspaceVisible) NotifyJournal();
                }
                break;
            case JournalCalendarReference calendar:
                // Calendar retains its own selector and exact published-row authority;
                // the caller permits only this specifically marked route handoff.
                var returned = await ReturnToLinkedCalendarAsync(calendar, OwnsCalendarHandoff, MarkOwnedCalendarHandoff);
                if (!returned && ClaimsUnchanged())
                {
                    journal = journal with { Status = JournalText("source-unavailable") };
                    if (IsJournalWorkspaceVisible) NotifyJournal();
                }
                break;
        }
    });
}
