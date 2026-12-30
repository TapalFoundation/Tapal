using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // The owner captures accepted user input independently of the persisted list.
    // A newer draft can be retained through a reload without becoming publishable.
    private long mailRuleEditorUserRevision;
    private long consumedMailRuleEditorRevision;
    private MailRuleEditorOwner? lastUserMailRuleEditorIntent;
    private MailRuleViewModel? lastObservedMailRuleEditorSelection;
    // A null selection can also be a delayed ListBox reflection after a source reload.
    // Only the explicit New command authorizes a null-selection Save to create.
    private bool mailRuleEditorExplicitNewDraft;
    private MailRuleEditorOwner? heldMailRuleEditor;
    private MailRuleEditorOwner? armedMailRuleEditorDiscard;
    private MailRuleEditorOwner? armedMailRuleEditorCreate;
    private MailRuleEditorOwner? armedMailRuleEditorCopy;
    private MailRuleEditorOwner? armedMailRuleEditorRebase;
    private long attemptedHeldMailRuleCreateRevision;
    private long attemptedHeldMailRuleCopyRevision;
    private long attemptedHeldMailRuleRebaseRevision;
    private bool heldMailRuleCreateInFlight;
    private bool heldMailRuleCopyInFlight;
    private bool heldMailRuleRebaseInFlight;
    private string nativeHeldMailRuleActionToken = string.Empty;

    // Opaque per-presentation token. A native accessibility callback must carry
    // the token captured by its original held-review element, not a later arm.
    internal string NativeHeldMailRuleActionToken => nativeHeldMailRuleActionToken;

    private void RotateNativeHeldMailRuleActionToken()
    {
        nativeHeldMailRuleActionToken = heldMailRuleEditor is null
            ? string.Empty : Guid.NewGuid().ToString("N");
        OnPropertyChanged(nameof(NativeHeldMailRuleActionToken));
    }

    internal bool TryConsumeNativeHeldMailRuleActionToken(string token)
    {
        if (heldMailRuleEditor is null || token.Length != 32 ||
            !string.Equals(token, nativeHeldMailRuleActionToken, StringComparison.Ordinal))
            return false;
        RotateNativeHeldMailRuleActionToken();
        return true;
    }

    public bool IsMailRuleEditorHeldForReview => heldMailRuleEditor is not null;
    public bool IsMailRuleEditorDiscardArmed =>
        heldMailRuleEditor is not null && ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorDiscard);
    public bool IsMailRuleEditorCreateAvailable =>
        heldMailRuleEditor is { ExplicitNewOrigin: true, SelectedPersistedId: null,
            SelectedPersistedBase: null } held &&
        held.UserRevision != attemptedHeldMailRuleCreateRevision && IsLegacyMailRuleDraft(held.Draft);
    public bool IsMailRuleEditorCreateArmed =>
        IsMailRuleEditorCreateAvailable && ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorCreate);
    public bool IsMailRuleEditorCopyAvailable =>
        heldMailRuleEditor is { OriginallyAttached: true, ExplicitNewOrigin: false,
            SelectedPersistedId: { } selectedId, SelectedPersistedBase: { } original } held &&
        held.UserRevision != attemptedHeldMailRuleCopyRevision &&
        held.UserRevision != attemptedHeldMailRuleRebaseRevision &&
        !string.IsNullOrWhiteSpace(held.PersistedDocumentFingerprint) &&
        IsUnscopedLocalCopySource(original) &&
        string.Equals(original.Id, selectedId, StringComparison.Ordinal) &&
        loadedMailRuleSnapshotKnown &&
        loadedMailRuleSnapshot is { Rules: { } currentRules } &&
        currentRules.Count(rule =>
            string.Equals(rule.Id, selectedId, StringComparison.Ordinal)) == 1 &&
        currentRules.Any(rule =>
            string.Equals(rule.Id, selectedId, StringComparison.Ordinal) &&
            SameExactMailRule(rule, original));
    public bool IsMailRuleEditorCopyArmed =>
        IsMailRuleEditorCopyAvailable && ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorCopy);
    public bool IsMailRuleEditorRebaseAvailable =>
        IsMailRuleEditorCopyAvailable && heldMailRuleEditor is { } held &&
        HasUnpublishedMailRuleEditorValues(held with { Disposition = MailRuleEditorDisposition.Attached });
    public bool IsMailRuleEditorRebaseArmed =>
        IsMailRuleEditorRebaseAvailable && ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorRebase);
    public bool IsMailRuleEditorEditable => heldMailRuleEditor is null;
    private MailRuleDefinition? PresentedFutureMailRule =>
        (heldMailRuleEditor?.SelectedPersistedBase ?? SelectedMailRule?.Rule) is
            { MatchField: MailRuleMatchField.ExactFutureListId } future ? future : null;
    public bool IsFutureMailRuleIntentVisible => PresentedFutureMailRule is not null;
    public bool IsLegacyMailRuleEditorVisible => !IsFutureMailRuleIntentVisible;
    public bool IsLegacyMailRuleEditorEditable => IsMailRuleEditorEditable && IsLegacyMailRuleEditorVisible;
    public string FutureMailRuleIntentHeading => ShellLocalization["mail.rules.future.heading"].Text;
    public string FutureMailRuleIntentHelp => ShellLocalization["mail.rules.future.help"].Text;
    public string FutureMailRuleManagementHelp => ShellLocalization["mail.future-routing.settings-help"].Text;
    public string FutureMailRuleIntentScope => PresentedFutureMailRule?.FutureListRoutingScope is { } scope
        ? scope.ObservedListId + Environment.NewLine + scope.SourceFolderProviderPath + " → " + scope.DestinationFolderProviderPath
        : ShellLocalization["mail.rules.future.scope-unavailable"].Text;
    private static bool IsLegacyMailRuleDraft(MailRuleEditorDraft draft) =>
        draft.MatchField is >= MailRuleMatchField.From and <= MailRuleMatchField.AnyText;
    public string MailRuleEditorReviewStatus
    {
        get
        {
            if (heldMailRuleEditor is not { } held) return string.Empty;
            if (IsMailRuleEditorCreateAvailable)
                return "An explicitly started New Rule draft is held while saved rules are reviewed. An earlier action may have saved. Ordinary Save is paused. You may review a separate create-as-new choice, or keep or discard this draft.";
            if (IsMailRuleEditorRebaseAvailable)
                return "An originally attached, unscoped local rule draft is held. Its saved source row is unchanged, but an earlier action may have saved. Ordinary Save is paused. Review a same-ID rebase or separate all-account copy, or keep or discard the draft.";
            if (IsMailRuleEditorCopyAvailable)
                return "An originally attached, unscoped local rule draft is held. Its saved source row is unchanged, but an earlier action may have saved. Ordinary Save is paused. Review a separate all-account copy, or keep or discard the draft.";
            if (held.ExplicitNewOrigin && held.UserRevision == attemptedHeldMailRuleCreateRevision)
                return "A create-as-new attempt was made from this draft. It may have saved; review the current rules before discarding the held copy. This draft cannot create another rule.";
            if (held.UserRevision == attemptedHeldMailRuleCopyRevision)
                return "A copy-as-new attempt was made from this attached draft. It may have saved; review current rules before discarding the held copy. This draft cannot make another copy.";
            if (held.UserRevision == attemptedHeldMailRuleRebaseRevision)
                return "A same-ID rebase attempt was made from this attached draft. It may have saved; review current rules before discarding the held copy. This draft cannot retry or make a new copy.";
            return "A rule draft is held in this window while saved rules are reviewed. An earlier action may have saved. Ordinary Save is paused. Keep this draft, or deliberately discard it to show the current saved rules. A held edit of a saved or imported rule still needs separate rebase or copy review.";
        }
    }

    private void RecordUserMailRuleEditorIntent(Func<bool>? current = null)
    {
        if (current?.Invoke() == false) return;
        if (heldMailRuleEditor is { } held)
        {
            // A late two-way binding notification cannot replace the held owner.
            RestoreHeldMailRuleEditorPresentation(held, current);
            return;
        }
        var revision = Interlocked.Increment(ref mailRuleEditorUserRevision);
        lastUserMailRuleEditorIntent = CaptureMailRuleEditorOwner(revision);
    }

    private MailRuleEditorOwner CaptureMailRuleEditorOwner(long revision)
    {
        var selected = SelectedMailRule;
        var fingerprint = loadedMailRuleSnapshotKnown ? loadedMailRuleSnapshot?.Fingerprint : null;
        var draft = CaptureMailRuleEditorDraft();
        var previous = lastUserMailRuleEditorIntent;
        // Typing into the same attached row should not scan the persisted rule
        // document on every character. A reload replaces the view-row object.
        if (selected is not null && ReferenceEquals(selected, lastObservedMailRuleEditorSelection) &&
            previous is { Disposition: MailRuleEditorDisposition.Attached } &&
            string.Equals(previous.SelectedPersistedId, selected.Id, StringComparison.Ordinal) &&
            string.Equals(previous.PersistedDocumentFingerprint, fingerprint, StringComparison.Ordinal))
            return previous with { UserRevision = revision, Draft = draft };

        MailRuleDefinition[] persistedMatches = selected is null || !loadedMailRuleSnapshotKnown
            ? []
            : loadedMailRuleSnapshot?.Rules
                .Where(rule => string.Equals(rule.Id, selected.Id, StringComparison.Ordinal))
                .ToArray() ?? [];
        var disposition = selected is null
            ? MailRuleEditorDisposition.NewDraft
            : MailRules.Count(rule => ReferenceEquals(rule, selected)) == 1 && persistedMatches.Length == 1
                ? MailRuleEditorDisposition.Attached
                : MailRuleEditorDisposition.ReviewRequired;
        lastObservedMailRuleEditorSelection = selected;
        return new MailRuleEditorOwner(
            revision,
            disposition,
            selected?.Id,
            fingerprint,
            persistedMatches.Length == 1 ? SnapshotMailRuleBase(persistedMatches[0]) : null,
            draft,
            selected is null && mailRuleEditorExplicitNewDraft,
            disposition == MailRuleEditorDisposition.Attached);
    }

    private static bool HasUnpublishedMailRuleEditorValues(MailRuleEditorOwner owner)
    {
        if (owner.Disposition != MailRuleEditorDisposition.Attached ||
            owner.SelectedPersistedBase is not { } persisted) return true;
        var draft = owner.Draft;
        if (!string.Equals(draft.Name, persisted.Name, StringComparison.Ordinal) ||
            draft.MatchField != persisted.MatchField ||
            !string.Equals(draft.Pattern, persisted.Pattern, StringComparison.Ordinal) ||
            draft.ActionKind != persisted.ActionKind ||
            draft.StopProcessing != persisted.StopProcessing ||
            draft.IsEnabled != persisted.IsEnabled)
            return true;

        var activeTarget = persisted.ActionKind switch
        {
            MailRuleActionKind.MoveToFolder => draft.MoveTarget,
            MailRuleActionKind.ApplyLabel => draft.LabelTarget,
            _ => null
        };
        if (persisted.ActionKind is not (MailRuleActionKind.MoveToFolder or MailRuleActionKind.ApplyLabel))
            return false;
        return !string.Equals(activeTarget?.Id, persisted.TargetId, StringComparison.Ordinal) ||
            !string.Equals(activeTarget?.AccountId, persisted.TargetAccountId, StringComparison.Ordinal) ||
            !string.Equals(activeTarget?.Name, persisted.TargetName, StringComparison.Ordinal) ||
            !string.Equals(activeTarget?.ProviderPath, persisted.TargetProviderPath, StringComparison.Ordinal);
    }

    private long UnchangedMailRuleEditorRevision()
    {
        var owner = lastUserMailRuleEditorIntent;
        return owner is { Disposition: MailRuleEditorDisposition.Attached } &&
            owner.UserRevision > consumedMailRuleEditorRevision &&
            !HasUnpublishedMailRuleEditorValues(owner)
                ? owner.UserRevision
                : 0;
    }

    private bool ProtectUnpublishedMailRuleEditorSelection(MailRuleViewModel? value, Func<bool> current)
    {
        if (!current()) return true;
        if (heldMailRuleEditor is not null ||
            lastUserMailRuleEditorIntent is not { } owner ||
            owner.UserRevision <= consumedMailRuleEditorRevision ||
            !HasUnpublishedMailRuleEditorValues(owner)) return false;

        if (owner.Disposition == MailRuleEditorDisposition.Attached &&
            lastObservedMailRuleEditorSelection is { } selected &&
            MailRules.Count(rule => ReferenceEquals(rule, selected)) == 1 &&
            string.Equals(owner.PersistedDocumentFingerprint,
                loadedMailRuleSnapshot?.Fingerprint, StringComparison.Ordinal) &&
            TryResolveMailRuleEditorTargets(owner.Draft, out var moveTarget, out var labelTarget))
        {
            if (value is null || ReferenceEquals(value, selected))
            {
                if (value is null && !ProjectMailRulesEditorSelection(selected, current)) return true;
                if (current()) ProjectMailRuleEditorDraft(owner.Draft, moveTarget, labelTarget, current);
                return true;
            }
        }

        if (value is null) return false; // Collection clearing is reconciled at the owning load commit.
        HoldMailRuleEditorDraft(owner, current); // An unproven row switch cannot replace an unpublished draft.
        return true;
    }

    private MailRuleEditorOwner? EditorIntentToPreserve(
        long consumedThroughRevision, bool preserveConsumedForReview = false)
    {
        if (heldMailRuleEditor is { } held) return held;
        var owner = lastUserMailRuleEditorIntent;
        var threshold = preserveConsumedForReview
            ? consumedThroughRevision
            : Math.Max(consumedThroughRevision, consumedMailRuleEditorRevision);
        return owner is not null && owner.UserRevision > threshold ? owner : null;
    }

    private void ReconcileMailRuleEditorAfterLoad(MailRuleEditorOwner? candidate, Func<bool>? sourceOwner = null)
    {
        var current = CaptureMailRulesEditorProjectionCurrent(sourceOwner);
        if (!current()) return;
        if (candidate is null) return;
        if (heldMailRuleEditor is { } held)
        {
            HoldMailRuleEditorDraft(held, current);
            return;
        }
        // A synchronous projection is the current commit boundary. If a newer
        // callback entered before it, keep that newer immutable owner instead.
        if (lastUserMailRuleEditorIntent is { } latest &&
            latest.UserRevision > candidate.UserRevision)
            candidate = latest;

        var selectedId = candidate.SelectedPersistedId;
        MailRuleViewModel[] matchingViews = selectedId is null
            ? []
            : MailRules.Where(rule => string.Equals(rule.Id, selectedId, StringComparison.Ordinal)).ToArray();
        if (candidate.Disposition == MailRuleEditorDisposition.Attached &&
            loadedMailRuleSnapshotKnown &&
            string.Equals(candidate.PersistedDocumentFingerprint,
                loadedMailRuleSnapshot?.Fingerprint, StringComparison.Ordinal) &&
            selectedId is not null &&
            loadedMailRuleSnapshot?.Rules.Count(rule =>
                string.Equals(rule.Id, selectedId, StringComparison.Ordinal)) == 1 &&
            matchingViews.Length == 1 &&
            TryResolveMailRuleEditorTargets(candidate.Draft, out var moveTarget, out var labelTarget))
        {
            var selected = matchingViews[0];
            // Publish the expected row before setting the two-way selection so
            // a reentrant setter callback can restore this draft, not project
            // the persisted row over it. An unrelated row callback detaches it.
            lastObservedMailRuleEditorSelection = selected;
            lastUserMailRuleEditorIntent = candidate;
            if (ProjectMailRulesEditorSelection(selected, current) && current() && heldMailRuleEditor is null)
                ProjectMailRuleEditorDraft(candidate.Draft, moveTarget, labelTarget, current);
            return;
        }

        HoldMailRuleEditorDraft(candidate, current);
    }

    private void ReconcileMailRuleEditorTargetsAfterRefresh(Func<bool>? mayContinue = null)
    {
        if (mayContinue?.Invoke() == false) return;
        if (heldMailRuleEditor is { } held)
        {
            RestoreHeldMailRuleEditorPresentation(held, mayContinue);
            return;
        }
        if (lastUserMailRuleEditorIntent is not { } owner ||
            owner.UserRevision <= consumedMailRuleEditorRevision) return;
        if (owner.Disposition == MailRuleEditorDisposition.Attached &&
            ReferenceEquals(SelectedMailRule, lastObservedMailRuleEditorSelection) &&
            SelectedMailRule is { } selected &&
            MailRules.Count(rule => ReferenceEquals(rule, selected)) == 1 &&
            string.Equals(owner.PersistedDocumentFingerprint,
                loadedMailRuleSnapshot?.Fingerprint, StringComparison.Ordinal) &&
            TryResolveMailRuleEditorTargets(owner.Draft, out var moveTarget, out var labelTarget))
        {
            ProjectMailRuleEditorDraft(owner.Draft, moveTarget, labelTarget, mayContinue);
            return;
        }
        HoldMailRuleEditorDraft(owner, mayContinue);
    }

    private bool TryResolveMailRuleEditorTargets(
        MailRuleEditorDraft draft,
        out FolderMoveTargetViewModel? moveTarget,
        out LabelCategoryTargetViewModel? labelTarget)
    {
        var moveIdentity = draft.MoveTarget;
        var labelIdentity = draft.LabelTarget;
        moveTarget = moveIdentity is null ? null : MoveTargets.FirstOrDefault(target =>
            string.Equals(target.FolderId, moveIdentity.Id, StringComparison.Ordinal) &&
            string.Equals(target.AccountId, moveIdentity.AccountId, StringComparison.Ordinal) &&
            string.Equals(target.Name, moveIdentity.Name, StringComparison.Ordinal) &&
            string.Equals(target.ProviderPath, moveIdentity.ProviderPath, StringComparison.Ordinal));
        labelTarget = labelIdentity is null ? null : LabelTargets.FirstOrDefault(target =>
            string.Equals(target.Id, labelIdentity.Id, StringComparison.Ordinal) &&
            string.Equals(target.AccountId, labelIdentity.AccountId, StringComparison.Ordinal) &&
            string.Equals(target.Name, labelIdentity.Name, StringComparison.Ordinal) &&
            string.Equals(target.ProviderPath, labelIdentity.ProviderPath, StringComparison.Ordinal));
        return (moveIdentity is null || moveTarget is not null) &&
            (labelIdentity is null || labelTarget is not null);
    }

    private void ProjectMailRuleEditorDraft(
        MailRuleEditorDraft draft,
        FolderMoveTargetViewModel? moveTarget,
        LabelCategoryTargetViewModel? labelTarget,
        Func<bool>? sourceOwner = null)
    {
        var current = CaptureMailRulesEditorProjectionCurrent(sourceOwner);
        if (!ProjectMailRuleEditorField(ref mailRuleName, draft.Name, nameof(MailRuleName), current,
                _ => NotifyRulesSettingsSummariesChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref selectedMailRuleMatchField, draft.MatchField,
                nameof(SelectedMailRuleMatchField), current,
                _ => NotifyRulesSettingsSummariesChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref mailRulePattern, draft.Pattern, nameof(MailRulePattern), current,
                _ => NotifyRulesSettingsSummariesChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref selectedMailRuleActionKind, draft.ActionKind,
                nameof(SelectedMailRuleActionKind), current,
                _ => NotifyMailRuleActionKindChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref mailRuleStopProcessing, draft.StopProcessing,
                nameof(MailRuleStopProcessing), current,
                _ => NotifyRulesSettingsSummariesChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref mailRuleIsEnabled, draft.IsEnabled,
                nameof(MailRuleIsEnabled), current,
                _ => NotifyRulesSettingsSummariesChanged(current))) return;
        if (!ProjectMailRuleEditorField(ref selectedRuleMoveTarget, moveTarget,
                nameof(SelectedRuleMoveTarget), current)) return;
        _ = ProjectMailRuleEditorField(ref selectedRuleLabelTarget, labelTarget,
            nameof(SelectedRuleLabelTarget), current);
    }

    private bool ProjectMailRuleEditorField<T>(
        ref T field, T value, string propertyName,
        Func<bool> current, Action<T>? projectedChanged = null) =>
        TrySetFolderProjectionField(ref field, value, propertyName, current, projectedChanged);

    private void HoldMailRuleEditorDraft(MailRuleEditorOwner source, Func<bool>? mayContinue = null)
    {
        var hadContinuation = mayContinue is not null;
        mayContinue = CaptureMailRulesEditorProjectionCurrent(mayContinue);
        if (!mayContinue()) return;
        // The persisted row may have changed, disappeared, or become unreadable.
        // Retain the original ID/base and full scalar draft without reattaching.
        var held = source with { Disposition = MailRuleEditorDisposition.DetachedForReview };
        heldMailRuleEditor = held;
        armedMailRuleEditorDiscard = null;
        armedMailRuleEditorCreate = null;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorRebase = null;
        // A guarded folder flight must finish its scalar owner transition
        // before the token notification can reenter account selection. Null
        // callers retain the original notification/assignment order below.
        if (hadContinuation)
        {
            lastUserMailRuleEditorIntent = held;
            lastObservedMailRuleEditorSelection = null;
            mailRuleEditorExplicitNewDraft = false;
        }
        RotateNativeHeldMailRuleActionToken();
        if (mayContinue?.Invoke() == false) return;
        lastUserMailRuleEditorIntent = held;
        lastObservedMailRuleEditorSelection = null;
        mailRuleEditorExplicitNewDraft = false;
        RestoreHeldMailRuleEditorPresentation(held, mayContinue);
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorHeldForReview));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorCreateAvailable));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorCopyAvailable));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseAvailable));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(IsMailRuleEditorEditable));
        if (mayContinue?.Invoke() == false) return;
        OnPropertyChanged(nameof(MailRuleEditorReviewStatus));
        if (mayContinue?.Invoke() == false) return;
        NotifyRulesSettingsSummariesChanged(mayContinue);
    }

    private void RestoreHeldMailRuleEditorPresentation(
        MailRuleEditorOwner held, Func<bool>? sourceOwner = null)
    {
        var current = CaptureMailRulesEditorProjectionCurrent(sourceOwner);
        if (!current()) return;
        _ = TryResolveMailRuleEditorTargets(held.Draft, out var moveTarget, out var labelTarget);
        if (!ProjectMailRulesEditorSelection(null, current)) return;
        if (current()) ProjectMailRuleEditorDraft(held.Draft, moveTarget, labelTarget, current);
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private void RequestDiscardHeldMailRuleEditorDraft()
    {
        if (!CanStartMailRulesEditorAction) return;
        if (heldMailRuleEditor is not { } held) return;
        if (heldMailRuleCreateInFlight || heldMailRuleCopyInFlight || heldMailRuleRebaseInFlight)
        {
            MailRuleStatus = "The preserved rule publication attempt is still settling. Review its result before choosing discard.";
            return;
        }
        armedMailRuleEditorCreate = null;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorRebase = null;
        armedMailRuleEditorDiscard = held;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        MailRuleStatus = "Confirm discard only if you no longer need the preserved unsaved rule draft.";
    }

    [RelayCommand]
    private void CancelDiscardHeldMailRuleEditorDraft()
    {
        armedMailRuleEditorDiscard = null;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        if (heldMailRuleEditor is not null)
            MailRuleStatus = "Preserved rule draft kept for review.";
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private void ConfirmDiscardHeldMailRuleEditorDraft()
    {
        if (!CanStartMailRulesEditorAction) return;
        if (heldMailRuleEditor is null ||
            !ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorDiscard)) return;
        RotateNativeHeldMailRuleActionToken();
        if (!TryBeginMailRulesAction()) return;
        try
        {
            if (heldMailRuleEditor is null ||
                !ReferenceEquals(heldMailRuleEditor, armedMailRuleEditorDiscard)) return;
            heldMailRuleEditor = null;
            armedMailRuleEditorDiscard = null;
            armedMailRuleEditorCreate = null;
            armedMailRuleEditorCopy = null;
            armedMailRuleEditorRebase = null;
            RotateNativeHeldMailRuleActionToken();
            lastUserMailRuleEditorIntent = null;
            lastObservedMailRuleEditorSelection = null;
            mailRuleEditorExplicitNewDraft = false;
            var projectionCurrent = CaptureMailRulesEditorProjectionCurrent();
            var current = MailRules.FirstOrDefault();
            if (current is null)
            {
                // A null-to-null assignment has no callback. Replace the
                // discarded values with neutral, unowned New defaults.
                _ = NewMailRuleCore(projectionCurrent);
            }
            else _ = ProjectMailRulesEditorSelection(current, projectionCurrent, refreshEqual: true);
            if (!projectionCurrent()) return;
            OnPropertyChanged(nameof(IsMailRuleEditorHeldForReview));
            OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorCreateAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorCopyAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorRebaseAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorEditable));
            OnPropertyChanged(nameof(MailRuleEditorReviewStatus));
            NotifyRulesSettingsSummariesChanged();
            MailRuleStatus = "Preserved editor draft discarded by choice. Current saved rules are shown.";
            StatusText = "Preserved rule draft discarded";
            AddAudit("User", "Preserved rule draft discarded", "Explicit two-step choice");
        }
        finally
        {
            mailRulesActionGate.Release();
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private void RequestCreateHeldMailRuleAsNew()
    {
        if (!CanStartMailRulesEditorAction) return;
        if (!IsMailRuleEditorCreateAvailable)
        {
            MailRuleStatus = "This held draft has a saved or unproven origin. Keep it for rebase or copy review; it cannot be created as a new rule here.";
            return;
        }
        armedMailRuleEditorDiscard = null;
        armedMailRuleEditorCreate = heldMailRuleEditor;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorRebase = null;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        MailRuleStatus = "Review the preserved draft and the current saved rules. Confirming creates a separate local rule; an earlier action may already have saved. No mail changes until Apply.";
    }

    [RelayCommand]
    private void CancelCreateHeldMailRuleAsNew()
    {
        armedMailRuleEditorCreate = null;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        if (heldMailRuleEditor is not null)
            MailRuleStatus = "Preserved rule draft kept for review.";
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private Task ConfirmCreateHeldMailRuleAsNewAsync() => TrackMailRulesEditorOriginalAction(
        MailRulesEditorOriginalOperation.CreateHeldAsNew, original => RunMailRulesActionAsync(
            () => CreateHeldMailRuleAsNewCoreAsync(original), originalAction: original));

    private async Task CreateHeldMailRuleAsNewCoreAsync(MailRulesEditorOriginalAction? originalAction = null)
    {
        if (heldMailRuleEditor is not { } held ||
            !ReferenceEquals(held, armedMailRuleEditorCreate) ||
            !IsMailRuleEditorCreateAvailable)
        {
            MailRuleStatus = "The preserved draft create choice changed. Review it again before creating a rule.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RotateNativeHeldMailRuleActionToken();

        var draft = held.Draft;
        if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.Pattern) ||
            !IsLegacyMailRuleDraft(draft) || !Enum.IsDefined(draft.ActionKind))
        {
            MailRuleStatus = "The preserved draft needs a name and match text. Keep it for review; no new rule was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NeedsRuleInput);
            return;
        }

        var proposalBase = TryCaptureMailRulesProposalBase();
        if (proposalBase is null)
        {
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }

        string? targetId = null;
        string? targetName = null;
        string? targetPath = null;
        string? targetAccountId = null;
        if (draft.ActionKind == MailRuleActionKind.MoveToFolder)
        {
            if (draft.MoveTarget is not { } identity ||
                MoveTargets.Count(target =>
                    string.Equals(target.FolderId, identity.Id, StringComparison.Ordinal) &&
                    string.Equals(target.AccountId, identity.AccountId, StringComparison.Ordinal) &&
                    string.Equals(target.Name, identity.Name, StringComparison.Ordinal) &&
                    string.Equals(target.ProviderPath, identity.ProviderPath, StringComparison.Ordinal)) != 1)
            {
                MailRuleStatus = "The preserved destination folder is missing or ambiguous. No new rule was created.";
                RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
                return;
            }
            (targetId, targetName, targetPath, targetAccountId) =
                (identity.Id, identity.Name, identity.ProviderPath, identity.AccountId);
        }
        else if (draft.ActionKind == MailRuleActionKind.ApplyLabel)
        {
            if (draft.LabelTarget is not { } identity ||
                LabelTargets.Count(target =>
                    string.Equals(target.Id, identity.Id, StringComparison.Ordinal) &&
                    string.Equals(target.AccountId, identity.AccountId, StringComparison.Ordinal) &&
                    string.Equals(target.Name, identity.Name, StringComparison.Ordinal) &&
                    string.Equals(target.ProviderPath, identity.ProviderPath, StringComparison.Ordinal)) != 1)
            {
                MailRuleStatus = "The preserved label or category is missing or ambiguous. No new rule was created.";
                RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
                return;
            }
            (targetId, targetName, targetPath, targetAccountId) =
                (identity.Id, identity.Name, identity.ProviderPath, identity.AccountId);
        }

        var rules = proposalBase.Value.Snapshot?.Rules.ToList() ?? new List<MailRuleDefinition>();
        if (rules.Any(rule => string.IsNullOrWhiteSpace(rule.Id) ||
                              string.IsNullOrWhiteSpace(rule.Name) || rule.Order <= 0) ||
            rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != rules.Count ||
            rules.Select(rule => rule.Order).Distinct().Count() != rules.Count ||
            rules.Any(rule => rule.Order == int.MaxValue))
        {
            MailRuleStatus = "The saved rule identities or order need review. No new rule was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        var saved = new MailRuleDefinition(
            Id: $"rule-{Guid.NewGuid():N}",
            Name: draft.Name.Trim(),
            Order: NextPersistedMailRuleOrder(rules),
            IsEnabled: draft.IsEnabled,
            MatchField: draft.MatchField,
            Pattern: draft.Pattern.Trim(),
            ActionKind: draft.ActionKind,
            TargetId: targetId,
            TargetName: targetName,
            TargetProviderPath: targetPath,
            TargetAccountId: targetAccountId,
            StopProcessing: draft.StopProcessing);
        // This owner was captured by explicit New with no persisted base. A
        // matching trigger/action could be the earlier write that prompted the
        // hold, even when its display name or enabled state now differs.
        if (rules.Any(rule => rule.MatchField == saved.MatchField &&
                              string.Equals(rule.Pattern.Trim(), saved.Pattern,
                                  StringComparison.OrdinalIgnoreCase) &&
                              rule.ActionKind == saved.ActionKind &&
                              (saved.ActionKind is MailRuleActionKind.MarkRead or MailRuleActionKind.Flag ||
                               string.Equals(rule.TargetId, saved.TargetId, StringComparison.Ordinal) &&
                               string.Equals(rule.TargetAccountId, saved.TargetAccountId, StringComparison.Ordinal))) ||
            rules.Any(rule => string.Equals(rule.Id, saved.Id, StringComparison.Ordinal)))
        {
            MailRuleStatus = "A saved rule may already perform this action for the same match, or its identity is ambiguous. Review the saved list; no new rule was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        rules.Add(saved);
        // One held revision gets one create attempt. The file write can be
        // uncertain after an exception, so later reloads must not re-arm it.
        attemptedHeldMailRuleCreateRevision = held.UserRevision;
        armedMailRuleEditorCreate = null;
        armedMailRuleEditorDiscard = null;
        heldMailRuleCreateInFlight = true;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorCreateAvailable));
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        OnPropertyChanged(nameof(MailRuleEditorReviewStatus));
        MailRulesSaveOutcome outcome;
        try
        {
            outcome = await SaveAndReloadMailRulesAsync(
                proposalBase.Value, rules, [saved.Id], CancellationToken.None, held.UserRevision, originalAction, saved.Id);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            MailRuleStatus = "The create attempt could not be confirmed. It will not retry from this held draft; review the saved rules before discarding it.";
            StatusText = "Preserved rule create unconfirmed";
            AddAudit("TAPAL", "Preserved rule create unconfirmed", exception.GetType().Name);
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }
        finally
        {
            heldMailRuleCreateInFlight = false;
            armedMailRuleEditorDiscard = null;
            OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        }
        if (!outcome.Saved)
        {
            MailRuleStatus = "The create attempt was not confirmed. It will not retry from this held draft; review the saved rules before discarding it.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.SaveAcknowledged);
        AddAudit("User", "Preserved rule created as new", "Explicit held New Rule draft");
        await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
        try
        {
            if (outcome.ReloadGeneration != Volatile.Read(ref mailRulesLoadGeneration) ||
                !loadedMailRuleSnapshotKnown ||
                heldMailRuleEditor is not { } current ||
                current.UserRevision != held.UserRevision || current.Draft != held.Draft ||
                loadedMailRuleSnapshot?.Rules.Count(rule =>
                    string.Equals(rule.Id, saved.Id, StringComparison.Ordinal) && rule == saved) != 1)
            {
                MailRuleStatus = "The new rule was saved, but its current row could not be verified. The preserved draft remains held for review.";
                return;
            }
            var visible = MailRules.Where(rule =>
                string.Equals(rule.Id, saved.Id, StringComparison.Ordinal)).ToArray();
            if (visible.Length != 1)
            {
                MailRuleStatus = "The new rule was saved, but its visible row could not be verified. The preserved draft remains held for review.";
                return;
            }

            heldMailRuleEditor = null;
            armedMailRuleEditorDiscard = null;
            armedMailRuleEditorCopy = null;
            armedMailRuleEditorRebase = null;
            RotateNativeHeldMailRuleActionToken();
            lastUserMailRuleEditorIntent = null;
            lastObservedMailRuleEditorSelection = null;
            mailRuleEditorExplicitNewDraft = false;
            if (!ProjectMailRulesEditorSelection(visible[0])) return;
            OnPropertyChanged(nameof(IsMailRuleEditorHeldForReview));
            OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorCreateAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorCopyAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorRebaseAvailable));
            OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
            OnPropertyChanged(nameof(IsMailRuleEditorEditable));
            OnPropertyChanged(nameof(MailRuleEditorReviewStatus));
            NotifyRulesSettingsSummariesChanged();
            MailRuleStatus = $"Created a separate rule: {saved.Name}";
            StatusText = "Preserved rule created as new";
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }

    private bool CanSaveCurrentMailRuleEditor(MailRulesProposalBase proposalBase)
    {
        var owner = lastUserMailRuleEditorIntent;
        if (owner is null || owner.Draft != CaptureMailRuleEditorDraft()) return false;

        var selected = SelectedMailRule;
        if (selected is null)
            return mailRuleEditorExplicitNewDraft &&
                owner.Disposition == MailRuleEditorDisposition.NewDraft &&
                owner.SelectedPersistedId is null;

        if (owner.Disposition != MailRuleEditorDisposition.Attached ||
            !ReferenceEquals(selected, lastObservedMailRuleEditorSelection) ||
            !string.Equals(owner.SelectedPersistedId, selected.Id, StringComparison.Ordinal) ||
            !string.Equals(owner.PersistedDocumentFingerprint,
                proposalBase.Snapshot?.Fingerprint, StringComparison.Ordinal) ||
            owner.SelectedPersistedBase is null ||
            MailRules.Count(rule => ReferenceEquals(rule, selected)) != 1)
            return false;

        return proposalBase.Snapshot?.Rules.Count(rule =>
            string.Equals(rule.Id, selected.Id, StringComparison.Ordinal)) == 1;
    }

    private MailRuleEditorDraft CaptureMailRuleEditorDraft()
    {
        var moveTarget = SelectedRuleMoveTarget;
        var labelTarget = SelectedRuleLabelTarget;
        return new MailRuleEditorDraft(
            MailRuleName,
            SelectedMailRuleMatchField,
            MailRulePattern,
            SelectedMailRuleActionKind,
            MailRuleStopProcessing,
            MailRuleIsEnabled,
            moveTarget is null ? null : new MailRuleEditorTarget(
                moveTarget.FolderId, moveTarget.AccountId, moveTarget.Name, moveTarget.ProviderPath),
            labelTarget is null ? null : new MailRuleEditorTarget(
                labelTarget.Id, labelTarget.AccountId, labelTarget.Name, labelTarget.ProviderPath));
    }

    private static MailRuleDefinition SnapshotMailRuleBase(MailRuleDefinition rule) =>
        MailRuleRawDescriptions.Copy(rule);

    private static bool IsUnscopedLocalCopySource(MailRuleDefinition rule)
    {
        if (rule.MatchField == MailRuleMatchField.ExactFutureListId || rule.FutureListRoutingScope is not null) return false;
        if (!rule.Id.StartsWith("rule-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(rule.Id["rule-".Length..], "N", out var id) ||
            id == Guid.Empty || !string.Equals(rule.Id, $"rule-{id:N}", StringComparison.Ordinal))
            return false;
        return rule.MatchAccountId is null && rule.MatchFolderIds is null &&
            rule.ThunderbirdImportRunFingerprint is null &&
            rule.ThunderbirdImportCreationToken is null && !rule.ThunderbirdImportCustody;
    }

    private static bool SameExactMailRule(MailRuleDefinition left, MailRuleDefinition right) =>
        MailRuleRawDescriptions.SameExact(left, right);

}
