using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private readonly object labelDraftGate = new();
    private Dictionary<(string AccountId, string Incarnation), LabelCategoryDraftValue> labelDrafts = new();
    private sealed record PendingLabelDraftReset(LabelCategoryDraftValue Original, long RemovalRevision);
    private readonly Dictionary<(string AccountId, string Incarnation), PendingLabelDraftReset>
        labelDraftPendingResets = new();
    private (string AccountId, string Incarnation)? currentLabelDraftKey;
    private LabelCategoryDraftStore? labelDraftStore;
    private ActorResultPublicationHandoff? labelDraftHandoff;
    private LabelCategoryDraftValue[]? labelDraftPendingLoad;
    private Task labelDraftLoadTask = Task.CompletedTask;
    private Task labelDraftWriteTail = Task.CompletedTask;
    private TaskCompletionSource<bool>? labelDraftWriteWake;
    private LabelCategoryDraftValue[]? labelDraftPendingWrite;
    private long labelDraftPendingWriteRevision;
    private bool labelDraftWriterActive;
    private long labelDraftRevision;
    private long labelDraftPresentationRevision;
    private long labelDraftPersistedRevision;
    private bool labelDraftLoaded;
    private bool labelDraftClosed;
    private bool labelDraftNotificationHeld;
    private bool labelDraftInputHeld;
    private int labelDraftEditorFieldDebt;
    private int labelDraftPublicationDepth;
    private readonly AsyncLocal<int> labelDraftNotificationOrigin = new();
    private LabelCategoryDraftValue? selectedLabelDraftReview;
    private long selectedLabelDraftReviewIntent;
    private bool selectedLabelDraftReviewDebt;

    // A private-document acknowledgment belongs to a snapshot revision. It
    // cannot be inferred from the local label Save effect or a current row.
    internal sealed record LabelDraftPersistenceReceipt(long Revision, bool Persisted, string? FailureType);
    private LabelDraftPersistenceReceipt? labelDraftPersistenceReceipt;
    internal sealed record LabelDraftLoadReceipt(bool Loaded, string? FailureType);
    private LabelDraftLoadReceipt? labelDraftLoadReceipt;

    private void InitializeLabelCategoryDraftOwnership(
        StatusPresentationActorBinding? actor, StatusPresentationHeadlessActor? host)
    {
        if (actor is { IsHeadless: false, IsCurrentActor: true })
            labelDraftHandoff = ActorResultPublicationHandoff.ForCurrentLiveActor(actor);
        else if (actor is { IsHeadless: true } && host is not null)
            labelDraftHandoff = ActorResultPublicationHandoff.ForHeadlessHost(host);
    }

    public IReadOnlyList<LabelCategoryDraftValue> LabelCategoryDraftReviewItems
    {
        get
        {
            lock (labelDraftGate)
                return labelDrafts.Values.Concat(labelDraftPendingResets.Values.Select(x => x.Original))
                    .OrderBy(x => x.AccountName, StringComparer.Ordinal)
                    .ThenBy(x => x.AccountId, StringComparer.Ordinal)
                    .ThenBy(x => x.AccountIncarnationId, StringComparer.Ordinal).ToArray();
        }
    }

    public LabelCategoryDraftValue? SelectedLabelCategoryDraftReview
    {
        get => selectedLabelDraftReview;
        set
        {
            if (statusPresentationActor is not { IsCurrentActor: true } ||
                Volatile.Read(ref disposed) ||
                Volatile.Read(ref labelDraftClosed) ||
                Volatile.Read(ref labelCategorySaveAdmissionClosed)) return;
            var intent = checked(++selectedLabelDraftReviewIntent);
            var original = selectedLabelDraftReview;
            if (ReferenceEquals(original, value))
            {
                ReplaySelectedLabelDraftReview(intent);
                return;
            }
            OnPropertyChanging(nameof(SelectedLabelCategoryDraftReview));
            lock (labelCategorySaveOperationGate)
            {
                if (intent != selectedLabelDraftReviewIntent ||
                    !ReferenceEquals(selectedLabelDraftReview, original) ||
                    Volatile.Read(ref disposed) ||
                    Volatile.Read(ref labelDraftClosed) ||
                    labelCategorySaveAdmissionClosed) return;
                selectedLabelDraftReview = value;
                selectedLabelDraftReviewDebt = true;
            }
            ReplaySelectedLabelDraftReview(intent);
        }
    }

    private void ReplaySelectedLabelDraftReview(long intent)
    {
        if (!selectedLabelDraftReviewDebt ||
            statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) ||
            Volatile.Read(ref labelDraftClosed) ||
            Volatile.Read(ref labelCategorySaveAdmissionClosed)) return;
        var value = selectedLabelDraftReview;
        try
        {
            if (intent != selectedLabelDraftReviewIntent) return;
            OnPropertyChanged(nameof(SelectedLabelCategoryDraftReview));
            if (intent != selectedLabelDraftReviewIntent ||
                !ReferenceEquals(value, selectedLabelDraftReview) ||
                Volatile.Read(ref labelDraftClosed) ||
                Volatile.Read(ref labelCategorySaveAdmissionClosed)) return;
            OnPropertyChanged(nameof(LabelCategoryDraftReviewStatus));
            if (intent == selectedLabelDraftReviewIntent &&
                ReferenceEquals(value, selectedLabelDraftReview) &&
                !Volatile.Read(ref disposed) &&
                !Volatile.Read(ref labelDraftClosed) &&
                !Volatile.Read(ref labelCategorySaveAdmissionClosed))
                selectedLabelDraftReviewDebt = false;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { lock (labelDraftGate) labelDraftNotificationHeld = true; }
    }

    public string LabelCategoryDraftReviewStatus
    {
        get
        {
            var selected = selectedLabelDraftReview;
            if (selected is null) return "Choose an original account draft to review or reset.";
            lock (labelDraftGate)
            {
                var key = (selected.AccountId, selected.AccountIncarnationId);
                var pending = labelDraftPendingResets.TryGetValue(key, out var removal)
                    ? removal : null;
                LabelCategoryDraftValue? current = labelDrafts.TryGetValue(key, out var active)
                    ? active : pending?.Original;
                if (current is null || current.Revision != selected.Revision)
                    return "That draft changed. Refresh drafts before reviewing or resetting it.";
                var sameIdAccounts = Accounts.Where(node => !node.IsUnified &&
                    string.Equals(node.Id, current.AccountId, StringComparison.Ordinal))
                    .Take(2).ToArray();
                var connectionCopy = sameIdAccounts.Length switch
                {
                    1 when string.Equals(sameIdAccounts[0].AccountIncarnationId,
                        current.AccountIncarnationId, StringComparison.Ordinal) =>
                        ReferenceEquals(SelectedAccount, sameIdAccounts[0])
                            ? "Current account connection is selected. "
                            : "Current account connection; select it to edit this draft. ",
                    0 => "Earlier account connection; the account is no longer available. ",
                    1 => "Earlier account connection; a replacement cannot claim this draft. ",
                    _ => "Account connection is ambiguous; Save remains held. "
                };
                return $"{current.AccountName}: " +
                    $"{current.Name} ({current.Color}), provider path " +
                    $"{(string.IsNullOrWhiteSpace(current.ProviderPath) ? "none" : current.ProviderPath)}. " +
                    connectionCopy +
                    (pending is not null
                        ? "Reset requested; original text is retained until private deletion is confirmed. "
                        : current.Dirty ? "Unsaved editor text retained. " : "No unsaved editor text. ") +
                    (pending is not null
                        ? "Current private-file state is unconfirmed until reset storage succeeds."
                        : labelDraftPersistedRevision >= current.Revision
                            ? "Private draft stored."
                            : "Private draft storage is pending or held; do not assume restart recovery.");
            }
        }
    }

    public string LabelCategoryDraftStatus
    {
        get
        {
            lock (labelDraftGate)
            {
                if (!labelDraftLoaded)
                    return labelDraftLoadReceipt is not { Loaded: false }
                        ? "Private label drafts are loading; editor changes are held."
                        : "Private label drafts could not be read. The editor is held; review private storage before editing.";
                if (labelDraftInputHeld)
                    return "Label draft input exceeded its bounded field limit. Correct the field before Save; use Refresh Drafts to review storage.";
                if (currentLabelDraftKey is not { } key)
                    return labelDrafts.Count + labelDraftPendingResets.Count >=
                        LabelCategoryDraftStore.MaximumDrafts
                        ? "Draft capacity is full. Review or reset an original draft before editing another account."
                        : "Select one original account to edit its label draft.";
                if (labelDraftPendingResets.TryGetValue(key, out var removal))
                    return labelDraftPersistedRevision >= removal.RemovalRevision
                        ? "Original draft reset was stored. Refresh drafts to complete review."
                        : labelDraftPersistenceReceipt is { Persisted: false } failedReset &&
                          failedReset.Revision >= removal.RemovalRevision
                            ? "Private reset write failed. Its original text remains in Review; Keep restores it or Reset retries."
                            : "Original draft reset is pending. Its text remains in Review; Keep restores it.";
                if (!labelDrafts.TryGetValue(key, out var draft))
                    return "This original account has no retained label draft. New editor text will be kept under this account lifetime.";
                return draft.Dirty
                    ? labelDraftPersistedRevision >= draft.Revision
                        ? $"Unsaved label draft retained for {draft.AccountName}; review or reset it before changing targets."
                        : labelDraftPersistenceReceipt is { Persisted: false } failedWrite &&
                          failedWrite.Revision >= draft.Revision
                            ? $"Private draft write failed for {draft.AccountName}. Review and Keep to retry; Save remains held."
                            : $"Unsaved label draft for {draft.AccountName} is awaiting private storage. " +
                              "Review this draft; use Refresh Drafts if this copy does not update."
                    : labelDraftPersistedRevision >= draft.Revision
                        ? $"Label draft for {draft.AccountName} has no unsaved edits."
                        : $"The label Save result is separate; its private draft checkpoint for {draft.AccountName} " +
                          "is pending or held. Review and Keep to retry private storage.";
            }
        }
    }

    private bool CanEditCurrentLabelDraft()
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) || Volatile.Read(ref startupShutdownRequested)) return false;
        lock (labelDraftGate)
            return labelDraftLoaded && !labelDraftClosed &&
                currentLabelDraftKey is { } key &&
                key.AccountId.Length <= 512 &&
                !labelDraftPendingResets.ContainsKey(key) &&
                (labelDrafts.ContainsKey(key) ||
                 labelDrafts.Count + labelDraftPendingResets.Count <
                    LabelCategoryDraftStore.MaximumDrafts) &&
                SelectedAccount is { IsUnified: false } account &&
                string.Equals(account.Id, key.AccountId, StringComparison.Ordinal) &&
                string.Equals(account.AccountIncarnationId, key.Incarnation, StringComparison.Ordinal) &&
                Accounts.Count(node => !node.IsUnified &&
                    string.Equals(node.Id, key.AccountId, StringComparison.Ordinal)) == 1;
    }

    private (string AccountId, string Incarnation)? CaptureCurrentLabelDraftKey() =>
        CanEditCurrentLabelDraft() ? currentLabelDraftKey : null;

    private bool CurrentLabelDraftNeedsReview()
    {
        lock (labelDraftGate)
            return currentLabelDraftKey is { } key &&
                labelDrafts.TryGetValue(key, out var draft) && draft.Dirty;
    }

    private void StartOwnedNewLabelCategoryDraft()
    {
        if (!CanEditCurrentLabelDraft() || CurrentLabelDraftNeedsReview())
        {
            RefreshLabelCategoryDraft();
            return;
        }
        var account = SelectedAccount;
        var key = CaptureCurrentLabelDraftKey();
        var accountSetter = selectedAccountSetterRevision;
        var accountStorage = selectedAccountStorageRevision;
        var accountIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var expectedEditorIntent = Interlocked.Read(ref labelCategoryManagerUserIntentRevision);
        var headlineVersion = Interlocked.Read(ref forwardStatusAssignmentVersion);
        bool Owns() => key is not null && ReferenceEquals(SelectedAccount, account) &&
            accountStorage == selectedAccountStorageRevision &&
            accountSetter == selectedAccountSetterRevision &&
            accountIntent == Volatile.Read(ref selectedAccountSelectionIntentRevision) &&
            expectedEditorIntent == Interlocked.Read(ref labelCategoryManagerUserIntentRevision) &&
            OwnsLabelDraftIngress(key, accountSetter, accountIntent);

        ClearLabelDraftInputHoldForNew();
        if (!Owns()) return;
        RecordLabelCategoryManagerUserIntent();
        expectedEditorIntent = checked(expectedEditorIntent + 1);
        if (!Owns()) return;

        // Each public setter reserves exactly one intent before equality.
        // Advance A's expected revision only for its own completed call, then
        // stop if an observer inserted an equal or different B intent.
        SelectedManagedLabelCategory = null;
        expectedEditorIntent = checked(expectedEditorIntent + 1);
        if (!Owns()) return;
        LabelCategoryName = string.Empty;
        expectedEditorIntent = checked(expectedEditorIntent + 1);
        if (!Owns()) return;
        LabelCategoryColor = DefaultLabelCategoryColor;
        expectedEditorIntent = checked(expectedEditorIntent + 1);
        if (!Owns()) return;
        LabelCategoryProviderPath = string.Empty;
        expectedEditorIntent = checked(expectedEditorIntent + 1);
        if (!Owns()) return;
        if (!Owns() || Interlocked.Read(ref forwardStatusAssignmentVersion) != headlineVersion)
            return;
        _ = SetStatusText("New label/category", proposed =>
            proposed == unchecked(headlineVersion + 1) && Owns());
    }

    private bool CanSelectManagedLabelForCurrentDraft(LabelCategoryTargetViewModel? target)
    {
        if (!CanEditCurrentLabelDraft()) return false;
        lock (labelDraftGate)
        {
            if (currentLabelDraftKey is not { } key ||
                target is not null && !string.Equals(target.AccountId, key.AccountId,
                    StringComparison.Ordinal) || target?.Id.Length > 512) return false;
            return !labelDrafts.TryGetValue(key, out var draft) || !draft.Dirty ||
                string.Equals(draft.TargetLabelId, target?.Id, StringComparison.Ordinal);
        }
    }

    private bool CanSaveCurrentLabelDraft()
    {
        if (!CanEditCurrentLabelDraft()) return false;
        lock (labelDraftGate)
        {
            if (labelDraftNotificationHeld || labelDraftEditorFieldDebt != 0 ||
                labelDraftInputHeld ||
                currentLabelDraftKey is not { } key) return false;
            if (!labelDrafts.TryGetValue(key, out var draft)) return true;
            return labelDraftPersistedRevision >= draft.Revision &&
                (draft.TargetLabelId is null ||
                 string.Equals(draft.TargetLabelId, SelectedManagedLabelCategory?.Id,
                     StringComparison.Ordinal));
        }
    }

    private long CaptureCurrentLabelDraftRevision()
    {
        lock (labelDraftGate)
            return currentLabelDraftKey is { } key &&
                labelDrafts.TryGetValue(key, out var draft) ? draft.Revision : 0;
    }

    private void MarkOriginalLabelDraftSavedIfUnchanged(
        LabelCategorySaveOperationLease operation, long originalRevision)
    {
        long presentation;
        lock (labelCategorySaveOperationGate)
        {
            if (!OwnsLabelCategorySaveEditor(operation) ||
                Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed) return;
            lock (labelDraftGate)
            {
                var key = (operation.AccountId, operation.AccountIncarnationId);
                if (labelDraftClosed || currentLabelDraftKey != key ||
                    !labelDrafts.TryGetValue(key, out var current) ||
                    current.Revision != originalRevision) return;
                labelDrafts[key] = current with
                {
                    TargetLabelId = operation.LabelId,
                    Name = operation.LabelName,
                    Color = operation.Color ?? DefaultLabelCategoryColor,
                    ProviderPath = operation.ProviderPath ?? string.Empty,
                    Dirty = false,
                    Revision = checked(++labelDraftRevision)
                };
                QueueLabelDraftWriteLocked();
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        PublishLabelDraftReviewState(presentation, selectedAccountStorageRevision);
    }

    private bool OwnsLabelDraftIngress((string AccountId, string Incarnation)? key,
        long accountSetter, long accountIntent)
    {
        if (key is null || !CanEditCurrentLabelDraft() ||
            selectedAccountSetterRevision != accountSetter ||
            Volatile.Read(ref selectedAccountSelectionIntentRevision) != accountIntent) return false;
        lock (labelDraftGate) return currentLabelDraftKey == key;
    }

    // Called without observable callbacks between SelectedAccount storage and
    // the ordinary Changed hook, so callbacks see the new lifetime's fields.
    private long labelDraftFieldContinuationRevision;
    private Func<bool>? labelDraftFieldContinuation;

    private void OnLabelDraftAccountStored(AccountNodeViewModel? account, long accountStorage) =>
        OnLabelDraftAccountStored(account, accountStorage, null);

    private void OnLabelDraftAccountStored(AccountNodeViewModel? account, long accountStorage,
        Func<bool>? continuation)
    {
        if (statusPresentationActor is not { IsCurrentActor: true } || continuation?.Invoke() == false) return;
        var incarnation = account?.AccountIncarnationId;
        long presentation;
        // A context switch and disposal share this gate. Store the new draft
        // pointer and all editor fields before any account Changed callback.
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed || continuation?.Invoke() == false) return;
            lock (labelDraftGate)
            {
                currentLabelDraftKey = account is { IsUnified: false } &&
                    !string.IsNullOrWhiteSpace(incarnation)
                        ? (account.Id, incarnation) : null;
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftFieldContinuationRevision = presentation;
                labelDraftFieldContinuation = continuation;
                if (currentLabelDraftKey is { } key && labelDrafts.TryGetValue(key, out var draft))
                {
                    labelCategoryName = draft.Name;
                    labelCategoryColor = draft.Color;
                    labelCategoryProviderPath = draft.ProviderPath;
                }
                else
                {
                    labelCategoryName = string.Empty;
                    labelCategoryColor = DefaultLabelCategoryColor;
                    labelCategoryProviderPath = string.Empty;
                }
                selectedManagedLabelCategory = null; // stale ItemsSource rows are not draft proof.
                labelDraftInputHeld = false;
                labelDraftEditorFieldDebt = 15;
                labelDraftNotificationHeld = true;
            }
        }
        PublishLabelDraftFields(presentation, accountStorage, allowOneCurrentReplay: true, continuation: continuation);
    }

    private void PublishLabelDraftFields(long presentation, long accountStorage,
        bool allowOneCurrentReplay = true) =>
        PublishLabelDraftFields(presentation, accountStorage, allowOneCurrentReplay, null);

    private void PublishLabelDraftFields(long presentation, long accountStorage,
        bool allowOneCurrentReplay, Func<bool>? continuation)
    {
        if (labelDraftPublicationDepth != 0) return;
        labelDraftPublicationDepth++;
        var accountIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var reviewIntent = selectedLabelDraftReviewIntent;
        var reviewSelection = selectedLabelDraftReview;
        var prior = labelDraftNotificationOrigin.Value;
        labelDraftNotificationOrigin.Value = checked(prior + 1);
        try
        {
            bool Owns() => continuation?.Invoke() != false && !Volatile.Read(ref disposed) &&
                !Volatile.Read(ref labelCategorySaveAdmissionClosed) &&
                !Volatile.Read(ref labelDraftClosed) &&
                statusPresentationActor is { IsCurrentActor: true } &&
                accountStorage == selectedAccountStorageRevision &&
                accountIntent == Volatile.Read(ref selectedAccountSelectionIntentRevision) &&
                presentation == Volatile.Read(ref labelDraftPresentationRevision);
            foreach (var name in new[] { nameof(SelectedLabelCategoryDraftReview),
                         nameof(SelectedManagedLabelCategory),
                         nameof(LabelCategoryName), nameof(LabelCategoryColor),
                         nameof(LabelCategoryProviderPath), nameof(LabelCategoryDraftStatus),
                         nameof(LabelCategoryDraftReviewItems), nameof(LabelCategoryDraftReviewStatus) })
            {
                if (!Owns()) return;
                try { OnPropertyChanged(name); }
                catch (Exception error) when (error is not OutOfMemoryException) { return; }
            }
            if (Owns()) lock (labelDraftGate)
            {
                if (!Owns()) return;
                labelDraftEditorFieldDebt = 0;
                if (reviewIntent == selectedLabelDraftReviewIntent &&
                    ReferenceEquals(reviewSelection, selectedLabelDraftReview))
                {
                    selectedLabelDraftReviewDebt = false;
                    labelDraftNotificationHeld = false;
                }
            }
        }
        finally
        {
            labelDraftNotificationOrigin.Value = prior;
            labelDraftPublicationDepth--;
            // A nested account switch stored its new aggregate while this
            // publication was active. Give that exact latest value one bounded
            // actor replay; further callback changes retain manual-review debt.
            if (allowOneCurrentReplay && labelDraftPublicationDepth == 0 &&
                labelDraftNotificationHeld &&
                (presentation != Volatile.Read(ref labelDraftPresentationRevision) ||
                 accountStorage != selectedAccountStorageRevision) &&
                !Volatile.Read(ref disposed) &&
                statusPresentationActor is { IsCurrentActor: true })
            {
                // A successor's own stored aggregate may replay under its own
                // continuation. Revoked A never authorizes or clears B's debt.
                long nextPresentation;
                Func<bool>? nextContinuation;
                lock (labelDraftGate)
                {
                    nextPresentation = Volatile.Read(ref labelDraftPresentationRevision);
                    nextContinuation = labelDraftFieldContinuationRevision == nextPresentation
                        ? labelDraftFieldContinuation : null;
                }
                if (nextContinuation?.Invoke() != false)
                    PublishLabelDraftFields(nextPresentation, selectedAccountStorageRevision,
                        allowOneCurrentReplay: false, continuation: nextContinuation);
            }
        }
    }

    private void RecordCurrentLabelDraftStorage(
        (string AccountId, string Incarnation)? ingress,
        string? selectedLabelId, string name, string color, string providerPath)
    {
        if (ingress is not { } key) return;
        lock (labelDraftGate)
        {
            if (labelDraftClosed || !labelDraftLoaded || currentLabelDraftKey != key) return;
            var account = SelectedAccount;
            if (account is null || !string.Equals(account.Id, key.AccountId, StringComparison.Ordinal) ||
                !string.Equals(account.AccountIncarnationId, key.Incarnation, StringComparison.Ordinal)) return;
            if (!labelDrafts.ContainsKey(key) &&
                labelDrafts.Count + labelDraftPendingResets.Count >=
                    LabelCategoryDraftStore.MaximumDrafts)
            {
                labelDraftNotificationHeld = true;
                return;
            }
            if (key.AccountId.Length > 512 || selectedLabelId?.Length > 512 ||
                name.Length > 256 || color.Length > 32 || providerPath.Length > 2048)
            {
                labelDraftInputHeld = true;
                labelDraftNotificationHeld = true;
                return;
            }
            var value = new LabelCategoryDraftValue(key.AccountId, key.Incarnation,
                string.IsNullOrWhiteSpace(account.Name) ? key.AccountId :
                    account.Name[..Math.Min(account.Name.Length, 512)],
                selectedLabelId, name, color, providerPath,
                checked(++labelDraftRevision), Dirty: true);
            labelDraftInputHeld = false;
            labelDrafts[key] = value;
            QueueLabelDraftWriteLocked();
            labelDraftPresentationRevision = checked(labelDraftPresentationRevision + 1);
            labelDraftNotificationHeld = true;
        }
    }

    private static int LabelDraftFieldBit(LabelCategoryManagerProjectionStep field) => field switch
    {
        LabelCategoryManagerProjectionStep.Selection => 1,
        LabelCategoryManagerProjectionStep.Name => 2,
        LabelCategoryManagerProjectionStep.Color => 4,
        LabelCategoryManagerProjectionStep.ProviderPath => 8,
        _ => 0
    };

    private void MarkLabelDraftFieldNotificationPending(LabelCategoryManagerProjectionStep field)
    { lock (labelDraftGate) labelDraftEditorFieldDebt |= LabelDraftFieldBit(field); }

    private void ReportLabelDraftInputHold()
    {
        long presentation;
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed) return;
            lock (labelDraftGate)
            {
                labelDraftInputHeld = true;
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        PublishLabelDraftReviewState(presentation, selectedAccountStorageRevision);
    }

    private void ClearLabelDraftInputHoldOnEqual(Func<bool> stillCurrent)
    {
        long? presentation = null;
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed ||
                !stillCurrent()) return;
            lock (labelDraftGate)
            {
                if (!labelDraftInputHeld) return;
                labelDraftInputHeld = false;
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        if (presentation is { } revision)
            PublishLabelDraftReviewState(revision, selectedAccountStorageRevision);
    }

    private void ClearLabelDraftInputHoldForNew()
    {
        long? presentation = null;
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed ||
                !CanEditCurrentLabelDraft()) return;
            lock (labelDraftGate)
            {
                if (!labelDraftInputHeld) return;
                labelDraftInputHeld = false;
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        if (presentation is { } revision)
            PublishLabelDraftReviewState(revision, selectedAccountStorageRevision);
    }

    private void CompleteLabelDraftFieldNotification(LabelCategoryManagerProjectionStep field,
        Func<bool> stillCurrent)
    {
        if (!stillCurrent()) return;
        lock (labelDraftGate)
            if (stillCurrent()) labelDraftEditorFieldDebt &= ~LabelDraftFieldBit(field);
    }

    private void ReplayEqualLabelDraftFieldNotification(
        LabelCategoryManagerProjectionStep field, string propertyName,
        Func<bool> stillCurrent)
    {
        var bit = LabelDraftFieldBit(field);
        lock (labelDraftGate) if ((labelDraftEditorFieldDebt & bit) == 0) return;
        try
        {
            if (!stillCurrent()) return;
            OnPropertyChanged(propertyName);
            CompleteLabelDraftFieldNotification(field, stillCurrent);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { lock (labelDraftGate) labelDraftNotificationHeld = true; }
    }

    private void PublishLabelDraftReviewState(long presentation, long accountStorage)
    {
        if (labelDraftPublicationDepth != 0) return;
        labelDraftPublicationDepth++;
        var accountIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var reviewIntent = selectedLabelDraftReviewIntent;
        var reviewSelection = selectedLabelDraftReview;
        var prior = labelDraftNotificationOrigin.Value;
        labelDraftNotificationOrigin.Value = checked(prior + 1);
        try
        {
            foreach (var name in new[] { nameof(LabelCategoryDraftStatus),
                         nameof(LabelCategoryDraftReviewItems), nameof(LabelCategoryDraftReviewStatus) })
            {
                if (Volatile.Read(ref disposed) ||
                    Volatile.Read(ref labelCategorySaveAdmissionClosed) ||
                    Volatile.Read(ref labelDraftClosed) ||
                    statusPresentationActor is not { IsCurrentActor: true } ||
                    presentation != Volatile.Read(ref labelDraftPresentationRevision) ||
                    accountIntent != Volatile.Read(ref selectedAccountSelectionIntentRevision) ||
                    accountStorage != selectedAccountStorageRevision) return;
                try { OnPropertyChanged(name); }
                catch (Exception error) when (error is not OutOfMemoryException) { return; }
            }
            lock (labelDraftGate)
                if (!Volatile.Read(ref disposed) &&
                    !labelCategorySaveAdmissionClosed && !labelDraftClosed &&
                    statusPresentationActor is { IsCurrentActor: true } &&
                    presentation == labelDraftPresentationRevision &&
                    accountStorage == selectedAccountStorageRevision &&
                    accountIntent == Volatile.Read(ref selectedAccountSelectionIntentRevision) &&
                    reviewIntent == selectedLabelDraftReviewIntent &&
                    ReferenceEquals(reviewSelection, selectedLabelDraftReview) &&
                    !selectedLabelDraftReviewDebt)
                    labelDraftNotificationHeld = false;
        }
        finally
        {
            labelDraftNotificationOrigin.Value = prior;
            labelDraftPublicationDepth--;
        }
    }

    private void QueueLabelDraftWriteLocked()
    {
        // One registered worker and one replaceable pending full-document
        // snapshot. The worker remains registered while idle, so a later edit
        // cannot replace a still-running Task before Close joins it.
        labelDraftPendingWrite = labelDrafts.Values.ToArray();
        labelDraftPendingWriteRevision = labelDraftRevision;
        if (labelDraftWriterActive)
        {
            labelDraftWriteWake?.TrySetResult(true);
            return;
        }
        labelDraftWriterActive = true;
        labelDraftWriteTail = Task.Run(RunLabelDraftWriterAsync);
    }

    private async Task RunLabelDraftWriterAsync()
    {
        while (true)
        {
            LabelCategoryDraftValue[]? values;
            long revision = 0;
            Task? wait = null;
            lock (labelDraftGate)
            {
                if (labelDraftPendingWrite is { } pending)
                {
                    values = pending;
                    revision = labelDraftPendingWriteRevision;
                    labelDraftPendingWrite = null;
                    labelDraftWriteWake = null;
                }
                else if (labelDraftClosed)
                {
                    // No more private I/O or publication remains. Close has
                    // retained this exact Task through its actual return.
                    labelDraftWriteWake = null;
                    labelDraftWriterActive = false;
                    return;
                }
                else
                {
                    values = null;
                    labelDraftWriteWake ??= new(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = labelDraftWriteWake.Task;
                }
            }
            if (wait is not null)
            {
                await wait.ConfigureAwait(false);
                continue;
            }
            try
            {
                await (labelDraftStore ??= LabelCategoryDraftStore.GetConfiguredOrCreate(platformServices))
                    .SaveAsync(values!, CancellationToken.None).ConfigureAwait(false);
                lock (labelDraftGate)
                {
                    labelDraftPersistedRevision = Math.Max(labelDraftPersistedRevision, revision);
                    labelDraftPersistenceReceipt = new(revision, true, null);
                    foreach (var key in labelDraftPendingResets
                        .Where(pair => pair.Value.RemovalRevision <= revision)
                        .Select(pair => pair.Key).ToArray())
                        labelDraftPendingResets.Remove(key);
                    labelDraftPresentationRevision = checked(labelDraftPresentationRevision + 1);
                    labelDraftNotificationHeld = true;
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lock (labelDraftGate)
                {
                    labelDraftPersistenceReceipt = new(revision, false, error.GetType().Name);
                    labelDraftPresentationRevision = checked(labelDraftPresentationRevision + 1);
                    labelDraftNotificationHeld = true;
                }
            }
            long settledPresentation;
            long settledAccountStorage;
            lock (labelDraftGate)
            {
                settledPresentation = labelDraftPresentationRevision;
                settledAccountStorage = Volatile.Read(ref selectedAccountStorageRevision);
            }
            // Each settled private-file attempt gets one bounded actor
            // announcement. A newer edit makes this snapshot stale; its own
            // settlement retains debt and can use Refresh if the slot is busy.
            var handoff = labelDraftHandoff;
            if (handoff is not null)
                try
                {
                    _ = handoff.TrySubmit(() => PublishLabelDraftReviewState(
                        settledPresentation, settledAccountStorage));
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                { lock (labelDraftGate) labelDraftNotificationHeld = true; }
        }
    }

    private async Task LoadLabelCategoryDraftsAsync(CancellationToken token)
    {
        Task load;
        TaskCompletionSource<bool>? start = null;
        lock (labelDraftGate)
        {
            if (labelDraftLoaded || labelDraftClosed) return;
            if (!ReferenceEquals(labelDraftLoadTask, Task.CompletedTask))
            {
                load = labelDraftLoadTask;
            }
            else
            {
                // Reserve the actual joined flight before starting file I/O.
                // A missing file and an inline actor handoff can both complete
                // synchronously; neither may publish while this gate is held.
                start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                load = labelDraftLoadTask = LoadLabelCategoryDraftsAfterReservationAsync(
                    start.Task, token);
            }
        }
        start?.TrySetResult(true);
        await load.ConfigureAwait(false);
    }

    private async Task LoadLabelCategoryDraftsAfterReservationAsync(
        Task start, CancellationToken token)
    {
        await start.ConfigureAwait(false);
        await LoadLabelCategoryDraftsCoreAsync(token).ConfigureAwait(false);
    }

    private async Task LoadLabelCategoryDraftsCoreAsync(CancellationToken token)
    {
        try
        {
            var drafts = await (labelDraftStore ??= LabelCategoryDraftStore.GetConfiguredOrCreate(platformServices))
                .LoadAsync(token).ConfigureAwait(false);
            var snapshot = drafts.ToArray();
            lock (labelDraftGate) labelDraftPendingLoad = snapshot;
            var handoff = labelDraftHandoff;
            if (handoff is null) return;
            var submitted = handoff.TrySubmit(() => InstallLoadedLabelDrafts(snapshot));
            if (submitted.Admission != StatusActorAdmission.Accepted ||
                submitted.Receipt is null) return;
            await submitted.Receipt.Settlement.ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            long presentation;
            lock (labelDraftGate)
            {
                labelDraftLoadReceipt = new(false, error.GetType().Name);
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
            // The result remains held if admission closes. While open, publish
            // the failure on the bound actor so "loading" does not stay stale.
            var handoff = labelDraftHandoff;
            if (handoff is not null)
            {
                var submitted = handoff.TrySubmit(() => PublishLabelDraftReviewState(
                    presentation, selectedAccountStorageRevision));
                if (submitted.Admission == StatusActorAdmission.Accepted &&
                    submitted.Receipt is not null)
                    await submitted.Receipt.Settlement.ConfigureAwait(false);
            }
        }
    }

    private void InstallLoadedLabelDrafts(LabelCategoryDraftValue[] snapshot)
    {
        if (statusPresentationActor is not { IsCurrentActor: true }) return;
        lock (labelDraftGate)
        {
            if (labelDraftClosed || labelDraftLoaded ||
                !ReferenceEquals(labelDraftPendingLoad, snapshot)) return;
            labelDrafts = snapshot.ToDictionary(
                draft => (draft.AccountId, draft.AccountIncarnationId));
            labelDraftRevision = snapshot.Length == 0 ? 0 : snapshot.Max(draft => draft.Revision);
            labelDraftPersistedRevision = labelDraftRevision;
            labelDraftLoaded = true;
            labelDraftLoadReceipt = new(true, null);
            labelDraftPendingLoad = null;
        }
        if (SelectedAccount is { } account)
            OnLabelDraftAccountStored(account, selectedAccountStorageRevision);
        else
            PublishLabelDraftReviewState(Volatile.Read(ref labelDraftPresentationRevision),
                selectedAccountStorageRevision);
    }

    private void InstallPendingLoadedLabelDraftsOnActor()
    {
        if (statusPresentationActor is not { IsCurrentActor: true }) return;
        LabelCategoryDraftValue[]? snapshot;
        lock (labelDraftGate) snapshot = labelDraftPendingLoad;
        if (snapshot is not null) InstallLoadedLabelDrafts(snapshot);
    }

    private async Task CloseLabelCategoryDraftOwnershipAsync()
    {
        Task load, writer;
        ActorResultPublicationHandoff? handoff;
        lock (labelDraftGate)
        {
            labelDraftClosed = true;
            labelDraftWriteWake?.TrySetResult(true);
            load = labelDraftLoadTask;
            writer = labelDraftWriteTail;
            handoff = labelDraftHandoff;
        }
        var publication = handoff?.CloseAdmission() ?? Task.CompletedTask;
        await Task.WhenAll(load, writer, publication).ConfigureAwait(false);
        lock (labelDraftGate)
            if (labelDraftRevision > labelDraftPersistedRevision)
                throw new InvalidDataException("An original account label draft was not confirmed in private storage.");
    }

    [RelayCommand]
    private void RefreshLabelCategoryDraft()
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) || Volatile.Read(ref labelDraftClosed) ||
            Volatile.Read(ref labelCategorySaveAdmissionClosed) ||
            labelDraftNotificationOrigin.Value != 0) return;
        InstallPendingLoadedLabelDraftsOnActor();
        ReplaySelectedLabelDraftReview(Volatile.Read(ref selectedLabelDraftReviewIntent));
        PublishLabelDraftFields(Volatile.Read(ref labelDraftPresentationRevision),
            selectedAccountStorageRevision);
    }

    [RelayCommand]
    private void ReviewLabelCategoryDraft()
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) || Volatile.Read(ref labelDraftClosed) ||
            Volatile.Read(ref labelCategorySaveAdmissionClosed) ||
            labelDraftNotificationOrigin.Value != 0) return;
        var selected = selectedLabelDraftReview;
        if (selectedLabelDraftReviewDebt) return;
        RecordLabelCategoryManagerUserIntent();
        long? presentation = null;
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed) return;
            lock (labelDraftGate)
            {
                if (selected is not null && currentLabelDraftKey is { } capturedKey &&
                    capturedKey == (selected.AccountId, selected.AccountIncarnationId) &&
                    CanEditCurrentLabelDraft() &&
                    labelDrafts.TryGetValue(capturedKey, out var current) &&
                    current.Revision == selected.Revision)
                {
                    selectedManagedLabelCategory = null;
                    labelCategoryName = current.Name;
                    labelCategoryColor = current.Color;
                    labelCategoryProviderPath = current.ProviderPath;
                    labelDraftInputHeld = false;
                    presentation = checked(++labelDraftPresentationRevision);
                    labelDraftEditorFieldDebt = 15;
                    labelDraftNotificationHeld = true;
                }
            }
        }
        if (presentation is { } revision)
            PublishLabelDraftFields(revision, selectedAccountStorageRevision);
        else
            PublishLabelDraftReviewState(Volatile.Read(ref labelDraftPresentationRevision),
                selectedAccountStorageRevision);
    }

    [RelayCommand]
    private void KeepLabelCategoryDraft()
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) || Volatile.Read(ref labelDraftClosed) ||
            Volatile.Read(ref labelCategorySaveAdmissionClosed) ||
            labelDraftNotificationOrigin.Value != 0) return;
        var selected = selectedLabelDraftReview;
        if (selectedLabelDraftReviewDebt) return;
        long? presentation = null;
        RecordLabelCategoryManagerUserIntent();
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed) return;
            lock (labelDraftGate)
            {
                if (labelDraftClosed || !labelDraftLoaded || selected is null) return;
                var key = (selected.AccountId, selected.AccountIncarnationId);
                if (labelDraftPendingResets.TryGetValue(key, out var removal) &&
                    removal.Original.Revision == selected.Revision)
                {
                    labelDraftPendingResets.Remove(key);
                    labelDrafts[key] = removal.Original with
                    { Revision = checked(++labelDraftRevision) };
                    if (currentLabelDraftKey == key)
                    {
                        selectedManagedLabelCategory = null;
                        labelCategoryName = removal.Original.Name;
                        labelCategoryColor = removal.Original.Color;
                        labelCategoryProviderPath = removal.Original.ProviderPath;
                        labelDraftInputHeld = false;
                        labelDraftEditorFieldDebt = 15;
                    }
                }
                else if (!labelDrafts.TryGetValue(key, out var current) ||
                    current.Revision != selected.Revision) return;
                QueueLabelDraftWriteLocked();
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        if (presentation is { } revision)
            PublishLabelDraftFields(revision, selectedAccountStorageRevision);
    }

    [RelayCommand]
    private void ResetLabelCategoryDraft()
    {
        if (statusPresentationActor is not { IsCurrentActor: true } ||
            Volatile.Read(ref disposed) || Volatile.Read(ref labelDraftClosed) ||
            Volatile.Read(ref labelCategorySaveAdmissionClosed) ||
            labelDraftNotificationOrigin.Value != 0) return;
        var selected = selectedLabelDraftReview;
        if (selectedLabelDraftReviewDebt) return;
        RecordLabelCategoryManagerUserIntent();
        long presentation;
        lock (labelCategorySaveOperationGate)
        {
            if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed ||
                activeLabelCategorySaveOperation is not null) return;
            lock (labelDraftGate)
            {
                if (labelDraftClosed || !labelDraftLoaded || selected is null) return;
                var key = (selected.AccountId, selected.AccountIncarnationId);
                if (labelDrafts.TryGetValue(key, out var current) &&
                    current.Revision == selected.Revision)
                {
                    labelDrafts.Remove(key);
                    labelDraftPendingResets[key] = new(current, checked(++labelDraftRevision));
                }
                else if (labelDraftPendingResets.TryGetValue(key, out var removal) &&
                    removal.Original.Revision == selected.Revision)
                {
                    labelDraftPendingResets[key] = removal with
                    { RemovalRevision = checked(++labelDraftRevision) };
                }
                else return;
                QueueLabelDraftWriteLocked();
                if (currentLabelDraftKey == key)
                {
                    selectedManagedLabelCategory = null;
                    labelCategoryName = string.Empty;
                    labelCategoryColor = DefaultLabelCategoryColor;
                    labelCategoryProviderPath = string.Empty;
                    labelDraftInputHeld = false;
                    labelDraftEditorFieldDebt = 15;
                }
                presentation = checked(++labelDraftPresentationRevision);
                labelDraftNotificationHeld = true;
            }
        }
        PublishLabelDraftFields(presentation, selectedAccountStorageRevision);
    }
}
