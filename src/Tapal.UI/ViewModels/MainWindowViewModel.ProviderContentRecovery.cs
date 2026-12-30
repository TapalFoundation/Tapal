using System.Globalization;
using Tapal.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private long providerContentRecoverySelectionVersion;
    private CancellationTokenSource? providerContentRecoveryCts;
    private ProviderContentRecoveryReview? providerContentRecoveryReview;
    private sealed record ProviderContentRecoveryReview(string AccountId, long SelectionVersion,
        SelectedAccountFlight Selection, int PlannedCount, int CurrentCount,
        IReadOnlyList<ProviderContentFetchTicket> Tickets);

    // Review is read-only, but its completion and presentation still belong to
    // one exact selected-account flight. Stop owns a separate effect receipt.
    private sealed class ProviderContentRecoveryReviewOwner(
        CancellationTokenSource cancellation, string accountId, long selectionVersion,
        SelectedAccountFlight selection, ActorResultPublicationHandoff? handoff)
    {
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal string AccountId { get; } = accountId;
        internal long SelectionVersion { get; } = selectionVersion;
        internal SelectedAccountFlight Selection { get; } = selection;
        internal ActorResultPublicationHandoff? Handoff { get; } = handoff;
        // Access only under labelCategorySaveOperationGate. A Cancel intent
        // closes positive publication before CTS callbacks actually run.
        internal bool CancellationRequested { get; set; }
        internal TaskCompletionSource<bool> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private ProviderContentRecoveryReviewOwner? providerContentRecoveryReviewOwner;
    private readonly HashSet<ProviderContentRecoveryReviewOwner> providerContentRecoveryActiveReviews = [];
    private bool providerContentRecoveryReviewAdmissionClosed;
    private Task? providerContentRecoveryReviewCloseTask;

    [ObservableProperty] private bool isProviderContentRecoveryBusy;
    [ObservableProperty] private bool isProviderContentRecoveryConfirmationOpen;
    [ObservableProperty] private string providerContentRecoveryStatus =
        "Review interrupted downloads for the selected account. Downloaded mail and files are retained.";

    public bool CanReviewProviderContentRecovery => !disposed && !Volatile.Read(ref providerContentRecoveryReviewAdmissionClosed) &&
        !Volatile.Read(ref providerContentRecoveryStopAdmissionClosed) &&
        CanManageSelectedAccount && !IsAccountLifecycleBusy && !IsProviderContentRecoveryBusy &&
        providerContentRecoveryCts is null &&
        localStore is IProviderContentFetchStore and IProviderContentPublicationRecoveryStore and IProviderContentAbandonmentStore;
    public bool CanStopReviewedProviderContentAttempts => statusPresentationActor is not null &&
        CanReviewProviderContentRecovery &&
        IsProviderContentRecoveryConfirmationOpen && providerContentRecoveryReview is { Tickets.Count: > 0 } review &&
        review.AccountId == SelectedAccount?.Id && review.SelectionVersion == providerContentRecoverySelectionVersion &&
        OwnsSelectedAccountFlight(review.Selection);
    public bool CanCancelProviderContentRecovery => !Volatile.Read(ref providerContentRecoveryStopAdmissionClosed) &&
        (IsProviderContentRecoveryBusy || IsProviderContentRecoveryConfirmationOpen);

    private void NotifyProviderContentRecoveryCommands(SelectedAccountFlight? flight = null) =>
        NotifyProviderContentRecoveryCommands(flight, null);

    private void NotifyProviderContentRecoveryCommands(SelectedAccountFlight? flight, Func<bool>? continuation)
    {
        bool Owns() => MayContinueSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanReviewProviderContentRecovery));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanStopReviewedProviderContentAttempts));
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanCancelProviderContentRecovery));
        if (!Owns()) return;
        ReviewProviderContentRecoveryCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        StopReviewedProviderContentAttemptsCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        CancelProviderContentRecoveryCommand.NotifyCanExecuteChanged();
        if (!Owns()) return;
        OnPropertyChanged(nameof(CanRefreshHistoricalStopReceipts));
        if (!Owns()) return;
        RefreshHistoricalStopReceiptsForSelectedAccountCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsProviderContentRecoveryBusyChanged(bool value) => NotifyProviderContentRecoveryCommands();
    partial void OnIsProviderContentRecoveryConfirmationOpenChanged(bool value) => NotifyProviderContentRecoveryCommands();

    private void ResetProviderContentRecoverySelection(SelectedAccountFlight flight) =>
        ResetProviderContentRecoverySelection(flight, null);

    private void ResetProviderContentRecoverySelection(SelectedAccountFlight flight, Func<bool>? continuation)
    {
        bool Owns() => OwnsSelectedAccountFlight(flight) && continuation?.Invoke() != false;
        CancellationTokenSource? operation;
        lock (labelCategorySaveOperationGate)
        {
            if (!Owns()) return;
            // Commit this selection's projection before cancellation can invoke
            // callbacks. An outer reset does no later shared-field write.
            providerContentRecoverySelectionVersion++;
            operation = providerContentRecoveryCts;
            if (providerContentRecoveryReviewOwner is { } reviewOwner &&
                ReferenceEquals(reviewOwner.Cancellation, operation))
                reviewOwner.CancellationRequested = true;
            if (providerContentRecoveryStopOwner is { } stopOwner &&
                ReferenceEquals(stopOwner.Cancellation, operation))
                stopOwner.CancellationRequested = true;
            providerContentRecoveryReview = null;
            isProviderContentRecoveryConfirmationOpen = false;
            providerContentRecoveryStatus = providerContentRecoveryLastStopReceipt is { } previous &&
                previous.Selection.SetterRevision == flight.SetterRevision &&
                ReferenceEquals(previous.Selection.Account, flight.Account)
                ? previous.Description()
                : "Review interrupted downloads for the selected account. Downloaded mail and files are retained.";
        }
        try { operation?.Cancel(); }
        catch (ObjectDisposedException) { /* A completed producer already released its token. */ }
        catch (Exception error)
        {
            // Cancellation invokes external callbacks. B's already-committed
            // selection state and its notifications must survive their fault.
            System.Diagnostics.Debug.WriteLine($"Provider recovery selection cancel callback failed: {error.GetType().Name}");
        }
        if (!Owns()) return;
        OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen));
        if (!Owns()) return;
        OnPropertyChanged(nameof(ProviderContentRecoveryStatus));
        if (!Owns()) return;
        ResetHistoricalStopReceiptPresentation();
        if (!Owns()) return;
        NotifyProviderContentRecoveryCommands(flight, continuation);
    }

    private bool OwnsProviderContentRecoveryReview(ProviderContentRecoveryReviewOwner owner)
    {
        lock (labelCategorySaveOperationGate)
            return OwnsProviderContentRecoveryReviewUnderGate(owner);
    }

    private bool OwnsProviderContentRecoveryReviewUnderGate(ProviderContentRecoveryReviewOwner owner) =>
        !providerContentRecoveryReviewAdmissionClosed &&
        ReferenceEquals(providerContentRecoveryReviewOwner, owner) &&
        ReferenceEquals(providerContentRecoveryCts, owner.Cancellation) &&
        providerContentRecoverySelectionVersion == owner.SelectionVersion &&
        OwnsSelectedAccountFlight(owner.Selection) &&
        string.Equals(owner.AccountId, owner.Selection.Account?.Id, StringComparison.Ordinal);

    private void NotifyOwnedProviderContentRecoveryReview(ProviderContentRecoveryReviewOwner owner)
    {
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen));
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        OnPropertyChanged(nameof(IsProviderContentRecoveryBusy));
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        OnPropertyChanged(nameof(IsAccountLifecycleBusy));
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        OnPropertyChanged(nameof(ProviderContentRecoveryStatus));
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        NotifyMessageUndoChanged();
        if (!OwnsProviderContentRecoveryReview(owner)) return;
        NotifyProviderContentRecoveryCommands(owner.Selection);
    }

    private async Task<bool> PublishProviderContentRecoveryReviewOnActorAsync(
        ProviderContentRecoveryReviewOwner owner, Action action)
    {
        if (owner.Handoff is null)
        {
            if (statusPresentationActor is not null) return false;
            action();
            return true;
        }
        var submission = owner.Handoff.TrySubmit(action);
        if (submission.Admission != StatusActorAdmission.Accepted || submission.Receipt is null)
            return false;
        return await submission.Receipt.Settlement.ConfigureAwait(false) ==
            StatusActorTurnOutcome.Completed;
    }

    private void PublishProviderContentRecoveryReviewResult(ProviderContentRecoveryReviewOwner owner,
        ProviderContentRecoveryReview? review, string status)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (!OwnsProviderContentRecoveryReviewUnderGate(owner) ||
                (review is not null &&
                    (owner.CancellationRequested || owner.Cancellation.IsCancellationRequested))) return;
            // This gate also publishes disposal. No old review writes after it.
            providerContentRecoveryReview = review;
            isProviderContentRecoveryConfirmationOpen = review?.Tickets.Count > 0;
            providerContentRecoveryStatus = status;
        }
        try
        {
            NotifyOwnedProviderContentRecoveryReview(owner);
        }
        catch
        {
            // A PropertyChanged or command observer can fault after the review
            // was stored. The actor receipt will fault; withdraw any stop offer
            // synchronously before Review releases its busy state.
            var withdrawn = false;
            lock (labelCategorySaveOperationGate)
            {
                if (OwnsProviderContentRecoveryReviewUnderGate(owner))
                {
                    providerContentRecoveryReview = null;
                    isProviderContentRecoveryConfirmationOpen = false;
                    // Preserve a newer Cancel or same-flight status edit, but
                    // never leave its Stop confirmation executable.
                    if (string.Equals(ProviderContentRecoveryStatus, status, StringComparison.Ordinal))
                        providerContentRecoveryStatus =
                            "The review ended without a confirmed result. Review again before stopping any attempts.";
                    withdrawn = true;
                }
            }
            if (withdrawn)
            {
                // Each notification is independent: a second faulty observer
                // cannot prevent later consumers from seeing the closed offer.
                try { if (OwnsProviderContentRecoveryReview(owner))
                    OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen)); } catch (Exception) { }
                try { if (OwnsProviderContentRecoveryReview(owner))
                    OnPropertyChanged(nameof(ProviderContentRecoveryStatus)); } catch (Exception) { }
                try { if (OwnsProviderContentRecoveryReview(owner))
                    NotifyProviderContentRecoveryCommands(owner.Selection); } catch (Exception) { }
            }
            throw;
        }
    }

    private bool OwnsIdleProviderContentRecoveryPresentation(SelectedAccountFlight selection)
    {
        lock (labelCategorySaveOperationGate)
            return !disposed && providerContentRecoveryReviewOwner is null &&
                providerContentRecoveryCts is null && OwnsSelectedAccountFlight(selection);
    }

    private bool OwnsProviderContentRecoveryCancellation(
        SelectedAccountFlight selection, CancellationTokenSource operation)
    {
        lock (labelCategorySaveOperationGate)
            return OwnsSelectedAccountFlight(selection) &&
                ReferenceEquals(providerContentRecoveryCts, operation);
    }

    private void NotifyProviderContentRecoveryReleaseOnActor(
        ProviderContentRecoveryReviewOwner owner)
    {
        SelectedAccountFlight presentation;
        lock (labelCategorySaveOperationGate)
        {
            if (!ReferenceEquals(providerContentRecoveryReviewOwner, owner)) return;
            // Keep busy truthful until this actor claims release. B can be
            // selected meanwhile, but A cannot make B eligible off-actor.
            providerContentRecoveryReviewOwner = null;
            if (ReferenceEquals(providerContentRecoveryCts, owner.Cancellation))
                providerContentRecoveryCts = null;
            isProviderContentRecoveryBusy = false;
            isAccountLifecycleBusy = false;
            AdvanceProviderContentRecoveryLifecycleTransition();
            if (disposed || providerContentRecoveryReviewAdmissionClosed) return;
            presentation = CaptureSelectedAccountFlight();
            if (!OwnsSelectedAccountFlight(presentation)) return;
            if (providerContentRecoverySelectionVersion == owner.SelectionVersion &&
                OwnsSelectedAccountFlight(owner.Selection) &&
                (ProviderContentRecoveryStatus is "Reviewing interrupted downloads…" or
                    "Stopping this action. Any acknowledged changes remain recorded; an in-flight request may still finish."))
                providerContentRecoveryStatus =
                    "The review ended without a confirmed result. Review again before stopping any attempts.";
        }

        // Every event has its own guard and fault boundary. A throwing
        // PropertyChanged observer cannot starve later command eligibility.
        void Notify(Action action)
        {
            if (!OwnsIdleProviderContentRecoveryPresentation(presentation)) return;
            try { action(); }
            catch (Exception) { /* Source state remains authoritative. */ }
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
    }

    private void RetireProviderContentRecoveryReviewWithoutActor(
        ProviderContentRecoveryReviewOwner owner)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (!ReferenceEquals(providerContentRecoveryReviewOwner, owner)) return;
            // Closed/held actor admission cannot publish UI eligibility. Retire
            // this read-only owner and keep commands closed until VM disposal.
            providerContentRecoveryReviewOwner = null;
            if (ReferenceEquals(providerContentRecoveryCts, owner.Cancellation))
                providerContentRecoveryCts = null;
            providerContentRecoveryReview = null;
            isProviderContentRecoveryConfirmationOpen = false;
            isProviderContentRecoveryBusy = false;
            isAccountLifecycleBusy = false;
            AdvanceProviderContentRecoveryLifecycleTransition();
            Volatile.Write(ref providerContentRecoveryReviewAdmissionClosed, true);
            if (!disposed)
                providerContentRecoveryStatus =
                    "The review presentation is unavailable. Reopen Tapal before reviewing interrupted downloads.";
        }
    }

    private async Task<bool> PublishProviderContentRecoveryReleaseOnActorAsync(
        ProviderContentRecoveryReviewOwner owner)
    {
        if (owner.Handoff is null)
        {
            if (statusPresentationActor is not null) return false;
            NotifyProviderContentRecoveryReleaseOnActor(owner);
            return true;
        }

        // The headless host can refuse a normal turn while its bounded queue
        // is full. Retain one producer and retry without queuing another turn;
        // disposal closes this handoff and the loop then settles promptly.
        var retryDelayMs = 25;
        while (!Volatile.Read(ref disposed))
        {
            var submission = owner.Handoff.TrySubmit(() => NotifyProviderContentRecoveryReleaseOnActor(owner));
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

    [RelayCommand(CanExecute = nameof(CanReviewProviderContentRecovery))]
    private async Task ReviewProviderContentRecoveryAsync()
    {
        if (!CanReviewProviderContentRecovery || SelectedAccount is not { } account ||
            localStore is not IProviderContentFetchStore fetchStore ||
            localStore is not IProviderContentPublicationRecoveryStore publicationStore) return;
        var selection = CaptureSelectedAccountFlight();
        if (!OwnsSelectedAccountFlight(selection)) return;
        var accountId = account.Id;
        var version = providerContentRecoverySelectionVersion;
        using var operation = new CancellationTokenSource();
        ActorResultPublicationHandoff? handoff = null;
        if (statusPresentationActor is not null)
        {
            if (mcpHeadlessHost is not null)
                handoff = ActorResultPublicationHandoff.ForHeadlessHost(mcpHeadlessHost);
            else if (!statusPresentationActor.IsHeadless)
                handoff = ActorResultPublicationHandoff.ForCurrentLiveActor(statusPresentationActor);
            else return;
        }
        var owner = new ProviderContentRecoveryReviewOwner(operation, accountId, version, selection, handoff);
        lock (labelCategorySaveOperationGate)
        {
            if (!CanReviewProviderContentRecovery || !OwnsSelectedAccountFlight(selection) ||
                version != providerContentRecoverySelectionVersion)
            {
                _ = handoff?.CloseAdmission();
                return;
            }
            providerContentRecoveryCts = operation;
            providerContentRecoveryReviewOwner = owner;
            providerContentRecoveryActiveReviews.Add(owner);
            providerContentRecoveryReview = null;
            isProviderContentRecoveryConfirmationOpen = false;
            isProviderContentRecoveryBusy = true;
            isAccountLifecycleBusy = true;
            // Raw busy writes bypass the generated setter hook. Record this
            // new Review before any observer can reenter Stop's release.
            AdvanceProviderContentRecoveryLifecycleTransition();
            providerContentRecoveryStatus = "Reviewing interrupted downloads…";
        }
        try
        {
            NotifyOwnedProviderContentRecoveryReview(owner);
            if (!OwnsProviderContentRecoveryReview(owner)) return;
            var planned = await publicationStore.ReadUnresolvedProviderContentPublicationsAsync(accountId, operation.Token);
            var stillCurrent = false;
            if (!await PublishProviderContentRecoveryReviewOnActorAsync(owner, () =>
                    stillCurrent = OwnsProviderContentRecoveryReview(owner)) || !stillCurrent) return;
            var current = await fetchStore.ListCurrentProviderContentFetchesAsync(accountId, operation.Token);
            var review = CaptureProviderContentRecoveryReview(accountId, version, selection, planned, current, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            await PublishProviderContentRecoveryReviewOnActorAsync(owner, () =>
                PublishProviderContentRecoveryReviewResult(owner, review,
                    review.Tickets.Count == 0
                        ? "No interrupted download attempts were found in this review. Other work may change this; sync can be started separately."
                        : $"Reviewed {review.Tickets.Count:N0} attempts ({review.PlannedCount:N0} pending publications; {review.CurrentCount:N0} current fetches, with overlap). " +
                          "Stop only these reviewed attempts? An active attempt may finish before the stop is applied. Already saved content, selected mail and all files are retained. Sync will not start automatically."));
        }
        catch (OperationCanceledException)
        {
            try { await PublishProviderContentRecoveryReviewOnActorAsync(owner, () =>
                PublishProviderContentRecoveryReviewResult(owner, null, "Review cancelled. No stop was requested.")); }
            catch (Exception) { /* A lost actor cannot turn a read-only review into a stop request. */ }
        }
        catch (Exception)
        {
            try { await PublishProviderContentRecoveryReviewOnActorAsync(owner, () =>
                PublishProviderContentRecoveryReviewResult(owner, null,
                    "A complete review is unavailable. No stop was requested. Review again after resolving the storage or history issue.")); }
            catch (Exception) { /* The review is unavailable; no stop was requested. */ }
        }
        finally
        {
            try { await PublishProviderContentRecoveryReleaseOnActorAsync(owner); }
            catch (Exception) { /* The actor outcome still needs a real owner retirement. */ }
            finally
            {
                // Only an accepted actor turn may emit the busy/command
                // transition. A closed or held actor has no valid UI target.
                RetireProviderContentRecoveryReviewWithoutActor(owner);
                try { if (owner.Handoff is not null) await owner.Handoff.CloseAdmission(); }
                catch (Exception) { /* A failed view handoff does not un-settle the read-only producer. */ }
                owner.Completion.TrySetResult(true);
                lock (labelCategorySaveOperationGate)
                    providerContentRecoveryActiveReviews.Remove(owner);
            }
        }
    }

    private Task CloseProviderContentRecoveryReviewOwnership()
    {
        ProviderContentRecoveryReviewOwner[] owners;
        TaskCompletionSource<bool> completion;
        lock (labelCategorySaveOperationGate)
        {
            if (providerContentRecoveryReviewCloseTask is not null)
                return providerContentRecoveryReviewCloseTask;
            Volatile.Write(ref providerContentRecoveryReviewAdmissionClosed, true);
            owners = providerContentRecoveryActiveReviews.ToArray();
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            providerContentRecoveryReviewCloseTask = completion.Task;
        }
        _ = FinishProviderContentRecoveryReviewCloseAsync(owners, completion);
        return completion.Task;
    }

    private static async Task FinishProviderContentRecoveryReviewCloseAsync(
        ProviderContentRecoveryReviewOwner[] owners, TaskCompletionSource<bool> completion)
    {
        Exception? cancellationError = null;
        foreach (var owner in owners)
        {
            _ = owner.Handoff?.CloseAdmission();
            try { owner.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* The producer already settled. */ }
            catch (Exception error) { cancellationError ??= error; }
        }
        try { await Task.WhenAll(owners.Select(owner => owner.Completion.Task)).ConfigureAwait(false); }
        catch (Exception error) { cancellationError ??= error; }
        if (cancellationError is null) completion.TrySetResult(true);
        else completion.TrySetException(cancellationError);
    }

    [RelayCommand(CanExecute = nameof(CanStopReviewedProviderContentAttempts))]
    private async Task StopReviewedProviderContentAttemptsAsync()
    {
        if (!CanStopReviewedProviderContentAttempts || providerContentRecoveryReview is not { } review ||
            localStore is not IProviderContentAbandonmentStore abandonmentStore) return;
        await RunOwnedProviderContentStopAsync(review, abandonmentStore);
    }

    [RelayCommand(CanExecute = nameof(CanCancelProviderContentRecovery))]
    private void CancelProviderContentRecovery()
    {
        if (Volatile.Read(ref providerContentRecoveryStopAdmissionClosed)) return;
        var selection = CaptureSelectedAccountFlight();
        if (!OwnsSelectedAccountFlight(selection)) return;
        if (providerContentRecoveryCts is { } operation)
        {
            var cancelledReview = false;
            lock (labelCategorySaveOperationGate)
            {
                if (!OwnsSelectedAccountFlight(selection) ||
                    !ReferenceEquals(providerContentRecoveryCts, operation)) return;
                // Cancel must close a just-published Stop offer before a
                // synchronous cancellation callback can throw or reenter.
                var reviewOwner = providerContentRecoveryReviewOwner;
                cancelledReview = reviewOwner is not null &&
                    ReferenceEquals(reviewOwner.Cancellation, operation);
                if (cancelledReview)
                {
                    reviewOwner!.CancellationRequested = true;
                    providerContentRecoveryReview = null;
                    isProviderContentRecoveryConfirmationOpen = false;
                }
                if (providerContentRecoveryStopOwner is { } stopOwner &&
                    ReferenceEquals(stopOwner.Cancellation, operation))
                    stopOwner.CancellationRequested = true;
                providerContentRecoveryStatus =
                    "Stopping this action. Any acknowledged changes remain recorded; an in-flight request may still finish.";
            }
            try { operation.Cancel(); }
            catch (ObjectDisposedException) { /* The operation already settled. */ }
            catch (Exception error)
            {
                // The token stays canceled even if a callback faults. Never
                // restore the withdrawn Stop confirmation or skip closure.
                System.Diagnostics.Debug.WriteLine($"Provider recovery cancel callback failed: {error.GetType().Name}");
            }
            if (!OwnsProviderContentRecoveryCancellation(selection, operation)) return;
            if (cancelledReview) OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen));
            if (!OwnsProviderContentRecoveryCancellation(selection, operation)) return;
            OnPropertyChanged(nameof(ProviderContentRecoveryStatus));
            if (cancelledReview && OwnsProviderContentRecoveryCancellation(selection, operation))
                NotifyProviderContentRecoveryCommands(selection);
            return;
        }
        lock (labelCategorySaveOperationGate)
        {
            if (!OwnsSelectedAccountFlight(selection) || providerContentRecoveryCts is not null ||
                providerContentRecoveryStopAdmissionClosed) return;
            providerContentRecoveryReview = null;
            isProviderContentRecoveryConfirmationOpen = false;
            providerContentRecoveryStatus = "Download review closed. No stop was requested.";
        }
        OnPropertyChanged(nameof(IsProviderContentRecoveryConfirmationOpen));
        if (!OwnsSelectedAccountFlight(selection)) return;
        OnPropertyChanged(nameof(ProviderContentRecoveryStatus));
        if (!OwnsSelectedAccountFlight(selection)) return;
        NotifyProviderContentRecoveryCommands(selection);
    }

    private static string DescribeProviderContentStops(int[] counts, int cancelledTickets, int uncertain, int remaining, bool interrupted) =>
        $"Pending publications stopped: {counts[(int)ProviderContentAbandonmentKind.PublicationCancelled]:N0}; fetch-only attempts stopped: {counts[(int)ProviderContentAbandonmentKind.FetchCancelled]:N0}; " +
        $"already saved: {counts[(int)ProviderContentAbandonmentKind.AlreadyCommitted]:N0}; already held: {counts[(int)ProviderContentAbandonmentKind.AlreadyHeld]:N0}; already inactive: {counts[(int)ProviderContentAbandonmentKind.AlreadyInactive]:N0}; " +
        $"unavailable: {counts[(int)ProviderContentAbandonmentKind.Unknown]:N0}; changed identity: {counts[(int)ProviderContentAbandonmentKind.TicketMismatch]:N0}. " +
        $"Fetch permissions revoked: {cancelledTickets:N0}; uncertain requests: {uncertain:N0}; not attempted: {remaining:N0}. " +
        (interrupted ? "This action stopped early. " : string.Empty) +
        "Downloaded mail and files are retained. Review again before another stop; sync can be started separately. Saved account health has not been reset.";

    private static ProviderContentRecoveryReview CaptureProviderContentRecoveryReview(string accountId, long version,
        SelectedAccountFlight selection,
        ProviderContentUnresolvedSnapshot planned, ProviderContentFetchCurrentSnapshot current, CancellationToken ct)
    {
        if (planned is null || current is null || planned.AccountId != accountId || current.AccountId != accountId ||
            planned.Kind != ProviderContentUnresolvedSnapshotKind.Complete || current.Kind != ProviderContentFetchCurrentSnapshotKind.Complete ||
            planned.Publications is null || current.Tickets is null) throw InvalidProviderContentRecovery();
        var plannedCount = planned.Publications.Count;
        var currentCount = current.Tickets.Count;
        if (plannedCount is < 0 or > 256 || currentCount is < 0 or > 256) throw InvalidProviderContentRecovery();
        var tickets = new Dictionary<string, ProviderContentFetchTicket>(StringComparer.Ordinal);
        for (var index = 0; index < plannedCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            var publication = planned.Publications[index];
            ValidateRecoveryPublication(publication, ProviderContentPublicationKind.Planned, accountId);
            if (!tickets.TryAdd(publication.Fetch.Token, CaptureRecoveryTicket(publication.Fetch, accountId)))
                throw InvalidProviderContentRecovery();
        }
        var currentTokens = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < currentCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            var observation = current.Tickets[index];
            if (observation is null || observation.Kind != ProviderContentFetchObservationKind.Current)
                throw InvalidProviderContentRecovery();
            var ticket = CaptureRecoveryTicket(observation.Ticket, accountId);
            if (!currentTokens.Add(ticket.Token)) throw InvalidProviderContentRecovery();
            if (tickets.TryGetValue(ticket.Token, out var existing))
            {
                if (!SameRecoveryTicket(existing, ticket)) throw InvalidProviderContentRecovery();
            }
            else tickets.Add(ticket.Token, ticket);
        }
        if (planned.Publications.Count != plannedCount || current.Tickets.Count != currentCount || tickets.Count > 512)
            throw InvalidProviderContentRecovery();
        return new(accountId, version, selection, plannedCount, currentCount,
            Array.AsReadOnly(tickets.Values.ToArray()));
    }

    private static ProviderContentFetchTicket CaptureRecoveryTicket(ProviderContentFetchTicket? ticket, string accountId)
    {
        if (ticket is null || ticket.AccountId != accountId || !RecoveryIdentity(ticket.AccountId) ||
            !RecoveryIdentity(ticket.MessageId) || !RecoveryIdentity(ticket.FolderId) || !RecoveryIdentity(ticket.ProviderMessageId) ||
            !LowerHex(ticket.Token, 32) || !Enum.IsDefined(ticket.Route)) throw InvalidProviderContentRecovery();
        if (ticket.Route == ProviderContentFetchRoute.Imap)
        {
            if (ticket.ImapLocation is not { } location || !RecoveryIdentity(location.FolderProviderPath) ||
                location.ProviderMessageId != ticket.ProviderMessageId || location.UidValidity is not > 0 ||
                !uint.TryParse(ticket.ProviderMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid == 0 ||
                uid.ToString(CultureInfo.InvariantCulture) != ticket.ProviderMessageId) throw InvalidProviderContentRecovery();
        }
        else if (ticket.ImapLocation is not null) throw InvalidProviderContentRecovery();
        if (ticket.Route == ProviderContentFetchRoute.Pop3 && ticket.ProviderMessageId.Length > 512)
            throw InvalidProviderContentRecovery();
        return ticket with { ImapLocation = ticket.ImapLocation is { } item ? item with { } : null };
    }

    private static void ValidateRecoveryPublication(ProviderContentPublicationRecord? publication,
        ProviderContentPublicationKind kind, string accountId)
    {
        if (publication is null || publication.PayloadVersion != 1 || !LowerHex(publication.PayloadSha256, 64) ||
            publication.AttachmentCount is < 0 or > ProviderContentPayloadLimits.MaximumAttachments ||
            publication.PlannedBlobCount != publication.AttachmentCount + 1 || publication.Diagnostics is null)
            throw InvalidProviderContentRecovery();
        CaptureRecoveryTicket(publication.Fetch, accountId);
        var count = publication.Diagnostics.Count;
        if (count is < 0 or > ProviderContentPayloadLimits.MaximumDiagnostics) throw InvalidProviderContentRecovery();
        var previous = 0;
        for (var index = 0; index < count; index++)
        {
            var code = publication.Diagnostics[index];
            if (!Enum.IsDefined(code) || (int)code <= previous) throw InvalidProviderContentRecovery();
            previous = (int)code;
        }
        if (publication.Diagnostics.Count != count ||
            (publication.ProjectionStatus == ProviderContentProjectionStatus.Complete ? count != 0 :
             publication.ProjectionStatus != ProviderContentProjectionStatus.RawRetained || count == 0 || publication.AttachmentCount != 0))
            throw InvalidProviderContentRecovery();
        if (kind switch
            {
                ProviderContentPublicationKind.Planned => publication.CompletedAtUtc is not null || publication.HoldCode is not null,
                ProviderContentPublicationKind.Committed => publication.CompletedAtUtc is null || publication.HoldCode is not null,
                ProviderContentPublicationKind.Held => publication.CompletedAtUtc is null || publication.HoldCode is null || !Enum.IsDefined(publication.HoldCode.Value),
                _ => true
            }) throw InvalidProviderContentRecovery();
    }

    private static void ValidateProviderContentAbandonmentResult(ProviderContentFetchTicket expected,
        ProviderContentAbandonmentResult result)
    {
        if (result is null || !Enum.IsDefined(result.Kind) || result.Fetch is null || result.Publication is null ||
            !Enum.IsDefined(result.Fetch.Kind) || !Enum.IsDefined(result.Publication.Kind)) throw InvalidProviderContentRecovery();
        if (result.Kind == ProviderContentAbandonmentKind.Unknown)
        {
            if (result.Fetch.Kind != ProviderContentFetchObservationKind.Unknown || result.Fetch.Ticket is not null ||
                result.Publication.Kind != ProviderContentPublicationKind.Unknown || result.Publication.Publication is not null ||
                result.TicketCancellationChanged) throw InvalidProviderContentRecovery();
            return;
        }
        var actual = CaptureRecoveryTicket(result.Fetch.Ticket, expected.AccountId);
        if (actual.Token != expected.Token || result.Fetch.Kind == ProviderContentFetchObservationKind.Unknown)
            throw InvalidProviderContentRecovery();
        if (result.Publication.Kind == ProviderContentPublicationKind.Unknown)
        {
            if (result.Publication.Publication is not null) throw InvalidProviderContentRecovery();
        }
        else
        {
            ValidateRecoveryPublication(result.Publication.Publication, result.Publication.Kind, expected.AccountId);
            if (!SameRecoveryTicket(actual, result.Publication.Publication!.Fetch)) throw InvalidProviderContentRecovery();
        }
        if (result.Kind == ProviderContentAbandonmentKind.TicketMismatch)
        {
            if (SameRecoveryTicket(expected, actual) || result.TicketCancellationChanged) throw InvalidProviderContentRecovery();
            return;
        }
        if (!SameRecoveryTicket(expected, actual) || (result.TicketCancellationChanged && result.Fetch.Kind != ProviderContentFetchObservationKind.Cancelled))
            throw InvalidProviderContentRecovery();
        var valid = result.Kind switch
        {
            ProviderContentAbandonmentKind.AlreadyCommitted => result.Publication.Kind == ProviderContentPublicationKind.Committed && !result.TicketCancellationChanged,
            ProviderContentAbandonmentKind.AlreadyHeld => result.Publication.Kind == ProviderContentPublicationKind.Held && result.Fetch.Kind != ProviderContentFetchObservationKind.Current,
            ProviderContentAbandonmentKind.PublicationCancelled => result.Publication.Kind == ProviderContentPublicationKind.Held &&
                result.Publication.Publication!.HoldCode == ProviderContentPublicationHoldCode.Cancelled && result.Fetch.Kind == ProviderContentFetchObservationKind.Cancelled,
            ProviderContentAbandonmentKind.FetchCancelled => result.Publication.Kind == ProviderContentPublicationKind.Unknown &&
                result.Fetch.Kind == ProviderContentFetchObservationKind.Cancelled && result.TicketCancellationChanged,
            ProviderContentAbandonmentKind.AlreadyInactive => result.Publication.Kind == ProviderContentPublicationKind.Unknown &&
                (result.Fetch.Kind is ProviderContentFetchObservationKind.Stale or ProviderContentFetchObservationKind.Cancelled) && !result.TicketCancellationChanged,
            _ => false
        };
        if (!valid) throw InvalidProviderContentRecovery();
    }

    private static bool SameRecoveryTicket(ProviderContentFetchTicket left, ProviderContentFetchTicket right) =>
        left == right && left.CreatedAtUtc.EqualsExact(right.CreatedAtUtc);
    private static bool LowerHex(string? value, int length) => value is not null && value.Length == length &&
        value.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    private static bool RecoveryIdentity(string? value)
    {
        if (value is null || value.Length is 0 or > 4096 || string.IsNullOrWhiteSpace(value)) return false;
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsControl(value[index])) return false;
            if (char.IsHighSurrogate(value[index]))
            { if (++index >= value.Length || !char.IsLowSurrogate(value[index])) return false; }
            else if (char.IsLowSurrogate(value[index])) return false;
        }
        return true;
    }
    private static InvalidDataException InvalidProviderContentRecovery() =>
        new("The complete download recovery observation is unavailable.");
}
