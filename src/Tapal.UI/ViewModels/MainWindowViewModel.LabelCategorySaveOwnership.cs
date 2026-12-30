using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Every manager setter attempt is an editor intent, including an equal
    // value and a binding reset while a Save is awaiting readback. A projected
    // Save write is the only exception; its own setter must not invalidate its
    // lease unless a nested callback supplies a newer intent.
    private long labelCategoryManagerUserIntentRevision;
    private long labelCategoryTargetsRevision;
    private LabelCategoryManagerProjection? labelCategoryManagerProjection;
    private long selectedManagedLabelCategorySetterRevision;
    private int selectedManagedLabelCategorySetterDepth;
    private long labelCategoryNameSetterRevision;
    private int labelCategoryNameSetterDepth;
    private long labelCategoryColorSetterRevision;
    private int labelCategoryColorSetterDepth;
    private long labelCategoryProviderPathSetterRevision;
    private int labelCategoryProviderPathSetterDepth;

    private enum LabelCategoryManagerProjectionStep
    {
        Selection = 1,
        Name,
        Color,
        ProviderPath,
        Complete
    }

    private sealed class LabelCategoryManagerProjection(
        LabelCategorySaveOperationLease operation,
        LabelCategoryTargetViewModel target,
        AccountNodeViewModel selectedAccount,
        long accountSetterRevision,
        long targetsRevision)
    {
        internal LabelCategorySaveOperationLease Operation { get; } = operation;
        internal LabelCategoryTargetViewModel Target { get; } = target;
        internal AccountNodeViewModel SelectedAccount { get; } = selectedAccount;
        internal long AccountSetterRevision { get; } = accountSetterRevision;
        internal long AccountSelectionIntentRevision { get; } =
            operation.SelectedAccountSelectionIntentRevision;
        internal long TargetsRevision { get; } = targetsRevision;
        internal long UserIntentRevision { get; } = operation.UserIntentRevision;
        internal string Name { get; } = target.Name;
        internal string Color { get; } = string.IsNullOrWhiteSpace(target.Color)
            ? DefaultLabelCategoryColor : target.Color;
        internal string ProviderPath { get; } = target.ProviderPath ?? string.Empty;
        internal int Step = (int)LabelCategoryManagerProjectionStep.Selection;
        internal bool Invalidated;
    }

    private void RecordLabelCategoryManagerUserIntent()
    {
        var projection = Volatile.Read(ref labelCategoryManagerProjection);
        if (projection is not null) Volatile.Write(ref projection.Invalidated, true);
        Interlocked.Increment(ref labelCategoryManagerUserIntentRevision);
    }

    private bool OwnsLabelCategoryManagerProjection(
        LabelCategoryManagerProjection projection, bool requireSelection)
    {
        // RequestViewModelDisposal and PreventStartupWorkRestart publish their
        // liveness decisions under this gate. Projected setters recheck here
        // while holding the same gate through their backing-field assignment.
        lock (labelCategorySaveOperationGate)
        {
            return ReferenceEquals(Volatile.Read(ref labelCategoryManagerProjection), projection) &&
                !Volatile.Read(ref projection.Invalidated) &&
                !Volatile.Read(ref disposed) && !Volatile.Read(ref startupShutdownRequested) &&
                !labelCategorySaveAdmissionClosed &&
                ReferenceEquals(activeLabelCategorySaveOperation, projection.Operation) &&
                Interlocked.Read(ref labelCategoryManagerUserIntentRevision) == projection.UserIntentRevision &&
                Volatile.Read(ref selectedAccountSetterRevision) == projection.AccountSetterRevision &&
                Volatile.Read(ref selectedAccountSelectionIntentRevision) ==
                    projection.AccountSelectionIntentRevision &&
                mailViewGeneration == projection.Operation.ViewGeneration &&
                mailWorkspaceSession.LoadGeneration == projection.Operation.LoadGeneration &&
                Volatile.Read(ref labelCategoryTargetsRevision) == projection.TargetsRevision &&
                ReferenceEquals(SelectedAccount, projection.SelectedAccount) &&
                string.Equals(projection.SelectedAccount.Id,
                    projection.Operation.AccountId, StringComparison.Ordinal) &&
                string.Equals(projection.SelectedAccount.AccountIncarnationId,
                    projection.Operation.AccountIncarnationId, StringComparison.Ordinal) &&
                (!requireSelection || ReferenceEquals(SelectedManagedLabelCategory, projection.Target));
        }
    }

    private bool IsExpectedLabelCategoryManagerField(
        LabelCategoryManagerProjection projection,
        LabelCategoryManagerProjectionStep field,
        string value)
    {
        return Volatile.Read(ref projection.Step) == (int)field &&
            OwnsLabelCategoryManagerProjection(projection, requireSelection: true) &&
            string.Equals(value, field switch
            {
                LabelCategoryManagerProjectionStep.Name => projection.Name,
                LabelCategoryManagerProjectionStep.Color => projection.Color,
                LabelCategoryManagerProjectionStep.ProviderPath => projection.ProviderPath,
                _ => null
            }, StringComparison.Ordinal);
    }

    private void SetManagedLabelCategorySelection(LabelCategoryTargetViewModel? value)
    {
        var projection = Volatile.Read(ref labelCategoryManagerProjection);
        var projected = projection is not null && selectedManagedLabelCategorySetterDepth == 0 &&
            Volatile.Read(ref projection.Step) == (int)LabelCategoryManagerProjectionStep.Selection &&
            ReferenceEquals(value, projection.Target) &&
            OwnsLabelCategoryManagerProjection(projection, requireSelection: false);
        if (!projected && statusPresentationActor is not { IsCurrentActor: true }) return;
        if (!projected) RecordLabelCategoryManagerUserIntent();
        if (!projected && !CanSelectManagedLabelForCurrentDraft(value)) return;
        var draftKey = projected ? null : CaptureCurrentLabelDraftKey();
        var draftAccountSetter = selectedAccountSetterRevision;
        var draftAccountIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var draftEditorIntent = Interlocked.Read(ref labelCategoryManagerUserIntentRevision);
        bool OwnsDraft() => draftEditorIntent ==
            Interlocked.Read(ref labelCategoryManagerUserIntentRevision) &&
            OwnsLabelDraftIngress(draftKey, draftAccountSetter, draftAccountIntent);

        // Count even an equal-value nested intent. PropertyChanging callbacks
        // can set the same old value to refuse an older Save projection.
        var attempt = checked(++selectedManagedLabelCategorySetterRevision);
        bool OwnsRawSelection() => attempt == selectedManagedLabelCategorySetterRevision &&
            ReferenceEquals(selectedManagedLabelCategory, value) &&
            (projected ? OwnsLabelCategoryManagerProjection(projection!, requireSelection: true) :
                OwnsDraft());
        if (ReferenceEquals(selectedManagedLabelCategory, value))
        {
            if (!projected) ReplayEqualLabelDraftFieldNotification(
                LabelCategoryManagerProjectionStep.Selection,
                nameof(SelectedManagedLabelCategory), OwnsRawSelection);
            return;
        }
        selectedManagedLabelCategorySetterDepth++;
        try
        {
            var intentAtChanging = Interlocked.Read(ref labelCategoryManagerUserIntentRevision);
            var accountAtChanging = selectedAccountSetterRevision;
            OnPropertyChanging(nameof(SelectedManagedLabelCategory));
            if (attempt != selectedManagedLabelCategorySetterRevision ||
                intentAtChanging != Interlocked.Read(ref labelCategoryManagerUserIntentRevision) ||
                accountAtChanging != selectedAccountSetterRevision ||
                !ReferenceEquals(Volatile.Read(ref labelCategoryManagerProjection), projection) ||
                (!projected && !OwnsDraft()) ||
                (projected && !OwnsLabelCategoryManagerProjection(projection!, requireSelection: false)))
                return;

            if (projected)
            {
                // CloseAdmission shares this gate. A shutdown that claimed it
                // in PropertyChanging cannot be followed by an old Save write.
                lock (labelCategorySaveOperationGate)
                {
                    if (!OwnsLabelCategoryManagerProjection(projection!, requireSelection: false)) return;
                    selectedManagedLabelCategory = value;
                }
            }
            else
            {
                lock (labelCategorySaveOperationGate)
                {
                    if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed ||
                        !OwnsDraft()) return;
                    selectedManagedLabelCategory = value;
                    MarkLabelDraftFieldNotificationPending(LabelCategoryManagerProjectionStep.Selection);
                    RecordCurrentLabelDraftStorage(draftKey, value?.Id,
                        labelCategoryName, labelCategoryColor, labelCategoryProviderPath);
                }
            }
            if (projected)
                MarkLabelDraftFieldNotificationPending(LabelCategoryManagerProjectionStep.Selection);
            if (!projected)
            {
                if (!OnSelectedManagedLabelCategoryChanged(value, ref draftEditorIntent)) return;
                if (attempt == selectedManagedLabelCategorySetterRevision &&
                    OwnsDraft())
                    lock (labelCategorySaveOperationGate)
                    {
                        if (!Volatile.Read(ref disposed) && !labelCategorySaveAdmissionClosed &&
                            OwnsDraft())
                            RecordCurrentLabelDraftStorage(draftKey, value?.Id,
                                labelCategoryName, labelCategoryColor, labelCategoryProviderPath);
                    }
                PublishLabelDraftReviewState(Volatile.Read(ref labelDraftPresentationRevision),
                    selectedAccountStorageRevision);
            }
            if (attempt != selectedManagedLabelCategorySetterRevision ||
                !ReferenceEquals(Volatile.Read(ref labelCategoryManagerProjection), projection) ||
                (!projected && !OwnsDraft()) ||
                (projected && !OwnsLabelCategoryManagerProjection(projection!, requireSelection: true)))
                return;
            OnPropertyChanged(nameof(SelectedManagedLabelCategory));
            CompleteLabelDraftFieldNotification(LabelCategoryManagerProjectionStep.Selection,
                OwnsRawSelection);
        }
        finally
        {
            selectedManagedLabelCategorySetterDepth--;
        }
    }

    private void SetManagedLabelCategoryField(
        ref string storage, string value, string propertyName,
        LabelCategoryManagerProjectionStep field,
        ref long setterRevision, ref int setterDepth)
    {
        // A TextBox may send runtime null for empty text. The public setter
        // must never store null or an unbounded value into the private draft.
        value ??= string.Empty;
        var projection = Volatile.Read(ref labelCategoryManagerProjection);
        var projected = projection is not null && setterDepth == 0 &&
            IsExpectedLabelCategoryManagerField(projection, field, value);
        if (!projected && statusPresentationActor is not { IsCurrentActor: true }) return;
        if (!projected) RecordLabelCategoryManagerUserIntent();
        var draftKey = projected ? null : CaptureCurrentLabelDraftKey();
        var draftAccountSetter = selectedAccountSetterRevision;
        var draftAccountIntent = Volatile.Read(ref selectedAccountSelectionIntentRevision);
        var draftEditorIntent = Interlocked.Read(ref labelCategoryManagerUserIntentRevision);
        bool OwnsDraft() => draftEditorIntent ==
            Interlocked.Read(ref labelCategoryManagerUserIntentRevision) &&
            OwnsLabelDraftIngress(draftKey, draftAccountSetter, draftAccountIntent);
        if (!projected && draftKey is null) return;
        if (!projected && value.Length > (field switch
            {
                LabelCategoryManagerProjectionStep.Name => 256,
                LabelCategoryManagerProjectionStep.Color => 32,
                LabelCategoryManagerProjectionStep.ProviderPath => 2048,
                _ => 0
            }))
        {
            ReportLabelDraftInputHold();
            return;
        }

        var attempt = checked(++setterRevision);
        bool OwnsRawField() => attempt == (field switch
            {
                LabelCategoryManagerProjectionStep.Name => labelCategoryNameSetterRevision,
                LabelCategoryManagerProjectionStep.Color => labelCategoryColorSetterRevision,
                LabelCategoryManagerProjectionStep.ProviderPath => labelCategoryProviderPathSetterRevision,
                _ => -1
            }) &&
            string.Equals(field switch
            {
                LabelCategoryManagerProjectionStep.Name => labelCategoryName,
                LabelCategoryManagerProjectionStep.Color => labelCategoryColor,
                LabelCategoryManagerProjectionStep.ProviderPath => labelCategoryProviderPath,
                _ => null
            }, value, StringComparison.Ordinal) &&
            (projected ? OwnsLabelCategoryManagerProjection(projection!, requireSelection: true) :
                OwnsDraft());
        if (string.Equals(storage, value, StringComparison.Ordinal))
        {
            if (!projected)
            {
                ClearLabelDraftInputHoldOnEqual(OwnsRawField);
                ReplayEqualLabelDraftFieldNotification(field, propertyName, OwnsRawField);
            }
            return;
        }
        setterDepth++;
        try
        {
            OnPropertyChanging(propertyName);
            if (attempt != setterRevision ||
                !ReferenceEquals(Volatile.Read(ref labelCategoryManagerProjection), projection) ||
                (!projected && !OwnsDraft()) ||
                (projected && !OwnsLabelCategoryManagerProjection(projection!, requireSelection: true)))
                return;

            if (projected)
            {
                lock (labelCategorySaveOperationGate)
                {
                    if (!OwnsLabelCategoryManagerProjection(projection!, requireSelection: true)) return;
                    storage = value;
                }
            }
            else
            {
                lock (labelCategorySaveOperationGate)
                {
                    if (Volatile.Read(ref disposed) || labelCategorySaveAdmissionClosed ||
                        !OwnsDraft()) return;
                    storage = value;
                    MarkLabelDraftFieldNotificationPending(field);
                    RecordCurrentLabelDraftStorage(draftKey, selectedManagedLabelCategory?.Id,
                        labelCategoryName, labelCategoryColor, labelCategoryProviderPath);
                }
                PublishLabelDraftReviewState(Volatile.Read(ref labelDraftPresentationRevision),
                    selectedAccountStorageRevision);
            }
            if (projected) MarkLabelDraftFieldNotificationPending(field);
            if (attempt != setterRevision ||
                !ReferenceEquals(Volatile.Read(ref labelCategoryManagerProjection), projection) ||
                (!projected && !OwnsDraft()) ||
                (projected && !OwnsLabelCategoryManagerProjection(projection!, requireSelection: true)))
                return;
            OnPropertyChanged(propertyName);
            CompleteLabelDraftFieldNotification(field, OwnsRawField);
        }
        finally
        {
            setterDepth--;
        }
    }

    // The current target collection is a view, not a store write receipt.
    // Refuse a stale object, a duplicate account+ID row, or any collection
    // mutation during this proof. A later callback invalidates its revision.
    private bool TryProveUniqueSavedLabelCategoryRow(
        LabelCategorySaveOperationLease operation,
        LabelCategoryTargetViewModel target,
        out long targetsRevision)
    {
        targetsRevision = Volatile.Read(ref labelCategoryTargetsRevision);
        LabelCategoryTargetViewModel? current = null;
        try
        {
            foreach (var row in LabelTargets)
            {
                if (!string.Equals(row.AccountId, operation.AccountId, StringComparison.Ordinal) ||
                    !string.Equals(row.Id, operation.LabelId, StringComparison.Ordinal))
                    continue;
                if (current is not null) return false;
                current = row;
            }
        }
        catch (InvalidOperationException)
        {
            // A concurrent collection change is unconfirmed view state.
            return false;
        }

        return targetsRevision == Volatile.Read(ref labelCategoryTargetsRevision) &&
            ReferenceEquals(current, target) &&
            string.Equals(target.Name, operation.LabelName, StringComparison.Ordinal) &&
            string.Equals(target.Color, operation.Color, StringComparison.Ordinal) &&
            string.Equals(target.ProviderPath, operation.ProviderPath, StringComparison.Ordinal);
    }

    // Dormant until the acknowledged Save path proves that this exact row is
    // the saved row for the still-selected account. Each setter checks its
    // own flight before storage, so a nested newer user value wins even when
    // PropertyChanging reenters before the outer setter has written anything.
    private bool TryProjectManagedLabelCategoryForSave(
        LabelCategorySaveOperationLease operation, LabelCategoryTargetViewModel target)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(target);
        // An unbound design instance has no actor that can serialize account
        // selection against a projected write, so it cannot confirm a view.
        if (statusPresentationActor is null) return false;
        if (!statusPresentationActor.IsCurrentActor)
            throw new StatusPresentationAffinityException();
        var accountRevision = Volatile.Read(ref selectedAccountSetterRevision);
        var account = SelectedAccount;
        if (account is null || account.IsUnified ||
            !ReferenceEquals(account, operation.SelectedAccount) ||
            accountRevision != operation.SelectedAccountSetterRevision ||
            Volatile.Read(ref selectedAccountSelectionIntentRevision) !=
                operation.SelectedAccountSelectionIntentRevision ||
            !string.Equals(account.Id, operation.AccountId, StringComparison.Ordinal) ||
            !string.Equals(account.AccountIncarnationId,
                operation.AccountIncarnationId, StringComparison.Ordinal) ||
            accountRevision != Volatile.Read(ref selectedAccountSetterRevision) ||
            !TryProveUniqueSavedLabelCategoryRow(operation, target, out var targetsRevision))
            return false;

        var projection = new LabelCategoryManagerProjection(
            operation, target, account, accountRevision, targetsRevision);
        if (Interlocked.CompareExchange(ref labelCategoryManagerProjection, projection, null) is not null)
            return false;
        try
        {
            if (!OwnsLabelCategoryManagerProjection(projection, requireSelection: false)) return false;
            SelectedManagedLabelCategory = target;
            if (!OwnsLabelCategoryManagerProjection(projection, requireSelection: true)) return false;

            Volatile.Write(ref projection.Step, (int)LabelCategoryManagerProjectionStep.Name);
            LabelCategoryName = projection.Name;
            if (!OwnsLabelCategoryManagerProjection(projection, requireSelection: true) ||
                !string.Equals(LabelCategoryName, projection.Name, StringComparison.Ordinal)) return false;

            Volatile.Write(ref projection.Step, (int)LabelCategoryManagerProjectionStep.Color);
            LabelCategoryColor = projection.Color;
            if (!OwnsLabelCategoryManagerProjection(projection, requireSelection: true) ||
                !string.Equals(LabelCategoryColor, projection.Color, StringComparison.Ordinal)) return false;

            Volatile.Write(ref projection.Step, (int)LabelCategoryManagerProjectionStep.ProviderPath);
            LabelCategoryProviderPath = projection.ProviderPath;
            if (!OwnsLabelCategoryManagerProjection(projection, requireSelection: true) ||
                !string.Equals(LabelCategoryProviderPath, projection.ProviderPath, StringComparison.Ordinal)) return false;

            Volatile.Write(ref projection.Step, (int)LabelCategoryManagerProjectionStep.Complete);
            return OwnsLabelCategoryManagerProjection(projection, requireSelection: true) &&
                string.Equals(LabelCategoryName, projection.Name, StringComparison.Ordinal) &&
                string.Equals(LabelCategoryColor, projection.Color, StringComparison.Ordinal) &&
                string.Equals(LabelCategoryProviderPath, projection.ProviderPath, StringComparison.Ordinal);
        }
        finally
        {
            Interlocked.CompareExchange(ref labelCategoryManagerProjection, null, projection);
        }
    }
}
