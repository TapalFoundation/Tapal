// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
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
    // Presentation only. The original file issuer owns its actual review and
    // publication observations; the original subscriptions owner retains Tasks.
    private sealed record MailFutureRoutingPresentation(
        IReadOnlyList<ObservedMailingListSource> Sources,
        ObservedMailingListSource? Source,
        FolderMoveTargetViewModel? SourceFolder, int SourceFolderIndex,
        FolderMoveTargetViewModel? Destination, int DestinationIndex,
        bool StopProcessing, long FolderGeneration, long FolderAccountRevision,
        long MailLoadGeneration, TapalShellLocalizationState Locale)
    {
        internal MailFutureRoutingObservation<MailFutureRoutingActivation>? Catalogue { get; init; }
        internal IReadOnlyList<MailFutureRoutingRowPresentation> Rows { get; init; } = Array.Empty<MailFutureRoutingRowPresentation>();
        internal MailFutureRoutingRowPresentation? Selected { get; init; }
        internal MailFutureRoutingRowPresentation? StopConfirmation { get; init; }
        internal MailFutureRoutingReviewSnapshot? Review { get; init; }
        internal MailFutureRoutingExistingActiveReview? ExistingActiveReview { get; init; }
        internal string? ActivationId { get; init; }
        internal string DraftRuleId { get; init; } = Guid.NewGuid().ToString("N");
        internal MailFutureRoutingFileSnapshot? File { get; init; }
        internal MailFutureRoutingLifecycleResult? LastKnownResult { get; init; }
        internal bool CleanupNeedsAttention { get; init; }
        internal MailFutureRoutingRowPresentation? RecoveryTarget { get; init; }
        internal string StatusKey { get; init; } = "mail.future-routing.choose";
        // Choice DATA only. Actual future review/publication still requires
        // its original captured source, file and lifecycle owners.
        internal bool FutureMoveSelected { get; init; } = true;
        internal SubscriptionActionsConsent? CombinedConsent { get; init; }
        internal MailSubscriptionExistingMovePresentation? ExistingMove { get; init; }
    }

    private MailFutureRoutingPresentation? FutureMailRoutingDisplay =>
        ObservedMailingListsDisplay.FutureRouting;
    public bool IsFutureMailRoutingOpen => FutureMailRoutingDisplay is not null;
    public bool IsFutureMailRoutingSetupMode => FutureMailRoutingDisplay?.FutureMoveSelected == true;
    public bool CanSelectSubscriptionFutureMove => CanEditFutureMailRouting &&
        !cleaningExactMoveActive && !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        (FutureMailRoutingDisplay?.FutureMoveSelected == true || CanConfigureFutureMailRouting);
    public bool SelectedSubscriptionFutureMove
    {
        get => FutureMailRoutingDisplay?.FutureMoveSelected == true;
        set
        {
            if (!CanSelectSubscriptionFutureMove || FutureMailRoutingDisplay is not { } prior ||
                prior.FutureMoveSelected == value || value && !CanConfigureFutureMailRouting) return;
            var changed = RevokeSubscriptionCombinedConsent(prior) with { FutureMoveSelected = value };
            ChangeObservedMailingListsPresentation(state => ReferenceEquals(state.FutureRouting, prior)
                ? state with { FutureRouting = changed } : state);
        }
    }
    public string MailSubscriptionActionsTitle => ShellLocalization["mail.subscription-actions.heading"].Text;
    public string MailSubscriptionSourceChoiceCaption => ShellLocalization["mail.existing-list-move.source"].Text;
    public bool HasFutureMailRoutingSetupSource => FutureMailRoutingDisplay?.Sources.Count > 0;
    public bool HasMultipleFutureMailRoutingSources => FutureMailRoutingDisplay?.Sources.Count > 1;
    public bool CanManageFutureMailRouting => MayReadObservedMailingLists && !ObservedMailingListsDisplay.Busy &&
        localStore is IMailFutureRoutingLedgerStore;
    public bool CanConfigureFutureMailRouting => CanManageFutureMailRouting &&
        ObservedMailingListsDisplay is { Open: true, Busy: false, Input: { } input } state &&
        input.Account.Account is { IsUnified: false } account &&
        account.Provider == MailProviderKind.ImapSmtp.ToString() &&
        LocalArchiveGeneration.IsCanonical(input.Incarnation) &&
        (state.Selected?.Sources.Any(source => source.AccountId == input.AccountId &&
            LocalArchiveGeneration.IsCanonical(source.LocalIncarnationToken)) == true ||
         state.SelectedSaved is { AccountCurrent: true, SourceOriginMatchesCurrentDatabase: true } saved &&
            saved.Entry.AccountId == input.AccountId && saved.Entry.AccountIncarnationId == input.Incarnation);
    public bool CanEditFutureMailRouting => MayReadObservedMailingLists &&
        ObservedMailingListsDisplay is { Busy: false, FutureRouting: not null } &&
        Volatile.Read(ref mailSubscriptionMutationTail)?.IsCompleted != false;
    public IReadOnlyList<ObservedMailingListSource> FutureMailRoutingSources =>
        FutureMailRoutingDisplay?.Sources ?? Array.Empty<ObservedMailingListSource>();
    public string FutureMailRoutingAccountLabel => HasFutureMailRoutingSetupSource
        ? ObservedMailingListsDisplay.Input?.Account.Account?.Address ?? string.Empty
        : ShellLocalization["mail.future-routing.all-accounts"].Text;
    public string FutureMailRoutingListId => FutureMailRoutingDisplay?.Source?.ObservedListId ?? string.Empty;
    public string FutureMailRoutingSourceFolderLabel => FutureMailRoutingDisplay?.SourceFolder?.DisplayName ??
        ShellLocalization["mail.future-routing.source-unavailable"].Text;
    public string FutureMailRoutingStatus
    {
        get
        {
            if (FutureMailRoutingDisplay is not { } state) return string.Empty;
            if (!state.FutureMoveSelected && state.LastKnownResult is null && !state.CleanupNeedsAttention &&
                state.File is null && state.Catalogue is null && state.RecoveryTarget is null &&
                state.StopConfirmation is null && state.Selected is null) return string.Empty;
            return ShellLocalization[state.StatusKey].Text + (state.CleanupNeedsAttention
                ? Environment.NewLine + ShellLocalization["mail.future-routing.cleanup-detail"].Text : string.Empty);
        }
    }
    public string FutureMailRoutingFileStatus => FutureMailRoutingDisplay?.LastKnownResult is { } result &&
        result.Disposition is not MailFutureRoutingLifecycleDisposition.ActiveAcknowledged and not MailFutureRoutingLifecycleDisposition.RevokedAcknowledged
        ? result.FileKnowledge switch
        {
            MailFutureRoutingFileKnowledge.BaseInitializedKnown => ShellLocalization["mail.future-routing.initialization-known"].Text,
            MailFutureRoutingFileKnowledge.EnabledDefinitionKnown => ShellLocalization["mail.future-routing.policy-known"].Text,
            MailFutureRoutingFileKnowledge.DisabledDefinitionKnown => ShellLocalization["mail.future-routing.disable-known"].Text,
            MailFutureRoutingFileKnowledge.PublicationUnconfirmed =>
                (result.BaseInitializationKnown ? ShellLocalization["mail.future-routing.initialization-known"].Text + Environment.NewLine : string.Empty) +
                ShellLocalization["mail.future-routing.file-unconfirmed"].Text,
            _ when result.InitialFileWriteEntered || result.PublicationWriteEntered => ShellLocalization["mail.future-routing.file-unconfirmed"].Text,
            _ => string.Empty
        } : string.Empty;
    public IReadOnlyList<MailFutureRoutingRowPresentation> FutureMailRoutingRows =>
        FutureMailRoutingDisplay?.Rows ?? Array.Empty<MailFutureRoutingRowPresentation>();
    public bool HasSelectedFutureMailRoutingRow => FutureMailRoutingDisplay?.Selected is not null;
    public bool IsFutureMailRoutingStopConfirmationOpen => FutureMailRoutingDisplay?.StopConfirmation is not null;
    public string FutureMailRoutingSelectedStatus => FutureMailRoutingDisplay?.Selected is { } row
        ? ShellLocalization.Format("mail.future-routing.selected-status", [
            ShellLocalization[FutureMailRoutingPhaseKey(row.Activation.Phase)].Text,
            row.Activation.SourceFolderProviderPath, row.Activation.DestinationFolderProviderPath]).Text
        : string.Empty;
    public string FutureMailRoutingCoverage
    {
        get
        {
            if (FutureMailRoutingDisplay?.Catalogue?.Rows is not { } page) return string.Empty;
            if (page.Items.Count == 0) return ShellLocalization.FormatValues(
                "mail.future-routing.empty-page", [page.Total]).Text;
            return ShellLocalization.FormatValues("mail.future-routing.coverage",
                [page.Offset + 1, page.Offset + page.Items.Count, page.Total]).Text;
        }
    }
    public bool CanReviewFutureMailRouting => CanEditFutureMailRouting && FutureMailRoutingDisplay is { } state &&
        TryCaptureFutureMailRoutingScope(state, out _, out _);
    public string FutureMailRoutingChoiceHelp
    {
        get
        {
            if (FutureMailRoutingDisplay is not { Source: { } source, SourceFolder: { } from } state)
                return ShellLocalization["mail.future-routing.source-unavailable"].Text;
            if (state.Destination is not { } to) return ShellLocalization["mail.future-routing.choose-destination"].Text;
            if (to.AccountId != source.AccountId) return ShellLocalization["mail.future-routing.same-account"].Text;
            if (to.FolderId == from.FolderId || to.ProviderPath == from.ProviderPath)
                return ShellLocalization["mail.future-routing.different-folder"].Text;
            return TryCaptureFutureMailRoutingScope(state, out _, out _)
                ? string.Empty : ShellLocalization["mail.future-routing.source-unavailable"].Text;
        }
    }
    public bool HasFutureMailRoutingReview => FutureMailRoutingDisplay is { } state &&
        (state.Review is not null || state.ExistingActiveReview is not null || state.CombinedConsent is not null);
    public bool CanConfirmFutureMailRouting => CanReviewFutureMailRouting && FutureMailRoutingDisplay is
        { Review: { } review, ActivationId: { Length: 32 } } state &&
        TryCaptureFutureMailRoutingScope(state, out var scope, out var source) &&
        review.ProposedRule.FutureListRoutingScope == scope && review.Preparation.Source == source;
    public string FutureMailRoutingReviewSummary
    {
        get
        {
            var state=FutureMailRoutingDisplay;
            var rule=state?.ExistingActiveReview?.Definition ?? state?.Review?.ProposedRule;
            var future=rule?.FutureListRoutingScope is { } scope
                ? ShellLocalization.Format("mail.future-routing.review-summary",[scope.ObservedListId,
                    scope.SourceFolderProviderPath,scope.DestinationFolderProviderPath,
                    ShellLocalization[rule.StopProcessing ? "mail.future-routing.stop-later-yes" : "mail.future-routing.stop-later-no"].Text]).Text
                : string.Empty;
            if(state?.CombinedConsent?.Current is not { } current)return future;
            var actionKey=current.Actions==MailSubscriptionCurrentActions.MarkReadAndMove ? "read-then-move" :
                current.Actions==MailSubscriptionCurrentActions.MarkRead ? "mark-read" : "move";
            var present=ShellLocalization["mail.subscription-actions."+actionKey].Text+Environment.NewLine+LargeExistingListProgress;
            return future.Length==0 ? present : present+Environment.NewLine+future;
        }
    }
    public string FutureMailRoutingConfirmCaption => ShellLocalization[
        FutureMailRoutingDisplay?.RecoveryTarget is not null ? "mail.future-routing.confirm-recovery" : "mail.future-routing.confirm"].Text;
    public bool CanRefreshFutureMailRouting => MayReadObservedMailingLists &&
        ObservedMailingListsDisplay is { Busy: false, FutureRouting: not null };
    public bool CanReadPreviousFutureMailRoutingPage => CanRefreshFutureMailRouting &&
        FutureMailRoutingDisplay?.Catalogue?.Rows.Offset > 0;
    public bool CanReadNextFutureMailRoutingPage => CanRefreshFutureMailRouting &&
        FutureMailRoutingDisplay?.Catalogue?.Rows is { } page && page.Items.Count > 0 &&
        page.Offset <= int.MaxValue - MailSubscriptionPageSize && (long)page.Offset + page.Items.Count < page.Total;
    public bool CanReconcileFutureMailRouting => CanEditFutureMailRouting &&
        FutureMailRoutingDisplay is { Selected: not null };
    public bool CanStopFutureMailRouting => CanReconcileFutureMailRouting &&
        FutureMailRoutingDisplay?.Selected?.Activation.Phase != MailFutureRoutingPhase.Revoked;
    public bool CanConfirmStopFutureMailRouting => CanStopFutureMailRouting && FutureMailRoutingDisplay is
        { File: not null, StopConfirmation: { } armed, Selected: { } selected } && ReferenceEquals(armed, selected);
    public bool CanReviewFutureMailRoutingRecovery => CanReviewFutureMailRouting &&
        FutureMailRoutingDisplay is { Selected.Activation.Phase: MailFutureRoutingPhase.Prepared or MailFutureRoutingPhase.Held };

    private static MailFutureRoutingPresentation ClearFutureMailRoutingReview(MailFutureRoutingPresentation state) =>
        state with { CombinedConsent = null, Review = null, ExistingActiveReview = null, ActivationId = null, RecoveryTarget = null, StopConfirmation = null, File = null,
            LastKnownResult = null, CleanupNeedsAttention = false,
            StatusKey = state.Sources.Count > 0 ? "mail.future-routing.choose" : "mail.future-routing.ready" };

    public ObservedMailingListSource? SelectedFutureMailRoutingSource
    {
        get => FutureMailRoutingDisplay?.Source;
        set
        {
            var prior = FutureMailRoutingDisplay;
            if (!CanEditFutureMailRouting || prior is null || value is null ||
                ReferenceEquals(prior.Source, value) || !prior.Sources.Any(item => ReferenceEquals(item, value))) return;
            ChangeObservedMailingListsPresentation(state => state with { FutureRouting =
                CaptureFutureMailRoutingFolderChoices(RevokeSubscriptionCombinedConsent(prior), value, prior.Destination) });
        }
    }

    public FolderMoveTargetViewModel? SelectedFutureMailRoutingDestination
    {
        get => FutureMailRoutingDisplay?.Destination;
        set
        {
            var prior = FutureMailRoutingDisplay;
            if (!CanEditFutureMailRouting || prior is null || ReferenceEquals(prior.Destination, value)) return;
            var captured = CaptureFutureMailRoutingFolderChoices(RevokeSubscriptionCombinedConsent(prior), prior.Source, value);
            ChangeObservedMailingListsPresentation(state => state with { FutureRouting = captured });
        }
    }

    public bool FutureMailRoutingStopProcessing
    {
        get => FutureMailRoutingDisplay?.StopProcessing ?? false;
        set
        {
            var prior = FutureMailRoutingDisplay;
            if (!CanEditFutureMailRouting || prior is null || prior.StopProcessing == value) return;
            ChangeObservedMailingListsPresentation(state => state with { FutureRouting =
                RevokeSubscriptionCombinedConsent(prior) with { StopProcessing = value } });
        }
    }

    public MailFutureRoutingRowPresentation? SelectedFutureMailRoutingRow
    {
        get => FutureMailRoutingDisplay?.Selected;
        set
        {
            var prior = FutureMailRoutingDisplay;
            if (!CanEditFutureMailRouting || prior?.Catalogue is not { } observation || value is null ||
                value.DatabaseEpoch != observation.DatabaseEpoch || !prior.Rows.Any(item => ReferenceEquals(item, value))) return;
            if (prior.Selected?.DatabaseEpoch == value.DatabaseEpoch &&
                ReferenceEquals(prior.Selected.Activation, value.Activation)) return;
            ChangeObservedMailingListsPresentation(state => state with { FutureRouting =
                ClearFutureMailRoutingReview(prior) with { Selected = value, StopConfirmation = null } });
        }
    }

    private static string FutureMailRoutingPhaseKey(MailFutureRoutingPhase phase) => phase switch
    {
        MailFutureRoutingPhase.Prepared => "mail.future-routing.phase.prepared",
        MailFutureRoutingPhase.Active => "mail.future-routing.phase.active",
        MailFutureRoutingPhase.Held => "mail.future-routing.phase.held",
        MailFutureRoutingPhase.Revoked => "mail.future-routing.phase.revoked",
        MailFutureRoutingPhase.ImportedInert => "mail.future-routing.phase.imported",
        _ => "mail.future-routing.phase.unknown"
    };

    private MailFutureRoutingPresentation CaptureFutureMailRoutingFolderChoices(
        MailFutureRoutingPresentation prior, ObservedMailingListSource? source,
        FolderMoveTargetViewModel? requestedDestination)
    {
        // One scan per explicit choice, never a repeated binding-time aggregate
        // or second inventory. Getters later validate captured indices in O(1).
        FolderMoveTargetViewModel? sourceFolder = null; var sourceIndex = -1; var duplicateSource = false;
        var destinationIndex = -1; var duplicateDestination = false;
        for (var index = 0; index < MoveTargets.Count; index++)
        {
            var folder = MoveTargets[index];
            if (source is not null && folder.AccountId == source.AccountId && folder.FolderId == source.FolderId)
            {
                if (sourceFolder is not null) duplicateSource = true;
                else { sourceFolder = folder; sourceIndex = index; }
            }
            if (ReferenceEquals(folder, requestedDestination))
            {
                if (destinationIndex >= 0) duplicateDestination = true;
                else destinationIndex = index;
            }
        }
        if (duplicateSource) { sourceFolder = null; sourceIndex = -1; }
        if (duplicateDestination) destinationIndex = -1;
        return prior with { Source = source, SourceFolder = sourceFolder, SourceFolderIndex = sourceIndex,
            Destination = destinationIndex >= 0 ? requestedDestination : null, DestinationIndex = destinationIndex,
            FolderGeneration = folderLoadGeneration, FolderAccountRevision = Volatile.Read(ref folderAccountSelectionRevision),
            MailLoadGeneration = mailWorkspaceSession.LoadGeneration, Locale = ShellLocalization };
    }

    private bool OwnsMailSubscriptionSourceFolderChoice(MailFutureRoutingPresentation state) =>
        ReferenceEquals(state.Locale, ShellLocalization) && state.FolderGeneration == folderLoadGeneration &&
        state.FolderAccountRevision == Volatile.Read(ref folderAccountSelectionRevision) &&
        state.MailLoadGeneration == mailWorkspaceSession.LoadGeneration &&
        state.SourceFolderIndex >= 0 && state.SourceFolderIndex < MoveTargets.Count &&
        ReferenceEquals(MoveTargets[state.SourceFolderIndex], state.SourceFolder);

    private bool OwnsFutureMailRoutingFolderChoices(MailFutureRoutingPresentation state) =>
        OwnsMailSubscriptionSourceFolderChoice(state) &&
        state.DestinationIndex >= 0 && state.DestinationIndex < MoveTargets.Count &&
        ReferenceEquals(MoveTargets[state.DestinationIndex], state.Destination);

    private bool TryCaptureFutureMailRoutingScope(MailFutureRoutingPresentation state,
        out MailFutureListRoutingScope? scope, out SelectedOriginalMessageSource? source)
    {
        scope = null; source = null;
        var input = ObservedMailingListsDisplay.Input;
        if (!state.FutureMoveSelected || input is null || !OwnsFutureMailRoutingFolderChoices(state) ||
            state.Source is not { LocalIncarnationToken: { } incarnation } item ||
            !LocalArchiveGeneration.IsCanonical(incarnation) ||
            item.AccountId != input.AccountId || state.SourceFolder is not { ProviderPath: { } from } sourceFolder ||
            state.Destination is not { ProviderPath: { } to } destination ||
            sourceFolder.AccountId != input.AccountId || destination.AccountId != input.AccountId) return false;
        var candidate = new MailFutureListRoutingScope(input.AccountId, input.Incarnation, item.ObservedListId,
            sourceFolder.FolderId, from, destination.FolderId, to);
        if (!MailFutureRoutingLedgerStorageFormat.IsSupportedScope(candidate)) return false;
        scope = candidate;
        source = new(input.AccountId, input.Incarnation, item.MessageId, incarnation);
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanConfigureFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task ConfigureFutureMailRouting()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanConfigureFutureMailRouting || prior.Input is not { } input) return Task.CompletedTask;
        IReadOnlyList<ObservedMailingListSource> sources = prior.Selected?.Sources ?? Array.Empty<ObservedMailingListSource>();
        if (sources.Count == 0 && prior.SelectedSaved is { AccountCurrent: true, SourceOriginMatchesCurrentDatabase: true } saved)
        {
            var entry = saved.Entry;
            sources = Array.AsReadOnly(new[] { new ObservedMailingListSource(entry.AccountId, entry.SourceMessageId,
                entry.SourceFolderId, entry.ListId, entry.SourceMessageIncarnation, string.Empty,
                entry.ObservedAtUtc, HasKnownDate: false) });
        }
        var selected = sources.FirstOrDefault(item => item.AccountId == input.AccountId &&
            LocalArchiveGeneration.IsCanonical(item.LocalIncarnationToken));
        var future = CaptureFutureMailRoutingFolderChoices(new(sources, selected, null, -1, null, -1,
            false, folderLoadGeneration, Volatile.Read(ref folderAccountSelectionRevision),
            mailWorkspaceSession.LoadGeneration, ShellLocalization), selected, null);
        ChangeObservedMailingListsPresentation(state => state with { FutureRouting = future });
        return ReferenceEquals(FutureMailRoutingDisplay, future) ? ReadFutureMailRoutingPage(0) : Task.CompletedTask;
    }

    [RelayCommand]
    private void CloseFutureMailRouting()
    {
        if (!MayReadObservedMailingLists || FutureMailRoutingDisplay is null) return;
        observedMailingListsReads.RevokeCurrent();
        ChangeObservedMailingListsPresentation(state => state with { Busy = false, FutureRouting = null });
    }

    [RelayCommand(CanExecute = nameof(CanManageFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private async Task ManageFutureMailRouting()
    {
        // Use the actual existing inbox/lens route, never a detached Settings
        // store. The Settings intent/old scope remains read-only DATA.
        if (!CanManageFutureMailRouting) return;
        var requestedRule = PresentedFutureMailRule;
        OpenMailWorkspace();
        if (!CanOpenMailSubscriptions || !ReferenceEquals(requestedRule, PresentedFutureMailRule)) return;
        var account = CaptureSelectedAccountFlight();
        var navigation = CaptureCommunicationNavigationInputIntents();
        var view = mailWorkspaceSession.ViewGeneration;
        object? ownedStamp = null;
        bool Current() => OwnsSelectedAccountFlight(account, requireActor: false) &&
            navigation == CaptureCommunicationNavigationInputIntents() && view == mailWorkspaceSession.ViewGeneration &&
            ReferenceEquals(requestedRule, PresentedFutureMailRule) && ownedStamp is not null &&
            observedMailingListsPublication.IsCurrent(this, ownedStamp);
        await StartSavedMailSubscriptionsRead(0, keepMatches: false, captureOwnedStamp: stamp => ownedStamp = stamp).ConfigureAwait(false);
        Task? actualStatus = null;
        await PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!Current() || !CanOpenMailSubscriptions || ObservedMailingListsDisplay.Input is null) return false;
            var state = new MailFutureRoutingPresentation(Array.Empty<ObservedMailingListSource>(), null, null, -1,
                null, -1, false, folderLoadGeneration, Volatile.Read(ref folderAccountSelectionRevision),
                mailWorkspaceSession.LoadGeneration, ShellLocalization);
            ChangeObservedMailingListsPresentation(value => value with { FutureRouting = state });
            if (ReferenceEquals(FutureMailRoutingDisplay, state)) actualStatus = ReadFutureMailRoutingPage(0);
            return true;
        }, CancellationToken.None,
            retainCompletionFailure: error => Interlocked.CompareExchange(ref observedMailingListsPresentationFailure, error, null)).ConfigureAwait(false);
        if (actualStatus is not null) await actualStatus.ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanRefreshFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task RefreshFutureMailRouting() => ReadFutureMailRoutingPage(0);
    [RelayCommand(CanExecute = nameof(CanReadPreviousFutureMailRoutingPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadPreviousFutureMailRoutingPage() => !CanReadPreviousFutureMailRoutingPage ? Task.CompletedTask :
        ReadFutureMailRoutingPage(Math.Max(0, FutureMailRoutingDisplay!.Catalogue!.Rows.Offset - MailSubscriptionPageSize));
    [RelayCommand(CanExecute = nameof(CanReadNextFutureMailRoutingPage), FlowExceptionsToTaskScheduler = true)]
    private Task ReadNextFutureMailRoutingPage() => !CanReadNextFutureMailRoutingPage ? Task.CompletedTask :
        ReadFutureMailRoutingPage(FutureMailRoutingDisplay!.Catalogue!.Rows.Offset + MailSubscriptionPageSize);

    private sealed record FutureRoutingReadProjection(MailFutureRoutingPresentation State, Exception? Failure = null);

    private async Task<FutureRoutingReadProjection> ReadFutureMailRoutingProjectionAsync(
        MailFutureRoutingPresentation prior, int offset, CancellationToken token)
    {
        var actualStatus = mailRuleService.ReadFutureRoutingStatusAsync(new(prior.Source?.AccountId),
            new PageRequest(offset, MailSubscriptionPageSize), token);
        var observed = await actualStatus.ConfigureAwait(false);
        if (observed?.Rows.Items.Count > MailSubscriptionPageSize)
            throw new InvalidOperationException("The future-routing page exceeded its original requested bound.");
        var rows = observed is null ? Array.Empty<MailFutureRoutingRowPresentation>() : observed.Rows.Items.Select(value =>
            new MailFutureRoutingRowPresentation(observed.DatabaseEpoch, value,
                // Immutable original language captured before the read; a later
                // language assignment revokes publication of this whole page.
                prior.Locale[FutureMailRoutingPhaseKey(value.Phase)].Text)).ToArray();
        var selectedId = prior.ActivationId ?? prior.Selected?.Activation.Id;
        var next = ClearFutureMailRoutingReview(prior) with { Catalogue = observed, Rows = Array.AsReadOnly(rows),
            Selected = selectedId is null ? null : rows.FirstOrDefault(item => item.Activation.Id == selectedId),
            StatusKey = observed is null ? "mail.future-routing.held" : "mail.future-routing.ready" };
        return new(next);
    }

    private Task ReadFutureMailRoutingPage(int offset)
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanRefreshFutureMailRouting || prior.FutureRouting is not { } future || offset < 0) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.loading", false,
            async token => await ReadFutureMailRoutingProjectionAsync(ClearFutureMailRoutingReview(future), offset, token).ConfigureAwait(false));
    }

    [RelayCommand(CanExecute = nameof(CanReviewFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewFutureMailRouting() => StartFutureMailRoutingReview(recovery: false);
    [RelayCommand(CanExecute = nameof(CanReviewFutureMailRoutingRecovery), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewFutureMailRoutingRecovery() => StartFutureMailRoutingReview(recovery: true);

    private Task StartFutureMailRoutingReview(bool recovery)
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanReviewFutureMailRouting || recovery && !CanReviewFutureMailRoutingRecovery ||
            prior.FutureRouting is not { } future) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.reviewing", false,
            token => ReadFutureMailRoutingReviewAsync(future, recovery, token), requiresFolderContext: true);
    }

    // Both confirmation surfaces use this same original review owner. A review
    // never publishes a policy or starts current-message work.
    private async Task<FutureRoutingReadProjection> ReadFutureMailRoutingReviewAsync(
        MailFutureRoutingPresentation future, bool recovery, CancellationToken token, bool allowExistingActive=false)
    {
        if (!TryCaptureFutureMailRoutingScope(future, out var scope, out var source) || scope is null || source is null)
            return new(ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.changed" });
        var recovering = recovery ? future.Selected : null;
        var localizedName = future.Locale["mail.future-routing.setup-name"].Text;
        var proposed = new MailRuleDefinition(future.DraftRuleId, localizedName, int.MaxValue, false,
            MailRuleMatchField.ExactFutureListId, string.Empty, MailRuleActionKind.MoveToFolder,
            null, null, null, null, future.StopProcessing) { FutureListRoutingScope = scope };
        var selectedAccount = await accountConfigurationStore.CaptureCurrentSelectionAsync(scope.AccountId, token).ConfigureAwait(false);
        if (selectedAccount.Identity.AccountIncarnationId != scope.AccountIncarnationId || selectedAccount.Identity.AccountId != scope.AccountId)
            return new(ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.changed" });
        var requested = proposed;
        if (recovering is not null)
        {
            if (recovering.Activation.Scope != scope) return new(ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.changed" });
            var file = await mailRuleService.ReadFutureRoutingFileBaseAsync(token).ConfigureAwait(false);
            // The existing historical file may contain many legacy rows;
            // never scan it on the actor or copy the whole array again.
            var originals = await Task.Run(() => file.Rules.Where(rule => rule.Id == recovering.Activation.RuleId)
                .Take(2).ToArray(), token).ConfigureAwait(false);
            if (originals.Length != 1 || originals[0].MatchField != MailRuleMatchField.ExactFutureListId ||
                originals[0].FutureListRoutingScope != scope || originals[0].StopProcessing != future.StopProcessing)
                return new(ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.changed" });
            requested = originals[0] with { IsEnabled = false };
        }
        var actualReview=allowExistingActive && recovering is null
            ? mailRuleService.ReadSubscriptionFutureRoutingChoiceReviewAsync(requested,source,selectedAccount,token)
            : mailRuleService.ReadFutureRoutingPublicationBaseAsync(requested,source,selectedAccount,token);
        var observed=await actualReview.ConfigureAwait(false);
        if(observed.Disposition==MailFutureRoutingReviewDisposition.Complete && observed.ExistingActiveReview is { } existing)
        {
            if(!allowExistingActive || recovering is not null || observed.Review is not null ||
                existing.Source!=source || existing.Scope!=scope || existing.StopProcessing!=future.StopProcessing ||
                existing.Definition.MatchField!=MailRuleMatchField.ExactFutureListId ||
                existing.Definition.ActionKind!=MailRuleActionKind.MoveToFolder || !existing.Definition.IsEnabled ||
                existing.Definition.Id!=existing.RuleId || existing.Definition.FutureListRoutingScope!=scope)
                return new(ClearFutureMailRoutingReview(future) with {StatusKey="mail.future-routing.changed"});
            return new(ClearFutureMailRoutingReview(future) with {ExistingActiveReview=existing,
                ActivationId=existing.ActivationId,StatusKey="mail.future-routing.review-ready"});
        }
        if (observed.Disposition != MailFutureRoutingReviewDisposition.Complete || observed.Review is not { } review)
            return new(ClearFutureMailRoutingReview(future) with { StatusKey = observed.Disposition switch
            {
                MailFutureRoutingReviewDisposition.SourceChanged => "mail.future-routing.changed",
                MailFutureRoutingReviewDisposition.RulesCapacityHeld => "mail.future-routing.capacity-held",
                MailFutureRoutingReviewDisposition.RulesNeedReview => "mail.future-routing.rules-review",
                _ => "mail.future-routing.held"
            } });
        if (review.ProposedRule.Id != requested.Id || review.ProposedRule.MatchField != MailRuleMatchField.ExactFutureListId ||
            review.ProposedRule.ActionKind != MailRuleActionKind.MoveToFolder ||
            review.ProposedRule.StopProcessing != future.StopProcessing ||
            review.ProposedRule.FutureListRoutingScope != scope || review.Preparation.Source != source ||
            review.Preparation.ObservedListId != scope.ObservedListId)
            return new(ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.changed" });
        return new(ClearFutureMailRoutingReview(future) with { Review = review, RecoveryTarget = recovering,
            ActivationId = recovering?.Activation.Id ?? Guid.NewGuid().ToString("N"),
            StatusKey = "mail.future-routing.review-ready" });
    }

    [RelayCommand]
    private void CancelFutureMailRoutingReview()
    {
        if (!CanEditFutureMailRouting || FutureMailRoutingDisplay is not { } future) return;
        ChangeObservedMailingListsPresentation(state => state with { FutureRouting =
            ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.choose" } });
    }

    [RelayCommand(CanExecute = nameof(CanConfirmFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmFutureMailRouting()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanConfirmFutureMailRouting || prior.FutureRouting is not { Review: { } review, ActivationId: { } id } future)
            return Task.CompletedTask;
        var recovery = future.RecoveryTarget;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.publishing", true, async token =>
        {
            Task<MailFutureRoutingLifecycleResult> actual = recovery is null
                ? mailRuleService.PublishFutureRoutingDefinitionAsync(review, id, token)
                : mailRuleService.RecoverFutureRoutingPublicationAsync(review, id, recovery.Activation.Revision, token);
            var result = await actual.ConfigureAwait(false);
            return await ReadAfterFutureMailRoutingMutationAsync(future with { ActivationId = id }, result, token).ConfigureAwait(false);
        }, requiresFolderContext: true);
    }

    [RelayCommand(CanExecute = nameof(CanStopFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task RequestStopFutureMailRouting()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanStopFutureMailRouting || prior.FutureRouting is not { Selected: { } row } future) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.checking", false, async token =>
        {
            var file = await mailRuleService.ReadFutureRoutingFileBaseAsync(token).ConfigureAwait(false);
            return new(ClearFutureMailRoutingReview(future) with { File = file, StopConfirmation = row,
                StatusKey = "mail.future-routing.stop-confirmation" });
        });
    }

    [RelayCommand]
    private void CancelStopFutureMailRouting()
    {
        if (!CanEditFutureMailRouting || FutureMailRoutingDisplay is not { } future) return;
        ChangeObservedMailingListsPresentation(state => state with { FutureRouting = ClearFutureMailRoutingReview(future) });
    }

    [RelayCommand(CanExecute = nameof(CanConfirmStopFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmStopFutureMailRouting()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanConfirmStopFutureMailRouting || prior.FutureRouting is not { File: { } file, StopConfirmation: { } row } future)
            return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.stopping", true, async token =>
        {
            var result = await mailRuleService.DisableFutureRoutingDefinitionAsync(file, row.Activation.Id,
                row.Activation.Revision, token).ConfigureAwait(false);
            return await ReadAfterFutureMailRoutingMutationAsync(future, result, token).ConfigureAwait(false);
        });
    }

    [RelayCommand(CanExecute = nameof(CanReconcileFutureMailRouting), FlowExceptionsToTaskScheduler = true)]
    private Task ReconcileFutureMailRouting()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanReconcileFutureMailRouting || prior.FutureRouting is not { Selected: { } row } future) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.future-routing.checking", true, async token =>
        {
            var file = await mailRuleService.ReadFutureRoutingFileBaseAsync(token).ConfigureAwait(false);
            // No provider login is manufactured to inspect/reconcile a saved
            // policy. A new activation/recovery needs its separate real review.
            var result = await mailRuleService.ReconcileFutureRoutingLifecycleAsync(file, row.Activation.Id,
                row.Activation.Revision, null, token).ConfigureAwait(false);
            return await ReadAfterFutureMailRoutingMutationAsync(future, result, token).ConfigureAwait(false);
        });
    }

    private async Task<FutureRoutingReadProjection> ReadAfterFutureMailRoutingMutationAsync(
        MailFutureRoutingPresentation prior, MailFutureRoutingLifecycleResult result, CancellationToken token)
    {
        var known = ClearFutureMailRoutingReview(prior) with { Catalogue = null, Rows = Array.Empty<MailFutureRoutingRowPresentation>(),
            Selected = null, LastKnownResult = result, StatusKey = FutureMailRoutingResultKey(result) };
        try
        {
            var refreshed = await ReadFutureMailRoutingProjectionAsync(prior, 0, token).ConfigureAwait(false);
            return new(refreshed.State with { LastKnownResult = result, StatusKey = FutureMailRoutingResultKey(result) }, refreshed.Failure);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(known with { StatusKey = result.Disposition is MailFutureRoutingLifecycleDisposition.ActiveAcknowledged or
                MailFutureRoutingLifecycleDisposition.RevokedAcknowledged ? "mail.future-routing.known-refresh-held" : FutureMailRoutingResultKey(result) }, error);
        }
    }

    private static string FutureMailRoutingResultKey(MailFutureRoutingLifecycleResult value)
    {
        if (value.FileKnowledge == MailFutureRoutingFileKnowledge.PublicationUnconfirmed || value.Disposition is
            MailFutureRoutingLifecycleDisposition.PublicationUnconfirmed or MailFutureRoutingLifecycleDisposition.SqlCommitUnconfirmed)
            return "mail.future-routing.uncertain";
        return value.Disposition switch
        {
            MailFutureRoutingLifecycleDisposition.ActiveAcknowledged => "mail.future-routing.saved",
            MailFutureRoutingLifecycleDisposition.RevokedAcknowledged or MailFutureRoutingLifecycleDisposition.Revoked => "mail.future-routing.stopped",
            MailFutureRoutingLifecycleDisposition.PreparedHeld => "mail.future-routing.prepared",
            MailFutureRoutingLifecycleDisposition.ImportedInert => "mail.future-routing.imported",
            MailFutureRoutingLifecycleDisposition.DefinitionChanged or MailFutureRoutingLifecycleDisposition.SourceChanged => "mail.future-routing.changed",
            MailFutureRoutingLifecycleDisposition.CapacityHeld => "mail.future-routing.capacity-held",
            _ when value.BaseInitializationKnown => "mail.future-routing.initialization-known",
            _ => "mail.future-routing.held"
        };
    }

    // Called by the original folder publisher before its first collection
    // callback. This retires confirmation, never the retained physical Task.
    private bool InvalidateFutureMailRoutingFolderChoices(Func<bool> owns)
    {
        if (!owns()) return false;
        if (observedMailingListsPublication is null) return owns();
        var original = observedMailingListsPublication.Read();
        if (original.Value is not { FutureRouting: { } future, Input: { } input } state) return owns();
        if (future.Sources.Count == 0) return owns();
        if (!OwnsObservedMailingListsInput(input)) return owns();
        observedMailingListsReads.RevokeCurrent();
        if (!owns() || !observedMailingListsPublication.IsCurrentValue(this, original)) return owns();
        if (!observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return owns();
        bool Current() => owns() && MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            observedMailingListsPublication.IsCurrent(this, stamp);
        var invalid = ClearFutureMailRoutingReview(future) with { SourceFolder = null, SourceFolderIndex = -1,
            Destination = null, DestinationIndex = -1, FolderGeneration = -1, StatusKey = "mail.future-routing.changed" };
        _ = PublishObservedMailingLists(stamp, state with { Stamp = stamp, Busy = false, FutureRouting = invalid }, Current);
        return owns();
    }

    private bool NotifyFutureMailRoutingLocalization(Func<bool> owns)
    {
        bool Held() { MarkAppearanceNotificationDebt(LanguageNotificationDebt); return false; }
        if (!owns()) return Held();
        if (observedMailingListsPublication is null) return owns();
        var original = observedMailingListsPublication.Read();
        if (original.Value is not { FutureRouting: { } future, Input: { } input } state ||
            ReferenceEquals(future.Locale, ShellLocalization)) return owns();
        observedMailingListsReads.RevokeCurrent();
        var localizedInput = input with { Localization = ShellLocalization };
        if (!owns()) return Held();
        if (!observedMailingListsPublication.IsCurrentValue(this, original) || !OwnsObservedMailingListsInput(localizedInput)) return owns();
        if (!observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Held();
        bool Current() => owns() && MayReadObservedMailingLists && OwnsObservedMailingListsInput(localizedInput) &&
            observedMailingListsPublication.IsCurrent(this, stamp);
        var localized = ClearFutureMailRoutingReview(future) with { Locale = ShellLocalization,
            Catalogue = null, Rows = Array.Empty<MailFutureRoutingRowPresentation>(), Selected = null,
            StatusKey = "mail.future-routing.changed", ExistingMove = null };
        return PublishObservedMailingLists(stamp, state with { Stamp = stamp, Input = localizedInput,
            Busy = false, FutureRouting = localized, LocalMetrics = null, LocalMetricsVersion = null,
            LocalMetricsLocalization = null }, Current) && owns() || Held();
    }

    // The actual original producer, publication, tail and close remain the only
    // owners. This helper adapts presentation; it issues no file/SQL authority.
    private Task StartFutureMailRoutingOperation(ObservedMailingListsPresentation prior,
        string workingKey, bool mutation,
        Func<CancellationToken, Task<FutureRoutingReadProjection>> operation, bool requiresFolderContext = false,
        bool existingMoveOperation = false,
        Func<object, Task>? notifyExistingMoveMutationSettled = null)
    {
        if (!MayReadObservedMailingLists || prior.Busy || prior.FutureRouting is not { } future ||
            prior.Input is not { } input || !ReferenceEquals(future.Locale, ShellLocalization) ||
            (mutation && Volatile.Read(ref mailSubscriptionMutationTail)?.IsCompleted == false) ||
            !observedMailingListsPublication.TryBegin(this, out var stamp) || stamp is null) return Task.CompletedTask;
        bool FolderContext() => !requiresFolderContext || future.FolderGeneration == Volatile.Read(ref folderLoadGeneration) &&
            future.FolderAccountRevision == Volatile.Read(ref folderAccountSelectionRevision) &&
            future.MailLoadGeneration == mailWorkspaceSession.LoadGeneration;
        bool Current() => MayReadObservedMailingLists && OwnsObservedMailingListsInput(input) &&
            ReferenceEquals(future.Locale, ShellLocalization) && FolderContext() && observedMailingListsPublication.IsCurrent(this, stamp);
        var staged = existingMoveOperation
            ? future with { CombinedConsent = null, Review = null, ExistingActiveReview = null, ActivationId = null, RecoveryTarget = null, StopConfirmation = null,
                ExistingMove = future.ExistingMove is { } existing ? existing with { StatusKey = workingKey } : null }
            : ClearFutureMailRoutingReview(future) with { StatusKey = workingKey };
        if (mutation) staged = staged with { Catalogue = null, Rows = Array.Empty<MailFutureRoutingRowPresentation>(), Selected = null };
        var preparing = prior with { Busy = true, Stamp = stamp, FutureRouting = staged };
        if (!PublishObservedMailingLists(stamp, preparing, Current) || !Current()) return Task.CompletedTask;
        var start = observedMailingListsReads.TryStartLatest(async flight =>
        {
            bool Owns() => flight.IsCurrent && !flight.Token.IsCancellationRequested && OwnsObservedMailingListsInput(input) &&
                ReferenceEquals(future.Locale, ShellLocalization) && FolderContext() && observedMailingListsPublication.IsCurrent(this, stamp);
            MailFutureRoutingPresentation settled = preparing.FutureRouting!;
            Exception? knownOperationFailure = null;
            var notifyMutationCompletion = false;
            try
            {
                if (!Owns()) return;
                FutureRoutingReadProjection? result = null;
                if (mutation)
                {
                    // No await precedes this existing actor-owned action gate.
                    // Its body retains the entire unwrapped actual operation.
                    await RunMailRulesActionAsync(async () =>
                    {
                        if (!Owns()) return;
                        Task<FutureRoutingReadProjection> actual = operation(CancellationToken.None);
                        Volatile.Write(ref mailSubscriptionMutationTail, actual);
                        result = await actual.ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    if (result is null) result = new(notifyExistingMoveMutationSettled is null
                        ? settled with { StatusKey = "mail.future-routing.held" }
                        : HoldUnenteredLargeExistingListOperation(settled));
                }
                else
                {
                    await JoinPriorMailSubscriptionMutationAsync().ConfigureAwait(false);
                    if (!Owns()) return;
                    result = await operation(flight.Token).ConfigureAwait(false);
                }
                settled = result.State;
                if (mutation)
                {
                    // Preserve the actual first result before any fallible UI
                    // publication, also for a future-only combined action.
                    knownOperationFailure = result.Failure;
                    notifyMutationCompletion = notifyExistingMoveMutationSettled is not null;
                }
                await PublishMailSubscriptionProjectionAsync(stamp, preparing with { Busy = false, FutureRouting = settled },
                    Owns, mutation ? CancellationToken.None : flight.Token).ConfigureAwait(false);
                if (result.Failure is { } error) ExceptionDispatchInfo.Capture(error).Throw();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (mutation)
                {
                    knownOperationFailure = knownOperationFailure is { } first && !ReferenceEquals(first, error)
                        ? new AggregateException(first, error) : error;
                    notifyMutationCompletion = notifyExistingMoveMutationSettled is not null;
                }
                var lifecycle = error as MailFutureRoutingLifecycleException;
                var known = lifecycle?.PartialResult ?? settled.LastKnownResult;
                var key = lifecycle is not null ? FutureMailRoutingResultKey(lifecycle.PartialResult) :
                    settled.LastKnownResult is not null ? settled.StatusKey :
                    error is MailFutureRoutingAcknowledgedCleanupException ? "mail.future-routing.cleanup-held" :
                    mutation ? "mail.future-routing.uncertain" : "mail.future-routing.held";
                var failed = existingMoveOperation
                    ? settled with { CombinedConsent = null, ExistingMove = settled.ExistingMove is { } existing
                        ? existing with { Approval = null, StatusKey = mutation
                            ? ExistingListMoveFailureKey(existing) : "mail.existing-list-move.held" } : null }
                    : ClearFutureMailRoutingReview(settled) with { StatusKey = key, LastKnownResult = known,
                        CleanupNeedsAttention = lifecycle?.CleanupFailures.Count > 0 };
                try
                {
                    await PublishMailSubscriptionProjectionAsync(stamp, preparing with { Busy = false,
                        FutureRouting = failed },
                        Owns, CancellationToken.None).ConfigureAwait(false);
                }
                finally { ExceptionDispatchInfo.Capture(knownOperationFailure ?? error).Throw(); }
            }
            finally
            {
                if (notifyMutationCompletion)
                {
                    // This original producer still owns the awaited callback.
                    // The joined mutation/Move tasks supply terminal facts;
                    // folder-generation invalidation cannot strand Finishing.
                    try { await notifyExistingMoveMutationSettled!(stamp).ConfigureAwait(false); }
                    catch (Exception notificationError) when (notificationError is not OutOfMemoryException)
                    {
                        if (knownOperationFailure is not null)
                            throw new AggregateException(knownOperationFailure, notificationError);
                        throw;
                    }
                }
            }
        });
        if (start.Producer is { } actual) return actual;
        if (Current()) _ = PublishObservedMailingLists(stamp, prior with { Stamp = stamp,
            FutureRouting = notifyExistingMoveMutationSettled is null
                ? ClearFutureMailRoutingReview(future) with { StatusKey = "mail.future-routing.held" }
                : HoldUnenteredLargeExistingListOperation(future with { CombinedConsent = null }) }, Current);
        return Task.CompletedTask;
    }
}

// Immutable read-only presentation, never a lifecycle mutation capability.
public sealed record MailFutureRoutingRowPresentation(string DatabaseEpoch,
    MailFutureRoutingActivation Activation, string Status)
{
    public override string ToString() => Activation.ObservedListId;
}
