using Avalonia.Threading;
using Tapal.Core.Domain;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

internal enum FolderAccountSelectionRecoveryDisposition
{
    None, PendingSuppression, Queued, ReadingFolders,
    FoldersRecoveredMessagesUnconfirmed, HeldOwnerUnavailable,
    HeldSuperseded, HeldRefreshUnconfirmed, Closed
}

public sealed partial class MainWindowViewModel
{
    private sealed record FolderProjectionTicket(
        AccountNodeViewModel Account, string? QueryAccountId, long AccountRevision, long FolderGeneration,
        long LoadGeneration, long ViewGeneration, CancellationToken Cancellation);

    private sealed class FolderRecoveryFlight(long id, FolderProjectionTicket ticket)
    {
        internal long Id { get; } = id;
        internal FolderProjectionTicket Ticket { get; } = ticket;
        internal TaskCompletionSource<FolderAccountSelectionRecoveryDisposition> Settlement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal FolderAccountSelectionRecoveryDisposition Outcome { get; set; } =
            FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed;
    }

    private sealed record FolderRecoveryObservation(
        long AccountRevision, FolderAccountSelectionRecoveryDisposition Disposition);

    private readonly object folderRecoveryGate = new();
    private readonly Dispatcher? folderRecoveryDispatcher;
    private readonly TaskCompletionSource<bool> folderRecoveryClosedCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FolderRecoveryObservation folderRecoveryObservation =
        new(0, FolderAccountSelectionRecoveryDisposition.None);
    private CancellationTokenSource? folderRecoveryLifetimeCancellation;
    private TaskCompletionSource<bool>? folderRecoveryDrain;
    private FolderRecoveryFlight? activeFolderRecovery;
    private Task<FolderAccountSelectionRecoveryDisposition>? lastFolderRecoveryReceipt;
    private DispatcherOperation? folderRecoveryResumeOperation;
    private bool folderRecoveryResumeReserved;
    private bool folderRecoveryResumeClaimed;
    private bool folderRecoveryResumeAcknowledgementPending;
    private bool folderRecoveryAwaitingSuppressionExit;
    private bool folderRecoveryShutdownObserved;
    private bool folderRecoveryClosed;
    private bool pendingFolderAccountSelection;
    private long pendingFolderAccountSelectionRevision;
    private long lastFolderRecoveryAccountRevision;
    private long folderRecoveryResumeId;
    private long folderRecoveryFlightId;
    private long folderAccountSelectionRevision;
    private int folderProjectionDepth;
    private bool clearingFolderProjectionSearchChoices;
    // A stack-restored synchronous projection guard for nested write helpers.
    // It is not a general actor policy or an atomic generated-setter fence.
    private Func<bool>? folderProjectionContinuation;
    private bool selectionLoadsSuppressed;
    private bool sourceSelectionSuppressed;

    // Ordinary suppression retains its existing bool behavior. Only an account
    // change recorded inside a folder projection observes the eventual exit;
    // unrelated account/source/message suppression never requests recovery.
    private bool suppressSelectionLoads
    {
        get => selectionLoadsSuppressed;
        set
        {
            selectionLoadsSuppressed = value;
            if (!value)
            {
                ObserveFolderSelectionSuppressionExit();
                ObserveMailContentSuppressionExit();
            }
        }
    }

    private bool suppressSourceSelection
    {
        get => sourceSelectionSuppressed;
        set
        {
            sourceSelectionSuppressed = value;
            if (!value)
            {
                ObserveFolderSelectionSuppressionExit();
                ObserveMailContentSuppressionExit();
            }
        }
    }

    internal FolderAccountSelectionRecoveryDisposition FolderAccountSelectionRecoveryState
    {
        get
        {
            var observation = Volatile.Read(ref folderRecoveryObservation);
            return observation.AccountRevision == Volatile.Read(ref folderAccountSelectionRevision)
                ? observation.Disposition : FolderAccountSelectionRecoveryDisposition.None;
        }
    }

    // A diagnostic receipt for the most recently admitted read-only recovery.
    // Closure joins owned work; this receipt separately retains its outcome.
    internal Task<FolderAccountSelectionRecoveryDisposition>? FolderAccountSelectionRecoveryReceipt
    {
        get { lock (folderRecoveryGate) return lastFolderRecoveryReceipt; }
    }

    public string FolderAccountSelectionRecoveryStatus => FolderAccountSelectionRecoveryState switch
    {
        FolderAccountSelectionRecoveryDisposition.FoldersRecoveredMessagesUnconfirmed =>
            "Folders recovered for this account. Refresh the mailbox to confirm messages and the reader.",
        FolderAccountSelectionRecoveryDisposition.HeldOwnerUnavailable =>
            "The account changed while folders were being published. Automatic recovery is unavailable for this owner. Refresh the mailbox for this selection.",
        FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed =>
            "The account changed while folders were being published. Folder recovery is unconfirmed. Refresh the mailbox for this selection.",
        _ => string.Empty
    };

    private FolderProjectionTicket CaptureFolderProjectionTicket(
        AccountNodeViewModel account, long generation, CancellationToken cancellation) =>
        new(account, account.IsUnified ? null : account.Id,
            Volatile.Read(ref folderAccountSelectionRevision), generation,
            mailWorkspaceSession.LoadGeneration, mailViewGeneration, cancellation);

    private bool OwnsFolderProjection(FolderProjectionTicket ticket) =>
        !Volatile.Read(ref disposed) && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref folderRecoveryClosed) &&
        ticket.AccountRevision == Volatile.Read(ref folderAccountSelectionRevision) &&
        ReferenceEquals(SelectedAccount, ticket.Account) &&
        ticket.FolderGeneration == folderLoadGeneration &&
        ticket.LoadGeneration == mailWorkspaceSession.LoadGeneration &&
        ticket.ViewGeneration == mailViewGeneration &&
        !ticket.Cancellation.IsCancellationRequested;

    private void RecordSuppressedFolderAccountSelection()
    {
        lock (folderRecoveryGate)
        {
            if (folderRecoveryClosed) return;
            pendingFolderAccountSelection = true;
            pendingFolderAccountSelectionRevision = Volatile.Read(ref folderAccountSelectionRevision);
            SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                FolderAccountSelectionRecoveryDisposition.PendingSuppression);
        }
    }

    // Shared Tapal folder-selection identity state. The ordinary and refresh
    // adapters keep their own load/account/reader policies and supply their
    // own full continuation when committing this projection's setter stages.
    private sealed class FolderProjectionSelectionProgress
    {
        private readonly MainWindowViewModel owner;
        private long searchIntent;
        private long? previousSearchIntent;
        private readonly long filterIntent;
        private long folderIntent;
        private long folderStorage;
        private FolderNodeViewModel? folder;
        private FolderNodeViewModel? nextFolder;
        private bool folderAttempt;
        private long sourceIntent;
        private long sourceStorage;
        private MailboxSourceItemViewModel? source;
        private MailboxSourceItemViewModel? nextSource;
        private bool sourceAttempt;

        internal FolderProjectionSelectionProgress(MainWindowViewModel owner)
        {
            this.owner = owner;
            searchIntent = owner.mailSearchFieldIntentRevision;
            filterIntent = owner.activeMailboxSourceFilterIntentRevision;
            folderIntent = owner.selectedFolderSelectionIntentRevision;
            folderStorage = owner.selectedFolderStorageRevision;
            folder = owner.selectedFolder;
            sourceIntent = owner.selectedMailboxSourceSetterRevision;
            sourceStorage = owner.selectedMailboxSourceStorageRevision;
            source = owner.selectedMailboxSource;
        }

        internal bool OwnsSelection()
        {
            var ownsFolder = !folderAttempt
                ? owner.selectedFolderSelectionIntentRevision == folderIntent &&
                    owner.selectedFolderStorageRevision == folderStorage &&
                    ReferenceEquals(owner.selectedFolder, folder)
                : (owner.selectedFolderSelectionIntentRevision == folderIntent &&
                   owner.selectedFolderStorageRevision == folderStorage &&
                   ReferenceEquals(owner.selectedFolder, folder)) ||
                  (owner.selectedFolderSelectionIntentRevision == checked(folderIntent + 1) &&
                   (owner.selectedFolderStorageRevision == folderStorage &&
                    ReferenceEquals(owner.selectedFolder, folder) ||
                    owner.selectedFolderStorageRevision == checked(folderStorage + 1) &&
                    ReferenceEquals(owner.selectedFolder, nextFolder)));
            var ownsSource = !sourceAttempt
                ? owner.selectedMailboxSourceSetterRevision == sourceIntent &&
                    owner.selectedMailboxSourceStorageRevision == sourceStorage &&
                    ReferenceEquals(owner.selectedMailboxSource, source)
                : (owner.selectedMailboxSourceSetterRevision == sourceIntent &&
                   owner.selectedMailboxSourceStorageRevision == sourceStorage &&
                   ReferenceEquals(owner.selectedMailboxSource, source)) ||
                  (owner.selectedMailboxSourceSetterRevision == checked(sourceIntent + 1) &&
                   (owner.selectedMailboxSourceStorageRevision == sourceStorage &&
                    ReferenceEquals(owner.selectedMailboxSource, source) ||
                    owner.selectedMailboxSourceStorageRevision == checked(sourceStorage + 1) &&
                    ReferenceEquals(owner.selectedMailboxSource, nextSource)));
            return ownsFolder && ownsSource &&
                owner.activeMailboxSourceFilterIntentRevision == filterIntent &&
                (owner.mailSearchFieldIntentRevision == searchIntent ||
                 previousSearchIntent is { } previous &&
                 owner.mailSearchFieldIntentRevision == previous);
        }

        internal void BeginSearchAttempt()
        {
            previousSearchIntent = searchIntent;
            searchIntent = checked(searchIntent + 1);
        }
        internal bool CompleteSearchAttempt(Func<bool> fullContinuity)
        {
            previousSearchIntent = null;
            return fullContinuity();
        }
        internal void BeginFolderAttempt(FolderNodeViewModel? value)
        {
            nextFolder = value;
            folderAttempt = true;
        }
        internal bool CompleteFolderAttempt(Func<bool> fullContinuity, bool requireAttempt = false)
        {
            var stored = ReferenceEquals(folder, nextFolder)
                ? folderStorage : checked(folderStorage + 1);
            if (requireAttempt && !folderAttempt ||
                owner.selectedFolderSelectionIntentRevision != checked(folderIntent + 1) ||
                owner.selectedFolderStorageRevision != stored ||
                !ReferenceEquals(owner.selectedFolder, nextFolder) || !fullContinuity()) return false;
            folderIntent = checked(folderIntent + 1);
            folderStorage = stored;
            folder = nextFolder;
            folderAttempt = false;
            return fullContinuity();
        }
        internal void BeginSourceAttempt(MailboxSourceItemViewModel? value)
        {
            nextSource = value;
            sourceAttempt = true;
        }
        internal bool CompleteSourceAttempt(Func<bool> fullContinuity)
        {
            var stored = ReferenceEquals(source, nextSource)
                ? sourceStorage : checked(sourceStorage + 1);
            if (!sourceAttempt ||
                owner.selectedMailboxSourceSetterRevision != checked(sourceIntent + 1) ||
                owner.selectedMailboxSourceStorageRevision != stored ||
                !ReferenceEquals(owner.selectedMailboxSource, nextSource) || !fullContinuity()) return false;
            sourceIntent = checked(sourceIntent + 1);
            sourceStorage = stored;
            source = nextSource;
            sourceAttempt = false;
            return fullContinuity();
        }
    }

    // Ordinary folder reads retain one original query/reader cohort. Its
    // load and reservation policy remains separate from refresh.
    private sealed class OrdinaryFolderProjectionProgress
    {
        private readonly MainWindowViewModel owner;
        private readonly MailReaderAdmissionWitness originalReader;
        private long loadGeneration;
        private long? previousLoadGeneration;
        private bool continuationInvalidated;
        internal FolderProjectionSelectionProgress Selection { get; }

        internal OrdinaryFolderProjectionProgress(MainWindowViewModel owner)
        {
            this.owner = owner;
            originalReader = owner.CaptureMailReaderAdmissionWitness(requireActor: false);
            loadGeneration = originalReader.LoadGeneration;
            Selection = new(owner);
            FullContinuity = CaptureFull(originalReader, reserved: false);
            SelectionContinuity = owner.CaptureMailProjectionContinuation(
                OwnsLifetime, OwnsLoad, originalReader,
                requireActor: false, comparePageAndReaderState: false,
                ownsSelectionProjection: Selection.OwnsSelection);
        }

        internal Func<bool> FullContinuity { get; private set; }
        internal Func<bool> SelectionContinuity { get; }
        private bool OwnsLoad(long actual) => actual == loadGeneration ||
            previousLoadGeneration is { } previous && actual == previous;
        private bool OwnsLifetime() => !owner.disposed && !continuationInvalidated;
        private Func<bool> CaptureFull(MailReaderAdmissionWitness reader, bool reserved) =>
            owner.CaptureMailProjectionContinuation(OwnsLifetime,
                OwnsLoad, reader, compareVerifiedReaderReceipt: !reserved,
                requireActor: false, expectedContentReserved: reserved,
                ownsSelectionProjection: Selection.OwnsSelection);

        internal CancellationToken BeginOwnedLoad(Func<bool> mayStart)
        {
            try
            {
                if (!FullContinuity() || !mayStart())
                {
                    continuationInvalidated = true;
                    return new(canceled: true);
                }
                var originalLoadGeneration = loadGeneration;
                previousLoadGeneration = originalLoadGeneration;
                loadGeneration = checked(originalLoadGeneration + 1);
                // The installed session checks this fixed original N under
                // its gate before invoking our probe or detaching/canceling.
                // An unrelated B already at N+1 cannot become our own load.
                var token = owner.mailWorkspaceSession.BeginLoad(CancellationToken.None,
                    () => FullContinuity() && mayStart(),
                    expectedPriorGeneration: originalLoadGeneration);
                previousLoadGeneration = null;
                if (token.IsCancellationRequested || !FullContinuity())
                {
                    continuationInvalidated = true;
                    return new(canceled: true);
                }
                return token;
            }
            catch
            {
                continuationInvalidated = true;
                throw;
            }
            finally { previousLoadGeneration = null; }
        }

        internal long ReserveContentHold()
        {
            if (!FullContinuity()) return 0;
            var reservedReader = originalReader with
            {
                Row = null, RowAccountId = null, RowMessageId = null,
                RowLocalIncarnationToken = null, RowSummaryRevision = 0,
                ReaderGeneration = checked(originalReader.ReaderGeneration + 1),
                ContentGeneration = checked(originalReader.ContentGeneration + 1)
            };
            FullContinuity = CaptureFull(reservedReader, reserved: true);
            var reservedOwner = owner.ReserveMailContentHoldBeforeContextNotification(
                cancelCurrentLoad: false, continuation: FullContinuity);
            return reservedOwner == reservedReader.ContentGeneration && FullContinuity()
                ? reservedOwner : 0;
        }
    }

    private sealed class RefreshFolderProjectionProgress
    {
        private readonly MainWindowViewModel owner;
        private readonly MailReaderAdmissionWitness originalReader;
        private readonly StatusPresentationActorBinding? originalActor;
        private readonly long originalDetailIntent;
        private readonly long originalDetailStorage;
        private readonly long originalListTransition;
        private readonly MailViewingListProjection originalViewing;
        private readonly SavedSearchAccountScopeWitness originalSavedScope;
        private readonly Func<bool> preLoadContinuity;
        private readonly Func<bool> ownedLoadContinuity;
        private readonly long ownedLoadGeneration;
        private bool loadAttempt;
        private bool loadConfirmed;
        private bool invalidated;
        private Func<bool>? fullContinuity;
        private Func<bool>? selectionContinuity;
        private Func<bool>? ownAccountProjection;
        private long expectedContentOwner;
        internal FolderProjectionSelectionProgress Selection { get; }

        internal RefreshFolderProjectionProgress(MainWindowViewModel owner)
        {
            this.owner = owner;
            originalReader = owner.CaptureMailReaderAdmissionWitness(requireActor: false);
            originalActor = owner.statusPresentationActor;
            originalDetailIntent = owner.selectedMessageDetailSetterRevision;
            originalDetailStorage = owner.selectedMessageDetailStorageRevision;
            originalListTransition = owner.mailListTransitionGeneration;
            originalViewing = ListProjectionOf(Volatile.Read(ref owner.viewingPreferencesPresentation));
            originalSavedScope = owner.CaptureSavedSearchAccountScope(owner.activeSavedSearchAccountScope);
            Selection = new(owner);
            ownedLoadGeneration = checked(originalReader.LoadGeneration + 1);
            // Both closures are derived on the original actor turn, before
            // BeginLoad can invoke cancellation callbacks. The second permits
            // only this call's known N+1 session postimage.
            preLoadContinuity = owner.CaptureMailProjectionContinuation(
                () => !owner.disposed, originalReader: originalReader,
                requireActor: false, ownsSelectionProjection: Selection.OwnsSelection);
            ownedLoadContinuity = owner.CaptureMailProjectionContinuation(
                () => !owner.disposed,
                originalReader: originalReader with { LoadGeneration = ownedLoadGeneration },
                requireActor: false, ownsSelectionProjection: Selection.OwnsSelection);
        }

        internal long OriginalLoadGeneration => originalReader.LoadGeneration;
        internal bool OriginalContinuity() => !invalidated &&
            ReferenceEquals(owner.statusPresentationActor, originalActor) &&
            owner.OwnsActiveSavedSearchAccountScope(originalSavedScope) &&
            (loadConfirmed ? ownedLoadContinuity()
                : loadAttempt && owner.mailWorkspaceSession.LoadGeneration == ownedLoadGeneration
                    ? ownedLoadContinuity() : preLoadContinuity());
        internal bool OwnsCallerProgress() => !invalidated &&
            ReferenceEquals(owner.statusPresentationActor, originalActor) &&
            (OriginalContinuity() || OwnsOwnHeldPreAccount() ||
             OwnsHeldSelection() && ownAccountProjection?.Invoke() == true ||
             FullContinuity() || SelectionContinuity());
        internal void SetOwnAccountProjection(Func<bool> ownsAccount) =>
            ownAccountProjection = ownsAccount;
        internal bool BeginOwnedLoad()
        {
            if (loadAttempt || loadConfirmed || !OriginalContinuity()) return false;
            loadAttempt = true;
            return OriginalContinuity();
        }
        internal bool CompleteOwnedLoad(CancellationToken token)
        {
            if (!loadAttempt || token.IsCancellationRequested ||
                !owner.mailWorkspaceSession.OwnsLoad(ownedLoadGeneration, token) ||
                !ownedLoadContinuity())
            {
                invalidated = true;
                return false;
            }
            loadAttempt = false;
            loadConfirmed = true;
            return OriginalContinuity();
        }
        internal bool FullContinuity() =>
            ReferenceEquals(owner.statusPresentationActor, originalActor) &&
            fullContinuity?.Invoke() == true;
        internal bool SelectionContinuity() =>
            ReferenceEquals(owner.statusPresentationActor, originalActor) &&
            selectionContinuity?.Invoke() == true;

        internal bool PrepareOwnAccountPostimage(
            SelectedAccountFlight projectedAccount, long projectedAccountIntent)
        {
            if (!loadConfirmed || !OriginalContinuity()) return false;
            expectedContentOwner = checked(originalReader.ContentGeneration + 1);
            var heldReader = originalReader with
            {
                Account = projectedAccount,
                AccountSelectionIntentRevision = projectedAccountIntent,
                Row = null, RowAccountId = null, RowMessageId = null,
                RowLocalIncarnationToken = null, RowSummaryRevision = 0,
                ReaderGeneration = checked(originalReader.ReaderGeneration + 1),
                ContentGeneration = expectedContentOwner,
                LoadGeneration = ownedLoadGeneration
            };
            bool OwnsLifetime() => !owner.disposed &&
                owner.mailContentPresentationLeaseGate.IsOwner(expectedContentOwner);
            fullContinuity = owner.CaptureMailProjectionContinuation(
                OwnsLifetime, originalReader: heldReader,
                compareVerifiedReaderReceipt: false, requireActor: false,
                expectedContentReserved: true,
                ownsSelectionProjection: Selection.OwnsSelection);
            selectionContinuity = owner.CaptureMailProjectionContinuation(
                () => !owner.disposed, originalReader: heldReader,
                requireActor: false, comparePageAndReaderState: false,
                ownsSelectionProjection: Selection.OwnsSelection);
            return OriginalContinuity();
        }

        // ReserveHold clears the reader before its first notification. Its
        // continuation must recognize that exact partial postimage while the
        // original account still owns the selection; it cannot recapture one.
        internal bool OwnsOwnHeldPreAccount() =>
            OwnsHeldSelection() &&
            owner.OwnsSelectedAccountFlight(originalReader.Account, requireActor: false) &&
            owner.selectedAccountSelectionIntentRevision ==
                originalReader.AccountSelectionIntentRevision;

        internal bool OwnsHeldSelection() => loadConfirmed && expectedContentOwner != 0 &&
            !owner.disposed && Selection.OwnsSelection() &&
            owner.selectedMessageSetterRevision == originalReader.RowSetterRevision &&
            owner.selectedMessageStorageRevision == originalReader.RowStorageRevision &&
            owner.selectedMessageDetailSetterRevision == originalDetailIntent &&
            owner.selectedMessageDetailStorageRevision == originalDetailStorage &&
            owner.mailListTransitionGeneration == originalListTransition &&
            ListProjectionOf(Volatile.Read(ref owner.viewingPreferencesPresentation)) == originalViewing &&
            owner.mailContentPresentationLeaseGate.IsOwner(expectedContentOwner) &&
            owner.mailWorkspaceSession.ReaderGeneration ==
                checked(originalReader.ReaderGeneration + 1) &&
            owner.mailWorkspaceSession.LoadGeneration == ownedLoadGeneration &&
            owner.mailWorkspaceSession.ViewGeneration == originalReader.ViewGeneration &&
            owner.selectedMessage is null && owner.mailContentListReceipt is null &&
            ReferenceEquals(owner.selectedMessageDetail, MessageDetailViewModel.Empty) &&
            Volatile.Read(ref owner.verifiedMailReaderReceipt) is null;

        internal bool HasOwnHold(long ownerId) =>
            ownerId == expectedContentOwner && OwnsOwnHeldPreAccount();
    }

    private bool TryPublishFolderProjection(
        FolderProjectionTicket ticket, IReadOnlyList<MailFolder> rawFolders,
        IReadOnlyList<MailLabel> rawLabels, FolderNodeViewModel[] nextFolders,
        FolderNodeViewModel? restoredFolder, string? searchFolderId,
        string? searchLabelId, MailRefreshIntent? intent = null,
        Func<bool>? mayContinue = null,
        OrdinaryFolderProjectionProgress? ordinaryOrigin = null,
        RefreshFolderProjectionProgress? refreshOrigin = null)
    {
        if (ordinaryOrigin is not null && !ordinaryOrigin.FullContinuity()) return false;
        if (refreshOrigin is not null && !refreshOrigin.FullContinuity()) return false;
        var selectionProgress = ordinaryOrigin?.Selection ?? refreshOrigin?.Selection;
        var contentOwner = mailContentPresentationLeaseGate.IsHeld
            ? mailContentPresentationLeaseGate.Generation
            : ordinaryOrigin is not null ? ordinaryOrigin.ReserveContentHold()
                : ReserveMailContentHoldBeforeContextNotification(cancelCurrentLoad: false);
        if (ordinaryOrigin is not null && contentOwner == 0) return false;
        // Read FullContinuity after ReserveContentHold updates it to the held postimage.
        Func<bool>? progressFull = ordinaryOrigin is not null
            ? ordinaryOrigin.FullContinuity
            : refreshOrigin is not null
                ? refreshOrigin.FullContinuity
                : null;
        // A query continuation may reach this synchronous projection off the
        // ViewModel actor. Refuse before each observable collection/setter step;
        // existing callers receive the same unconfirmed false result.
        bool Owns() => (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            mailContentPresentationLeaseGate.IsOwner(contentOwner) &&
            OwnsFolderProjection(ticket) &&
            (mayContinue is null || mayContinue()) &&
            (refreshOrigin is null || refreshOrigin.FullContinuity()) &&
            (intent is null || activeMailboxSourceFilter == intent.SourceFilter);
        bool Step(Action action)
        {
            if (!Owns()) return false;
            action();
            return Owns();
        }
        bool PublishLabels()
        {
            foreach (var label in rawLabels)
            {
                if (!Step(() => AdvancedSearchLabels.Add(new SearchLabelFilterViewModel(label)))) return false;
                if (!Step(() => LabelTargets.Add(new LabelCategoryTargetViewModel(label)))) return false;
            }
            return Owns();
        }

        if (!Owns()) return false;
        var wasSelectionSuppressed = suppressSelectionLoads;
        var wasSourceSuppressed = suppressSourceSelection;
        var previousContinuation = folderProjectionContinuation;
        folderProjectionContinuation = Owns;
        folderProjectionDepth++;
        suppressSelectionLoads = true;
        suppressSourceSelection = true;
        try
        {
            var rulesProjectionCurrent = CaptureMailRulesEditorProjectionCurrent(Owns);
            if (!InvalidateFutureMailRoutingFolderChoices(Owns)) return false;
            if (!Step(folderRows.Clear)) return false;
            clearingFolderProjectionSearchChoices = true;
            try
            {
                if (!Step(AdvancedSearchFolders.Clear)) return false;
                if (!Step(AdvancedSearchLabels.Clear)) return false;
            }
            finally
            {
                clearingFolderProjectionSearchChoices = false;
            }
            if (!Step(MoveTargets.Clear)) return false;
            if (!Step(LabelTargets.Clear)) return false;
            if (!Step(() => AdvancedSearchFolders.Add(new SearchFolderFilterViewModel(
                    null, "All folders", null, isAllFolders: true)))) return false;
            foreach (var folder in nextFolders)
                if (!Step(() => folderRows.Add(folder))) return false;
            foreach (var folder in rawFolders)
            {
                if (!Step(() => AdvancedSearchFolders.Add(new SearchFolderFilterViewModel(
                        folder.Id, folder.Name, folder.AccountId, isAllFolders: false)))) return false;
                if (!Step(() => MoveTargets.Add(new FolderMoveTargetViewModel(folder)))) return false;
            }

            // Restore keeps its existing label-before-target order; ordinary
            // loads keep their move-target-before-label order.
            if (intent is not null && !PublishLabels()) return false;
            if (!TrySetFolderProjectionField(ref selectedMoveTarget,
                    MoveTargets.FirstOrDefault(target => target.Kind == WellKnownFolder.Archive) ??
                    MoveTargets.FirstOrDefault(target => target.Kind is not WellKnownFolder.Inbox and not WellKnownFolder.Sent),
                    nameof(SelectedMoveTarget), Owns,
                    _ => NotifyCleaningTargetSelectionChanged(Owns))) return false;
            if (rulesProjectionCurrent())
                _ = TrySetFolderProjectionField(ref selectedRuleMoveTarget, SelectedMoveTarget,
                    nameof(SelectedRuleMoveTarget), rulesProjectionCurrent);
            if (!Owns()) return false;
            if (intent is null && !PublishLabels()) return false;
            if (!Step(() => SetSelectedLabelTargetCore(LabelTargets.FirstOrDefault(), Owns))) return false;
            if (rulesProjectionCurrent())
                _ = TrySetFolderProjectionField(ref selectedRuleLabelTarget, SelectedLabelTarget,
                    nameof(SelectedRuleLabelTarget), rulesProjectionCurrent);
            if (!Owns()) return false;
            if (rulesProjectionCurrent()) ReconcileMailRuleEditorTargetsAfterRefresh(rulesProjectionCurrent);
            if (!Owns()) return false;
            selectionProgress?.BeginSearchAttempt();
            bool SetFolderSearch() => SetMailSearchField(ref selectedAdvancedSearchFolder,
                intent?.AdvancedFolderIsAll == true
                    ? AdvancedSearchFolders.FirstOrDefault(folder => folder.IsAllFolders)
                    : FindSearchFolder(searchFolderId),
                nameof(SelectedAdvancedSearchFolder), existingContentOwner: contentOwner,
                continuation: selectionProgress is null ? null : Owns);
            // Preserve the ordinary route's ignored setter bool. Refresh
            // requires that its own exact setter actually committed.
            if (refreshOrigin is null)
            {
                if (!Step(() => _ = SetFolderSearch())) return false;
            }
            else
            {
                var committed = false;
                if (!Step(() => committed = SetFolderSearch()) || !committed) return false;
            }
            if (selectionProgress is not null &&
                !selectionProgress.CompleteSearchAttempt(progressFull!)) return false;
            selectionProgress?.BeginSearchAttempt();
            bool SetLabelSearch() => SetMailSearchField(ref selectedAdvancedSearchLabel,
                FindSearchLabel(searchLabelId), nameof(SelectedAdvancedSearchLabel),
                existingContentOwner: contentOwner,
                continuation: selectionProgress is null ? null : Owns);
            if (refreshOrigin is null)
            {
                if (!Step(() => _ = SetLabelSearch())) return false;
            }
            else
            {
                var committed = false;
                if (!Step(() => committed = SetLabelSearch()) || !committed) return false;
            }
            if (selectionProgress is not null &&
                !selectionProgress.CompleteSearchAttempt(progressFull!)) return false;
            var projectedFolder = restoredFolder ??
                Folders.FirstOrDefault(folder => folder.Kind == WellKnownFolder.Inbox) ??
                Folders.FirstOrDefault();
            selectionProgress?.BeginFolderAttempt(projectedFolder);
            if (!Step(() => SetSelectedFolderFromSourceProjection(
                    projectedFolder, contentOwner, Owns))) return false;
            if (selectionProgress is not null &&
                !selectionProgress.CompleteFolderAttempt(progressFull!,
                    requireAttempt: refreshOrigin is not null)) return false;
            if (!Step(() => RebuildMailboxSources(intent, Owns, contentOwner,
                    onSelectedSourceAttempt: selectionProgress is null
                        ? null : selectionProgress.BeginSourceAttempt))) return false;
            if (selectionProgress is not null &&
                !selectionProgress.CompleteSourceAttempt(progressFull!)) return false;
            return Owns();
        }
        finally
        {
            suppressSelectionLoads = wasSelectionSuppressed;
            suppressSourceSelection = wasSourceSuppressed;
            folderProjectionContinuation = previousContinuation;
            folderProjectionDepth--;
            ObserveFolderSelectionSuppressionExit();
            ObserveMailContentSuppressionExit();
        }
    }

    // Folder publication owns this route explicitly. Ordinary public setters
    // keep their original generated/manual contracts and do not borrow it.
    private bool TrySetFolderProjectionField<T>(
        ref T field, T value, string propertyName, Func<bool> owns,
        Action<T>? changed = null)
    {
        if (!owns()) return false;
        if (EqualityComparer<T>.Default.Equals(field, value)) return owns();
        OnPropertyChanging(propertyName);
        if (!owns()) return false;
        field = value;
        changed?.Invoke(value);
        if (!owns()) return false;
        OnPropertyChanged(propertyName);
        return owns();
    }

    private void ObserveFolderSelectionSuppressionExit()
    {
        // Read only the bounded pending bit before any owner/UI state. There is
        // no scheduling or behavior change for an ordinary suppression exit.
        lock (folderRecoveryGate)
            if (!pendingFolderAccountSelection || folderRecoveryClosed) return;
        if (folderProjectionDepth != 0 || suppressSelectionLoads || suppressSourceSelection) return;
        if (folderRecoveryDispatcher is null ||
            statusPresentationActor is not { IsHeadless: false, IsCurrentActor: true } ||
            !folderRecoveryDispatcher.CheckAccess())
        {
            lock (folderRecoveryGate)
            {
                pendingFolderAccountSelection = false;
                SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                    FolderAccountSelectionRecoveryDisposition.HeldOwnerUnavailable);
            }
            return;
        }
        lock (folderRecoveryGate)
            folderRecoveryAwaitingSuppressionExit = false;
        QueueFolderRecoveryResume();
    }

    private void QueueFolderRecoveryResume()
    {
        long id;
        bool attachShutdown;
        lock (folderRecoveryGate)
        {
            if (folderRecoveryClosed || !pendingFolderAccountSelection ||
                activeFolderRecovery is not null || folderRecoveryResumeAcknowledgementPending ||
                folderRecoveryAwaitingSuppressionExit) return;
            if (folderRecoveryResumeId == long.MaxValue)
            {
                pendingFolderAccountSelection = false;
                SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                    FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed);
                FinishFolderRecoveryDrainLocked();
                return;
            }
            id = ++folderRecoveryResumeId;
            folderRecoveryResumeReserved = true;
            folderRecoveryResumeAcknowledgementPending = true;
            if (folderRecoveryDrain is null || folderRecoveryDrain.Task.IsCompleted)
                folderRecoveryDrain = new(TaskCreationOptions.RunContinuationsAsynchronously);
            SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                FolderAccountSelectionRecoveryDisposition.Queued);
            attachShutdown = !folderRecoveryShutdownObserved;
            folderRecoveryShutdownObserved = true;
        }
        try
        {
            if (attachShutdown)
            {
                // Avalonia 12.1.1 declares a field-like public lifecycle event
                // with no actor-only accessor. This worker-side subscription
                // touches no VM/UI values. The observed resume operation is
                // also the receipt for an already-finished, missed shutdown.
                folderRecoveryDispatcher!.ShutdownStarted += OnFolderRecoveryDispatcherShutdown;
                lock (folderRecoveryGate)
                    if (folderRecoveryClosed)
                        folderRecoveryDispatcher.ShutdownStarted -= OnFolderRecoveryDispatcherShutdown;
            }
            // ID-only queued intent. No account, folder result or flight state
            // survives local holding solely through an inert dispatcher closure.
            var operation = folderRecoveryDispatcher!.InvokeAsync(
                () => ResumeFolderRecoveryOnActor(id), DispatcherPriority.Background,
                CancellationToken.None);
            lock (folderRecoveryGate)
            {
                if (folderRecoveryResumeAcknowledgementPending && folderRecoveryResumeId == id)
                    folderRecoveryResumeOperation = operation;
            }
            if (Volatile.Read(ref folderRecoveryClosed)) operation.Abort();
            _ = operation.GetTask().ContinueWith(
                task => ObserveFolderRecoveryResume(id, task), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception error)
        {
            ObserveFolderRecoveryResume(id, Task.FromException(error));
        }
    }

    private void ResumeFolderRecoveryOnActor(long id)
    {
        lock (folderRecoveryGate)
        {
            if (!folderRecoveryResumeReserved || folderRecoveryResumeId != id) return;
            folderRecoveryResumeReserved = false;
            if (folderRecoveryClosed)
            {
                FinishFolderRecoveryDrainLocked();
                return;
            }
            folderRecoveryResumeClaimed = true;
        }
        try { ResumeFolderRecoveryCoreOnActor(); }
        finally
        {
            lock (folderRecoveryGate)
            {
                folderRecoveryResumeClaimed = false;
                FinishFolderRecoveryDrainLocked();
            }
        }
    }

    private void ResumeFolderRecoveryCoreOnActor()
    {
        if (statusPresentationActor is not { IsHeadless: false, IsCurrentActor: true } ||
            !folderRecoveryDispatcher!.CheckAccess())
        {
            HoldPendingFolderRecovery(FolderAccountSelectionRecoveryDisposition.HeldOwnerUnavailable);
            return;
        }
        if (folderProjectionDepth != 0 || suppressSelectionLoads || suppressSourceSelection)
        {
            lock (folderRecoveryGate)
            {
                folderRecoveryAwaitingSuppressionExit = true;
                SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                    FolderAccountSelectionRecoveryDisposition.PendingSuppression);
                FinishFolderRecoveryDrainLocked();
            }
            return;
        }

        var account = SelectedAccount;
        var revision = Volatile.Read(ref folderAccountSelectionRevision);
        if (!initialized || account is null || Volatile.Read(ref disposed) ||
            Volatile.Read(ref startupShutdownRequested))
        {
            HoldPendingFolderRecovery(FolderAccountSelectionRecoveryDisposition.HeldSuperseded);
            return;
        }
        lock (folderRecoveryGate)
        {
            if (folderRecoveryClosed) { FinishFolderRecoveryDrainLocked(); return; }
            if (!pendingFolderAccountSelection || revision <= lastFolderRecoveryAccountRevision)
            {
                pendingFolderAccountSelection = false;
                FinishFolderRecoveryDrainLocked();
                return;
            }
        }
        var token = BeginMailLoad(() =>
            !Volatile.Read(ref disposed) && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref folderRecoveryClosed) &&
            revision == Volatile.Read(ref folderAccountSelectionRevision) &&
            ReferenceEquals(SelectedAccount, account));
        // A cancellation callback can synchronously select and start B. The
        // losing A must not advance folderLoadGeneration before B publishes.
        if (token.IsCancellationRequested)
        {
            HoldPendingFolderRecoveryIfRevision(revision,
                FolderAccountSelectionRecoveryDisposition.HeldSuperseded);
            return;
        }
        var ticket = CaptureFolderProjectionTicket(account, ++folderLoadGeneration, token);
        if (ticket.AccountRevision != revision || !OwnsFolderProjection(ticket))
        {
            HoldPendingFolderRecoveryIfRevision(revision,
                FolderAccountSelectionRecoveryDisposition.HeldSuperseded);
            return;
        }
        FolderRecoveryFlight flight;
        CancellationToken lifetime;
        lock (folderRecoveryGate)
        {
            if (folderRecoveryClosed) { FinishFolderRecoveryDrainLocked(); return; }
            if (folderRecoveryFlightId == long.MaxValue)
            {
                pendingFolderAccountSelection = false;
                SetFolderRecoveryObservationLocked(revision,
                    FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed);
                FinishFolderRecoveryDrainLocked();
                return;
            }
            pendingFolderAccountSelection = false;
            lastFolderRecoveryAccountRevision = revision;
            flight = new(checked(++folderRecoveryFlightId), ticket);
            activeFolderRecovery = flight;
            lastFolderRecoveryReceipt = flight.Settlement.Task;
            folderRecoveryLifetimeCancellation ??= new();
            lifetime = folderRecoveryLifetimeCancellation.Token;
            SetFolderRecoveryObservationLocked(revision,
                FolderAccountSelectionRecoveryDisposition.ReadingFolders);
        }
        // Do not inherit an Avalonia synchronization context in a query service.
        // Only immutable ticket scalars and read-only query results cross back.
        try
        {
            _ = Task.Run(() => RunFolderOnlyRecoveryAsync(flight, lifetime)).ContinueWith(
                task =>
                {
                    if (task.IsFaulted)
                    {
                        var error = task.Exception!.InnerException ?? task.Exception;
                        flight.Settlement.TrySetException(error);
                    }
                    // The actual producer Task has now completed, including
                    // every query and observed publication operation. Only
                    // then release its slot or admit a newer coalesced owner.
                    FinishFolderRecoveryFlight(flight, flight.Outcome);
                },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception error)
        {
            flight.Settlement.TrySetException(error);
            FinishFolderRecoveryFlight(flight,
                FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed);
        }
    }

    private async Task RunFolderOnlyRecoveryAsync(FolderRecoveryFlight flight, CancellationToken lifetime)
    {
        var outcome = FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed;
        Exception? queryError = null;
        MailFolder[] folders = [];
        MailLabel[] labels = [];
        // The query input is a captured scalar. Never read the mutable account
        // or coupled VM selection after an off-actor await.
        var queryAccountId = flight.Ticket.QueryAccountId;
        try
        {
            try
            {
                lifetime.ThrowIfCancellationRequested();
                folders = (await queryService.ListFoldersAsync(queryAccountId, lifetime)
                    .ConfigureAwait(false)).ToArray();
                labels = (await queryService.ListLabelsAsync(queryAccountId, lifetime)
                    .ConfigureAwait(false)).ToArray();
                lifetime.ThrowIfCancellationRequested();
            }
            catch (Exception error)
            {
                queryError = error;
            }

            if (!lifetime.IsCancellationRequested)
            {
                var operation = folderRecoveryDispatcher!.InvokeAsync(() =>
                {
                    var ticket = flight.Ticket;
                    if (!OwnsFolderProjection(ticket))
                    {
                        outcome = FolderAccountSelectionRecoveryDisposition.HeldSuperseded;
                        return;
                    }
                    if (queryError is null)
                    {
                        var selectedFolder = SelectedFolder;
                        var nextFolders = BuildMailboxFolderNodes(ticket.Account, selectedFolder, folders);
                        var restoredFolder = selectedFolder is null ? null : nextFolders.FirstOrDefault(folder =>
                            string.Equals(folder.Id, selectedFolder.Id, StringComparison.Ordinal) &&
                            string.Equals(folder.AccountId, selectedFolder.AccountId, StringComparison.Ordinal) &&
                            folder.Kind == selectedFolder.Kind && folder.IsUnified == selectedFolder.IsUnified);
                        if (!TryPublishFolderProjection(ticket, folders, labels, nextFolders,
                                restoredFolder, SelectedAdvancedSearchFolder?.FolderId,
                                SelectedAdvancedSearchLabel?.Id))
                        {
                            outcome = FolderAccountSelectionRecoveryDisposition.HeldSuperseded;
                            return;
                        }
                        outcome = FolderAccountSelectionRecoveryDisposition.FoldersRecoveredMessagesUnconfirmed;
                    }
                    if (!OwnsFolderProjection(ticket)) return;
                    var loading = MailLoading.TrySetErrorOwned(queryError is null
                        ? "Folders recovered for this account. Refresh the mailbox to confirm messages and the reader."
                        : "Folder recovery is unconfirmed. Refresh the mailbox for this selection.",
                        () => OwnsFolderProjection(ticket));
                    if (!loading.IsConfirmed)
                        outcome = FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed;
                    if (!OwnsFolderProjection(ticket))
                        outcome = FolderAccountSelectionRecoveryDisposition.HeldSuperseded;
                }, DispatcherPriority.Background, lifetime);
                await operation.GetTask().ConfigureAwait(false);
            }
            else outcome = FolderAccountSelectionRecoveryDisposition.Closed;

            if (queryError is not null && !lifetime.IsCancellationRequested)
                flight.Settlement.TrySetException(queryError);
            else flight.Settlement.TrySetResult(outcome);
        }
        catch (Exception error)
        {
            outcome = FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed;
            flight.Settlement.TrySetException(queryError ?? error);
        }
        finally
        {
            flight.Outcome = outcome;
        }
    }

    private void ObserveFolderRecoveryResume(long id, Task settlement)
    {
        if (settlement.IsFaulted) _ = settlement.Exception;
        bool resume;
        lock (folderRecoveryGate)
        {
            if (!folderRecoveryResumeAcknowledgementPending || folderRecoveryResumeId != id) return;
            folderRecoveryResumeAcknowledgementPending = false;
            folderRecoveryResumeReserved = false;
            folderRecoveryResumeOperation = null;
            if (!settlement.IsCompletedSuccessfully)
            {
                pendingFolderAccountSelection = false;
                SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision,
                    FolderAccountSelectionRecoveryDisposition.HeldRefreshUnconfirmed);
            }
            resume = settlement.IsCompletedSuccessfully && pendingFolderAccountSelection &&
                !folderRecoveryClosed && !folderRecoveryAwaitingSuppressionExit &&
                activeFolderRecovery is null;
            FinishFolderRecoveryDrainLocked();
        }
        if (!settlement.IsCompletedSuccessfully) _ = CloseFolderAccountSelectionRecovery();
        else if (resume) QueueFolderRecoveryResume();
    }

    private void HoldPendingFolderRecoveryIfRevision(
        long revision, FolderAccountSelectionRecoveryDisposition disposition)
    {
        lock (folderRecoveryGate)
        {
            // A nested selection may have installed a newer pending revision.
            // Its queued resume, receipt and disposition belong to that owner.
            if (folderRecoveryClosed || !pendingFolderAccountSelection ||
                pendingFolderAccountSelectionRevision != revision) return;
            pendingFolderAccountSelection = false;
            SetFolderRecoveryObservationLocked(revision, disposition);
            FinishFolderRecoveryDrainLocked();
        }
    }

    private void HoldPendingFolderRecovery(FolderAccountSelectionRecoveryDisposition disposition)
    {
        lock (folderRecoveryGate)
        {
            pendingFolderAccountSelection = false;
            SetFolderRecoveryObservationLocked(pendingFolderAccountSelectionRevision, disposition);
            FinishFolderRecoveryDrainLocked();
        }
    }

    private void FinishFolderRecoveryFlight(
        FolderRecoveryFlight flight, FolderAccountSelectionRecoveryDisposition outcome)
    {
        // Owner observation of each admitted receipt is independent of drainage.
        if (flight.Settlement.Task.IsFaulted) _ = flight.Settlement.Task.Exception;
        bool resume;
        lock (folderRecoveryGate)
        {
            if (!ReferenceEquals(activeFolderRecovery, flight)) return;
            activeFolderRecovery = null;
            if (!pendingFolderAccountSelection)
                SetFolderRecoveryObservationLocked(flight.Ticket.AccountRevision,
                    folderRecoveryClosed ? FolderAccountSelectionRecoveryDisposition.Closed : outcome);
            resume = pendingFolderAccountSelection && !folderRecoveryClosed;
            if (!resume) FinishFolderRecoveryDrainLocked();
        }
        // A new selection is coalesced; an unchanged failed selection is never
        // retried. This schedules one observed ID-only turn, never recursion.
        if (resume) QueueFolderRecoveryResume();
    }

    private void FinishFolderRecoveryDrainLocked()
    {
        if (activeFolderRecovery is null && !folderRecoveryResumeReserved &&
            !folderRecoveryResumeClaimed && !folderRecoveryResumeAcknowledgementPending)
            folderRecoveryDrain?.TrySetResult(true);
    }

    private void SetFolderRecoveryObservationLocked(
        long revision, FolderAccountSelectionRecoveryDisposition disposition) =>
        Volatile.Write(ref folderRecoveryObservation, new(revision, disposition));

    private void OnFolderRecoveryDispatcherShutdown(object? sender, EventArgs args) =>
        _ = CloseFolderAccountSelectionRecovery();

    // This is admission closure plus a real owned-query/operation drain. A
    // claimed read may begin after closure, but its lifetime token and owner
    // ticket forbid publication. Await outside a synchronous actor action.
    private Task CloseFolderAccountSelectionRecovery()
    {
        DispatcherOperation? queued;
        CancellationTokenSource? cancellation;
        Task drain;
        bool detach;
        lock (folderRecoveryGate)
        {
            if (folderRecoveryClosed) return folderRecoveryClosedCompletion.Task;
            Volatile.Write(ref folderRecoveryClosed, true);
            pendingFolderAccountSelection = false;
            folderRecoveryResumeReserved = false;
            queued = folderRecoveryResumeOperation;
            folderRecoveryResumeOperation = null;
            detach = folderRecoveryShutdownObserved;
            folderRecoveryShutdownObserved = false;
            cancellation = folderRecoveryLifetimeCancellation;
            FinishFolderRecoveryDrainLocked();
            drain = folderRecoveryDrain?.Task ?? Task.CompletedTask;
        }
        if (detach)
            folderRecoveryDispatcher!.ShutdownStarted -= OnFolderRecoveryDispatcherShutdown;
        queued?.Abort();
        _ = FinishFolderRecoveryCloseAsync(drain, cancellation);
        return folderRecoveryClosedCompletion.Task;
    }

    private async Task FinishFolderRecoveryCloseAsync(Task drain, CancellationTokenSource? cancellation)
    {
        Exception? firstError = null;
        Task cancel;
        try { cancel = cancellation?.CancelAsync() ?? Task.CompletedTask; }
        catch (Exception error)
        {
            firstError = error;
            cancel = Task.CompletedTask;
        }
        try
        {
            await Task.WhenAll(drain, cancel).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            firstError ??= error;
        }
        try { cancellation?.Dispose(); }
        catch (Exception error) { firstError ??= error; }
        if (firstError is null) folderRecoveryClosedCompletion.TrySetResult(true);
        else
        {
            folderRecoveryClosedCompletion.TrySetException(firstError);
            _ = folderRecoveryClosedCompletion.Task.Exception;
        }
    }
}
