// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // One immutable user review. Its references are DATA; the original file,
    // account, complete-parent and row owners still admit each actual effect.
    private sealed record SubscriptionActionsConsent(
        MailFutureRoutingPresentation Choices, SubscriptionCurrentActionsOperand? Current);

    public bool CanReviewSubscriptionActions => CanEditFutureMailRouting &&
        !cleaningExactMoveActive && !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        FutureMailRoutingDisplay is { } future &&
        TryCaptureSubscriptionActionsReviewInput(future, out _);

    public bool CanConfirmSubscriptionActions => CanEditFutureMailRouting &&
        !cleaningExactMoveActive && !IsBulkActionRunning && !IsAccountLifecycleBusy &&
        FutureMailRoutingDisplay?.CombinedConsent is { } consent &&
        OwnsSubscriptionActionsChoices(consent) &&
        (!consent.Choices.FutureMoveSelected || HasMatchingSubscriptionFutureReview(consent.Choices));

    public string SubscriptionActionsReviewCaption => ShellLocalization["mail.subscription-actions.review"].Text;
    public string SubscriptionActionsConfirmCaption => ShellLocalization["mail.subscription-actions.confirm"].Text;

    private bool TryCaptureSubscriptionActionsReviewInput(MailFutureRoutingPresentation future,
        out SubscriptionCurrentActionsOperand? current)
    {
        current = null;
        var actions = future.ExistingMove?.CurrentActions ?? MailSubscriptionCurrentActions.None;
        if (actions != MailSubscriptionCurrentActions.None &&
            (!MailSubscriptionCurrentActionsFormat.IsActions(actions) ||
             !TryCaptureSubscriptionCurrentActionsOperand(out current) || current is null)) return false;
        if (!future.FutureMoveSelected) return current is not null;
        if (!TryCaptureFutureMailRoutingScope(future, out var scope, out _) || scope is null) return false;
        return current is null || SameSubscriptionActionsSource(current, scope);
    }

    private static bool SameSubscriptionActionsSource(SubscriptionCurrentActionsOperand current,
        MailFutureListRoutingScope future)
    {
        var scope = current.Context.Scope;
        return scope.AccountId == future.AccountId &&
            scope.ExpectedAccountIncarnationId == future.AccountIncarnationId &&
            scope.SourceFolderId == future.SourceFolderId && scope.ObservedListId == future.ObservedListId &&
            current.Context.SourceFolder.ProviderPath == future.SourceFolderProviderPath;
    }

    private bool HasMatchingSubscriptionFutureReview(MailFutureRoutingPresentation choices)
    {
        if(choices.ActivationId is not {Length:32} ||
            !TryCaptureFutureMailRoutingScope(choices,out var scope,out var source))return false;
        if(choices.ExistingActiveReview is { } existing)
            return choices.Review is null && choices.RecoveryTarget is null &&
                existing.ActivationId==choices.ActivationId && existing.Scope==scope && existing.Source==source &&
                existing.StopProcessing==choices.StopProcessing;
        return choices.Review is { } review && review.ProposedRule.FutureListRoutingScope==scope &&
            review.Preparation.Source==source && review.ProposedRule.StopProcessing==choices.StopProcessing;
    }

    // Review and activation fields are consumed by the original mutation phase.
    // Compare choices and the actual current parent, not a staged UI busy flag.
    private bool OwnsSubscriptionActionsChoices(SubscriptionActionsConsent consent)
    {
        if (FutureMailRoutingDisplay is not { } live) return false;
        var selected = consent.Choices;
        if (!ReferenceEquals(live.Locale, selected.Locale) || !ReferenceEquals(selected.Locale, ShellLocalization) ||
            live.FutureMoveSelected != selected.FutureMoveSelected || live.StopProcessing != selected.StopProcessing ||
            !ReferenceEquals(live.Source, selected.Source) || !ReferenceEquals(live.SourceFolder, selected.SourceFolder) ||
            live.SourceFolderIndex != selected.SourceFolderIndex ||
            !ReferenceEquals(live.Destination, selected.Destination) || live.DestinationIndex != selected.DestinationIndex ||
            live.FolderGeneration != selected.FolderGeneration || live.FolderAccountRevision != selected.FolderAccountRevision ||
            live.MailLoadGeneration != selected.MailLoadGeneration || !OwnsMailSubscriptionSourceFolderChoice(live) ||
            (live.ExistingMove?.CurrentActions ?? MailSubscriptionCurrentActions.None) !=
                (selected.ExistingMove?.CurrentActions ?? MailSubscriptionCurrentActions.None)) return false;
        if (consent.Current is { } current && !OwnsCapturedSubscriptionCurrentActions(current)) return false;
        return !selected.FutureMoveSelected || OwnsFutureMailRoutingFolderChoices(live) &&
            TryCaptureFutureMailRoutingScope(live, out var actual, out var source) &&
            actual == (selected.ExistingActiveReview?.Scope ?? selected.Review?.ProposedRule.FutureListRoutingScope) &&
            source == (selected.ExistingActiveReview?.Source ?? selected.Review?.Preparation.Source) &&
            (consent.Current is null || SameSubscriptionActionsSource(consent.Current, actual!));
    }

    [RelayCommand(CanExecute = nameof(CanReviewSubscriptionActions), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewSubscriptionActions()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanReviewSubscriptionActions || prior.FutureRouting is not { } future ||
            !TryCaptureSubscriptionActionsReviewInput(future, out var current)) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.subscription-actions.reviewing", false, async token =>
        {
            var state = future with { CombinedConsent = null };
            if (state.FutureMoveSelected)
            {
                var observed = await ReadFutureMailRoutingReviewAsync(state, state.RecoveryTarget is not null, token, allowExistingActive:true).ConfigureAwait(false);
                state = observed.State with { LastKnownResult = future.LastKnownResult,
                    CleanupNeedsAttention = future.CleanupNeedsAttention };
                if (observed.Failure is not null || !HasMatchingSubscriptionFutureReview(state)) return new(state, observed.Failure);
            }
            else state = state with { Review = null, ExistingActiveReview = null, ActivationId = null, RecoveryTarget = null };
            var consent = new SubscriptionActionsConsent(state, current);
            if (!OwnsSubscriptionActionsChoices(consent))
                return new(state with { StatusKey = "mail.subscription-actions.held" });
            return new(state with { CombinedConsent = consent, StatusKey = "mail.subscription-actions.review-ready" });
        }, requiresFolderContext: true, existingMoveOperation: true);
    }

    [RelayCommand(CanExecute = nameof(CanConfirmSubscriptionActions), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmSubscriptionActions()
    {
        var prior = ObservedMailingListsDisplay;
        if (!CanConfirmSubscriptionActions || prior.FutureRouting is not { CombinedConsent: { } consent })
            return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, "mail.subscription-actions.publishing", true,
            token => ExecuteSubscriptionActionsAsync(consent, token), requiresFolderContext: true, existingMoveOperation: true,
            notifyExistingMoveMutationSettled: consent.Current is null ? null : NotifyKnownLargeExistingListTailSettledAsync);
    }

    private async Task<FutureRoutingReadProjection> ExecuteSubscriptionActionsAsync(
        SubscriptionActionsConsent consent, CancellationToken token)
    {
        var state = consent.Choices with { CombinedConsent = null, Review = null, ExistingActiveReview = null, ActivationId = null,
            RecoveryTarget = null, StopConfirmation = null };
        if (!OwnsSubscriptionActionsChoices(consent))
            return new(state with { StatusKey = "mail.subscription-actions.current-not-entered" });
        MailFutureRoutingLifecycleResult? futureResult = null;
        var existingFutureVerified=false;
        if (consent.Choices.FutureMoveSelected)
        {
            var choices = consent.Choices;
            if (!HasMatchingSubscriptionFutureReview(choices))
                return new(state with { StatusKey = "mail.subscription-actions.current-not-entered" });
            try
            {
                // Fully await the actual selected original publisher and its
                // retirement before any current-message entry is possible.
                if(choices.ExistingActiveReview is { } existing)
                {
                    var checkedExisting=await mailRuleService.RevalidateExistingFutureRoutingAsync(existing,token).ConfigureAwait(false);
                    futureResult=checkedExisting.Lifecycle;
                    existingFutureVerified=checkedExisting.CurrentActiveVerified &&
                        IsVerifiedExistingSubscriptionFuture(existing,futureResult);
                }
                else
                {
                    var actual=choices.RecoveryTarget is { } recovery
                        ? mailRuleService.RecoverFutureRoutingPublicationAsync(choices.Review!,choices.ActivationId!,recovery.Activation.Revision,token)
                        : mailRuleService.PublishFutureRoutingDefinitionAsync(choices.Review!,choices.ActivationId!,token);
                    futureResult=await actual.ConfigureAwait(false);
                }
                state=state with {LastKnownResult=futureResult,CleanupNeedsAttention=false,
                    StatusKey=existingFutureVerified ? "mail.subscription-actions.existing-future-verified" : FutureMailRoutingResultKey(futureResult)};
            }
            catch (MailFutureRoutingLifecycleException error)
            {
                return new(state with { LastKnownResult = error.PartialResult,
                    CleanupNeedsAttention = error.CleanupFailures.Count != 0 ||
                        !error.ManagedRetirementReturned || !error.ManagedWriterRetirementConfirmed,
                    StatusKey = FutureMailRoutingResultKey(error.PartialResult) }, error);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return new(state with { StatusKey = "mail.future-routing.uncertain" }, error);
            }
            if (choices.ExistingActiveReview is not null ? !existingFutureVerified :
                !IsAcknowledgedSubscriptionFuture(consent.Choices, futureResult))
                return new(state);
        }
        Exception? failure = null;
        if (consent.Current is { } current)
        {
            // Closing/changing the source while the future owner was running
            // cannot reuse the earlier review as replacement current consent.
            if (!OwnsSubscriptionActionsChoices(consent))
                return new(state with { StatusKey = "mail.subscription-actions.current-not-entered" });
            try
            {
                var result = await ExecuteCapturedSubscriptionCurrentActionsAsync(current, token).ConfigureAwait(false);
                state = state with { ExistingMove = result.State };
                failure = result.Failure;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The current helper retains actual known state on the original
                // stamp before returning or throwing; do not erase that result.
                if (FutureMailRoutingDisplay?.ExistingMove is { } visible &&
                    ReferenceEquals(visible.Capture, current.Context)) state = state with { ExistingMove = visible };
                failure = error;
            }
        }
        if (futureResult is null) return new(state, failure);
        var refreshed = await ReadAfterFutureMailRoutingMutationAsync(state, futureResult, token).ConfigureAwait(false);
        var combined = failure is null ? refreshed.Failure : refreshed.Failure is null ? failure :
            new AggregateException(failure, refreshed.Failure);
        return new(existingFutureVerified ? refreshed.State with {StatusKey=refreshed.Failure is null
            ? "mail.subscription-actions.existing-future-verified" : "mail.future-routing.known-refresh-held"} : refreshed.State,combined);
    }

    private static bool IsVerifiedExistingSubscriptionFuture(MailFutureRoutingExistingActiveReview reviewed,
        MailFutureRoutingLifecycleResult result) =>
        result.Disposition==MailFutureRoutingLifecycleDisposition.ObservedOnly &&
        result.FileKnowledge==MailFutureRoutingFileKnowledge.Unchanged &&
        result.Ledger is {Disposition:MailFutureRoutingMutationDisposition.LifecycleObserved,Activation:{Phase:MailFutureRoutingPhase.Active} actual} &&
        actual==reviewed.Activation && actual.Id==reviewed.ActivationId && actual.Revision==reviewed.ExpectedRevision &&
        actual.SourceDatabaseEpoch==reviewed.DatabaseEpoch && actual.Scope==reviewed.Scope &&
        actual.RuleId==reviewed.RuleId && actual.RuleFingerprint==reviewed.RuleFingerprint;

    private static bool IsAcknowledgedSubscriptionFuture(MailFutureRoutingPresentation choices,
        MailFutureRoutingLifecycleResult result) =>
        result.Disposition == MailFutureRoutingLifecycleDisposition.ActiveAcknowledged &&
        result.FileKnowledge == MailFutureRoutingFileKnowledge.EnabledDefinitionKnown &&
        result.Ledger is { Disposition: MailFutureRoutingMutationDisposition.ActivationAcknowledged,
            Activation: { Phase: MailFutureRoutingPhase.Active } activation } &&
        activation.Id == choices.ActivationId && activation.RuleId == choices.Review?.ProposedRule.Id &&
        activation.Scope == choices.Review?.ProposedRule.FutureListRoutingScope;
}
