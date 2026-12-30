// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private const int LargeExistingListPageSize = OriginalMailingListCleaningLimits.MaximumCompleteRows;
    private const int SavedLargeExistingListPageSize = 16;
    private const string LargeExistingListKey = "mail.existing-list-move.large.";

    // A pause signal for the original retained operation, not another owner or
    // effect loop. The existing mutation tail still joins every entered Task.
    private sealed class LargeExistingListOperation
    {
        private int pauseRequested;
        internal object? Stamp { get; set; }
        internal MailSubscriptionLargeCohortPresentation? Retained { get; set; }
        internal bool MayPause { get; init; }
        internal bool KnownResultPublished { get; set; }
        internal CleaningOperationBatchRecord? LastKnownChild { get; set; }
        internal OriginalMailingListFrozenCohort? InvokedParent { get; set; }
        internal bool PauseRequested => Volatile.Read(ref pauseRequested) != 0;
        internal void RequestPause() => Interlocked.Exchange(ref pauseRequested, 1);
    }

    // Negative custody only. A different view/destination or clean cached
    // parent cannot erase an actual child debt or uncertain original invocation.
    private sealed record LargeExistingListNegativeHold(string CohortId,
        OriginalMailingListCleaningScope Scope, CleaningOperationBatchRecord? ActualChild,
        bool InvocationUnconfirmed);
    private LargeExistingListNegativeHold? largeExistingListNegativeHold;

    private void RetainLargeExistingListNegativeHold(LargeExistingListOperation operation, bool invocationUnconfirmed)
    {
        if (operation.InvokedParent is not { } parent) return;
        var known = operation.LastKnownChild;
        if (!invocationUnconfirmed && known is not { CleanupHeld: true } && known is not { UnconfirmedCount: > 0 }) return;
        var prior = Volatile.Read(ref largeExistingListNegativeHold);
        if (prior is not null && prior.CohortId == parent.Id && prior.Scope == parent.SourceScope)
        {
            if (known is not { CleanupHeld: true } && known is not { UnconfirmedCount: > 0 }) known = prior.ActualChild ?? known;
            invocationUnconfirmed |= prior.InvocationUnconfirmed;
        }
        Volatile.Write(ref largeExistingListNegativeHold, new(parent.Id, parent.SourceScope, known, invocationUnconfirmed));
    }

    private sealed record MailSubscriptionLargeCohortPresentation
    {
        internal OriginalMailingListFrozenCohort? Cohort { get; init; }
        internal bool CheckOriginals { get; init; }
        internal bool CheckedCurrent { get; init; }
        internal OriginalSubscriptionContinuation? Continuation { get; init; }
        internal bool AcknowledgedCleanupHeld { get; init; }
        internal OriginalMailingListFrozenCohort? AcknowledgedCleanupParent { get; init; }
        internal string? UncertainCohortId { get; init; }
        internal LargeExistingListOperation? Operation { get; init; }
        internal OriginalMailingListFrozenCohort? StopConfirmation { get; init; }
        internal IReadOnlyList<MailSubscriptionLargeCohortRowPresentation> Saved { get; init; } = [];
        internal MailSubscriptionLargeCohortRowPresentation? SelectedSaved { get; init; }
        internal string? AfterSavedId { get; init; }
        internal bool HasNextSavedPage { get; init; }
        internal IReadOnlyList<MailSubscriptionExistingMoveRowPresentation> HeldRows { get; init; } = [];
        internal long? NextHeldOrdinal { get; init; }
        internal string StatusKey { get; init; } = LargeExistingListKey + "choose";
    }

    // Wrap the actual source observation without translating current leg counts
    // into legacy Move fields. This carries DATA, never effect permission.
    private sealed record OriginalSubscriptionContinuation(
        MailCleaningCohortContinuationObservation? Legacy,
        MailSubscriptionCurrentActionContinuationObservation? Current)
    {
        internal OriginalMailingListFrozenCohort? Cohort => Current is not null ? Current.Cohort : Legacy?.Cohort;
        internal MailCleaningCohortContinuationDisposition Disposition => Current is not null ? Current.Disposition :
            Legacy?.Disposition ?? MailCleaningCohortContinuationDisposition.Unavailable;
        internal long? RemainingCount => Current is not null ? Current.RemainingRows : Legacy?.RemainingCount;
        internal string? RecoveryBatchId => Current is not null ? Current.RecoveryBatchId : Legacy?.RecoveryBatchId;
        internal bool MatchesFormat(OriginalMailingListFrozenCohort parent) =>
            parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat ? Current is not null : Legacy is not null;
        internal bool FitsRemaining(OriginalMailingListFrozenCohort parent) => MatchesFormat(parent) &&
            RemainingCount is >= 0 && RemainingCount <= (Current is not null ? parent.Counts.Eligible : parent.Counts.Unentered);
    }

    // Immutable reviewed DATA for the one central confirmation. The publisher,
    // fresh account and original Data transaction still own actual admission.
    private sealed record SubscriptionCurrentActionsOperand(ExistingListMoveContext Context,
        OriginalMailingListFrozenCohort ReviewedParent, bool CheckOriginals)
    {
        internal MailSubscriptionCurrentActions Actions => ReviewedParent.CurrentActions;
        // Actual fully joined Ready DATA captured for a selected-future
        // continuation review. It is not a replacement approval or grant.
        internal MailSubscriptionCurrentActionContinuationObservation? ReadyContinuation { get; init; }
    }
    private sealed record SubscriptionCurrentActionsExecutionResult(
        MailSubscriptionExistingMovePresentation State, Exception? Failure);

    private bool IsCurrentSubscriptionParent => LargeExistingListDisplay?.Cohort?.RowActionFormat ==
        MailSubscriptionCurrentActionsFormat.RowActionFormat;
    public bool HasReviewedCurrentSubscriptionActions => TryCaptureSubscriptionCurrentActionsOperand(out _);

    private bool TryCaptureSubscriptionCurrentActionsOperand(out SubscriptionCurrentActionsOperand? captured)
    {
        captured = null;
        if (!CanReviewLargeExistingList || ExistingListMoveDisplay?.Capture is not { } context ||
            !OwnsExistingListMoveContext(context) || LargeExistingListDisplay is not
            { CheckedCurrent: true, AcknowledgedCleanupHeld: false, UncertainCohortId: null,
                Cohort: { ReviewFingerprint: not null } parent } state ||
            parent.RowActionFormat != MailSubscriptionCurrentActionsFormat.RowActionFormat ||
            parent.CurrentActions != context.CurrentActions || parent.SourceScope != context.Scope ||
            parent.Counts.Reviewed != parent.Counts.Frozen || parent.Counts.Eligible <= 0 ||
            parent.ReviewGeneration <= 0 || parent.UsesPublishedHeaders != !state.CheckOriginals ||
            !MailSubscriptionCurrentActionsFormat.IsActions(parent.CurrentActions)) return false;
        if (parent.Phase == MailCleaningCohortPhase.ReviewComplete)
        {
            captured = new(context, parent, state.CheckOriginals);
            return true;
        }
        // A selected future leg requires a NEW central review/confirmation
        // even when this fixed parent already has current-action approval.
        if (FutureMailRoutingDisplay?.FutureMoveSelected != true || !HasReadyLargeExistingListContinuation ||
            state.Continuation?.Current is not { } ready || ready.Cohort != parent ||
            ready.Disposition != MailCleaningCohortContinuationDisposition.Ready || ready.RemainingRows is not > 0 ||
            parent.Phase is not (MailCleaningCohortPhase.Approved or MailCleaningCohortPhase.Paused) ||
            !LargeExistingListDestinationMatches(context,parent)) return false;
        captured = new(context, parent, state.CheckOriginals) { ReadyContinuation = ready };
        return true;
    }

    private bool OwnsCapturedSubscriptionCurrentActions(SubscriptionCurrentActionsOperand captured) =>
        OwnsExistingListMoveContext(captured.Context) &&
        LargeExistingListDisplay is { Cohort: { } current } state &&
        current.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat &&
        current.CurrentActions == captured.Actions && captured.Context.CurrentActions == captured.Actions &&
        state.CheckOriginals == captured.CheckOriginals && current.Id == captured.ReviewedParent.Id &&
        current.SourceScope == captured.ReviewedParent.SourceScope &&
        current.SourceDatabaseEpoch == captured.ReviewedParent.SourceDatabaseEpoch &&
        current.MembershipFingerprint == captured.ReviewedParent.MembershipFingerprint &&
        current.Counts.Frozen == captured.ReviewedParent.Counts.Frozen &&
        current.ReviewGeneration == captured.ReviewedParent.ReviewGeneration &&
        current.ReviewFingerprint == captured.ReviewedParent.ReviewFingerprint &&
        current.UsesPublishedHeaders == captured.ReviewedParent.UsesPublishedHeaders;

    private async Task<SubscriptionCurrentActionsExecutionResult> ExecuteCapturedSubscriptionCurrentActionsAsync(
        SubscriptionCurrentActionsOperand captured, CancellationToken token)
    {
        var capture=captured.Context;
        MailSubscriptionExistingMovePresentation? starting=null, unavailable=null;
        LargeExistingListOperation? operation=null;
        await PublishMailContentRefreshProjectionAsync(()=>
        {
            unavailable=ExistingListMoveDisplay;
            if(!OwnsCapturedSubscriptionCurrentActions(captured) ||
                ObservedMailingListsDisplay is not {Stamp:{ } stamp,FutureRouting:{ExistingMove:{ } existing} future} visible ||
                !observedMailingListsPublication.IsCurrent(this,stamp))return false;
            operation=new() {MayPause=true,Stamp=stamp};
            var large=(existing.LargeCohort ?? new()) with {Cohort=captured.ReviewedParent,Operation=operation,
                Continuation=null,StopConfirmation=null,CheckedCurrent=false,StatusKey=LargeExistingListKey+"moving"};
            operation.Retained=large;
            starting=existing with {Capture=capture,Approval=null,Review=null,Rows=[],LargeCohort=large,
                ReviewedActions=captured.Actions,LastKnownBatch=null,StatusKey=large.StatusKey};
            return PublishObservedMailingLists(stamp,visible with {Busy=true,FutureRouting=future with {ExistingMove=starting}},
                ()=>OwnsCapturedSubscriptionCurrentActions(captured) && observedMailingListsPublication.IsCurrent(this,stamp));
        },token).ConfigureAwait(false);
        if(starting is null || operation is null)
        {
            unavailable ??= new(capture.Destination,capture.DestinationIndex,capture.Locale)
                {CurrentActions=captured.Actions};
            return new(unavailable,new InvalidOperationException("The reviewed current actions no longer own this view."));
        }
        var latest=starting.LargeCohort!;
        Exception? failure=null;
        try
        {
            if(capture.Store is not IOriginalMailSubscriptionCurrentActionsStore currentStore)
                throw new InvalidOperationException("The original current-action store is unavailable.");
            if(capture.HasMove)
                _=await ReadExistingListMoveRoutesAsync(capture,captured.ReviewedParent.SourceDatabaseEpoch,token).ConfigureAwait(false);
            if(!await OwnsLargeExistingListOperationAsync(capture,operation,token).ConfigureAwait(false))
                throw new InvalidOperationException("The reviewed current-action context changed before approval.");
            var reviewed=captured.ReviewedParent;
            OriginalMailingListFrozenCohort? approved=null;
            if(captured.ReadyContinuation is { } ready)
            {
                // Retain the actual already approved/paused parent. Never
                // fabricate a fresh approval; the driver re-inspects/Resumes.
                if(ready.Cohort!=reviewed || ready.Disposition!=MailCleaningCohortContinuationDisposition.Ready ||
                    ready.RemainingRows is not >0 || reviewed.Phase is not
                        (MailCleaningCohortPhase.Approved or MailCleaningCohortPhase.Paused))
                    throw new InvalidDataException("The captured current continuation is unavailable.");
                approved=reviewed;
            }
            else
            {
                var consent=await currentStore.ApproveOriginalMailingListCurrentActionsAsync(reviewed.Id,reviewed.Revision,
                    reviewed.ReviewGeneration,reviewed.ReviewFingerprint!,capture.Destination?.FolderId,
                    capture.Destination is { } target ? target.ProviderPath ?? target.Name : null,
                    capture.Destination?.Name,token).ConfigureAwait(false);
                latest=ApplyLargeExistingListResult(latest,consent);
                if(consent.Disposition==MailCleaningCohortDisposition.Complete)approved=consent.Cohort;
            }
            operation.Retained=latest;
            if(approved is not null)
            {
                if(approved.RowActionFormat!=MailSubscriptionCurrentActionsFormat.RowActionFormat ||
                    approved.CurrentActions!=captured.Actions || approved.Id!=reviewed.Id || approved.SourceScope!=reviewed.SourceScope ||
                    approved.SourceDatabaseEpoch!=reviewed.SourceDatabaseEpoch || approved.MembershipFingerprint!=reviewed.MembershipFingerprint ||
                    approved.ReviewGeneration!=reviewed.ReviewGeneration || approved.ReviewFingerprint!=reviewed.ReviewFingerprint ||
                    approved.Counts.Frozen!=reviewed.Counts.Frozen || approved.UsesPublishedHeaders!=reviewed.UsesPublishedHeaders ||
                    (captured.ReadyContinuation is null ? approved.Phase!=MailCleaningCohortPhase.Approved :
                        approved.Phase is not (MailCleaningCohortPhase.Approved or MailCleaningCohortPhase.Paused)) ||
                    !LargeExistingListDestinationMatches(capture,approved))
                    throw new InvalidDataException("The actual complete current-action approval changed.");
                latest=latest with {Cohort=approved,CheckedCurrent=false,StatusKey=LargeExistingListKey+"moving"};
                await PublishLargeExistingListProgressAsync(capture,operation,latest,CancellationToken.None).ConfigureAwait(false);
                Task? fullTask=null;
                var driverEntered=false;
                bool OwnsConsent()=>OwnsCapturedSubscriptionCurrentActions(captured) && operation.Stamp is { } stamp &&
                    observedMailingListsPublication.IsCurrent(this,stamp) &&
                    ReferenceEquals(LargeExistingListDisplay?.Operation,operation) &&
                    AllowsAppEffect(TapalAppEffect.ImportOrCleanup) && AllowsAppEffect(TapalAppEffect.ProviderMailChanges) &&
                    LargeExistingListDisplay?.Cohort is { } current && LargeExistingListDestinationMatches(capture,current);
                await PublishMailContentRefreshProjectionAsync(()=>
                {
                    if(!OwnsConsent())return false;
                    fullTask=StartCleaningExactMoveOwnedTask(async ()=>
                    {
                        driverEntered=true;
                        operation.InvokedParent=approved;
                        var final=await ExecuteOriginalMailingListFrozenCohortAsync(capture,approved,OwnsConsent,
                            ()=>operation.PauseRequested,async parent=>
                            {
                                latest=latest with {Cohort=parent,CheckedCurrent=false};
                                await PublishLargeExistingListProgressAsync(capture,operation,latest,CancellationToken.None).ConfigureAwait(false);
                            },known=>RetainKnownLargeExistingListChildAsync(capture,operation,known),async purpose=>
                            {
                                latest=latest with {StatusKey=LargeExistingListPurposeKey(purpose,operation.PauseRequested)};
                                await PublishLargeExistingListProgressAsync(capture,operation,latest,CancellationToken.None).ConfigureAwait(false);
                            },async parent=>
                            {
                                latest=latest with {Cohort=parent,CheckedCurrent=false,Continuation=null};
                                operation.Retained=latest;
                                await PublishKnownLargeExistingListResultBeforeRefreshAsync(capture,operation,latest,parent).ConfigureAwait(false);
                            },null,token).ConfigureAwait(false);
                        latest=latest with {Cohort=final,CheckedCurrent=false,Continuation=null};
                    },confirmation:true,ownsCapturedContext:OwnsConsent,presentOccupied:_=>{ });
                    return true;
                },CancellationToken.None).ConfigureAwait(false);
                if(fullTask is null)throw new InvalidOperationException("The original current-action admission did not enter.");
                await fullTask.ConfigureAwait(false);
                if(!driverEntered)throw new InvalidOperationException("The original current-action admission was occupied.");
            }
        }
        catch(Exception error) when(error is not OutOfMemoryException)
        {
            failure=error;
            RetainLargeExistingListNegativeHold(operation,invocationUnconfirmed:operation.InvokedParent is not null);
            latest=operation.Retained ?? latest;
            if(error is MailCleaningCohortAcknowledgedCleanupException acknowledged)
            {
                var known=acknowledged.KnownResult.Cohort ?? latest.Cohort;
                latest=latest with {Cohort=known,AcknowledgedCleanupHeld=true,AcknowledgedCleanupParent=known,
                    CheckedCurrent=false,StatusKey=LargeExistingListKey+"cleanup-held"};
            }
            else if(error is MailCleaningCohortCommitUncertainException uncertain)
                latest=latest with {UncertainCohortId=uncertain.CohortId,CheckedCurrent=false,StatusKey=LargeExistingListKey+"unconfirmed"};
            else latest=latest with {CheckedCurrent=false,StatusKey=LargeExistingListKey+"held"};
        }
        operation.Retained=latest;
        var state=starting with {LargeCohort=latest with {Operation=null,StopConfirmation=null},LastKnownBatch=operation.LastKnownChild,
            StatusKey=latest.StatusKey};
        return new(state,failure);
    }

    private Task ReviewSubscriptionCurrentParent(bool checkOriginals)
    {
        if (!CanReviewLargeExistingList || FutureMailRoutingDisplay is not { ExistingMove: { } existing } future)
            return Task.CompletedTask;
        var revoked = RevokeSubscriptionCombinedConsent(future);
        var state = (existing.LargeCohort ?? new()) with { CheckOriginals = checkOriginals,
            CheckedCurrent = false, Continuation = null, StopConfirmation = null };
        ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
            ? current with { FutureRouting = revoked with { ExistingMove = (revoked.ExistingMove ?? existing) with
                { CurrentActionWorkflow = true, LargeCohort = state } } } : current);
        return ReviewLargeExistingList();
    }

    private MailSubscriptionLargeCohortPresentation? LargeExistingListDisplay => ExistingListMoveDisplay?.LargeCohort;
    // A final callback may revoke folder UI context before outer cleanup reports
    // its failure. Preserve that original operation's known result/debt for
    // display only; action predicates continue to use the actual presentation.
    private MailSubscriptionLargeCohortPresentation? LargeExistingListKnownDisplay =>
        LargeExistingListDisplay is { Operation: { KnownResultPublished: true, Retained: { } retained } }
            ? retained : LargeExistingListDisplay;
    private bool HasLargeExistingListStore => HasOriginalExistingListMoveComposition &&
        localStore is IOriginalMailingListFrozenCohortStore;

    public bool HasSavedLargeExistingListProgress => LargeExistingListDisplay is { } state &&
        (state.Cohort is not null || state.UncertainCohortId is not null);
    public bool HasLargeExistingList => LargeExistingListDisplay?.Cohort is not null;
    public bool HasReviewedLargeExistingList => LargeExistingListDisplay?.Cohort is
        { Phase: MailCleaningCohortPhase.ReviewComplete, Counts: { Eligible: > 0 } counts } && counts.Reviewed == counts.Frozen;
    public bool IsLargeExistingListOperationRunning => ObservedMailingListsDisplay.Busy &&
        LargeExistingListDisplay?.Operation is { MayPause: true };
    public bool HasLargeExistingListStopConfirmation => LargeExistingListDisplay?.StopConfirmation is not null;
    private bool CanUseLargeExistingListContext => CanReviewExistingListMove && HasLargeExistingListStore;
    public bool CanReviewLargeExistingList => CanUseLargeExistingListContext &&
        Volatile.Read(ref largeExistingListNegativeHold) is null &&
        LargeExistingListDisplay is not { UncertainCohortId: not null } &&
        LargeExistingListDisplay is not { AcknowledgedCleanupHeld: true } &&
        !(LargeExistingListDisplay?.Cohort is { Phase: not MailCleaningCohortPhase.ImportedInert } parent &&
            parent.SourceScope == ExistingListMoveDisplay?.Capture?.Scope &&
            (parent.Counts.Unconfirmed > 0 || parent.Counts.CleanupHeld > 0 || LargeExistingListHasCurrentActionDebt(parent)));
    public bool CanConfirmLargeExistingList => IsCurrentSubscriptionParent
        ? CanConfirmSubscriptionActions : CanReviewLargeExistingList &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay is { CheckedCurrent: true, AcknowledgedCleanupHeld: false,
            UncertainCohortId: null, Cohort: { Phase: MailCleaningCohortPhase.ReviewComplete,
                ReviewFingerprint: not null, Counts: { Eligible: > 0, Unconfirmed: 0, CleanupHeld: 0 } } parent } state &&
        parent.Counts.Reviewed == parent.Counts.Frozen && parent.ReviewGeneration > 0 &&
        parent.UsesPublishedHeaders == !state.CheckOriginals && parent.SourceScope == capture.Scope;
    private bool RequiresCentralSubscriptionContinuation => IsCurrentSubscriptionParent &&
        FutureMailRoutingDisplay?.FutureMoveSelected == true;
    public bool CanContinueLargeExistingList => HasReadyLargeExistingListContinuation &&
        (!RequiresCentralSubscriptionContinuation || CanConfirmSubscriptionActions);
    private bool HasReadyLargeExistingListContinuation => CanReviewLargeExistingList &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay is { CheckedCurrent: true, AcknowledgedCleanupHeld: false,
            UncertainCohortId: null, StopConfirmation: null,
            Continuation: { Disposition: MailCleaningCohortContinuationDisposition.Ready, Cohort: { } observed, RemainingCount: > 0 } continuation,
            Cohort: { ReviewFingerprint: not null,
                Counts: { Eligible: > 0, Unconfirmed: 0, CleanupHeld: 0 } } parent } state &&
        observed == parent && continuation.FitsRemaining(parent) &&
        (parent.Phase is MailCleaningCohortPhase.Approved or MailCleaningCohortPhase.Paused) &&
        parent.Counts.Reviewed == parent.Counts.Frozen && parent.SourceScope == capture.Scope &&
        !LargeExistingListHasCurrentActionDebt(parent) && parent.CurrentActions == capture.CurrentActions &&
        parent.UsesPublishedHeaders == !state.CheckOriginals && LargeExistingListDestinationMatches(capture, parent);
    public bool HasLargeExistingListRecordingRecovery => LargeExistingListDisplay?.Continuation is
        { Disposition: MailCleaningCohortContinuationDisposition.RecoveryAvailable, RecoveryBatchId: not null };
    public bool CanFinishLargeExistingListRecording => CanUseLargeExistingListContext &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay is { StopConfirmation: null, Cohort: { } parent,
            Continuation: { Disposition: MailCleaningCohortContinuationDisposition.RecoveryAvailable,
                Cohort: { } observed, RecoveryBatchId: { } batchId } } state &&
        observed == parent && MailCleaningCohortStorageFormat.IsCanonicalId(batchId) &&
        parent.SourceScope == capture.Scope && parent.Phase != MailCleaningCohortPhase.ImportedInert &&
        parent.Counts.Reviewed == parent.Counts.Frozen && parent.ReviewFingerprint is not null &&
        parent.UsesPublishedHeaders == !state.CheckOriginals && LargeExistingListDestinationMatches(capture, parent);
    public bool CanPauseLargeExistingList => MayReadObservedMailingLists && IsLargeExistingListOperationRunning &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay?.Operation is { PauseRequested: false };
    public bool CanCheckLargeExistingList => CanUseLargeExistingListContext &&
        LargeExistingListDisplay is { } state && (state.Cohort is not null || state.UncertainCohortId is not null);
    public bool CanReadSavedLargeExistingLists => CanUseLargeExistingListContext;
    public bool CanReadNextSavedLargeExistingLists => CanReadSavedLargeExistingLists &&
        LargeExistingListDisplay is { HasNextSavedPage: true, AfterSavedId: not null };
    public bool CanCheckSelectedLargeExistingList => CanReadSavedLargeExistingLists &&
        LargeExistingListDisplay is { SelectedSaved: { } selected } state && state.Saved.Any(row => ReferenceEquals(row, selected));
    public bool CanInspectLargeExistingList => CanCheckLargeExistingList &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay?.Cohort is { Counts.Frozen: > 0 } parent && parent.SourceScope == capture.Scope;
    public bool CanInspectNextLargeExistingListPage => CanInspectLargeExistingList &&
        LargeExistingListDisplay is { Cohort: { } parent, NextHeldOrdinal: { } next } && next < parent.Counts.Frozen;
    public bool CanRequestStopLargeExistingList => CanCheckLargeExistingList &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay is { AcknowledgedCleanupHeld: false, UncertainCohortId: null,
            StopConfirmation: null, Cohort: { } parent } && HasUnenteredSubscriptionActions(parent) &&
        parent.SourceScope == capture.Scope && parent.Phase is not (MailCleaningCohortPhase.ImportedInert or MailCleaningCohortPhase.Terminal);
    public bool CanConfirmStopLargeExistingList => CanCheckLargeExistingList &&
        ExistingListMoveDisplay?.Capture is { } capture && OwnsExistingListMoveContext(capture) &&
        LargeExistingListDisplay is { Cohort: { } parent, StopConfirmation: { } approved } &&
        parent.SourceScope == capture.Scope && parent.Id == approved.Id && parent.Revision == approved.Revision;
    public bool CanCancelStopLargeExistingList => CanEditExistingListMove && HasLargeExistingListStopConfirmation;

    public bool LargeExistingListCheckOriginals
    {
        get => LargeExistingListDisplay?.CheckOriginals ?? false;
        set
        {
            if (!CanReviewLargeExistingList || FutureMailRoutingDisplay is not { ExistingMove: { } existing } future ||
                value == LargeExistingListCheckOriginals) return;
            var state = (existing.LargeCohort ?? new()) with { CheckOriginals = value, CheckedCurrent = false,
                StopConfirmation = null, StatusKey = LargeExistingListKey + "choose" };
            var revoked = RevokeSubscriptionCombinedConsent(future);
            ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
                ? current with { FutureRouting = revoked with { ExistingMove = (revoked.ExistingMove ?? existing) with
                    { LargeCohort = state } } } : current);
        }
    }

    public bool IsSubscriptionCurrentActionsWorkflow => UsesSubscriptionCurrentParent;
    public string LargeExistingListHeading => ShellLocalization[UsesSubscriptionCurrentParent
        ? "mail.subscription-actions.current.heading" : LargeExistingListKey+"heading"].Text;
    public string LargeExistingListHelp => ShellLocalization[UsesSubscriptionCurrentParent
        ? "mail.subscription-actions.current.help" : LargeExistingListKey+"help"].Text;
    public string LargeExistingListStatus => ShellLocalization[CurrentSubscriptionStatusKey(
        LargeExistingListDisplay?.Operation is { KnownResultPublished: true } &&
            (cleaningExactMoveTask is { IsCompleted: false } || Volatile.Read(ref mailSubscriptionMutationTail) is { IsCompleted: false })
            ? LargeExistingListKey + "finishing"
            : CanFinishLargeExistingListRecording ? LargeExistingListKey + "recovery-available"
                : LargeExistingListKnownDisplay?.StatusKey == LargeExistingListKey + "recorded" ? LargeExistingListKey + "recorded"
                : Volatile.Read(ref largeExistingListNegativeHold) is { ActualChild.CleanupHeld: true }
                ? LargeExistingListKey + "cleanup-held"
                : Volatile.Read(ref largeExistingListNegativeHold) is not null
                    ? LargeExistingListKey + "unconfirmed"
                    : LargeExistingListDisplay?.Operation is { KnownResultPublished: true, LastKnownChild.CleanupHeld: true }
                ? LargeExistingListKey + "cleanup-held"
                : LargeExistingListDisplay?.Operation is { KnownResultPublished: true, LastKnownChild.UnconfirmedCount: > 0 }
                    ? LargeExistingListKey + "unconfirmed"
                    : LargeExistingListKnownDisplay?.StatusKey ?? LargeExistingListKey + "choose")].Text;
    public string LargeExistingListSummary => LargeExistingListKnownDisplay?.Cohort is { Counts: { } counts }
        ? ShellLocalization.FormatValues(LargeExistingListKey + "summary",
            [counts.Reviewed, counts.Frozen, counts.Eligible, Math.Max(0L, counts.Frozen - counts.Reviewed)]).Text : string.Empty;
    public double LargeExistingListReviewProgress => LargeExistingListKnownDisplay?.Cohort is { Counts: { Frozen: > 0 } counts }
        ? Math.Clamp(100d * counts.Reviewed / counts.Frozen, 0d, 100d) : 0d;
    public string LargeExistingListProgress => LargeExistingListKnownDisplay?.Cohort is { } parent
        ? parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? FormatCurrentSubscriptionProgress(parent, details: false)
            : ShellLocalization.FormatValues(LargeExistingListKey + "progress",
                [parent.Counts.LocalCommitted, parent.Counts.ProviderQueued, parent.Counts.Unentered]).Text
        : string.Empty;
    public string LargeExistingListRemaining => LargeExistingListKnownDisplay?.Continuation is { } observation
        ? observation.RemainingCount is not { } remaining
            ? ShellLocalization[LargeExistingListKey + "remaining-unknown"].Text
            : observation.Disposition == MailCleaningCohortContinuationDisposition.Ready
                ? ShellLocalization.FormatValues(LargeExistingListKey + "remaining-ready", [remaining]).Text
                : string.Empty
        : string.Empty;
    public string LargeExistingListLastBatch
    {
        get
        {
            if (LargeExistingListDisplay is not { } state ||
                (state.Operation?.LastKnownChild ?? ExistingListMoveDisplay?.LastKnownBatch) is not { } batch) return string.Empty;
            var counts = ShellLocalization.FormatValues(batch.CurrentActionsReceipt is null
                    ? LargeExistingListKey + "known-batch" : "mail.subscription-actions.current.known-batch",
                [batch.CompletedCount, batch.SkippedCount, batch.UnconfirmedCount]).Text;
            return batch.CleanupHeld ? counts + Environment.NewLine + ShellLocalization[LargeExistingListKey + "cleanup-held"].Text : counts;
        }
    }
    public string LargeExistingListProtection => LargeExistingListKnownDisplay?.Cohort is { Counts: { } counts }
        ? ShellLocalization.FormatValues(LargeExistingListKey + "protection", [counts.Protected, counts.Unknown, counts.ChangedMissing]).Text : string.Empty;
    public string LargeExistingListOutcomes => LargeExistingListKnownDisplay?.Cohort is { } parent
        ? parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? FormatCurrentSubscriptionProgress(parent, details: true)
            : ShellLocalization.FormatValues(LargeExistingListKey + "outcomes",
                [parent.Counts.Excluded, parent.Counts.NoEffect, parent.Counts.Unconfirmed, parent.Counts.CleanupHeld]).Text
        : string.Empty;
    public string LargeExistingListCoverage => LargeExistingListKnownDisplay?.Cohort is { } parent
        ? ShellLocalization.FormatValues(LargeExistingListKey + "coverage", [parent.FolderRowCount, parent.UnknownListRowCount]).Text : string.Empty;
    public string LargeExistingListMode => LargeExistingListKnownDisplay?.Cohort is { } parent
        ? ShellLocalization[LargeExistingListKey + (parent.UsesPublishedHeaders ? "mode-saved" : "mode-originals")].Text : string.Empty;
    public string LargeExistingListConfirmCaption => IsCurrentSubscriptionParent
        ? ShellLocalization["mail.subscription-actions.confirm"].Text
        : ShellLocalization.FormatValues(LargeExistingListKey + "confirm",
            [LargeExistingListDisplay?.Cohort?.Counts.Eligible ?? 0L]).Text;
    public IReadOnlyList<MailSubscriptionExistingMoveRowPresentation> LargeExistingListHeldRows => LargeExistingListDisplay?.HeldRows ?? [];
    public IReadOnlyList<MailSubscriptionLargeCohortRowPresentation> SavedLargeExistingLists => LargeExistingListDisplay?.Saved ?? [];
    public MailSubscriptionLargeCohortRowPresentation? SelectedSavedLargeExistingList
    {
        get => LargeExistingListDisplay?.SelectedSaved;
        set
        {
            if (!CanReadSavedLargeExistingLists || FutureMailRoutingDisplay is not { ExistingMove.LargeCohort: { } large } future ||
                ReferenceEquals(large.SelectedSaved, value) || value is not null && !large.Saved.Any(row => ReferenceEquals(row, value))) return;
            ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
                ? current with { FutureRouting = future with { ExistingMove = future.ExistingMove with
                    { LargeCohort = large with { SelectedSaved = value } } } } : current);
        }
    }

    private string CurrentSubscriptionStatusKey(string key)
    {
        var current=LargeExistingListKnownDisplay?.Cohort is { } parent
            ? parent.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat : UsesSubscriptionCurrentParent;
        return CurrentSubscriptionStatusKey(key,current);
    }

    private static string CurrentSubscriptionStatusKey(string key,bool current)
    {
        if(!current || !key.StartsWith(LargeExistingListKey,StringComparison.Ordinal))return key;
        var suffix=key[LargeExistingListKey.Length..];
        return suffix is "choose" or "incomplete" or "reviewed" or "no-eligible" or "paused-review" or "moving" or "finished" or
            "imported" or "unavailable" or "held-excluded" or "held-unreviewed"
            ? "mail.subscription-actions.current."+suffix : key;
    }

    private string FormatCurrentSubscriptionProgress(OriginalMailingListFrozenCohort parent, bool details)
    {
        if (parent.CurrentActionCounts is not { } counts)
            return ShellLocalization[LargeExistingListKey + "remaining-unknown"].Text;
        var lines = new List<string>(2);
        if (MailSubscriptionCurrentActionsFormat.HasRead(parent.CurrentActions))
            lines.Add(details
                ? ShellLocalization.FormatValues("mail.subscription-actions.current.read-details",
                    [counts.ReadNoEffect, counts.ReadUnconfirmed, counts.ReadCleanupHeld,
                        counts.ReadProviderAcknowledged, counts.ReadProviderHeld]).Text
                : ShellLocalization.FormatValues("mail.subscription-actions.current.read-progress",
                    [counts.ReadAlreadyLocal, counts.ReadLocalCommitted, counts.ReadProviderQueued, counts.ReadUnentered]).Text);
        if (MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions))
            lines.Add(details
                ? ShellLocalization.FormatValues("mail.subscription-actions.current.move-details",
                    [counts.MoveNoEffect, counts.MoveUnconfirmed, counts.MoveCleanupHeld]).Text
                : ShellLocalization.FormatValues("mail.subscription-actions.current.move-progress",
                    [counts.MoveLocalCommitted, counts.MoveProviderQueued, counts.MoveUnentered]).Text);
        return string.Join(Environment.NewLine, lines);
    }

    private static bool HasUnenteredSubscriptionActions(OriginalMailingListFrozenCohort parent) =>
        parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat
            ? parent.CurrentActionCounts is { } counts && (counts.ReadUnentered > 0 || counts.MoveUnentered > 0)
            : parent.Counts.Unentered > 0;

    private static bool LargeExistingListHasCurrentActionDebt(OriginalMailingListFrozenCohort parent) =>
        parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat &&
        (parent.CurrentActionCounts is not { } counts || counts.ReadUnconfirmed > 0 || counts.ReadCleanupHeld > 0 ||
            counts.ReadProviderHeld > 0 || counts.MoveUnconfirmed > 0 || counts.MoveCleanupHeld > 0);

    private static bool LargeExistingListDestinationMatches(ExistingListMoveContext capture, OriginalMailingListFrozenCohort parent) =>
        parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat &&
        !MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions)
            ? !capture.HasMove && capture.Destination is null && parent.DestinationFolderId is null &&
                parent.DestinationProviderPath is null && parent.DestinationDisplayName is null
            : capture.HasMove && capture.Destination is { } destination &&
                parent.DestinationFolderId == destination.FolderId &&
                parent.DestinationProviderPath == (parent.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat
                    ? destination.ProviderPath ?? destination.Name : destination.ProviderPath) &&
                parent.DestinationDisplayName == destination.Name;

    private bool PublishLargeExistingListProgressOnActor(ExistingListMoveContext capture,
        LargeExistingListOperation operation, MailSubscriptionLargeCohortPresentation next)
    {
        operation.Retained = next;
        if (!OwnsExistingListMoveContext(capture) || ObservedMailingListsDisplay is not
            { Stamp: { } stamp, FutureRouting: { ExistingMove: { } existing } future } current ||
            !ReferenceEquals(existing.LargeCohort?.Operation, operation) ||
            operation.Stamp is not null && !ReferenceEquals(operation.Stamp, stamp) ||
            !observedMailingListsPublication.IsCurrent(this, stamp)) return false;
        operation.Stamp ??= stamp;
        // Keep the original operation's stamp. Progress is not a new route,
        // generation, approval or detached operation publication.
        return PublishObservedMailingLists(stamp, current with { FutureRouting = future with
            { ExistingMove = existing with { LargeCohort = next with { Operation = operation }, StatusKey = next.StatusKey } } },
            () => OwnsExistingListMoveContext(capture) && observedMailingListsPublication.IsCurrent(this, stamp));
    }

    private Task<bool> PublishLargeExistingListProgressAsync(ExistingListMoveContext capture,
        LargeExistingListOperation operation, MailSubscriptionLargeCohortPresentation next, CancellationToken token)
    {
        operation.Retained = next;
        return PublishMailContentRefreshProjectionAsync(() =>
            PublishLargeExistingListProgressOnActor(capture, operation, next), token);
    }

    private Task RetainKnownLargeExistingListChildAsync(ExistingListMoveContext capture,
        LargeExistingListOperation operation, CleaningOperationBatchRecord known)
    {
        // The original child supplies this actual receipt. It is not a parent
        // readback, file/cleanup ACK or permission to derive group totals.
        operation.LastKnownChild = known;
        RetainLargeExistingListNegativeHold(operation, invocationUnconfirmed: false);
        return PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!OwnsExistingListMoveContext(capture) || operation.Stamp is not { } stamp ||
                !observedMailingListsPublication.IsCurrent(this, stamp) || ObservedMailingListsDisplay is not
                { FutureRouting: { ExistingMove: { } existing } future } current ||
                !ReferenceEquals(existing.LargeCohort?.Operation, operation)) return false;
            return PublishObservedMailingLists(stamp, current with { FutureRouting = future with
                { ExistingMove = existing with { LastKnownBatch = known } } },
                () => OwnsExistingListMoveContext(capture) && observedMailingListsPublication.IsCurrent(this, stamp));
        }, CancellationToken.None);
    }

    private Task PublishKnownLargeExistingListResultBeforeRefreshAsync(ExistingListMoveContext capture,
        LargeExistingListOperation operation, MailSubscriptionLargeCohortPresentation retained,
        OriginalMailingListFrozenCohort parent) => PublishMailContentRefreshProjectionAsync(() =>
        {
            var next = retained with { Cohort = parent, CheckedCurrent = false, Continuation = null,
                StatusKey = retained.StatusKey };
            // The original driver has joined entered child/effect/store/file
            // work at this boundary. The parent FullTask still owns callbacks,
            // optional refresh and its outer cleanup; no terminal ACK is implied.
            operation.Retained = next;
            if (!OwnsExistingListMoveContext(capture) || operation.Stamp is not { } stamp ||
                !observedMailingListsPublication.IsCurrent(this, stamp) || ObservedMailingListsDisplay is not
                { FutureRouting: { ExistingMove: { } existing } future } current ||
                !ReferenceEquals(existing.LargeCohort?.Operation, operation)) return false;
            operation.KnownResultPublished = true;
            return PublishObservedMailingLists(stamp, current with { Busy = false, FutureRouting = future with
                { ExistingMove = existing with { LargeCohort = next with { Operation = operation }, StatusKey = next.StatusKey } } },
                () => OwnsExistingListMoveContext(capture) && observedMailingListsPublication.IsCurrent(this, stamp));
        }, CancellationToken.None);

    // Root wires this product-only notification at the original fully joined
    // mutation completion seam. It never replaces state or grants an effect.
    private Task NotifyKnownLargeExistingListTailSettledAsync(object stamp) =>
        PublishMailContentRefreshProjectionAsync(() =>
        {
            if (!MayReadObservedMailingLists || !observedMailingListsPublication.IsCurrent(this, stamp) ||
                ObservedMailingListsDisplay is not { FutureRouting.ExistingMove.LargeCohort.Operation:
                    { KnownResultPublished: true } } ||
                cleaningExactMoveTask is { IsCompleted: false } ||
                Volatile.Read(ref mailSubscriptionMutationTail) is { IsCompleted: false }) return false;
            foreach (var name in new[] { nameof(LargeExistingListStatus), nameof(LargeExistingListSummary),
                         nameof(LargeExistingListReviewProgress), nameof(LargeExistingListProgress), nameof(LargeExistingListRemaining), nameof(LargeExistingListLastBatch),
                         nameof(LargeExistingListProtection), nameof(LargeExistingListOutcomes), nameof(LargeExistingListCoverage), nameof(LargeExistingListMode) })
            {
                if (!MayReadObservedMailingLists || !observedMailingListsPublication.IsCurrent(this, stamp)) return false;
                OnPropertyChanged(name);
            }
            if (!MayReadObservedMailingLists || !observedMailingListsPublication.IsCurrent(this, stamp)) return false;
            NotifyExistingListMoveAvailability();
            return true;
        }, CancellationToken.None);

    private Task<bool> OwnsLargeExistingListOperationAsync(ExistingListMoveContext capture,
        LargeExistingListOperation operation, CancellationToken token) => PublishMailContentRefreshProjectionAsync(() =>
            OwnsExistingListMoveContext(capture) && operation.Stamp is { } stamp &&
            observedMailingListsPublication.IsCurrent(this, stamp) &&
            ReferenceEquals(LargeExistingListDisplay?.Operation, operation), token);

    private static MailFutureRoutingPresentation HoldUnenteredLargeExistingListOperation(MailFutureRoutingPresentation state)
    {
        if (state.ExistingMove is not { LargeCohort: { } large } existing) return state;
        // Original action-gate refusal is not an entry or a missing receipt.
        // Keep actual parent/uncertainty DATA and remove only this unentered UI
        // operation and its effective continuation/confirmation choices.
        var held = large with { Operation = null, Continuation = null, StopConfirmation = null,
            CheckedCurrent = false, StatusKey = LargeExistingListKey + "held" };
        return state with { CombinedConsent = null,
            ExistingMove = existing with { LargeCohort = held, StatusKey = held.StatusKey } };
    }

    private Task StartLargeExistingListOperation(ExistingListMoveContext capture,
        MailSubscriptionLargeCohortPresentation state, string workingKey, bool mayPause,
        Func<IOriginalMailingListFrozenCohortStore, LargeExistingListOperation,
            MailSubscriptionLargeCohortPresentation, CancellationToken, Task<MailSubscriptionLargeCohortPresentation>> body)
    {
        if (!HasLargeExistingListStore || capture.Store is not IOriginalMailingListFrozenCohortStore store ||
            FutureMailRoutingDisplay is not { ExistingMove: { } old } future) return Task.CompletedTask;
        var operation = new LargeExistingListOperation { MayPause = mayPause };
        var starting = old with { Capture = capture, Approval = null, Review = null, Rows = [],
            LastKnownBatch = null, ReviewFinishedAtUtc = null, IntentAcknowledged = false,
            MoveProducerEntered = false, HistoryAcknowledged = false, ReviewedMoveCount = 0,
            LargeCohort = state with { Operation = operation, Continuation = null, StopConfirmation = null, StatusKey = workingKey }, StatusKey = workingKey };
        ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
            ? current with { FutureRouting = future with { ExistingMove = starting } } : current);
        var prior = ObservedMailingListsDisplay;
        if (!OwnsExistingListMoveContext(capture) || prior.FutureRouting is not { } staged) return Task.CompletedTask;
        return StartFutureMailRoutingOperation(prior, workingKey, mutation: true, async token =>
        {
            var latest = starting.LargeCohort!;
            Exception? failure = null;
            if (await PublishLargeExistingListProgressAsync(capture, operation, latest, token).ConfigureAwait(false))
            {
                try
                {
                    // The original mutation owner retains this whole worker,
                    // including every store command, page, read and cleanup.
                    latest = await Task.Run(() => body(store, operation, latest, token), token).ConfigureAwait(false);
                }
                catch (MailCleaningCohortAcknowledgedCleanupException error)
                {
                    RetainLargeExistingListNegativeHold(operation, invocationUnconfirmed: true);
                    var cleanupParent = error.KnownResult.Cohort ?? operation.Retained?.Cohort ?? latest.Cohort;
                    latest = (operation.Retained ?? latest) with { Cohort = cleanupParent,
                        AcknowledgedCleanupHeld = true, AcknowledgedCleanupParent = cleanupParent, CheckedCurrent = false, StatusKey = LargeExistingListKey + "cleanup-held" };
                    failure = error;
                }
                catch (MailCleaningCohortCommitUncertainException error)
                {
                    RetainLargeExistingListNegativeHold(operation, invocationUnconfirmed: true);
                    latest = (operation.Retained ?? latest) with { UncertainCohortId = error.CohortId, CheckedCurrent = false,
                        StatusKey = LargeExistingListKey + "unconfirmed" };
                    failure = error;
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    RetainLargeExistingListNegativeHold(operation, invocationUnconfirmed: true);
                    // Progress may already contain a known committed parent;
                    // never replace it with the operation's initial projection.
                    latest = (operation.Retained ?? latest) with
                        { CheckedCurrent = false, StatusKey = LargeExistingListKey + "held" };
                    failure = error;
                }
            }
            operation.Retained = latest;
            latest = latest with { Operation = null, StopConfirmation = null };
            return new FutureRoutingReadProjection(staged with { ExistingMove = starting with
                { LargeCohort = latest, LastKnownBatch = operation.LastKnownChild, StatusKey = latest.StatusKey } }, failure);
        }, requiresFolderContext: true, existingMoveOperation: true,
            notifyExistingMoveMutationSettled: NotifyKnownLargeExistingListTailSettledAsync);
    }

    [RelayCommand(CanExecute = nameof(CanReviewLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task ReviewLargeExistingList()
    {
        if (!CanReviewLargeExistingList || !TryCaptureExistingListMoveContext(out var captured) || captured is null) return Task.CompletedTask;
        var capture = captured;
        var state = LargeExistingListDisplay ?? new();
        // Explicit immutable mode is captured before callbacks or the first await.
        var checkOriginals = state.CheckOriginals;
        var retained = state.Cohort;
        var currentActions = UsesSubscriptionCurrentParent;
        return StartLargeExistingListOperation(capture, state with { CheckedCurrent = false },
            LargeExistingListKey + "freezing", mayPause: true, async (store, operation, latest, token) =>
        {
            var frozen = retained is { Phase: not (MailCleaningCohortPhase.ImportedInert or MailCleaningCohortPhase.Terminal) } &&
                retained.SourceScope == capture.Scope && state.UncertainCohortId is null &&
                (currentActions ? retained.RowActionFormat == MailSubscriptionCurrentActionsFormat.RowActionFormat &&
                    retained.CurrentActions == capture.CurrentActions : retained.RowActionFormat == MailSubscriptionCurrentActionsFormat.LegacyMoveRowActionFormat)
                ? new MailCleaningCohortResult(MailCleaningCohortDisposition.Complete, retained, null)
                : currentActions && store is IOriginalMailSubscriptionCurrentActionsStore currentStore
                    ? await currentStore.FreezeOriginalMailingListCurrentActionsAsync(capture.Scope, capture.CurrentActions, token).ConfigureAwait(false)
                    : await store.FreezeOriginalMailingListAsync(capture.Scope, token).ConfigureAwait(false);
            latest = ApplyLargeExistingListResult(latest, frozen);
            if (!await PublishLargeExistingListProgressAsync(capture, operation, latest, token).ConfigureAwait(false) ||
                frozen.Disposition != MailCleaningCohortDisposition.Complete || frozen.Cohort is not { } parent) return latest;
            if (parent.SourceScope != capture.Scope || parent.OwnerAccountId != capture.Scope.AccountId ||
                parent.Phase == MailCleaningCohortPhase.ImportedInert)
                return latest with { StatusKey = LargeExistingListKey + "unavailable" };
            if (operation.PauseRequested) return latest with { StatusKey = LargeExistingListKey + "paused-review" };
            var begun = await store.BeginOriginalMailingListFrozenReviewAsync(parent.Id, parent.Revision,
                publishedHeaders: !checkOriginals, token).ConfigureAwait(false);
            latest = ApplyLargeExistingListResult(latest, begun);
            if (begun.Disposition != MailCleaningCohortDisposition.Complete || begun.Cohort is not { } reviewing) return latest;
            parent = reviewing;
            if (parent.Counts.Frozen == 0) return latest with { Cohort = parent, StatusKey = LargeExistingListKey + "empty" };
            var cursor = 0L;
            var pageSize = LargeExistingListPageSize;
            while (cursor < parent.Counts.Frozen)
            {
                latest = latest with { Cohort = parent, StatusKey = LargeExistingListKey + "reviewing" };
                if (!await PublishLargeExistingListProgressAsync(capture, operation, latest, token).ConfigureAwait(false)) return latest;
                if (operation.PauseRequested) return latest with { CheckedCurrent = false, StatusKey = LargeExistingListKey + "paused-review" };
                var page = await store.ReadOriginalMailingListFrozenPageAsync(parent.Id, parent.Revision, cursor,
                    (int)Math.Min(pageSize, parent.Counts.Frozen - cursor), token).ConfigureAwait(false);
                if (page.FirstOrdinal != cursor || page.Cohort.Id != parent.Id || page.Cohort.Revision != parent.Revision ||
                    page.Cohort.ReviewGeneration != parent.ReviewGeneration || page.Cohort.MembershipFingerprint != parent.MembershipFingerprint ||
                    page.Cohort.UsesPublishedHeaders != !checkOriginals || page.Members.Count == 0 || page.Members.Count > pageSize)
                    throw new InvalidDataException("The original complete review page changed.");
                var reviewed = await SelectedMessageMimeSecurityReader.ReviewOriginalMailingListFrozenPageAsync(capture.Query, page, token).ConfigureAwait(false);
                if (reviewed.RequiresSmallerPage)
                {
                    if (pageSize == 1) return latest with { CheckedCurrent = false, StatusKey = LargeExistingListKey + "capacity-held" };
                    pageSize = Math.Max(1, page.Members.Count / 2);
                    continue;
                }
                if (!await OwnsLargeExistingListOperationAsync(capture, operation, token).ConfigureAwait(false)) return latest;
                var recorded = await store.RecordOriginalMailingListFrozenReviewAsync(reviewed, token).ConfigureAwait(false);
                latest = ApplyLargeExistingListResult(latest, recorded);
                if (recorded.Disposition != MailCleaningCohortDisposition.Complete || recorded.Cohort is not { } current) return latest;
                if (current.Id != parent.Id || current.SourceScope != capture.Scope || current.SourceDatabaseEpoch != parent.SourceDatabaseEpoch ||
                    current.MembershipFingerprint != parent.MembershipFingerprint || current.Counts.Frozen != parent.Counts.Frozen ||
                    current.ReviewGeneration != parent.ReviewGeneration || current.UsesPublishedHeaders != parent.UsesPublishedHeaders)
                    return latest with { CheckedCurrent = false, StatusKey = LargeExistingListKey + "held" };
                cursor += page.Members.Count;
                parent = current;
            }
            var complete = parent.Counts.Reviewed == parent.Counts.Frozen && parent.Phase == MailCleaningCohortPhase.ReviewComplete &&
                parent.ReviewFingerprint is not null && parent.SourceScope == capture.Scope && parent.UsesPublishedHeaders == !checkOriginals;
            return latest with { Cohort = parent, CheckedCurrent = complete, AcknowledgedCleanupHeld = false,
                UncertainCohortId = null, CheckOriginals = checkOriginals, StatusKey = LargeExistingListKey +
                (!complete ? "held" : parent.Counts.Frozen == 0 ? "empty" : parent.Counts.Eligible == 0 ? "no-eligible" : "reviewed") };
        });
    }

    private static string LargeExistingListPurposeKey(string purpose, bool pauseRequested) => LargeExistingListKey + (purpose switch
    {
        "preparing" => pauseRequested ? "pause-requested" : "preparing",
        "moving" => pauseRequested ? "pause-requested" : "moving",
        "paused" => "paused",
        "held" => "held",
        "finished" => "finished",
        "recorded" => "recorded",
        _ => "held"
    });

    private static string LargeExistingListRecordedStatusKey(OriginalMailingListFrozenCohort parent) =>
        LargeExistingListKey + (parent.Phase == MailCleaningCohortPhase.ImportedInert ? "imported" :
            parent.Counts.CleanupHeld > 0 ? "cleanup-held" : parent.Counts.Unconfirmed > 0 ? "unconfirmed" : parent.Phase switch
            {
                MailCleaningCohortPhase.Frozen => "frozen",
                MailCleaningCohortPhase.Reviewing => "incomplete",
                MailCleaningCohortPhase.ReviewComplete => parent.Counts.Eligible == 0 ? "no-eligible" : "reviewed",
                MailCleaningCohortPhase.Approved => "approved",
                MailCleaningCohortPhase.Paused => "paused",
                MailCleaningCohortPhase.Terminal => "finished",
                _ => "held"
            });

    private static MailSubscriptionLargeCohortPresentation ApplyLargeExistingListResult(
        MailSubscriptionLargeCohortPresentation state, MailCleaningCohortResult result) => state with
    {
        Cohort = result.Cohort ?? state.Cohort, CheckedCurrent = false,
        StatusKey = LargeExistingListKey + (result.Disposition switch
        {
            MailCleaningCohortDisposition.CapacityHeld => "capacity-held",
            MailCleaningCohortDisposition.ImportedInert => "imported",
            MailCleaningCohortDisposition.Complete => "reviewing",
            _ => "unavailable"
        })
    };

    [RelayCommand(CanExecute = nameof(CanPauseLargeExistingList))]
    private void PauseLargeExistingList()
    {
        if (!CanPauseLargeExistingList || ExistingListMoveDisplay?.Capture is not { } capture ||
            LargeExistingListDisplay is not { Operation: { } operation } latest || operation.Stamp is not { } stamp ||
            ObservedMailingListsDisplay is not { FutureRouting: { ExistingMove: { } existing } future } current) return;
        operation.RequestPause();
        _ = PublishObservedMailingLists(stamp, current with { FutureRouting = future with { ExistingMove = existing with
            { LargeCohort = latest with { StatusKey = LargeExistingListKey + "pause-requested", CheckedCurrent = false } } } },
            () => OwnsExistingListMoveContext(capture) && observedMailingListsPublication.IsCurrent(this, stamp));
    }

    [RelayCommand(CanExecute = nameof(CanCheckLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task CheckLargeExistingList() => CheckLargeExistingListCore(LargeExistingListDisplay?.UncertainCohortId ?? LargeExistingListDisplay?.Cohort?.Id);

    [RelayCommand(CanExecute = nameof(CanCheckSelectedLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task CheckSelectedLargeExistingList() => CanCheckSelectedLargeExistingList
        ? CheckLargeExistingListCore(LargeExistingListDisplay!.SelectedSaved!.Cohort.Id) : Task.CompletedTask;

    private Task CheckLargeExistingListCore(string? cohortId)
    {
        if (cohortId is null || !CanUseLargeExistingListContext || !TryCaptureExistingListMoveContext(out var captured) || captured is null) return Task.CompletedTask;
        var capture = captured;
        var state = LargeExistingListDisplay ?? new();
        return StartLargeExistingListOperation(capture, state with { CheckedCurrent = false }, LargeExistingListKey + "checking",
            mayPause: false, async (store, operation, latest, token) =>
        {
            var parent = await store.ReadOriginalMailingListFrozenCohortAsync(cohortId, token).ConfigureAwait(false);
            if (parent is null) return latest with { Cohort = null, CheckedCurrent = false, StatusKey = LargeExistingListKey + "unavailable" };
            latest = latest with { Cohort = parent, CheckOriginals = !parent.UsesPublishedHeaders, CheckedCurrent = false };
            if (parent.Phase == MailCleaningCohortPhase.ImportedInert) return latest with { StatusKey = LargeExistingListKey + "imported" };
            if (parent.SourceScope != capture.Scope || !await OwnsLargeExistingListOperationAsync(capture, operation, token).ConfigureAwait(false))
                return latest with { StatusKey = LargeExistingListKey + "unavailable" };
            // The current configured store and same-snapshot original folder
            // routes, not a saved row or displayed count, establish this context.
            if (capture.HasMove)
            {
                var routes = await ReadExistingListMoveRoutesAsync(capture, parent.SourceDatabaseEpoch, token).ConfigureAwait(false);
                if (routes.SingleOrDefault(folder => folder.Id == capture.MoveDestination.FolderId) is not { } destination ||
                    destination.ProviderPath != capture.MoveDestination.ProviderPath || destination.Name != capture.MoveDestination.Name ||
                    parent.DestinationFolderId is not null && !LargeExistingListDestinationMatches(capture, parent))
                    return latest with { StatusKey = LargeExistingListKey + "unavailable" };
            }
            else if (parent.RowActionFormat != MailSubscriptionCurrentActionsFormat.RowActionFormat ||
                MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions))
                return latest with { StatusKey = LargeExistingListKey + "unavailable" };
            if (!await PublishLargeExistingListProgressAsync(capture, operation, latest, token).ConfigureAwait(false)) return latest;
            Task<OriginalSubscriptionContinuation>? actualInspection = null;
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsExistingListMoveContext(capture) || operation.Stamp is not { } stamp ||
                    !observedMailingListsPublication.IsCurrent(this, stamp) ||
                    !ReferenceEquals(LargeExistingListDisplay?.Operation, operation)) return false;
                // The actual method captures its original actor context before
                // starting the fully retained file/account/Data inspection.
                actualInspection = ObserveOriginalMailingListFrozenContinuationAsync(capture, parent, token);
                return true;
            }, token).ConfigureAwait(false);
            if (actualInspection is null) return latest with { StatusKey = LargeExistingListKey + "unavailable" };
            var observation = await actualInspection.ConfigureAwait(false);
            var matches = observation.Cohort == parent && observation.MatchesFormat(parent) && parent.CurrentActions == capture.CurrentActions;
            var reviewed = parent.Phase == MailCleaningCohortPhase.ReviewComplete &&
                parent.Counts.Reviewed == parent.Counts.Frozen && parent.ReviewFingerprint is not null;
            var ready = matches && observation.Disposition == MailCleaningCohortContinuationDisposition.Ready &&
                observation.RemainingCount is > 0 && observation.FitsRemaining(parent);
            var noRemaining = matches && observation.Disposition == MailCleaningCohortContinuationDisposition.NoRemaining && observation.RemainingCount == 0;
            var recovery = matches && observation.Disposition == MailCleaningCohortContinuationDisposition.RecoveryAvailable &&
                MailCleaningCohortStorageFormat.IsCanonicalId(observation.RecoveryBatchId);
            // ONE actual fully joined discharge observation. Every negative
            // fact additionally keeps its original parent identity; selecting a
            // different historical row cannot clear an older cleanup debt.
            var discharges = matches && parent.SourceScope == capture.Scope &&
                (ready || noRemaining && parent.Phase == MailCleaningCohortPhase.Terminal);
            var hold = Volatile.Read(ref largeExistingListNegativeHold);
            if (discharges && hold is not null && hold.CohortId == parent.Id && hold.Scope == parent.SourceScope)
                _ = Interlocked.CompareExchange(ref largeExistingListNegativeHold, null, hold);
            var cleanupHeld = latest.AcknowledgedCleanupHeld && !(discharges &&
                latest.AcknowledgedCleanupParent is { } cleanupParent && cleanupParent.Id == parent.Id && cleanupParent.SourceScope == parent.SourceScope);
            var retainUncertainty = latest.UncertainCohortId is not null && !(discharges && latest.UncertainCohortId == parent.Id);
            var settled = parent.Counts.Unconfirmed == 0 && parent.Counts.CleanupHeld == 0 &&
                !LargeExistingListHasCurrentActionDebt(parent) && !cleanupHeld;
            return latest with { Cohort = observation.Cohort ?? parent, Continuation = observation,
                CheckedCurrent = settled && matches && !retainUncertainty && (reviewed || ready || noRemaining),
                AcknowledgedCleanupHeld = cleanupHeld,
                AcknowledgedCleanupParent = cleanupHeld ? latest.AcknowledgedCleanupParent : null,
                UncertainCohortId = retainUncertainty ? latest.UncertainCohortId : null,
                StatusKey = recovery ? LargeExistingListKey + "recovery-available" :
                    retainUncertainty ? LargeExistingListKey + "unconfirmed" :
                    ready && settled ? LargeExistingListKey + "ready" :
                    reviewed && matches && settled ? LargeExistingListRecordedStatusKey(parent) :
                    (noRemaining || matches && parent.Phase == MailCleaningCohortPhase.Terminal) && settled
                        ? LargeExistingListKey + "finished" : LargeExistingListKey +
                        (observation.Disposition is MailCleaningCohortContinuationDisposition.SourceChanged or
                            MailCleaningCohortContinuationDisposition.Unavailable ? "unavailable" :
                            observation.Disposition == MailCleaningCohortContinuationDisposition.ImportedInert ? "imported" : "held") };
        });
    }

    [RelayCommand(CanExecute = nameof(CanReadSavedLargeExistingLists), FlowExceptionsToTaskScheduler = true)]
    private Task ReadSavedLargeExistingLists() => ReadSavedLargeExistingListsCore(null);

    [RelayCommand(CanExecute = nameof(CanReadNextSavedLargeExistingLists), FlowExceptionsToTaskScheduler = true)]
    private Task ReadNextSavedLargeExistingLists() => CanReadNextSavedLargeExistingLists
        ? ReadSavedLargeExistingListsCore(LargeExistingListDisplay!.AfterSavedId) : Task.CompletedTask;

    private Task ReadSavedLargeExistingListsCore(string? afterId)
    {
        if (!CanReadSavedLargeExistingLists || !TryCaptureExistingListMoveContext(out var captured) || captured is null) return Task.CompletedTask;
        var capture = captured;
        return StartLargeExistingListOperation(capture, LargeExistingListDisplay ?? new(), LargeExistingListKey + "checking",
            mayPause: false, async (store, operation, latest, token) =>
        {
            var records = await store.ListOriginalMailingListFrozenCohortsAsync(capture.Scope.AccountId, afterId,
                SavedLargeExistingListPageSize, token).ConfigureAwait(false);
            if (records.Count > SavedLargeExistingListPageSize) throw new InvalidDataException("The saved group page exceeds its bound.");
            var rows = records.Select(parent =>
            {
                var current=parent.RowActionFormat==MailSubscriptionCurrentActionsFormat.RowActionFormat;
                var title=current && !MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions)
                    ? capture.Locale["mail.subscription-actions.mark-read"].Text
                    : parent.DestinationDisplayName ?? capture.Locale[LargeExistingListKey+"pending-destination"].Text;
                var counts=current
                    ? parent.CurrentActionCounts is { } actual
                        ? capture.Locale.FormatValues("mail.subscription-actions.current.saved-row",
                            [parent.Counts.Frozen,actual.ReadUnentered,actual.MoveUnentered]).Text
                        : capture.Locale.FormatValues("mail.subscription-actions.current.saved-unknown",[parent.Counts.Frozen]).Text
                    : capture.Locale.FormatValues(LargeExistingListKey+"saved-row",[parent.Counts.Frozen,parent.Counts.Unentered,
                        parent.Counts.Unconfirmed+parent.Counts.CleanupHeld]).Text;
                var key=parent.Phase!=MailCleaningCohortPhase.ImportedInert && parent.SourceScope!=capture.Scope
                    ? LargeExistingListKey+"historical" : CurrentSubscriptionStatusKey(LargeExistingListRecordedStatusKey(parent),current);
                return new MailSubscriptionLargeCohortRowPresentation(title,counts,capture.Locale[key].Text) {Cohort=parent};
            }).ToArray();
            // Account-owned imported/historical records remain visible as
            // records even when their preserved source IDs are no longer this
            // exact current source. Every mutation checks the current scope.
            // The cursor follows the complete bounded account page.
            return latest with { Saved = Array.AsReadOnly(rows), SelectedSaved = null,
                AfterSavedId = records.LastOrDefault()?.Id, HasNextSavedPage = records.Count == SavedLargeExistingListPageSize,
                StatusKey = LargeExistingListKey + (rows.Length == 0 ? "saved-empty" : "saved-page") };
        });
    }

    [RelayCommand(CanExecute = nameof(CanInspectLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task InspectLargeExistingList() => InspectLargeExistingListCore(0);

    [RelayCommand(CanExecute = nameof(CanInspectNextLargeExistingListPage), FlowExceptionsToTaskScheduler = true)]
    private Task InspectNextLargeExistingListPage() => CanInspectNextLargeExistingListPage
        ? InspectLargeExistingListCore(LargeExistingListDisplay!.NextHeldOrdinal!.Value) : Task.CompletedTask;

    private Task InspectLargeExistingListCore(long firstOrdinal)
    {
        if (!CanInspectLargeExistingList || LargeExistingListDisplay is not { Cohort: { } known } state ||
            !TryCaptureExistingListMoveContext(out var captured) || captured is null) return Task.CompletedTask;
        var capture = captured;
        return StartLargeExistingListOperation(capture, state with { CheckedCurrent = false },
            LargeExistingListKey + "checking", mayPause: false, async (store, operation, latest, token) =>
        {
            var parent = await store.ReadOriginalMailingListFrozenCohortAsync(known.Id, token).ConfigureAwait(false);
            if (parent is null || parent.SourceScope != capture.Scope || firstOrdinal >= parent.Counts.Frozen)
                return latest with { HeldRows = [], NextHeldOrdinal = null, StatusKey = LargeExistingListKey + "unavailable" };
            var page = await store.ReadOriginalMailingListFrozenPageAsync(parent.Id, parent.Revision, firstOrdinal,
                (int)Math.Min(LargeExistingListPageSize, parent.Counts.Frozen - firstOrdinal), token).ConfigureAwait(false);
            if (page.Cohort.Id != parent.Id || page.Cohort.Revision != parent.Revision || page.FirstOrdinal != firstOrdinal ||
                page.Members.Count == 0 || page.Members.Count > LargeExistingListPageSize)
                throw new InvalidDataException("The held-member page changed.");
            var observations = page.CurrentRows.ToDictionary(row => row.Ordinal);
            var rows = page.Members.Where(member => member.CleanupHeld ||
                    member.CurrentActionRead is { } read && (read.ReadCleanupHeld || read.ReadProviderCleanupHeld ||
                        read.ReadLocalOutcome is MailSubscriptionReadLocalOutcome.Unconfirmed or MailSubscriptionReadLocalOutcome.NoEffect ||
                        read.ReadProviderObservation is MailSubscriptionReadProviderObservation.Held or MailSubscriptionReadProviderObservation.Unconfirmed) ||
                    (parent.RowActionFormat != MailSubscriptionCurrentActionsFormat.RowActionFormat ||
                        MailSubscriptionCurrentActionsFormat.HasMove(parent.CurrentActions)) && member.Outcome is
                        MailCleaningMemberOutcome.EffectUnconfirmed or MailCleaningMemberOutcome.NoEffect or MailCleaningMemberOutcome.Excluded ||
                    member.Review is not MailCleaningMemberReview.Eligible).Select(member =>
            {
                observations.TryGetValue(member.Ordinal, out var current);
                var read = member.CurrentActionRead;
                var key = member.CleanupHeld || read is {ReadCleanupHeld:true} or {ReadProviderCleanupHeld:true} ? "cleanup-held" :
                    read?.ReadLocalOutcome == MailSubscriptionReadLocalOutcome.Unconfirmed ||
                    read?.ReadProviderObservation is MailSubscriptionReadProviderObservation.Held or MailSubscriptionReadProviderObservation.Unconfirmed
                        ? "unconfirmed" : read?.ReadLocalOutcome == MailSubscriptionReadLocalOutcome.NoEffect ? "held-no-effect" :
                    member.Outcome == MailCleaningMemberOutcome.EffectUnconfirmed ? "unconfirmed" :
                    member.Outcome == MailCleaningMemberOutcome.NoEffect ? "held-no-effect" :
                    member.Outcome == MailCleaningMemberOutcome.Excluded ? "held-excluded" : member.Review switch
                    {
                        MailCleaningMemberReview.Protected => "held-protected",
                        MailCleaningMemberReview.Unknown => "held-unknown",
                        MailCleaningMemberReview.ChangedMissing => "held-changed",
                        _ => "held-unreviewed"
                    };
                return new MailSubscriptionExistingMoveRowPresentation(current?.Row?.Summary.Subject ??
                    capture.Locale[LargeExistingListKey + "held-unavailable"].Text, current?.Row?.Summary.From ?? string.Empty,
                    capture.Locale[CurrentSubscriptionStatusKey(LargeExistingListKey + key)].Text);
            }).ToArray();
            var next = firstOrdinal + page.Members.Count;
            return latest with { Cohort = parent, HeldRows = Array.AsReadOnly(rows),
                NextHeldOrdinal = next < parent.Counts.Frozen ? next : null,
                StatusKey = LargeExistingListKey + (rows.Length == 0 ? "held-page-empty" : "held-page") };
        });
    }

    [RelayCommand(CanExecute = nameof(CanRequestStopLargeExistingList))]
    private void RequestStopLargeExistingList()
    {
        if (!CanRequestStopLargeExistingList || FutureMailRoutingDisplay is not { ExistingMove.LargeCohort: { Cohort: { } parent } large } future) return;
        ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
            ? current with { FutureRouting = future with { ExistingMove = future.ExistingMove with
                { LargeCohort = large with { StopConfirmation = parent } } } } : current);
    }

    [RelayCommand(CanExecute = nameof(CanCancelStopLargeExistingList))]
    private void CancelStopLargeExistingList()
    {
        if (!CanCancelStopLargeExistingList || FutureMailRoutingDisplay is not { ExistingMove.LargeCohort: { } large } future) return;
        ChangeObservedMailingListsPresentation(current => ReferenceEquals(current.FutureRouting, future)
            ? current with { FutureRouting = future with { ExistingMove = future.ExistingMove with
                { LargeCohort = large with { StopConfirmation = null } } } } : current);
    }

    [RelayCommand(CanExecute = nameof(CanConfirmStopLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmStopLargeExistingList()
    {
        if (!CanConfirmStopLargeExistingList || LargeExistingListDisplay is not { StopConfirmation: { } parent } state ||
            !TryCaptureExistingListMoveContext(out var captured) || captured is null) return Task.CompletedTask;
        return StartLargeExistingListOperation(captured, state, LargeExistingListKey + "checking", mayPause: false,
            async (store, operation, latest, token) =>
            {
                if (!await OwnsLargeExistingListOperationAsync(captured, operation, token).ConfigureAwait(false)) return latest;
                var result = await store.SetOriginalMailingListFrozenPauseAsync(parent.Id, parent.Revision, stopRemaining: true, token).ConfigureAwait(false);
                return ApplyLargeExistingListResult(latest, result) with { StatusKey = result.Disposition == MailCleaningCohortDisposition.Complete
                    ? LargeExistingListKey + "stopped" : LargeExistingListKey + "held" };
            });
    }

    [RelayCommand(CanExecute = nameof(CanConfirmLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task ConfirmLargeExistingList() => IsCurrentSubscriptionParent
        ? ConfirmSubscriptionActions() : CanConfirmLargeExistingList
            ? MoveLargeExistingListCore(approveReviewedGroup: true) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanContinueLargeExistingList), FlowExceptionsToTaskScheduler = true)]
    private Task ContinueLargeExistingList() => RequiresCentralSubscriptionContinuation
        ? CanContinueLargeExistingList ? ConfirmSubscriptionActions() : Task.CompletedTask
        : CanContinueLargeExistingList ? MoveLargeExistingListCore(approveReviewedGroup: false) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanFinishLargeExistingListRecording), FlowExceptionsToTaskScheduler = true)]
    private Task FinishLargeExistingListRecording() => CanFinishLargeExistingListRecording &&
        LargeExistingListDisplay?.Continuation?.RecoveryBatchId is { } batchId
        ? MoveLargeExistingListCore(approveReviewedGroup: false, finishRecordedBatchOnly: batchId) : Task.CompletedTask;

    private Task MoveLargeExistingListCore(bool approveReviewedGroup, string? finishRecordedBatchOnly = null)
    {
        var recordingOnly = finishRecordedBatchOnly is not null;
        if (!(recordingOnly ? CanFinishLargeExistingListRecording &&
                LargeExistingListDisplay?.Continuation?.RecoveryBatchId == finishRecordedBatchOnly :
                approveReviewedGroup ? CanConfirmLargeExistingList : CanContinueLargeExistingList) ||
            ExistingListMoveDisplay?.Capture is not { } capture ||
            LargeExistingListDisplay is not { Cohort: { } reviewed } state) return Task.CompletedTask;
        // This exact complete root/count/mode and destination are captured by
        // the user's one consent. No page, arrival or changed choice extends it.
        return StartLargeExistingListOperation(capture, state with { CheckedCurrent = false },
            LargeExistingListKey + (recordingOnly ? "recording" : "moving"), mayPause: !recordingOnly, async (store, operation, latest, token) =>
        {
            var approved = reviewed;
            if (approveReviewedGroup)
            {
                if (!await OwnsLargeExistingListOperationAsync(capture, operation, token).ConfigureAwait(false)) return latest;
                var routes = await ReadExistingListMoveRoutesAsync(capture, reviewed.SourceDatabaseEpoch, token).ConfigureAwait(false);
                var destination = routes.SingleOrDefault(folder => folder.Id == capture.MoveDestination.FolderId);
                if (destination?.ProviderPath is null || destination.ProviderPath != capture.MoveDestination.ProviderPath ||
                    destination.Name != capture.MoveDestination.Name || reviewed.ReviewFingerprint is null)
                    return latest with { StatusKey = LargeExistingListKey + "unavailable" };
                if (!await OwnsLargeExistingListOperationAsync(capture, operation, token).ConfigureAwait(false)) return latest;
                var consent = await store.ApproveOriginalMailingListFrozenCohortAsync(reviewed.Id, reviewed.Revision,
                    reviewed.ReviewGeneration, reviewed.ReviewFingerprint, destination.Id, destination.ProviderPath,
                    destination.Name, token).ConfigureAwait(false);
                latest = ApplyLargeExistingListResult(latest, consent);
                if (consent.Disposition != MailCleaningCohortDisposition.Complete || consent.Cohort is not { } knownApproved) return latest;
                if (knownApproved.Id != reviewed.Id || knownApproved.SourceScope != reviewed.SourceScope ||
                    knownApproved.SourceDatabaseEpoch != reviewed.SourceDatabaseEpoch || knownApproved.MembershipFingerprint != reviewed.MembershipFingerprint ||
                    knownApproved.ReviewGeneration != reviewed.ReviewGeneration || knownApproved.ReviewFingerprint != reviewed.ReviewFingerprint ||
                    knownApproved.Counts.Frozen != reviewed.Counts.Frozen || knownApproved.UsesPublishedHeaders != reviewed.UsesPublishedHeaders ||
                    knownApproved.Phase != MailCleaningCohortPhase.Approved || !LargeExistingListDestinationMatches(capture, knownApproved))
                    return latest with { CheckedCurrent = false, StatusKey = LargeExistingListKey + "held" };
                approved = knownApproved;
            }
            latest = latest with { Cohort = approved, CheckedCurrent = false,
                StatusKey = LargeExistingListKey + (recordingOnly ? "recording" : "moving") };
            if (!await PublishLargeExistingListProgressAsync(capture, operation, latest, token).ConfigureAwait(false)) return latest;
            Task? fullTask = null;
            OriginalMailingListFrozenCohort? settled = null;
            var occupied = false;
            bool OwnsConsent() => OwnsExistingListMoveContext(capture) && operation.Stamp is { } stamp &&
                observedMailingListsPublication.IsCurrent(this, stamp) &&
                ReferenceEquals(LargeExistingListDisplay?.Operation, operation) &&
                AllowsAppEffect(TapalAppEffect.ImportOrCleanup) && AllowsAppEffect(TapalAppEffect.ProviderMailChanges) &&
                LargeExistingListDisplay?.Cohort is { } displayed && displayed.Id == approved.Id &&
                displayed.SourceScope == approved.SourceScope && displayed.SourceDatabaseEpoch == approved.SourceDatabaseEpoch &&
                displayed.MembershipFingerprint == approved.MembershipFingerprint && displayed.ReviewGeneration == approved.ReviewGeneration &&
                displayed.ReviewFingerprint == approved.ReviewFingerprint && displayed.Counts.Frozen == approved.Counts.Frozen &&
                displayed.UsesPublishedHeaders == approved.UsesPublishedHeaders && LargeExistingListDestinationMatches(capture, displayed);
            await PublishMailContentRefreshProjectionAsync(() =>
            {
                if (!OwnsConsent()) return false;
                // ONE admission spans the whole original parent driver. The
                // driver reuses the original exact-move core for each child;
                // it must not reserve this same capacity-one owner again.
                fullTask = StartCleaningExactMoveOwnedTask(async () =>
                {
                    operation.InvokedParent = approved;
                    settled = await ExecuteOriginalMailingListFrozenCohortAsync(capture, approved, OwnsConsent,
                        () => operation.PauseRequested, async parent =>
                        {
                            latest = latest with { Cohort = parent, CheckedCurrent = false,
                                StatusKey = LargeExistingListKey + (recordingOnly ? "recording" : operation.PauseRequested ? "pause-requested" : "moving") };
                            await PublishLargeExistingListProgressAsync(capture, operation, latest, CancellationToken.None).ConfigureAwait(false);
                        }, known => RetainKnownLargeExistingListChildAsync(capture, operation, known), async purpose =>
                        {
                            latest = latest with { StatusKey = recordingOnly && (purpose is "preparing" or "moving")
                                ? LargeExistingListKey + "recording" : LargeExistingListPurposeKey(purpose, operation.PauseRequested) };
                            await PublishLargeExistingListProgressAsync(capture, operation, latest, CancellationToken.None).ConfigureAwait(false);
                        }, async parent =>
                        {
                            latest = latest with { Cohort = parent, CheckedCurrent = false, Continuation = null };
                            // Known DATA is retained before the fallible final
                            // presentation or optional original folder refresh.
                            operation.Retained = latest;
                            await PublishKnownLargeExistingListResultBeforeRefreshAsync(capture, operation, latest, parent).ConfigureAwait(false);
                        }, finishRecordedBatchOnly, token).ConfigureAwait(false);
                }, confirmation: true, ownsCapturedContext: OwnsConsent, presentOccupied: _ => occupied = true);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            if (fullTask is not null) await fullTask.ConfigureAwait(false);
            if (settled is null) return latest with { CheckedCurrent = false,
                StatusKey = LargeExistingListKey + (occupied ? "held" : "unavailable") };
            return latest with { Cohort = settled, CheckedCurrent = false, Continuation = null };
        });
    }
}

public sealed record MailSubscriptionLargeCohortRowPresentation(string Destination, string Counts, string Status)
{
    internal OriginalMailingListFrozenCohort Cohort { get; init; } = null!;
}
