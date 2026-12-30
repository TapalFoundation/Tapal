using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static bool SameScheduledMarker(
        ComposerRecoverySnapshot? observed, ComposerRecoverySnapshot original,
        ScheduledSendPhase? phase = null) =>
        observed is { IsRetired: false, PreparedScheduledSend: { } actual } &&
        original.PreparedScheduledSend is { } expected &&
        observed.RecoveryId == original.RecoveryId &&
        (phase is null || actual.Phase == phase) &&
        actual.AccountIncarnationId == expected.AccountIncarnationId &&
        ComposerRecoveryCodec.SameOperation(actual.Operation, expected.Operation);

    private async Task QueueScheduledSendAsync(ComposerSendIntent intent)
    {
        var delay = intent.Delay;
        var trackReplies = intent.TrackReplies;
        if (disposed || !CanSendComposerOperation || !ValidateComposerAttachmentsForQueue())
        {
            if (IsComposerBccPrivacyHeld) StatusText = ComposerBccPrivacyHoldText;
            return;
        }
        var selectedIdentity = SelectedComposerIdentity;
        var accountId = selectedIdentity?.AccountId;
        if (string.IsNullOrWhiteSpace(accountId)) { StatusText = "No account available for send"; return; }
        var capturedFrom = Composer.From;
        var epoch = composerRecoveryEpoch;
        var revision = composerContentRevision;
        string payload;
        ComposerRecoveryCodec.Captured? capturedSnapshot;
        try
        {
            using var captured = ComposerDraftSaveCapture.Capture(Composer, CancellationToken.None);
            payload = captured.SerializeSend(CancellationToken.None);
            capturedSnapshot = BuildComposerRecoverySnapshot();
        }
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
        bool OwnsCapturedSend() => !disposed && epoch == composerRecoveryEpoch &&
            revision == composerContentRevision && composerRecoveryId == snapshot.RecoveryId &&
            ReferenceEquals(SelectedComposerIdentity, selectedIdentity) &&
            SelectedComposerIdentity?.AccountId == accountId && Composer.From == capturedFrom &&
            OwnsComposerSendIntent(intent);
        if (!ScheduledSendIdentity.IsCanonicalId($"send-{snapshot.RecoveryId}"))
        {
            StatusText = "This recovered draft has a legacy send identity. Save a private copy and start a new draft before scheduling.";
            return;
        }
        var createdAt = undoSendClock.GetUtcNow();
        var availableAt = createdAt.Add(delay);
        if (availableAt <= createdAt)
        {
            StatusText = "The scheduled time has passed. Review the draft and choose a new time.";
            return;
        }
        IQueueCreationIdentitySelection selection;
        try { selection = await accountConfigurationStore.CaptureCurrentSelectionAsync(accountId, CancellationToken.None); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            StatusText = "The sending account needs verification before scheduling. The draft was kept unchanged.";
            AddAudit("TAPAL", "Scheduled account admission held", error.GetType().Name);
            return;
        }
        if (!OwnsCapturedSend() || !OwnsInitialRecoveryBasis())
        {
            StatusText = "The original composer recovery changed while choosing the sending account. No scheduled send was recorded; review the draft.";
            return;
        }
        try
        {
            if (trackReplies)
                payload = TrackedSendOperationPayloads.WrapCapturedSend(
                    payload, selection.Identity.ProviderKind,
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
            AccountId: accountId, MessageId: null, CreatedAt: createdAt,
            SerializedPayload: payload, AttemptCount: 0, AvailableAt: availableAt)
        { CreationIdentity = selection.Identity };
        composerPreparingSend = true;
        composerSubmissionPending = true;
        NotifyComposerSubmissionChanged();
        await composerRecoveryGate.WaitAsync();
        try
        {
            if (!OwnsCapturedSend() || !OwnsInitialRecoveryBasis())
            {
                composerSubmissionPending = false;
                StatusText = "The composer changed before scheduling was recorded. Review it before sending.";
                return;
            }
            var configured = (await accountConfigurationStore.ListAsync(CancellationToken.None))
                .Where(item => item.AccountId == accountId).ToArray();
            if (!OwnsCapturedSend())
            {
                composerSubmissionPending = false;
                StatusText = "The composer or reply-tracking choice changed before scheduling. Nothing was queued; review the draft.";
                return;
            }
            if (configured.Length != 1 || configured[0].AccountIncarnationId is not { } incarnation ||
                incarnation != selection.Identity.AccountIncarnationId ||
                !Guid.TryParseExact(incarnation, "N", out var parsedIncarnation) || parsedIncarnation == Guid.Empty ||
                incarnation != parsedIncarnation.ToString("N") ||
                configured[0].PendingRemoval is not null || configured[0].RequiresConnectionVerification ||
                configured[0].SyncPolicy?.IsEnabled == false)
            {
                composerSubmissionPending = false;
                StatusText = "The sending account needs verification before scheduling. The draft was kept unchanged.";
                return;
            }
            if (!OwnsCapturedSend())
            {
                composerSubmissionPending = false;
                StatusText = "The composer or reply-tracking choice changed during preparation. Nothing was scheduled; review the draft.";
                return;
            }
            // The fallback takes the bounded capture, already separate from the
            // editor before the first account-selection await.
            var fallback = snapshot with
            {
                PreparedScheduledSend = new(operation, ScheduledSendPhase.Prepared, incarnation),
                TrackRepliesForPreparedSend = trackReplies
            };
            fallback = BindComposerRecoveryAlias(snapshot, fallback);
            uncertainComposerSubmission = fallback;
            snapshotCapture!.Transfer();
            var marked = await SaveComposerSnapshotCoreAsync(fallback, CancellationToken.None,
                () => RequireOriginalComposerSendMarker(OwnsCapturedSend() && OwnsInitialRecoveryBasis()));
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original scheduled send changed after recovery was recorded; its queue attempt is held for review.");
            // CAS success alone is insufficient if the writer's result was stale or
            // a second process moved the marker. Read the authenticated record back.
            var confirmed = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            if (!SameScheduledMarker(confirmed, fallback, ScheduledSendPhase.Prepared) ||
                confirmed!.Revision != marked.Revision)
                throw new InvalidOperationException("The scheduled send marker could not be confirmed.");
            composerRecoveryState = confirmed;
            ShowComposerRecovery(confirmed);
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original scheduled send changed while recovery was displayed; its queue attempt is held for review.");
            // The authenticated original marker is now durable. Hold its
            // writer path and lifecycle through the optional Doc24 admission,
            // then proceed to the original queue only after that full callback
            // settles. A stopped request remains a valid Send admission.
            if (trackReplies && !await composerRecoveryService.WithOriginalReplyTrackingPreparationAsync(
                    confirmed, () => mailReminderService.PrepareTrackedSendIntentAsync(
                        operation, OwnsCapturedSend, CancellationToken.None),
                    CancellationToken.None))
                throw new InvalidOperationException("Reply tracking could not be prepared under the saved original scheduled send. No queue attempt was made; review the saved request.");
            if (!OwnsCapturedSend())
                throw new InvalidOperationException("The original scheduled send changed after reply tracking preparation; its queue attempt is held for review.");
            await ContinueScheduledSendCoreAsync(confirmed, allowQueue: true, CancellationToken.None,
                selection, OwnsCapturedSend);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            await HoldUncertainScheduledSendCoreAsync(error.GetType().Name);
        }
        finally
        {
            ClearUnretainedComposerRecoveryCapture(snapshot);
            composerPreparingSend = false;
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
        try { await RefreshSyncBacklogStateAsync(refreshRecovery: false); }
        catch (Exception error) when (error is not OperationCanceledException)
        { AddAudit("TAPAL", "Scheduled send display refresh held", error.GetType().Name); }
    }

    // Caller owns composerRecoveryGate. Only explicit initial submission or
    // Continue may advance a Prepared marker. A may-have-committed marker never
    // retries, including when its row appears missing after restart.
    private async Task ContinueScheduledSendCoreAsync(
        ComposerRecoverySnapshot marker, bool allowQueue, CancellationToken cancellationToken,
        IQueueCreationIdentitySelection? originalSelection = null,
        Func<bool>? initialIntent = null)
    {
        var scheduled = marker.PreparedScheduledSend
            ?? throw new InvalidOperationException("The scheduled send marker is missing.");
        var operation = scheduled.Operation;
        var observation = await localStore.ObserveExactQueuedOperationAsync(operation, cancellationToken);
        if (observation.State == ExactQueuedOperationState.Exact &&
            !ScheduledSendIdentity.IsCanonicalId(operation.Id))
        {
            HoldScheduledMarker(marker, "This recovered scheduled row has a legacy identity. Its recovery record remains available for review; save a private copy and review outgoing mail.");
            return;
        }
        if (observation.State == ExactQueuedOperationState.Exact)
        {
            await RetireConfirmedScheduledSendCoreAsync(marker, observation);
            return;
        }
        if (observation.State != ExactQueuedOperationState.Missing)
        {
            HoldScheduledMarker(marker, "The outgoing row does not match the original scheduled send or cannot be checked. Save a private copy and review local storage.");
            return;
        }
        if (scheduled.Phase == ScheduledSendPhase.QueueMayHaveCommitted)
        {
            HoldScheduledMarker(marker, "Queue ownership is uncertain. An earlier send may have completed even though its local row is absent. No retry was made; save a private copy and review outgoing mail.");
            return;
        }
        if (!allowQueue || !AllowsAppEffect(TapalAppEffect.ProviderMailChanges))
        {
            HoldScheduledMarker(marker, "The original scheduled send is prepared. Restore checks its exact row; an absent row cannot be queued from this recovered marker. Save recovery copy or discard the unqueued marker.");
            return;
        }
        if (!ScheduledSendIdentity.IsCanonicalId(operation.Id))
        {
            HoldScheduledMarker(marker, "This recovered scheduled send has a legacy identity. No new queue attempt was made; save a private copy and review it.");
            return;
        }
        if (operation.AvailableAt is not { } due || due <= undoSendClock.GetUtcNow())
        {
            HoldScheduledMarker(marker, "The original scheduled time has passed. No late send was queued; save a private copy and review this request.");
            return;
        }
        if (originalSelection is null)
        {
            // The durable marker has no sealed selected credential/generation.
            // Recapturing by account ID could authorize a remapped connection
            // with the same typed creation identity. Do not advance the phase.
            HoldScheduledMarker(marker, "The original selected sending connection cannot be proven for a recovered first queue insert. No new attempt was made; save a recovery copy and review outgoing mail.");
            return;
        }
        if (initialIntent is not null && !initialIntent())
        {
            HoldScheduledMarker(marker, "The original composer intent changed before queue admission. The saved scheduled request remains for review.");
            return;
        }
        if (!await IsScheduledSendAccountAvailableAsync(operation.AccountId, scheduled.AccountIncarnationId))
        {
            HoldScheduledMarker(marker, "The sending account is unavailable. No queue attempt was made; save recovery copy and review this account before composing a new send.");
            return;
        }
        if (initialIntent is not null && !initialIntent())
        {
            HoldScheduledMarker(marker, "The original composer intent changed before queue admission. The saved scheduled request remains for review.");
            return;
        }
        if (operation.CreationIdentity is not { } expected ||
            expected.AccountIncarnationId != scheduled.AccountIncarnationId)
        {
            HoldScheduledMarker(marker, "The scheduled send has no matching account creation identity. Its original request remains for review.");
            return;
        }
        var selection = originalSelection;
        try
        {
            if (selection.Identity != expected)
                throw new InvalidOperationException("The selected account differs from the original scheduled send.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            HoldScheduledMarker(marker, "The original sending account changed. No scheduled queue attempt was made; review this request.");
            AddAudit("TAPAL", "Scheduled account recheck held", error.GetType().Name);
            return;
        }
        if (marker.TrackRepliesForPreparedSend &&
            !(marker.SchemaVersion == 5
                ? await mailReminderService.HasOriginalTrackedSendAdmissionAsync(operation, cancellationToken)
                : marker.SchemaVersion == 4 &&
                  await mailReminderService.HasOriginalPendingSentAdmissionAsync(operation.Id, expected, cancellationToken)))
        {
            HoldScheduledMarker(marker, "The original reply-tracking opt-in is unavailable. No scheduled queue attempt was made; review the saved request.");
            return;
        }
        if (initialIntent is not null && !initialIntent())
        {
            HoldScheduledMarker(marker, "The original composer intent changed before queue admission. The saved scheduled request remains for review.");
            return;
        }
        // This local fallback advances before the CAS. If that CAS commits but
        // its acknowledgment is lost, no caller can infer that queue did not run.
        var advanced = marker with
        {
            UpdatedAtUtc = undoSendClock.GetUtcNow(),
            PreparedScheduledSend = scheduled with { Phase = ScheduledSendPhase.QueueMayHaveCommitted }
        };
        advanced = BindComposerRecoveryAlias(marker, advanced);
        uncertainComposerSubmission = advanced;
        var committed = await composerRecoveryService.CompareExchangeAsync(marker, advanced, cancellationToken);
        var confirmed = await composerRecoveryService.ReadStateAsync(cancellationToken);
        if (!SameScheduledMarker(confirmed, advanced, ScheduledSendPhase.QueueMayHaveCommitted) ||
            confirmed!.Revision != committed.Revision)
            throw new InvalidOperationException("The scheduled queue phase could not be confirmed.");
        composerRecoveryState = confirmed;
        ShowComposerRecovery(confirmed);
        if (initialIntent is not null && !initialIntent())
        {
            HoldScheduledMarker(confirmed, "The original composer intent changed after the queue phase was saved. No first insert was made; review the saved scheduled request.");
            return;
        }
        Exception? queueError = null;
        ScheduledSendAdmissionState? admission = null;
        try
        {
            await using var liveAdmission = await accountConfigurationStore.AcquireSameSelectedAdmissionAsync(
                selection, cancellationToken);
            if (liveAdmission.Identity != expected)
                throw new InvalidOperationException("The selected account changed after the scheduled marker advanced.");
            if (initialIntent is not null && !initialIntent())
                throw new InvalidOperationException("The original composer intent changed before scheduled queue admission.");
            admission = await localStore.EnqueueOriginalScheduledSendIfFutureAsync(
                operation, liveAdmission, initialIntent, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException) { queueError = error; }
        // The exact all-status witness is authoritative after either a return or
        // an exception: the insert may have committed before either was observed.
        observation = await localStore.ObserveExactQueuedOperationAsync(operation, cancellationToken);
        if (observation.State == ExactQueuedOperationState.Exact)
        {
            await RetireConfirmedScheduledSendCoreAsync(confirmed, observation);
            return;
        }
        var held = observation.State != ExactQueuedOperationState.Missing
            ? "The queue result does not match the original operation or cannot be checked. No retry was made; save a private copy and review local storage."
            : admission switch
            {
                ScheduledSendAdmissionState.DeadlineNotSafelyFuture =>
                    "The original time was too near or passed before this queue attempt. This attempt did not insert a row; prior delivery remains unverified. No retry was made; save a private copy.",
                ScheduledSendAdmissionState.NotInserted =>
                    "The scheduled insert did not add a row. Its deadline guard or an existing identity may have refused it; prior delivery is unverified. No retry was made; save a private copy.",
                _ => "The queue attempt may have committed, but its exact row is absent. No retry was made; save a private copy and review outgoing mail."
            };
        HoldScheduledMarker(confirmed, held);
        if (queueError is not null) AddAudit("TAPAL", "Scheduled queue attempt held", queueError.GetType().Name);
    }

    private async Task<bool> IsScheduledSendAccountAvailableAsync(string accountId, string originalIncarnationId)
    {
        var configured = (await accountConfigurationStore.ListAsync(CancellationToken.None))
            .Where(item => item.AccountId == accountId).ToArray();
        if (configured.Length != 1 || configured[0].AccountIncarnationId != originalIncarnationId ||
            configured[0].PendingRemoval is not null || configured[0].RequiresConnectionVerification ||
            configured[0].SyncPolicy?.IsEnabled == false) return false;
        var local = (await queryService.ListAccountsAsync(CancellationToken.None))
            .Where(item => item.Id == accountId).ToArray();
        return local.Length == 1 && local[0].AccountIncarnationId == originalIncarnationId &&
            IsSendCapableLocalAccount(local[0]);
    }

    private async Task RetireConfirmedScheduledSendCoreAsync(
        ComposerRecoverySnapshot marker, ExactQueuedOperationObservation observation)
    {
        if (observation.State != ExactQueuedOperationState.Exact || observation.QueueStatus is null)
            throw new InvalidOperationException("An exact scheduled queue row is required before retirement.");
        var queueStatus = observation.QueueStatus;
        var retired = await composerRecoveryService.RetireAsync(marker, CancellationToken.None);
        composerRecoveryState = retired;
        uncertainComposerSubmission = null;
        pendingComposerRecoverySnapshot = null;
        composerSubmissionPending = false;
        composerRecoveryConflict = false;
        HasComposerRecovery = false;
        ComposerRecoveryUpdatedAtUtc = null;
        var label = queueStatus switch
        {
            "pending" when observation.AttemptCount == 0 && observation.LastAttemptAt is null && !observation.HasLease =>
                "Scheduled send queued",
            "pending" => "Scheduled send pending after an earlier attempt",
            "completed" => "Scheduled send already completed",
            "cancelled" => "Scheduled send already cancelled",
            "processing" => "Scheduled send is processing",
            _ => "Scheduled send recorded for review"
        };
        StatusText = label;
        ComposerRecoveryStatus = $"{label}. The original queue row was verified; recovery was retired.";
        // This exact marker proves a queue row, but it is not the summary shown
        // by the Undo control. Only a successful summary refresh may arm Undo.
        Interlocked.Increment(ref scheduledSendSummaryPresentationEpoch);
        presentedUndoableSend = null;
        UndoSendStatus = queueStatus == "pending" && observation.AttemptCount == 0 &&
            observation.LastAttemptAt is null && !observation.HasLease
            ? "Scheduled send recorded. Refresh the queue to check its cancellation window."
            : "Review outgoing mail for this scheduled send.";
        IsComposerOpen = false;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
        AddAudit("User", "Scheduled send reconciled", queueStatus ?? "unknown");
    }

    private void HoldScheduledMarker(ComposerRecoverySnapshot marker, string message)
    {
        composerSubmissionPending = true;
        composerRecoveryConflict = true;
        ShowComposerRecovery(marker);
        ComposerRecoveryStatus = StatusText = message;
        OnPropertyChanged(nameof(CanExportComposerRecovery));
    }

    private async Task HoldUncertainScheduledSendCoreAsync(string errorType)
    {
        composerRecoveryConflict = true;
        try
        {
            composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            composerRecoveryLoaded = true;
            if (composerRecoveryState is { IsRetired: false, PreparedScheduledSend: not null } marked &&
                uncertainComposerSubmission is { } fallback && SameScheduledMarker(marked, fallback))
            {
                ShowComposerRecovery(marked);
                composerSubmissionPending = true;
            }
        }
        catch { composerRecoveryLoaded = false; }
        if (uncertainComposerSubmission is not null)
            PreserveUncertainComposerSubmission("Scheduled send ownership could not be confirmed. The exact original message is retained; use Restore to reconcile it or Save recovery copy.");
        else if (composerRecoveryState is { IsRetired: false, PreparedScheduledSend: not null } observed)
            HoldScheduledMarker(observed, "Scheduled send recovery needs review. No replacement send was created.");
        IsComposerOpen = false;
        AddAudit("TAPAL", "Scheduled send recovery held", errorType);
    }

    private async Task<bool> ReconcileUncertainScheduledSubmissionCoreAsync(
        bool publishMissingMarker, CancellationToken cancellationToken)
    {
        if (uncertainComposerSubmission is not { PreparedScheduledSend: { } scheduled } fallback) return true;
        var observation = await localStore.ObserveExactQueuedOperationAsync(scheduled.Operation, cancellationToken);
        if (observation.State == ExactQueuedOperationState.Exact)
        {
            if (SameScheduledMarker(composerRecoveryState, fallback))
                await RetireConfirmedScheduledSendCoreAsync(composerRecoveryState!, observation);
            else
            {
                uncertainComposerSubmission = null;
                composerSubmissionPending = composerRecoveryState is { IsRetired: false, PreparedSend: not null } or
                    { IsRetired: false, PreparedScheduledSend: not null };
                ComposerRecoveryStatus = "The original scheduled queue row exists. A separate recovery draft was preserved.";
            }
            return true;
        }
        if (observation.State != ExactQueuedOperationState.Missing)
        {
            PreserveUncertainComposerSubmission("The original scheduled queue row cannot be verified. No replacement send was created; save a private copy and review local storage.");
            return false;
        }
        if (SameScheduledMarker(composerRecoveryState, fallback))
        {
            if (scheduled.Phase == ScheduledSendPhase.QueueMayHaveCommitted &&
                composerRecoveryState!.PreparedScheduledSend!.Phase == ScheduledSendPhase.Prepared)
            {
                PreserveUncertainComposerSubmission("The queue phase is uncertain and cannot be downgraded. No retry was made; save a private copy.");
                return false;
            }
            ShowComposerRecovery(composerRecoveryState!);
            composerSubmissionPending = true;
            return true;
        }
        if (composerRecoveryState is null && publishMissingMarker && scheduled.Phase == ScheduledSendPhase.Prepared)
        {
            composerRecoveryState = await composerRecoveryService.CompareExchangeAsync(null, fallback, cancellationToken);
            composerRecoveryLoaded = true;
            ShowComposerRecovery(composerRecoveryState);
            composerSubmissionPending = true;
            return true;
        }
        PreserveUncertainComposerSubmission(scheduled.Phase == ScheduledSendPhase.QueueMayHaveCommitted
            ? "The queue phase may have committed and its row is absent. The original message is retained in memory; no retry is safe. Save a private copy."
            : "The original scheduled marker is not confirmed. Use Restore to recover that same message; no new send was created.");
        return false;
    }

    private async Task ResumePreparedScheduledSendAsync(
        string? expectedRecoveryId = null,
        long? expectedRestoreAttempt = null)
    {
        if (composerPreparingSend) return;
        composerPreparingSend = true;
        NotifyComposerSubmissionChanged();
        await composerRecoveryGate.WaitAsync();
        try
        {
            composerRecoveryState = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
            composerRecoveryLoaded = true;
            if (!await ReconcileUncertainScheduledSubmissionCoreAsync(publishMissingMarker: true, CancellationToken.None)) return;
            if ((expectedRestoreAttempt is { } attempt && attempt != Interlocked.Read(ref composerRestoreAttemptVersion)) ||
                (expectedRecoveryId is not null && composerRecoveryState is { } observed &&
                 !string.Equals(observed.RecoveryId, expectedRecoveryId, StringComparison.Ordinal)))
            {
                return;
            }
            if (composerRecoveryState is not { IsRetired: false, PreparedScheduledSend: not null } marker ||
                (expectedRecoveryId is not null && !string.Equals(marker.RecoveryId, expectedRecoveryId, StringComparison.Ordinal)))
            {
                ComposerRecoveryStatus = "No unresolved scheduled send remains. Review outgoing mail before creating another send.";
                return;
            }
            await ContinueScheduledSendCoreAsync(marker, allowQueue: true, CancellationToken.None);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        { await HoldUncertainScheduledSendCoreAsync(error.GetType().Name); }
        finally
        {
            composerPreparingSend = false;
            composerRecoveryGate.Release();
            NotifyComposerSubmissionChanged();
        }
        try { await RefreshSyncBacklogStateAsync(refreshRecovery: false); }
        catch (Exception error) when (error is not OperationCanceledException)
        { AddAudit("TAPAL", "Scheduled send display refresh held", error.GetType().Name); }
    }

    // Caller owns composerRecoveryGate. Discard is an exact cancellation request,
    // not an invitation to create a queue row so that it can be cancelled.
    private async Task DiscardScheduledSendCoreAsync(ComposerRecoverySnapshot marker)
    {
        var scheduled = marker.PreparedScheduledSend!;
        if (uncertainComposerSubmission is { PreparedScheduledSend: { Phase: ScheduledSendPhase.QueueMayHaveCommitted } } fallback &&
            SameScheduledMarker(marker, fallback) && scheduled.Phase == ScheduledSendPhase.Prepared)
        {
            HoldScheduledMarker(fallback, "Queue admission may have begun; the earlier phase cannot be treated as safe cancellation. Save a private copy.");
            return;
        }
        var observation = await localStore.ObserveExactQueuedOperationAsync(scheduled.Operation, CancellationToken.None);
        if (observation.State == ExactQueuedOperationState.Missing)
        {
            if (scheduled.Phase != ScheduledSendPhase.Prepared)
            {
                HoldScheduledMarker(marker, "An earlier queue attempt may have completed while its row is absent. Cancellation is unverified; save a private copy.");
                return;
            }
            // No compliant queue call can precede the Prepared→MayHaveCommitted
            // CAS. Exact retirement fences any concurrent Continue by revision.
            ComposerRecoverySnapshot current;
            if (composerRecoveryState is { IsRetired: false } observed && SameScheduledMarker(observed, marker))
                current = observed;
            else if (composerRecoveryState is null)
            {
                // A memory-only Prepared fallback still needs a durable CAS
                // tombstone. Otherwise a second writer could publish/advance it
                // after our absent-row read and the UI would falsely say cancelled.
                var published = await composerRecoveryService.CompareExchangeAsync(
                    null, marker, CancellationToken.None);
                var confirmed = await composerRecoveryService.ReadStateAsync(CancellationToken.None);
                if (!SameScheduledMarker(confirmed, marker, ScheduledSendPhase.Prepared) ||
                    confirmed!.Revision != published.Revision)
                    throw new InvalidOperationException("The original prepared marker could not be fenced before cancellation.");
                current = confirmed;
                composerRecoveryState = confirmed;
            }
            else
            {
                HoldScheduledMarker(marker, "Another recovery request owns storage. This scheduled send was not discarded; save a private copy.");
                return;
            }
            if (current.PreparedScheduledSend?.Phase != ScheduledSendPhase.Prepared)
            {
                HoldScheduledMarker(current, "Queue admission may have begun; cancellation is unverified. Save a private copy.");
                return;
            }
            composerRecoveryState = await composerRecoveryService.RetireAsync(current, CancellationToken.None);
            var trackingRetired = await SettlePendingSentAfterKnownCancellationAsync(marker);
            uncertainComposerSubmission = null;
            pendingComposerRecoverySnapshot = null;
            composerSubmissionPending = false;
            composerRecoveryConflict = false;
            HasComposerRecovery = false;
            ComposerRecoveryUpdatedAtUtc = null;
            IsComposerOpen = false;
            StatusText = trackingRetired ? "Prepared scheduled send cancelled before queue admission" :
                "Prepared scheduled send cancelled; reply tracking needs review";
            ComposerRecoveryStatus = trackingRetired
                ? "The original prepared scheduled send was cancelled before queue admission."
                : "The original prepared scheduled send was cancelled. Its reply-tracking request needs review.";
            OnPropertyChanged(nameof(CanExportComposerRecovery));
            return;
        }
        if (observation.State != ExactQueuedOperationState.Exact)
        {
            HoldScheduledMarker(marker, "The scheduled send row cannot be verified. Cancellation was not confirmed; save a private copy.");
            return;
        }
        if (!ScheduledSendIdentity.IsCanonicalId(scheduled.Operation.Id))
        {
            HoldScheduledMarker(marker, "This scheduled row has a legacy identity. Automatic cancellation and recovery retirement are held; save a private copy and review outgoing mail.");
            return;
        }
        if (observation.QueueStatus == "pending" &&
            scheduled.Operation.AvailableAt > undoSendClock.GetUtcNow())
        {
            var cancelled = await localStore.CancelOriginalScheduledSendAsync(
                scheduled.Operation, undoSendClock.GetUtcNow(), CancellationToken.None);
            observation = await localStore.ObserveExactQueuedOperationAsync(scheduled.Operation, CancellationToken.None);
            if (cancelled && observation.State == ExactQueuedOperationState.Exact && observation.QueueStatus == "cancelled")
            {
                await RetireConfirmedScheduledSendCoreAsync(marker, observation);
                var trackingRetired = await SettlePendingSentAfterKnownCancellationAsync(marker);
                StatusText = trackingRetired ? "Scheduled send cancelled before replay" :
                    "Scheduled send cancelled; reply tracking needs review";
                return;
            }
        }
        if (observation.State == ExactQueuedOperationState.Exact && observation.QueueStatus == "completed")
        {
            await RetireConfirmedScheduledSendCoreAsync(marker, observation);
            return;
        }
        if (observation.State == ExactQueuedOperationState.Exact && observation.QueueStatus == "cancelled")
        {
            HoldScheduledMarker(marker, "The queue row is cancelled, but this action did not prove cancellation before any send attempt. Review outgoing mail before discarding recovery.");
            return;
        }
        HoldScheduledMarker(marker, "The scheduled send may already be in progress or needs review. Cancellation was not confirmed; save a private copy.");
    }
}
