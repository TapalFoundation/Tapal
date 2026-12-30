using System.Collections.ObjectModel;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly TimeProvider undoSendClock;
    private readonly SemaphoreSlim composerRecoveryGate = new(1, 1);
    private readonly SemaphoreSlim heldSendRefreshGate = new(1, 1);
    private ComposerRecoverySnapshot? composerRecoveryState
    {
        get => GetComposerRecoveryAttachmentSlot(0);
        set => SetComposerRecoveryAttachmentSlot(0, value);
    }
    private ComposerRecoverySnapshot? uncertainComposerSubmission
    {
        get => GetComposerRecoveryAttachmentSlot(2);
        set => SetComposerRecoveryAttachmentSlot(2, value);
    }
    private ComposerRecoverySnapshot? composerReplacementPredecessor
    {
        get => GetComposerRecoveryAttachmentSlot(3);
        set => SetComposerRecoveryAttachmentSlot(3, value);
    }
    private bool composerRecoveryLoaded;
    private bool composerRecoveryConflict;
    private bool composerRecoveredFromSendCollision;
    private string composerRecoveryId
    {
        get => composerPublicationSession.RecoveryId;
        set => composerPublicationSession.RecoveryId = value;
    }
    private long composerRecoveryEpoch => composerPublicationSession.RecoveryEpoch;
    private long composerContentRevision => composerPublicationSession.ContentRevision;
    private bool composerPreparingSend;
    private bool composerSubmissionPending;
    private int undoSendSuspended;
    private long undoSendPresentationEpoch;
    private const int MaximumExactHeldPresentationItems = 2;
    private long? nextHeldSendRowId;
    private long composerRestoreAttemptVersion;
    private ComposerRecoverySnapshot? composerRecoveryDiscardReturnedState;
    private Exception? composerRecoveryDiscardFailure;
    private Exception? composerRecoveryDiscardReportingFailure;
    private long composerRecoverySaveSuppressionSerial;
    private (long Serial, long Epoch, string RecoveryId)? composerRecoverySaveSuppression;

    private long BeginComposerRecoverySaveSuppression()
    {
        var serial = ++composerRecoverySaveSuppressionSerial;
        composerRecoverySaveSuppression = (serial, composerRecoveryEpoch, composerRecoveryId);
        return serial;
    }

    private bool IsComposerRecoverySaveSuppressed =>
        composerRecoverySaveSuppression is { } owner &&
        owner.Epoch == composerRecoveryEpoch && owner.RecoveryId == composerRecoveryId;

    private void EndComposerRecoverySaveSuppression(long serial)
    {
        if (composerRecoverySaveSuppression?.Serial == serial)
            composerRecoverySaveSuppression = null;
    }

    public ObservableCollection<UndoSendItemViewModel> UndoSendItems { get; } = [];
    public ObservableCollection<HeldSendReviewItemViewModel> HeldSendReviewItems { get; } = [];
    public bool HasHeldSendReviewItems => HeldSendReviewItems.Count > 0;
    public bool HasMoreHeldSendItems => nextHeldSendRowId is not null;
    public bool HasHeldSendReviewOrMore => HasHeldSendReviewItems || HasMoreHeldSendItems;
    private bool CanLoadMoreHeldSendItems() => HasMoreHeldSendItems;
    public bool IsComposerEditable => !disposed && !Composer.IsOrdinaryCloseInputSealed &&
        !IsDraftPublicationLocked && !composerPreparingSend && !composerSubmissionPending;

    // Presentation-only: the existing editor is not restored, saved or retired.
    // A held conflict keeps its original send/draft restrictions.
    public bool CanContinueCurrentComposerDraft =>
        !disposed && !mailContentActorHandoffUnavailable &&
        !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref backgroundOwnedWorkClosed) &&
        Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
        (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
        !IsComposerOpen && IsComposerEditable &&
        Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
        !IsComposerRecoverySaveSuppressed && composerRecoveryLoaded && HasComposerRecovery &&
        uncertainComposerSubmission is null &&
        composerRecoveryState is { IsRetired: false, PreparedDraft: null,
            PreparedSend: null, PreparedScheduledSend: null } original &&
        string.Equals(original.RecoveryId, composerRecoveryId, StringComparison.Ordinal);

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanContinueCurrentComposerDraft))]
    private void ContinueCurrentComposerDraft()
    {
        if (!CanContinueCurrentComposerDraft || forwardComposerMutationExpectation is not null) return;
        // No captured locals here: revoke old tails before the owned body's
        // callback predicates allocate their original source capture.
        var attempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
        var forwardVersion = Interlocked.Increment(ref forwardPreparationVersion);
        ContinueCurrentComposerDraftOwned(attempt, forwardVersion);
    }

    private void ContinueCurrentComposerDraftOwned(long attempt, long forwardVersion)
    {
        if (!CanContinueCurrentComposerDraft || forwardComposerMutationExpectation is not null ||
            Interlocked.Read(ref composerRestoreAttemptVersion) != attempt ||
            Interlocked.Read(ref forwardPreparationVersion) != forwardVersion) return;
        var actor = statusPresentationActor;
        var editor = Composer;
        var stamp = composerPublicationSession.CaptureStamp();
        var editRevision = editor.EditRevision;
        var original = composerRecoveryState;
        var pending = pendingComposerRecoverySnapshot;
        var predecessor = composerReplacementPredecessor;
        var conflict = composerRecoveryConflict;
        var account = CaptureSelectedAccountFlight();
        var accountIntent = selectedAccountSelectionIntentRevision;
        var accountIncarnation = account.Account?.AccountIncarnationId;
        var identity = SelectedComposerIdentity;
        var identityIntent = Interlocked.Read(ref selectedComposerIdentityIntentRevision);
        var recoveryVisibility = Volatile.Read(ref hasComposerRecoveryRefreshRevision);
        var openIntent = Interlocked.Read(ref isComposerOpenIntentRevision);

        bool SourceCurrent() => !disposed && !mailContentActorHandoffUnavailable &&
            !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || actor.IsCurrentActor) &&
            ReferenceEquals(statusPresentationActor, actor) &&
            Interlocked.Read(ref composerRestoreAttemptVersion) == attempt &&
            Interlocked.Read(ref forwardPreparationVersion) == forwardVersion &&
            ReferenceEquals(Composer, editor) && composerPublicationSession.IsCurrent(stamp) &&
            editor.EditRevision == editRevision && IsComposerEditable &&
            Volatile.Read(ref replyPreparationMutationDepth) == 0 &&
            !IsComposerRecoverySaveSuppressed && composerRecoveryLoaded && HasComposerRecovery &&
            Volatile.Read(ref hasComposerRecoveryRefreshRevision) == recoveryVisibility &&
            ReferenceEquals(composerRecoveryState, original) &&
            ReferenceEquals(pendingComposerRecoverySnapshot, pending) &&
            ReferenceEquals(composerReplacementPredecessor, predecessor) &&
            uncertainComposerSubmission is null && composerRecoveryConflict == conflict &&
            OwnsSelectedAccountFlight(account) &&
            selectedAccountSelectionIntentRevision == accountIntent &&
            string.Equals(account.Account?.AccountIncarnationId, accountIncarnation, StringComparison.Ordinal) &&
            ReferenceEquals(SelectedComposerIdentity, identity) &&
            Interlocked.Read(ref selectedComposerIdentityIntentRevision) == identityIntent;

        if (!SourceCurrent() || IsComposerOpen ||
            Interlocked.Read(ref isComposerOpenIntentRevision) != openIntent) return;
        var expectation = ForwardComposerMutationExpectation.Open();
        if (!SourceCurrent() || IsComposerOpen ||
            Interlocked.Read(ref isComposerOpenIntentRevision) != openIntent ||
            forwardComposerMutationExpectation is not null) return;
        forwardComposerMutationExpectation = expectation;
        var expectedOpenIntent = unchecked(openIntent + 1);
        bool OwnsOpen() => SourceCurrent() &&
            ReferenceEquals(forwardComposerMutationExpectation, expectation) &&
            Interlocked.Read(ref isComposerOpenIntentRevision) == expectedOpenIntent;
        try
        {
            // The original setter owns pre-store checks, notifications and raw
            // FIRST. A notification failure can leave an actual partial open.
            _ = TrySetIsComposerOpenOwned(true, OwnsOpen);
        }
        finally
        {
            if (ReferenceEquals(forwardComposerMutationExpectation, expectation))
                forwardComposerMutationExpectation = null;
        }
    }

    private void NotifyComposerSubmissionChanged() => NotifyComposerSubmissionChanged(null);

    private void NotifyComposerSubmissionChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsComposerEditable));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
        if (continuation?.Invoke() == false) return;
        NotifyComposerReadinessChanged(continuation);
    }

    private bool ResetComposerForNewDraft(Func<bool>? ownerCurrent = null)
    {
        if (ownerCurrent is not null && !ownerCurrent()) return false;
        if (!IsComposerEditable) { StatusText = ComposerAvailabilityMessage; return false; }
        Interlocked.Increment(ref composerRestoreAttemptVersion);
        // A deliberate new composer has a different durable identity. Delayed saves
        // captured for the previous composer must not write into this one.
        var resetEpoch = composerPublicationSession.AdvanceRecoveryEpoch();
        composerReplacementPredecessor = composerRecoveryState;
        composerRecoveredFromSendCollision = false;
        if (composerRecoveryLoaded && (composerRecoveryState is null || composerRecoveryState.IsRetired))
            composerRecoveryConflict = false;
        composerRecoveryId = Guid.NewGuid().ToString("N");
        var resetRecoveryId = composerRecoveryId;
        var recoveryNoticeVersion = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
        bool OwnsResetIdentity() =>
            resetEpoch == composerRecoveryEpoch && resetRecoveryId == composerRecoveryId;
        bool OwnsReset() => (ownerCurrent?.Invoke() ?? true) && OwnsResetIdentity();
        bool CanPublishInterruptedReset() => !disposed &&
            (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
            OwnsResetIdentity();
        void RetainInterruptedReset()
        {
            // The reset already changed this draft identity. Preserve a
            // complete authenticated predecessor before any callback even
            // if the original mail selection/action is no longer current.
            // A newer reset identity owns its own recovery and is untouched.
            if (!OwnsResetIdentity()) return;
            var retainedRecovery = composerRecoveryState is { IsRetired: false } ||
                uncertainComposerSubmission is not null;
            if (retainedRecovery) composerRecoveryConflict = true;
            _ = TrySetComposerRecoveryStatusOwned(
                retainedRecovery
                    ? "New draft setup stopped after changing the editor. Recovery was kept; restore or discard it explicitly."
                    : "New draft setup stopped after changing the editor. Review its contents before continuing.",
                recoveryNoticeVersion, CanPublishInterruptedReset);
            // Recovery-notice observers may replace or close the editor.
            if (retainedRecovery && CanPublishInterruptedReset())
                NotifyComposerSubmissionChanged();
        }
        var displacedAttachments = Composer.Attachments.Select(attachment => attachment.Content).ToArray();
        var suppression = BeginComposerRecoverySaveSuppression();
        bool cleared;
        try
        {
            cleared = Composer.TryClearOwned(OwnsReset);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RetireUnretainedAttachmentArrays(displacedAttachments);
            RetainInterruptedReset();
            return false;
        }
        finally { EndComposerRecoverySaveSuppression(suppression); }
        RetireUnretainedAttachmentArrays(displacedAttachments);
        if (!cleared)
        {
            // Keep this outside the Clear catch: a warning observer fault
            // must not invoke the same failure publication a second time.
            RetainInterruptedReset();
            return false;
        }
        if (!OwnsReset()) return false;
        var clearedEditRevision = Composer.EditRevision;
        bool OwnsCompletedReset() => OwnsReset() &&
            Composer.EditRevision == clearedEditRevision;
        // A new editor owns its presentation. Do not leave an older restore's
        // complete/partial notice on it, but preserve a notice published by a
        // callback while this reset was clearing fields and attachments.
        _ = TrySetComposerRecoveryStatusOwned(
            composerRecoveryConflict
                ? "Recovery is held. Restore or discard the existing draft before this new draft can be saved."
                : "Draft recovery is watching this composer.",
            recoveryNoticeVersion, () => !disposed &&
                (statusPresentationActor is null || statusPresentationActor.IsCurrentActor) &&
                OwnsCompletedReset());
        return OwnsCompletedReset();
    }

    // A conditional reset notice must not go through the public direct
    // setter: its Changing callback may replace the draft before storage.
    // Other direct callers keep their existing explicit/equal intent rule.
    private bool TrySetComposerRecoveryStatusOwned(
        string value, long expectedRevision, Func<bool> ownerCurrent)
    {
        ArgumentNullException.ThrowIfNull(ownerCurrent);
        if (!ownerCurrent()) return false;
        var assignment = unchecked(expectedRevision + 1);
        if (Interlocked.CompareExchange(ref composerRecoveryStatusAssignmentVersion,
                assignment, expectedRevision) != expectedRevision) return false;
        bool OwnsNotice() => ownerCurrent() &&
            Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == assignment;
        if (!OwnsNotice()) return false;
        if (string.Equals(composerRecoveryStatus, value, StringComparison.Ordinal))
            return OwnsNotice();
        OnPropertyChanging(nameof(ComposerRecoveryStatus));
        if (!OwnsNotice()) return false;
        composerRecoveryStatus = value;
        OnPropertyChanged(nameof(ComposerRecoveryStatus));
        return OwnsNotice() &&
            string.Equals(composerRecoveryStatus, value, StringComparison.Ordinal);
    }

    public void SuspendUndoSendPresentations()
    {
        Interlocked.Increment(ref undoSendPresentationEpoch);
        foreach (var item in UndoSendItems) item.UpdatePresentation(false);
    }

    private void OnUndoSendSystemSuspending(object? sender, EventArgs args)
    {
        RequireHeadlessCallbackActor();
        // Deny timer admission immediately, even before UI dispatch runs.
        Volatile.Write(ref undoSendSuspended, 1);
        Interlocked.Increment(ref undoSendPresentationEpoch);
        DispatchToUiThread(SuspendUndoSendPresentations);
    }

    private void OnUndoSendSystemResumed(object? sender, SystemResumedEventArgs args)
    {
        RequireHeadlessCallbackActor();
        DispatchToUiThread(() =>
        {
            // Also invalidate on resume when a platform missed its suspend event.
            SuspendUndoSendPresentations();
            Volatile.Write(ref undoSendSuspended, 0);
        });
    }

    private void AddHeldSendItem(QueuedMailOperation operation, bool ownsPresentation,
        Func<bool>? continuation = null, bool terminalOnCurrentOwner = false)
    {
        if (continuation?.Invoke() == false || disposed || !operation.IsAwaitingUndoWindow || UndoSendItems.Any(item => item.Id == operation.Id)) return;
        foreach (var finished in UndoSendItems.Where(item => item.IsTerminalConfirmed).ToArray())
        {
            if (continuation?.Invoke() == false) return;
            if (terminalOnCurrentOwner) finished.DisposeOnCurrentOwner();
            else finished.Dispose();
            if (continuation?.Invoke() == false) return;
            UndoSendItems.Remove(finished);
        }
        if (continuation?.Invoke() == false) return;
        if (UndoSendItems.Count >= MaximumExactHeldPresentationItems)
            throw new InvalidOperationException("Review or cancel another held send before opening more Undo controls.");
        UndoSendItems.Add(new UndoSendItemViewModel(operation, ownsPresentation && AllowsAppEffect(TapalAppEffect.ProviderMailChanges),
            localStore, commandService, undoSendClock,
            UndoSendWindowPreferenceService.CapturedWindow(operation.UndoWindowSeconds),
            () => RefreshSyncBacklogStateAsync(refreshRecovery: false),
            () => AllowsAppEffect(TapalAppEffect.ProviderMailChanges) && !Volatile.Read(ref disposed) && Volatile.Read(ref undoSendSuspended) == 0,
            confirmedCancellation: cancelled =>
                SettlePendingSentAfterKnownCancellationAsync(cancelled.Id, cancelled.AccountId)));
    }

    private Task RefreshHeldSendItemsAsync() =>
        RefreshHeldSendItemsAsync(refreshWitness: null);

    private static bool HasHeadlessHeldSendPublicationOwner(MailFollowupOrigin? origin) =>
        origin switch
        {
            OriginalStateBatchFollowup batch =>
                batch.Batch.Actor is StatusPresentationActorBinding { IsHeadless: true },
            MailRefreshPublicationWitness refresh => refresh.Actor?.IsHeadless == true,
            _ => false
        };

    private async Task RefreshHeldSendItemsAsync(MailFollowupOrigin? refreshWitness)
    {
        var token = refreshWitness?.Token ?? CancellationToken.None;
        await heldSendRefreshGate.WaitAsync(token);
        try
        {
            if (!await AdmitMailRefreshFollowupAsync(refreshWitness) || disposed) return;
            var held = await localStore.ListHeldSendSummariesAsync(long.MinValue, 10, token);
            UndoSendItemViewModel[] existing = [];
            if (!await PublishMailRefreshActionAsync(refreshWitness,
                    () => existing = UndoSendItems.ToArray())) return;
            // Each retained item's ReconcileAsync has its own exact identity
            // and lifetime. Keep the actual row read joined to this producer.
            foreach (var item in existing)
            {
                if (!await AdmitMailRefreshFollowupAsync(refreshWitness)) return;
                await item.ReconcileAsync(token,
                    HasHeadlessHeldSendPublicationOwner(refreshWitness)
                        ? action => PublishMailRefreshActionAsync(refreshWitness, action)
                        : null);
            }
            if (!await PublishMailRefreshUiAsync(refreshWitness, owns =>
                {
                    foreach (var item in UndoSendItems.Where(item => item.IsTerminalConfirmed).ToArray())
                    {
                        if (!owns()) return false;
                        if (HasHeadlessHeldSendPublicationOwner(refreshWitness))
                            item.DisposeOnCurrentOwner();
                        else item.Dispose();
                        if (!owns()) return false;
                        UndoSendItems.Remove(item);
                    }
                    if (!owns()) return false;
                    HeldSendReviewItems.Clear();
                    if (!owns()) return false;
                    nextHeldSendRowId = held.NextRowId;
                    return owns();
                })) return;
            foreach (var observation in held.Items)
            {
                if (!await AdmitMailRefreshFollowupAsync(refreshWitness)) return;
                await AddObservedHeldSendAsync(observation, refreshWitness);
            }
            _ = await PublishMailRefreshActionAsync(refreshWitness,
                () => NotifyHeldSendPagesChanged(refreshWitness is null ? null :
                    () => OwnsMailFollowupOrigin(refreshWitness)));
        }
        finally { heldSendRefreshGate.Release(); }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand(CanExecute = nameof(CanLoadMoreHeldSendItems))]
    private async Task LoadMoreHeldSendItemsAsync()
    {
        await heldSendRefreshGate.WaitAsync();
        try
        {
            if (disposed || nextHeldSendRowId is not long cursor) return;
            var page = await localStore.ListHeldSendSummariesAsync(cursor, 10, CancellationToken.None);
            if (disposed) return;
            nextHeldSendRowId = page.NextRowId;
            foreach (var observation in page.Items)
                await AddObservedHeldSendAsync(observation);
            NotifyHeldSendPagesChanged();
        }
        finally { heldSendRefreshGate.Release(); }
    }

    private async Task AddObservedHeldSendAsync(QueuedMailOperationSummary observation,
        MailFollowupOrigin? refreshWitness = null)
    {
        var alreadyShown = false;
        var exactReadDeferred = false;
        if (!await PublishMailRefreshActionAsync(refreshWitness, () =>
            {
                alreadyShown = observation.IdentityAvailable && UndoSendItems.Any(item => item.Id == observation.Id);
                exactReadDeferred = UndoSendItems.Count >= MaximumExactHeldPresentationItems;
            }) || alreadyShown) return;
        if (!exactReadDeferred && observation.IdentityAvailable && observation.OutboundPayloadWithinReplayBudget)
        {
            QueuedMailOperation? admittedExact = null;
            try
            {
                var exact = await localStore.GetPreparedSendAsync(observation.Id,
                    refreshWitness?.Token ?? CancellationToken.None);
                if (exact is { IsAwaitingUndoWindow: true } &&
                    exact.Kind == MessageOperationKind.Send &&
                    exact.AccountId == observation.AccountId &&
                    exact.MessageId == observation.MessageId &&
                    exact.CreatedAt == observation.CreatedAt &&
                    exact.UndoPresentationGeneration == observation.UndoPresentationGeneration)
                {
                    QueuedOutboundPayloadAdmission.Admit(exact, CancellationToken.None);
                    admittedExact = exact;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failed exact observation cannot authorize a timer or release.
            }
            if (admittedExact is not null)
            {
                _ = await PublishMailRefreshUiAsync(refreshWitness, owns =>
                {
                    AddHeldSendItem(admittedExact, ownsPresentation: false, continuation: owns,
                        terminalOnCurrentOwner: HasHeadlessHeldSendPublicationOwner(refreshWitness));
                    return owns();
                });
                return;
            }
        }
        _ = await PublishMailRefreshUiAsync(refreshWitness, owns =>
        {
            if (!owns()) return false;
            if (HeldSendReviewItems.Any(item => item.Id == observation.Id &&
                    item.AccountId == observation.AccountId)) return true;
            HeldSendReviewItems.Add(new HeldSendReviewItemViewModel(
                observation, exactReadDeferred, CancelHeldSendReviewItemAsync));
            return owns();
        });
    }

    private async Task CancelHeldSendReviewItemAsync(HeldSendReviewItemViewModel item)
    {
        var cancelled = await localStore.CancelHeldSendByIdentityAsync(
            item.Id, item.AccountId, item.PresentationGeneration,
            undoSendClock.GetUtcNow(), CancellationToken.None);
        if (!cancelled)
        {
            item.ReportUnchanged();
            return;
        }
        HeldSendReviewItems.Remove(item);
        NotifyHeldSendPagesChanged();
        var trackingSettled = await SettlePendingSentAfterKnownCancellationAsync(item.Id, item.AccountId);
        StatusText = trackingSettled ? "Held send cancelled locally" :
            "Held send cancelled locally; reply tracking needs review";
        try
        {
            AddAudit("User", "Held send cancelled", item.Id);
            await RefreshSyncBacklogStateAsync(refreshRecovery: false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The fenced SQL update already acknowledged cancellation. A
            // presentation refresh failure cannot turn that into uncertainty.
            StatusText = trackingSettled
                ? "Held send cancelled locally; refresh the queue to update its display"
                : "Held send cancelled locally; reply tracking needs review, and the queue display may be stale";
        }
    }

    private void NotifyHeldSendPagesChanged(Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasHeldSendReviewItems));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasMoreHeldSendItems));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasHeldSendReviewOrMore));
        if (continuation?.Invoke() == false) return;
        LoadMoreHeldSendItemsCommand.NotifyCanExecuteChanged();
    }

    private async Task EnsureComposerRecoveryStateAsync(CancellationToken cancellationToken)
    {
        if (composerRecoveryLoaded) return;
        composerRecoveryState = await composerRecoveryService.ReadStateAsync(cancellationToken);
        composerRecoveryLoaded = true;
    }

    // Caller owns composerRecoveryGate. Replacing another draft is an explicit
    // new-composer transition; an unresolved submission must first be reconciled.
    private async Task<ComposerRecoverySnapshot> SaveComposerSnapshotCoreAsync(
        ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken,
        Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) throw new OperationCanceledException(cancellationToken);
        if (composerRecoveryConflict)
            throw new InvalidOperationException("Recovery changed. Restore or discard it explicitly before saving this editor.");
        await EnsureComposerRecoveryStateAsync(cancellationToken);
        if (continuation?.Invoke() == false) throw new OperationCanceledException(cancellationToken);
        if (composerRecoveryState is { IsRetired: false } previous && previous.RecoveryId != snapshot.RecoveryId)
        {
            if (previous.PreparedSend is not null || previous.PreparedDraft is not null || previous.PreparedScheduledSend is not null)
                throw new InvalidOperationException("The previous prepared request must be reconciled first.");
            if (!SameRecoveryVersion(previous, composerReplacementPredecessor))
                throw new InvalidOperationException("Another draft owns recovery. Explicitly restore or discard it before replacing it.");
            composerRecoveryState = await composerRecoveryService.ReplaceUnpreparedDraftAsync(
                previous, snapshot, cancellationToken);
            composerReplacementPredecessor = composerRecoveryState;
            return composerRecoveryState;
        }
        var expected = composerRecoveryState;
        composerRecoveryState = await composerRecoveryService.CompareExchangeAsync(expected, snapshot, cancellationToken);
        // Only our own successful CAS can advance an already captured replacement
        // permission. Reading a conflict never authorizes replacing another draft.
        if (SameRecoveryVersion(expected, composerReplacementPredecessor))
            composerReplacementPredecessor = composerRecoveryState;
        return composerRecoveryState;
    }

    private void ShowComposerRecovery(ComposerRecoverySnapshot snapshot, Func<bool>? continuation = null)
    {
        bool Owns() => !disposed && continuation?.Invoke() != false;
        if (!Owns()) return;
        pendingComposerRecoverySnapshot = snapshot;
        if (!TrySetHasComposerRecoveryOwned(!snapshot.IsRetired, Owns)) return;
        if (!TrySetComposerRecoveryUpdatedAtUtcOwned(snapshot.IsRetired ? null : snapshot.UpdatedAtUtc, Owns)) return;
        var status = snapshot.PreparedScheduledSend is not null && !snapshot.IsRetired
            ? snapshot.PreparedScheduledSend.Phase == ScheduledSendPhase.Prepared
                ? "An original scheduled send is retained. Restore checks its exact queue row; an absent row stays held without the original selected connection. Save recovery copy for review."
                : "The scheduled queue attempt may have committed. Restore checks the original row; an absent row cannot authorize retry. Save recovery copy for review."
            : snapshot.PreparedDraft is not null && !snapshot.IsRetired
            ? "An original local draft save is retained. Check reads history; Continue can verify an existing journal, while a recovered first write remains held."
            : snapshot.PreparedSend is not null && !snapshot.IsRetired
            ? "A prepared send needs confirmation. Restore checks its exact row; an absent row cannot be newly prepared from this marker. Save recovery copy and review outgoing mail."
            : $"Recovered unsent draft from {snapshot.UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}.";
        if (!TrySetComposerRecoveryStatusOwned(status,
                Volatile.Read(ref composerRecoveryStatusAssignmentVersion), Owns) || !Owns()) return;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
    }

    private async Task RetireComposerSnapshotCoreAsync(string status, CancellationToken cancellationToken)
    {
        if (HasPreparedDraftRecovery) throw new InvalidOperationException("Review the original draft publication before retiring recovery.");
        if (composerRecoveryState is { IsRetired: false } current)
            composerRecoveryState = await composerRecoveryService.RetireAsync(current, cancellationToken);
        pendingComposerRecoverySnapshot = null;
        HasComposerRecovery = false;
        ComposerRecoveryUpdatedAtUtc = null;
        ComposerRecoveryStatus = status;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
    }

    // Pins only the original recovery ID/revision across account awaits. A
    // later Refresh cannot lend this send a different retired document; no
    // attachment-bearing snapshot is retained by this scalar value.
    private readonly record struct ComposerSendRecoveryBasis(
        bool WasLoaded, string? RecoveryId, long? Revision)
    {
        internal static ComposerSendRecoveryBasis Capture(MainWindowViewModel owner) => new(
            owner.composerRecoveryLoaded, owner.composerRecoveryState?.RecoveryId,
            owner.composerRecoveryState?.Revision);

        internal bool IsCurrent(MainWindowViewModel owner) =>
            (!WasLoaded || owner.composerRecoveryLoaded) &&
            (Revision is { } revision ? owner.composerRecoveryState is { } current &&
                current.RecoveryId == RecoveryId && current.Revision == revision :
                !WasLoaded || owner.composerRecoveryState is null);
    }

    private static bool RequireOriginalComposerSendMarker(bool originalCurrent)
    {
        if (!originalCurrent)
            throw new InvalidOperationException("The original composer or recovery changed before its marker was saved; the captured request remains for review.");
        return true;
    }

    private async Task PrepareComposerImmediateSendAsync(ComposerSendIntent intent)
    {
        var capturedWindow = intent.Delay;
        var trackReplies = intent.TrackReplies;
        var capturedSeconds = (int)capturedWindow.TotalSeconds;
        if (!undoSendWindowPreferenceReady ||
            capturedWindow != TimeSpan.FromSeconds(capturedSeconds) ||
            !UndoSendWindowPreferenceService.IsAllowed(capturedSeconds))
        {
            StatusText = "Undo Send setting needs review before preparing this send.";
            return;
        }
        if (disposed || !CanSendComposerOperation || !ValidateComposerAttachmentsForQueue())
        {
            if (IsComposerBccPrivacyHeld) StatusText = ComposerBccPrivacyHoldText;
            return;
        }
        var accountId = SelectedComposerIdentity?.AccountId;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            StatusText = "No account available for send";
            return;
        }
        string serializedPayload;
        try
        {
            // Bound editor text, recipients and attachments before recovery
            // retains/clones them or a queued Send JSON string is allocated.
            using var captured = ComposerDraftSaveCapture.Capture(Composer, CancellationToken.None);
            serializedPayload = captured.SerializeSend(CancellationToken.None);
        }
        catch (InvalidOperationException error)
        {
            StatusText = error.Message;
            return;
        }
        ComposerRecoveryCodec.Captured? capturedSnapshot;
        try { capturedSnapshot = BuildComposerRecoverySnapshot(); }
        catch (InvalidOperationException error)
        {
            StatusText = error.Message;
            return;
        }
        using var snapshotCapture = capturedSnapshot;
        var snapshot = snapshotCapture?.Snapshot;
        if (snapshot is null) return;
        var initialRecoveryBasis = ComposerSendRecoveryBasis.Capture(this);
        bool OwnsInitialRecoveryBasis() => initialRecoveryBasis.IsCurrent(this);
        var epoch = composerRecoveryEpoch;
        var revision = composerContentRevision;
        var selectedIdentity = SelectedComposerIdentity;
        var capturedFrom = Composer.From;
        bool OwnsCapturedSend() => !disposed && epoch == composerRecoveryEpoch &&
            revision == composerContentRevision && composerRecoveryId == snapshot.RecoveryId &&
            ReferenceEquals(SelectedComposerIdentity, selectedIdentity) &&
            SelectedComposerIdentity?.AccountId == accountId && Composer.From == capturedFrom &&
            OwnsComposerSendIntent(intent);
        var presentationEpoch = Volatile.Read(ref undoSendPresentationEpoch);
        IQueueCreationIdentitySelection selection;
        try { selection = await accountConfigurationStore.CaptureCurrentSelectionAsync(accountId, CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            StatusText = "The sending account needs verification before this message can be prepared.";
            AddAudit("TAPAL", "Send account admission held", error.GetType().Name);
            return;
        }
        if (!OwnsCapturedSend() || !OwnsInitialRecoveryBasis())
        {
            StatusText = "The composer changed before the send was prepared. Review it before sending.";
            return;
        }
        try
        {
            if (trackReplies)
                serializedPayload = TrackedSendOperationPayloads.WrapCapturedSend(
                    serializedPayload, selection.Identity.ProviderKind,
                    snapshot.RecoveryId ?? throw new InvalidOperationException("The original send identity needs review."),
                    CancellationToken.None);
        }
        catch (InvalidOperationException error)
        {
            StatusText = error.Message;
            return;
        }
        var operation = new QueuedMailOperation(
            Id: $"send-{snapshot.RecoveryId}", Kind: MessageOperationKind.Send,
            AccountId: accountId, MessageId: null, CreatedAt: undoSendClock.GetUtcNow(),
            SerializedPayload: serializedPayload,
            AttemptCount: 0)
        { CreationIdentity = selection.Identity, UndoWindowSeconds = capturedSeconds };
        var generation = Guid.NewGuid().ToString("N");
        composerPreparingSend = true;
        NotifyComposerSubmissionChanged();
        await composerRecoveryGate.WaitAsync();
        try
        {
            if (!OwnsCapturedSend() || !OwnsInitialRecoveryBasis()) return;
            // Until this write is reconciled, an exception cannot authorize a new ID.
            composerSubmissionPending = true;
            uncertainComposerSubmission = BindComposerRecoveryAlias(snapshot, snapshot with
                { PreparedSend = operation, TrackRepliesForPreparedSend = trackReplies });
            // The field now owns the captured bytes; the service takes a further
            // independent copy when its CAS begins.
            snapshotCapture!.Transfer();
            var marked = await SaveComposerSnapshotCoreAsync(uncertainComposerSubmission,
                CancellationToken.None, () => RequireOriginalComposerSendMarker(
                    OwnsCapturedSend() && OwnsInitialRecoveryBasis()));
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original prepared send changed after recovery was recorded; its queue attempt is held for review.");
            ShowComposerRecovery(marked);
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original prepared send changed while recovery was displayed; its queue attempt is held for review.");
            // The exact authenticated marker precedes optional tracking. Its
            // existing document lock joins this full Doc24 preparation before
            // stopped history can be dismissed in another cooperating instance.
            if (trackReplies && !await composerRecoveryService.WithOriginalReplyTrackingPreparationAsync(
                    marked, () => mailReminderService.PrepareTrackedSendIntentAsync(
                        operation, OwnsCapturedSend, CancellationToken.None),
                    CancellationToken.None))
            {
                StatusText = "The original send preparation needs review. No queue attempt was made; its recovery record was kept.";
                return;
            }
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original send changed during reply-tracking preparation; its saved request remains for review.");
            // The marker is durable before the account writer is reacquired.
            // The writer remains retained through the first queue INSERT.
            QueuedMailOperation stored;
            {
                await using var admission = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(
                    selection, CancellationToken.None);
                if (admission.Identity != operation.CreationIdentity)
                    throw new InvalidOperationException("The selected sending account changed after recovery was marked.");
                if (!OwnsCapturedSend())
                    throw new InvalidOperationException("The original send intent changed before queue admission; its prepared marker remains for review.");
                stored = await commandService.PrepareImmediateSendAsync(
                    operation, generation, admission, OwnsCapturedSend, CancellationToken.None);
            }
            RequireMatchingPreparedSend(operation, stored);
            uncertainComposerSubmission = null;
            AddHeldSendItem(stored, ownsPresentation: stored.UndoPresentationGeneration == generation &&
                presentationEpoch == Volatile.Read(ref undoSendPresentationEpoch) && Volatile.Read(ref undoSendSuspended) == 0);
            if (epoch == composerRecoveryEpoch) IsComposerOpen = false;
            StatusText = stored.IsAwaitingUndoWindow
                ? "Message held; keep its Undo notice visible to send"
                : "This send was already prepared; review outgoing mail";
            Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
            presentedUndoableSend = null;
            UndoSendStatus = stored.IsAwaitingUndoWindow ? "Use the message's Undo notice below." : "Review outgoing mail for this send.";
            AddAudit("User", "Immediate send prepared", "One outgoing message held for Undo");
            await RetireComposerSnapshotCoreAsync("Send recorded; draft recovery retired.", CancellationToken.None);
            composerSubmissionPending = false;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            composerRecoveryConflict = true;
            // A write may have committed before an exception. Keep the same identity;
            // the recovery action reconciles it rather than preparing a fresh message.
            try
            {
                composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
                composerRecoveryLoaded = true;
                composerSubmissionPending = composerRecoveryState is { IsRetired: false, PreparedSend: not null };
                if (composerRecoveryState is { IsRetired: false } observed) ShowComposerRecovery(observed);
            }
            catch
            {
                // Keep the draft frozen until an explicit recovery read succeeds.
                composerRecoveryLoaded = false;
                composerSubmissionPending = true;
            }
            if (uncertainComposerSubmission is not null)
                PreserveUncertainComposerSubmission("Send preparation could not be confirmed. Restore checks the exact row; an absent row remains held. Save recovery copy and review outgoing mail.");
            else if (pendingComposerRecoverySnapshot is null)
            {
                pendingComposerRecoverySnapshot = BindComposerRecoveryAlias(snapshot,
                    snapshot with { PreparedSend = operation, TrackRepliesForPreparedSend = trackReplies });
                snapshotCapture!.Transfer();
            }
            HasComposerRecovery = true;
            if (epoch == composerRecoveryEpoch) IsComposerOpen = false;
            StatusText = "Send preparation needs review; no replacement send was created";
            AddAudit("TAPAL", "Immediate send preparation held", exception.GetType().Name);
        }
        finally
        {
            ClearUnretainedComposerRecoveryCapture(snapshot);
            composerPreparingSend = false;
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
        if (epoch != composerRecoveryEpoch) await PersistComposerRecoveryAsync(CancellationToken.None);
        await RefreshSyncBacklogStateAsync(refreshRecovery: false);
    }

    private async Task ResumePreparedComposerRecoveryAsync(
        string? expectedRecoveryId = null,
        long? expectedRestoreAttempt = null)
    {
        if (composerPreparingSend) return;
        composerPreparingSend = true;
        NotifyComposerSubmissionChanged();
        await composerRecoveryGate.WaitAsync();
        try
        {
            // Explicit recovery refreshes authoritative CAS state, including a
            // marker write that committed before its caller observed an exception.
            composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            composerRecoveryLoaded = true;
            if (!await ReconcileUncertainComposerSubmissionCoreAsync(publishMissingMarker: true, CancellationToken.None)) return;
            if ((expectedRestoreAttempt is { } attempt && attempt != Interlocked.Read(ref composerRestoreAttemptVersion)) ||
                (expectedRecoveryId is not null && composerRecoveryState is { } observed &&
                 !string.Equals(observed.RecoveryId, expectedRecoveryId, StringComparison.Ordinal)))
            {
                return;
            }
            if (composerRecoveryState is not { IsRetired: false, PreparedSend: { } operation } ||
                (expectedRecoveryId is not null && !string.Equals(composerRecoveryState.RecoveryId, expectedRecoveryId, StringComparison.Ordinal)))
            {
                composerSubmissionPending = false;
                if (composerRecoveryState is { IsRetired: false } draft) ShowComposerRecovery(draft);
                else
                {
                    pendingComposerRecoverySnapshot = null;
                    HasComposerRecovery = false;
                    ComposerRecoveryStatus = "No unresolved send marker remains. Review outgoing mail before sending again.";
                }
                return;
            }
            // Account deletion must never resurrect a send from the recovery marker.
            if (!await IsPreparedSendAccountAvailableAsync(operation.AccountId))
            {
                ComposerRecoveryStatus = "The prepared send's account is unavailable. Restore the account or discard this recovery record.";
                return;
            }
            var stored = await localStore.GetPreparedSendAsync(operation.Id, CancellationToken.None);
            if (stored is null)
            {
                // The marker retains the creation identity but not its original
                // private selected credential/generation. A current connection
                // with the same public claim cannot authorize a recovered first
                // INSERT. Preserve this record and require a reviewed recovery.
                composerSubmissionPending = true;
                composerRecoveryConflict = true;
                HasComposerRecovery = true;
                ComposerRecoveryStatus =
                    "The original selected sending connection cannot be proven for a new queue insert. No new send was prepared by Restore. Save a recovery copy and review outgoing mail.";
                StatusText = "Prepared send recovery needs review";
                OnPropertyChanged(nameof(CanExportComposerRecovery));
                AddAudit("TAPAL", "Prepared send recovery held", "Original selected connection unavailable");
                return;
            }
            RequireMatchingPreparedSend(operation, stored);
            uncertainComposerSubmission = null;
            AddHeldSendItem(stored, ownsPresentation: false);
            await RetireComposerSnapshotCoreAsync("Prepared send reconciled; review its Undo notice or outgoing mail.", CancellationToken.None);
            composerSubmissionPending = false;
            composerRecoveryConflict = false;
            StatusText = stored.IsAwaitingUndoWindow ? "Send remains held; resume its Undo window or cancel" : "Existing send reconciled";
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ComposerRecoveryStatus = "Send status could not be confirmed. The same recovery record was retained.";
            AddAudit("TAPAL", "Prepared send recovery held", exception.GetType().Name);
        }
        finally
        {
            composerPreparingSend = false;
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
        await RefreshSyncBacklogStateAsync(refreshRecovery: false);
    }

    private async Task LoadComposerRecoveryAsync(CancellationToken cancellationToken)
    {
        await composerRecoveryGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureComposerRecoveryStateAsync(cancellationToken);
            if (composerDraftPublication is { } retainedPublication)
            {
                PresentDraftPublication(retainedPublication.CancellationAcknowledged
                    ? "The original draft publication is terminal; recovery cleanup needs attention."
                    : retainedPublication.Acknowledgement?.Kind is Tapal.Core.Contracts.DraftPublicationWriteKind.Committed or Tapal.Core.Contracts.DraftPublicationWriteKind.AlreadyCommitted
                        ? "The original draft was saved; recovery cleanup needs attention."
                        : "The original draft request is retained. Check its status or continue that same save.");
                NotifyDraftPublicationChanged();
                return;
            }
            if (!await ReconcileUncertainComposerSubmissionCoreAsync(publishMissingMarker: false, cancellationToken)) return;
            if (composerRecoveryState is not { IsRetired: false } snapshot)
            {
                pendingComposerRecoverySnapshot = null;
                HasComposerRecovery = false;
                ComposerRecoveryUpdatedAtUtc = null;
                ComposerRecoveryStatus = "Draft recovery is watching this composer.";
                return;
            }
            ShowComposerRecovery(snapshot);
            if (snapshot.PreparedDraft is not null)
            {
                CaptureDraftPublicationSession();
                NotifyDraftPublicationChanged();
                return;
            }
            if (snapshot.PreparedScheduledSend is not null)
            {
                composerSubmissionPending = true;
                await ContinueScheduledSendCoreAsync(snapshot, allowQueue: false, cancellationToken);
            }
            else if (snapshot.PreparedSend is { } operation)
            {
                composerSubmissionPending = true;
                var stored = await localStore.GetPreparedSendAsync(operation.Id, cancellationToken);
                if (stored is not null)
                {
                    RequireMatchingPreparedSend(operation, stored);
                    AddHeldSendItem(stored, ownsPresentation: false);
                    await RetireComposerSnapshotCoreAsync("Existing send found; recovery will not create another message.", cancellationToken);
                    composerSubmissionPending = false;
                }
            }
            else if (!await SuppressAlreadyPreparedDraftCoreAsync(snapshot, cancellationToken))
                AddAudit("TAPAL", "Composer draft recovery available", "One unsent draft available to restore");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ComposerRecoveryStatus = "Draft recovery could not be confirmed. The original recovery state was retained.";
            AddAudit("TAPAL", "Composer recovery held", exception.GetType().Name);
        }
        finally
        {
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
    }

    private async Task PersistComposerRecoveryAsync(CancellationToken cancellationToken, Func<bool>? continuation = null)
    {
        if (continuation?.Invoke() == false) return;
        if (IsComposerRecoverySaveSuppressed || IsDraftPublicationLocked || !IsComposerOpen || composerPreparingSend || composerSubmissionPending || composerRecoveryConflict) return;
        var epoch = composerRecoveryEpoch;
        var recoveryId = composerRecoveryId;
        var contentRevision = composerContentRevision;
        bool Owns() => !disposed && continuation?.Invoke() != false &&
            epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId &&
            contentRevision == composerContentRevision;
        async Task<bool> ProjectAsync(Func<Func<bool>, bool> publication) =>
            continuation is null ? publication(Owns) :
                await PublishMailContentRefreshProjectionAsync(() => publication(Owns), CancellationToken.None);
        ComposerRecoveryCodec.Captured? snapshotCapture = null;
        ComposerRecoverySnapshot? snapshot = null;
        var persistNewIdentity = false;
        var gateEntered = false;
        Exception? firstFailure = null;
        Exception? escapingFailure = null;
        try
        {
            try
            {
                snapshotCapture = BuildComposerRecoverySnapshot();
            }
            catch (InvalidOperationException error)
            {
                firstFailure ??= error;
                // An oversized edit is not a recovery conflict and must not retire
                // the last valid snapshot. A later trimmed edit may autosave again.
                _ = await ProjectAsync(owns => owns() &&
                    TrySetComposerRecoveryStatusOwned(error.Message,
                        Volatile.Read(ref composerRecoveryStatusAssignmentVersion), owns) &&
                    SetStatusText(error.Message, _ => owns()));
                return;
            }
            snapshot = snapshotCapture?.Snapshot;
            await composerRecoveryGate.WaitAsync(cancellationToken);
            gateEntered = true;
            try
            {
                if (!Owns() ||
                    IsDraftPublicationLocked || composerPreparingSend || composerSubmissionPending || composerRecoveryConflict) return;
                await EnsureComposerRecoveryStateAsync(cancellationToken);
                if (!Owns() || IsDraftPublicationLocked || composerPreparingSend || composerSubmissionPending) return;
                if (snapshot is null)
                {
                    if (composerRecoveryState?.RecoveryId == composerRecoveryId)
                    {
                        if (HasPreparedDraftRecovery)
                            throw new InvalidOperationException("Review the original draft publication before retiring recovery.");
                        // The authenticated retirement itself stays joined; its old UI
                        // projection is refused if another draft takes ownership.
                        if (composerRecoveryState is { IsRetired: false } current)
                            composerRecoveryState = await composerRecoveryService.RetireAsync(current, cancellationToken);
                        _ = await ProjectAsync(owns =>
                        {
                            bool OwnsProjection() => owns() && !IsDraftPublicationLocked && !composerPreparingSend && !composerSubmissionPending;
                            if (!OwnsProjection()) return false;
                            pendingComposerRecoverySnapshot = null;
                            return TrySetHasComposerRecoveryOwned(false, OwnsProjection) &&
                                TrySetComposerRecoveryUpdatedAtUtcOwned(null, OwnsProjection) &&
                                TrySetComposerRecoveryStatusOwned("Draft recovery is watching this composer.",
                                    Volatile.Read(ref composerRecoveryStatusAssignmentVersion), OwnsProjection);
                        });
                        if (Owns() && !IsDraftPublicationLocked && !composerPreparingSend && !composerSubmissionPending)
                        {
                            composerRecoveryId = Guid.NewGuid().ToString("N");
                            composerPublicationSession.AdvanceRecoveryEpoch();
                            persistNewIdentity = HasRecoverableComposerContent();
                        }
                    }
                    return;
                }
                var committed = await SaveComposerSnapshotCoreAsync(snapshot, cancellationToken, Owns);
                if (!Owns() || IsDraftPublicationLocked || composerPreparingSend || composerSubmissionPending) return;
                _ = await ProjectAsync(owns =>
                {
                    bool OwnsProjection() => owns() && !IsDraftPublicationLocked && !composerPreparingSend && !composerSubmissionPending;
                    if (!OwnsProjection()) return false;
                    ShowComposerRecovery(committed, OwnsProjection);
                    return OwnsProjection() && TrySetComposerRecoveryStatusOwned(composerRecoveredFromSendCollision
                        ? "Recovered draft saved with a new ID. Review outgoing mail before sending to avoid a duplicate."
                        : $"Autosaved unsent draft at {snapshot.UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}.",
                        Volatile.Read(ref composerRecoveryStatusAssignmentVersion), OwnsProjection);
                });
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                firstFailure ??= exception;
                // Hold authenticated recovery state even if this Refresh can no longer
                // announce its error on a successor editor.
                if (epoch != composerRecoveryEpoch) return;
                composerRecoveryConflict = true;
                if (pendingComposerRecoverySnapshot is null && snapshot is not null)
                {
                    pendingComposerRecoverySnapshot = snapshot;
                    snapshotCapture!.Transfer();
                }
                _ = await ProjectAsync(owns =>
                {
                    bool OwnsHoldProjection() => owns() && !IsDraftPublicationLocked;
                    if (!OwnsHoldProjection() || !TrySetHasComposerRecoveryOwned(true, OwnsHoldProjection) ||
                        !TrySetComposerRecoveryStatusOwned("Draft autosave is held because secure recovery state changed or could not be written. Restore or discard recovery explicitly before sending.",
                            Volatile.Read(ref composerRecoveryStatusAssignmentVersion), OwnsHoldProjection)) return false;
                    NotifyComposerSubmissionChanged(OwnsHoldProjection);
                    return OwnsHoldProjection() && AddAuditOwned("TAPAL", "Composer recovery save held", exception.GetType().Name, OwnsHoldProjection);
                });
            }
        }
        catch (Exception error) when (continuation is not null)
        {
            firstFailure ??= error;
            escapingFailure = error;
        }
        finally
        {
            if (continuation is null)
            {
                // Ordinary callers retain their established recovery behavior.
                try
                {
                    if (gateEntered)
                    {
                        if (snapshot is not null) ClearUnretainedComposerRecoveryCapture(snapshot);
                        composerRecoveryGate.Release();
                        if (persistNewIdentity) await PersistComposerRecoveryAsync(cancellationToken);
                    }
                }
                finally { snapshotCapture?.Dispose(); }
            }
            else
            {
                // Every owned retirement is attempted after the actual save or
                // read and its accepted projection settle. A second cleanup or
                // display failure never replaces the first producer failure.
                if (gateEntered)
                {
                    try { if (snapshot is not null) ClearUnretainedComposerRecoveryCapture(snapshot); }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                    try { composerRecoveryGate.Release(); }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                    try
                    {
                        if (persistNewIdentity && continuation())
                            await PersistComposerRecoveryAsync(cancellationToken, continuation);
                    }
                    catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                }
                try { snapshotCapture?.Dispose(); }
                catch (Exception error) { firstFailure ??= error; escapingFailure ??= error; }
                if (escapingFailure is not null || firstFailure is OutOfMemoryException)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure ?? escapingFailure!).Throw();
            }
        }
    }

    private async Task ClearComposerRecoveryAsync(
        string status, CancellationToken cancellationToken,
        string? expectedRecoveryId = null, long? expectedEpoch = null, long? expectedContentRevision = null)
    {
        var recoveryId = expectedRecoveryId ?? composerRecoveryId;
        var capturedEpoch = expectedEpoch ?? composerRecoveryEpoch;
        var contentRevision = expectedContentRevision ?? composerContentRevision;
        // A completed save/send owns only the editor snapshot it captured before
        // its first await. Do not even invalidate newer autosaves on a stale call.
        if (recoveryId != composerRecoveryId || capturedEpoch != composerRecoveryEpoch ||
            contentRevision != composerContentRevision) return;
        var epoch = composerPublicationSession.AdvanceRecoveryEpoch();
        var persistNewerContent = false;
        await composerRecoveryGate.WaitAsync(cancellationToken);
        try
        {
            if (epoch != composerRecoveryEpoch || recoveryId != composerRecoveryId) return;
            if (contentRevision != composerContentRevision)
            {
                persistNewerContent = HasRecoverableComposerContent();
                return;
            }
            await EnsureComposerRecoveryStateAsync(cancellationToken);
            if (epoch != composerRecoveryEpoch || recoveryId != composerRecoveryId) return;
            if (contentRevision != composerContentRevision)
            {
                persistNewerContent = HasRecoverableComposerContent();
                return;
            }
            if (uncertainComposerSubmission is not null)
            {
                PreserveUncertainComposerSubmission("Reconcile the captured send before retiring its recovery record.");
                return;
            }
            if (composerRecoveryState is { IsRetired: false } active && active.RecoveryId != recoveryId)
            {
                ComposerRecoveryStatus = "A different draft owns recovery. Restore or discard that draft explicitly.";
                return;
            }
            if (HasPreparedDraftRecovery || composerRecoveryState is { IsRetired: false, PreparedSend: not null } or
                { IsRetired: false, PreparedScheduledSend: not null })
            {
                ComposerRecoveryStatus = "Reconcile the prepared send before discarding its recovery record.";
                return;
            }
            await RetireComposerSnapshotCoreAsync(status, cancellationToken);
            if (epoch == composerRecoveryEpoch && recoveryId == composerRecoveryId)
            {
                // Retirement cannot be undone. Edits made during its await now
                // belong to a fresh draft identity and must receive a new save.
                composerRecoveryId = Guid.NewGuid().ToString("N");
                composerPublicationSession.AdvanceRecoveryEpoch();
                composerSubmissionPending = false;
                persistNewerContent = contentRevision != composerContentRevision && HasRecoverableComposerContent();
                if (persistNewerContent) IsComposerOpen = true;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ComposerRecoveryStatus = "Recovery cleanup could not be confirmed. Its versioned record was retained.";
            AddAudit("TAPAL", "Composer recovery cleanup held", exception.GetType().Name);
        }
        finally
        {
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
            if (persistNewerContent) _ = PersistComposerRecoveryAsync(CancellationToken.None);
        }
    }

    private static bool SameRecoveryVersion(ComposerRecoverySnapshot? left, ComposerRecoverySnapshot? right) =>
        left is not null && right is not null && left.RecoveryId == right.RecoveryId && left.Revision == right.Revision;

    private static void RequireMatchingPreparedSend(QueuedMailOperation expected, QueuedMailOperation observed)
    {
        if (observed.Id != expected.Id || observed.Kind != expected.Kind ||
            observed.AccountId != expected.AccountId || observed.MessageId != expected.MessageId ||
            observed.CreatedAt != expected.CreatedAt || observed.SerializedPayload != expected.SerializedPayload ||
            observed.CreationIdentity != expected.CreationIdentity ||
            observed.UndoWindowSeconds != expected.UndoWindowSeconds ||
            string.IsNullOrWhiteSpace(observed.UndoPresentationGeneration))
            throw new InvalidOperationException("The stored send does not match the immutable recovery operation.");
    }

    private async Task<bool> IsPreparedSendAccountAvailableAsync(string accountId)
    {
        var configured = (await accountConfigurationStore.ListAsync(CancellationToken.None))
            .FirstOrDefault(account => account.AccountId == accountId);
        if (configured is not null) return configured.SyncPolicy?.IsEnabled ?? true;
        var local = (await queryService.ListAccountsAsync(CancellationToken.None))
            .FirstOrDefault(account => account.Id == accountId);
        return local is not null && IsSendCapableLocalAccount(local);
    }

    // An unmarked snapshot has no selected account or exact queued-operation
    // witness. Any retained row with this ID, regardless of kind, status or
    // Undo generation, blocks reuse. Matching content cannot prove ownership.
    private async Task<bool> SuppressAlreadyPreparedDraftCoreAsync(
        ComposerRecoverySnapshot snapshot, CancellationToken cancellationToken,
        bool restoreAsNewOnCollision = false)
    {
        if (string.IsNullOrWhiteSpace(snapshot.RecoveryId)) return false;
        if (!await localStore.IsQueuedOperationIdOccupiedAsync(
                $"send-{snapshot.RecoveryId}", cancellationToken)) return false;
        ComposerRecoveryStatus = "A retained operation uses this draft ID. The unsent draft was kept. Review outgoing activity before sending a restored copy.";
        if (restoreAsNewOnCollision)
        {
            // The exact old revision remains durable until one atomic CAS
            // publishes a newly identified draft; a failed write retains it.
            composerReplacementPredecessor = snapshot;
            composerRecoveredFromSendCollision = true;
            pendingComposerRecoverySnapshot = BindComposerRecoveryAlias(snapshot, snapshot with
            {
                RecoveryId = Guid.NewGuid().ToString("N"),
                Revision = 0
            });
            return false;
        }
        return true;
    }

    private void PreserveUncertainComposerSubmission(string detail)
    {
        if (uncertainComposerSubmission is not { } fallback) return;
        soleMemoryUncertainEmergencyCopySaved = false;
        composerSubmissionPending = true;
        composerRecoveryConflict = true;
        pendingComposerRecoverySnapshot = fallback;
        HasComposerRecovery = true;
        ComposerRecoveryUpdatedAtUtc = fallback.UpdatedAtUtc;
        ComposerRecoveryStatus = detail;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
    }

    // Only snapshots whose arrays were captured directly from the editor use
    // this cleanup. A pending, uncertain, predecessor, draft-publication, or
    // active-composer owner may hold live arrays; check array identity across all holders.
    private void ClearUnretainedComposerRecoveryCapture(ComposerRecoverySnapshot snapshot)
    {
        if (ComposerRecoveryAttachmentOutput.ClearOwned(snapshot)) return;
        RetireUnretainedAttachmentArrays(snapshot.Attachments.Select(attachment => attachment.Content));
    }

    // Caller owns composerRecoveryGate. A read of an absent/retired/different
    // recovery document must never erase the sole captured unconfirmed submission.
    private async Task<bool> ReconcileUncertainComposerSubmissionCoreAsync(
        bool publishMissingMarker, CancellationToken cancellationToken)
    {
        if (uncertainComposerSubmission?.PreparedScheduledSend is not null)
            return await ReconcileUncertainScheduledSubmissionCoreAsync(publishMissingMarker, cancellationToken);
        if (uncertainComposerSubmission is not { PreparedSend: { } operation } fallback) return true;
        var stored = await localStore.GetPreparedSendAsync(operation.Id, cancellationToken);
        if (stored is not null)
        {
            RequireMatchingPreparedSend(operation, stored);
            AddHeldSendItem(stored, ownsPresentation: false);
            uncertainComposerSubmission = null;
            composerSubmissionPending = false;
            if (composerRecoveryState is { IsRetired: false } current &&
                current.RecoveryId == fallback.RecoveryId && current.PreparedSend == operation)
                await RetireComposerSnapshotCoreAsync("Existing send found; the captured submission will not be sent again.", cancellationToken);
            if (composerRecoveryState is null || composerRecoveryState.IsRetired)
            {
                pendingComposerRecoverySnapshot = null;
                HasComposerRecovery = false;
                ComposerRecoveryUpdatedAtUtc = null;
                composerRecoveryConflict = false;
                ComposerRecoveryStatus = "Existing send found. Review its Undo notice or outgoing mail; no replacement send was created.";
                return false;
            }
            // A different active recovery draft remains authoritative; explicit
            // Restore may display it, but this observation grants no write permission.
            return true;
        }
        if (composerRecoveryState is { IsRetired: false } marked &&
            marked.RecoveryId == fallback.RecoveryId && marked.PreparedSend == operation)
        {
            ShowComposerRecovery(marked);
            composerSubmissionPending = true;
            return true;
        }
        if (composerRecoveryState is null && publishMissingMarker)
        {
            // Explicit Restore can republish exactly the captured marker into an
            // absent document. CAS refuses another writer's intervening publication.
            composerRecoveryState = await composerRecoveryService.CompareExchangeAsync(null, fallback, cancellationToken);
            composerRecoveryLoaded = true;
            ShowComposerRecovery(composerRecoveryState);
            composerSubmissionPending = true;
            return true;
        }
        PreserveUncertainComposerSubmission(composerRecoveryState is null
            ? "The captured send has no confirmed recovery record. Use Restore to recover that same message; no new send was created."
            : "The captured send is retained in memory, but recovery now belongs to a changed or retired draft. Review outgoing mail before discarding this captured send. Use Save recovery copy to preserve the message and attachments, or retry recovery. Keep Tapal open until a copy is saved.");
        if (composerRecoveryId == fallback.RecoveryId) IsComposerOpen = true;
        return false;
    }

    private async Task<bool> RefreshRecoveryForRestoreAsync()
    {
        if (composerPreparingSend || composerDraftPublicationBusy) return false;
        if (HasPreparedDraftRecovery) { CaptureDraftPublicationSession(); return true; }
        await composerRecoveryGate.WaitAsync();
        try
        {
            composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            composerRecoveryLoaded = true;
            if (!await ReconcileUncertainComposerSubmissionCoreAsync(publishMissingMarker: true, CancellationToken.None)) return false;
            if (composerRecoveryState is not { IsRetired: false } snapshot)
            {
                pendingComposerRecoverySnapshot = null;
                HasComposerRecovery = false;
                composerSubmissionPending = false;
                return true;
            }
            ShowComposerRecovery(snapshot);
            if (snapshot.PreparedDraft is not null)
            { CaptureDraftPublicationSession(); NotifyDraftPublicationChanged(); return true; }
            composerSubmissionPending = snapshot.PreparedSend is not null || snapshot.PreparedScheduledSend is not null;
            return snapshot.PreparedSend is not null || snapshot.PreparedScheduledSend is not null ||
                !await SuppressAlreadyPreparedDraftCoreAsync(snapshot, CancellationToken.None, restoreAsNewOnCollision: true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ComposerRecoveryStatus = "Recovery could not be confirmed; the original record was retained.";
            AddAudit("TAPAL", "Composer recovery restore held", exception.GetType().Name);
            return false;
        }
        finally
        {
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
    }

    // Recovery-only Discard owns the observed record, never the live editor.
    // A same-ID editor is held until a separate supported identity transition;
    // completed-save/send cleanup is not authority to rotate it here.
    private async Task DiscardUnpreparedComposerRecoveryStateAsync(
        ComposerRecoverySnapshot? original, long attempt)
    {
        var actor = statusPresentationActor;
        var editor = Composer;
        var editorStamp = composerPublicationSession.CaptureStamp();
        var editRevision = editor.EditRevision;
        var openIntent = Interlocked.Read(ref isComposerOpenIntentRevision);
        var pending = pendingComposerRecoverySnapshot;
        var recoveryNotice = Interlocked.Read(ref composerRecoveryStatusAssignmentVersion);
        var headline = Interlocked.Read(ref forwardStatusAssignmentVersion);
        ComposerRecoverySnapshot? expectedState = original;
        ComposerRecoverySnapshot? expectedPending = pending;
        ComposerRecoverySnapshot? retired = null;
        Exception? first = null;
        Exception? escaping = null;
        var gateEntered = false;
        var ownsBusy = false;
        var failed = false;
        var announced = false;

        bool OwnerCurrent() => !disposed &&
            !Volatile.Read(ref startupShutdownRequested) &&
            !Volatile.Read(ref backgroundOwnedWorkClosed) &&
            Avalonia.Threading.Dispatcher.UIThread.CheckAccess() &&
            ReferenceEquals(statusPresentationActor, actor) &&
            (actor is null || actor.IsCurrentActor) &&
            ReferenceEquals(statusPresentationActor, actor);

        bool RecordCurrent() => OwnerCurrent() &&
            ReferenceEquals(composerRecoveryState, expectedState) &&
            ReferenceEquals(pendingComposerRecoverySnapshot, expectedPending) &&
            uncertainComposerSubmission is null;

        bool SourceCurrent() => RecordCurrent() &&
            Interlocked.Read(ref composerRestoreAttemptVersion) == attempt &&
            ReferenceEquals(Composer, editor) && composerPublicationSession.IsCurrent(editorStamp) &&
            editor.EditRevision == editRevision &&
            Interlocked.Read(ref isComposerOpenIntentRevision) == openIntent;

        bool PublishNotice(string message)
        {
            if (!SourceCurrent() ||
                Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) != recoveryNotice ||
                Interlocked.Read(ref forwardStatusAssignmentVersion) != headline) return false;
            var nextRecoveryNotice = unchecked(recoveryNotice + 1);
            if (!TrySetComposerRecoveryStatusOwned(message, recoveryNotice, SourceCurrent)) return false;
            recoveryNotice = nextRecoveryNotice;
            if (!SourceCurrent() ||
                Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) != recoveryNotice ||
                Interlocked.Read(ref forwardStatusAssignmentVersion) != headline) return false;
            var nextHeadline = unchecked(headline + 1);
            if (!SetStatusText(message, proposed => proposed == nextHeadline && SourceCurrent() &&
                    Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == recoveryNotice &&
                    (Interlocked.Read(ref forwardStatusAssignmentVersion) == headline ||
                     Interlocked.Read(ref forwardStatusAssignmentVersion) == nextHeadline))) return false;
            headline = nextHeadline;
            return SourceCurrent() &&
                Interlocked.Read(ref composerRecoveryStatusAssignmentVersion) == recoveryNotice &&
                Interlocked.Read(ref forwardStatusAssignmentVersion) == headline;
        }

        void RetainSecondary(Exception error)
        {
            if (first is null)
            {
                first = error;
                composerRecoveryDiscardFailure ??= error;
            }
            else composerRecoveryDiscardReportingFailure ??= error;
            escaping ??= first;
        }

        try
        {
            if (!SourceCurrent()) return;
            if (!composerRecoveryLoaded || !HasComposerRecovery ||
                original is not { IsRetired: false, PreparedDraft: null,
                    PreparedSend: null, PreparedScheduledSend: null } ||
                !ReferenceEquals(pending, original))
            {
                _ = PublishNotice("The original unprepared recovery record could not be matched. Review recovery again before discarding it.");
                return;
            }
            if (editorStamp.RecoveryId == original.RecoveryId)
            {
                _ = PublishNotice(ShellLocalization["composer.recovery.same-id-held"].Text);
                return;
            }
            if (composerSubmissionPending || composerRecoveryConflict)
            {
                _ = PublishNotice("The current composition has unresolved recovery work. Its content and recovery were kept for review.");
                return;
            }

            composerPreparingSend = ownsBusy = true;
            NotifyComposerSubmissionChanged(SourceCurrent);
            if (!SourceCurrent()) return;
            await composerRecoveryGate.WaitAsync();
            gateEntered = true;
            if (!SourceCurrent() || composerSubmissionPending || composerRecoveryConflict ||
                composerRecoveryId == original.RecoveryId ||
                original.IsRetired || original.PreparedDraft is not null ||
                original.PreparedSend is not null || original.PreparedScheduledSend is not null) return;

            // Exact A is captured before the first callback, never reloaded here.
            // The returned Task includes the original document and lease retirement.
            var actualRetirement = composerRecoveryService.RetireAsync(original, CancellationToken.None);
            retired = await actualRetirement;
            composerRecoveryDiscardReturnedState = retired; // payload-free actual result, before receiving/reporting
            if (!retired.IsRetired || retired.RecoveryId != original.RecoveryId ||
                retired.Revision != checked(original.Revision + 1))
                throw new InvalidOperationException("The original recovery retirement result did not match its captured record.");
            if (!RecordCurrent()) return;

            // The existing receiving slot can fail after its field store. Keep
            // the actual result above; a later failure is never a no-write receipt.
            composerRecoveryState = retired;
            expectedState = retired;
            if (!RecordCurrent()) return;
            pendingComposerRecoverySnapshot = null;
            expectedPending = null;
            if (!SourceCurrent() || !TrySetHasComposerRecoveryOwned(false, SourceCurrent) ||
                !SourceCurrent() || !TrySetComposerRecoveryUpdatedAtUtcOwned(null, SourceCurrent) ||
                !SourceCurrent()) return;
            announced = PublishNotice("Recovery record discarded. The current composition was kept.");
            if (announced && SourceCurrent())
                announced = AddAuditOwned("User", "Composer recovery discarded", string.Empty, SourceCurrent);
        }
        catch (Exception error)
        {
            first = error;
            failed = true;
            composerRecoveryDiscardFailure ??= error; // E1 precedes every reporting call
            if (error is OperationCanceledException) escaping = error;
            else
            {
                try
                {
                    _ = PublishNotice(retired is not null &&
                        ReferenceEquals(composerRecoveryDiscardReturnedState, retired)
                        ? "Recovery retirement returned, but its completion feedback could not be confirmed. The current composition was kept."
                        : "Recovery discard could not be confirmed. The current composition was kept; review recovery again.");
                    if (SourceCurrent())
                        _ = AddAuditOwned("TAPAL", "Composer recovery discard held", error.GetType().Name, SourceCurrent);
                }
                catch (Exception reporting) { RetainSecondary(reporting); }
            }
        }
        finally
        {
            if (ownsBusy) composerPreparingSend = false;
            if (gateEntered)
                try { composerRecoveryGate.Release(); }
                catch (Exception cleanup) { RetainSecondary(cleanup); }
            if (ownsBusy)
            {
                // This is the actual busy owner's release, including when B
                // replaced its input. A new busy owner stops the remaining tail.
                try { NotifyComposerSubmissionChanged(() => OwnerCurrent() && !composerPreparingSend); }
                catch (Exception reporting) { RetainSecondary(reporting); }
            }
            if (escaping is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(escaping).Throw();
        }
        if (!failed && announced && SourceCurrent())
        {
            try { await RefreshSyncBacklogStateAsync(refreshRecovery: false); }
            catch (Exception error)
            {
                composerRecoveryDiscardFailure ??= error;
                throw;
            }
        }
    }

    private async Task DiscardComposerRecoveryStateAsync()
    {
        var discardAttempt = Interlocked.Increment(ref composerRestoreAttemptVersion);
        if (composerDraftPublicationBusy) return;
        if (HasPreparedDraftRecovery) { await DiscardPreparedDraftPublicationAsync(); return; }
        if (composerPreparingSend) return;
        var capturedRecovery = composerRecoveryState;
        var capturedUncertain = uncertainComposerSubmission;
        if (capturedRecovery is not { IsRetired: false, PreparedSend: not null } &&
            capturedRecovery is not { IsRetired: false, PreparedScheduledSend: not null } &&
            capturedUncertain is not { PreparedSend: not null } &&
            capturedUncertain is not { PreparedScheduledSend: not null })
        {
            // Unknown and unmatched ordinary input also stays on this safe
            // path. Ensure must not lend a newer record to the original click.
            await DiscardUnpreparedComposerRecoveryStateAsync(capturedRecovery, discardAttempt);
            return;
        }
        composerPreparingSend = true;
        NotifyComposerSubmissionChanged();
        var epoch = composerPublicationSession.AdvanceRecoveryEpoch();
        await composerRecoveryGate.WaitAsync();
        try
        {
            await EnsureComposerRecoveryStateAsync(CancellationToken.None);
            if (HasPreparedDraftRecovery)
            { CaptureDraftPublicationSession(); PresentDraftPublication("Review the original draft save before discarding recovery."); return; }
            var fallback = uncertainComposerSubmission;
            if (fallback is not null)
            {
                composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
                composerRecoveryLoaded = true;
            }
            var scheduledMarker = composerRecoveryState is { IsRetired: false, PreparedScheduledSend: not null } activeScheduled
                ? activeScheduled : fallback?.PreparedScheduledSend is not null ? fallback : null;
            if (scheduledMarker is not null)
            {
                await DiscardScheduledSendCoreAsync(scheduledMarker);
                return;
            }
            var specializedRecovery = composerRecoveryState;
            var sendMarker = fallback?.PreparedSend is not null ? fallback :
                composerRecoveryState is { IsRetired: false } active ? active : null;
            var operation = sendMarker?.PreparedSend;
            var trackingNeedsReview = false;
            if (operation is not null)
            {
                var stored = await localStore.GetPreparedSendAsync(operation.Id, CancellationToken.None);
                if (stored is null)
                {
                    // A recovered marker lacks its original private selected
                    // credential/generation. A new terminal row would launder a
                    // current remapped grant into an old first INSERT. Keep the
                    // marker and its private-copy route rather than imply cancel.
                    const string hold = "The original selected sending connection cannot be proven. Discard did not create or cancel a send. Save a recovery copy and review outgoing mail.";
                    if (fallback is not null) PreserveUncertainComposerSubmission(hold);
                    composerSubmissionPending = true;
                    composerRecoveryConflict = true;
                    HasComposerRecovery = true;
                    ComposerRecoveryStatus = StatusText = hold;
                    OnPropertyChanged(nameof(CanExportComposerRecovery));
                    AddAudit("TAPAL", "Prepared send discard held", "Original selected connection unavailable");
                    return;
                }
                RequireMatchingPreparedSend(operation, stored);
                var cancelledKnown = stored.QueueStatus == "cancelled";
                if (stored.QueueStatus is not ("cancelled" or "completed"))
                {
                    var cancelled = stored.QueueStatus == "send_undo_hold"
                        ? await localStore.CancelHeldSendByIdentityAsync(
                            stored.Id, stored.AccountId, stored.UndoPresentationGeneration!,
                            undoSendClock.GetUtcNow(), CancellationToken.None)
                        : await localStore.CancelOperationAsync(operation.Id, undoSendClock.GetUtcNow(), CancellationToken.None);
                    if (!cancelled)
                    {
                        ComposerRecoveryStatus = "The send may already be in progress. Review outgoing mail before discarding its recovery record.";
                        return;
                    }
                    cancelledKnown = true;
                }
                if (cancelledKnown && sendMarker?.TrackRepliesForPreparedSend == true)
                    trackingNeedsReview = operation.CreationIdentity is null ||
                        !await SettlePendingSentAfterKnownCancellationAsync(sendMarker);
            }
            if (fallback is not null)
            {
                // Prepare+Cancel above established a durable terminal row before
                // dropping the fallback. Never retire a different/newer draft.
                uncertainComposerSubmission = null;
                if (composerRecoveryState is { IsRetired: false } other &&
                    (other.RecoveryId != fallback.RecoveryId || other.PreparedSend != fallback.PreparedSend))
                {
                    ShowComposerRecovery(other);
                    composerSubmissionPending = other.PreparedSend is not null;
                    composerRecoveryConflict = true;
                    ComposerRecoveryStatus = "Captured send cancelled or already completed. The different recovery draft was preserved; restore it explicitly.";
                    return;
                }
            }
            if (operation is null || !ReferenceEquals(composerRecoveryState, specializedRecovery)) return;
            await RetireComposerSnapshotCoreAsync("Recovered draft discarded.", CancellationToken.None);
            if (trackingNeedsReview)
                ComposerRecoveryStatus = StatusText =
                    "The send was cancelled; its reply-tracking request still needs review.";
            composerSubmissionPending = false;
            composerRecoveryConflict = false;
            if (epoch == composerRecoveryEpoch)
            {
                var suppression = BeginComposerRecoverySaveSuppression();
                try
                {
                    Composer.Clear();
                    IsComposerOpen = false;
                    composerRecoveryId = Guid.NewGuid().ToString("N");
                }
                finally { EndComposerRecoverySaveSuppression(suppression); }
            }
            StatusText = trackingNeedsReview
                ? "Recovery record discarded; reply tracking needs review"
                : "Recovery record discarded";
            AddAudit("User", "Composer recovery discarded", string.Empty);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            ComposerRecoveryStatus = "Recovery discard could not be confirmed. The original record was retained.";
            AddAudit("TAPAL", "Composer recovery discard held", exception.GetType().Name);
        }
        finally
        {
            composerPreparingSend = false;
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
        await RefreshSyncBacklogStateAsync(refreshRecovery: false);
    }
}
