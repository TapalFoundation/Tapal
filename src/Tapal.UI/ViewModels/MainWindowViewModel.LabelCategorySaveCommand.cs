using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool labelCategorySaveOutcomeNotificationHeld;
    private long labelCategorySaveOutcomeAnnouncedRevision;
    private readonly AsyncLocal<int> labelCategorySaveOutcomeNotificationOrigin = new();

    private void NotifyLabelCategorySaveOutcomeChanged()
    {
        var prior = labelCategorySaveOutcomeNotificationOrigin.Value;
        labelCategorySaveOutcomeNotificationOrigin.Value = checked(prior + 1);
        try { OnPropertyChanged(nameof(LabelCategorySaveOutcomeStatus)); }
        finally { labelCategorySaveOutcomeNotificationOrigin.Value = prior; }
    }

    public string LabelCategorySaveOutcomeStatus
    {
        get
        {
            var observation = LastLabelCategorySaveEffectObservation;
            if (observation is null)
                return "No local label save has been observed in this session.";
            var original = $"{observation.LabelName} for {observation.AccountName}";
            var result = observation.WriteObservation switch
            {
                LabelCategorySaveWriteObservation.Acknowledged when observation.ViewConfirmed =>
                    $"Local save acknowledged for {original}; its original account snapshot and matching label view were verified at readback.",
                LabelCategorySaveWriteObservation.Acknowledged =>
                    $"Local save acknowledged for {original}, but its current label view was not confirmed. " +
                    "Select that original account and refresh its mailbox before editing or saving again.",
                LabelCategorySaveWriteObservation.Unconfirmed =>
                    $"The local save outcome for {original} is unconfirmed. Review the original account's labels " +
                    "before trying another save; this review never repeats the write.",
                _ when observation.StoreDisposition ==
                    OriginalAccountLabelSaveDisposition.HeldOriginalChanged =>
                    $"No local write started for {original}: the original account lifetime changed. " +
                    "Select and review the account before a new Save.",
                _ when observation.StoreDisposition ==
                    OriginalAccountLabelSaveDisposition.HeldIdentityConflict =>
                    $"No local write started for {original}: its label identity or name conflicts with an existing label. " +
                    "Review and select the intended label before a new Save.",
                _ when observation.StoreDisposition ==
                    OriginalAccountLabelSaveDisposition.HeldUnsupported =>
                    $"No local write started for {original}: this local store cannot verify the original account lifetime.",
                _ => $"No local write was acknowledged for {original}. " +
                    "Review the original account and editor before a new Save."
            };
            if (observation.FailureType is not null)
                result += " A local follow-up or cleanup step needs review; the write result above remains the retained fact.";
            return result + (observation.WriteObservation ==
                LabelCategorySaveWriteObservation.Unconfirmed
                ? " This uncertain original write remains held for this session; acknowledgment cannot authorize a retry."
                : " Acknowledge this result after review to enable another Save.");
        }
    }

    private bool OwnsLabelCategorySaveEditor(LabelCategorySaveOperationLease operation)
    {
        lock (labelCategorySaveOperationGate)
        {
            if (disposed || startupShutdownRequested || labelCategorySaveAdmissionClosed ||
                !ReferenceEquals(activeLabelCategorySaveOperation, operation) ||
                statusPresentationActor is not { IsCurrentActor: true } ||
                Interlocked.Read(ref labelCategoryManagerUserIntentRevision) !=
                    operation.UserIntentRevision ||
                selectedAccountSetterRevision != operation.SelectedAccountSetterRevision ||
                Volatile.Read(ref selectedAccountSelectionIntentRevision) !=
                    operation.SelectedAccountSelectionIntentRevision ||
                mailViewGeneration != operation.ViewGeneration ||
                mailWorkspaceSession.LoadGeneration != operation.LoadGeneration ||
                !ReferenceEquals(SelectedAccount, operation.SelectedAccount) ||
                !string.Equals(SelectedAccount?.Id, operation.AccountId, StringComparison.Ordinal) ||
                !string.Equals(SelectedAccount?.AccountIncarnationId,
                    operation.AccountIncarnationId, StringComparison.Ordinal)) return false;
            try
            {
                return Accounts.Count(node => !node.IsUnified &&
                    string.Equals(node.Id, operation.AccountId, StringComparison.Ordinal)) == 1 &&
                    Accounts.Any(node => ReferenceEquals(node, operation.SelectedAccount));
            }
            catch (InvalidOperationException) { return false; }
        }
    }

    private async Task<bool> SubmitLabelCategorySaveActorStepAsync(Action action)
    {
        ActorResultPublicationHandoff? handoff;
        lock (labelCategorySaveOperationGate) handoff = labelCategorySaveResultHandoff;
        if (handoff is null) return false;
        try
        {
            var submission = handoff.TrySubmit(action);
            if (submission.Admission != StatusActorAdmission.Accepted ||
                submission.Receipt is null) return false;
            return await submission.Receipt.Settlement.ConfigureAwait(false) ==
                StatusActorTurnOutcome.Completed;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void PublishLabelCategorySaveOutcomeOnActor(
        LabelCategorySaveOperationLease operation, long observationRevision,
        long headlineVersion)
    {
        if (disposed || statusPresentationActor is not { IsCurrentActor: true }) return;
        var observation = LastLabelCategorySaveEffectObservation;
        if (observation is null || observation.OperationId != operation.Id ||
            observation.ObservationRevision != observationRevision) return;
        lock (labelCategorySaveOperationGate) labelCategorySaveOutcomeNotificationHeld = true;
        NotifyLabelCategorySaveOutcomeChanged();
        if (disposed || statusPresentationActor is not { IsCurrentActor: true } ||
            LastLabelCategorySaveEffectObservation?.ObservationRevision != observationRevision)
            return;
        lock (labelCategorySaveOperationGate)
        {
            if (labelCategorySaveEffectObservation?.ObservationRevision != observationRevision) return;
            labelCategorySaveOutcomeAnnouncedRevision = observationRevision;
            labelCategorySaveOutcomeNotificationHeld = false;
        }
        if (!OwnsLabelCategorySaveEditor(operation)) return;
        if (Interlocked.Read(ref forwardStatusAssignmentVersion) == headlineVersion)
            _ = SetStatusText(observation.EffectAcknowledged
                    ? observation.ViewConfirmed
                        ? $"Saved label/category: {operation.LabelName}"
                        : "Label saved; refresh its original account view"
                    : "Label save needs original-account review",
                proposed => proposed == headlineVersion + 1 &&
                    OwnsLabelCategorySaveEditor(operation));
    }

    [RelayCommand]
    private void RefreshLabelCategorySaveOutcome()
    {
        if (disposed || labelCategorySaveOutcomeNotificationOrigin.Value != 0 ||
            statusPresentationActor is not { IsCurrentActor: true }) return;
        var observation = LastLabelCategorySaveEffectObservation;
        // This is a read-only replay of the retained original observation.
        // It never calls Upsert or borrows the current editor as saved proof.
        lock (labelCategorySaveOperationGate)
            if (!labelCategorySaveOutcomeNotificationHeld &&
                labelCategorySaveOutcomeAnnouncedRevision ==
                    (observation?.ObservationRevision ?? 0))
                return;
        try
        {
            NotifyLabelCategorySaveOutcomeChanged();
            lock (labelCategorySaveOperationGate)
                if (ReferenceEquals(labelCategorySaveEffectObservation, observation))
                {
                    labelCategorySaveOutcomeAnnouncedRevision =
                        observation?.ObservationRevision ?? 0;
                    labelCategorySaveOutcomeNotificationHeld = false;
                }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (labelCategorySaveOperationGate) labelCategorySaveOutcomeNotificationHeld = true;
        }
    }

    [RelayCommand]
    private void AcknowledgeLabelCategorySaveOutcome()
    {
        if (disposed || labelCategorySaveOutcomeNotificationOrigin.Value != 0 ||
            statusPresentationActor is not { IsCurrentActor: true }) return;
        lock (labelCategorySaveOperationGate)
        {
            if (labelCategorySaveAdmissionClosed ||
                activeLabelCategorySaveOperation is not null ||
                labelCategorySaveEffectObservation is null ||
                labelCategorySaveOutcomeNotificationHeld ||
                labelCategorySaveOutcomeAnnouncedRevision !=
                    labelCategorySaveEffectObservation.ObservationRevision ||
                labelCategorySaveEffectObservation.WriteObservation ==
                    LabelCategorySaveWriteObservation.Unconfirmed) return;
            // Releasing this one slot is an independent user review gesture.
            // It changes no saved label and never repeats an uncertain write.
            labelCategorySaveEffectObservation = null;
            labelCategorySaveOutcomeNotificationHeld = true;
        }
        try { RefreshLabelCategorySaveOutcome(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (labelCategorySaveOperationGate) labelCategorySaveOutcomeNotificationHeld = true;
        }
    }

    private async Task SaveLabelCategoryOwnedAsync()
    {
        // No producer or observable state is touched for an off-actor or
        // unbound entry. The command is an actor-owned local effect.
        if (disposed || labelCategorySaveOutcomeNotificationOrigin.Value != 0 ||
            statusPresentationActor is not { IsCurrentActor: true } ||
            SelectedAccount is not { IsUnified: false } account ||
            !CanSaveCurrentLabelDraft()) return;
        var accountSetter = selectedAccountSetterRevision;
        var accountSelectionIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var originalViewGeneration = mailViewGeneration;
        var originalLoadGeneration = mailWorkspaceSession.LoadGeneration;
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        var editorIntent = Interlocked.Read(ref labelCategoryManagerUserIntentRevision);
        var originalDraftRevision = CaptureCurrentLabelDraftRevision();
        var targetRevision = Volatile.Read(ref labelCategoryTargetsRevision);
        var originalSelection = SelectedManagedLabelCategory;
        var rawName = LabelCategoryName;
        var rawColor = LabelCategoryColor;
        var rawProviderPath = LabelCategoryProviderPath;
        var incarnation = account.AccountIncarnationId;
        if (incarnation is null || !Guid.TryParseExact(incarnation, "N", out var parsed) ||
            parsed == Guid.Empty || parsed.ToString("N") != incarnation ||
            string.IsNullOrWhiteSpace(rawName) || rawName.Length > 256 ||
            rawColor.Length > 32 || rawProviderPath.Length > 2048 ||
            account.Id.Length > 512 ||
            Accounts.Count(node => !node.IsUnified &&
                string.Equals(node.Id, account.Id, StringComparison.Ordinal)) != 1 ||
            (originalSelection is not null &&
                (!string.Equals(originalSelection.AccountId, account.Id, StringComparison.Ordinal) ||
                 LabelTargets.Count(row => ReferenceEquals(row, originalSelection)) != 1 ||
                 LabelTargets.Count(row =>
                     string.Equals(row.AccountId, account.Id, StringComparison.Ordinal) &&
                     string.Equals(row.Id, originalSelection.Id, StringComparison.Ordinal)) != 1)))
        {
            LabelCategoryManagerStatus = "Select one original account and enter bounded label fields before saving.";
            return;
        }
        var name = rawName.Trim();
        var providerPath = string.IsNullOrWhiteSpace(rawProviderPath) ? null : rawProviderPath.Trim();
        var matches = LabelTargets.Where(target =>
            string.Equals(target.AccountId, account.Id, StringComparison.Ordinal) &&
            string.Equals(target.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if ((originalSelection is null && matches.Length != 0) ||
            targetRevision != Volatile.Read(ref labelCategoryTargetsRevision) ||
            selectedAccountSetterRevision != accountSetter ||
            Volatile.Read(ref selectedAccountSelectionIntentRevision) != accountSelectionIntent ||
            mailViewGeneration != originalViewGeneration ||
            mailWorkspaceSession.LoadGeneration != originalLoadGeneration ||
            editorIntent != Interlocked.Read(ref labelCategoryManagerUserIntentRevision) ||
            !ReferenceEquals(SelectedAccount, account))
        {
            if (originalSelection is null && matches.Length != 0)
                LabelCategoryManagerStatus =
                    "Select the existing matching label before updating it; no local write started.";
            return;
        }
        var id = originalSelection?.Id ?? CreateLocalLabelCategoryId(account.Id, name);
        var updatedExisting = originalSelection is not null;
        if (id.Length > 512) return;
        var label = new MailLabel(id, account.Id, name,
            NormalizeLabelCategoryColor(rawColor), providerPath);
        var operation = TryBeginLabelCategorySaveOperation(label, incarnation, account.Name);
        if (operation is null)
        {
            LabelCategoryManagerStatus = LastLabelCategorySaveEffectObservation is null
                ? labelCategorySaveOutcomeNotificationHeld
                    ? "The previous save review state is not fully visible. Refresh Save Result before another Save."
                    : "A local label save is still running; wait for its original result."
                : "Review the prior local save result before another Save. An uncertain write remains held.";
            return;
        }
        using (operation)
        {
            // The lease is registered before the first callback or await.
            if (operation.SelectedAccountSelectionIntentRevision != accountSelectionIntent ||
                operation.ViewGeneration != originalViewGeneration ||
                operation.LoadGeneration != originalLoadGeneration ||
                !OwnsLabelCategorySaveEditor(operation)) return;
            OriginalAccountLabelSaveResult? storeResult = null;
            LabelCategorySaveWriteObservation writeObservation;
            string? faultType = null;
            try
            {
                storeResult = await localStore.UpsertLabelForOriginalAccountAsync(
                    label, incarnation, operation.Token).ConfigureAwait(false);
                writeObservation = storeResult is { Disposition:
                    OriginalAccountLabelSaveDisposition.Acknowledged } result &&
                    string.Equals(result.AccountId, operation.AccountId, StringComparison.Ordinal) &&
                    string.Equals(result.AccountIncarnationId,
                        operation.AccountIncarnationId, StringComparison.Ordinal) &&
                    string.Equals(result.LabelId, operation.LabelId, StringComparison.Ordinal)
                    ? LabelCategorySaveWriteObservation.Acknowledged
                    : storeResult?.Disposition is
                        OriginalAccountLabelSaveDisposition.HeldOriginalChanged or
                        OriginalAccountLabelSaveDisposition.HeldIdentityConflict or
                        OriginalAccountLabelSaveDisposition.HeldInvalidInput or
                        OriginalAccountLabelSaveDisposition.HeldUnsupported
                        ? LabelCategorySaveWriteObservation.HeldBeforeWrite
                        : LabelCategorySaveWriteObservation.Unconfirmed;
                faultType = storeResult?.CleanupFaultType;
                if (storeResult is not null && (storeResult.AccountId != operation.AccountId ||
                    storeResult.AccountIncarnationId != operation.AccountIncarnationId ||
                    storeResult.LabelId != operation.LabelId))
                    writeObservation = LabelCategorySaveWriteObservation.Unconfirmed;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                writeObservation = LabelCategorySaveWriteObservation.Unconfirmed;
                faultType = error.GetType().Name;
            }
            var observed = ObserveLabelCategorySaveEffect(operation, writeObservation,
                storeResult?.Disposition, viewConfirmed: false, failureType: faultType);
            if (observed is null) return;
            if (writeObservation == LabelCategorySaveWriteObservation.Acknowledged)
            {
                // The historical refresh owns its own admission and producer;
                // a later view failure cannot retract the acknowledged write.
                try { QueueHistoricalMailOwnershipAfterLocalChange(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { faultType ??= error.GetType().Name; }
                if (faultType is not null)
                    observed = ObserveLabelCategorySaveEffect(operation, writeObservation,
                        storeResult?.Disposition, viewConfirmed: false,
                        failureType: faultType);
            }
            Task<bool>? reload = null;
            if (writeObservation == LabelCategorySaveWriteObservation.Acknowledged)
                _ = await SubmitLabelCategorySaveActorStepAsync(() =>
                {
                    if (OwnsLabelCategorySaveEditor(operation))
                    {
                        // Audit the admitted original write once. An audit
                        // callback cannot license a later stale view read.
                        try { AddAudit("User", updatedExisting
                            ? "Label/category updated" : "Label/category created",
                            $"One local label/category for {operation.AccountName}"); }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        { faultType ??= error.GetType().Name; }
                        if (OwnsLabelCategorySaveEditor(operation))
                            reload = LoadFoldersAndMessagesAsync(operation.Token,
                                foldersOnly: true);
                    }
                }).ConfigureAwait(false);
            var refreshed = false;
            if (reload is not null)
                try { refreshed = await reload.ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { faultType ??= error.GetType().Name; }
            var originalSnapshotVerified = false;
            if (refreshed && writeObservation == LabelCategorySaveWriteObservation.Acknowledged)
                try
                {
                    var readback = await localStore.ObserveLabelForOriginalAccountAsync(
                        label, incarnation, operation.Token).ConfigureAwait(false);
                    originalSnapshotVerified = readback is
                        { Disposition: OriginalAccountLabelViewDisposition.VerifiedOriginalSnapshot } &&
                        string.Equals(readback.AccountId, operation.AccountId, StringComparison.Ordinal) &&
                        string.Equals(readback.AccountIncarnationId,
                            operation.AccountIncarnationId, StringComparison.Ordinal) &&
                        string.Equals(readback.LabelId, operation.LabelId, StringComparison.Ordinal);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { faultType ??= error.GetType().Name; }
            // The final actor turn is owned and joined even when the refresh
            // returned false. Its result is an exact view observation, not a
            // second local write or a substitution by account/label ID alone.
            _ = await SubmitLabelCategorySaveActorStepAsync(() =>
            {
                if (writeObservation == LabelCategorySaveWriteObservation.Acknowledged &&
                    refreshed && originalSnapshotVerified &&
                    OwnsLabelCategorySaveEditor(operation))
                {
                    var savedRows = LabelTargets.Where(target =>
                        string.Equals(target.AccountId, operation.AccountId, StringComparison.Ordinal) &&
                        string.Equals(target.Id, operation.LabelId, StringComparison.Ordinal))
                        .Take(2).ToArray();
                    if (savedRows.Length == 1 &&
                        TryProjectManagedLabelCategoryForSave(operation, savedRows[0]))
                    {
                        observed = ObserveLabelCategorySaveEffect(operation,
                            writeObservation, storeResult?.Disposition,
                            viewConfirmed: true, failureType: faultType);
                        MarkOriginalLabelDraftSavedIfUnchanged(operation, originalDraftRevision);
                    }
                }
                if (observed is not null)
                    PublishLabelCategorySaveOutcomeOnActor(operation,
                        observed.ObservationRevision, headlineVersion);
            }).ConfigureAwait(false);
        }
    }
}
