using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.App.Services;
using Tapal.App.Localization;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long loadMoreOperationRevision;
    private sealed record PreFolderHoldBulkSelectionSnapshot(
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? PriorEnteredCohort,
        long BulkSelectionRevision,
        BulkSelectionRowWitness[]? BulkSelectedRowWitnesses,
        HashSet<(string AccountId, string MessageId)> BulkSelectedIds);
    private async Task<bool> LoadFoldersAndMessagesAsync(
        CancellationToken cancellationToken,
        MailRefreshIntent? refreshIntent = null,
        Func<bool>? mayPublishHeadline = null,
        bool foldersOnly = false,
        Func<bool>? mayStart = null,
        Action<LoadingStateViewModel.TransitionWitness>? onVerifiedLoading = null,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication = null,
        Action<MailFolderContextReceipt>? onVerifiedFolderContext = null,
        RefreshFolderProjectionProgress? refreshOrigin = null,
        LoadingStateViewModel.TransitionWitness? expectedRefreshStatus = null,
        Action<MailPageFailureAuthority>? onOwnedRefreshPage = null,
        OriginalMoveReturnToListPageDecision? returnToList = null)
    {
        if (mayStart?.Invoke() == false) return false;
        if ((refreshIntent is not null && refreshOrigin is null) ||
            (refreshOrigin is not null && !refreshOrigin.FullContinuity())) return false;
        if (refreshIntent is null && refreshOrigin is not null && expectedRefreshStatus is null)
            return false;
        if (mailContentActorHandoffUnavailable) return false;
        if (foldersOnly && refreshIntent is not null) return false;
        // Freeze before TryStartLatest can cancel a previous producer. The
        // refresh-intent path keeps its separate original receipt policy.
        var ordinaryOrigin = refreshIntent is null && refreshOrigin is null
            ? new OrdinaryFolderProjectionProgress(this) : null;
        if (ordinaryOrigin is not null && !ordinaryOrigin.FullContinuity()) return false;
        if (mailContentFolderFlights is null)
            return await LoadFoldersAndMessagesCoreAsync(cancellationToken,
                refreshIntent, mayPublishHeadline, null, foldersOnly, mayStart, onVerifiedLoading,
                onVerifiedPublication, onVerifiedFolderContext, ordinaryOrigin, refreshOrigin,
                expectedRefreshStatus, onOwnedRefreshPage, returnToList);

        var result = false;
        var start = mailContentFolderFlights.TryStartLatest(async flight =>
        {
            if (mayStart?.Invoke() == false ||
                ordinaryOrigin is not null && !ordinaryOrigin.FullContinuity() ||
                refreshOrigin is not null && !refreshOrigin.FullContinuity()) return;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, flight.Token);
            try
            {
                result = await LoadFoldersAndMessagesCoreAsync(linked.Token,
                    refreshIntent, mayPublishHeadline, flight, foldersOnly, mayStart, onVerifiedLoading,
                    onVerifiedPublication, onVerifiedFolderContext, ordinaryOrigin,
                    refreshOrigin, expectedRefreshStatus, onOwnedRefreshPage,
                    returnToList).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result = false;
            }
        });
        if (start.Admission != FilesPageProducerAdmission.Accepted ||
            start.Producer is null) return false;
        await start.Producer;
        return result;
    }

    private async Task<bool> LoadFoldersAndMessagesCoreAsync(
        CancellationToken cancellationToken,
        MailRefreshIntent? refreshIntent,
        Func<bool>? mayPublishHeadline,
        FilesPageProducerCoordinator.Flight? flight, bool foldersOnly, Func<bool>? mayStart,
        Action<LoadingStateViewModel.TransitionWitness>? onVerifiedLoading,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication,
        Action<MailFolderContextReceipt>? onVerifiedFolderContext,
        OrdinaryFolderProjectionProgress? ordinaryOrigin,
        RefreshFolderProjectionProgress? refreshOrigin,
        LoadingStateViewModel.TransitionWitness? expectedRefreshStatus,
        Action<MailPageFailureAuthority>? onOwnedRefreshPage,
        OriginalMoveReturnToListPageDecision? returnToList)
    {
        if (mayStart?.Invoke() == false ||
            ordinaryOrigin is not null && !ordinaryOrigin.FullContinuity() ||
            refreshOrigin is not null && !refreshOrigin.FullContinuity()) return false;
        var selectedAccount = SelectedAccount;
        var accountFlight = CaptureSelectedAccountFlight();
        var accountSelectionIntent = selectedAccountSelectionIntentRevision;
        bool OwnsAccountSource() => accountSelectionIntent == selectedAccountSelectionIntentRevision &&
            OwnsSelectedAccountFlight(accountFlight, requireActor: false);
        if (!initialized || selectedAccount is null || disposed ||
            startupShutdownRequested || Volatile.Read(ref folderRecoveryClosed))
        {
            return false;
        }

        var loadGeneration = ++folderLoadGeneration;
        if (refreshIntent is not null)
        {
            MailFolderContextReceipt? completedFolder = null;
            var restored = await RestoreFoldersForMailRefreshAsync(refreshIntent, loadGeneration,
                cancellationToken, flight, refreshOrigin!, receipt => completedFolder = receipt);
            if (!restored || completedFolder is not { } originalFolder ||
                !OwnsMailFolderContextReceipt(originalFolder, requireActor: false)) return false;
            onVerifiedFolderContext?.Invoke(originalFolder);
            return OwnsMailFolderContextReceipt(originalFolder, requireActor: false);
        }

        // Action-triggered reloads also need an owner that account/folder selection can cancel.
        if (!cancellationToken.CanBeCanceled)
        {
            bool MayBeginLoad() => mayStart?.Invoke() != false &&
                !Volatile.Read(ref startupShutdownRequested) &&
                !Volatile.Read(ref folderRecoveryClosed) &&
                ReferenceEquals(selectedAccount, accountFlight.Account) &&
                OwnsSelectedAccountFlight(accountFlight) && OwnsAccountSource();
            cancellationToken = ordinaryOrigin is null
                ? BeginMailLoad(MayBeginLoad)
                : ordinaryOrigin.BeginOwnedLoad(MayBeginLoad);
            if (cancellationToken.IsCancellationRequested) return false;
        }

        var ticket = CaptureFolderProjectionTicket(selectedAccount, loadGeneration, cancellationToken);
        bool OwnsFolderTicketSource() => OwnsAccountSource() && OwnsFolderProjection(ticket);
        bool OwnsFolderSource() => OwnsFolderTicketSource() &&
            (ordinaryOrigin is null || ordinaryOrigin.FullContinuity()) &&
            (refreshOrigin is null || refreshOrigin.FullContinuity()) &&
            // A folders-only navigation can lose its original Task/Files
            // source while the account and ordinary folder ticket stay equal.
            // Keep that exact caller through both awaits and publication;
            // ordinary message loads and null-default callers are unchanged.
            (!foldersOnly || mayStart?.Invoke() != false);
        var selectedFolder = SelectedFolder;
        var selectedSearchFolderId = SelectedAdvancedSearchFolder?.FolderId;
        var selectedSearchLabelId = SelectedAdvancedSearchLabel?.Id;
        IReadOnlyList<MailFolder> rawFolders;
        IReadOnlyList<MailLabel> rawLabels;
        try
        {
            rawFolders = await queryService.ListFoldersAsync(ticket.QueryAccountId, cancellationToken);
            if (!OwnsFolderSource()) return false;
            rawLabels = await queryService.ListLabelsAsync(ticket.QueryAccountId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (!OwnsFolderSource()) return false;

        var nextFolders = BuildMailboxFolderNodes(selectedAccount, selectedFolder, rawFolders);
        var restoredFolder = selectedFolder is null ? null : nextFolders.FirstOrDefault(folder =>
            string.Equals(folder.Id, selectedFolder.Id, StringComparison.Ordinal) &&
            string.Equals(folder.AccountId, selectedFolder.AccountId, StringComparison.Ordinal) &&
            folder.Kind == selectedFolder.Kind &&
            folder.IsUnified == selectedFolder.IsUnified);

        PreFolderHoldBulkSelectionSnapshot? preFolderHoldBulkSelection = null;
        bool PublishFolders(Func<bool> current)
        {
            bool Owns() => current() && OwnsFolderSource();
            if (!Owns()) return false;
            if (!mailContentPresentationLeaseGate.IsHeld &&
                messageRows.Any(row => row.IsSelected))
            {
                preFolderHoldBulkSelection = new PreFolderHoldBulkSelectionSnapshot(
                    mailContentListReceipt?.EnteredSpecialFolderCohort,
                    Interlocked.Read(ref bulkSelectionIntentRevision),
                    CaptureBulkSelectionRowWitnesses(),
                    messageRows
                        .Where(row => row.IsSelected)
                        .Select(row => (row.AccountId, row.Id))
                        .ToHashSet());
            }
            return TryPublishFolderProjection(ticket, rawFolders, rawLabels, nextFolders,
                restoredFolder, selectedSearchFolderId, selectedSearchLabelId,
                mayContinue: Owns, ordinaryOrigin: ordinaryOrigin,
                refreshOrigin: refreshOrigin) && Owns();
        }
        var foldersPublished = flight is null
            ? PublishFolders(() => OwnsFolderSource())
            : await mailContentFolderFlights!.TryPublishAsync(flight, PublishFolders) ==
                MailContentActorPublicationKind.CommittedCurrent;
        if (!foldersPublished)
        {
            // The projection may have begun before a notification changed the
            // account. Stop it without clearing newer state or undoing an
            // acknowledged caller effect; recovery has its own disposition.
            return false;
        }

        if (foldersOnly)
            return OwnsFolderSource() &&
                (flight is null || flight.IsCurrent);

        bool StillOwned() => OwnsFolderTicketSource() &&
            (ordinaryOrigin is null || ordinaryOrigin.SelectionContinuity()) &&
            (refreshOrigin is null || refreshOrigin.SelectionContinuity());
        Func<bool>? beforePageReservation = ordinaryOrigin?.FullContinuity;
        if (beforePageReservation is null && refreshOrigin is not null)
            beforePageReservation = refreshOrigin.FullContinuity;
        if (!OwnsFolderSource()) return false;
        MailPageFailureAuthority? pageFailure = null;
        if (refreshOrigin is not null && expectedRefreshStatus is { } originalStatus)
        {
            var ownedPage = new MailPageFailureAuthority(originalStatus, OwnsFolderSource);
            pageFailure = ownedPage;
            // Export only when the genuine page producer has entered and
            // installed its own source/status out-slots below.
            ownedPage.OnOwnerEntered = () => onOwnedRefreshPage?.Invoke(ownedPage);
            if (!OwnsFolderSource() ||
                !MailLoading.OwnsTransitionWitness(originalStatus)) return false;
        }
        var priorListReceipt = mailContentListReceipt;
        LoadingStateViewModel.TransitionWitness? completedLoading = null;
        MailContentPagePublicationReceipt? completedPublication = null;
        try
        {
            await LoadMessagesAsync(cancellationToken, StillOwned,
                mayPublishHeadline: mayPublishHeadline,
                onVerifiedLoading: witness => completedLoading = witness,
                onVerifiedPublication: receipt => completedPublication = receipt,
                beforePageReservation: beforePageReservation,
                pageFailureAuthority: pageFailure,
                returnToList: returnToList,
                preFolderHoldBulkSelection: preFolderHoldBulkSelection);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        var listReceipt = mailContentListReceipt;
        bool OwnsCompletedPage() => StillOwned() && listReceipt is not null &&
            !ReferenceEquals(listReceipt, priorListReceipt) &&
            OwnsMailContentListReceipt(listReceipt) &&
            ReferenceEquals(mailContentListReceipt, listReceipt) &&
            completedPublication is { } publication &&
            ReferenceEquals(publication.List, listReceipt) &&
            OwnsMailContentPagePublicationReceipt(publication, requireActor: false) &&
            completedLoading is { } witness && MailLoading.OwnsTransitionWitness(witness) &&
            !mailContentPresentationLeaseGate.IsHeld && MailLoading.IsReady;
        if (!OwnsCompletedPage()) return false;
        onVerifiedLoading?.Invoke(completedLoading!.Value);
        if (!OwnsCompletedPage()) return false;
        onVerifiedPublication?.Invoke(completedPublication!);
        return OwnsCompletedPage();
    }

    private async Task<bool> RestoreFoldersForMailRefreshAsync(
        MailRefreshIntent intent,
        long folderGeneration,
        CancellationToken cancellationToken,
        FilesPageProducerCoordinator.Flight? flight,
        RefreshFolderProjectionProgress refreshOrigin,
        Action<MailFolderContextReceipt>? onVerifiedFolderContext = null)
    {
        if (!refreshOrigin.FullContinuity()) return false;
        var selectedAccount = SelectedAccount;
        var selectedFolder = SelectedFolder;
        var accountFlight = CaptureSelectedAccountFlight();
        var accountSelectionIntent = selectedAccountSelectionIntentRevision;
        bool OwnsAccountSource() => accountSelectionIntent == selectedAccountSelectionIntentRevision &&
            OwnsSelectedAccountFlight(accountFlight, requireActor: false);
        if (selectedAccount is null ||
            !string.Equals(selectedAccount.Id, intent.AccountId, StringComparison.Ordinal) ||
            selectedAccount.IsUnified != intent.AccountIsUnified)
        {
            return false;
        }

        var ticket = CaptureFolderProjectionTicket(selectedAccount, folderGeneration, cancellationToken);
        bool OwnsFolderSource() => OwnsAccountSource() && OwnsFolderProjection(ticket) &&
            refreshOrigin.FullContinuity();
        if (!OwnsFolderSource()) return false;
        var rawFolders = await queryService.ListFoldersAsync(ticket.QueryAccountId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OwnsFolderSource()) return false;
        var rawLabels = await queryService.ListLabelsAsync(ticket.QueryAccountId, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var nextFolders = BuildMailboxFolderNodes(selectedAccount, selectedFolder, rawFolders);
        var restoredFolder = nextFolders.FirstOrDefault(folder =>
            string.Equals(folder.Id, intent.FolderId, StringComparison.Ordinal) &&
            folder.Kind == intent.FolderKind &&
            folder.IsUnified == intent.FolderIsUnified &&
            string.Equals(folder.AccountId, intent.AccountIsUnified ? "unified" : intent.AccountId,
                StringComparison.Ordinal));
        if (!OwnsFolderSource() || restoredFolder is null ||
            (intent.AdvancedFolderId is not null &&
                !rawFolders.Any(folder =>
                    string.Equals(folder.Id, intent.AdvancedFolderId, StringComparison.Ordinal) &&
                    string.Equals(folder.AccountId, intent.AdvancedFolderAccountId, StringComparison.Ordinal))) ||
            (intent.AdvancedLabelId is not null &&
                !rawLabels.Any(label =>
                    string.Equals(label.Id, intent.AdvancedLabelId, StringComparison.Ordinal) &&
                    string.Equals(label.AccountId, intent.AdvancedLabelAccountId, StringComparison.Ordinal))) ||
            (intent.SourceLabelId is not null &&
                !rawLabels.Any(label =>
                    string.Equals(label.Id, intent.SourceLabelId, StringComparison.Ordinal) &&
                    string.Equals(label.AccountId, intent.SourceLabelAccountId, StringComparison.Ordinal))) ||
            (intent.SavedSearchId is not null &&
                !SavedSearches.Any(search => string.Equals(search.Id, intent.SavedSearchId, StringComparison.Ordinal))) ||
            activeMailboxSourceFilter != intent.SourceFilter ||
            mailViewGeneration != intent.ViewGeneration)
        {
            return false;
        }

        bool PublishFolders(Func<bool> current)
        {
            bool Owns() => current() && OwnsFolderSource();
            if (!Owns() ||
                !TryPublishFolderProjection(ticket, rawFolders, rawLabels, nextFolders,
                    restoredFolder, intent.AdvancedFolderId, intent.AdvancedLabelId, intent,
                    mayContinue: Owns, refreshOrigin: refreshOrigin) || !Owns()) return false;
            var admission = CaptureMailReaderAdmissionWitness();
            var sourceContinuity = CaptureMailProjectionContinuation(
                () => OwnsFolderSource(), originalReader: admission,
                requireActor: false);
            bool OwnsFolderSelection() => OwnsAccountSource() &&
                OwnsFolderProjection(ticket) && refreshOrigin.SelectionContinuity();
            var selectionContinuity = CaptureMailProjectionContinuation(
                OwnsFolderSelection, originalReader: admission,
                requireActor: false, comparePageAndReaderState: false);
            var receipt = new MailFolderContextReceipt(admission, sourceContinuity, selectionContinuity);
            if (!OwnsMailFolderContextReceipt(receipt)) return false;
            onVerifiedFolderContext?.Invoke(receipt);
            return Owns() && OwnsMailFolderContextReceipt(receipt);
        }
        return flight is null
            ? PublishFolders(() => OwnsFolderSource())
            : await mailContentFolderFlights!.TryPublishAsync(flight, PublishFolders) ==
                MailContentActorPublicationKind.CommittedCurrent;
    }

    private FolderNodeViewModel[] BuildMailboxFolderNodes(
        AccountNodeViewModel selectedAccount,
        FolderNodeViewModel? selectedFolder,
        IReadOnlyList<MailFolder> rawFolders)
    {
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? currentCohort = selectedAccount.IsUnified
            ? Accounts.Where(account => !account.IsUnified &&
                    account.SpecialFolderPolicySnapshot is not null)
                .Select(account => account.SpecialFolderPolicySnapshot!)
                .OrderBy(policy => policy.AccountId, StringComparer.Ordinal).ToArray()
            : selectedAccount.SpecialFolderPolicySnapshot is { } policy
                ? [policy] : null;
        // This synthetic source is query-only. Never add it to MoveTargets or
        // pass its reserved ID to provider/folder mutation APIs.
        var allMail = new FolderNodeViewModel(
            FolderNodeViewModel.AllMailScopeId,
            selectedAccount.IsUnified ? "unified" : selectedAccount.Id,
            "All Mail",
            WellKnownFolder.AllMail,
            null,
            0,
            0,
            isUnified: selectedAccount.IsUnified);
        allMail.SpecialFolderNavigationCohort = NavigationCohortFor(
            allMail, selectedFolder, currentCohort);
        return selectedAccount.IsUnified
            ? new[]
            {
                new FolderNodeViewModel(
                    "unified-inbox", "unified", "All inboxes", WellKnownFolder.Inbox,
                    null, selectedAccount.Total, selectedAccount.Unread,
                    isUnified: true, hasObservedCount: true),
                allMail
            }.Concat(BuildUnifiedFolderFilters(rawFolders.Where(folder =>
                !LegacySampleMailboxIdentity.IsReservedAccountId(folder.AccountId)).ToArray(),
                selectedFolder, currentCohort)).ToArray()
            : new[] { allMail }.Concat(rawFolders.Where(folder =>
                ShowFolderInNavigation(folder, selectedAccount.SpecialFolderPolicySnapshot?.Policy) ||
                SameSelectedFolder(folder, selectedFolder)).Select(folder => new FolderNodeViewModel(
                folder.Id, folder.AccountId, folder.Name, folder.Kind, folder.ProviderPath,
                folder.TotalCount, folder.UnreadCount, isUnified: false,
                hasObservedCount: selectedAccount.HasObservedCount))).ToArray();
    }

    private static bool SameSelectedFolder(MailFolder folder, FolderNodeViewModel? selected) =>
        selected is { IsUnified: false } &&
        string.Equals(folder.AccountId, selected.AccountId, StringComparison.Ordinal) &&
        string.Equals(folder.Id, selected.Id, StringComparison.Ordinal);

    private static IReadOnlyList<AccountSpecialFolderPolicySnapshot>? NavigationCohortFor(
        FolderNodeViewModel next, FolderNodeViewModel? selected,
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? current) =>
        selected is not null && next.IsUnified == selected.IsUnified &&
        next.Kind == selected.Kind &&
        string.Equals(next.Id, selected.Id, StringComparison.Ordinal) &&
        string.Equals(next.AccountId, selected.AccountId, StringComparison.Ordinal)
            ? selected.SpecialFolderNavigationCohort ?? current : current;

    private void CaptureEnteredSpecialFolderNavigationCohort(FolderNodeViewModel? folder)
    {
        if (folder is null || !(folder.IsAllMailAggregate ||
            folder.IsUnifiedAggregate &&
            folder.Kind is (WellKnownFolder.Sent or WellKnownFolder.Drafts))) return;
        folder.SpecialFolderNavigationCohort = CurrentSpecialFolderNavigationCohort();
    }

    private IReadOnlyList<AccountSpecialFolderPolicySnapshot>? CurrentSpecialFolderNavigationCohort() =>
        SelectedAccount switch
        {
            { IsUnified: true } => Accounts.Where(account => !account.IsUnified &&
                    account.SpecialFolderPolicySnapshot is not null)
                .Select(account => account.SpecialFolderPolicySnapshot!)
                .OrderBy(policy => policy.AccountId, StringComparer.Ordinal).ToArray(),
            { SpecialFolderPolicySnapshot: { } policy } => [policy],
            _ => null
        };

    private static bool ShowFolderInNavigation(
        MailFolder folder, MailSpecialFolderViewPolicy? policy) => folder.Kind switch
    {
        WellKnownFolder.Sent => policy?.ShowSentFolder != false,
        WellKnownFolder.Drafts => policy?.ShowDraftsFolder != false,
        _ => true
    };

    private IReadOnlyList<FolderNodeViewModel> BuildUnifiedFolderFilters(
        IReadOnlyList<MailFolder> accountFolders, FolderNodeViewModel? selectedFolder,
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? currentCohort)
    {
        var filters = new List<FolderNodeViewModel>();
        foreach (var kind in UnifiedFolderFilterOrder)
        {
            var selectedSameKind = selectedFolder is { IsUnifiedAggregate: true } &&
                selectedFolder.Kind == kind;
            var cohort = selectedSameKind
                ? selectedFolder!.SpecialFolderNavigationCohort ?? currentCohort
                : currentCohort;
            var visibleAccounts = kind is WellKnownFolder.Sent or WellKnownFolder.Drafts
                ? cohort?.Where(policy => kind == WellKnownFolder.Sent
                        ? policy.Policy.ShowSentFolder : policy.Policy.ShowDraftsFolder)
                    .Select(policy => policy.AccountId).ToHashSet(StringComparer.Ordinal)
                : null;
            var matches = accountFolders.Where(folder => folder.Kind == kind &&
                (visibleAccounts is null || visibleAccounts.Contains(folder.AccountId))).ToArray();
            if (matches.Length == 0 && !selectedSameKind)
            {
                continue;
            }

            var filter = new FolderNodeViewModel(
                $"unified-{kind.ToString().ToLowerInvariant()}",
                "unified",
                UnifiedFolderFilterName(kind),
                kind,
                null,
                matches.Sum(folder => folder.TotalCount),
                matches.Sum(folder => folder.UnreadCount),
                isUnified: true,
                hasObservedCount: true);
            if (kind is WellKnownFolder.Sent or WellKnownFolder.Drafts)
                filter.SpecialFolderNavigationCohort = cohort;
            filters.Add(filter);
        }

        return filters;
    }

    private static IReadOnlyList<WellKnownFolder> UnifiedFolderFilterOrder { get; } =
    [
        WellKnownFolder.Sent,
        WellKnownFolder.Drafts,
        WellKnownFolder.Archive,
        WellKnownFolder.Junk,
        WellKnownFolder.Trash
    ];

    private static string UnifiedFolderFilterName(WellKnownFolder kind) => kind switch
    {
        WellKnownFolder.Junk => "Spam/Junk",
        _ => kind.ToString()
    };

    // Search retains this operation-local authority before producer admission.
    // Only this page's genuine source and status advances may continue it.
    private sealed class MailPageFailureAuthority(
        LoadingStateViewModel.TransitionWitness initialStatus,
        Func<bool> sourceContinuity)
    {
        public LoadingStateViewModel.TransitionWitness InitialStatus { get; } = initialStatus;
        public Func<bool> SourceContinuity { get; set; } = sourceContinuity;
        public Func<LoadingStateViewModel.TransitionWitness?> StatusAdmission { get; set; } =
            () => initialStatus;
        public Action<LoadingStateViewModel.TransitionWitness>? AdvanceStatus { get; set; }
        public Action? OnOwnerEntered { get; set; }
        public bool RecoveryAttempted { get; set; }
    }

    private enum MailPageReadPolicy { Ordinary, SavedHeadersOnly }

    // One captured local query continuation, not a new coordinator or a
    // classification from mutable Contacts. The query itself reobserves VIP.
    private sealed record FocusQueryRefresh(
        MailListContinuity Continuity, Func<bool> AdmissionCurrent,
        Func<bool> QueryCurrent, string? SelectedLocalIncarnation,
        MailReaderAdmissionWitness OriginalReader, OpenedMailReaderCustody? Opened = null);

    private FocusQueryRefresh? CaptureFocusQueryRefresh(
        MailListContinuity? original = null, MailRefreshIntent? originalQuery = null,
        Func<bool>? originalSource = null, MailReaderCompletion? stagedOpenedReader = null)
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            mailContentPageFlights is null || !initialized || disposed ||
            Volatile.Read(ref startupShutdownRequested) ||
            (stagedOpenedReader is null && CurrentInboxMode != InboxPresentationMode.Focus) ||
            (stagedOpenedReader is null && !HasVerifiedMailContentPresentation) ||
            isAllMailReturnPending ||
            original?.SourceNavigation is not null || original?.HistoricalPage is not null ||
            (stagedOpenedReader is null &&
             mailContentListReceipt is not { ReaderPolicy: MailPageReadPolicy.Ordinary,
                SourceNavigation: null, HistoricalPage: null }) ||
            originalSource?.Invoke() == false) return null;
        var query = originalQuery ?? CaptureMailRefreshIntent();
        if (query is null || (stagedOpenedReader is null &&
                query.Scope.InboxMode != InboxPresentationMode.Focus) ||
            !MailRefreshSelectionsMatch(query, includeContentSelection: false) ||
            !MailRefreshReminderScopeMatches(query)) return null;
        var controls = CaptureMailListControlWitness();
        var selected = selectedMessage;
        var selectedLocalIncarnation = selected?.Summary.LocalIncarnationToken;
        var captured = CaptureMailListContinuity();
        // A completed original page owns its selected-row/bulk postimage.
        // Keep the frozen query scope/date semantics, never rebuild them now.
        query = query with
        {
            RawDepth = captured.MinimumRawDepth,
            SelectedMessageAccountId = captured.SelectedAccountId,
            SelectedMessageId = captured.SelectedMessageId,
            BulkSelectedIds = captured.BulkSelectedIds!.ToHashSet(),
            BulkSelectedRowWitnesses = captured.BulkSelectedRowWitnesses,
            BulkSelectionRevision = captured.BulkSelectionRevision,
            PriorEnteredCohort = captured.PriorEnteredCohort
        };
        var continuity = (original ?? captured) with
        {
            SelectedAccountId = captured.SelectedAccountId,
            SelectedMessageId = captured.SelectedMessageId,
            MinimumRawDepth = Math.Max(captured.MinimumRawDepth, original?.MinimumRawDepth ?? 0),
            ExpectedRefresh = query,
            BulkSelectedIds = captured.BulkSelectedIds,
            BulkSelectedRowWitnesses = captured.BulkSelectedRowWitnesses,
            BulkSelectionRevision = captured.BulkSelectionRevision,
            PriorEnteredCohort = captured.PriorEnteredCohort
        };
        bool OwnsInputs() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            !mailContentActorHandoffUnavailable && !isAllMailReturnPending &&
            OwnsMailListControls(controls) &&
            CurrentInboxMode == query.Scope.InboxMode &&
            MailRefreshSelectionsMatch(query, includeContentSelection: false) &&
            MailRefreshReminderScopeMatches(query) &&
            (!HasPendingKnownInboxModeCommit ||
             original?.ModeCommitReceipt is { } ownModeReceipt &&
             ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), ownModeReceipt) &&
             inboxModePreferenceService.CanSettleCommitted(ownModeReceipt,
                 appliedInboxModeCommitRevision));
        bool OwnsQuery() => OwnsInputs() && originalSource?.Invoke() != false;
        if (!OwnsQuery()) return null;
        var retainedInputCurrent = CaptureMailProjectionContinuation(OwnsInputs,
            requireActor: false, comparePageAndReaderState: false);
        var queryCurrent = CaptureMailProjectionContinuation(OwnsQuery,
            requireActor: false, comparePageAndReaderState: false);
        var originalReader = CaptureMailReaderAdmissionWitness();
        var originalPage = mailContentListReceipt;
        // Automatic images may publish a genuine detail successor before the
        // original producer returns. Preserve that SAME reader generation,
        // row/source/query ownership without freezing an obsolete detail object.
        var opened = stagedOpenedReader is { } completion
            ? PrepareOpenedMailReaderCustody(completion, retainedInputCurrent) : null;
        if (stagedOpenedReader is not null && opened is null) return null;
        bool AdmissionCurrent() => queryCurrent() &&
            OwnsMailReaderAdmissionWitness(originalReader) &&
            ReferenceEquals(originalPage, mailContentListReceipt) &&
            (opened is not null ? mailContentPresentationLeaseGate.IsHeld :
                HasVerifiedMailContentPresentation) &&
            captured.BulkSelectionRevision == Interlocked.Read(ref bulkSelectionIntentRevision) &&
            ReferenceEquals(selected, selectedMessage) &&
            string.Equals(selectedMessage?.Summary.LocalIncarnationToken,
                selectedLocalIncarnation, StringComparison.Ordinal);
        Func<bool> admissionCurrent = AdmissionCurrent;
        return new(continuity, admissionCurrent, queryCurrent, selectedLocalIncarnation,
            originalReader, opened);
    }

    private async Task<MailContentPagePublicationReceipt?> RefreshCapturedFocusQueryAsync(
        FocusQueryRefresh captured, CancellationToken outerToken,
        Task? originalProducer = null, Task? originalRetirement = null,
        Func<bool>? mayPublishHeadline = null,
        Action<long>? onPageOwnerReserved = null,
        Action<Func<bool>>? onPagePresentationObserved = null,
        Action<LoadingStateViewModel.TransitionWitness>? onVerifiedLoading = null,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication = null,
        Func<CancellationToken, Task<bool>>? verifyExactSelectedSource = null)
    {
        Task? actualPage = null;
        MailContentPagePublicationReceipt? completed = null;
        Func<bool>? pagePresentation = null;
        long pageOwner = 0;
        Exception? first = null;
        void RetainFailure(Exception error)
        {
            first ??= error;
            lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= first;
        }
        var admitted = false;
        if (captured.Opened is { } originalOpened)
        {
            // This method is called only by the OUTER reader/page wrapper.
            // Neither original body waits for itself or its enclosing page.
            if (originalOpened.Original.OriginalProducer is not { } readerProducer ||
                originalOpened.Original.OriginalRetirement is not { } readerRetirement)
                return null;
            try { await readerProducer.ConfigureAwait(false); }
            catch (Exception error) { RetainFailure(error); }
            try { await readerRetirement.ConfigureAwait(false); }
            catch (Exception error) { RetainFailure(error); }
        }
        try
        {
            admitted = await PublishMailContentRefreshProjectionAsync(() =>
            {
                using var originalFocusScope = new BackgroundOwnedInvocationScope(this);
                if (first is not null || outerToken.IsCancellationRequested ||
                    statusPresentationActor is not { IsCurrentActor: true } ||
                    !captured.AdmissionCurrent()) return false;
                // Keep the caller's original live token/load generation. A
                // retired flight's cancellation token is never new authority.
                // Retain the actual started Task before any later callback.
                if (captured.Opened is { } opened &&
                    (!TryMoveOpenedMailReader(opened, captured.AdmissionCurrent) ||
                     !NotifyMailContentPresentationLeaseChanged(
                         mailContentPresentationLeaseGate.Generation) ||
                     !OwnsOpenedMailReader(opened))) return false;
                actualPage = LoadMessagesAsync(outerToken, captured.QueryCurrent,
                    captured.Continuity, mayPublishHeadline, suppressAutomaticEffects: true,
                    beforePageReservation: captured.Opened is { } moved
                        ? () => OwnsOpenedMailReader(moved) : captured.AdmissionCurrent,
                    requiredSelectedLocalIncarnationToken: captured.SelectedLocalIncarnation,
                    verifyExactSelectedSource: verifyExactSelectedSource,
                    onPageOwnerReserved: owner =>
                    {
                        pageOwner = owner;
                        onPageOwnerReserved?.Invoke(owner);
                    },
                    onPagePresentationObserved: current =>
                    {
                        pagePresentation = current;
                        onPagePresentationObserved?.Invoke(current);
                    },
                    onVerifiedLoading: onVerifiedLoading,
                    onVerifiedPublication: receipt =>
                    {
                        completed = receipt;
                        onVerifiedPublication?.Invoke(receipt);
                    }, originalFocusRefresh: captured);
                return true;
            }, CancellationToken.None, originalProducer, originalRetirement, RetainFailure)
                .ConfigureAwait(false);
        }
        catch (Exception error) { RetainFailure(error); }
        if (actualPage is not null)
            try { await actualPage.ConfigureAwait(false); }
            catch (Exception error) { RetainFailure(error); }
        if (first is null && completed is null && captured.Opened is { } unconfirmed)
        {
            try
            {
                await PublishMailContentRefreshProjectionAsync(() =>
                {
                    using var originalOpenedScope = new BackgroundOwnedInvocationScope(this);
                    bool OwnsUnconfirmed() => captured.QueryCurrent() &&
                        !outerToken.IsCancellationRequested && OwnsOpenedMailReader(unconfirmed) &&
                        pageOwner != 0 && mailContentPresentationLeaseGate.IsOwner(pageOwner) &&
                        pagePresentation?.Invoke() == true;
                    return PublishOpenedReaderReconciliationHeld(OwnsUnconfirmed);
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { RetainFailure(error); }
        }
        if (first is not null)
        {
            try
            {
                await PublishMailContentRefreshProjectionAsync(() =>
                {
                    using var originalFocusScope = new BackgroundOwnedInvocationScope(this);
                    // The exact failed page owns this status witness. Never
                    // sample a newer source's status to report an old failure.
                    if (statusPresentationActor is not { IsCurrentActor: true } ||
                        !captured.QueryCurrent() || outerToken.IsCancellationRequested ||
                        (pagePresentation?.Invoke() ?? captured.AdmissionCurrent()) != true)
                        return false;
                    var originalStatus = MailLoading.CaptureTransitionWitness();
                    LoadingStateViewModel.TransitionWitness? held = null;
                    bool OwnsHold() => captured.QueryCurrent() &&
                        !outerToken.IsCancellationRequested &&
                        MailLoading.OwnsTransitionWitness(held ?? originalStatus) &&
                        (pageOwner == 0 || mailContentPresentationLeaseGate.IsOwner(pageOwner) ||
                         pageOwner != long.MaxValue &&
                         mailContentPresentationLeaseGate.CanRead(pageOwner + 1));
                    _ = MailLoading.TrySetErrorAfterFailureOwned(
                        captured.Opened is null
                            ? "Focus ordering could not be refreshed. Refresh this mailbox or choose Classic."
                            : ShellLocalization["mail.reader.opened.held"].Text,
                        OwnsHold, originalStatus, out held, RetainFailure);
                    if (OwnsHold()) NotifyMailStateChanged(OwnsHold);
                    return OwnsHold();
                }, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { RetainFailure(error); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
        return admitted ? completed : null;
    }

    private async Task LoadMessagesAsync(
        CancellationToken cancellationToken,
        Func<bool>? stillOwned = null,
        MailListContinuity? continuity = null,
        Func<bool>? mayPublishHeadline = null,
        bool suppressAutomaticEffects = false,
        Func<bool>? beforePageReservation = null,
        string? requiredSelectedLocalIncarnationToken = null,
        Func<CancellationToken, Task<bool>>? verifyExactSelectedSource = null,
        Action<long>? onPageOwnerReserved = null,
        Action<Func<bool>>? onPagePresentationObserved = null,
        Action<LoadingStateViewModel.TransitionWitness>? onVerifiedLoading = null,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication = null,
        MailPageFailureAuthority? pageFailureAuthority = null,
        MailPageReadPolicy readerPolicy = MailPageReadPolicy.Ordinary,
        OriginalMoveReturnToListPageDecision? returnToList = null,
        FocusQueryRefresh? originalFocusRefresh = null,
        PreFolderHoldBulkSelectionSnapshot? preFolderHoldBulkSelection = null)
    {
        // Only a page producer, not a folder-only refresh, can satisfy an
        // original move's post-effect list hold.
        var originalMoveWatermarkAtIngress =
            Interlocked.Read(ref originalMoveEffectWatermark);
        var selectedReaderLabelWatermarkAtIngress =
            Interlocked.Read(ref selectedReaderLabelEffectWatermark);
        MailContentListReceipt? completedPage = null;
        FocusQueryRefresh? focusRefresh = null;
        Task? actualPageRetirement = null;
        if (mailContentActorHandoffUnavailable) return;
        if (mailContentPageFlights is null)
        {
            await LoadMessagesCoreAsync(cancellationToken, stillOwned, continuity,
                mayPublishHeadline, null,
                onVerifiedPage: onVerifiedLoading is null ? null :
                    (_, witness) => onVerifiedLoading(witness),
                suppressAutomaticEffects: suppressAutomaticEffects,
                beforePageReservation: beforePageReservation,
                requiredSelectedLocalIncarnationToken:
                    requiredSelectedLocalIncarnationToken,
                verifyExactSelectedSource: verifyExactSelectedSource,
                onPageOwnerReserved: onPageOwnerReserved,
                onPagePresentationObserved: onPagePresentationObserved,
                onVerifiedPublication: onVerifiedPublication,
                pageFailureAuthority: pageFailureAuthority,
                readerPolicy: readerPolicy, returnToList: returnToList,
                originalFocusRefresh: originalFocusRefresh,
                preFolderHoldBulkSelection: preFolderHoldBulkSelection);
            return; // No bound actor means no admitted original move.
        }

        var start = mailContentPageFlights.TryStartLatest(async flight =>
        {
            actualPageRetirement = flight.Retirement.Task;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, flight.Token);
            try
            {
                await LoadMessagesCoreAsync(linked.Token, stillOwned, continuity,
                    mayPublishHeadline, flight, (receipt, witness) =>
                    {
                        completedPage = receipt;
                        if (focusRefresh is null) onVerifiedLoading?.Invoke(witness);
                    },
                    suppressAutomaticEffects, beforePageReservation,
                    requiredSelectedLocalIncarnationToken,
                    verifyExactSelectedSource, onPageOwnerReserved,
                    onPagePresentationObserved, publication =>
                    {
                        if (focusRefresh is null) onVerifiedPublication?.Invoke(publication);
                    },
                    pageFailureAuthority, readerPolicy, returnToList,
                    onFocusRerankNeeded: query => focusRefresh = CaptureFocusQueryRefresh(
                        continuity, query, originalSource: stillOwned),
                    originalFocusRefresh: originalFocusRefresh,
                    onOpenedReaderReconcileNeeded: (query, reader) =>
                        (focusRefresh = CaptureFocusQueryRefresh(continuity, query,
                            originalSource: stillOwned, stagedOpenedReader: reader)) is not null,
                    preFolderHoldBulkSelection: preFolderHoldBulkSelection)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                // A newer context revoked this producer; its settlement is
                // still joined by the coordinator before VM release.
            }
        });
        if (start.Producer is null) return;
        await start.Producer;
        if (focusRefresh is not null && actualPageRetirement is not null)
        {
            // Outside both the reader and its enclosing page body. The actor
            // publication joins the real producer AND separate retirement.
            var final = await RefreshCapturedFocusQueryAsync(focusRefresh,
                cancellationToken, start.Producer, actualPageRetirement,
                mayPublishHeadline, onPageOwnerReserved, onPagePresentationObserved,
                onVerifiedLoading, onVerifiedPublication, verifyExactSelectedSource).ConfigureAwait(false);
            completedPage = final?.List;
        }
        // A completed producer is not proof that its own page committed. A
        // later unrelated page cannot satisfy this invocation's move fence.
        if (completedPage is not null && readerPolicy == MailPageReadPolicy.Ordinary)
        {
            await ConfirmOriginalMovePostEffectRefreshAsync(
                originalMoveWatermarkAtIngress, completedPage);
            await ConfirmSelectedReaderLabelPostEffectRefreshAsync(
                selectedReaderLabelWatermarkAtIngress, completedPage);
        }
    }

    // A completed producer task only proves its callback returned. The
    // durable list receipt is the evidence that one exact page and its reader
    // were released and survived reentrant Reset/PropertyChanged observers.
    private async Task<MailContentListReceipt?> LoadMessagesWithVerifiedReceiptAsync(
        CancellationToken cancellationToken,
        Func<bool>? stillOwned = null,
        MailListContinuity? continuity = null,
        Func<bool>? mayPublishHeadline = null,
        bool suppressAutomaticEffects = false,
        Func<bool>? beforePageReservation = null,
        string? requiredSelectedLocalIncarnationToken = null,
        Func<CancellationToken, Task<bool>>? verifyExactSelectedSource = null,
        Action<long>? onPageOwnerReserved = null,
        Action<Func<bool>>? onPagePresentationObserved = null,
        Action<LoadingStateViewModel.TransitionWitness>? onVerifiedLoading = null,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication = null,
        MailPageFailureAuthority? pageFailureAuthority = null,
        MailPageReadPolicy readerPolicy = MailPageReadPolicy.Ordinary,
        OriginalMoveReturnToListPageDecision? returnToList = null)
    {
        var prior = mailContentListReceipt;
        var account = selectedAccount;
        var folder = selectedFolder;
        var viewGeneration = mailWorkspaceSession.ViewGeneration;
        var loadGeneration = mailWorkspaceSession.LoadGeneration;
        var accountIntent = selectedAccountSelectionIntentRevision;
        var folderIntent = selectedFolderSelectionIntentRevision;
        var sourceRevision = selectedMailboxSourceStorageRevision;
        var searchIntent = mailSearchFieldIntentRevision;
        LoadingStateViewModel.TransitionWitness? completedLoading = null;
        MailContentPagePublicationReceipt? completedPublication = null;
        await LoadMessagesAsync(cancellationToken, stillOwned, continuity,
            mayPublishHeadline, suppressAutomaticEffects,
            beforePageReservation, requiredSelectedLocalIncarnationToken,
            verifyExactSelectedSource, onPageOwnerReserved,
            onPagePresentationObserved, witness => completedLoading = witness,
            receipt => completedPublication = receipt, pageFailureAuthority, readerPolicy,
            returnToList);
        var published = mailContentListReceipt;
        bool OwnsCompletedPage() => !ReferenceEquals(published, prior) && published is not null &&
            OwnsMailContentListReceipt(published) &&
            completedPublication is { } publication &&
            ReferenceEquals(publication.List, published) &&
            OwnsMailContentPagePublicationReceipt(publication, requireActor: false) &&
            ReferenceEquals(account, selectedAccount) &&
            ReferenceEquals(folder, selectedFolder) &&
            viewGeneration == mailWorkspaceSession.ViewGeneration &&
            loadGeneration == mailWorkspaceSession.LoadGeneration &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            folderIntent == selectedFolderSelectionIntentRevision &&
            sourceRevision == selectedMailboxSourceStorageRevision &&
            searchIntent == mailSearchFieldIntentRevision &&
            !mailContentPresentationLeaseGate.IsHeld && MailLoading.IsReady &&
            completedLoading is { } witness && MailLoading.OwnsTransitionWitness(witness) &&
            !cancellationToken.IsCancellationRequested &&
            (stillOwned is null || stillOwned());
        if (!OwnsCompletedPage()) return null;
        onVerifiedLoading?.Invoke(completedLoading!.Value);
        if (!OwnsCompletedPage()) return null;
        onVerifiedPublication?.Invoke(completedPublication!);
        return OwnsCompletedPage() ? published : null;
    }

    private async Task LoadMessagesCoreAsync(
        CancellationToken cancellationToken,
        Func<bool>? stillOwned,
        MailListContinuity? continuity,
        Func<bool>? mayPublishHeadline,
        FilesPageProducerCoordinator.Flight? flight,
        Action<MailContentListReceipt, LoadingStateViewModel.TransitionWitness>? onVerifiedPage = null,
        bool suppressAutomaticEffects = false,
        Func<bool>? beforePageReservation = null,
        string? requiredSelectedLocalIncarnationToken = null,
        Func<CancellationToken, Task<bool>>? verifyExactSelectedSource = null,
        Action<long>? onPageOwnerReserved = null,
        Action<Func<bool>>? onPagePresentationObserved = null,
        Action<MailContentPagePublicationReceipt>? onVerifiedPublication = null,
        MailPageFailureAuthority? pageFailureAuthority = null,
        MailPageReadPolicy readerPolicy = MailPageReadPolicy.Ordinary,
        OriginalMoveReturnToListPageDecision? returnToList = null,
        Action<MailRefreshIntent>? onFocusRerankNeeded = null,
        FocusQueryRefresh? originalFocusRefresh = null,
        Func<MailRefreshIntent, MailReaderCompletion, bool>? onOpenedReaderReconcileNeeded = null,
        PreFolderHoldBulkSelectionSnapshot? preFolderHoldBulkSelection = null)
    {
        // No other required-token caller can opt into absence handling by
        // dropping its token. This is the exact existing follow-up frame.
        if (originalFocusRefresh is not null &&
            (flight is null || !suppressAutomaticEffects ||
             readerPolicy != MailPageReadPolicy.Ordinary || returnToList is not null ||
             !ReferenceEquals(originalFocusRefresh.Continuity, continuity) ||
             !ReferenceEquals(originalFocusRefresh.QueryCurrent, stillOwned) ||
             (originalFocusRefresh.Opened is null &&
              !ReferenceEquals(originalFocusRefresh.AdmissionCurrent, beforePageReservation)) ||
             !string.Equals(originalFocusRefresh.SelectedLocalIncarnation,
                 requiredSelectedLocalIncarnationToken, StringComparison.Ordinal) ||
             (originalFocusRefresh.Opened is null &&
              continuity?.ExpectedRefresh?.Scope.InboxMode != InboxPresentationMode.Focus) ||
             continuity.SourceNavigation is not null || continuity.HistoricalPage is not null))
            return;
        if (returnToList is not null &&
            (continuity is not null || readerPolicy != MailPageReadPolicy.Ordinary ||
             suppressAutomaticEffects)) return;
        // Metadata review never converts an original source/label reader
        // verification into an empty-reader assertion.
        if (readerPolicy == MailPageReadPolicy.SavedHeadersOnly &&
            (continuity?.SourceNavigation is not null ||
             requiredSelectedLocalIncarnationToken is not null ||
             verifyExactSelectedSource is not null || !suppressAutomaticEffects)) return;
        if (continuity?.HistoricalPage is not null &&
            (continuity.HistoricalPageRead is null ||
             readerPolicy != MailPageReadPolicy.SavedHeadersOnly ||
             !suppressAutomaticEffects || continuity.SourceNavigation is not null)) return;
        // The Search caller froze both witnesses before TryStartLatest could
        // invoke a previous producer's cancellation callbacks. Do not adopt
        // a newer source or equal status when this producer begins.
        if (pageFailureAuthority is not null &&
            (!pageFailureAuthority.SourceContinuity() ||
             !MailLoading.OwnsTransitionWitness(pageFailureAuthority.InitialStatus))) return;
        var loadGeneration = mailWorkspaceSession.LoadGeneration;
        var contentGeneration = mailContentPresentationLeaseGate.Generation;
        var presentationContentGeneration = contentGeneration;
        var initialPageStatus = pageFailureAuthority?.InitialStatus;
        LoadingStateViewModel.TransitionWitness? pageLoading = null;
        LoadingStateViewModel.TransitionWitness? pageReadyAdmission = null;
        bool OwnsPageLoading() =>
            (pageReadyAdmission ?? pageLoading ?? initialPageStatus) is not { } witness ||
            MailLoading.OwnsTransitionWitness(witness);
        Func<bool>? pagePresentation = pageFailureAuthority?.SourceContinuity;
        Action<Exception>? retainPageFailure = null;
        if (pageFailureAuthority is not null)
        {
            // Reading the actual local out slots sees each genuine admission
            // before its observers; it never samples a later visible status.
            pageFailureAuthority.StatusAdmission =
                () => pageReadyAdmission ?? pageLoading ?? initialPageStatus;
            pageFailureAuthority.AdvanceStatus = admitted => pageReadyAdmission = admitted;
            retainPageFailure = _ => pageFailureAuthority.RecoveryAttempted = true;
            pageFailureAuthority.OnOwnerEntered?.Invoke();
        }
        void AdvancePagePresentation(MailReaderAdmissionWitness? originalReader = null)
        {
            pagePresentation = CaptureMailProjectionContinuation(OwnsPageScope,
                originalReader: originalReader, compareVerifiedReaderReceipt: false,
                requireActor: false);
            var observedPresentation = pagePresentation;
            if (pageFailureAuthority is not null)
                pageFailureAuthority.SourceContinuity = observedPresentation;
            onPagePresentationObserved?.Invoke(() =>
                observedPresentation() && OwnsPageLoading());
        }
        var viewingSnapshot = Volatile.Read(ref viewingPreferencesPresentation);
        var viewingListProjection = ListProjectionOf(viewingSnapshot);
        MailRefreshIntent? windowIntent = null;
        string? capturedExportScopeLabel = null;
        TapalShellLocalizationState? capturedRowLocalization = null;
        bool CaptureWindowIntent(Func<bool>? current = null)
        {
            if (continuity?.ExpectedRefresh is null &&
                !TryCaptureMailSearchDates(out _, out _, out var dateError))
            {
                _ = RefuseInvalidMailSearchDates(dateError!, () =>
                    current?.Invoke() != false && OwnsPageScope());
                return false;
            }
            if (continuity?.ExpectedRefresh is { } expected &&
                (!MailRefreshSelectionsMatch(expected, includeContentSelection: false) ||
                 (continuity?.SourceNavigation is null && continuity?.HistoricalPage is null &&
                  !MailRefreshReminderScopeMatches(expected)))) return false;
            windowIntent = continuity?.ExpectedRefresh ?? CaptureMailRefreshIntent();
            capturedRowLocalization = ShellLocalization;
            if (windowIntent is not null)
                capturedExportScopeLabel = continuity?.SourceNavigation is not null
                    ? "Source email"
                    : continuity?.HistoricalPage is not null
                    ? ShellLocalization["mail.history.page.scope"].Text
                    : CurrentMboxExportScopeLabel();
            return windowIntent is not null;
        }
        MailWorkspaceMessageIdentity? preHoldSelectedIdentity = null;
        IReadOnlyDictionary<string, IReadOnlyList<MailLabel>>? preHoldLabels = null;
        HashSet<(string AccountId, string MessageId)>? preHoldBulkSelectedIds = null;
        BulkSelectionRowWitness[]? preHoldBulkRows = null;
        long preHoldBulkIntentRevision = 0;
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? priorEnteredCohort = null;
        bool pageLostCheckedBatch = false;
        bool pageChangedPolicyCohort = false;
        if (flight is not null)
        {
            var reservation = await mailContentPageFlights!.TryPublishAsync(flight, current =>
            {
                if (!current() || disposed ||
                    viewingListProjection != ListProjectionOf(
                        Volatile.Read(ref viewingPreferencesPresentation)) ||
                    !mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) ||
                    stillOwned is not null && !stillOwned() ||
                    pageFailureAuthority is not null && !OwnsPage() ||
                    beforePageReservation is not null &&
                        !beforePageReservation()) return false;
                if (!CaptureWindowIntent(current)) return false;
                preHoldSelectedIdentity = mailWorkspaceSession.SelectedIdentity;
                preHoldLabels = CaptureVisibleMessageLabels();
                // A captured null witness is an invalid original checked
                // source, not permission to borrow the now-current rows.
                if (continuity?.ExpectedRefresh is { } originalRefresh)
                {
                    priorEnteredCohort = originalRefresh.PriorEnteredCohort;
                    preHoldBulkIntentRevision = originalRefresh.BulkSelectionRevision;
                    preHoldBulkRows = originalRefresh.BulkSelectedRowWitnesses;
                    preHoldBulkSelectedIds = originalRefresh.BulkSelectedIds.ToHashSet();
                }
                else if (continuity?.BulkSelectedIds is { } originalTransition)
                {
                    priorEnteredCohort = continuity.PriorEnteredCohort;
                    preHoldBulkIntentRevision = continuity.BulkSelectionRevision;
                    preHoldBulkRows = continuity.BulkSelectedRowWitnesses;
                    preHoldBulkSelectedIds = originalTransition.ToHashSet();
                }
                else if (preFolderHoldBulkSelection is { } folderHoldSelection)
                {
                    priorEnteredCohort = folderHoldSelection.PriorEnteredCohort;
                    preHoldBulkIntentRevision = folderHoldSelection.BulkSelectionRevision;
                    preHoldBulkRows = folderHoldSelection.BulkSelectedRowWitnesses;
                    preHoldBulkSelectedIds = folderHoldSelection.BulkSelectedIds.ToHashSet();
                }
                else
                {
                    priorEnteredCohort = mailContentListReceipt?.EnteredSpecialFolderCohort;
                    preHoldBulkIntentRevision = Interlocked.Read(ref bulkSelectionIntentRevision);
                    preHoldBulkRows = CaptureBulkSelectionRowWitnesses();
                    preHoldBulkSelectedIds = messageRows
                        .Where(row => row.IsSelected)
                        .Select(row => (row.AccountId, row.Id))
                        .ToHashSet();
                }
                var originalReader = CaptureMailReaderAdmissionWitness();
                var reservedReader = originalReader with
                {
                    Row = null, RowAccountId = null, RowMessageId = null,
                    RowLocalIncarnationToken = null, RowSummaryRevision = 0,
                    ReaderGeneration = checked(originalReader.ReaderGeneration + 1),
                    ContentGeneration = checked(originalReader.ContentGeneration + 1)
                };
                contentGeneration = reservedReader.ContentGeneration;
                presentationContentGeneration = contentGeneration;
                // Arm the exact expected original owner before its reserve
                // clears storage and invokes observers. The probe cannot pass
                // until that owner actually holds its known postimage, and an
                // independently changed reader/detail/control invalidates it.
                pagePresentation = CaptureMailProjectionContinuation(OwnsPageScope,
                    originalReader: reservedReader, compareVerifiedReaderReceipt: false,
                    requireActor: false, expectedContentReserved: true);
                var observedPresentation = pagePresentation;
                if (pageFailureAuthority is not null)
                    pageFailureAuthority.SourceContinuity = observedPresentation;
                onPagePresentationObserved?.Invoke(() =>
                    observedPresentation() && OwnsPageLoading());
                var ownerReported = false;
                try
                {
                    var reservedOwner = ReserveMailContentHoldBeforeContextNotification(
                        cancelCurrentLoad: false, retainedOpened: originalFocusRefresh?.Opened);
                    if (reservedOwner != contentGeneration ||
                        pagePresentation?.Invoke() != true) return false;
                    ownerReported = true;
                    onPageOwnerReserved?.Invoke(contentGeneration);
                }
                catch (Exception error)
                {
                    // An armed expectation is not an actual reservation. Only
                    // the exact original held postimage may report its owner
                    // after a reserve callback fault; never replay a callback.
                    var failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                    try
                    {
                        if (!ownerReported &&
                            mailContentPresentationLeaseGate.IsOwner(contentGeneration) &&
                            pagePresentation?.Invoke() == true)
                        {
                            ownerReported = true;
                            onPageOwnerReserved?.Invoke(contentGeneration);
                        }
                    }
                    catch (Exception)
                    {
                        // Keep the first reservation failure; no callback or
                        // diagnostic may replace its captured exception.
                    }
                    failure.Throw();
                    throw;
                }
                return current() &&
                    mailContentPresentationLeaseGate.IsOwner(contentGeneration) &&
                    mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
                    (stillOwned is null || stillOwned());
            });
            if (reservation != MailContentActorPublicationKind.CommittedCurrent) return;
        }
        else if (beforePageReservation is not null &&
                !beforePageReservation() || !CaptureWindowIntent()) return;
        var returnedToList = false;
        bool OwnsPageScope() => !disposed &&
            viewingListProjection == ListProjectionOf(
                Volatile.Read(ref viewingPreferencesPresentation)) &&
            (returnToList is null || returnToList.SourceCurrent()) &&
            presentationContentGeneration == mailContentPresentationLeaseGate.Generation &&
            mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
            (stillOwned is null || stillOwned());
        bool OwnsPage() => OwnsPageScope() && pagePresentation?.Invoke() != false &&
            (pageFailureAuthority is null || OwnsPageLoading());
        if (flight is null) AdvancePagePresentation();
        async Task<bool> PublishOnActorAsync(Func<Func<bool>, bool> actorSteps)
        {
            if (flight is not null)
            {
                var outcome = await mailContentPageFlights!.TryPublishAsync(
                    flight, current => actorSteps(() => current() && OwnsPage()));
                return outcome == MailContentActorPublicationKind.CommittedCurrent;
            }

            bool Inline() => actorSteps(OwnsPage);
            return global::Avalonia.Application.Current is null || Dispatcher.UIThread.CheckAccess()
                ? Inline()
                : await Dispatcher.UIThread.InvokeAsync(Inline);
        }
        if (!initialized)
        {
            TraceMailLoad("skipped before initialization");
            return;
        }

        // A real captured empty reader is not an unknown-incarnation row.
        // This own reservation is already held; refuse incoherent/unknown
        // nonempty context before querying or publishing another selection.
        var preserveCapturedEmptyFocusSelection = originalFocusRefresh is
            { OriginalReader: { Row: null, RowAccountId: null,
                RowMessageId: null, RowLocalIncarnationToken: null } } &&
            continuity is { SelectedAccountId: null, SelectedMessageId: null } &&
            requiredSelectedLocalIncarnationToken is null;
        if (originalFocusRefresh is not null &&
            ((!preserveCapturedEmptyFocusSelection &&
              originalFocusRefresh.OriginalReader.Row is null) ||
             originalFocusRefresh.OriginalReader.Row is not null &&
                string.IsNullOrWhiteSpace(requiredSelectedLocalIncarnationToken) ||
             !string.Equals(continuity?.SelectedAccountId,
                 originalFocusRefresh.OriginalReader.RowAccountId, StringComparison.Ordinal) ||
             !string.Equals(continuity?.SelectedMessageId,
                 originalFocusRefresh.OriginalReader.RowMessageId, StringComparison.Ordinal) ||
             !string.Equals(requiredSelectedLocalIncarnationToken,
                 originalFocusRefresh.OriginalReader.RowLocalIncarnationToken,
                 StringComparison.Ordinal))) return;

        TraceMailLoad("start");
        var hasSearchOrSourceFilter = windowIntent!.Scope is SearchMailQueryWindowScope;
        var exportScopeLabel = capturedExportScopeLabel!;
        MailQueryWindowResult? completeFocusRelation = null;
        var originalFocusSelectionAbsent = false;
        var page = continuity?.HistoricalPage is not null
            ? await QueryMailContinuityPrefixAsync(continuity, windowIntent!, cancellationToken)
            : SelectedAccount?.IsLegacySampleCandidate == true
            ? new PageResult<MailMessageSummary>([], 0, PageSize, 0, false)
            : continuity is null
                ? await QueryMessagePageAsync(
                    new PageRequest(0, PageSize), windowIntent!, cancellationToken)
                : await QueryMailContinuityPrefixAsync(continuity, windowIntent!, cancellationToken,
                    onValidatedCompleteRelation: originalFocusRefresh is null ? null :
                        result => completeFocusRelation = result);
        cancellationToken.ThrowIfCancellationRequested();
        if (!mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) ||
            stillOwned is not null && !stillOwned()) return;
        if (requiredSelectedLocalIncarnationToken is not null)
        {
            if (continuity?.SelectedAccountId is not { } requiredAccount ||
                continuity.SelectedMessageId is not { } requiredMessage)
                return;
            var originalRows = page.Items.Where(item =>
                    string.Equals(item.AccountId, requiredAccount,
                        StringComparison.Ordinal) &&
                    string.Equals(item.Id, requiredMessage,
                        StringComparison.Ordinal))
                .Take(2).ToArray();
            if (originalRows.Length == 0 && originalFocusRefresh is not null &&
                completeFocusRelation is { Status: MailQueryWindowStatus.CompletePrefix,
                    HasMore: false } complete &&
                complete.RawRowsRead == complete.Items.Count &&
                complete.Total == complete.RawRowsRead &&
                ReferenceEquals(page.Items, complete.Items) && page.Offset == 0 &&
                !page.HasMore && page.Items.Count == page.Total)
            {
                // This complete same-query relation proves only that the
                // original account/message is outside this view. It does
                // not prove deletion, or grant selection/read of another row.
                originalFocusSelectionAbsent = true;
            }
            else if (originalRows.Length != 1 ||
                     !string.Equals(originalRows[0].LocalIncarnationToken,
                         requiredSelectedLocalIncarnationToken,
                         StringComparison.Ordinal)) return;
        }
        // The label-owned producer observes the complete original source and
        // requested membership before its first page-context notification.
        // An unsupported query service returns false and leaves the held view.
        if (verifyExactSelectedSource is not null &&
            (!await verifyExactSelectedSource(cancellationToken)
                .ConfigureAwait(false) || !OwnsPage())) return;
        var stopwatch = Stopwatch.StartNew();
        var isSearching = continuity?.HistoricalPage is null && hasSearchOrSourceFilter;
        MailMessageSummary[] items = [];
        string? previousSelectedMessageAccountId = null;
        string? previousSelectedMessageId = null;
        IReadOnlyDictionary<string, IReadOnlyList<MailLabel>>? existingLabelsByMessageId = null;
        bool CapturePageContext(Func<bool> current)
        {
            if (!current()) return false;
            items = continuity?.SourceNavigation is not null ||
                continuity?.HistoricalPage is not null
                ? page.Items.ToArray()
                : ApplyAdvancedSearchPostFilters(page.Items).ToArray();
            previousSelectedMessageAccountId = continuity?.SelectedAccountId ??
                preHoldSelectedIdentity?.AccountId ??
                mailWorkspaceSession.SelectedIdentity?.AccountId;
            previousSelectedMessageId = continuity?.SelectedMessageId ??
                preHoldSelectedIdentity?.MessageId ??
                mailWorkspaceSession.SelectedIdentity?.MessageId;
            existingLabelsByMessageId = preHoldLabels ?? CaptureVisibleMessageLabels();
            if (!current()) return false;
            var originalLoading = initialPageStatus ?? MailLoading.CaptureTransitionWitness();
            bool OwnsLoading() => current() && OwnsPageLoading();
            return RunMailStatusPublicationOrHold(() =>
            {
                if (!ConfirmAssistantStatusTransition(MailLoading.TrySetOwned(
                        LoadingStateKind.Loading,
                        continuity?.HistoricalPage is not null
                            ? ShellLocalization["mail.history.page.loading"].Text
                            : isSearching ? "Searching messages..." : "Loading messages...",
                        OwnsLoading, originalLoading, out pageLoading))) return false;
                if (!OwnsLoading()) return false;
                NotifyMailStateChanged(OwnsLoading);
                return OwnsLoading();
            }, OwnsLoading, () => pageLoading ?? initialPageStatus,
                admitted => pageLoading = admitted, retainPageFailure);
        }
        if (!await PublishOnActorAsync(CapturePageContext)) return;
        TraceMailLoad($"loading state set; filtered items={items.Length}");
        var loadedRows = await CreateMessageRowsAsync(
            items,
            cancellationToken,
            // A label-owned page must read current membership for its row
            // chips. The ordinary page may retain earlier visible labels,
            // but doing so here would replay the pre-effect A chips.
            suppressAutomaticEffects ? null : existingLabelsByMessageId,
            continuity?.SourceNavigation is not null || continuity?.HistoricalPage is not null
                ? InboxPresentationMode.Classic
                : windowIntent!.Scope.InboxMode,
            viewingSnapshot,
            previewLineCountOverride: readerPolicy == MailPageReadPolicy.SavedHeadersOnly ? 0 : null,
            capturedLocalization: capturedRowLocalization,
            capturedGroupedDimension: continuity?.SourceNavigation is not null || continuity?.HistoricalPage is not null
                ? InboxGroupingDimension.Sender
                : windowIntent!.Scope.GroupedDimension);
        if (continuity?.HistoricalPage is not null && loadedRows.Count != page.Items.Count)
            throw new InvalidDataException("The exact saved-page row cohort was not constructed completely.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) ||
            stillOwned is not null && !stillOwned()) return;
        // A row/token query alone cannot prove the account incarnation or
        // label definition still belongs to this original reader. Reobserve
        // after row construction, immediately before visible page admission.
        if (verifyExactSelectedSource is not null &&
            (!await verifyExactSelectedSource(cancellationToken)
                .ConfigureAwait(false) || !OwnsPage())) return;
        if (continuity?.HistoricalPage is { } exactPage)
        {
            if (localStore is not Tapal.Data.Store.IImapHistoricalHeaderStore historyStore ||
                !OwnsPage()) return;
            if (continuity.HistoricalPageRecheck is not { } recheck) return;
            var reread = await historyStore.ReadExactAppliedPageAsync(exactPage,
                recheck, cancellationToken).ConfigureAwait(false)
                ?? throw new ExactHistoryPageChangedException();
            if (!OwnsPage()) return;
            if (reread.Items.Count != page.Items.Count ||
                !reread.Items.Select(item => (item.Id, item.LocalIncarnationToken)).ToHashSet()
                    .SetEquals(page.Items.Select(item => (item.Id, item.LocalIncarnationToken))))
                throw new ExactHistoryPageChangedException();
        }
        IReadOnlyList<MessageRowViewModel> displayedRows = [];
        MailReaderAdmissionWitness? pageReaderAdmission = null;
        bool PublishPage(Func<bool> pageCurrent)
        {
            // The producer can continue off actor, but this projection is an
            // actor turn. Recheck the actual host and raw list intent at every
            // callback boundary before an empty reader can be published.
            bool current() => pageCurrent() &&
                (returnToList is null || returnToList.OnActorCurrent()) &&
                (windowIntent?.Scope.InboxMode != InboxPresentationMode.Focus ||
                 ReferenceEquals(capturedRowLocalization, ShellLocalization));
            if (!current()) return false;
            displayedRows = continuity?.SourceNavigation is not null ||
                continuity?.HistoricalPage is not null
                ? loadedRows
                : BuildDisplayedMessageRows(loadedRows, viewingSnapshot,
                    previewLineCountOverride: readerPolicy == MailPageReadPolicy.SavedHeadersOnly ? 0 : null);
            // This is the original selected-row action's one page decision.
            // A newer observable selection refuses this producer; it never
            // silently falls through to the ordinary first-row fallback.
            returnedToList = returnToList is not null;
            var pageDecision = mailWorkspaceSession.DecidePage(
                displayedRows,
                new MailWorkspaceQueryPosition(
                    page.Total, page.Offset + page.Items.Count, page.HasMore && page.Items.Count > 0),
                previousSelectedMessageAccountId is null || previousSelectedMessageId is null
                    ? null
                    : new MailWorkspaceMessageIdentity(previousSelectedMessageAccountId, previousSelectedMessageId),
                requireRetainedSelection: continuity?.SelectedMessageId is not null,
                leaveUnselected: originalFocusRefresh?.Opened is not null ||
                    preserveCapturedEmptyFocusSelection || originalFocusSelectionAbsent ||
                    readerPolicy == MailPageReadPolicy.SavedHeadersOnly,
                selectionIntent: returnedToList
                    ? MailWorkspacePageSelectionIntent.ReturnAfterSelectedMove
                    : MailWorkspacePageSelectionIntent.Ordinary);
            if (!current() ||
                (preserveCapturedEmptyFocusSelection || originalFocusSelectionAbsent) &&
                    pageDecision.SelectedRow is not null ||
                originalFocusRefresh?.Opened is null && !originalFocusSelectionAbsent &&
                    requiredSelectedLocalIncarnationToken is not null &&
                    (pageDecision.SelectedRow is not { } exactRow ||
                     !string.Equals(exactRow.AccountId,
                         continuity?.SelectedAccountId,
                         StringComparison.Ordinal) ||
                     !string.Equals(exactRow.Id,
                         continuity?.SelectedMessageId,
                         StringComparison.Ordinal) ||
                     !string.Equals(exactRow.Summary.LocalIncarnationToken,
                         requiredSelectedLocalIncarnationToken,
                         StringComparison.Ordinal))) return false;
            loadedMessageRows = loadedRows;
            loadedMessageExportScopeLabel = exportScopeLabel;
            var enteredCohort = windowIntent?.Scope is SearchMailQueryWindowScope entered
                ? entered.Query.SpecialFolderAccountPolicies?.ToArray()
                : null;
            pageChangedPolicyCohort =
                !SameSpecialFolderCohort(priorEnteredCohort, enteredCohort);
            var originalCheckedIds = preHoldBulkSelectedIds;
            var originalSelectionCurrent =
                preHoldBulkIntentRevision == Interlocked.Read(ref bulkSelectionIntentRevision);
            var retainEntireCheckedBatch =
                originalSelectionCurrent && originalCheckedIds is not null &&
                OwnsEntireBulkSelectionOnPage(preHoldBulkRows, originalCheckedIds,
                    displayedRows, enteredCohort);
            pageLostCheckedBatch = originalSelectionCurrent &&
                originalCheckedIds is { Count: > 0 } && !retainEntireCheckedBatch;
            mailWorkspaceSession.PublishPage(pageDecision);
            var previousSuppression = suppressSelectionLoads;
            suppressSelectionLoads = true;
            mailContentPageProjectionDepth++;
            try
            {
                if (!current()) return false;
                if (originalCheckedIds is not null)
                {
                    foreach (var row in displayedRows)
                    {
                        if (!current() ||
                            preHoldBulkIntentRevision != Interlocked.Read(
                                ref bulkSelectionIntentRevision)) return false;
                        var previousBulkStage = bulkSelectionStagedRowChange;
                        bulkSelectionStagedRowChange = true;
                        try
                        {
                            if (!SelectionPublicationReturned(row.TrySetBulkSelectionProjection(
                                    retainEntireCheckedBatch &&
                                        originalCheckedIds.Contains((row.AccountId, row.Id)),
                                    () => current() && preHoldBulkIntentRevision ==
                                        Interlocked.Read(ref bulkSelectionIntentRevision)))) return false;
                        }
                        finally { bulkSelectionStagedRowChange = previousBulkStage; }
                        if (!current() ||
                            preHoldBulkIntentRevision != Interlocked.Read(
                                ref bulkSelectionIntentRevision)) return false;
                    }
                }
                if (!current()) return false;
                messageRows.ReplaceAll(displayedRows);
                TraceMailLoad($"message page staged; count={messageRows.StagedCount}");
                if (!current()) return false;
                var expectedSelectionSetter = checked(selectedMessageSetterRevision + 1);
                SetSelectedMessageFromPage(pageDecision.SelectedRow,
                    current, AdvancePagePresentation);
                if (originalFocusRefresh?.Opened is { } opened &&
                    !AdvanceOpenedMailReaderSelection(opened, expectedSelectionSetter)) return false;
                if (!current()) return false;
                pageReaderAdmission = CaptureMailReaderAdmissionWitness();
                return current();
            }
            finally
            {
                mailContentPageProjectionDepth--;
                suppressSelectionLoads = previousSuppression;
                ObserveMailContentSuppressionExit();
            }
        }

        if (!await PublishOnActorAsync(PublishPage) ||
            pageReaderAdmission is null) return;

        if (!mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) ||
            stillOwned is not null && !stillOwned() ||
            viewingListProjection != ListProjectionOf(
                Volatile.Read(ref viewingPreferencesPresentation))) return;
        TraceMailLoad(selectedMessage is null ? "selected message empty" : "selected message set");
        if (readerPolicy == MailPageReadPolicy.SavedHeadersOnly &&
            (pageReaderAdmission.Value.Row is not null || selectedMessage is not null ||
             !ReferenceEquals(selectedMessageDetail, MessageDetailViewModel.Empty))) return;
        var readerCompletion = originalFocusRefresh?.Opened is { } retained
            ? await PublishRetainedOpenedReaderForPageAsync(retained, pageReaderAdmission.Value,
                originalFocusSelectionAbsent, PublishOnActorAsync)
            : await ReadSelectedMessageAsync(
                cancellationToken, mayPublishHeadline, pageReaderAdmission,
                suppressAutomaticEffects, OwnsPage, AdvancePagePresentation);
        TraceMailLoad($"reader completed: {readerCompletion.Kind}; autoMarkRead={readerCompletion.AutoMarkReadEffect}");
        if (!suppressAutomaticEffects && !returnedToList &&
            readerPolicy == MailPageReadPolicy.Ordinary &&
            continuity?.SourceNavigation is null && continuity?.HistoricalPage is null &&
            readerCompletion.Kind == MailReaderCompletionKind.VerifiedContent &&
            RequiresOpenedReaderReconciliation(windowIntent, readerCompletion.StoredReadObservation))
        {
            // Remain staged/held. The OUTER page joins its genuine reader and
            // page retirement before the one-graph list-only reconciliation.
            _ = await PublishOnActorAsync(current =>
            {
                if (!current() || !OwnsVerifiedMailReaderCompletion(readerCompletion) ||
                    !mailContentPresentationLeaseGate.IsHeld) return false;
                if (onOpenedReaderReconcileNeeded?.Invoke(windowIntent!, readerCompletion) != true)
                    return PublishOpenedReaderReconciliationHeld(readerCompletion, current);
                return current();
            });
            return;
        }
        if (readerCompletion.Kind == MailReaderCompletionKind.Superseded) return;
        if (readerPolicy == MailPageReadPolicy.SavedHeadersOnly &&
            readerCompletion.Kind != MailReaderCompletionKind.EmptySelection) return;
        if (continuity?.SourceNavigation is { } navigationSource)
        {
            if (readerCompletion.Kind != MailReaderCompletionKind.VerifiedContent ||
                readerCompletion.Row is not { } sourceRow ||
                !MatchesSourceMailSummary(sourceRow.Summary, navigationSource) ||
                !await VerifySourceMailClaimAsync(navigationSource,
                    cancellationToken).ConfigureAwait(false))
                throw new InvalidDataException("The original source email could not be verified after its reader load.");
        }
        // The reader may have loaded after the page's source observation.
        // A failed exact source/membership observation keeps the content hold
        // and cannot turn the later page completion into verified chips.
        if (verifyExactSelectedSource is not null &&
            (!await verifyExactSelectedSource(cancellationToken)
                .ConfigureAwait(false) || !OwnsPage())) return;

        cancellationToken.ThrowIfCancellationRequested();
        if (!mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) ||
            stillOwned is not null && !stillOwned()) return;
        stopwatch.Stop();
        var totalCount = page.Total;
        var listStatus = continuity?.HistoricalPage is not null
            ? ShellLocalization.Format("mail.history.page.result",
                [displayedRows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text
            : readerPolicy == MailPageReadPolicy.SavedHeadersOnly
            ? ShellLocalization.Format("mail.history.saved.result",
                [displayedRows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                 totalCount.ToString(System.Globalization.CultureInfo.InvariantCulture)]).Text
            : continuity?.SourceNavigation is not null
            ? "Source email · original local account and message verified"
            : isSearching
                ? DescribeMessageListResult(totalCount, displayedRows.Count, "search result", "search results")
                : DescribeMessageListResult(totalCount, displayedRows.Count, "message", "messages");
        if (continuity?.SelectedMessageId is not null && selectedMessage is null)
            listStatus += "; the previously selected message is outside this current result or supported loaded range";
        var automaticRemoteImagesEligible = false;
        bool CompletePageOnActor(Func<bool> current)
        {
            if (!current() || !OwnsPageLoading() || pageLoading is null) return false;
            pageReadyAdmission = pageLoading;
            return RunMailStatusPublicationOrHold(CompletePageSteps,
                () => current() && OwnsPageLoading(), () => pageReadyAdmission,
                admitted => pageReadyAdmission = admitted, retainPageFailure);
            bool CompletePageSteps()
            {
                if (!current() || !OwnsPageLoading()) return false;
                if (readerCompletion.Kind == MailReaderCompletionKind.HeldUnverified)
                {
                    if (!ConfirmAssistantStatusTransition(MailLoading.TrySetOwned(
                            LoadingStateKind.Error,
                            "The message list loaded, but its selected reader could not be verified. Refresh this mailbox.",
                            () => current() && OwnsPageLoading(), pageReadyAdmission!.Value,
                            out pageReadyAdmission))) return false;
                    return current();
                }
                if (readerCompletion.Kind is not (MailReaderCompletionKind.VerifiedContent or
                    MailReaderCompletionKind.EmptySelection or
                    MailReaderCompletionKind.RetainedOpenedContent)) return false;
                var pageReaderReceipt = Volatile.Read(ref verifiedMailReaderReceipt);
                if (pageReaderReceipt is null ||
                    !OwnsVerifiedMailReaderReceipt(pageReaderReceipt) ||
                    pageReaderReceipt.Completion.Kind != readerCompletion.Kind ||
                    pageReaderReceipt.Completion.ReaderGeneration !=
                        readerCompletion.ReaderGeneration ||
                    !ReferenceEquals(pageReaderReceipt.Completion.Row,
                        readerCompletion.Row) ||
                    !ReferenceEquals(pageReaderReceipt.Completion.VerifiedDetail,
                        readerCompletion.VerifiedDetail)) return false;
                var thisPageReceipt = new MailContentListReceipt(
                    selectedAccount, selectedFolder, mailWorkspaceSession.ViewGeneration,
                    viewingListProjection,
                    listStatus)
                {
                    SourceNavigation = continuity?.SourceNavigation,
                    HistoricalPage = continuity?.HistoricalPage,
                    SavedAccountScope = windowIntent?.SavedAccountScope,
                    ReaderPolicy = readerPolicy,
                    EnteredSpecialFolderCohort =
                        windowIntent?.Scope is SearchMailQueryWindowScope entered
                            ? entered.Query.SpecialFolderAccountPolicies?.ToArray()
                            : null
                };
                mailContentListReceipt = thisPageReceipt;
                AdvancePagePresentation();
                Func<bool> ownsBeforeRelease = () => OwnsPage() && current();
                bool PrepareBulkSelectionBeforeRelease()
                {
                    if (!ownsBeforeRelease()) return false;
                    // Selection may have changed while the selected reader was
                    // loading behind this page's content hold. Clear only the
                    // checks this page restored from its original batch before
                    // releasing staged rows to the UI; a newer Clear/Done must
                    // never reveal those old checks again.
                    if (preHoldBulkSelectedIds is { Count: > 0 } originalChecked &&
                        preHoldBulkIntentRevision != Interlocked.Read(
                            ref bulkSelectionIntentRevision))
                    {
                        var supersedingIntent = Interlocked.Read(ref bulkSelectionIntentRevision);
                        foreach (var row in displayedRows)
                        {
                            if (!ownsBeforeRelease() ||
                                supersedingIntent != Interlocked.Read(
                                    ref bulkSelectionIntentRevision)) return false;
                            if (!originalChecked.Contains((row.AccountId, row.Id)) ||
                                !row.IsSelected) continue;
                            var previousBulkStage = bulkSelectionStagedRowChange;
                            bulkSelectionStagedRowChange = true;
                            try
                            {
                                if (!SelectionPublicationReturned(row.TrySetBulkSelectionProjection(
                                        false, () => ownsBeforeRelease() && supersedingIntent ==
                                            Interlocked.Read(ref bulkSelectionIntentRevision)))) return false;
                            }
                            finally { bulkSelectionStagedRowChange = previousBulkStage; }
                            if (!ownsBeforeRelease() ||
                                supersedingIntent != Interlocked.Read(
                                    ref bulkSelectionIntentRevision)) return false;
                        }
                    }
                    // Install the decision before ReleaseHold publishes an
                    // empty verified page. Its collection notification can
                    // otherwise reset bulk mode before this notice is visible.
                    // Later direct Clear/Done callbacks revoke this decision.
                    if (pageLostCheckedBatch &&
                        preHoldBulkIntentRevision == Interlocked.Read(
                            ref bulkSelectionIntentRevision))
                    {
                        bulkSelectionScopeReviewRequired = true;
                        bulkSelectionScopeReviewWasPolicyChange = pageChangedPolicyCohort;
                    }
                    return ownsBeforeRelease();
                }

                if (mailContentPresentationLeaseGate.IsHeld)
                {
                    if (!OwnsPage() ||
                        !mailContentPresentationLeaseGate.IsOwner(contentGeneration)) return false;
                    var originalReader = CaptureMailReaderAdmissionWitness();
                    // Capture the actual held reader and every source/intent
                    // field before arming the expected next generation. This
                    // original predicate remains usable after that advance,
                    // whereas OwnsPage deliberately waits for ReleaseHold.
                    ownsBeforeRelease = CaptureMailProjectionContinuation(() =>
                        mailContentPresentationLeaseGate.IsOwner(contentGeneration) &&
                        statusPresentationActor is not { IsCurrentActor: false } &&
                        OwnsPageLoading() &&
                        mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
                        (stillOwned is null || stillOwned()) &&
                        (flight is null || flight.IsCurrent) &&
                        ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt),
                            pageReaderReceipt) &&
                        OwnsVerifiedMailReaderReceipt(pageReaderReceipt),
                        originalReader: originalReader,
                        compareVerifiedReaderReceipt: false,
                        requireActor: false);
                    presentationContentGeneration = checked(contentGeneration + 1);
                    // The existing release advances this exact lease before its
                    // notifications. Record that own expected advance beforehand.
                    AdvancePagePresentation(originalReader with
                    { ContentGeneration = presentationContentGeneration });
                    if (!PrepareBulkSelectionBeforeRelease()) return false;
                    if (!ReleaseMailContentHoldAfterVerifiedReader(contentGeneration, readerCompletion))
                        return false;
                }
                else if (!PrepareBulkSelectionBeforeRelease()) return false;
                var releasedGeneration = mailContentPresentationLeaseGate.Generation;
                bool OwnsReleased() => !disposed && OwnsPageLoading() &&
                    (!returnedToList || returnToList?.OnActorCurrent() == true) &&
                    pagePresentation?.Invoke() == true &&
                    ReferenceEquals(CaptureCurrentVerifiedMailReader(), pageReaderReceipt) &&
                    viewingListProjection == ListProjectionOf(
                        Volatile.Read(ref viewingPreferencesPresentation)) &&
                    mailContentPresentationLeaseGate.CanRead(releasedGeneration) &&
                    mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
                    (stillOwned is null || stillOwned()) &&
                    (flight is null || flight.IsCurrent);
                bool Step(Action action)
                {
                    if (!OwnsReleased()) return false;
                    action();
                    return OwnsReleased();
                }
                if (!OwnsReleased()) return false;
                bool MaySetPageHeadline() => mayPublishHeadline?.Invoke() != false;
                if (MaySetPageHeadline() &&
                    !SetStatusText(listStatus, _ => OwnsReleased() && MaySetPageHeadline()) &&
                    MaySetPageHeadline()) return false;
                Debug.WriteLine($"Tapal message list rendered in {stopwatch.ElapsedMilliseconds} ms.");
                if (!Step(() => ClearReturnMaskAfterOtherPublishedLoad(cancellationToken))) return false;
                if (!RefreshSelectionState(OwnsReleased)) return false;
                if (!Step(() => NotifyMessagePagingChanged(OwnsReleased))) return false;
                if (!Step(() => NotifyMailStateChanged(OwnsReleased)) ||
                    !Step(() => NotifyMailSafetyChanged(OwnsReleased)) ||
                    !ReferenceEquals(mailContentListReceipt, thisPageReceipt) ||
                    !OwnsMailContentListReceipt(thisPageReceipt)) return false;
                // Settlement retains this page's typed reader and exact released
                // storage, not the producer's subsequently retired IsCurrent flag.
                var publicationAdmission = CaptureMailReaderAdmissionWitness();
                var sourceContinuity = CaptureMailProjectionContinuation(() =>
                    !disposed &&
                    ReferenceEquals(mailContentListReceipt, thisPageReceipt) &&
                    OwnsMailContentListReceipt(thisPageReceipt) &&
                    ReferenceEquals(Volatile.Read(ref verifiedMailReaderReceipt), pageReaderReceipt) &&
                    OwnsVerifiedMailReaderReceipt(pageReaderReceipt) &&
                    mailContentPresentationLeaseGate.CanRead(releasedGeneration) &&
                    mailWorkspaceSession.OwnsLoad(loadGeneration, cancellationToken) &&
                    (stillOwned is null || stillOwned()),
                    originalReader: publicationAdmission, requireActor: false);
                // Preserve the existing actor-bound presentation probe while the
                // typed result also supports read-only off-actor settlement.
                pagePresentation = () => OwnsPageLoading() && sourceContinuity() &&
                    (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
                if (pageFailureAuthority is not null)
                    pageFailureAuthority.SourceContinuity = sourceContinuity;
                onPagePresentationObserved?.Invoke(pagePresentation);
                if (!OwnsReleased() || pageLoading is not { } loadingWitness ||
                    !ConfirmAssistantStatusTransition(MailLoading.TrySetReadyOwned(
                        listStatus, OwnsReleased, loadingWitness,
                        out pageReadyAdmission, retainFailure: null))) return false;
                TraceMailLoad($"ready; elapsedMs={stopwatch.ElapsedMilliseconds}");
                if (!OwnsReleased() || pageReadyAdmission is not { } readyWitness) return false;
                var publication = new MailContentPagePublicationReceipt(
                    thisPageReceipt, pageReaderReceipt, publicationAdmission,
                    readyWitness, sourceContinuity, returnedToList);
                if (!suppressAutomaticEffects && !returnedToList &&
                    readerPolicy == MailPageReadPolicy.Ordinary &&
                    continuity?.SourceNavigation is null && continuity?.HistoricalPage is null &&
                    readerCompletion.StoredReadObservation is not null &&
                    readerCompletion.AutoMarkReadSource is not null &&
                    readerCompletion.AutoMarkReadEffect is MailAutoMarkReadEffectKind.Acknowledged or
                        MailAutoMarkReadEffectKind.AlreadyRead)
                    onFocusRerankNeeded?.Invoke(windowIntent!);
                onVerifiedPage?.Invoke(thisPageReceipt, readyWitness);
                if (!OwnsReleased() || !OwnsMailContentPagePublicationReceipt(publication)) return false;
                onVerifiedPublication?.Invoke(publication);
                if (!OwnsReleased() || !OwnsMailContentPagePublicationReceipt(publication)) return false;
                // Only a real ordinary Mail page can receive a previously held
                // settings ACK. An ACK-owned page never recursively retries itself.
                if (continuity?.ModeCommitReceipt is null)
                    ObserveKnownInboxModeCommit(newOrdinaryReceiver: true);
                if (!OwnsReleased() || !OwnsMailContentPagePublicationReceipt(publication)) return false;
                automaticRemoteImagesEligible = !BlockRemoteContent || IsSelectedSenderRemoteContentTrusted;
                return true;
            }
        }
        if (!await PublishOnActorAsync(CompletePageOnActor)) return;
        if (!suppressAutomaticEffects &&
            !mailContentPresentationLeaseGate.IsHeld &&
            readerCompletion.Kind == MailReaderCompletionKind.VerifiedContent &&
            automaticRemoteImagesEligible)
        {
            try
            {
                // The exact page and reader are visible before the public
                // remote-content action gate captures them. Keep this fetch
                // inside the joined page producer rather than starting an
                // untracked action from a staged private reader.
                await LoadSelectedRemoteMessageContentAsync(
                    userInitiated: false, cancellationToken, mayPublishHeadline,
                    expectedRow: readerCompletion.Row,
                    expectedDetail: readerCompletion.VerifiedDetail);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                Debug.WriteLine("Automatic remote images timed out after mailbox publication.");
            }
            catch (Exception error) when (error is not OutOfMemoryException and not OperationCanceledException)
            {
                Debug.WriteLine($"Automatic remote images held: {error.GetType().Name}");
            }
        }
    }

    private async Task<PageResult<MailMessageSummary>> QueryMailContinuityPrefixAsync(
        MailListContinuity continuity,
        MailRefreshIntent intent,
        CancellationToken cancellationToken,
        Action<MailQueryWindowResult>? onValidatedCompleteRelation = null)
    {
        if (continuity.HistoricalPage is { } originalPage)
        {
            if (continuity.HistoricalPageRead is not { } originalRead ||
                localStore is not Tapal.Data.Store.IImapHistoricalHeaderStore historyStore ||
                continuity.SelectedAccountId is not null ||
                continuity.SelectedMessageId is not null ||
                intent.AccountId != originalPage.Session.Source.AccountId ||
                intent.FolderId != originalPage.Session.Source.LocalFolderId)
                throw new InvalidDataException("The original saved-page view lost its selected source.");
            var page = await historyStore.ReadExactAppliedPageAsync(originalPage,
                originalRead, cancellationToken).ConfigureAwait(false)
                ?? throw new ExactHistoryPageChangedException();
            cancellationToken.ThrowIfCancellationRequested();
            if (page.Offset != 0 || page.HasMore || page.Total != originalPage.Applied ||
                page.Items.Count != originalPage.Applied)
                throw new InvalidDataException("The original saved page could not be read completely.");
            return page;
        }

        if (queryService is not IMailQueryWindowService windowService)
            throw new InvalidOperationException("A consistent mailbox window is needed to preserve selection.");

        if (continuity.SourceNavigation is { } source)
        {
            // This is a labeled one-source navigation view. Do not persist a
            // new inbox mode or let Focus hide the original email. The next
            // ordinary Refresh captures the ordinary folder/mode scope again.
            if (intent.Scope is not SearchMailQueryWindowScope search ||
                search.Query.AccountIds.Count != 1 ||
                search.Query.AccountIds[0] != source.AccountId ||
                search.Query.IncludedMessageIds is not { Count: 1 } ids ||
                ids[0] != source.MessageId ||
                !await VerifySourceMailClaimAsync(source, cancellationToken)
                    .ConfigureAwait(false))
                throw new InvalidDataException("The source navigation scope is not exact.");
            var sourceScope = search with { InboxMode = InboxPresentationMode.Classic };
            var window = await windowService.ReadMailWindowAsync(
                new MailQueryWindowRequest(sourceScope, 1), cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (window.Status != MailQueryWindowStatus.CompletePrefix ||
                window.Total != 1 || window.RawRowsRead != 1 ||
                window.Items.Count != 1 || window.HasMore ||
                !MatchesSourceMailSummary(window.Items[0], source))
                throw new InvalidDataException("The original source email is missing or changed.");
            return new PageResult<MailMessageSummary>(window.Items, 0, 1, 1, false);
        }

        var depth = Math.Min(MaximumInboxContinuityDepth,
            Math.Max(PageSize, continuity.MinimumRawDepth));
        while (true)
        {
            var window = await windowService.ReadMailWindowAsync(
                new MailQueryWindowRequest(intent.Scope, depth), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (window.Status != MailQueryWindowStatus.CompletePrefix ||
                window.RawRowsRead != window.Items.Count ||
                window.RawRowsRead != Math.Min((long)depth, window.Total) ||
                window.HasMore != (window.RawRowsRead < window.Total))
                throw new InvalidDataException(window.HoldReason ??
                    "The mailbox continuity prefix was incomplete; the prior list was retained.");

            var selectedWasFound = continuity.SelectedMessageId is null || window.Items.Any(message =>
                string.Equals(message.AccountId, continuity.SelectedAccountId, StringComparison.Ordinal) &&
                string.Equals(message.Id, continuity.SelectedMessageId, StringComparison.Ordinal));
            var anchorWasFound = continuity.AnchorMessageId is null || window.Items.Any(message =>
                string.Equals(message.AccountId, continuity.AnchorAccountId, StringComparison.Ordinal) &&
                string.Equals(message.Id, continuity.AnchorMessageId, StringComparison.Ordinal));
            if (selectedWasFound && anchorWasFound || !window.HasMore || depth >= MaximumInboxContinuityDepth)
            {
                // Retain this actual validated result, never absence from a
                // loaded prefix or a synthetic/legacy empty PageResult.
                if (!window.HasMore) onValidatedCompleteRelation?.Invoke(window);
                return new PageResult<MailMessageSummary>(window.Items, 0, depth,
                    window.Total, window.HasMore);
            }

            // Every candidate is a fresh full-prefix snapshot, so a reorder during
            // the search never combines unrelated offset pages into the visible list.
            depth = Math.Min(MaximumInboxContinuityDepth, Math.Max(depth + PageSize, depth * 2));
        }
    }

    private bool UsesMessageSearchQuery() =>
        !string.IsNullOrWhiteSpace(SearchText) ||
        HasAdvancedSearchFilters ||
        HasActiveMailboxSourceFilter ||
        SelectedFolder?.IsUnifiedAggregate == true ||
        SelectedFolder?.IsAllMailAggregate == true;

    private async Task<PageResult<MailMessageSummary>> QueryMessagePageAsync(
        PageRequest page,
        MailRefreshIntent intent,
        CancellationToken cancellationToken)
    {
        if (LegacySampleMailboxIdentity.IsReservedAccountId(intent.AccountId))
            return new PageResult<MailMessageSummary>([], page.Offset, page.Limit, 0, false);
        if (intent.Scope.InboxMode != InboxPresentationMode.Classic ||
            intent.FolderKind == WellKnownFolder.AllMail)
        {
            if (queryService is not IMailQueryWindowService windowService)
                throw new InvalidOperationException("This local mail store cannot read the selected inbox mode.");
            var window = await windowService.ReadMailWindowAsync(
                new MailQueryWindowRequest(intent.Scope, checked(page.Offset + page.Limit)),
                cancellationToken);
            if (window.Status != MailQueryWindowStatus.CompletePrefix)
                throw new InvalidDataException(window.HoldReason ?? "The selected inbox mode could not be read completely.");
            var items = window.Items.Skip(page.Offset).ToArray();
            return new PageResult<MailMessageSummary>(items, page.Offset, page.Limit,
                window.Total, page.Offset + items.Length < window.Total);
        }
        if (intent.Scope is SearchMailQueryWindowScope searchScope)
        {
            TraceMailLoad($"query start: search offset={page.Offset}");
            var result = await queryService.SearchAsync(searchScope.Query, page, cancellationToken);
            TraceMailLoad($"query complete: search total={result.Total} items={result.Items.Count}");
            return result;
        }

        if (intent.Scope is UnifiedInboxMailQueryWindowScope)
        {
            TraceMailLoad($"query start: unified inbox offset={page.Offset}");
            var result = await queryService.ListUnifiedInboxAsync(page, cancellationToken);
            TraceMailLoad($"query complete: unified inbox total={result.Total} items={result.Items.Count}");
            return result;
        }

        if (intent.Scope is FolderMailQueryWindowScope folderScope)
        {
            TraceMailLoad($"query start: folder offset={page.Offset}");
            var result = await queryService.ListMessagesAsync(
                folderScope.AccountId,
                folderScope.FolderId,
                page,
                cancellationToken);
            TraceMailLoad($"query complete: folder total={result.Total} items={result.Items.Count}");
            return result;
        }

        TraceMailLoad("query skipped: no account/folder context");
        return new PageResult<MailMessageSummary>([], page.Offset, page.Limit, 0, false);
    }

    private async Task<IReadOnlyList<MessageRowViewModel>> CreateMessageRowsAsync(
        IReadOnlyCollection<MailMessageSummary> items,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyList<MailLabel>>? existingLabelsByMessageId = null,
        InboxPresentationMode? capturedInboxMode = null,
        MailViewingPreferences? capturedViewingPreferences = null,
        int? previewLineCountOverride = null,
        TapalShellLocalizationState? capturedLocalization = null,
        InboxGroupingDimension? capturedGroupedDimension = null)
    {
        TraceMailLoad("signal context start");
        var signalContext = await BuildMessageRowSignalContextAsync(
            items,
            cancellationToken,
            existingLabelsByMessageId);
        TraceMailLoad("signal context complete");
        TraceMailLoad("smart address lookup start");
        var smartAddressLookup = await BuildMessageListSmartAddressLookupAsync(items, cancellationToken);
        TraceMailLoad($"smart address lookup complete; names={smartAddressLookup.Count}");
        // Initial loads and load-more refreshes pass a complete prefix from offset zero.
        // This keeps sender and verified List-ID boundaries correct across page boundaries.
        var rows = new List<MessageRowViewModel>(items.Count);
        var inboxMode = capturedInboxMode ?? CurrentInboxMode;
        var groupedDimension = capturedGroupedDimension ?? groupedMailboxDimension;
        var viewing = capturedViewingPreferences ??
            Volatile.Read(ref viewingPreferencesPresentation);
        string? previousSender = null;
        string? previousListGroupKey = null;
        var hasPriorListRow = false;
        string? previousCategoryGroupKey = null;
        var hasPriorCategoryRow = false;
        foreach (var summary in items)
        {
            var sender = summary.From.Trim();
            var startsSenderGroup = inboxMode == InboxPresentationMode.Grouped &&
                groupedDimension == InboxGroupingDimension.Sender &&
                !string.Equals(previousSender, sender, StringComparison.OrdinalIgnoreCase);
            var verifiedListId = summary.MailingListEvidence is
                { Source: InboxClassificationSource.VerifiedMimeListId, ObservedListId: { Length: > 0 } observedId }
                ? observedId
                : null;
            var isListMode = inboxMode == InboxPresentationMode.Grouped &&
                groupedDimension == InboxGroupingDimension.MailingList;
            var listGroupKey = verifiedListId ?? string.Empty;
            var startsListGroup = isListMode &&
                (!hasPriorListRow || !ObservedMailingListIdentity.Comparer.Equals(previousListGroupKey, listGroupKey));
            var listGroupLabel = startsListGroup
                ? verifiedListId is not null
                    ? $"List group (verified MIME List-ID): {verifiedListId}"
                    : "List group: Unknown (no verified MIME List-ID; loaded prefix)"
                : null;
            var hasGmailCategoryScope = inboxMode == InboxPresentationMode.Grouped &&
                signalContext.Accounts.TryGetValue(summary.AccountId, out var account) &&
                !account.IsLocalArchive &&
                string.Equals(account.Provider, MailProviderKind.Gmail.ToString(), StringComparison.Ordinal);
            var verifiedCategoryName = hasGmailCategoryScope &&
                summary.CategoryEvidence is { Source: InboxClassificationSource.VerifiedProviderCategory } catEvidence
                ? MessageRowViewModel.ResolveGmailCategoryName(catEvidence.Key)
                : null;
            var isCategoryMode = inboxMode == InboxPresentationMode.Grouped &&
                groupedDimension == InboxGroupingDimension.Category;
            var categoryGroupKey = verifiedCategoryName is not null
                ? summary.CategoryEvidence.Key ?? string.Empty
                : string.Empty;
            var startsCategoryGroup = isCategoryMode &&
                (!hasPriorCategoryRow || !string.Equals(previousCategoryGroupKey, categoryGroupKey, StringComparison.Ordinal));
            var categoryGroupLabel = startsCategoryGroup
                ? verifiedCategoryName is not null
                    ? $"Category group (Gmail, last locally observed): {verifiedCategoryName}"
                    : "Category group: Unknown (unverified or non-Gmail; loaded prefix)"
                : null;
            rows.Add(new MessageRowViewModel(
                summary,
                RefreshSelectionState,
                BuildMessageRowSignalChips(summary, signalContext),
                previewLineCount: previewLineCountOverride ?? viewing.PreviewLineCount,
                senderDisplay: FormatSmartAddress(summary.From, smartAddressLookup),
                senderDetail: FormatSmartAddressDetail(summary.From, smartAddressLookup),
                emphasizeUnread: viewing.EmphasizeUnreadMessages,
                inboxMode: inboxMode,
                senderGroupStart: startsSenderGroup,
                hasGmailCategoryScope: hasGmailCategoryScope,
                localization: capturedLocalization,
                groupedDimension: groupedDimension,
                listGroupStart: startsListGroup,
                listGroupLabel: listGroupLabel,
                categoryGroupStart: startsCategoryGroup,
                categoryGroupLabel: categoryGroupLabel)
            {
                BulkSelectionInputReceiver = ReceiveBulkSelectionRowInput,
                BulkSelectionChanged = OnBulkSelectionRowChanged
            });
            previousSender = sender;
            previousListGroupKey = listGroupKey;
            hasPriorListRow = true;
            previousCategoryGroupKey = categoryGroupKey;
            hasPriorCategoryRow = true;
        }
        return rows;
    }

    private bool CanLoadMoreMessagesPage() => CanLoadMoreMessages;

    [RelayCommand(CanExecute = nameof(CanLoadMoreMessagesPage))]
    private async Task LoadMoreMessagesAsync()
    {
        if (!CanLoadMoreMessages) return;
        var readerPolicy = MailPageReadPolicy.Ordinary;
        // A metadata page keeps its actual empty-reader policy. A real
        // user-selected, verified row may use the ordinary reader path.
        if (mailContentListReceipt?.ReaderPolicy == MailPageReadPolicy.SavedHeadersOnly)
        {
            if (!TryCaptureReadableMailPage(out _, out var originalReader)) return;
            if (originalReader!.Completion.Kind == MailReaderCompletionKind.EmptySelection)
                readerPolicy = MailPageReadPolicy.SavedHeadersOnly;
            else if (originalReader.Completion.Kind != MailReaderCompletionKind.VerifiedContent ||
                     originalReader.Completion.Row is null) return;
        }
        var operation = checked(++loadMoreOperationRevision);
        var accountIntent = selectedAccountSelectionIntentRevision;
        var folderIntent = selectedFolderSelectionIntentRevision;
        var accountRevision = selectedAccountSetterRevision;
        var accountNode = selectedAccount;
        var folderNode = selectedFolder;
        var sourceRevision = selectedMailboxSourceStorageRevision;
        var sourceIntent = selectedMailboxSourceSetterRevision;
        var filterIntent = activeMailboxSourceFilterIntentRevision;
        var transition = mailListTransitionGeneration;
        var viewing = ListProjectionOf(Volatile.Read(ref viewingPreferencesPresentation));
        var searchIntent = mailSearchFieldIntentRevision;
        var viewGeneration = mailWorkspaceSession.ViewGeneration;
        bool OwnsOperation() => !disposed && !Volatile.Read(ref startupShutdownRequested) &&
            operation == loadMoreOperationRevision &&
            accountIntent == selectedAccountSelectionIntentRevision &&
            folderIntent == selectedFolderSelectionIntentRevision &&
            accountRevision == selectedAccountSetterRevision &&
            ReferenceEquals(accountNode, selectedAccount) &&
            ReferenceEquals(folderNode, selectedFolder) &&
            sourceRevision == selectedMailboxSourceStorageRevision &&
            sourceIntent == selectedMailboxSourceSetterRevision &&
            filterIntent == activeMailboxSourceFilterIntentRevision &&
            transition == mailListTransitionGeneration &&
            viewing == ListProjectionOf(Volatile.Read(ref viewingPreferencesPresentation)) &&
            searchIntent == mailSearchFieldIntentRevision &&
            mailWorkspaceSession.ViewGeneration == viewGeneration;
        var ownsProjection = CaptureMailProjectionContinuation(OwnsOperation);
        long pageOwner = 0;
        Func<bool>? originalPagePresentation = null;
        long loadGeneration = 0;
        var loadToken = new CancellationToken(canceled: true);
        bool OwnsFailure() => OwnsOperation() && (pageOwner == 0
            ? ownsProjection()
            : originalPagePresentation?.Invoke() == true &&
                mailContentPresentationLeaseGate.IsOwner(pageOwner) &&
                mailWorkspaceSession.OwnsLoad(loadGeneration, loadToken));
        Exception? firstFailure = null;
        void RetainFailure(Exception error) => firstFailure ??= error;
        long? loadingFlagAssignment = null;
        try
        {
            if (!TryCaptureMailSearchDates(out _, out _, out var dateError))
            {
                _ = RefuseInvalidMailSearchDates(dateError!, OwnsFailure);
                return;
            }
            var intent = CaptureMailRefreshIntent();
            if (intent is null)
            {
                _ = HoldLoadMoreMessages("The selected mailbox scope is unavailable.",
                    OwnsFailure, RetainFailure);
                return;
            }
            if (messageQueryOffset > int.MaxValue - PageSize)
            {
                _ = HoldLoadMoreMessages("The requested mailbox depth exceeds this build's supported range.",
                    OwnsFailure, RetainFailure);
                return;
            }

            // One original page producer reads the complete raw prefix. Keep
            // its lease separately from the command's pre-page reader witness.
            intent = intent with { RawDepth = Math.Max(PageSize, messageQueryOffset + PageSize) };
            if (!ownsProjection()) return;
            if (!TrySetLoadingMoreMessagesOwned(true, ownsProjection,
                    out loadingFlagAssignment)) return;
            if (!SetStatusText("Loading more messages", _ => ownsProjection())) return;
            loadToken = BeginMailProjectionLoad(OwnsOperation, out ownsProjection);
            loadGeneration = mailWorkspaceSession.LoadGeneration;
            if (loadToken.IsCancellationRequested || !ownsProjection()) return;
            var outcome = await RefreshMailWindowAsync(intent, loadToken, loadMore: true,
                refreshContinuation: OwnsOperation,
                loadMoreProjection: ownsProjection,
                onPageOwnerReserved: owner => pageOwner = owner,
                retainFailure: RetainFailure,
                onPagePresentationObserved: owns => originalPagePresentation = owns,
                readerPolicy: readerPolicy);
            if (!outcome.WindowPublished) return;

            _ = await PublishMailContentRefreshProjectionAsync(() =>
            {
                LoadingStateViewModel.TransitionWitness? readyAdmission = null;
                bool OwnsReceipt(bool requireReady = true) => OwnsOperation() &&
                    outcome.LoadingStatus is { } loadingWitness &&
                    MailLoading.OwnsTransitionWitness(readyAdmission ?? loadingWitness) &&
                    outcome.Publication is { } publication &&
                    OwnsMailContentPagePublicationReceipt(publication, readyAdmission, requireReady: requireReady) &&
                    !mailContentPresentationLeaseGate.IsHeld && (!requireReady || MailLoading.IsReady) &&
                    mailWorkspaceSession.OwnsLoad(loadGeneration, loadToken);
                if (!OwnsReceipt()) return false;
                var current = CaptureMailProjectionContinuation(() => OwnsReceipt());
                var recovery = CaptureMailProjectionContinuation(() => OwnsReceipt(requireReady: false));
                var isSearching = intent.Scope is SearchMailQueryWindowScope;
                var listStatus = DescribeMessageListResult(
                    messageQueryTotal, Messages.Count,
                    isSearching ? "search result" : "message",
                    isSearching ? "search results" : "messages");
                if (!SetStatusText(outcome.ReaderWarning is null
                        ? listStatus : $"{listStatus}; {outcome.ReaderWarning}",
                        _ => current())) return false;
                return ConfirmMailStatusTransitionOrHold(MailLoading.TrySetReadyOwned(
                    outcome.ReaderWarning is null
                        ? StatusText : "Mailbox list updated; message reader needs attention",
                    current, outcome.LoadingStatus!.Value,
                    out readyAdmission, RetainFailure),
                    recovery, () => readyAdmission, admitted => readyAdmission = admitted, RetainFailure) && current();
            }, loadToken);
        }
        catch (OperationCanceledException)
        {
            // A newer mailbox load owns the visible list.
        }
        catch (Exception exception)
        {
            RetainFailure(exception);
            try
            {
                _ = await PublishMailContentRefreshProjectionAsync(() =>
                    OwnsFailure() && HoldLoadMoreMessages(
                        $"{exception.GetType().Name} prevented a complete mailbox prefix.",
                        OwnsFailure, RetainFailure), CancellationToken.None);
            }
            catch (Exception secondary) when (secondary is not OutOfMemoryException)
            {
                RetainFailure(secondary);
                System.Diagnostics.Debug.WriteLine(
                    $"Load More hold notification failed after {firstFailure!.GetType().Name}.");
            }
        }
        finally
        {
            if (loadingFlagAssignment is { } retainedAssignment)
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() =>
                    {
                        // This is retirement of the command's running flag,
                        // independent of whether its mail page was superseded.
                        bool OwnsFlag() => !disposed &&
                            operation == loadMoreOperationRevision &&
                            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor);
                        return TrySetLoadingMoreMessagesOwned(false, OwnsFlag,
                            out _, retainedAssignment);
                    }, CancellationToken.None);
                }
                catch (Exception secondary) when (firstFailure is not null &&
                    secondary is not OutOfMemoryException)
                {
                    RetainFailure(secondary);
                    System.Diagnostics.Debug.WriteLine(
                        $"Load More flag retirement failed after {firstFailure.GetType().Name}.");
                }
            }
        }
    }

    private IReadOnlyList<MessageRowViewModel> BuildDisplayedMessageRows(
        IReadOnlyList<MessageRowViewModel> rows,
        MailViewingPreferences viewing, int? previewLineCountOverride = null)
    {
        if (!viewing.GroupConversations || CurrentInboxMode != InboxPresentationMode.Classic ||
            SelectedFolder?.IsAllMailAggregate == true)
        {
            return rows;
        }

        return rows
            .GroupBy(row => row.ThreadId, StringComparer.Ordinal)
            .Select(group =>
            {
                var threadRows = group
                    .OrderByDescending(row => row.Summary.Date)
                    .ToArray();
                var representative = threadRows[0];
                return new MessageRowViewModel(
                    representative.Summary,
                    RefreshSelectionState,
                    representative.SignalChips.ToArray(),
                    threadRows.Length,
                    previewLineCountOverride ?? viewing.PreviewLineCount)
                {
                    BulkSelectionInputReceiver = ReceiveBulkSelectionRowInput,
                    BulkSelectionChanged = OnBulkSelectionRowChanged
                };
            })
            .OrderByDescending(row => row.Summary.Date)
            .ToArray();
    }

    private string DescribeMessageListResult(long itemCount, int displayedCount, string singular, string plural)
    {
        if (messageQueryHasMore)
        {
            var loaded = CountPhrase(loadedMessageRows.Count, singular, plural);
            var total = itemCount.ToString("N0", CultureInfo.CurrentCulture);
            return IsConversationGroupingEnabled && CurrentInboxMode == InboxPresentationMode.Classic &&
                SelectedFolder?.IsAllMailAggregate != true
                ? $"{loaded} loaded of {total} in {CountPhrase(displayedCount, "conversation", "conversations")}"
                : $"{loaded} loaded of {total}";
        }

        var baseText = CountPhrase(itemCount, singular, plural);
        return IsConversationGroupingEnabled && CurrentInboxMode == InboxPresentationMode.Classic &&
            SelectedFolder?.IsAllMailAggregate != true && displayedCount != itemCount
            ? $"{baseText} in {CountPhrase(displayedCount, "conversation", "conversations")}"
            : baseText;
    }

    private IReadOnlyDictionary<string, IReadOnlyList<MailLabel>> CaptureVisibleMessageLabels()
    {
        var labelsByMessageId = new Dictionary<string, IReadOnlyList<MailLabel>>(StringComparer.Ordinal);
        foreach (var row in Messages)
        {
            var labels = row.SignalChips
                .Where(chip => chip.Kind == MessageRowSignalKind.Label && !chip.Value.StartsWith('+'))
                .Select((chip, index) => new MailLabel(
                    $"visible-{row.Id}-{index}",
                    row.AccountId,
                    chip.Value,
                    null))
                .ToArray();
            if (labels.Length > 0)
            {
                labelsByMessageId[row.Id] = labels;
            }
        }

        return labelsByMessageId;
    }

    private async Task<MessageRowSignalContext> BuildMessageRowSignalContextAsync(
        IReadOnlyCollection<MailMessageSummary> summaries,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyList<MailLabel>>? existingLabelsByMessageId = null,
        bool queryMissingLabels = true)
    {
        TraceMailLoad($"signal context accounts start; summaries={summaries.Count}");
        var accounts = Accounts
            .Where(account => !account.IsUnified)
            .GroupBy(account => account.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        TraceMailLoad($"signal context folders start; accounts={accounts.Count}");
        var folders = BuildKnownFolderSignalMap();
        TraceMailLoad($"signal context folders complete; folders={folders.Count}");
        var labelsByMessageId = new Dictionary<string, IReadOnlyList<MailLabel>>(StringComparer.Ordinal);

        foreach (var summary in summaries)
        {
            if (existingLabelsByMessageId?.TryGetValue(summary.Id, out var existingLabels) == true)
            {
                labelsByMessageId[summary.Id] = existingLabels;
                TraceMailLoad($"signal context labels reused; labels={existingLabels.Count}");
                continue;
            }

            if (!queryMissingLabels)
            {
                TraceMailLoad("signal context labels skipped");
                continue;
            }

            TraceMailLoad("signal context labels start");
            labelsByMessageId[summary.Id] = await queryService.ListMessageLabelsAsync(summary.Id, cancellationToken);
            TraceMailLoad($"signal context labels complete; labels={labelsByMessageId[summary.Id].Count}");
        }

        TraceMailLoad("signal context built");
        return new MessageRowSignalContext(accounts, folders, labelsByMessageId);
    }

    private IReadOnlyDictionary<string, MailFolder> BuildKnownFolderSignalMap()
    {
        var folders = new Dictionary<string, MailFolder>(StringComparer.Ordinal);
        foreach (var folder in Folders.Where(folder => !folder.IsUnified))
        {
            folders.TryAdd(
                folder.Id,
                new MailFolder(
                    folder.Id,
                    folder.AccountId,
                    folder.Name,
                    folder.Kind,
                    folder.ProviderPath,
                    folder.Total,
                    folder.Unread));
        }

        foreach (var target in MoveTargets)
        {
            folders.TryAdd(
                target.FolderId,
                new MailFolder(
                    target.FolderId,
                    target.AccountId,
                    target.Name,
                    target.Kind,
                    target.ProviderPath,
                    0,
                    0));
        }

        return folders;
    }

    private static IReadOnlyList<MessageRowSignalChipViewModel> BuildMessageRowSignalChips(
        MailMessageSummary summary,
        MessageRowSignalContext context)
    {
        var chips = new List<MessageRowSignalChipViewModel>(6);
        if (context.Accounts.TryGetValue(summary.AccountId, out var account))
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.Account, account.Name));
        }
        else if (!string.IsNullOrWhiteSpace(summary.AccountId))
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.Account, summary.AccountId));
        }

        if (context.Folders.TryGetValue(summary.FolderId, out var folder))
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.Folder, folder.Name));
        }
        else if (!string.IsNullOrWhiteSpace(summary.FolderId))
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.Folder, summary.FolderId));
        }

        if (context.LabelsByMessageId.TryGetValue(summary.Id, out var labels))
        {
            foreach (var label in labels.OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase).Take(2))
            {
                chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.Label, label.Name));
            }

            if (labels.Count > 2)
            {
                chips.Add(new MessageRowSignalChipViewModel(
                    MessageRowSignalKind.Label,
                    $"+{labels.Count - 2} more"));
            }
        }

        if (!summary.IsRead)
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.State, "Unread"));
        }

        if (summary.IsFlagged)
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.State, "Flagged"));
        }

        if (summary.HasAttachments)
        {
            chips.Add(new MessageRowSignalChipViewModel(MessageRowSignalKind.State, "Attachment"));
        }

        return chips;
    }

    private async Task RefreshMessageRowSignalsAsync(MessageRowViewModel row, CancellationToken cancellationToken)
    {
        var signalContext = await BuildMessageRowSignalContextAsync([row.Summary], cancellationToken);
        row.ReplaceSignalChips(BuildMessageRowSignalChips(row.Summary, signalContext));
    }

    private sealed record MessageRowSignalContext(
        IReadOnlyDictionary<string, AccountNodeViewModel> Accounts,
        IReadOnlyDictionary<string, MailFolder> Folders,
        IReadOnlyDictionary<string, IReadOnlyList<MailLabel>> LabelsByMessageId);

    private MailSearchQuery? BuildMailSearchQuery(DateTime? frozenLocalToday = null,
        bool renewSpecialFolderNavigationCohort = false)
    {
        if (!TryCaptureMailSearchDates(out var after, out var before, out _)) return null;
        if (!Enum.IsDefined(advancedSearchImportance))
            throw new InvalidOperationException(SavedSearchLibraryText("importance.invalid"));
        if (!Enum.IsDefined(advancedSearchReadState))
            throw new InvalidOperationException(SavedSearchLibraryText("read-state.invalid"));
        if (AdvancedSearchReadOnly && activeMailboxSourceFilter == MailboxSourceFilterKind.Unread)
            throw new InvalidOperationException(SavedSearchLibraryText("read-state.source-conflict"));
        var accountScope = activeSavedSearchAccountScope;
        if (accountScope is not null && AdvancedSearchImportedOnly)
            throw new InvalidOperationException(SavedSearchLibraryText("account.import-conflict"));
        var folderId = AdvancedSearchImportedOnly || SelectedAdvancedSearchFolder?.IsAllFolders == true
            ? null
            : !string.IsNullOrWhiteSpace(SelectedAdvancedSearchFolder?.FolderId)
                ? SelectedAdvancedSearchFolder.FolderId
                : SelectedFolder?.IsAllMailAggregate == true || SelectedFolder?.IsUnified == true
                    ? null : SelectedFolder?.Id;
        var folderKind = !AdvancedSearchImportedOnly &&
            SelectedAdvancedSearchFolder is null &&
            SelectedFolder?.IsUnifiedAggregate == true
            ? SelectedFolder.Kind
            : (WellKnownFolder?)null;
        var accountIds = accountScope is not null ? new[] { accountScope.AccountId } : AdvancedSearchImportedOnly
            ? new[] { ImportedMailAccountId }
            : SelectedAccount is null || SelectedAccount.IsUnified
                ? []
                : new[] { SelectedAccount.Id };
        IReadOnlyList<AccountSpecialFolderPolicySnapshot>? specialFolderPolicies = null;
        var policyScopedAggregate =
            (SelectedFolder?.IsAllMailAggregate == true && folderKind is null) ||
            (SelectedFolder?.IsUnifiedAggregate == true &&
             folderKind is (WellKnownFolder.Sent or WellKnownFolder.Drafts));
        if (policyScopedAggregate && !AdvancedSearchImportedOnly && folderId is null)
        {
            var enteredCohort = renewSpecialFolderNavigationCohort
                ? CurrentSpecialFolderNavigationCohort()
                : SelectedFolder!.SpecialFolderNavigationCohort;
            if (enteredCohort is null) return null;
            specialFolderPolicies = accountIds.Length == 0
                ? enteredCohort.ToArray()
                : enteredCohort.Where(policy =>
                    string.Equals(policy.AccountId, accountIds[0], StringComparison.Ordinal)).ToArray();
            if (accountIds.Length == 1 && specialFolderPolicies.Count != 1) return null;
        }
        var reminderMessageIds = AdvancedSearchHasOpenReminder
            ? MailReminders
                .Select(reminder => reminder.MessageId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : null;
        var localToday = frozenLocalToday ?? DateTime.Today;
        var todayStartsAt = new DateTimeOffset(localToday, TimeZoneInfo.Local.GetUtcOffset(localToday));
        var localTomorrow = localToday.AddDays(1);
        var tomorrowStartsAt = new DateTimeOffset(
            localTomorrow,
            TimeZoneInfo.Local.GetUtcOffset(localTomorrow));
        var isTodaySource = activeMailboxSourceFilter == MailboxSourceFilterKind.Today;

        return new MailSearchQuery(
            Query: SearchText,
            AccountIds: accountIds,
            FolderId: folderId,
            LabelId: SelectedAdvancedSearchLabel?.Id,
            After: after,
            Before: before,
            UnreadOnly: AdvancedSearchUnreadOnly || activeMailboxSourceFilter == MailboxSourceFilterKind.Unread,
            FlaggedOnly: AdvancedSearchFlaggedOnly || activeMailboxSourceFilter == MailboxSourceFilterKind.Flagged)
        {
            FolderKind = folderKind,
            SpecialFolderAccountPolicies = specialFolderPolicies,
            ExpectedAccountIncarnationId = accountScope?.AccountIncarnationId,
            ReadOnly = AdvancedSearchReadOnly,
            DraftsOnly = AdvancedSearchDraftsOnly,
            VipContactsOnly = AdvancedSearchVipContactsOnly,
            Importance = advancedSearchImportance,
            Subject = AdvancedSearchSubject.Trim(),
            From = AdvancedSearchFrom.Trim(),
            To = AdvancedSearchTo.Trim(),
            HasAttachments = AdvancedSearchHasAttachments || activeMailboxSourceFilter == MailboxSourceFilterKind.Attachments,
            CleanupCandidateOnly = AdvancedSearchCleanupCandidate,
            IncludedMessageIds = reminderMessageIds,
            AfterInstant = isTodaySource ? todayStartsAt.ToUniversalTime() : null,
            BeforeInstantExclusive = isTodaySource ? tomorrowStartsAt.ToUniversalTime() : null
        };
    }

    private SearchFolderFilterViewModel? FindSearchFolder(string? folderId) =>
        folderId is null
            ? null
            : AdvancedSearchFolders.FirstOrDefault(folder =>
                string.Equals(folder.FolderId, folderId, StringComparison.Ordinal));

    private SearchLabelFilterViewModel? FindSearchLabel(string? labelId) =>
        labelId is null
            ? null
            : AdvancedSearchLabels.FirstOrDefault(label =>
                string.Equals(label.Id, labelId, StringComparison.Ordinal));

    private IEnumerable<MailMessageSummary> ApplyAdvancedSearchPostFilters(
        IEnumerable<MailMessageSummary> messages)
    {
        var filtered = messages;
        if (activeMailboxSourceFilter == MailboxSourceFilterKind.Today)
        {
            var today = DateTime.Today;
            filtered = filtered.Where(message => message.HasKnownDate && message.Date.LocalDateTime.Date == today);
        }

        return filtered;
    }

    private bool TryCaptureMailSearchDates(
        out DateOnly? after, out DateOnly? before, out string? error)
    {
        var rawAfter = AdvancedSearchAfter;
        var rawBefore = AdvancedSearchBefore;
        after = TryParseSearchDate(rawAfter);
        before = TryParseSearchDate(rawBefore);
        error = !string.IsNullOrWhiteSpace(rawAfter) && after is null
            ? "The After date is invalid. Correct it using your local date format or remove its date filter, then Refresh. Clear removes all search filters."
            : !string.IsNullOrWhiteSpace(rawBefore) && before is null
                ? "The Before date is invalid. Correct it using your local date format or remove its date filter, then Refresh. Clear removes all search filters."
                : after is { } afterDate && before is { } beforeDate && afterDate > beforeDate
                    ? "After must be on or before Before. Correct either date or remove its date filter, then Refresh. Clear removes all search filters."
                    : null;
        return error is null;
    }

    private bool RefuseInvalidMailSearchDates(string detail, Func<bool> current)
    {
        var owns = CaptureMailProjectionContinuation(() => initialized && current());
        if (!owns() || !SetStatusText(detail, _ => owns())) return false;
        var refusal = MailLoading.TrySetErrorOwned(detail, owns);
        if (refusal.NotificationFailure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return refusal.IsConfirmed && owns();
    }

    private bool RefuseInvalidMailSearchDates(
        string detail, Func<bool> current,
        LoadingStateViewModel.TransitionWitness expectedLoading,
        out LoadingStateViewModel.TransitionWitness? admittedLoading)
    {
        admittedLoading = null;
        var owns = CaptureMailProjectionContinuation(() => initialized && current());
        if (!owns() || !SetStatusText(detail, _ => owns())) return false;
        var refusal = MailLoading.TrySetOwned(
            LoadingStateKind.Error, detail, owns, expectedLoading, out admittedLoading);
        if (refusal.NotificationFailure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return refusal.IsConfirmed && owns();
    }

    private static DateOnly? TryParseSearchDate(string value) =>
        DateOnly.TryParse(value, CultureInfo.CurrentCulture, out var date)
            ? date
            : null;

}
