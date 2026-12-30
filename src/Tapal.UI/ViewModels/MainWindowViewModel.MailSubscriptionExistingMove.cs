// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Features.Mail.Subscriptions;
using Tapal.App.Localization;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private sealed record ExistingListMoveContext(OriginalMailingListCleaningScope Scope,
        ObservedMailingListsInput Input, AccountNodeViewModel Account,
        AccountSpecialFolderPolicySnapshot AccountLifetime,
        FolderMoveTargetViewModel SourceFolder, int SourceFolderIndex,
        FolderMoveTargetViewModel? Destination, int DestinationIndex,
        object Store, IMailQueryService Query, IMailCommandService Commands,
        TapalShellLocalizationState Locale, MailSubscriptionCurrentActions CurrentActions,
        string AccountDisplayName, string SourceDisplayName, string DestinationDisplayName)
    {
        internal bool HasRead => MailSubscriptionCurrentActionsFormat.HasRead(CurrentActions);
        internal bool HasMove => MailSubscriptionCurrentActionsFormat.HasMove(CurrentActions);
        internal FolderMoveTargetViewModel MoveDestination => HasMove && Destination is { } target ? target :
            throw new InvalidOperationException("The captured current action has no Move destination.");
    }

    private readonly record struct ExistingListMoveOperands(MailFutureRoutingPresentation Presentation,
        ObservedMailingListsInput Input, AccountNodeViewModel Account,
        AccountSpecialFolderPolicySnapshot Lifetime, ObservedMailingListSource Source,
        FolderMoveTargetViewModel SourceFolder, FolderMoveTargetViewModel? Destination, int DestinationIndex);

    private sealed record ExistingListMoveRecordedState(CleaningOperationBatchRecord? Batch,
        OriginalMailingListCleaningScope Scope, MailSubscriptionCurrentActions Actions,
        string AccountDisplayName, string SourceDisplayName, string DestinationDisplayName,
        bool IntentAcknowledged, bool MoveProducerEntered, bool HistoryAcknowledged, string StatusKey);

    private sealed record MailSubscriptionExistingMovePresentation(
        FolderMoveTargetViewModel? Destination, int DestinationIndex,
        TapalShellLocalizationState Locale)
    {
        internal MailSubscriptionCurrentActions CurrentActions { get; init; } = MailSubscriptionCurrentActions.Move;
        internal MailSubscriptionCurrentActions? ReviewedActions { get; init; }
        internal bool CurrentActionWorkflow { get; init; }
        internal ExistingListMoveContext? Capture { get; init; }
        internal MailSubscriptionLargeCohortPresentation? LargeCohort { get; init; }
        internal OriginalMailingListCleaningReview? Review { get; init; }
        internal CleaningExactMoveApproval? Approval { get; init; }
        internal IReadOnlyList<MailSubscriptionExistingMoveRowPresentation> Rows { get; init; } = [];
        internal CleaningOperationBatchRecord? LastKnownBatch { get; init; }
        internal ExistingListMoveRecordedState? RecordedState { get; init; }
        internal DateTimeOffset? ReviewFinishedAtUtc { get; init; }
        internal bool UsesPublishedHeaders { get; init; }
        internal bool IntentAcknowledged { get; init; }
        internal bool MoveProducerEntered { get; init; }
        internal bool HistoryAcknowledged { get; init; }
        internal int ReviewedMoveCount { get; init; }
        internal string StatusKey { get; init; } = "mail.existing-list-move.choose";
    }

    private MailSubscriptionExistingMovePresentation? ExistingListMoveDisplay => FutureMailRoutingDisplay?.ExistingMove;
    private bool HasOriginalExistingListMoveComposition => ReferenceEquals(localStore, queryService) &&
        ReferenceEquals(localStore, commandService);
    private void NotifyExistingListMoveAvailability()
    {
        if (!MayReadObservedMailingLists || observedMailingListsPublication is null) return;
        var original = observedMailingListsPublication.Read();
        bool Current() => MayReadObservedMailingLists &&
            observedMailingListsPublication.IsCurrentValue(this, original);
        foreach (var name in new[] { nameof(CanOpenExistingListMove), nameof(CanEditExistingListMove),
                     nameof(CanReviewExistingListMove), nameof(CanQuickReviewExistingListMove), nameof(CanConfirmExistingListMove),
                     nameof(CanReviewSubscriptionActions), nameof(CanConfirmSubscriptionActions), nameof(HasReviewedCurrentSubscriptionActions),
                     nameof(CanReviewLargeExistingList), nameof(CanConfirmLargeExistingList),
                     nameof(CanContinueLargeExistingList), nameof(CanFinishLargeExistingListRecording), nameof(CanPauseLargeExistingList),
                     nameof(CanCheckLargeExistingList), nameof(CanReadSavedLargeExistingLists),
                     nameof(CanReadNextSavedLargeExistingLists), nameof(CanCheckSelectedLargeExistingList),
                     nameof(CanInspectLargeExistingList), nameof(CanInspectNextLargeExistingListPage),
                     nameof(CanRequestStopLargeExistingList), nameof(CanConfirmStopLargeExistingList),
                     nameof(CanCancelStopLargeExistingList) })
        {
            if (!Current()) return;
            OnPropertyChanged(name);
            if (!Current()) return;
            NotifyMailSubscriptionCommandForProperty(name);
        }
    }

    public bool CanOpenExistingListMove => MayReadObservedMailingLists && HasOriginalExistingListMoveComposition &&
        !cleaningExactMoveActive && !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        AllowsAppEffect(TapalAppEffect.ImportOrCleanup) && AllowsAppEffect(TapalAppEffect.ProviderMailChanges) &&
        ObservedMailingListsDisplay is { Open: true, Busy: false, Input: { } input } state &&
        input.Account.Account is { IsUnified: false } account &&
        account.AccountIncarnationId == input.Incarnation && !IsReadOnlyLocalArchive(account.Id) &&
        !LegacySampleMailboxIdentity.IsReservedAccountId(account.Id) &&
        (state.Selected?.Sources.Any(source => source.AccountId == input.AccountId) == true ||
         state.SelectedSaved is { AccountCurrent: true, SourceOriginMatchesCurrentDatabase: true } saved &&
            saved.Entry.AccountId == input.AccountId && saved.Entry.AccountIncarnationId == input.Incarnation);
    public bool CanEditExistingListMove => CanEditFutureMailRouting && HasOriginalExistingListMoveComposition &&
        statusPresentationActor is { IsHeadless: false, IsCurrentActor: true } &&
        !cleaningExactMoveActive && !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        AllowsAppEffect(TapalAppEffect.ImportOrCleanup) && AllowsAppEffect(TapalAppEffect.ProviderMailChanges);
    public bool CanReviewExistingListMove => CanEditExistingListMove &&
        ExistingListActionsExecutionAvailable &&
        TryCaptureExistingListMoveOperands(out _);
    public bool CanQuickReviewExistingListMove => CanReviewExistingListMove;
    public bool CanConfirmExistingListMove => UsesSubscriptionCurrentParent
        ? CanConfirmSubscriptionActions : CanEditExistingListMove &&
        ExistingListActionsExecutionAvailable &&
        ExistingListMoveDisplay is { Capture: { } capture, Approval: { PreparedIntent: not null } approval } &&
        OwnsExistingListMoveContext(capture) && OwnsExistingListMoveApproval(approval, verifyFrozenRows: false);
    public bool HasExistingListMoveReview => ExistingListMoveDisplay?.Review is not null;
    public bool HasExistingListMoveApproval => UsesSubscriptionCurrentParent
        ? HasReviewedCurrentSubscriptionActions : ExistingListMoveDisplay?.Approval is not null;
    public string ExistingListMoveStatus
    {
        get
        {
            if (ExistingListMoveDisplay is not { } state) return string.Empty;
            if (state.StatusKey == "mail.existing-list-move.choose")
            {
                if (!ExistingListCurrentActionsSelected)
                    return ShellLocalization["mail.subscription-actions.none-selected"].Text;
                if (ExistingListActionsIntegrationPending)
                    return ShellLocalization["mail.subscription-actions.integration-pending"].Text;
                if (UsesSubscriptionCurrentParent)
                    return ShellLocalization["mail.subscription-actions.current.choose"].Text;
            }
            return state.LargeCohort is null ? ShellLocalization[state.StatusKey].Text : string.Empty;
        }
    }

    public bool HasExistingListRecordedResult => ExistingListMoveDisplay?.RecordedState is not null;
    public string ExistingListRecordedResultTitle => ShellLocalization[
        ExistingListMoveDisplay?.RecordedState?.Batch is not null
            ? "mail.subscription-actions.recorded-heading" : "mail.subscription-actions.earlier-status"].Text;
    public string ExistingListRecordedResultSummary
    {
        get
        {
            if (ExistingListMoveDisplay?.RecordedState is not { } recorded) return string.Empty;
            var source = ShellLocalization.FormatValues("mail.subscription-actions.recorded-source",
                [recorded.AccountDisplayName, recorded.SourceDisplayName, recorded.Scope.ObservedListId]).Text;
            var actions = new List<string>(2);
            if ((recorded.Actions & MailSubscriptionCurrentActions.MarkRead) != 0)
                actions.Add(ShellLocalization["mail.subscription-actions.mark-read"].Text);
            if ((recorded.Actions & MailSubscriptionCurrentActions.Move) != 0)
                actions.Add(ShellLocalization.FormatValues("mail.subscription-actions.recorded-move",
                    [recorded.DestinationDisplayName]).Text);
            var counts = recorded.Batch is { } batch
                ? ShellLocalization.FormatValues("mail.existing-list-move.result",
                    [batch.CompletedCount, batch.SkippedCount, batch.UnconfirmedCount]).Text : string.Empty;
            return string.Join(Environment.NewLine, new[] { source, string.Join(" → ", actions), counts }
                .Where(value => value.Length != 0));
        }
    }
    public string ExistingListRecordedResultStatus
    {
        get
        {
            if (ExistingListMoveDisplay?.RecordedState is not { } recorded) return string.Empty;
            var key = recorded.Batch is { } batch
                ? ExistingListMoveKnownResultKey(batch, recorded.HistoryAcknowledged)
                : recorded.MoveProducerEntered ? "mail.existing-list-move.effect-unconfirmed"
                : recorded.IntentAcknowledged ? "mail.existing-list-move.intent-held" : recorded.StatusKey;
            var status = ShellLocalization[key].Text;
            return recorded.Batch?.CleanupHeld == true
                ? status + Environment.NewLine + ShellLocalization["mail.subscription-actions.recorded-cleanup"].Text
                : status;
        }
    }
    public IReadOnlyList<MailSubscriptionExistingMoveRowPresentation> ExistingListMoveRows =>
        ExistingListMoveDisplay?.Rows ?? [];
    public string ExistingListMoveConfirmCaption => UsesSubscriptionCurrentParent
        ? ShellLocalization["mail.subscription-actions.confirm"].Text : ShellLocalization.FormatValues(
        "mail.existing-list-move.confirm", [ExistingListMoveDisplay?.Approval?.Rows.Count(
            row => row.SkipReason == CleaningMovePlannedSkipReason.None) ?? 0]).Text;

    public bool SelectedExistingListMarkRead
    {
        get => ((ExistingListMoveDisplay?.CurrentActions ?? MailSubscriptionCurrentActions.None) &
            MailSubscriptionCurrentActions.MarkRead) != MailSubscriptionCurrentActions.None;
        set => SetExistingListCurrentAction(MailSubscriptionCurrentActions.MarkRead, value);
    }

    public bool SelectedExistingListMove
    {
        get => ((ExistingListMoveDisplay?.CurrentActions ?? MailSubscriptionCurrentActions.None) &
            MailSubscriptionCurrentActions.Move) != MailSubscriptionCurrentActions.None;
        set => SetExistingListCurrentAction(MailSubscriptionCurrentActions.Move, value);
    }

    public bool ExistingListMoveDestinationVisible => SelectedExistingListMove;
    public bool ExistingListCurrentActionsSelected => ExistingListMoveDisplay?.CurrentActions is { } actions &&
        actions != MailSubscriptionCurrentActions.None;
    public bool ExistingListReadThenMoveSelected => ExistingListMoveDisplay?.CurrentActions ==
        MailSubscriptionCurrentActions.MarkReadAndMove;
    public bool ExistingListActionsIntegrationPending => SelectedExistingListMarkRead &&
        localStore is not IOriginalMailSubscriptionCurrentActionsStore;
    private bool UsesSubscriptionCurrentParent => ExistingListMoveDisplay is { } existing &&
        (existing.CurrentActionWorkflow || existing.CurrentActions != MailSubscriptionCurrentActions.Move ||
         existing.LargeCohort?.Cohort?.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat ||
         FutureMailRoutingDisplay?.FutureMoveSelected == true);

    // Capability is separate from consent. Current Read choices use the one
    // fully reviewed parent; the legacy small approval remains Move-only.
    public bool ExistingListActionsExecutionAvailable => ExistingListMoveDisplay?.CurrentActions is { } actions &&
        (actions == MailSubscriptionCurrentActions.Move && !UsesSubscriptionCurrentParent ||
         MailSubscriptionCurrentActionsFormat.IsActions(actions) && localStore is IOriginalMailSubscriptionCurrentActionsStore);
    public bool FutureOnlySubscriptionActions => !ExistingListCurrentActionsSelected;

    private void SetExistingListCurrentAction(MailSubscriptionCurrentActions action, bool selected)
    {
        if (!CanEditExistingListMove || FutureMailRoutingDisplay is not { } future)
            return;
        var existing = future.ExistingMove ?? new(null, -1, ShellLocalization)
            { CurrentActions = MailSubscriptionCurrentActions.None };
        var actions = selected ? existing.CurrentActions | action : existing.CurrentActions & ~action;
        if (actions == existing.CurrentActions) return;
        var changed = RevokeSubscriptionCombinedConsent(future);
        var choice = (changed.ExistingMove ?? existing) with { CurrentActions = actions, CurrentActionWorkflow = true };
        ChangeObservedMailingListsPresentation(state => ReferenceEquals(state.FutureRouting, future)
            ? state with { FutureRouting = changed with { ExistingMove = choice } } : state);
    }

    // Selection changes revoke consent without erasing real result or cleanup
    // observations. They do not grant a replacement review or effect context.
    private static MailFutureRoutingPresentation RevokeSubscriptionCombinedConsent(
        MailFutureRoutingPresentation state) => state with
    {
        Review = null, ActivationId = null, RecoveryTarget = null, StopConfirmation = null, CombinedConsent = null,
        ExistingMove = state.ExistingMove is { } existing ? existing with
        {
            Capture = null, Review = null, Approval = null, ReviewedActions = null,
            Rows = [], ReviewFinishedAtUtc = null, ReviewedMoveCount = 0,
            StatusKey = "mail.existing-list-move.choose"
        } : null
    };

    public string ExistingListMoveSummary
    {
        get
        {
            if (ExistingListMoveDisplay is not { Review: { } review } state) return string.Empty;
            var cohort = review.Cohort;
            if (cohort.Disposition != OriginalMailingListCleaningDisposition.Complete)
                return cohort.Disposition == OriginalMailingListCleaningDisposition.CapacityHeld
                    ? cohort.WholeMatchCount > OriginalMailingListCleaningLimits.MaximumCompleteRows
                        ? ShellLocalization.FormatValues("mail.existing-list-move.too-many", [cohort.WholeMatchCount,
                            OriginalMailingListCleaningLimits.MaximumCompleteRows]).Text
                        : string.Empty // The status owns the non-count capacity reason.
                    : ShellLocalization["mail.existing-list-move.unavailable"].Text;
            var eligible = state.ReviewedMoveCount;
            var protectedCount = review.Rows.Count(row => row.IsProtected);
            var unknown = review.Rows.Count(row => !row.ProtectionKnown);
            var plannedSkips = review.Rows.Count(row => row.CanMove) - eligible;
            var counts = ShellLocalization.FormatValues("mail.existing-list-move.summary",
                [cohort.WholeMatchCount, eligible, protectedCount, unknown + plannedSkips]).Text;
            var coverage = ShellLocalization.FormatValues("mail.existing-list-move.coverage",
                [cohort.FolderRowCount, cohort.UnknownListRowCount]).Text;
            var finished = state.ReviewFinishedAtUtc is { } time
                ? ShellLocalization.FormatValues(state.UsesPublishedHeaders ? "mail.existing-list-move.quick-review-finished" :
                    "mail.existing-list-move.review-finished", [time]).Text : string.Empty;
            return string.Join(Environment.NewLine, new[] { counts, coverage, finished }.Where(value => value.Length != 0));
        }
    }

    public FolderMoveTargetViewModel? SelectedExistingListMoveDestination
    {
        get => ExistingListMoveDisplay?.Destination;
        set
        {
            if (!CanEditExistingListMove || FutureMailRoutingDisplay is not { } future ||
                ObservedMailingListsDisplay.Input is not { } input ||
                ReferenceEquals(ExistingListMoveDisplay?.Destination, value)) return;
            var index = -1;
            if (value is not null)
            {
                var indices = MoveTargets.Select((item, position) => (item, position))
                    .Where(pair => ReferenceEquals(pair.item, value)).Take(2).ToArray();
                if (indices.Length == 1) index = indices[0].position;
            }
            var destination = index >= 0 ? value : null;
            var changed = RevokeSubscriptionCombinedConsent(future);
            var choice = (changed.ExistingMove ?? new(null, -1, ShellLocalization)) with
            { Destination = destination, DestinationIndex = index,
                StatusKey = destination is not null && destination.AccountId != input.AccountId
                ? "mail.existing-list-move.same-account" : "mail.existing-list-move.choose" };
            ChangeObservedMailingListsPresentation(state => ReferenceEquals(state.FutureRouting, future)
                ? state with { FutureRouting = changed with { ExistingMove = choice } } : state);
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenExistingListMove))]
    private void OpenExistingListMove()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanOpenExistingListMove || prior.Input is not { } input) return;
        IReadOnlyList<ObservedMailingListSource> sources = prior.Selected?.Sources ?? [];
        if (sources.Count == 0 && prior.SelectedSaved is { } saved)
        {
            var entry = saved.Entry;
            sources = Array.AsReadOnly(new[] { new ObservedMailingListSource(entry.AccountId,
                entry.SourceMessageId, entry.SourceFolderId, entry.ListId, entry.SourceMessageIncarnation,
                string.Empty, entry.ObservedAtUtc, HasKnownDate: false) });
        }
        var selected = sources.FirstOrDefault(source => source.AccountId == input.AccountId);
        var future = CaptureFutureMailRoutingFolderChoices(new(sources, selected, null, -1, null, -1,
            false, folderLoadGeneration, Volatile.Read(ref folderAccountSelectionRevision),
            mailWorkspaceSession.LoadGeneration, ShellLocalization), selected, null) with
        { FutureMoveSelected = false, ExistingMove = new(null, -1, ShellLocalization) };
        ChangeObservedMailingListsPresentation(state => state with { FutureRouting = future });
        // This entry makes no future file/provider observation or publication.
    }

    private bool TryCaptureExistingListMoveOperands(out ExistingListMoveOperands operands)
    {
        operands = default;
        if (!HasOriginalExistingListMoveComposition || FutureMailRoutingDisplay is not { Source: { } source,
                SourceFolder: { } folder, ExistingMove: { } existing } future ||
            ObservedMailingListsDisplay.Input is not { } input || !OwnsMailSubscriptionSourceFolderChoice(future) ||
            input.Account.Account is not { IsUnified: false } account ||
            account.SpecialFolderPolicySnapshot is not { } lifetime ||
            account.Id != input.AccountId || lifetime.AccountId != input.AccountId ||
            lifetime.AccountIncarnationId != input.Incarnation || account.AccountIncarnationId != input.Incarnation ||
            source.AccountId != input.AccountId || folder.AccountId != input.AccountId ||
            IsReadOnlyLocalArchive(input.AccountId) || !ObservedMailingListIdentity.IsSupported(source.ObservedListId) ||
            !ReferenceEquals(existing.Locale, ShellLocalization) ||
            !MailSubscriptionCurrentActionsFormat.IsActions(existing.CurrentActions)) return false;
        FolderMoveTargetViewModel? destination = null;
        var destinationIndex = -1;
        if (MailSubscriptionCurrentActionsFormat.HasMove(existing.CurrentActions))
        {
            destination = existing.Destination;
            destinationIndex = existing.DestinationIndex;
            if (destination is null || destination.AccountId != input.AccountId || destination.FolderId == folder.FolderId ||
                destinationIndex < 0 || destinationIndex >= MoveTargets.Count ||
                !ReferenceEquals(MoveTargets[destinationIndex], destination)) return false;
        }
        operands = new(future, input, account, lifetime, source, folder, destination, destinationIndex);
        return true;
    }

    private bool TryCaptureExistingListMoveContext(out ExistingListMoveContext? captured)
    {
        captured = null;
        if (!TryCaptureExistingListMoveOperands(out var operands)) return false;
        var input = operands.Input;
        captured = new(new(input.AccountId, input.Incarnation, operands.Lifetime.LocalGeneration,
            operands.Lifetime.ProviderKind, operands.SourceFolder.FolderId, operands.Source.ObservedListId),
            input, operands.Account, operands.Lifetime, operands.SourceFolder, operands.Presentation.SourceFolderIndex,
            operands.Destination, operands.DestinationIndex, localStore, queryService, commandService, ShellLocalization,
            operands.Presentation.ExistingMove!.CurrentActions, operands.Account.Address,
            operands.SourceFolder.DisplayName, operands.Destination?.DisplayName ?? string.Empty);
        return true;
    }

    private bool OwnsExistingListMoveContext(ExistingListMoveContext captured) =>
        FutureMailRoutingDisplay is { ExistingMove.Capture: { } current } future &&
        ReferenceEquals(current, captured) && OwnsExistingListMoveSource(captured, future);

    private bool OwnsExistingListMoveSource(ExistingListMoveContext captured, MailFutureRoutingPresentation future) =>
        MayReadObservedMailingLists && HasOriginalExistingListMoveComposition &&
        ReferenceEquals(localStore, captured.Store) && ReferenceEquals(queryService, captured.Query) &&
        ReferenceEquals(commandService, captured.Commands) && ReferenceEquals(ShellLocalization, captured.Locale) &&
        OwnsObservedMailingListsInput(captured.Input) &&
        future is { Source: { } source, SourceFolder: { } folder,
            ExistingMove.Capture: { } current } && ReferenceEquals(current, captured) &&
        future.ExistingMove.CurrentActions == captured.CurrentActions &&
        OwnsMailSubscriptionSourceFolderChoice(future) && source.AccountId == captured.Scope.AccountId &&
        source.ObservedListId == captured.Scope.ObservedListId && folder.FolderId == captured.Scope.SourceFolderId &&
        ReferenceEquals(folder, captured.SourceFolder) && future.SourceFolderIndex == captured.SourceFolderIndex &&
        ReferenceEquals(captured.Input.Account.Account, captured.Account) && Accounts.Contains(captured.Account) &&
        Equals(captured.Account.SpecialFolderPolicySnapshot, captured.AccountLifetime) &&
        captured.Account.AccountIncarnationId == captured.Scope.ExpectedAccountIncarnationId &&
        !IsReadOnlyLocalArchive(captured.Scope.AccountId) &&
        (captured.HasMove
            ? captured.Destination is { } target && captured.DestinationIndex >= 0 && captured.DestinationIndex < MoveTargets.Count &&
                ReferenceEquals(MoveTargets[captured.DestinationIndex], target) &&
                ReferenceEquals(future.ExistingMove.Destination, target)
            : captured.Destination is null && captured.DestinationIndex == -1);

    private bool OwnsExistingListMoveApproval(CleaningExactMoveApproval approval, bool verifyFrozenRows = true) =>
        AllowsAppEffect(TapalAppEffect.ImportOrCleanup) && AllowsAppEffect(TapalAppEffect.ProviderMailChanges) &&
        approval.ExpectedCleaningReview is { } review && approval.ReviewedCleaningRows is { } rows &&
        ExistingListMoveDisplay?.ReviewedActions == MailSubscriptionCurrentActions.Move &&
        ReferenceEquals(ExistingListMoveDisplay?.Review, review) &&
        OwnsCleaningExactMoveApprovalCore(approval, rows.Count, index => rows[index].Row.Summary, verifyFrozenRows);

    private static string ExistingListMoveGroupId(ExistingListMoveContext capture) =>
        "list:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(capture.Scope.ObservedListId)));

    private async Task<MailFolder[]> ReadExistingListMoveRoutesAsync(ExistingListMoveContext capture,
        string expectedEpoch, CancellationToken token)
    {
        var observed = await capture.Query.ReadOriginalMailingListCleaningRoutesAsync(
            capture.Scope, capture.MoveDestination.FolderId, token).ConfigureAwait(false);
        if (observed.Disposition != OriginalMailingListCleaningDisposition.Complete ||
            observed.Scope != capture.Scope || observed.DatabaseEpoch != expectedEpoch ||
            observed.DestinationFolderId != capture.MoveDestination.FolderId)
            throw new ExistingListMoveRoutesUnavailableException();
        if (observed.Folders.Count != 2)
            throw new InvalidDataException("The original bounded folder result is inconsistent.");
        return observed.Folders.ToArray();
    }

    private sealed class ExistingListMoveRoutesUnavailableException : Exception { }

    [RelayCommand(CanExecute = nameof(CanReviewExistingListMove), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewExistingListMove() => UsesSubscriptionCurrentParent
        ? ReviewSubscriptionCurrentParent(checkOriginals: true) : ReviewExistingListMoveCore(publishedHeaders: false);

    [RelayCommand(CanExecute = nameof(CanQuickReviewExistingListMove), FlowExceptionsToTaskScheduler = true)]
    private Task QuickReviewExistingListMove() => UsesSubscriptionCurrentParent
        ? ReviewSubscriptionCurrentParent(checkOriginals: false) : ReviewExistingListMoveCore(publishedHeaders: true);

    private Task ReviewExistingListMoveCore(bool publishedHeaders)
    {
        if (UsesSubscriptionCurrentParent || !CanReviewExistingListMove || !TryCaptureExistingListMoveContext(out var captured) || captured is null ||
            FutureMailRoutingDisplay is not { ExistingMove: { } old } future) return Task.CompletedTask;
        // Immutable original operands are captured before publication callbacks,
        // worker scheduling, source reads or the first await.
        var capture = captured;
        var replay = ResolveAccountCapability(capture.Scope.AccountId).SupportsProviderReplay;
        var starting = old with { Capture = capture, LargeCohort = null, Review = null, Approval = null,
            ReviewedActions = null, Rows = [],
            LastKnownBatch = null, ReviewFinishedAtUtc = null,
            UsesPublishedHeaders = publishedHeaders, IntentAcknowledged = false,
            MoveProducerEntered = false, HistoryAcknowledged = false, ReviewedMoveCount = 0,
            StatusKey = "mail.existing-list-move.reviewing" };
        ChangeObservedMailingListsPresentation(state => ReferenceEquals(state.FutureRouting, future)
            ? state with { FutureRouting = RevokeSubscriptionCombinedConsent(future) with { ExistingMove = starting } } : state);
        var prior = ObservedMailingListsDisplay;
        if (!OwnsExistingListMoveContext(capture) || prior.FutureRouting is not { } staged) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.existing-list-move.reviewing", mutation: false, async token =>
        {
            var observed = await Task.Run(async () =>
            {
                // This is the full original read/protection operation. Store,
                // raw/parser, selected-writer and folder Tasks are all awaited;
                // no UI callbacks or detached parse/resource tail enter it.
                // Explicit immutable mode is captured before any publication or
                // scheduling. Quick review has no implicit raw fallback; the old
                // original-check command still selects its same strong route.
                var review = await (publishedHeaders
                    ? SelectedMessageMimeSecurityReader.ReadPublishedOriginalMailingListCleaningReviewAsync(
                        capture.Query, capture.Scope, token)
                    : SelectedMessageMimeSecurityReader.ReadOriginalMailingListCleaningReviewAsync(
                        capture.Query, capture.Scope, token)).ConfigureAwait(false);
                MailFolder[] folders = [];
                IQueueCreationIdentitySelection? selection = null;
                if (review.Cohort.Disposition == OriginalMailingListCleaningDisposition.Complete &&
                    review.Cohort.DatabaseEpoch is { } epoch && review.Rows.Any(row => row.CanMove))
                {
                    try { folders = await ReadExistingListMoveRoutesAsync(capture, epoch, token).ConfigureAwait(false); }
                    catch (ExistingListMoveRoutesUnavailableException) { }
                    if (folders.Length == 2 && replay)
                        selection = await accountConfigurationStore.CaptureCurrentSelectionAsync(
                            capture.Scope.AccountId, token).ConfigureAwait(false);
                }
                var eligible = review.Rows.Where(row => row.CanMove).ToArray();
                var frozen = eligible.Select(row => FreezeCleaningMoveSummary(row.Row.Summary)).ToArray();
                return (Review: review, Folders: folders, Selection: selection, Safe: eligible, Frozen: frozen);
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var review = observed.Review;
            var finished = DateTimeOffset.UtcNow; // Completion label, never SQL snapshot time.
            CleaningExactMoveApproval? approval = null;
            CleaningOperationBatchActiveIntent? intent = null;
            var safe = observed.Safe;
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsExistingListMoveContext(capture) ||
                    statusPresentationActor is not { IsHeadless: false, IsCurrentActor: true } actor) return false;
                if (review.Cohort.Disposition != OriginalMailingListCleaningDisposition.Complete ||
                    review.Cohort.Scope != capture.Scope || review.Cohort.DatabaseEpoch is not { } epoch ||
                    review.Rows.Count != review.Cohort.WholeMatchCount ||
                    review.Rows.Count > OriginalMailingListCleaningLimits.MaximumCompleteRows ||
                    safe.Length == 0 || observed.Folders.Length != 2) return true;
                var candidate = CaptureCleaningExactMoveApprovalCore(null, null, capture.MoveDestination,
                    [capture.Scope.AccountId], safe.Length, index => observed.Frozen[index], actor,
                    ownsCapturedContext: () => OwnsExistingListMoveContext(capture), summariesAlreadyFrozen: true,
                    boundedTargets: [capture.SourceFolder, capture.MoveDestination]);
                if (candidate is null || candidate.Accounts.Length != 1) return true;
                var account = candidate.Accounts[0];
                if (account.ProviderReplay != replay || account.ProviderReplay &&
                    (observed.Selection is null || observed.Selection.Identity.AccountId != capture.Scope.AccountId ||
                     observed.Selection.Identity.AccountIncarnationId != capture.Scope.ExpectedAccountIncarnationId)) return true;
                candidate = candidate with { Accounts = [account with { WriterSelection = observed.Selection }],
                    ExpectedCleaningReview = review, ReviewedCleaningRows = Array.AsReadOnly(safe),
                    Rows = candidate.Rows.Select((row, index) => row with { ExpectedCleaning = new(
                        capture.Scope, epoch, safe[index].Row, safe[index].ProtectionHeaders!) }).ToArray(),
                    ReadBoundedFolders = (accountId, cancellation) => accountId == capture.Scope.AccountId
                        ? ReadExistingListMoveFoldersForEffectAsync(capture, epoch, cancellation)
                        : Task.FromException<IReadOnlyList<MailFolder>>(new InvalidOperationException(
                            "The original cleaning account changed.")) };
                if (!candidate.Rows.Any(row => row.SkipReason == CleaningMovePlannedSkipReason.None) ||
                    !TryResolveCleaningExactMoveRoutes(candidate, candidate.Accounts[0], observed.Folders, out var destination)) return true;
                var routes = new Dictionary<string, (MailFolder[] Folders, MailFolder Destination)>(StringComparer.Ordinal)
                { [capture.Scope.AccountId] = (observed.Folders, destination!) };
                intent = CreateCleaningExactMoveIntent(candidate, routes, ExistingListMoveGroupId(capture),
                    capture.Scope.ObservedListId, "move", capture.Locale["mail.existing-list-move.action"].Text);
                approval = candidate;
                return true;
            }, token).ConfigureAwait(false);
            var key = review.Cohort.Disposition switch
            {
                OriginalMailingListCleaningDisposition.CapacityHeld => "mail.existing-list-move.capacity-held",
                OriginalMailingListCleaningDisposition.Complete when review.Cohort.WholeMatchCount == 0 => "mail.existing-list-move.no-matches",
                OriginalMailingListCleaningDisposition.Complete => "mail.existing-list-move.held",
                _ => "mail.existing-list-move.unavailable"
            };
            if (approval is not null && intent is not null)
            {
                // Snapshot/closed-shape validation can execute synchronously.
                // Keep that prefix on the SAME retained worker Task as the
                // bounded serializer observation, without UI callbacks.
                var representation = await Task.Run(() => cleaningOperationBatchStore.ObserveExactMoveRepresentationAsync(
                    intent, token), token).ConfigureAwait(false);
                if (representation is { GuaranteedFits: true, Snapshot: { } snapshot })
                {
                    approval = approval with { PreparedIntent = snapshot };
                    key = "mail.existing-list-move.reviewed";
                }
                else { approval = null; key = "mail.existing-list-move.fit-unconfirmed"; }
            }
            var skipByMessage = approval?.Rows.ToDictionary(row => row.Summary.Id, StringComparer.Ordinal);
            var labels = review.Rows.Select(row => new MailSubscriptionExistingMoveRowPresentation(
                row.Row.Summary.Subject, row.Row.Summary.From, capture.Locale[
                    !row.ProtectionKnown ? "mail.existing-list-move.unknown" : row.IsProtected
                        ? "mail.existing-list-move.protected" : skipByMessage is not null &&
                            skipByMessage.TryGetValue(row.Row.Source.MessageId, out var planned) &&
                            planned.SkipReason != CleaningMovePlannedSkipReason.None
                            ? "mail.existing-list-move.skipped" : "mail.existing-list-move.protection-reviewed"].Text)).ToArray();
            var result = starting with { Review = review, Approval = approval, Rows = Array.AsReadOnly(labels),
                ReviewedActions = capture.CurrentActions,
                ReviewFinishedAtUtc = finished,
                ReviewedMoveCount = approval?.Rows.Count(row => row.SkipReason == CleaningMovePlannedSkipReason.None) ?? 0,
                StatusKey = key };
            return new FutureRoutingReadProjection(staged with { ExistingMove = result });
        }, requiresFolderContext: true, existingMoveOperation: true);
    }

    private async Task<IReadOnlyList<MailFolder>> ReadExistingListMoveFoldersForEffectAsync(
        ExistingListMoveContext capture, string epoch, CancellationToken token) =>
        await ReadExistingListMoveRoutesAsync(capture, epoch, token).ConfigureAwait(false);

    [RelayCommand(CanExecute = nameof(CanConfirmExistingListMove), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmExistingListMove()
    {
        if (UsesSubscriptionCurrentParent) return ConfirmSubscriptionActions();
        var prior = ObservedMailingListsDisplay;
        if (!CanConfirmExistingListMove || prior.FutureRouting is not { ExistingMove: { Capture: { } capture,
                Approval: { } approval } existing } future) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.existing-list-move.moving", mutation: true, async token =>
        {
            CleaningOperationBatchRecord? known = null;
            var intentAcknowledged = false;
            var moveEntered = false;
            var historyAcknowledged = false;
            var originalMessageObserved = false;
            Exception? failure = null;
            Task? actual = null;
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsExistingListMoveContext(capture) || !OwnsExistingListMoveApproval(approval)) return false;
                actual = StartCleaningExactMoveOwnedTask(() => ExecuteCleaningExactMoveCoreAsync(approval,
                    verifyFrozenRows => OwnsExistingListMoveContext(capture) &&
                        OwnsExistingListMoveApproval(approval, verifyFrozenRows),
                    ExistingListMoveGroupId(capture), capture.Scope.ObservedListId, "move",
                    capture.Locale["mail.existing-list-move.action"].Text,
                    presentCapturedStatus: _ => originalMessageObserved = true, retainKnownBatch: batch => known = batch,
                    retainIntentAcknowledgement: () => intentAcknowledged = true,
                    retainEnteredMove: () => moveEntered = true,
                    retainHistoryAcknowledgement: () => historyAcknowledged = true,
                    publishCapturedResultBeforeRefresh: () => known is { } batch
                        ? PublishExistingListMoveResultAsync(capture, existing, batch,
                            intentAcknowledged, moveEntered, historyAcknowledged)
                        : Task.FromException(new InvalidOperationException("The original settled Move receipt is missing."))),
                    confirmation: true,
                    ownsCapturedContext: () => OwnsExistingListMoveContext(capture) && OwnsExistingListMoveApproval(approval),
                    presentOccupied: _ => originalMessageObserved = true);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            if (actual is not null)
            {
                try { await actual.ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException) { failure = error; }
            }
            var settled = existing with { Approval = null, LastKnownBatch = known,
                IntentAcknowledged = intentAcknowledged, MoveProducerEntered = moveEntered,
                HistoryAcknowledged = historyAcknowledged };
            settled = settled with { StatusKey = failure is not null ? ExistingListMoveFailureKey(settled)
                : known is not null ? ExistingListMoveKnownResultKey(known, historyAcknowledged)
                : originalMessageObserved ? "mail.existing-list-move.scope-held" : "mail.existing-list-move.not-entered" };
            if (known is not null || intentAcknowledged || moveEntered ||
                failure is not null && existing.RecordedState is null)
                settled = settled with { RecordedState = CaptureExistingListMoveRecordedState(capture, known,
                    intentAcknowledged, moveEntered, historyAcknowledged, settled.StatusKey) };
            return new FutureRoutingReadProjection(future with { ExistingMove = settled }, failure);
        }, requiresFolderContext: true, existingMoveOperation: true);
    }

    private Task PublishExistingListMoveResultAsync(ExistingListMoveContext capture,
        MailSubscriptionExistingMovePresentation reviewed, CleaningOperationBatchRecord batch,
        bool intentAcknowledged, bool moveEntered, bool historyAcknowledged) =>
        PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsExistingListMoveContext(capture)) return false;
            var original = observedMailingListsPublication.Read();
            if (original.Value is not { FutureRouting: { } future } state ||
                !ReferenceEquals(future.ExistingMove?.Capture, capture) ||
                !observedMailingListsPublication.IsCurrentValue(this, original) ||
                !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return false;
            bool Current() => OwnsExistingListMoveSource(capture, future) &&
                observedMailingListsPublication.IsCurrent(this, stamp);
            var result = reviewed with { Approval = null, LastKnownBatch = batch,
                IntentAcknowledged = intentAcknowledged, MoveProducerEntered = moveEntered,
                HistoryAcknowledged = historyAcknowledged,
                StatusKey = ExistingListMoveKnownResultKey(batch, historyAcknowledged) };
            result = result with { RecordedState = CaptureExistingListMoveRecordedState(capture, batch,
                intentAcknowledged, moveEntered, historyAcknowledged, result.StatusKey) };
            // Actual results are published before the original folder refresh
            // invalidates source choices. This revokes approval, never the Full
            // task; the original physical admission/tail still owns settlement.
            return PublishObservedMailingLists(stamp, state with { Stamp = stamp, Busy = false,
                FutureRouting = future with { ExistingMove = result } }, Current);
        }, CancellationToken.None,
            retainCompletionFailure: error => Interlocked.CompareExchange(
                ref observedMailingListsPresentationFailure, error, null));

    private static ExistingListMoveRecordedState CaptureExistingListMoveRecordedState(
        ExistingListMoveContext capture, CleaningOperationBatchRecord? batch,
        bool intentAcknowledged, bool moveEntered, bool historyAcknowledged, string statusKey) =>
        new(batch, capture.Scope, capture.CurrentActions, capture.AccountDisplayName,
            capture.SourceDisplayName, capture.DestinationDisplayName,
            intentAcknowledged, moveEntered, historyAcknowledged, statusKey);

    private static string ExistingListMoveKnownResultKey(CleaningOperationBatchRecord batch, bool historyAcknowledged) =>
        !historyAcknowledged ? "mail.existing-list-move.history-unconfirmed"
            : batch.CleanupHeld || batch.UnconfirmedCount != 0
                ? "mail.existing-list-move.recorded-review" : "mail.existing-list-move.recorded";

    private static string ExistingListMoveFailureKey(MailSubscriptionExistingMovePresentation state) =>
        state.LargeCohort is { } large ? large.StatusKey
            : state.LastKnownBatch is { } batch ? ExistingListMoveKnownResultKey(batch, state.HistoryAcknowledged)
            : state.MoveProducerEntered ? "mail.existing-list-move.effect-unconfirmed"
            : state.IntentAcknowledged ? "mail.existing-list-move.intent-held" : "mail.existing-list-move.admission-unconfirmed";

    [RelayCommand(CanExecute = nameof(CanEditExistingListMove))]
    private void CancelExistingListMoveReview()
    {
        if (!CanEditExistingListMove || FutureMailRoutingDisplay is not { ExistingMove: not null } future) return;
        ChangeObservedMailingListsPresentation(state => ReferenceEquals(state.FutureRouting, future)
            ? state with { FutureRouting = RevokeSubscriptionCombinedConsent(future) } : state);
    }
}

public sealed record MailSubscriptionExistingMoveRowPresentation(string Subject, string Sender, string Status);
