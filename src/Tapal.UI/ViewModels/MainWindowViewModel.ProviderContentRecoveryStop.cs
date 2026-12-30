using System.Globalization;
using Tapal.App.Services;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Each replacement is immutable; the active owner keeps its last snapshot
    // through cancellation, actor loss, and disposal. UI callbacks never own it.
    private sealed record ProviderContentStopAcknowledgement(
        string Token, ProviderContentAbandonmentKind Kind, bool TicketCancellationChanged);

    private sealed record ProviderContentStopReceipt(
        long OperationId, SelectedAccountFlight Selection, string AccountId, int Total,
        IReadOnlyList<ProviderContentStopAcknowledgement> Acknowledged,
        string? ActiveToken, string? UnconfirmedToken, bool Interrupted,
        Guid? JournalOperationId = null, bool UsedDurableJournal = false,
        string? PrepareHoldCode = null)
    {
        internal string Description()
        {
            if (!string.IsNullOrWhiteSpace(PrepareHoldCode))
                return $"Download stop held before effect ({PrepareHoldCode}).";

            var counts = new int[7];
            var cancelled = 0;
            foreach (var item in Acknowledged)
            {
                counts[(int)item.Kind]++;
                if (item.TicketCancellationChanged) cancelled++;
            }
            var uncertain = UnconfirmedToken is null ? 0 : 1;
            return DescribeProviderContentStops(counts, cancelled, uncertain,
                Total - Acknowledged.Count - uncertain, Interrupted);
        }
    }

    private sealed class ProviderContentRecoveryStopOwner(
        CancellationTokenSource cancellation, ProviderContentRecoveryReview review,
        ActorProviderContentStopStartHandoff start,
        ActorResultPublicationHandoff presentation, ProviderContentStopReceipt receipt,
        long statusRevision)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal ProviderContentRecoveryReview Review { get; } = review;
        internal ActorProviderContentStopStartHandoff Start { get; } = start;
        internal ActorResultPublicationHandoff Presentation { get; } = presentation;
        internal ProviderContentStopReceipt Receipt { get; set; } = receipt;
        internal long StatusRevision { get; } = statusRevision;
        // Access under labelCategorySaveOperationGate. This intent closes the
        // next effect admission before CancellationToken callbacks can reenter.
        internal bool CancellationRequested { get; set; }
        internal TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private ProviderContentRecoveryStopOwner? providerContentRecoveryStopOwner;
    private readonly HashSet<ProviderContentRecoveryStopOwner> providerContentRecoveryActiveStops = [];
    private ProviderContentStopReceipt? providerContentRecoveryLastStopReceipt;
    private long providerContentRecoveryNextStopOperationId;
    private bool providerContentRecoveryStopAdmissionClosed;
    private long providerContentRecoveryLifecycleTransitionVersion;
    private Task? providerContentRecoveryStopCloseTask;

    internal Guid? LastStopJournalOperationId => providerContentRecoveryLastStopReceipt?.JournalOperationId;
    internal bool LastStopUsedDurableJournal => providerContentRecoveryLastStopReceipt?.UsedDurableJournal == true;
    internal string? LastStopPrepareHoldCode => providerContentRecoveryLastStopReceipt?.PrepareHoldCode;
    internal int LastStopAcknowledgedCount => providerContentRecoveryLastStopReceipt?.Acknowledged.Count ?? 0;
    internal string? LastStopUnconfirmedToken => providerContentRecoveryLastStopReceipt?.UnconfirmedToken;
    internal bool LastStopInterrupted => providerContentRecoveryLastStopReceipt?.Interrupted == true;

    private void AdvanceProviderContentRecoveryLifecycleTransition()
    {
        lock (labelCategorySaveOperationGate)
            providerContentRecoveryLifecycleTransitionVersion =
                checked(providerContentRecoveryLifecycleTransitionVersion + 1);
    }

    private bool OwnsProviderContentRecoveryStopUnderGate(
        ProviderContentRecoveryStopOwner owner, bool requireActor = true) =>
        !disposed && !providerContentRecoveryStopAdmissionClosed &&
        ReferenceEquals(providerContentRecoveryStopOwner, owner) &&
        ReferenceEquals(providerContentRecoveryCts, owner.Cancellation) &&
        !owner.CancellationRequested && !owner.Cancellation.IsCancellationRequested &&
        providerContentRecoverySelectionVersion == owner.Review.SelectionVersion &&
        OwnsSelectedAccountFlight(owner.Review.Selection, requireActor) &&
        string.Equals(owner.Review.AccountId, owner.Review.Selection.Account?.Id,
            StringComparison.Ordinal);

    private bool OwnsProviderContentRecoveryStop(
        ProviderContentRecoveryStopOwner owner, bool requireActor = true)
    {
        lock (labelCategorySaveOperationGate)
            return OwnsProviderContentRecoveryStopUnderGate(owner, requireActor);
    }

    private void StoreProviderContentStopReceiptUnderGate(ProviderContentRecoveryStopOwner owner,
        ProviderContentStopReceipt receipt)
    {
        owner.Receipt = receipt;
        // No observer runs here. An older producer can retain its own receipt,
        // but cannot overwrite a newer operation's current presentation slot.
        if (providerContentRecoveryLastStopReceipt?.OperationId == receipt.OperationId)
            providerContentRecoveryLastStopReceipt = receipt;
    }

    private Task<ProviderContentAbandonmentResult>? StartProviderContentStopUnderActor(
        ProviderContentRecoveryStopOwner owner, IProviderContentAbandonmentStore store,
        ProviderContentFetchTicket ticket)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (!OwnsProviderContentRecoveryStopUnderGate(owner) ||
                owner.Receipt.ActiveToken is not null || owner.Receipt.UnconfirmedToken is not null)
                return null;
            // The bridge invokes this callback on the exact actor. Hold the VM
            // owner gate across reservation and the synchronous store Task call.
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with { ActiveToken = ticket.Token });
            return store.AbandonProviderContentAttemptAsync(
                owner.Review.AccountId, ticket, owner.Cancellation.Token);
        }
    }

    private Task<ProviderContentAbandonmentResult>? StartProviderContentJournalStopUnderActor(
        ProviderContentRecoveryStopOwner owner, IProviderContentStopEffectStore effectStore,
        ProviderContentStopEffectCapability capability, ProviderContentFetchTicket ticket)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (!OwnsProviderContentRecoveryStopUnderGate(owner) ||
                owner.Receipt.ActiveToken is not null || owner.Receipt.UnconfirmedToken is not null)
                return null;
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with { ActiveToken = ticket.Token });
            return effectStore.AbandonClaimedProviderContentAttemptAsync(
                capability, owner.Cancellation.Token);
        }
    }

    private void MarkProviderContentStopPrepareHold(ProviderContentRecoveryStopOwner owner, string holdCode)
    {
        lock (labelCategorySaveOperationGate)
        {
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with
                {
                    PrepareHoldCode = holdCode,
                    Interrupted = true
                });
        }
    }

    private void AcknowledgeProviderContentStop(ProviderContentRecoveryStopOwner owner,
        ProviderContentFetchTicket ticket, ProviderContentAbandonmentResult result)
    {
        // This validation reads only captured values. A returned typed result
        // becomes an acknowledgement before any status/audit callback runs.
        ValidateProviderContentAbandonmentResult(ticket, result);
        lock (labelCategorySaveOperationGate)
        {
            if (owner.Receipt.ActiveToken != ticket.Token ||
                owner.Receipt.UnconfirmedToken is not null)
                throw new InvalidOperationException("Stop ticket reservation changed before acknowledgement.");
            var items = owner.Receipt.Acknowledged.ToArray();
            var next = new ProviderContentStopAcknowledgement[items.Length + 1];
            Array.Copy(items, next, items.Length);
            next[^1] = new(ticket.Token, result.Kind, result.TicketCancellationChanged);
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with { Acknowledged = Array.AsReadOnly(next), ActiveToken = null });
        }
    }

    private void MarkProviderContentStopUnconfirmed(ProviderContentRecoveryStopOwner owner,
        ProviderContentFetchTicket ticket)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (owner.Receipt.UnconfirmedToken is not null) return;
            // A claimed store call can commit before throwing or cancellation.
            // The reserved token is never silently counted as not attempted.
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with
                {
                    UnconfirmedToken = owner.Receipt.ActiveToken ?? ticket.Token,
                    ActiveToken = null,
                    Interrupted = true
                });
        }
    }

    private void MarkProviderContentStopInterrupted(ProviderContentRecoveryStopOwner owner)
    {
        lock (labelCategorySaveOperationGate)
        {
            var active = owner.Receipt.ActiveToken;
            StoreProviderContentStopReceiptUnderGate(owner,
                owner.Receipt with
                {
                    ActiveToken = null,
                    UnconfirmedToken = active ?? owner.Receipt.UnconfirmedToken,
                    Interrupted = true
                });
        }
    }

    private async Task RunOwnedProviderContentStopAsync(
        ProviderContentRecoveryReview review, IProviderContentAbandonmentStore store)
    {
        var selection = CaptureSelectedAccountFlight();
        if (!OwnsSelectedAccountFlight(selection) ||
            review.Selection.SetterRevision != selection.SetterRevision ||
            !ReferenceEquals(review.Selection.Account, selection.Account) ||
            statusPresentationActor is null) return;

        ActorProviderContentStopStartHandoff? start = null;
        ActorResultPublicationHandoff? presentation = null;
        try
        {
            if (mcpHeadlessHost is not null && statusPresentationActor.IsHeadless)
            {
                start = ActorProviderContentStopStartHandoff.ForCurrentHeadlessHost(mcpHeadlessHost);
                presentation = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
            }
            else if (!statusPresentationActor.IsHeadless)
            {
                start = ActorProviderContentStopStartHandoff.ForCurrentLiveActor(statusPresentationActor);
                presentation = ActorResultPublicationHandoff.ForCurrentLiveActor(statusPresentationActor);
            }
            else return;
        }
        catch (Exception)
        {
            _ = start?.CloseAdmission();
            _ = presentation?.CloseAdmission();
            return;
        }
        if (start is null || presentation is null) return;

        var rosterCheck = VerifyStopRosterCommonIncarnation(
            review.AccountId,
            review.Tickets.Select(t => (t.Token, t.AccountId, t.AccountIncarnationId)).ToArray());
        var useDurableJournal = store is IProviderContentStopPreclaimStore and IProviderContentStopEffectStore &&
            rosterCheck.CanOfferJournalStop &&
            !string.IsNullOrWhiteSpace(rosterCheck.CommonAccountIncarnationId);
        var journalOperationId = useDurableJournal ? Guid.NewGuid() : (Guid?)null;
        var commonIncarnation = rosterCheck.CommonAccountIncarnationId;

        var operation = new CancellationTokenSource();
        ProviderContentRecoveryStopOwner owner;
        lock (labelCategorySaveOperationGate)
        {
            if (!CanStopReviewedProviderContentAttempts ||
                !ReferenceEquals(providerContentRecoveryReview, review) ||
                !OwnsSelectedAccountFlight(selection) || providerContentRecoveryStopAdmissionClosed)
            {
                _ = start.CloseAdmission();
                _ = presentation.CloseAdmission();
                operation.Dispose();
                return;
            }
            var receipt = new ProviderContentStopReceipt(
                checked(++providerContentRecoveryNextStopOperationId), selection,
                review.AccountId, review.Tickets.Count,
                Array.AsReadOnly(Array.Empty<ProviderContentStopAcknowledgement>()),
                null, null, false, journalOperationId, useDurableJournal, null);
            owner = new ProviderContentRecoveryStopOwner(operation, review, start,
                presentation, receipt, Interlocked.Read(ref forwardStatusAssignmentVersion));
            providerContentRecoveryStopOwner = owner;
            providerContentRecoveryActiveStops.Add(owner);
            providerContentRecoveryLastStopReceipt = receipt;
            // Consume the exact confirmed review once before notifying anybody.
            providerContentRecoveryReview = null;
            isProviderContentRecoveryConfirmationOpen = false;
            providerContentRecoveryCts = operation;
            isProviderContentRecoveryBusy = true;
            isAccountLifecycleBusy = true;
            AdvanceProviderContentRecoveryLifecycleTransition();
            providerContentRecoveryStatus = "Stopping reviewed download attempts…";
        }

        try
        {
            NotifyProviderContentStopStartOnActor(owner);
            if (useDurableJournal &&
                journalOperationId is { } opGuid &&
                commonIncarnation is not null &&
                store is IProviderContentStopPreclaimStore preclaimStore &&
                store is IProviderContentStopEffectStore effectStore)
            {
                await ExecuteJournalStopRosterAsync(
                    owner, review, preclaimStore, effectStore, opGuid, commonIncarnation, operation.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                await ExecuteLegacyDirectStopRosterAsync(owner, review, store, operation.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Busy retry cancellation or an unexpected local error can stop
            // admission; a reserved token remains explicitly unconfirmed.
            MarkProviderContentStopInterrupted(owner);
        }
        finally
        {
            try { await PublishProviderContentStopReleaseOnActorAsync(owner).ConfigureAwait(false); }
            catch (Exception) { /* Receipt remains authoritative. */ }
            finally
            {
                RetireProviderContentStopWithoutActor(owner);
                try { await start.CloseAdmission().ConfigureAwait(false); }
                catch (Exception) { /* The producer has already observed its effect. */ }
                try { await presentation.CloseAdmission().ConfigureAwait(false); }
                catch (Exception) { /* The receipt remains held in the VM. */ }
                // Completion is the producer join: signal only after its
                // effect, both actor handoffs, cancellation source and active
                // owner registry have settled. No producer work follows it.
                operation.Dispose();
                lock (labelCategorySaveOperationGate)
                {
                    providerContentRecoveryActiveStops.Remove(owner);
                    owner.Completion.TrySetResult(true);
                }
            }
        }
    }

    private async Task ExecuteJournalStopRosterAsync(
        ProviderContentRecoveryStopOwner owner,
        ProviderContentRecoveryReview review,
        IProviderContentStopPreclaimStore preclaimStore,
        IProviderContentStopEffectStore effectStore,
        Guid journalOperationId,
        string commonIncarnation,
        CancellationToken cancellationToken)
    {
        var rosterRequest = new ProviderContentStopRosterRequest(
            journalOperationId, review.AccountId, commonIncarnation, review.Tickets);

        try
        {
            if (preclaimStore is SqliteLocalMailStore sqlStore)
            {
                var headStore = new SecretStoreProviderContentStopHistoryHeadStore(platformServices.SecretStore);
                var admission = await sqlStore.PrepareProviderContentStopRosterWithRetentionAsync(
                    rosterRequest, DateTimeOffset.UtcNow, headStore,
                    allowInitialBootstrapOnEmptyHistory: true, cancellationToken).ConfigureAwait(false);
                if (!admission.Admitted)
                {
                    MarkProviderContentStopPrepareHold(
                        owner, admission.HoldCode ?? "stop_roster_prepare_held");
                    return;
                }
            }
            else
            {
                await preclaimStore.PrepareProviderContentStopRosterAsync(
                    rosterRequest, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException ex)
        {
            MarkProviderContentStopPrepareHold(
                owner, string.IsNullOrWhiteSpace(ex.Message) ? "stop_roster_prepare_held" : "stop_roster_prepare_rejected");
            return;
        }
        catch (InvalidDataException)
        {
            MarkProviderContentStopPrepareHold(owner, "stop_roster_prepare_invalid_data");
            return;
        }

        for (var ordinal = 0; ordinal < review.Tickets.Count; ordinal++)
        {
            if (!OwnsProviderContentRecoveryStop(owner, requireActor: false))
            {
                MarkProviderContentStopInterrupted(owner);
                break;
            }

            var ticket = review.Tickets[ordinal];
            ProviderContentStopEffectCapability capability;
            try
            {
                capability = await preclaimStore.CommitProviderContentStopPreclaimAsync(
                    new ProviderContentStopClaimRequest(
                        journalOperationId, review.AccountId, commonIncarnation, ordinal, ticket),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Preclaim may have committed before throwing; treat as Unconfirmed and never retry.
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }

            ActorProviderContentStopStartSubmission submission;
            var retryDelayMs = 25;
            while (true)
            {
                submission = owner.Start.TryStartStop(
                    () => StartProviderContentJournalStopUnderActor(owner, effectStore, capability, ticket),
                    cancellationToken);
                if (submission.Admission != StatusActorAdmission.Busy) break;
                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                retryDelayMs = Math.Min(250, retryDelayMs * 2);
            }

            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }

            ActorProviderContentStopStartSettlement started;
            try { started = await submission.Receipt.Settlement.ConfigureAwait(false); }
            catch (Exception)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }

            if (started.Kind != ActorProviderContentStopStartKind.Started || started.Effect is null)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }

            try
            {
                var result = await started.Effect.ConfigureAwait(false);
                AcknowledgeProviderContentStop(owner, ticket, result);
            }
            catch (Exception)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }
        }
    }

    private async Task ExecuteLegacyDirectStopRosterAsync(
        ProviderContentRecoveryStopOwner owner,
        ProviderContentRecoveryReview review,
        IProviderContentAbandonmentStore store,
        CancellationToken cancellationToken)
    {
        foreach (var ticket in review.Tickets)
        {
            ActorProviderContentStopStartSubmission submission;
            var retryDelayMs = 25;
            while (true)
            {
                submission = owner.Start.TryStartStop(
                    () => StartProviderContentStopUnderActor(owner, store, ticket), cancellationToken);
                if (submission.Admission != StatusActorAdmission.Busy) break;
                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
                retryDelayMs = Math.Min(250, retryDelayMs * 2);
            }
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null)
            {
                MarkProviderContentStopInterrupted(owner);
                break;
            }
            ActorProviderContentStopStartSettlement started;
            try { started = await submission.Receipt.Settlement.ConfigureAwait(false); }
            catch (Exception)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }
            if (started.Kind == ActorProviderContentStopStartKind.ClaimedUnconfirmed)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }
            if (started.Kind != ActorProviderContentStopStartKind.Started || started.Effect is null)
            {
                MarkProviderContentStopInterrupted(owner);
                break;
            }
            try
            {
                var result = await started.Effect.ConfigureAwait(false);
                AcknowledgeProviderContentStop(owner, ticket, result);
            }
            catch (Exception)
            {
                MarkProviderContentStopUnconfirmed(owner, ticket);
                break;
            }
        }
    }

    private bool OwnsProviderContentStopStartPresentation(ProviderContentRecoveryStopOwner owner)
    {
        lock (labelCategorySaveOperationGate)
            return !disposed && !providerContentRecoveryStopAdmissionClosed &&
                ReferenceEquals(providerContentRecoveryStopOwner, owner) &&
                ReferenceEquals(providerContentRecoveryCts, owner.Cancellation) &&
                providerContentRecoverySelectionVersion == owner.Review.SelectionVersion &&
                OwnsSelectedAccountFlight(owner.Review.Selection);
    }

    private void NotifyProviderContentStopStartOnActor(ProviderContentRecoveryStopOwner owner)
    {
        void Notify(Action action)
        {
            // Cancel may have been requested by an earlier observer. It does
            // not withdraw this actor's truthful start/busy notifications.
            if (!OwnsProviderContentStopStartPresentation(owner)) return;
            try { action(); }
            catch (Exception) { /* One observer cannot starve the command events. */ }
        }
        Notify(() => OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen)));
        Notify(() => OnPropertyChanged(nameof(IsProviderContentRecoveryBusy)));
        Notify(() => OnPropertyChanged(nameof(IsAccountLifecycleBusy)));
        Notify(() => OnPropertyChanged(nameof(ProviderContentRecoveryStatus)));
        Notify(() => OnPropertyChanged(nameof(HasUndo)));
        Notify(() => OnPropertyChanged(nameof(CanUndoMessage)));
        Notify(() => OnPropertyChanged(nameof(IsBulkActionStatusVisible)));
        Notify(() => OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction)));
        Notify(() => UndoCommand.NotifyCanExecuteChanged());
        Notify(() => RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged());
        Notify(() => OnPropertyChanged(nameof(CanReviewProviderContentRecovery)));
        Notify(() => OnPropertyChanged(nameof(CanStopReviewedProviderContentAttempts)));
        Notify(() => OnPropertyChanged(nameof(CanCancelProviderContentRecovery)));
        Notify(() => ReviewProviderContentRecoveryCommand.NotifyCanExecuteChanged());
        Notify(() => StopReviewedProviderContentAttemptsCommand.NotifyCanExecuteChanged());
        Notify(() => CancelProviderContentRecoveryCommand.NotifyCanExecuteChanged());
        Notify(() => OnPropertyChanged(nameof(CanRefreshHistoricalStopReceipts)));
        Notify(() => RefreshHistoricalStopReceiptsForSelectedAccountCommand.NotifyCanExecuteChanged());
    }

    private void ReleaseProviderContentStopOnActor(ProviderContentRecoveryStopOwner owner)
    {
        SelectedAccountFlight presentation;
        bool sameFlight;
        long lifecycleVersion;
        ProviderContentStopReceipt receipt;
        lock (labelCategorySaveOperationGate)
        {
            if (!ReferenceEquals(providerContentRecoveryStopOwner, owner)) return;
            receipt = owner.Receipt;
            // An active reservation cannot be counted as "not attempted".
            if (receipt.ActiveToken is not null)
            {
                receipt = receipt with
                {
                    UnconfirmedToken = receipt.ActiveToken,
                    ActiveToken = null,
                    Interrupted = true
                };
                StoreProviderContentStopReceiptUnderGate(owner, receipt);
            }
            providerContentRecoveryStopOwner = null;
            if (ReferenceEquals(providerContentRecoveryCts, owner.Cancellation))
                providerContentRecoveryCts = null;
            isProviderContentRecoveryBusy = false;
            isAccountLifecycleBusy = false;
            // Capture the epoch only after Stop's own raw release transition.
            AdvanceProviderContentRecoveryLifecycleTransition();
            if (disposed || providerContentRecoveryStopAdmissionClosed) return;
            presentation = CaptureSelectedAccountFlight();
            if (!OwnsSelectedAccountFlight(presentation)) return;
            sameFlight = providerContentRecoverySelectionVersion == owner.Review.SelectionVersion &&
                OwnsSelectedAccountFlight(owner.Review.Selection);
            lifecycleVersion = Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion);
            if (sameFlight) providerContentRecoveryStatus = receipt.Description();
        }

        // Audit the exact settled account on the actor before a release
        // observer can select B or start another action. This is a history
        // entry, not B's current status or a new effect. The VM receipt remains
        // authoritative if an audit observer faults.
        try
        {
            AddAudit("User", "Reviewed download stop results",
                $"Account {receipt.AccountId}: {receipt.Description()}");
        }
        catch (Exception) { /* The immutable ticket receipt is unchanged. */ }

        bool OwnsCurrent() => OwnsIdleProviderContentRecoveryPresentation(presentation) &&
            !IsAccountLifecycleBusy && !IsProviderContentRecoveryBusy &&
            Interlocked.Read(ref providerContentRecoveryLifecycleTransitionVersion) == lifecycleVersion;
        bool OwnsResult() => OwnsCurrent() &&
            OwnsSelectedAccountFlight(owner.Review.Selection) &&
            providerContentRecoverySelectionVersion == owner.Review.SelectionVersion &&
            providerContentRecoveryLastStopReceipt?.OperationId == receipt.OperationId &&
            string.Equals(ProviderContentRecoveryStatus, receipt.Description(), StringComparison.Ordinal);
        void Notify(Action action)
        {
            if (!OwnsCurrent()) return;
            try { action(); }
            catch (Exception) { /* One faulty observer cannot starve command release. */ }
        }
        Notify(() => OnPropertyChanged(nameof(IsProviderContentRecoveryBusy)));
        Notify(() => OnPropertyChanged(nameof(IsAccountLifecycleBusy)));
        Notify(() => OnPropertyChanged(nameof(ProviderContentRecoveryStatus)));
        Notify(() => OnPropertyChanged(nameof(HasUndo)));
        Notify(() => OnPropertyChanged(nameof(CanUndoMessage)));
        Notify(() => OnPropertyChanged(nameof(IsBulkActionStatusVisible)));
        Notify(() => OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction)));
        Notify(() => UndoCommand.NotifyCanExecuteChanged());
        Notify(() => RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged());
        Notify(() => OnPropertyChanged(nameof(CanReviewProviderContentRecovery)));
        Notify(() => OnPropertyChanged(nameof(CanStopReviewedProviderContentAttempts)));
        Notify(() => OnPropertyChanged(nameof(CanCancelProviderContentRecovery)));
        Notify(() => ReviewProviderContentRecoveryCommand.NotifyCanExecuteChanged());
        Notify(() => StopReviewedProviderContentAttemptsCommand.NotifyCanExecuteChanged());
        Notify(() => CancelProviderContentRecoveryCommand.NotifyCanExecuteChanged());
        Notify(() => OnPropertyChanged(nameof(CanRefreshHistoricalStopReceipts)));
        Notify(() => RefreshHistoricalStopReceiptsForSelectedAccountCommand.NotifyCanExecuteChanged());
        if (!sameFlight || !OwnsResult()) return;
        try
        {
            if (Interlocked.Read(ref forwardStatusAssignmentVersion) == owner.StatusRevision)
                SetStatusText(receipt.PrepareHoldCode is not null || receipt.Interrupted || receipt.UnconfirmedToken is not null
                    ? "Download stop needs another review"
                    : "Reviewed download stop requests finished", _ => OwnsResult());
        }
        catch (Exception) { /* The immutable receipt already exists. */ }
    }

    private async Task<bool> PublishProviderContentStopReleaseOnActorAsync(
        ProviderContentRecoveryStopOwner owner)
    {
        var retryDelayMs = 25;
        while (!Volatile.Read(ref disposed))
        {
            var submission = owner.Presentation.TrySubmit(() => ReleaseProviderContentStopOnActor(owner));
            if (submission.Admission == StatusActorAdmission.Busy)
            {
                await Task.Delay(retryDelayMs).ConfigureAwait(false);
                retryDelayMs = Math.Min(250, retryDelayMs * 2);
                continue;
            }
            if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
                return false;
            try
            {
                return await submission.Receipt.Settlement.ConfigureAwait(false) ==
                    StatusActorTurnOutcome.Completed;
            }
            catch (Exception) { return false; }
        }
        return false;
    }

    private void RetireProviderContentStopWithoutActor(ProviderContentRecoveryStopOwner owner)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (!ReferenceEquals(providerContentRecoveryStopOwner, owner)) return;
            // No off-actor UI backing field or notification is changed here.
            // Keep busy visible and close Stop admission until the VM is reopened.
            providerContentRecoveryStopOwner = null;
            if (ReferenceEquals(providerContentRecoveryCts, owner.Cancellation))
                providerContentRecoveryCts = null;
            Volatile.Write(ref providerContentRecoveryStopAdmissionClosed, true);
        }
    }

    private Task CloseProviderContentRecoveryStopOwnership()
    {
        ProviderContentRecoveryStopOwner[] owners;
        TaskCompletionSource<bool> completion;
        lock (labelCategorySaveOperationGate)
        {
            if (providerContentRecoveryStopCloseTask is not null)
                return providerContentRecoveryStopCloseTask;
            Volatile.Write(ref providerContentRecoveryStopAdmissionClosed, true);
            owners = providerContentRecoveryActiveStops.ToArray();
            foreach (var owner in owners) owner.CancellationRequested = true;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            providerContentRecoveryStopCloseTask = completion.Task;
        }
        _ = FinishProviderContentRecoveryStopCloseAsync(owners, completion);
        return completion.Task;
    }

    private static async Task FinishProviderContentRecoveryStopCloseAsync(
        ProviderContentRecoveryStopOwner[] owners, TaskCompletionSource<bool> completion)
    {
        Exception? closeError = null;
        foreach (var owner in owners)
        {
            _ = owner.Start.CloseAdmission();
            _ = owner.Presentation.CloseAdmission();
            try { owner.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* Producer already settled. */ }
            catch (Exception error) { closeError ??= error; }
        }
        try { await Task.WhenAll(owners.Select(owner => owner.Completion.Task)).ConfigureAwait(false); }
        catch (Exception error) { closeError ??= error; }
        if (closeError is null) completion.TrySetResult(true);
        else completion.TrySetException(closeError);
    }
}
