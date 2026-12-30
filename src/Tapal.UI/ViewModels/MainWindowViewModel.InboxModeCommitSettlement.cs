// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The exact known file outcome survives before any fallible UI publication.
    // The optional origin permits only a separately proved transfer of its intent.
    private InboxModeCommitReceipt? knownInboxModeCommitReceipt;
    private InboxModeCommitOrigin? knownInboxModeCommitOrigin;
    private long settledInboxModePresentationRevision;
    private int inboxModeCommitPublicationDepth;
    private InboxModeCommitSettlement? latestInboxModeCommitSettlement;

    private sealed record InboxModeCommitOrigin(
        InboxModeCommitReceipt Receipt, MailListContinuity? Original,
        InboxModeCommand Command);

    private sealed class InboxModeCommitSettlement(
        InboxModeCommitReceipt receipt, InboxModeCommitOrigin? origin,
        MailListSelectionWitness source, MailListContinuity current)
    {
        internal readonly InboxModeCommitReceipt Receipt = receipt;
        internal readonly InboxModeCommitOrigin? Origin = origin;
        internal readonly MailListSelectionWitness Source = source;
        internal readonly MailListContinuity Current = current;
        internal MailListContinuity? TransferredOriginal;
        internal Task? ActualProducer;
        internal bool CoordinatorEntered;
        internal MailListSelectionWitness? AppliedSource;
    }

    private bool HasPendingKnownInboxModeCommit =>
        Volatile.Read(ref knownInboxModeCommitReceipt) is { } receipt &&
        receipt.CommitOrdinal > Interlocked.Read(ref settledInboxModePresentationRevision);

    private void RetainKnownInboxModeCommit(InboxModeCommitReceipt receipt,
        MailListContinuity? original, InboxModeCommand command)
    {
        if (receipt.Status != InboxModeCommitStatus.Committed) return;
        while (true)
        {
            var prior = Volatile.Read(ref knownInboxModeCommitReceipt);
            if (prior is not null && prior.CommitOrdinal > receipt.CommitOrdinal) return;
            if (ReferenceEquals(prior, receipt) ||
                ReferenceEquals(Interlocked.CompareExchange(
                    ref knownInboxModeCommitReceipt, receipt, prior), prior)) break;
        }
        // Raw receipt is already retained if optional origin construction fails.
        var origin = new InboxModeCommitOrigin(receipt, original, command);
        while (ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), receipt))
        {
            var prior = Volatile.Read(ref knownInboxModeCommitOrigin);
            if (prior is not null && prior.Receipt.CommitOrdinal > receipt.CommitOrdinal) return;
            if (ReferenceEquals(Interlocked.CompareExchange(
                    ref knownInboxModeCommitOrigin, origin, prior), prior)) return;
        }
    }

    private bool CanReceiveKnownInboxModeCommit =>
        initialized && !disposed && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        !mailContentActorHandoffUnavailable &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        IsInboxSection && SelectedAccount is not null && SelectedFolder is not null &&
        !isAllMailReturnPending && mailListSynchronousNotificationDepth == 0 &&
        inboxModeCommitPublicationDepth == 0 && mailContentPageProjectionDepth == 0 &&
        folderProjectionDepth == 0 && accountRefreshProjectionDepth == 0 &&
        !suppressSelectionLoads && !suppressSourceSelection && !suppressInboxSearchDispatch;

    private InboxModeCommitSettlement? StartKnownInboxModeCommitSettlement(
        InboxModeCommitReceipt? originalReceipt = null, bool newOrdinaryReceiver = false)
    {
        if (!CanReceiveKnownInboxModeCommit || !HasPendingKnownInboxModeCommit ||
            Volatile.Read(ref knownInboxModeCommitReceipt) is not { } receipt ||
            !inboxModePreferenceService.CanSettleCommitted(receipt,
                appliedInboxModeCommitRevision)) return null;
        if (latestInboxModeCommitSettlement is { } prior)
        {
            if (prior.CoordinatorEntered && prior.ActualProducer is null ||
                prior.ActualProducer is { IsCompleted: false }) return null;
            if (!newOrdinaryReceiver && ReferenceEquals(prior.Receipt, receipt) &&
                (OwnsMailListTransitionSource(prior.Source) ||
                 prior.AppliedSource is { } applied && OwnsMailListTransitionSource(applied))) return null;
        }
        var origin = Volatile.Read(ref knownInboxModeCommitOrigin);
        if (!ReferenceEquals(originalReceipt, receipt) && ReferenceEquals(origin?.Receipt, receipt) &&
            latestInboxModeCommitSettlement?.TransferredOriginal is not null &&
            origin.Command.Actual is { IsCompleted: false }) return null;
        var source = new MailListSelectionWitness(mailListTransitionGeneration,
            selectedAccount, selectedFolder, selectedAccountSelectionIntentRevision,
            selectedFolderSelectionIntentRevision, CaptureMailListControlWitness());
        var current = CaptureMailListContinuity() with { ExpectedRefresh = CaptureMailRefreshIntent() };
        if (current.ExpectedRefresh is null || !OwnsMailListTransitionSource(source)) return null;
        if (!ReferenceEquals(origin?.Receipt, receipt)) origin = null;
        // A background receiver never revives an old command's later scope edits.
        if (!ReferenceEquals(originalReceipt, receipt)) origin = null;
        var settlement = new InboxModeCommitSettlement(receipt, origin, source, current);
        latestInboxModeCommitSettlement = settlement; // Before coordinator callback entry.
        settlement.CoordinatorEntered = true;
        var start = mailContentRefreshProducers.TryStartLatest(
            flight => RunKnownInboxModeCommitSettlementAsync(settlement, flight));
        settlement.ActualProducer = start.Producer;
        if (start.Admission != FilesPageProducerAdmission.Accepted &&
            ReferenceEquals(latestInboxModeCommitSettlement, settlement))
            latestInboxModeCommitSettlement = null;
        return start.Admission == FilesPageProducerAdmission.Accepted && start.Producer is not null
            ? settlement : null;
    }

    private async Task<MailListContinuity?> ReceiveKnownInboxModeCommitAsync(
        InboxModeCommitReceipt? receipt = null, bool newOrdinaryReceiver = false)
    {
        InboxModeCommitSettlement? settlement = null;
        _ = await PublishMailContentRefreshProjectionAsync(() =>
        {
            using var receiverInvocation = new BackgroundOwnedInvocationScope(this);
            settlement = StartKnownInboxModeCommitSettlement(receipt, newOrdinaryReceiver);
            return settlement is not null;
        }, CancellationToken.None);
        if (settlement?.ActualProducer is not { } actual) return null;
        await actual;
        return settlement.TransferredOriginal;
    }

    private async Task RunKnownInboxModeCommitSettlementAsync(
        InboxModeCommitSettlement settlement, FilesPageProducerCoordinator.Flight flight)
    {
        MailListContinuity? admitted = null;
        var transferOriginal = false;
        using var invocation = new BackgroundOwnedInvocationScope(this);
        try
        {
            var applied = await PublishMailContentRefreshProjectionAsync(() =>
            {
                // The Action-only headless queue need not inherit an ambient
                // scope from this off-actor producer. Own this exact UI callback.
                using var publicationInvocation = new BackgroundOwnedInvocationScope(this);
                if (!CanReceiveKnownInboxModeCommit || !flight.IsCurrent ||
                    !ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), settlement.Receipt) ||
                    !OwnsMailListTransitionSource(settlement.Source) ||
                    !inboxModePreferenceService.CanSettleCommitted(settlement.Receipt,
                        appliedInboxModeCommitRevision)) return false;
                var receipt = settlement.Receipt;
                var document = receipt.Document;
                if (document is null) return false;
                transferOriginal = settlement.Origin?.Original is { } original &&
                    IsMailListTransitionSourceCurrent(original);
                inboxModeCommitPublicationDepth++;
                try
                {
                    // The required source was captured before coordinator entry,
                    // whose cancellation callbacks can synchronously select C.
                    admitted = BeginMailListTransition(MailListTransitionKind.Mode,
                        settlement.Current, settlement.Source);
                    if (admitted is null) return false;
                    var continuity = admitted;
                    var owner = RunMailListNotification(() =>
                        ReserveMailListTransitionContentOwner(continuity));
                    if (owner is null) return false;
                    bool OwnsBeforeApply() => flight.IsCurrent &&
                        ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), receipt) &&
                        OwnsMailListCommandControls(continuity, owner.Value);
                    if (!OwnsBeforeApply()) return false;
                    if (receipt.CommitOrdinal > appliedInboxModeCommitRevision &&
                        !inboxModePreferenceService.TryApplyCommitted(receipt,
                            ref inboxModePreferences, ref inboxModesRecovered,
                            ref appliedInboxModeCommitRevision, rejectNewerPendingIntent: true)) return false;
                    if (receipt.CommitOrdinal != appliedInboxModeCommitRevision ||
                        !inboxModePreferenceService.CanSettleCommitted(receipt,
                            appliedInboxModeCommitRevision)) return false;
                    // Only the received exact commit accounts for this advance.
                    continuity = continuity with
                    {
                        Controls = continuity.Controls! with { ModeCommitRevision = receipt.CommitOrdinal }
                    };
                    bool Owns() => flight.IsCurrent &&
                        ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), receipt) &&
                        inboxModePreferenceService.CommitRevision == receipt.CommitOrdinal &&
                        OwnsMailListCommandControls(continuity, owner.Value);
                    if (!Owns()) return false;
                    continuity = AdvanceExpectedMailListControl(continuity, MailListOwnedControl.View);
                    if (mailWorkspaceSession.AdvanceViewGeneration() !=
                        continuity.Controls!.ViewGeneration || !Owns()) return false;
                    var effective = IsInboxModeAvailable
                        ? InboxModePreferenceService.ModeFor(document, continuity.Source!.ModeAccountId)
                        : InboxPresentationMode.Classic;
                    var originalQuery = continuity.ExpectedRefresh!;
                    continuity = continuity with
                    {
                        ModeCommand = transferOriginal ? settlement.Origin!.Command : null,
                        ExpectedRefresh = originalQuery with
                        {
                            Scope = originalQuery.Scope with
                            {
                                InboxMode = effective,
                                GroupedDimension = effective == InboxPresentationMode.Grouped
                                    ? groupedMailboxDimension
                                    : InboxGroupingDimension.Sender
                            },
                            ViewGeneration = continuity.Controls.ViewGeneration
                        },
                        ModeCommitReceipt = receipt
                    };
                    admitted = continuity;
                    settlement.AppliedSource = new MailListSelectionWitness(
                        continuity.TransitionId, continuity.Source!.Account, continuity.Source.Folder,
                        continuity.Source.AccountIntentRevision, continuity.Controls!.FolderIntent,
                        continuity.Controls);
                    NotifyInboxModeChanged(continuation: Owns);
                    if (!Owns()) return false;
                    // Current source admission, never the superseded caller's tail.
                    if (transferOriginal)
                    {
                        settlement.TransferredOriginal = continuity;
                        return true;
                    }
                    return true;
                }
                finally
                {
                    inboxModeCommitPublicationDepth--;
                    ObserveObservedMailingListsContextAfterOriginalOwner();
                }
            }, CancellationToken.None);
            if (!applied || admitted is null || !flight.IsCurrent) return;
            if (settlement.TransferredOriginal is not null) return;
            _ = await LoadMailListTransitionAsync(admitted,
                beforeTransitionAdmission: () => flight.IsCurrent);
        }
        catch (Exception error)
        {
            lock (backgroundOwnedWorkGate) backgroundOwnedWorkFailure ??= error;
            throw;
        }
        // No same-failure retry or old-origin tail. The exact receipt stays
        // pending until a later ordinary source/module/page receiver admits it.
    }

    private void ObserveKnownInboxModeCommit(bool newOrdinaryReceiver = false)
    {
        using var receiverInvocation = new BackgroundOwnedInvocationScope(this);
        if (CanReceiveKnownInboxModeCommit)
            _ = StartKnownInboxModeCommitSettlement(newOrdinaryReceiver: newOrdinaryReceiver);
    }

    private void AcknowledgeInboxModePresentation(MailListContinuity continuity)
    {
        if (continuity.ModeCommitReceipt is not { } receipt ||
            !ReferenceEquals(Volatile.Read(ref knownInboxModeCommitReceipt), receipt) ||
            receipt.CommitOrdinal != appliedInboxModeCommitRevision ||
            inboxModePreferenceService.CommitRevision != receipt.CommitOrdinal) return;
        var prior = Interlocked.Read(ref settledInboxModePresentationRevision);
        if (receipt.CommitOrdinal > prior)
            Interlocked.CompareExchange(ref settledInboxModePresentationRevision,
                receipt.CommitOrdinal, prior);
        var origin = Volatile.Read(ref knownInboxModeCommitOrigin);
        if (ReferenceEquals(origin?.Receipt, receipt))
            Interlocked.CompareExchange(ref knownInboxModeCommitOrigin, null, origin);
    }
}
