using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Conditional on the separately reviewed MailSourceNavigation owner. A
    // saved claim is data until that owner verifies the original local source,
    // publishes its exact list and opens a reader for the same four-part ID.
    private sealed record TaskSourceReturnWitness(
        LocalTaskItemViewModel View,
        LocalTaskItem Item,
        DateTimeOffset SavedAtUtc,
        string? SavedCreationOperationId,
        MailSourceLifetimeClaim Source,
        long EditorIntent,
        long EditorEpoch,
        long SaveAdmission,
        long TaskListMutation,
        string? CreationOperationId,
        ShellNavigationItem Navigation,
        CompanionRailItemViewModel Companion,
        long NavigationIntent,
        long CompanionIntent);

    private sealed record TaskSourceReturnRefusalWitness(
        LocalTaskItemViewModel View,
        LocalTaskItem Item,
        long EditorIntent,
        long EditorEpoch,
        long SaveAdmission,
        long TaskListMutation,
        ShellNavigationItem Navigation,
        CompanionRailItemViewModel Companion,
        long NavigationIntent,
        long CompanionIntent);

    private TaskCompletionSource<bool>? localTaskSourceReturnSettlement;
    private CancellationTokenSource? localTaskSourceReturnCancellation;
    private long localTaskSourceReturnRevision;
    private long localTaskListMutationRevision;
    private bool localTaskSourceReturnInFlight;

    private bool CanAdmitTaskSourceReturnActor => CanAdmitTaskSourceCaptureActor;

    private TaskSourceReturnRefusalWitness? CaptureUnverifiedTaskReturn()
    {
        if (!CanAdmitTaskSourceReturnActor || !IsTasksInspector ||
            !isLocalTaskEditorOpen || IsLocalTaskEditorDirty() ||
            localTaskSaveInFlight || localTaskSourceReturnInFlight ||
            localTaskEditorViewNeedsReview || localTaskFeedbackNotificationDebt ||
            localTaskEditorProjectionOwner != 0 ||
            selectedLocalTask is not { } view ||
            !LocalTasks.Contains(view) ||
            string.IsNullOrWhiteSpace(view.Item.SourceMessageId) ||
            LocalTaskSourceIdentity.TryGetPersistedClaim(view.Item, out _) ||
            selectedNavigationItem is not { } navigation ||
            selectedCompanionItem is not { } companion) return null;
        var witness = new TaskSourceReturnRefusalWitness(view, view.Item,
            localTaskEditorIntentRevision, localTaskEditorEpoch,
            localTaskSaveAdmissionRevision, localTaskListMutationRevision,
            navigation, companion,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        return OwnsUnverifiedTaskReturn(witness) ? witness : null;
    }

    private bool OwnsUnverifiedTaskReturn(TaskSourceReturnRefusalWitness witness) =>
        CanAdmitTaskSourceReturnActor && IsTasksInspector &&
        filesSurfaceTransitionDepth == 0 && !filesSurfaceAdmissionFaulted &&
        isLocalTaskEditorOpen && !IsLocalTaskEditorDirty() &&
        !localTaskSaveInFlight && !localTaskSourceReturnInFlight &&
        !localTaskEditorViewNeedsReview && !localTaskFeedbackNotificationDebt &&
        localTaskEditorProjectionOwner == 0 &&
        ReferenceEquals(selectedLocalTask, witness.View) &&
        ReferenceEquals(witness.View.Item, witness.Item) &&
        LocalTasks.Contains(witness.View) &&
        localTaskEditorIntentRevision == witness.EditorIntent &&
        localTaskEditorEpoch == witness.EditorEpoch &&
        localTaskSaveAdmissionRevision == witness.SaveAdmission &&
        localTaskListMutationRevision == witness.TaskListMutation &&
        ReferenceEquals(selectedNavigationItem, witness.Navigation) &&
        ReferenceEquals(selectedCompanionItem, witness.Companion) &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] ==
            witness.NavigationIntent &&
        filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] ==
            witness.CompanionIntent &&
        !LocalTaskSourceIdentity.TryGetPersistedClaim(witness.Item, out _);

    private TaskSourceReturnWitness? CaptureTaskSourceReturn()
    {
        if (!CanReturnToLocalTaskSource ||
            selectedLocalTask is not { } view ||
            selectedNavigationItem is not { } navigation ||
            selectedCompanionItem is not { } companion ||
            !LocalTaskSourceIdentity.TryGetPersistedClaim(view.Item, out var source) ||
            source is null)
            return null;
        var witness = new TaskSourceReturnWitness(view, view.Item,
            view.Item.UpdatedAtUtc, view.Item.CreationOperationId, source,
            localTaskEditorIntentRevision, localTaskEditorEpoch,
            localTaskSaveAdmissionRevision, localTaskListMutationRevision,
            localTaskEditorCreationOperationId,
            navigation, companion,
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem],
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem]);
        return OwnsTaskSourceReturnOrigin(witness, operationRevision: null)
            ? witness : null;
    }

    // This data witness is deliberately actor-neutral. OpenMailWorkspace
    // changes the Files pane as part of a successful handoff, but must not
    // authorize a different Task selection, edit, Save, or source claim.
    private bool TaskSourceReturnClaimsUnchanged(TaskSourceReturnWitness witness,
        long operationRevision) =>
        !Volatile.Read(ref disposed) && !Volatile.Read(ref startupShutdownRequested) &&
        !Volatile.Read(ref localTaskSourceCaptureClosed) &&
        operationRevision == Interlocked.Read(ref localTaskSourceReturnRevision) &&
        Interlocked.Read(ref localTaskEditorIntentRevision) == witness.EditorIntent &&
        Interlocked.Read(ref localTaskEditorEpoch) == witness.EditorEpoch &&
        Interlocked.Read(ref localTaskSaveAdmissionRevision) == witness.SaveAdmission &&
        Interlocked.Read(ref localTaskListMutationRevision) == witness.TaskListMutation &&
        !Volatile.Read(ref localTaskSaveInFlight) &&
        !Volatile.Read(ref localTaskEditorViewNeedsReview) &&
        !Volatile.Read(ref localTaskFeedbackNotificationDebt) &&
        Volatile.Read(ref localTaskEditorProjectionOwner) == 0 &&
        ReferenceEquals(Volatile.Read(ref selectedLocalTask), witness.View) &&
        ReferenceEquals(witness.View.Item, witness.Item) &&
        witness.View.Item.UpdatedAtUtc == witness.SavedAtUtc &&
        string.Equals(witness.View.Item.CreationOperationId,
            witness.SavedCreationOperationId, StringComparison.Ordinal) &&
        string.Equals(Volatile.Read(ref localTaskEditorCreationOperationId),
            witness.CreationOperationId, StringComparison.Ordinal) &&
        Volatile.Read(ref isLocalTaskEditorOpen) &&
        string.Equals(Volatile.Read(ref localTaskEditorSourceAccountId),
            witness.Source.AccountId, StringComparison.Ordinal) &&
        string.Equals(Volatile.Read(ref localTaskEditorSourceAccountIncarnationId),
            witness.Source.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(Volatile.Read(ref localTaskEditorSourceMessageId),
            witness.Source.MessageId, StringComparison.Ordinal) &&
        string.Equals(Volatile.Read(ref localTaskEditorSourceMessageLocalIncarnationToken),
            witness.Source.MessageLocalIncarnationToken, StringComparison.Ordinal) &&
        string.Equals(witness.Item.Id, witness.View.Id, StringComparison.Ordinal) &&
        string.Equals(witness.Item.SourceAccountId, witness.Source.AccountId,
            StringComparison.Ordinal) &&
        string.Equals(witness.Item.SourceAccountIncarnationId,
            witness.Source.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(witness.Item.SourceMessageId, witness.Source.MessageId,
            StringComparison.Ordinal) &&
        string.Equals(witness.Item.SourceMessageLocalIncarnationToken,
            witness.Source.MessageLocalIncarnationToken, StringComparison.Ordinal);

    // Strict origin admission is used only before the intentional Mail pane
    // handoff. A -> B -> A pane changes still advance the existing slot tickets.
    private bool OwnsTaskSourceReturnOrigin(TaskSourceReturnWitness witness,
        long? operationRevision)
    {
        if (!CanAdmitTaskSourceReturnActor ||
            !IsTasksInspector || !isLocalTaskEditorOpen ||
            filesSurfaceTransitionDepth != 0 || filesSurfaceAdmissionFaulted ||
            !ReferenceEquals(selectedNavigationItem, witness.Navigation) ||
            !ReferenceEquals(selectedCompanionItem, witness.Companion) ||
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedNavigationItem] !=
                witness.NavigationIntent ||
            filesSurfacePropertyIntents[(int)FilesSurfaceProperty.SelectedCompanionItem] !=
                witness.CompanionIntent ||
            IsLocalTaskEditorDirty()) return false;
        return operationRevision is null
            ? localTaskEditorIntentRevision == witness.EditorIntent &&
              localTaskEditorEpoch == witness.EditorEpoch &&
              localTaskSaveAdmissionRevision == witness.SaveAdmission &&
              localTaskListMutationRevision == witness.TaskListMutation &&
              !localTaskSaveInFlight && !localTaskEditorViewNeedsReview &&
              !localTaskFeedbackNotificationDebt &&
              ReferenceEquals(selectedLocalTask, witness.View)
            : TaskSourceReturnClaimsUnchanged(witness, operationRevision.Value);
    }

    private bool TryBeginTaskSourceReturn(out long revision,
        out TaskCompletionSource<bool>? settlement, out CancellationToken token)
    {
        revision = 0;
        settlement = null;
        token = default;
        if (!CanAdmitTaskSourceReturnActor) return false;
        lock (localTaskSourceCaptureGate)
        {
            if (localTaskSourceCaptureClosed || localTaskSourceReturnInFlight ||
                localTaskSaveInFlight || localTaskSourceCaptureSettlement is not null ||
                !EnsureLocalTaskActorHandoff()) return false;
            try
            {
                localTaskSourceReturnCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(startupLifetimeCancellation.Token);
            }
            catch (ObjectDisposedException)
            { return false; }
            token = localTaskSourceReturnCancellation.Token;
            revision = checked(++localTaskSourceReturnRevision);
            localTaskSourceReturnInFlight = true;
            settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);
            localTaskSourceReturnSettlement = settlement;
            localTaskEditorOperationJoin = localTaskEditorOperationJoin.IsCompleted
                ? settlement.Task : Task.WhenAll(localTaskEditorOperationJoin, settlement.Task);
            return true;
        }
    }

    private static bool MatchesSavedTaskReturnWitness(LocalTaskItem? persisted,
        TaskSourceReturnWitness witness) =>
        persisted is not null &&
        string.Equals(persisted.Id, witness.Item.Id, StringComparison.Ordinal) &&
        persisted.UpdatedAtUtc == witness.SavedAtUtc &&
        string.Equals(persisted.CreationOperationId,
            witness.SavedCreationOperationId, StringComparison.Ordinal) &&
        string.Equals(persisted.SourceAccountId, witness.Source.AccountId,
            StringComparison.Ordinal) &&
        string.Equals(persisted.SourceAccountIncarnationId,
            witness.Source.AccountIncarnationId, StringComparison.Ordinal) &&
        string.Equals(persisted.SourceMessageId, witness.Source.MessageId,
            StringComparison.Ordinal) &&
        string.Equals(persisted.SourceMessageLocalIncarnationToken,
            witness.Source.MessageLocalIncarnationToken, StringComparison.Ordinal);

    private async Task RunTaskSourceReturnAsync()
    {
        var witness = CaptureTaskSourceReturn();
        if (witness is null)
        {
            if (CaptureUnverifiedTaskReturn() is { } refusal)
                _ = SetLocalTaskFeedback(
                    "This older task link has no verified local source identity. Open the original mail and create a new linked task if needed.",
                    () => OwnsUnverifiedTaskReturn(refusal));
            return;
        }
        if (!TryBeginTaskSourceReturn(out var revision, out var settlement,
                out var cancellationToken)) return;
        try
        {
            // The actor notification may reenter a newer Task or pane choice.
            // Admission was registered before it; never use a later selection.
            try { OnPropertyChanged(nameof(CanReturnToLocalTaskSource)); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                if (OwnsTaskSourceReturnOrigin(witness, revision))
                    Volatile.Write(ref localTaskEditorViewNeedsReview, true);
                return;
            }
            bool ClaimsUnchanged() =>
                TaskSourceReturnClaimsUnchanged(witness, revision);
            bool OwnsOrigin() => OwnsTaskSourceReturnOrigin(witness, revision);
            if (!OwnsOrigin()) return;

            LocalTaskItem? persisted;
            try
            {
                persisted = await localTaskStore.GetAsync(witness.Item.Id,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (OwnsOrigin())
                        _ = SetLocalTaskFeedback(
                            "The saved task could not be confirmed. Refresh Tasks before returning to its source.",
                            OwnsOrigin);
                });
                return;
            }
            if (!ClaimsUnchanged()) return;
            if (!MatchesSavedTaskReturnWitness(persisted, witness))
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (OwnsOrigin())
                        _ = SetLocalTaskFeedback(
                            "This saved task changed locally. Refresh Tasks before returning to its source.",
                            OwnsOrigin);
                });
                return;
            }

            // A bound headless actor has no SynchronizationContext after the
            // store await. Start the shared navigation inside a confirmed
            // actor turn, then join its producer outside that turn.
            Task<SourceMailNavigationCompletion>? navigation = null;
            var admitted = await PublishTaskSourceCaptureAsync(() =>
            {
                if (OwnsOrigin() && ClaimsUnchanged())
                    navigation = NavigateToVerifiedMailSourceAsync(witness.Source,
                        OwnsOrigin, ClaimsUnchanged, cancellationToken);
            });
            if (navigation is null) return;
            SourceMailNavigationCompletion completion;
            try
            {
                completion = await navigation;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { return; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                _ = await PublishTaskSourceCaptureAsync(() =>
                {
                    if (OwnsOrigin())
                        _ = SetLocalTaskFeedback(
                            "The original local email could not be confirmed. The task is unchanged.",
                            OwnsOrigin);
                });
                return;
            }
            if (!admitted) return;
            if (completion.Kind == SourceMailNavigationKind.Superseded) return;
            _ = await PublishTaskSourceCaptureAsync(() =>
            {
                if (!ClaimsUnchanged()) return;
                if (completion.Kind != SourceMailNavigationKind.Verified)
                {
                    if (OwnsOrigin())
                        _ = SetLocalTaskFeedback(
                            "The original local email could not be confirmed. The task is unchanged.",
                            OwnsOrigin);
                    return;
                }
                if (!OwnsSourceMailNavigationCompletion(completion)) return;
                // The route has already opened the exact source reader. Audit
                // that actual result, using the captured Task ID only.
                AddAudit("User", "Verified task source email opened", witness.Item.Id);
                if (!ClaimsUnchanged() ||
                    !OwnsSourceMailNavigationCompletion(completion)) return;
                var statusBefore = Interlocked.Read(ref forwardStatusAssignmentVersion);
                if (statusBefore == Interlocked.Read(ref forwardStatusAssignmentVersion) &&
                    ClaimsUnchanged() && OwnsSourceMailNavigationCompletion(completion))
                    SetStatusText("Opened verified task source email",
                        assignment => assignment == statusBefore + 1 &&
                            ClaimsUnchanged() &&
                            OwnsSourceMailNavigationCompletion(completion));
            });
        }
        finally
        {
            CancellationTokenSource? retired = null;
            lock (localTaskSourceCaptureGate)
            {
                if (ReferenceEquals(localTaskSourceReturnSettlement, settlement))
                {
                    localTaskSourceReturnSettlement = null;
                    retired = localTaskSourceReturnCancellation;
                    localTaskSourceReturnCancellation = null;
                    localTaskSourceReturnInFlight = false;
                }
            }
            try
            {
                try { retired?.Dispose(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The owner has already retired this cancellation source. */ }
                try
                {
                    _ = await PublishTaskSourceCaptureAsync(() =>
                        OnPropertyChanged(nameof(CanReturnToLocalTaskSource)));
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { /* The computed gate remains authoritative. */ }
            }
            finally { settlement?.TrySetResult(true); }
        }
    }
}
