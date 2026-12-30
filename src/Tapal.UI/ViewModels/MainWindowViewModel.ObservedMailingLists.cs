// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal Foundation contributors.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Core.Lifetime;
using Tapal.App.Features.Mail.Subscriptions;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int ObservedMailingListsDepthStep = 5_000;
    private readonly FilesPageProducerCoordinator observedMailingListsReads = new();
    private readonly SourceSerializedObservablePublication<ObservedMailingListsPresentation> observedMailingListsPublication;
    private bool observedMailingListsClosed;
    private Exception? observedMailingListsPresentationFailure;
    // The original producer owns this actual store Task through physical cleanup.
    // Later reads join it even after a route change revoked its UI publication.
    private Task? mailSubscriptionMutationTail;
    private const int MailSubscriptionPageSize = 50;

    private sealed record ObservedMailingListsInput(SelectedAccountFlight Account,
        string AccountId, string Incarnation, (long Navigation, long Companion) Navigation,
        long MailViewGeneration, bool RequiresRealAccount = true, object? Localization = null);

    private sealed record ObservedMailingListsPresentation(bool Open, bool Busy,
        string StatusKey, object? Stamp, ObservedMailingListsInput? Input,
        ObservedMailingListsSnapshot? Snapshot, ObservedMailingListsSort Sort,
        IReadOnlyList<ObservedMailingList> Rows, ObservedMailingList? Selected)
    {
        internal bool SavedMode { get; init; }
        internal MailSubscriptionCatalogueObservation? Catalogue { get; init; }
        internal MailSubscriptionCatalogueQuery? MatchingChoicesQuery { get; init; }
        internal MailSubscriptionEntrySnapshot? SelectedSaved { get; init; }
        internal MailSubscriptionEntryVersion? ForgetConfirmation { get; init; }
        internal string? CatalogueEpoch { get; init; }
        internal MailSubscriptionTrackingState? UserTrackingStateFilter { get; init; }
        internal MailSubscriptionTrackingState? UserMarkDraft { get; init; }
        internal MailSubscriptionLocalMetricsObservation? LocalMetrics { get; init; }
        internal MailSubscriptionEntryVersion? LocalMetricsVersion { get; init; }
        internal object? LocalMetricsLocalization { get; init; }
        internal MailFutureRoutingPresentation? FutureRouting { get; init; }

        internal static ObservedMailingListsPresentation Empty { get; } = new(
            false, false, string.Empty, null, null, null,
            ObservedMailingListsSort.MostMessages, Array.Empty<ObservedMailingList>(), null);
    }

    private static readonly string[] ObservedMailingListsProperties =
    [
        nameof(IsObservedMailingListsOpen), nameof(IsObservedMailingListsBusy),
        nameof(ObservedMailingListsAccountLabel), nameof(ObservedMailingListsCoverage),
        nameof(ObservedMailingListsEvidenceNote), nameof(ObservedMailingListsStatus),
        nameof(ObservedMailingListRows), nameof(SelectedObservedMailingList),
        nameof(HasSelectedObservedMailingList), nameof(ObservedMailingListDetail),
        nameof(CanExpandObservedMailingLists), nameof(CanRefreshObservedMailingLists),
        nameof(CanSortObservedMailingLists), nameof(SelectedObservedMailingListsSortChoice),
        nameof(CanOpenObservedMailingListSource), nameof(IsMailSubscriptionsOpen),
        nameof(IsSavedMailSubscriptionsOpen), nameof(CanOpenMailSubscriptions),
        nameof(CanKeepObservedMailingList), nameof(CanRefreshMailSubscriptions),
        nameof(SavedMailSubscriptionRows), nameof(SelectedSavedMailSubscription),
        nameof(HasSelectedSavedMailSubscription), nameof(SavedMailSubscriptionDetail),
        nameof(SavedMailSubscriptionCoverage), nameof(CanOpenSavedMailSubscriptionSource),
        nameof(CanForgetSavedMailSubscription), nameof(IsSavedMailSubscriptionForgetConfirmationOpen),
        nameof(CanConfirmForgetSavedMailSubscription), nameof(CanReadPreviousMailSubscriptionPage),
        nameof(CanReadNextMailSubscriptionPage), nameof(CanOpenObservedMailingLists),
        nameof(MailSubscriptionStateFilterChoices), nameof(MailSubscriptionUserMarkChoices),
        nameof(SelectedMailSubscriptionUserMarkChoice), nameof(SavedMailSubscriptionFilterCaption),
        nameof(SavedMailSubscriptionUserMarkDetail), nameof(CanSetMailSubscriptionUserMark),
        nameof(CanClearMailSubscriptionUserMark), nameof(CanApplyMailSubscriptionStateFilter),
        nameof(CanReadSavedMailSubscriptionLocalMetrics), nameof(CanReadPreviousMailSubscriptionFolderPage),
        nameof(CanReadNextMailSubscriptionFolderPage), nameof(HasSavedMailSubscriptionLocalMetrics),
        nameof(SavedMailSubscriptionLocalMetricsStatus), nameof(SavedMailSubscriptionLocalMetricsSummary),
        nameof(SavedMailSubscriptionLocalMetricsDates), nameof(SavedMailSubscriptionLocalMetricsCoverage),
        nameof(SavedMailSubscriptionLocalMetricsUnknowns), nameof(SavedMailSubscriptionLocalMetricsWindow),
        nameof(SavedMailSubscriptionLocalFolderCoverage), nameof(SavedMailSubscriptionLocalFolderRows),
        nameof(IsSavedMailSubscriptionMatchingChoicesOpen), nameof(CanReviewMatchingMailSubscriptions),
        nameof(CanShowAllMailSubscriptions), nameof(SavedMailSubscriptionMatchingTitle),
        nameof(SavedMailSubscriptionMatchingSummary), nameof(SavedMailSubscriptionMatchingWarning),
        nameof(HasMultipleSavedMailSubscriptionChoices),
        nameof(IsFutureMailRoutingOpen),
        nameof(HasMultipleFutureMailRoutingSources),
        nameof(FutureMailRoutingFileStatus),
        nameof(FutureMailRoutingChoiceHelp),
        nameof(HasFutureMailRoutingSetupSource),
        nameof(CanManageFutureMailRouting),
        nameof(CanConfigureFutureMailRouting),
        nameof(CanEditFutureMailRouting),
        nameof(FutureMailRoutingSources),
        nameof(FutureMailRoutingAccountLabel),
        nameof(FutureMailRoutingListId),
        nameof(FutureMailRoutingSourceFolderLabel),
        nameof(FutureMailRoutingStatus),
        nameof(FutureMailRoutingRows),
        nameof(HasSelectedFutureMailRoutingRow),
        nameof(IsFutureMailRoutingStopConfirmationOpen),
        nameof(FutureMailRoutingSelectedStatus),
        nameof(FutureMailRoutingCoverage),
        nameof(CanReviewFutureMailRouting),
        nameof(HasFutureMailRoutingReview),
        nameof(CanConfirmFutureMailRouting),
        nameof(FutureMailRoutingReviewSummary),
        nameof(FutureMailRoutingConfirmCaption),
        nameof(CanRefreshFutureMailRouting),
        nameof(CanReadPreviousFutureMailRoutingPage),
        nameof(CanReadNextFutureMailRoutingPage),
        nameof(CanReconcileFutureMailRouting),
        nameof(CanStopFutureMailRouting),
        nameof(CanConfirmStopFutureMailRouting),
        nameof(CanReviewFutureMailRoutingRecovery),
        nameof(SelectedFutureMailRoutingSource),
        nameof(SelectedFutureMailRoutingDestination),
        nameof(SelectedSubscriptionFutureMove), nameof(CanSelectSubscriptionFutureMove),
        nameof(FutureMailRoutingStopProcessing),
        nameof(SelectedFutureMailRoutingRow), nameof(IsFutureMailRoutingSetupMode),
        nameof(MailSubscriptionActionsTitle), nameof(MailSubscriptionSourceChoiceCaption), nameof(CanOpenExistingListMove),
        nameof(CanEditExistingListMove), nameof(CanReviewExistingListMove), nameof(CanQuickReviewExistingListMove), nameof(CanConfirmExistingListMove),
        nameof(CanReviewSubscriptionActions), nameof(CanConfirmSubscriptionActions), nameof(HasReviewedCurrentSubscriptionActions), nameof(IsSubscriptionCurrentActionsWorkflow),
        nameof(LargeExistingListHeading), nameof(LargeExistingListHelp),
        nameof(SubscriptionActionsReviewCaption), nameof(SubscriptionActionsConfirmCaption),
        nameof(SelectedExistingListMoveDestination), nameof(ExistingListMoveStatus), nameof(HasExistingListMoveApproval), nameof(HasExistingListMoveReview),
        nameof(SelectedExistingListMarkRead), nameof(SelectedExistingListMove),
        nameof(ExistingListMoveDestinationVisible), nameof(ExistingListCurrentActionsSelected),
        nameof(ExistingListReadThenMoveSelected), nameof(ExistingListActionsIntegrationPending), nameof(FutureOnlySubscriptionActions),
        nameof(ExistingListActionsExecutionAvailable),
        nameof(HasExistingListRecordedResult), nameof(ExistingListRecordedResultTitle),
        nameof(ExistingListRecordedResultSummary), nameof(ExistingListRecordedResultStatus),
        nameof(ExistingListMoveSummary), nameof(ExistingListMoveConfirmCaption), nameof(ExistingListMoveRows),
        nameof(HasSavedLargeExistingListProgress),
        nameof(HasLargeExistingList),
        nameof(HasReviewedLargeExistingList),
        nameof(IsLargeExistingListOperationRunning),
        nameof(HasLargeExistingListStopConfirmation),
        nameof(CanReviewLargeExistingList),
        nameof(CanConfirmLargeExistingList),
        nameof(CanContinueLargeExistingList),
        nameof(HasLargeExistingListRecordingRecovery),
        nameof(CanFinishLargeExistingListRecording),
        nameof(CanPauseLargeExistingList),
        nameof(CanCheckLargeExistingList),
        nameof(CanReadSavedLargeExistingLists),
        nameof(CanReadNextSavedLargeExistingLists),
        nameof(CanCheckSelectedLargeExistingList),
        nameof(CanInspectLargeExistingList),
        nameof(CanInspectNextLargeExistingListPage),
        nameof(LargeExistingListHeldRows),
        nameof(CanRequestStopLargeExistingList),
        nameof(CanConfirmStopLargeExistingList),
        nameof(CanCancelStopLargeExistingList),
        nameof(LargeExistingListCheckOriginals),
        nameof(LargeExistingListStatus),
        nameof(LargeExistingListSummary),
        nameof(LargeExistingListReviewProgress),
        nameof(LargeExistingListProgress),
        nameof(LargeExistingListRemaining),
        nameof(LargeExistingListLastBatch),
        nameof(LargeExistingListProtection),
        nameof(LargeExistingListOutcomes),
        nameof(LargeExistingListCoverage),
        nameof(LargeExistingListMode),
        nameof(LargeExistingListConfirmCaption),
        nameof(SavedLargeExistingLists),
        nameof(SelectedSavedLargeExistingList)
    ];

    private bool MayReadObservedMailingLists => initialized && !disposed &&
        !Volatile.Read(ref startupShutdownRequested) && !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        !Volatile.Read(ref observedMailingListsClosed) &&
        statusPresentationActor is { IsCurrentActor: true } && !mailContentActorHandoffUnavailable;

    private bool OwnsObservedMailingListsInput(ObservedMailingListsInput input) =>
        !Volatile.Read(ref observedMailingListsClosed) &&
        !Volatile.Read(ref startupShutdownRequested) &&
        OwnsSelectedAccountFlight(input.Account, requireActor: false) &&
        (!input.RequiresRealAccount || input.Account.Account is { IsUnified: false } account &&
            string.Equals(account.Id, input.AccountId, StringComparison.Ordinal) &&
            string.Equals(account.AccountIncarnationId, input.Incarnation, StringComparison.Ordinal)) &&
        input.Navigation == CaptureCommunicationNavigationInputIntents() &&
        input.MailViewGeneration == mailWorkspaceSession.ViewGeneration &&
        (input.Localization is null || ReferenceEquals(input.Localization, ShellLocalization));

    private ObservedMailingListsPresentation ObservedMailingListsDisplay
    {
        get
        {
            var state = observedMailingListsPublication?.Read().Value;
            return state is { Open: true, Input: { } input } &&
                IsMailWorkspaceVisible && (state.SavedMode ? IsInboxSection : IsInboxMailLayoutVisible) &&
                !observedMailingListsPublication!.IsHeld && OwnsObservedMailingListsInput(input) &&
                observedMailingListsPublication.IsCurrent(this, state.Stamp)
                ? state : ObservedMailingListsPresentation.Empty;
        }
    }

    public bool CanOpenObservedMailingLists => MayReadObservedMailingLists && !ObservedMailingListsDisplay.Busy && HasRealAccounts &&
        IsMailWorkspaceVisible && IsInboxMailLayoutVisible &&
        queryService is IMailQueryWindowService &&
        selectedAccount is { IsUnified: false, AccountIncarnationId: { Length: > 0 } };
    public bool IsMailSubscriptionsOpen => ObservedMailingListsDisplay.Open;
    public bool IsObservedMailingListsOpen => ObservedMailingListsDisplay is { Open: true, SavedMode: false, FutureRouting: null };
    public bool IsObservedMailingListsBusy => ObservedMailingListsDisplay.Busy;
    public bool CanRefreshObservedMailingLists => MayReadObservedMailingLists &&
        ObservedMailingListsDisplay is { Open: true, Busy: false, SavedMode: false, FutureRouting: null };
    public bool CanSortObservedMailingLists => CanRefreshObservedMailingLists;
    public bool CanOpenObservedMailingListSource => CanSortObservedMailingLists &&
        ObservedMailingListsDisplay.Selected?.Sources.Any(source =>
            !string.IsNullOrWhiteSpace(source.LocalIncarnationToken)) == true;
    public bool CanExpandObservedMailingLists => CanRefreshObservedMailingLists &&
        ObservedMailingListsDisplay.Snapshot is { HasMoreSavedMessages: true } snapshot &&
        snapshot.RequestedDepth < SqliteLocalMailStore.MaximumMailWindowRawDepth;
    public IReadOnlyList<ObservedMailingList> ObservedMailingListRows => ObservedMailingListsDisplay.Rows;
    public bool HasSelectedObservedMailingList => ObservedMailingListsDisplay.Selected is not null;
    public string ObservedMailingListsAccountLabel => ObservedMailingListsDisplay.Input?.Account.Account?.Address ?? string.Empty;
    public string ObservedMailingListsEvidenceNote => ShellLocalization["mail.observed-lists.evidence-note"].Text;
    public string ObservedMailingListsStatus => ObservedMailingListsDisplay.StatusKey is { Length: > 0 } key
        ? ShellLocalization[key].Text : string.Empty;
    public string ObservedMailingListsCoverage => ObservedMailingListsDisplay.Snapshot is { } snapshot
        ? ShellLocalization.FormatValues(snapshot.HasMoreSavedMessages
                ? "mail.observed-lists.partial-coverage" : "mail.observed-lists.coverage",
            [snapshot.MessagesChecked, snapshot.TotalSavedMessages, snapshot.UnknownEvidenceCount]).Text
        : string.Empty;
    public string ObservedMailingListDetail => ObservedMailingListsDisplay.Selected is { } row
        ? ShellLocalization.FormatValues("mail.observed-lists.detail", [row.MessageCount, row.UnreadCount,
            row.ReadCount, row.FolderIds.Count, row.UnknownDateCount,
            row.ReceivedInLast30Days, row.ReceivedInLast90Days]).Text : string.Empty;

    public IReadOnlyList<ObservedMailingListsSortChoice> ObservedMailingListsSortChoices =>
        Enum.GetValues<ObservedMailingListsSort>().Select(kind =>
            new ObservedMailingListsSortChoice(kind, ShellLocalization[ObservedMailingListsSortKey(kind)].Text)).ToArray();

    public ObservedMailingListsSortChoice? SelectedObservedMailingListsSortChoice
    {
        get => new(ObservedMailingListsDisplay.Sort,
            ShellLocalization[ObservedMailingListsSortKey(ObservedMailingListsDisplay.Sort)].Text);
        set
        {
            if (value is null || !CanSortObservedMailingLists || !Enum.IsDefined(value.Kind)) return;
            ChangeObservedMailingListsPresentation(state => state with
            {
                Sort = value.Kind,
                Rows = state.Snapshot?.Sort(value.Kind) ?? Array.Empty<ObservedMailingList>()
            });
        }
    }

    public ObservedMailingList? SelectedObservedMailingList
    {
        get => ObservedMailingListsDisplay.Selected;
        set
        {
            if (!CanSortObservedMailingLists || value is not null &&
                !ObservedMailingListRows.Any(row => ReferenceEquals(row, value))) return;
            ChangeObservedMailingListsPresentation(state => state with { Selected = value });
        }
    }

    private static string ObservedMailingListsSortKey(ObservedMailingListsSort kind) => kind switch
    {
        ObservedMailingListsSort.MostMessages => "mail.observed-lists.sort-most-messages",
        ObservedMailingListsSort.LeastRead => "mail.observed-lists.sort-least-read",
        ObservedMailingListsSort.MostRecent => "mail.observed-lists.sort-most-recent",
        ObservedMailingListsSort.Name => "mail.observed-lists.sort-name",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private bool PublishObservedMailingLists(object stamp, ObservedMailingListsPresentation next,
        Func<bool> current)
    {
        void Changed(string name)
        {
            OnPropertyChanged(name);
            if (!current()) return;
            if (name == nameof(CanRefreshObservedMailingLists))
                RefreshObservedMailingListsCommand.NotifyCanExecuteChanged();
            if (!current()) return;
            if (name == nameof(CanExpandObservedMailingLists))
                ExpandObservedMailingListsCommand.NotifyCanExecuteChanged();
            if (!current()) return;
            if (name == nameof(CanOpenObservedMailingListSource))
                OpenObservedMailingListSourceCommand.NotifyCanExecuteChanged();
            if (!current()) return;
            NotifyMailSubscriptionCommandForProperty(name);
        }
        return observedMailingListsPublication.TryPublish(this, stamp, _ => next,
            ObservedMailingListsProperties, current,
            static (left, right) => ReferenceEquals(left, right), OnPropertyChanging, Changed)
            is ObservablePublicationResult.Committed or ObservablePublicationResult.Unchanged;
    }

    private void ChangeObservedMailingListsPresentation(
        Func<ObservedMailingListsPresentation, ObservedMailingListsPresentation> prepare)
    {
        var prior = ObservedMailingListsDisplay;
        if (prior.Input is not { } input || !MayReadObservedMailingLists ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return;
        _ = PublishObservedMailingLists(stamp, prepare(prior) with { Stamp = stamp },
            () => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
                observedMailingListsPublication.IsCurrent(this, stamp));
    }

    [RelayCommand(CanExecute = nameof(CanOpenObservedMailingLists), FlowExceptionsToTaskScheduler = true)]
    private Task OpenObservedMailingLists() => StartObservedMailingListsRead(ObservedMailingListsDepthStep);

    [RelayCommand(CanExecute = nameof(CanRefreshObservedMailingLists), FlowExceptionsToTaskScheduler = true)]
    private Task RefreshObservedMailingLists() => StartObservedMailingListsRead(
        ObservedMailingListsDisplay.Snapshot?.RequestedDepth ?? ObservedMailingListsDepthStep);

    [RelayCommand(CanExecute = nameof(CanExpandObservedMailingLists), FlowExceptionsToTaskScheduler = true)]
    private Task ExpandObservedMailingLists() => !CanExpandObservedMailingLists ? Task.CompletedTask :
        StartObservedMailingListsRead(Math.Min(SqliteLocalMailStore.MaximumMailWindowRawDepth,
            ObservedMailingListsDisplay.Snapshot!.RequestedDepth + ObservedMailingListsDepthStep));

    [RelayCommand]
    private void CloseObservedMailingLists()
    {
        if (!MayReadObservedMailingLists ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return;
        observedMailingListsReads.RevokeCurrent();
        _ = PublishObservedMailingLists(stamp, ObservedMailingListsPresentation.Empty,
            () => MayReadObservedMailingLists && observedMailingListsPublication.IsCurrent(this, stamp));
    }

    private Task StartObservedMailingListsRead(int depth)
    {
        if (!CanOpenObservedMailingLists || selectedAccount is not { } account ||
            account.AccountIncarnationId is not { Length: > 0 } incarnation ||
            queryService is not IMailQueryWindowService windowService) return Task.CompletedTask;
        var input = new ObservedMailingListsInput(CaptureSelectedAccountFlight(), account.Id,
            incarnation, CaptureCommunicationNavigationInputIntents(), mailWorkspaceSession.ViewGeneration,
            Localization: ShellLocalization);
        var sort = ObservedMailingListsDisplay.Sort;
        if (!observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        bool Current() => !Volatile.Read(ref observedMailingListsClosed) &&
            OwnsObservedMailingListsInput(input) && observedMailingListsPublication.IsCurrent(this, stamp);
        var preparing = new ObservedMailingListsPresentation(true, true,
            "mail.observed-lists.loading", stamp, input, null, sort,
            Array.Empty<ObservedMailingList>(), null);
        if (!PublishObservedMailingLists(stamp, preparing, () => MayReadObservedMailingLists && Current()) ||
            !Current()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool Owns() => flight.IsCurrent && !flight.Token.IsCancellationRequested && Current();
            try
            {
                if (!Owns()) return;
                var query = new MailSearchQuery(string.Empty, [input.AccountId],
                    null, null, null, null, false, false)
                { ExpectedAccountIncarnationId = input.Incarnation };
                var request = new MailQueryWindowRequest(new SearchMailQueryWindowScope(query)
                { InboxMode = InboxPresentationMode.Classic }, depth);
                MailSubscriptionCatalogueObservation? catalogue = null;
                if (localStore is IMailSubscriptionCatalogueStore catalogueStore)
                    catalogue = await ReadSavedMailSubscriptionsAfterMutationAsync(catalogueStore, 0, flight.Token,
                        new(input.AccountId, input.Incarnation), 1).ConfigureAwait(false);
                if (!Owns()) return;
                var window = await windowService.ReadMailWindowAsync(request, flight.Token).ConfigureAwait(false);
                flight.Token.ThrowIfCancellationRequested();
                if (!Owns()) return;
                var snapshot = ObservedMailingListsSnapshot.Capture(input.AccountId,
                    input.Incarnation, depth, window, DateTimeOffset.UtcNow);
                var ready = preparing with { Busy = false, Snapshot = snapshot, Rows = snapshot.Sort(sort),
                    CatalogueEpoch = catalogue?.DatabaseEpoch,
                    StatusKey = snapshot.Lists.Count == 0 ? "mail.observed-lists.empty" : "mail.observed-lists.ready" };
                _ = await PublishMailContentRefreshProjectionAsync(() => Owns() &&
                    PublishObservedMailingLists(stamp, ready, Owns), flight.Token,
                    retainCompletionFailure: error => Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, error, null)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flight.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try
                {
                    _ = await PublishMailContentRefreshProjectionAsync(() => Owns() &&
                        PublishObservedMailingLists(stamp, preparing with { Busy = false,
                            StatusKey = "mail.observed-lists.held" }, Owns), CancellationToken.None,
                        retainCompletionFailure: failure => Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, failure, null)).ConfigureAwait(false);
                }
                finally { ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (Current()) _ = PublishObservedMailingLists(stamp, preparing with { Busy = false,
            StatusKey = "mail.observed-lists.held" }, () => MayReadObservedMailingLists && Current());
        return Task.CompletedTask;
    }

    public bool CanOpenMailSubscriptions => MayReadObservedMailingLists &&
        !ObservedMailingListsDisplay.Busy && localStore is IMailSubscriptionCatalogueStore &&
        IsMailWorkspaceVisible && IsInboxSection;
    public bool IsSavedMailSubscriptionsOpen => ObservedMailingListsDisplay is { Open: true, SavedMode: true, FutureRouting: null };
    public bool CanRefreshMailSubscriptions => MayReadObservedMailingLists &&
        ObservedMailingListsDisplay is { Open: true, Busy: false, SavedMode: true, FutureRouting: null };
    public bool CanKeepObservedMailingList => CanSortObservedMailingLists &&
        localStore is IMailSubscriptionCatalogueStore &&
        LocalArchiveGeneration.IsCanonical(ObservedMailingListsDisplay.CatalogueEpoch) &&
        ObservedMailingListsDisplay.Selected?.Sources.Any(source =>
            LocalArchiveGeneration.IsCanonical(source.LocalIncarnationToken)) == true;
    public IReadOnlyList<MailSubscriptionEntrySnapshot> SavedMailSubscriptionRows =>
        ObservedMailingListsDisplay.Catalogue?.Page.Items ?? Array.Empty<MailSubscriptionEntrySnapshot>();
    public bool HasSelectedSavedMailSubscription => ObservedMailingListsDisplay.SelectedSaved is not null;
    private bool HasCurrentSavedMailSubscriptionObservation => ObservedMailingListsDisplay.Catalogue is { } saved &&
        string.Equals(saved.DatabaseEpoch, ObservedMailingListsDisplay.CatalogueEpoch, StringComparison.Ordinal);
    public bool CanOpenSavedMailSubscriptionSource => CanRefreshMailSubscriptions && HasCurrentSavedMailSubscriptionObservation &&
        ObservedMailingListsDisplay.SelectedSaved is { AccountCurrent: true, SourceOriginMatchesCurrentDatabase: true };
    public bool CanForgetSavedMailSubscription => CanRefreshMailSubscriptions && HasCurrentSavedMailSubscriptionObservation && HasSelectedSavedMailSubscription;
    public bool IsSavedMailSubscriptionForgetConfirmationOpen => CanRefreshMailSubscriptions &&
        ObservedMailingListsDisplay.ForgetConfirmation is not null;
    public bool CanConfirmForgetSavedMailSubscription => CanForgetSavedMailSubscription &&
        ObservedMailingListsDisplay.ForgetConfirmation == ObservedMailingListsDisplay.SelectedSaved?.Version;
    public bool CanReadPreviousMailSubscriptionPage => CanRefreshMailSubscriptions &&
        ObservedMailingListsDisplay.Catalogue?.Page.Offset > 0;
    public bool CanReadNextMailSubscriptionPage => CanRefreshMailSubscriptions &&
        ObservedMailingListsDisplay.Catalogue?.Page is { HasMore: true, Offset: <= int.MaxValue - MailSubscriptionPageSize };
    public string SavedMailSubscriptionCoverage => ObservedMailingListsDisplay.Catalogue?.Page is { } page
        ? page.Items.Count == 0
            ? ShellLocalization.FormatValues(IsSavedMailSubscriptionMatchingChoicesOpen
                ? "mail.subscriptions.matching-empty-page" : "mail.subscriptions.catalogue-empty-page", [page.Total]).Text
            : ShellLocalization.FormatValues("mail.subscriptions.coverage",
                [(long)page.Offset + 1, (long)page.Offset + page.Items.Count, page.Total]).Text
        : string.Empty;
    public bool IsSavedMailSubscriptionMatchingChoicesOpen => ObservedMailingListsDisplay.MatchingChoicesQuery is not null;
    public bool CanReviewMatchingMailSubscriptions => CanForgetSavedMailSubscription &&
        ObservedMailingListIdentity.IsSupported(ObservedMailingListsDisplay.SelectedSaved?.Entry.ListId);
    public bool CanShowAllMailSubscriptions => CanRefreshMailSubscriptions && IsSavedMailSubscriptionMatchingChoicesOpen;
    private MailSubscriptionMatchingChoicesSummary? SavedMailSubscriptionMatchingChoices =>
        ObservedMailingListsDisplay.Catalogue?.MatchingChoices;
    public bool HasMultipleSavedMailSubscriptionChoices => SavedMailSubscriptionMatchingChoices?.Total > 1;
    public string SavedMailSubscriptionMatchingTitle => SavedMailSubscriptionMatchingChoices is { } value
        ? ShellLocalization.Format("mail.subscriptions.matching-scope", [value.ListId, value.AccountId]).Text : string.Empty;
    public string SavedMailSubscriptionMatchingSummary => SavedMailSubscriptionMatchingChoices is { } value
        ? ShellLocalization.FormatValues("mail.subscriptions.matching-summary", [value.Total, value.ObservedAtUtc]).Text : string.Empty;
    public string SavedMailSubscriptionMatchingWarning
    {
        get
        {
            if (SavedMailSubscriptionMatchingChoices is not { Total: > 1 } value) return string.Empty;
            var text = ShellLocalization["mail.subscriptions.matching-multiple"].Text;
            if (value.HasDifferentTrackingChoices) text += "\n" + ShellLocalization["mail.subscriptions.matching-disagreement"].Text;
            if (value.HasMixedUserMarkProvenance) text += "\n" + ShellLocalization["mail.subscriptions.matching-provenance"].Text;
            return text;
        }
    }
    public string SavedMailSubscriptionDetail => ObservedMailingListsDisplay.SelectedSaved is { } row
        ? ShellLocalization.FormatValues(row.AccountCurrent && row.SourceOriginMatchesCurrentDatabase
                ? "mail.subscriptions.detail" : "mail.subscriptions.history-detail",
            [row.Entry.AccountId, row.Entry.SavedAtUtc, row.Entry.ObservedAtUtc]).Text : string.Empty;

    public MailSubscriptionEntrySnapshot? SelectedSavedMailSubscription
    {
        get => ObservedMailingListsDisplay.SelectedSaved;
        set
        {
            if (!CanRefreshMailSubscriptions || value is not null &&
                !SavedMailSubscriptionRows.Any(row => ReferenceEquals(row, value))) return;
            ChangeObservedMailingListsPresentation(state => state with
                { SelectedSaved = value, UserMarkDraft = value?.Entry.UserTrackingState, ForgetConfirmation = null,
                    LocalMetrics = null, LocalMetricsVersion = null, LocalMetricsLocalization = null });
        }
    }

    private MailSubscriptionLocalMetricsObservation? SavedMailSubscriptionLocalMetricsDisplay
    {
        get
        {
            var state = ObservedMailingListsDisplay;
            return state.SavedMode && state.LocalMetricsVersion == state.SelectedSaved?.Version &&
                ReferenceEquals(state.LocalMetricsLocalization, ShellLocalization) ? state.LocalMetrics : null;
        }
    }
    public bool CanReadSavedMailSubscriptionLocalMetrics => CanForgetSavedMailSubscription &&
        ObservedMailingListIdentity.IsSupported(ObservedMailingListsDisplay.SelectedSaved?.Entry.ListId);
    public bool CanReadPreviousMailSubscriptionFolderPage => CanReadSavedMailSubscriptionLocalMetrics &&
        SavedMailSubscriptionLocalMetricsDisplay?.Folders?.Offset > 0;
    public bool CanReadNextMailSubscriptionFolderPage => CanReadSavedMailSubscriptionLocalMetrics &&
        SavedMailSubscriptionLocalMetricsDisplay?.Folders is { HasMore: true,
            Offset: <= int.MaxValue - MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize };
    public bool HasSavedMailSubscriptionLocalMetrics => SavedMailSubscriptionLocalMetricsDisplay is
        { Disposition: MailSubscriptionLocalMetricsDisposition.CompleteLocalSnapshot, Metrics: not null, Folders: not null };
    public string SavedMailSubscriptionLocalMetricsStatus
    {
        get
        {
            var state = ObservedMailingListsDisplay;
            if (state.SelectedSaved is { } selected && !ObservedMailingListIdentity.IsSupported(selected.Entry.ListId))
                return ShellLocalization["mail.subscriptions.metrics-identity-unavailable"].Text;
            if (state.LocalMetricsVersion is null || !ReferenceEquals(state.LocalMetricsLocalization, ShellLocalization)) return string.Empty;
            var key = state.Busy ? "mail.subscriptions.metrics-loading" : SavedMailSubscriptionLocalMetricsDisplay?.Disposition switch
            {
                MailSubscriptionLocalMetricsDisposition.CompleteLocalSnapshot => "mail.subscriptions.metrics-ready",
                MailSubscriptionLocalMetricsDisposition.OriginalChanged => "mail.subscriptions.metrics-changed",
                MailSubscriptionLocalMetricsDisposition.AccountScopeUnavailable => "mail.subscriptions.metrics-account-unavailable",
                MailSubscriptionLocalMetricsDisposition.HistoricalScope => "mail.subscriptions.metrics-historical",
                MailSubscriptionLocalMetricsDisposition.ListIdentityUnavailable => "mail.subscriptions.metrics-identity-unavailable",
                _ => "mail.subscriptions.metrics-held"
            };
            return ShellLocalization[key].Text;
        }
    }
    public string SavedMailSubscriptionLocalMetricsSummary => SavedMailSubscriptionLocalMetricsDisplay?.Metrics is { } value
        ? ShellLocalization.FormatValues(value.ReadRatio is null ? "mail.subscriptions.metrics-summary-no-read" : "mail.subscriptions.metrics-summary",
            [value.Total, value.Unread, value.Read, value.KnownReadState]).Text : string.Empty;
    public string SavedMailSubscriptionLocalMetricsDates => SavedMailSubscriptionLocalMetricsDisplay?.Metrics is { } value
        ? ShellLocalization.Format("mail.subscriptions.metrics-dates", [LocalMetricDate(value.OldestKnownReceivedAt),
            LocalMetricDate(value.NewestKnownReceivedAt)]).Text : string.Empty;
    private string LocalMetricDate(DateTimeOffset? value) => value is { } date
        ? ShellLocalization.FormatValues("mail.subscriptions.metrics-date", [date]).Text
        : ShellLocalization["mail.subscriptions.metrics-date-unknown"].Text;
    public string SavedMailSubscriptionLocalMetricsWindow => SavedMailSubscriptionLocalMetricsDisplay?.Metrics is { } value
        ? ShellLocalization.FormatValues("mail.subscriptions.metrics-windows", [value.Received30Days, value.Received90Days]).Text : string.Empty;
    public string SavedMailSubscriptionLocalMetricsUnknowns => SavedMailSubscriptionLocalMetricsDisplay?.Metrics is { } value
        ? ShellLocalization.FormatValues("mail.subscriptions.metrics-unknowns",
            [value.UnknownReadState, value.UnknownDate, value.FutureDate, value.UnresolvedFolderMessages]).Text : string.Empty;
    public string SavedMailSubscriptionLocalMetricsCoverage => SavedMailSubscriptionLocalMetricsDisplay is { Metrics: { } value } observed
        ? ShellLocalization.FormatValues(value.AccountEnabled ? "mail.subscriptions.metrics-coverage" : "mail.subscriptions.metrics-disabled-coverage",
            [observed.ObservedAtUtc, value.SavedAccountMessages, value.AccountUnknownListEvidenceMessages]).Text : string.Empty;
    public string SavedMailSubscriptionLocalFolderCoverage => SavedMailSubscriptionLocalMetricsDisplay?.Folders is { } page
        ? page.Items.Count == 0
            ? ShellLocalization.FormatValues("mail.subscriptions.metrics-folder-empty-page", [page.Total]).Text
            : ShellLocalization.FormatValues("mail.subscriptions.metrics-folder-coverage",
                [(long)page.Offset + 1, (long)page.Offset + page.Items.Count, page.Total]).Text
        : string.Empty;
    public IReadOnlyList<MailSubscriptionLocalFolderPresentation> SavedMailSubscriptionLocalFolderRows =>
        SavedMailSubscriptionLocalMetricsDisplay?.Folders?.Items.Select(row => new MailSubscriptionLocalFolderPresentation(
            row.DisplayName is { Length: > 0 } name ? row.NameElided
                ? ShellLocalization.Format("mail.subscriptions.metrics-folder-elided", [name]).Text : name
                : ShellLocalization["mail.subscriptions.metrics-folder-unknown"].Text,
            row.FolderId, ShellLocalization.FormatValues("mail.subscriptions.metrics-folder-counts",
                [row.Total, row.Unread, row.Read, row.UnknownReadState]).Text)).ToArray()
        ?? Array.Empty<MailSubscriptionLocalFolderPresentation>();

    [RelayCommand(CanExecute = nameof(CanReadSavedMailSubscriptionLocalMetrics), FlowExceptionsToTaskScheduler = true)]
    private Task ReadSavedMailSubscriptionLocalMetrics() => StartSavedMailSubscriptionLocalMetricsRead(0);
    [RelayCommand(CanExecute = nameof(CanReadPreviousMailSubscriptionFolderPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadPreviousMailSubscriptionFolderPage() => !CanReadPreviousMailSubscriptionFolderPage ? Task.CompletedTask :
        StartSavedMailSubscriptionLocalMetricsRead(Math.Max(0, SavedMailSubscriptionLocalMetricsDisplay!.Folders!.Offset -
            MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize));
    [RelayCommand(CanExecute = nameof(CanReadNextMailSubscriptionFolderPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadNextMailSubscriptionFolderPage() => !CanReadNextMailSubscriptionFolderPage ? Task.CompletedTask :
        StartSavedMailSubscriptionLocalMetricsRead(checked(SavedMailSubscriptionLocalMetricsDisplay!.Folders!.Offset +
            MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize));

    private Task StartSavedMailSubscriptionLocalMetricsRead(int offset)
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanReadSavedMailSubscriptionLocalMetrics || offset < 0 || prior.Input is not { } input ||
            prior.SelectedSaved is not { } selected || localStore is not IMailSubscriptionCatalogueStore store ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        var expected = selected.Version; var language = ShellLocalization;
        bool Current() => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            ReferenceEquals(language, ShellLocalization) && observedMailingListsPublication.IsCurrent(this, stamp);
        var preparing = prior with { Stamp = stamp, Busy = true, LocalMetrics = null,
            LocalMetricsVersion = expected, LocalMetricsLocalization = language, ForgetConfirmation = null,
            StatusKey = "mail.subscriptions.metrics-loading" };
        if (!PublishObservedMailingLists(stamp, preparing, Current) || !Current()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool Owns() => flight.IsCurrent && !flight.Token.IsCancellationRequested && Current();
            try
            {
                if (!Owns()) return;
                await JoinPriorMailSubscriptionMutationAsync().ConfigureAwait(false);
                if (!Owns()) return;
                var metrics = await store.ReadMailSubscriptionLocalMetricsAsync(expected,
                    new PageRequest(offset, MailSubscriptionLocalMetricsLimits.MaximumFolderPageSize), flight.Token).ConfigureAwait(false);
                // Replace totals and this folder page together. A later page is
                // a fresh observation, never a stitched approval/message cohort.
                await PublishMailSubscriptionProjectionAsync(stamp, preparing with
                    { Busy = false, LocalMetrics = metrics, StatusKey = "mail.subscriptions.ready" }, Owns, flight.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flight.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try { await PublishMailSubscriptionProjectionAsync(stamp, preparing with
                    { Busy = false, LocalMetrics = null, StatusKey = "mail.subscriptions.metrics-held" }, Owns,
                    CancellationToken.None).ConfigureAwait(false); }
                finally { ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (Current()) _ = PublishObservedMailingLists(stamp, preparing with
            { Busy = false, StatusKey = "mail.subscriptions.metrics-held" }, Current);
        return Task.CompletedTask;
    }

    // The existing language assignment has committed before this call. Revoke
    // only the retained old metrics view; an equal/new request from callbacks
    // must not be overwritten or mistaken for the old captured language.
    private bool NotifyMailSubscriptionLocalMetricsLocalization(Func<bool> owns)
    {
        bool Held() { MarkAppearanceNotificationDebt(LanguageNotificationDebt); return false; }
        if (!owns()) return Held();
        if (observedMailingListsPublication is null) return owns();
        var original = observedMailingListsPublication.Read();
        if (original.Value is { Open: true, LocalMetricsLocalization: { } old, Input: { } input } state &&
            !ReferenceEquals(old, ShellLocalization))
        {
            observedMailingListsReads.RevokeCurrent();
            if (!owns()) return Held();
            if (!observedMailingListsPublication.IsCurrentValue(this, original) || !OwnsObservedMailingListsInput(input)) return owns();
            if (observedMailingListsPublication.TryBegin(this, out var stamp) && stamp is not null)
            {
                bool Current() => owns() && OwnsObservedMailingListsInput(input) &&
                    observedMailingListsPublication.IsCurrent(this, stamp);
                if (!PublishObservedMailingLists(stamp, state with { Stamp = stamp, Busy = false,
                    LocalMetrics = null, LocalMetricsVersion = null, LocalMetricsLocalization = null,
                    StatusKey = "mail.subscriptions.ready" }, Current)) return Held();
            }
            else return Held();
        }
        if (!owns()) return Held();
        return true;
    }

    private enum MailSubscriptionMutationPurpose { Keep, Forget, UserMark, ClearMark }
    public IReadOnlyList<MailSubscriptionTrackingChoice> MailSubscriptionUserMarkChoices =>
        Enum.GetValues<MailSubscriptionTrackingState>().Select(value => new MailSubscriptionTrackingChoice(value,
            ShellLocalization[MailSubscriptionUserMarkPresentation.StateKey(value)].Text)).ToArray();
    public IReadOnlyList<MailSubscriptionTrackingChoice> MailSubscriptionStateFilterChoices =>
        new[] { new MailSubscriptionTrackingChoice(null, ShellLocalization["mail.subscriptions.state.all"].Text) }
            .Concat(MailSubscriptionUserMarkChoices).ToArray();
    public MailSubscriptionTrackingChoice? SelectedMailSubscriptionUserMarkChoice
    {
        get => ObservedMailingListsDisplay.UserMarkDraft is { } state
            ? new(state, ShellLocalization[MailSubscriptionUserMarkPresentation.StateKey(state)].Text) : null;
        set
        {
            if (!CanForgetSavedMailSubscription || value?.State is not { } state || !Enum.IsDefined(state)) return;
            ChangeObservedMailingListsPresentation(current => current with { UserMarkDraft = state });
        }
    }
    public bool CanApplyMailSubscriptionStateFilter => CanRefreshMailSubscriptions;
    public bool CanSetMailSubscriptionUserMark => CanForgetSavedMailSubscription &&
        ObservedMailingListsDisplay.UserMarkDraft is not null;
    public bool CanClearMailSubscriptionUserMark => CanForgetSavedMailSubscription &&
        ObservedMailingListsDisplay.SelectedSaved?.Entry.UserMark is not null;
    public string SavedMailSubscriptionFilterCaption => ShellLocalization[
        IsSavedMailSubscriptionMatchingChoicesOpen ? "mail.subscriptions.matching-all-states" :
        ObservedMailingListsDisplay.UserTrackingStateFilter is { } state
            ? MailSubscriptionUserMarkPresentation.StateKey(state) : "mail.subscriptions.state.all"].Text;
    public string SavedMailSubscriptionUserMarkDetail => ObservedMailingListsDisplay.SelectedSaved is { } row
        ? MailSubscriptionUserMarkPresentation.StateText(row, ShellLocalization) + " · " +
            MailSubscriptionUserMarkPresentation.ProvenanceText(row, ShellLocalization) + "\n" +
            ShellLocalization.Format("mail.subscriptions.user-mark-scope", [row.Entry.UserMark?.AccountId ?? row.Entry.AccountId,
                row.Entry.ListId]).Text : string.Empty;

    [RelayCommand(CanExecute = nameof(CanApplyMailSubscriptionStateFilter), FlowExceptionsToTaskScheduler = true)]
    private Task ApplyMailSubscriptionStateFilter(MailSubscriptionTrackingChoice? choice)
    {
        if (!CanRefreshMailSubscriptions || choice is null || choice.State is { } state && !Enum.IsDefined(state))
            return Task.CompletedTask;
        return StartSavedMailSubscriptionsRead(0, choice.State, keepFilter: false, keepMatches: false);
    }
    [RelayCommand(CanExecute = nameof(CanSetMailSubscriptionUserMark), FlowExceptionsToTaskScheduler = true)]
    private Task SetMailSubscriptionUserMark()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanSetMailSubscriptionUserMark || prior.SelectedSaved is not { } row || prior.UserMarkDraft is not { } state)
            return Task.CompletedTask;
        var request = new MailSubscriptionUserMarkRequest(row.Version, state);
        return StartMailSubscriptionMutation(prior, store => store.SetMailSubscriptionUserMarkAsync(request, CancellationToken.None),
            MailSubscriptionMutationPurpose.UserMark);
    }
    [RelayCommand(CanExecute = nameof(CanClearMailSubscriptionUserMark), FlowExceptionsToTaskScheduler = true)]
    private Task ClearMailSubscriptionUserMark()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanClearMailSubscriptionUserMark || prior.SelectedSaved is not { } row) return Task.CompletedTask;
        var request = new MailSubscriptionUserMarkRequest(row.Version, null);
        return StartMailSubscriptionMutation(prior, store => store.SetMailSubscriptionUserMarkAsync(request, CancellationToken.None),
            MailSubscriptionMutationPurpose.ClearMark);
    }
    private static string MailSubscriptionAcknowledgedKey(MailSubscriptionMutationPurpose purpose) => purpose switch
    {
        MailSubscriptionMutationPurpose.Forget => "mail.subscriptions.forgotten",
        MailSubscriptionMutationPurpose.UserMark => "mail.subscriptions.mark-saved",
        MailSubscriptionMutationPurpose.ClearMark => "mail.subscriptions.mark-cleared",
        _ => "mail.subscriptions.saved"
    };
    private static string MailSubscriptionUnchangedKey(MailSubscriptionMutationPurpose purpose) =>
        purpose == MailSubscriptionMutationPurpose.ClearMark ? "mail.subscriptions.already-clear" : "mail.subscriptions.already-marked";

    private void NotifyMailSubscriptionCommandForProperty(string name)
    {
        // One property notification owns one command callback. The surrounding
        // original publication rechecks its exact stamp before the next alias.
        switch (name)
        {
            case nameof(CanEditExistingListMove): CancelExistingListMoveReviewCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanOpenExistingListMove): OpenExistingListMoveCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewExistingListMove): ReviewExistingListMoveCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanQuickReviewExistingListMove): QuickReviewExistingListMoveCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmExistingListMove): ConfirmExistingListMoveCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewSubscriptionActions): ReviewSubscriptionActionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmSubscriptionActions): ConfirmSubscriptionActionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewLargeExistingList): ReviewLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmLargeExistingList): ConfirmLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanContinueLargeExistingList): ContinueLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanFinishLargeExistingListRecording): FinishLargeExistingListRecordingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanPauseLargeExistingList): PauseLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanCheckLargeExistingList): CheckLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadSavedLargeExistingLists): ReadSavedLargeExistingListsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadNextSavedLargeExistingLists): ReadNextSavedLargeExistingListsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanCheckSelectedLargeExistingList): CheckSelectedLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanInspectLargeExistingList): InspectLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanInspectNextLargeExistingListPage): InspectNextLargeExistingListPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanRequestStopLargeExistingList): RequestStopLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmStopLargeExistingList): ConfirmStopLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanCancelStopLargeExistingList): CancelStopLargeExistingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanManageFutureMailRouting): ManageFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfigureFutureMailRouting): ConfigureFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewFutureMailRouting): ReviewFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmFutureMailRouting): ConfirmFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanRefreshFutureMailRouting): RefreshFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadPreviousFutureMailRoutingPage): ReadPreviousFutureMailRoutingPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadNextFutureMailRoutingPage): ReadNextFutureMailRoutingPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReconcileFutureMailRouting): ReconcileFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanStopFutureMailRouting): RequestStopFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmStopFutureMailRouting): ConfirmStopFutureMailRoutingCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewFutureMailRoutingRecovery): ReviewFutureMailRoutingRecoveryCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReviewMatchingMailSubscriptions): ReviewMatchingMailSubscriptionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanShowAllMailSubscriptions): ShowAllMailSubscriptionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadSavedMailSubscriptionLocalMetrics): ReadSavedMailSubscriptionLocalMetricsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadPreviousMailSubscriptionFolderPage): ReadPreviousMailSubscriptionFolderPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadNextMailSubscriptionFolderPage): ReadNextMailSubscriptionFolderPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanOpenObservedMailingLists): OpenObservedMailingListsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanOpenMailSubscriptions): OpenMailSubscriptionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanRefreshMailSubscriptions): RefreshMailSubscriptionsCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanApplyMailSubscriptionStateFilter): ApplyMailSubscriptionStateFilterCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanSetMailSubscriptionUserMark): SetMailSubscriptionUserMarkCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanClearMailSubscriptionUserMark): ClearMailSubscriptionUserMarkCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanKeepObservedMailingList): KeepObservedMailingListCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanOpenSavedMailSubscriptionSource): OpenSavedMailSubscriptionSourceCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanForgetSavedMailSubscription): RequestForgetSavedMailSubscriptionCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanConfirmForgetSavedMailSubscription): ConfirmForgetSavedMailSubscriptionCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadPreviousMailSubscriptionPage): ReadPreviousMailSubscriptionPageCommand.NotifyCanExecuteChanged(); break;
            case nameof(CanReadNextMailSubscriptionPage): ReadNextMailSubscriptionPageCommand.NotifyCanExecuteChanged(); break;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenMailSubscriptions), FlowExceptionsToTaskScheduler = true)]
    private Task OpenMailSubscriptions() => StartSavedMailSubscriptionsRead(0, keepMatches: false);

    [RelayCommand(CanExecute = nameof(CanReviewMatchingMailSubscriptions), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewMatchingMailSubscriptions()
    {
        if (!CanReviewMatchingMailSubscriptions || ObservedMailingListsDisplay.SelectedSaved is not { } row)
            return Task.CompletedTask;
        var query = new MailSubscriptionCatalogueQuery(row.Entry.AccountId, row.Entry.AccountIncarnationId)
        { MatchingListId = row.Entry.ListId, ExpectedDatabaseEpoch = row.Version.DatabaseEpoch };
        return StartSavedMailSubscriptionsRead(0, keepFilter: false, requestedMatches: query, keepMatches: false);
    }

    [RelayCommand(CanExecute = nameof(CanShowAllMailSubscriptions), FlowExceptionsToTaskScheduler = true)]
    private Task ShowAllMailSubscriptions() => !CanShowAllMailSubscriptions ? Task.CompletedTask :
        StartSavedMailSubscriptionsRead(0, keepFilter: false, keepMatches: false);

    [RelayCommand(CanExecute = nameof(CanRefreshMailSubscriptions), FlowExceptionsToTaskScheduler = true)]
    private Task RefreshMailSubscriptions() => StartSavedMailSubscriptionsRead(
        ObservedMailingListsDisplay.Catalogue?.Page.Offset ?? 0);

    [RelayCommand(CanExecute = nameof(CanReadPreviousMailSubscriptionPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadPreviousMailSubscriptionPage() => !CanReadPreviousMailSubscriptionPage ? Task.CompletedTask :
        StartSavedMailSubscriptionsRead(Math.Max(0, ObservedMailingListsDisplay.Catalogue!.Page.Offset - MailSubscriptionPageSize));

    [RelayCommand(CanExecute = nameof(CanReadNextMailSubscriptionPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadNextMailSubscriptionPage() => !CanReadNextMailSubscriptionPage ? Task.CompletedTask :
        StartSavedMailSubscriptionsRead(checked(ObservedMailingListsDisplay.Catalogue!.Page.Offset + MailSubscriptionPageSize));

    private async Task JoinPriorMailSubscriptionMutationAsync()
    {
        // A route change may have revoked a write's UI while its original
        // transaction/physical cleanup was still settling. Join that real Task
        // before reading; its failure is still retained by the original owner.
        var prior = Volatile.Read(ref mailSubscriptionMutationTail);
        if (prior is not null)
        {
            try { await prior.ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        }
    }

    private async Task<MailSubscriptionCatalogueObservation> ReadSavedMailSubscriptionsAfterMutationAsync(
        IMailSubscriptionCatalogueStore store, int offset, CancellationToken token,
        MailSubscriptionCatalogueQuery? scope = null, int limit = MailSubscriptionPageSize)
    {
        await JoinPriorMailSubscriptionMutationAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await store.ReadMailSubscriptionsAsync(scope ?? new(),
            new PageRequest(offset, limit), token).ConfigureAwait(false);
    }

    private Task StartSavedMailSubscriptionsRead(int offset, MailSubscriptionTrackingState? requestedFilter = null,
        bool keepFilter = true, MailSubscriptionCatalogueQuery? requestedMatches = null, bool keepMatches = true,
        Action<object>? captureOwnedStamp = null)
    {
        if (!CanOpenMailSubscriptions || localStore is not IMailSubscriptionCatalogueStore store || offset < 0)
            return Task.CompletedTask;
        var matching = keepMatches ? ObservedMailingListsDisplay.MatchingChoicesQuery : requestedMatches;
        var filter = matching is not null ? null : keepFilter ? ObservedMailingListsDisplay.UserTrackingStateFilter : requestedFilter;
        var input = new ObservedMailingListsInput(CaptureSelectedAccountFlight(),
            selectedAccount?.Id ?? string.Empty, selectedAccount?.AccountIncarnationId ?? string.Empty,
            CaptureCommunicationNavigationInputIntents(), mailWorkspaceSession.ViewGeneration, false, ShellLocalization);
        if (!observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        captureOwnedStamp?.Invoke(stamp); // original once-only stamp, before presentation callbacks
        bool Current() => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            observedMailingListsPublication.IsCurrent(this, stamp);
        var preparing = ObservedMailingListsPresentation.Empty with
        {
            Open = true, Busy = true, SavedMode = true, Input = input, Stamp = stamp,
            MatchingChoicesQuery = matching, UserTrackingStateFilter = filter, StatusKey = "mail.subscriptions.loading"
        };
        if (!PublishObservedMailingLists(stamp, preparing, Current) || !Current()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool Owns() => flight.IsCurrent && !flight.Token.IsCancellationRequested &&
                OwnsObservedMailingListsInput(input) && observedMailingListsPublication.IsCurrent(this, stamp);
            try
            {
                if (!Owns()) return;
                var saved = await ReadSavedMailSubscriptionsAfterMutationAsync(store, offset, flight.Token,
                    matching ?? new MailSubscriptionCatalogueQuery { UserTrackingStateFilter = filter }).ConfigureAwait(false);
                var complete = saved.Disposition == MailSubscriptionCatalogueDisposition.CompleteSnapshot;
                var ready = preparing with { Busy = false, Catalogue = complete ? saved : null,
                    CatalogueEpoch = complete ? saved.DatabaseEpoch : null, MatchingChoicesQuery = complete ? matching : null,
                    StatusKey = !complete ? "mail.subscriptions.matching-changed" : matching is not null
                        ? saved.Page.Total == 0 ? "mail.subscriptions.matching-empty" : "mail.subscriptions.matching-ready"
                        : saved.Page.Total == 0 ? filter is null ? "mail.subscriptions.empty" : "mail.subscriptions.filter-empty" : "mail.subscriptions.ready" };
                await PublishMailSubscriptionProjectionAsync(stamp, ready, Owns, flight.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flight.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try { await PublishMailSubscriptionProjectionAsync(stamp, preparing with
                    { Busy = false, StatusKey = "mail.subscriptions.held" }, Owns, CancellationToken.None).ConfigureAwait(false); }
                finally { ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (Current()) _ = PublishObservedMailingLists(stamp, preparing with
            { Busy = false, StatusKey = "mail.subscriptions.held" }, Current);
        return Task.CompletedTask;
    }

    private Task<bool> PublishMailSubscriptionProjectionAsync(object stamp,
        ObservedMailingListsPresentation next, Func<bool> owns, CancellationToken token) =>
        PublishMailContentRefreshProjectionAsync(() => MayReadObservedMailingLists && owns() &&
            PublishObservedMailingLists(stamp, next, () => MayReadObservedMailingLists && owns()), token,
            retainCompletionFailure: error => Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, error, null));

    [RelayCommand(CanExecute = nameof(CanKeepObservedMailingList), FlowExceptionsToTaskScheduler = true)]
    private Task KeepObservedMailingList()
    {
        var prior = ObservedMailingListsDisplay;
        var source = prior.Selected?.Sources.FirstOrDefault(value => LocalArchiveGeneration.IsCanonical(value.LocalIncarnationToken));
        if (!CanKeepObservedMailingList || prior.Input is not { } input || prior.Selected is null ||
            prior.CatalogueEpoch is not { } epoch || source?.LocalIncarnationToken is not { } incarnation)
            return Task.CompletedTask;
        var request = new KeepMailSubscriptionRequest(epoch,
            new(input.AccountId, input.Incarnation, source.MessageId, incarnation), source.ObservedListId);
        return StartMailSubscriptionMutation(prior, store => store.KeepMailSubscriptionAsync(request, CancellationToken.None));
    }

    [RelayCommand(CanExecute = nameof(CanForgetSavedMailSubscription))]
    private void RequestForgetSavedMailSubscription()
    {
        if (!CanForgetSavedMailSubscription || ObservedMailingListsDisplay.SelectedSaved is not { } selected) return;
        ChangeObservedMailingListsPresentation(state => state with { ForgetConfirmation = selected.Version });
    }

    [RelayCommand]
    private void CancelForgetSavedMailSubscription()
    {
        if (!CanRefreshMailSubscriptions) return;
        ChangeObservedMailingListsPresentation(state => state with { ForgetConfirmation = null });
    }

    [RelayCommand(CanExecute = nameof(CanConfirmForgetSavedMailSubscription), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmForgetSavedMailSubscription()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanConfirmForgetSavedMailSubscription || prior.ForgetConfirmation is not { } expected) return Task.CompletedTask;
        return StartMailSubscriptionMutation(prior, store => store.ForgetMailSubscriptionAsync(expected, CancellationToken.None), MailSubscriptionMutationPurpose.Forget);
    }

    private Task StartMailSubscriptionMutation(ObservedMailingListsPresentation prior,
        Func<IMailSubscriptionCatalogueStore, Task<MailSubscriptionMutationResult>> actualMutation,
        MailSubscriptionMutationPurpose purpose = MailSubscriptionMutationPurpose.Keep)
    {
        if (!MayReadObservedMailingLists || prior.Busy || prior.Input is not { } input ||
            localStore is not IMailSubscriptionCatalogueStore store ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        bool Current() => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            observedMailingListsPublication.IsCurrent(this, stamp);
        var preparing = prior with { Busy = true, Stamp = stamp, ForgetConfirmation = null,
            LocalMetrics = null, LocalMetricsVersion = null, LocalMetricsLocalization = null,
            StatusKey = "mail.subscriptions.saving" };
        if (!PublishObservedMailingLists(stamp, preparing, Current) || !Current()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool Owns() => flight.IsCurrent && !flight.Token.IsCancellationRequested &&
                OwnsObservedMailingListsInput(input) && observedMailingListsPublication.IsCurrent(this, stamp);
            MailSubscriptionMutationResult? settled = null;
            try
            {
                if (!Owns()) return;
                await JoinPriorMailSubscriptionMutationAsync().ConfigureAwait(false);
                if (!Owns()) return;
                // Explicit intent is already captured and admitted. Revoking its
                // UI does not cancel/replay an uncertain committed write. The
                // original full producer/close joins its actual physical tail.
                var actual = actualMutation(store);
                Volatile.Write(ref mailSubscriptionMutationTail, actual);
                var result = await actual.ConfigureAwait(false);
                settled = result;
                var matching = purpose == MailSubscriptionMutationPurpose.Keep
                    ? result.MatchingChoicesQuery : prior.MatchingChoicesQuery;
                var filter = matching is null ? prior.UserTrackingStateFilter : null;
                var saved = await store.ReadMailSubscriptionsAsync(matching ?? new MailSubscriptionCatalogueQuery
                    { UserTrackingStateFilter = filter },
                    new PageRequest(0, MailSubscriptionPageSize), flight.Token).ConfigureAwait(false);
                var complete = saved.Disposition == MailSubscriptionCatalogueDisposition.CompleteSnapshot;
                var ready = preparing with { Busy = false, SavedMode = true, Snapshot = null,
                    Rows = Array.Empty<ObservedMailingList>(), Selected = null, Catalogue = complete ? saved : null,
                    CatalogueEpoch = complete ? saved.DatabaseEpoch : null,
                    MatchingChoicesQuery = complete ? matching : null, UserTrackingStateFilter = filter,
                    SelectedSaved = complete && result.Entry is { } entry
                        ? saved.Page.Items.FirstOrDefault(value => value.Version == entry.Version) : null,
                    UserMarkDraft = complete && result.Entry is { } marked && saved.Page.Items.Any(value => value.Version == marked.Version)
                        ? marked.Entry.UserTrackingState : null,
                    StatusKey = !complete
                        ? result.Disposition == MailSubscriptionMutationDisposition.Acknowledged
                            ? MailSubscriptionAcknowledgedKey(purpose) + "-refresh-held" : "mail.subscriptions.matching-changed"
                        : result.Disposition switch
                    {
                        MailSubscriptionMutationDisposition.Acknowledged => MailSubscriptionAcknowledgedKey(purpose),
                        MailSubscriptionMutationDisposition.AlreadyCurrent => MailSubscriptionUnchangedKey(purpose),
                        MailSubscriptionMutationDisposition.AlreadyTracked => "mail.subscriptions.already-kept",
                        MailSubscriptionMutationDisposition.MatchingChoicesRequireReview => "mail.subscriptions.matching-review",
                        MailSubscriptionMutationDisposition.OriginalChanged => "mail.subscriptions.changed",
                        MailSubscriptionMutationDisposition.SourceUnavailable => "mail.subscriptions.keep-source-held",
                        _ => throw new InvalidOperationException("Unknown saved-list result.")
                    } };
                await PublishMailSubscriptionProjectionAsync(stamp, ready, Owns, flight.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flight.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                var status = error switch
                {
                    MailSubscriptionAcknowledgedCleanupException => MailSubscriptionAcknowledgedKey(purpose) + "-cleanup-held",
                    MailSubscriptionCommitUncertainException => "mail.subscriptions.uncertain",
                    _ when settled?.Disposition == MailSubscriptionMutationDisposition.Acknowledged => MailSubscriptionAcknowledgedKey(purpose) + "-refresh-held",
                    _ when settled?.Disposition == MailSubscriptionMutationDisposition.AlreadyCurrent => MailSubscriptionUnchangedKey(purpose),
                    _ when settled?.Disposition == MailSubscriptionMutationDisposition.AlreadyTracked => "mail.subscriptions.already-kept",
                    _ when settled?.Disposition == MailSubscriptionMutationDisposition.MatchingChoicesRequireReview => "mail.subscriptions.matching-review",
                    _ => "mail.subscriptions.held"
                };
                try { await PublishMailSubscriptionProjectionAsync(stamp, preparing with
                    { Busy = false, StatusKey = status, CatalogueEpoch = null }, Owns, CancellationToken.None).ConfigureAwait(false); }
                finally { ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (Current()) _ = PublishObservedMailingLists(stamp, prior with { Stamp = stamp,
            StatusKey = "mail.subscriptions.held" }, Current);
        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanOpenObservedMailingListSource), FlowExceptionsToTaskScheduler = true)]
    private Task OpenObservedMailingListSource()
    {
        var prior = ObservedMailingListsDisplay;
        var source = prior.Selected?.Sources.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate.LocalIncarnationToken));
        if (!CanOpenObservedMailingListSource || prior.Input is not { } input ||
            prior.Selected is null || source?.LocalIncarnationToken is not { Length: > 0 } incarnation ||
            queryService is not IMailQueryWindowService windowService) return Task.CompletedTask;
        var claim = new MailSourceLifetimeClaim(input.AccountId, input.Incarnation, source.MessageId, incarnation);
        return StartMailingListSourceReturn(prior, input, async token =>
        {
            var query = new MailSearchQuery(string.Empty, [input.AccountId],
                null, null, null, null, false, false)
            { ExpectedAccountIncarnationId = input.Incarnation, IncludedMessageIds = [source.MessageId] };
            var fresh = await windowService.ReadMailWindowAsync(new MailQueryWindowRequest(
                new SearchMailQueryWindowScope(query) { InboxMode = InboxPresentationMode.Classic }, 1), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return fresh is { Status: MailQueryWindowStatus.CompletePrefix, Total: 1, RawRowsRead: 1,
                    HasMore: false, Items.Count: 1 } && fresh.Items[0] is { } current &&
                MatchesSourceMailSummary(current, claim) && current.MailingListEvidence is
                    { Source: InboxClassificationSource.VerifiedMimeListId } evidence &&
                string.Equals(evidence.ObservedListId, source.ObservedListId, StringComparison.Ordinal)
                    ? claim : null;
        });
    }

    [RelayCommand(CanExecute = nameof(CanOpenSavedMailSubscriptionSource), FlowExceptionsToTaskScheduler = true)]
    private Task OpenSavedMailSubscriptionSource()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanOpenSavedMailSubscriptionSource || prior.Input is not { } input ||
            prior.SelectedSaved is not { } selected || localStore is not IMailSubscriptionCatalogueStore store)
            return Task.CompletedTask;
        return StartMailingListSourceReturn(prior, input, async token =>
        {
            var observed = await store.ObserveMailSubscriptionSourceAsync(selected.Version, token).ConfigureAwait(false);
            return observed.Disposition == MailSubscriptionSourceDisposition.Available ? observed.Source : null;
        }, async (claim, token) =>
        {
            var fresh = await store.ObserveMailSubscriptionSourceAsync(selected.Version, token).ConfigureAwait(false);
            return fresh.Disposition == MailSubscriptionSourceDisposition.Available && fresh.Source == claim;
        });
    }

    // Both product views use this same original overview offer/navigation
    // owner. The optional saved-row observation adds no navigator or queue.
    private Task StartMailingListSourceReturn(ObservedMailingListsPresentation prior,
        ObservedMailingListsInput input,
        Func<CancellationToken, Task<MailSourceLifetimeClaim?>> observeSource,
        Func<MailSourceLifetimeClaim, CancellationToken, Task<bool>>? sourceStillCurrent = null)
    {
        if (!MayReadObservedMailingLists || !OwnsObservedMailingListsInput(input) ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        bool EntryCurrent() => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            observedMailingListsPublication.IsCurrent(this, stamp);
        var heldKey = prior.SavedMode ? "mail.subscriptions.source-held" : "mail.observed-lists.source-held";
        if (!PublishObservedMailingLists(stamp, prior with { Stamp = stamp, Busy = true,
            StatusKey = "mail.observed-lists.checking-source" }, EntryCurrent) || !EntryCurrent()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool OwnsOffer() => !disposed && !Volatile.Read(ref observedMailingListsClosed) &&
                !Volatile.Read(ref startupShutdownRequested) && flight.IsCurrent &&
                !flight.Token.IsCancellationRequested && observedMailingListsPublication.IsCurrent(this, stamp);
            bool OwnsOrigin() => OwnsOffer() && OwnsObservedMailingListsInput(input);
            async Task Held()
            {
                await PublishMailSubscriptionProjectionAsync(stamp, prior with { Stamp = stamp,
                    Busy = false, StatusKey = heldKey }, OwnsOrigin, CancellationToken.None).ConfigureAwait(false);
            }
            try
            {
                if (!OwnsOrigin()) return;
                var claim = await observeSource(flight.Token).ConfigureAwait(false);
                flight.Token.ThrowIfCancellationRequested();
                if (!OwnsOrigin()) return;
                if (claim is null) { await Held().ConfigureAwait(false); return; }
                Task<SourceMailNavigationCompletion>? navigation = null;
                await PublishMailContentRefreshProjectionAsync(() =>
                {
                    if (!MayReadObservedMailingLists || !OwnsOrigin() ||
                        !PublishObservedMailingLists(stamp, ObservedMailingListsPresentation.Empty,
                            () => MayReadObservedMailingLists && OwnsOrigin()) || !OwnsOrigin()) return false;
                    navigation = NavigateToVerifiedMailSourceAsync(claim, OwnsOrigin, OwnsOffer,
                        flight.Token, sourceStillCurrent is null ? null : token => sourceStillCurrent(claim, token));
                    return true;
                }, flight.Token, retainCompletionFailure: error =>
                    Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, error, null)).ConfigureAwait(false);
                // Join the original whole result, including its legitimate
                // account/folder/reader handoff after this overview has left.
                if (navigation is null) return;
                var completed = await navigation.ConfigureAwait(false);
                if (completed.Kind != SourceMailNavigationKind.Verified) await Held().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (flight.Token.IsCancellationRequested) { }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                try { await Held().ConfigureAwait(false); }
                finally { ExceptionDispatchInfo.Capture(error).Throw(); }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (EntryCurrent()) _ = PublishObservedMailingLists(stamp, prior with { Stamp = stamp,
            StatusKey = heldKey }, EntryCurrent);
        return Task.CompletedTask;
    }

    // Observe only after the original route/projection owner has completed its
    // own store, debt and restoration tail. A new UI callback can reenter, so
    // retain the current original account/route/view tuple between deliveries.
    // A new alias fault must not replace that original owner's first failure.
    private void ObserveObservedMailingListsContextAfterOriginalOwner()
    {
        if (observedMailingListsPublication is null || disposed ||
            statusPresentationActor is not { IsCurrentActor: true }) return;
        try
        {
            var original = observedMailingListsPublication.Read();
            if (original.Value is not { Open: true, Input: { } input } ||
                OwnsObservedMailingListsInput(input)) return;
            var account = CaptureSelectedAccountFlight();
            var navigation = CaptureCommunicationNavigationInputIntents();
            var view = mailWorkspaceSession.ViewGeneration;
            bool Current() => OwnsSelectedAccountFlight(account, requireActor: false) &&
                navigation == CaptureCommunicationNavigationInputIntents() &&
                view == mailWorkspaceSession.ViewGeneration;
            observedMailingListsReads.RevokeCurrent();
            if (!Current() || !observedMailingListsPublication.IsCurrentValue(this, original)) return;
            // Retire before borrowed aliases: a nested equal route sees Empty
            // instead of replaying this same retired view's notification stack.
            if (!observedMailingListsPublication.TryRetire(this, out _))
            {
                if (observedMailingListsPublication.FirstFailure is { } failure)
                    Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, failure, null);
                return;
            }
            NotifyObservedMailingListsContextChanged(Current);
        }
        catch (Exception error)
        {
            Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, error, null);
        }
    }

    // Called from the existing account/route/localization projection, without
    // replacing its original setter, publication or account-content owner.
    private void NotifyObservedMailingListsContextChanged(Func<bool>? current = null)
    {
        var account = CaptureSelectedAccountFlight();
        var navigation = CaptureCommunicationNavigationInputIntents();
        var view = mailWorkspaceSession.ViewGeneration;
        bool Current() => !disposed && statusPresentationActor is not { IsCurrentActor: false } &&
            OwnsSelectedAccountFlight(account, requireActor: false) &&
            navigation == CaptureCommunicationNavigationInputIntents() &&
            view == mailWorkspaceSession.ViewGeneration && current?.Invoke() != false;
        if (!Current()) return;
        var state = observedMailingListsPublication?.Read().Value;
        if (state is { Open: true, Input: { } input } && !OwnsObservedMailingListsInput(input))
            observedMailingListsReads.RevokeCurrent();
        foreach (var name in ObservedMailingListsProperties)
        {
            if (!Current()) return;
            OnPropertyChanged(name);
        }
        if (!Current()) return;
        OnPropertyChanged(nameof(ObservedMailingListsSortChoices));
        if (!Current()) return;
        RefreshObservedMailingListsCommand.NotifyCanExecuteChanged();
        if (!Current()) return;
        ExpandObservedMailingListsCommand.NotifyCanExecuteChanged();
        if (!Current()) return;
        OpenObservedMailingListSourceCommand.NotifyCanExecuteChanged();
        foreach (var name in ObservedMailingListsProperties)
        {
            if (!Current()) return;
            NotifyMailSubscriptionCommandForProperty(name);
        }
    }

    private async Task CloseObservedMailingListsOwnershipAsync()
    {
        Volatile.Write(ref observedMailingListsClosed, true);
        await observedMailingListsReads.CloseAsync().ConfigureAwait(false);
        if (Volatile.Read(ref observedMailingListsPresentationFailure) is { } failure)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

public sealed record ObservedMailingListsSortChoice(ObservedMailingListsSort Kind, string Label)
{
    public override string ToString() => Label;
}

public sealed record MailSubscriptionLocalFolderPresentation(string Label, string FolderId, string Counts);
