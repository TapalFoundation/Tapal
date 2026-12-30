using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private void RequestCopyHeldMailRuleAsNew()
    {
        if (!CanStartMailRulesEditorAction) return;
        if (!IsMailRuleEditorCopyAvailable)
        {
            MailRuleStatus = "This held draft has a scoped, imported, changed, or unproven source. Keep it for separate rebase or copy review.";
            return;
        }
        armedMailRuleEditorDiscard = null;
        armedMailRuleEditorCreate = null;
        armedMailRuleEditorRebase = null;
        armedMailRuleEditorCopy = heldMailRuleEditor;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        MailRuleStatus = "Review the unchanged source row and current saved rules. Confirming makes a separate rule for all visible accounts; an earlier action may already have saved. No mail changes until Apply.";
    }

    [RelayCommand]
    private void CancelCopyHeldMailRuleAsNew()
    {
        armedMailRuleEditorCopy = null;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        if (heldMailRuleEditor is not null)
            MailRuleStatus = "Preserved rule draft kept for review.";
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private Task ConfirmCopyHeldMailRuleAsNewAsync() => TrackMailRulesEditorOriginalAction(
        MailRulesEditorOriginalOperation.CopyHeldAsNew, original => RunMailRulesActionAsync(
            () => CopyHeldMailRuleAsNewCoreAsync(original), originalAction: original));

    private async Task CopyHeldMailRuleAsNewCoreAsync(MailRulesEditorOriginalAction? originalAction = null)
    {
        if (heldMailRuleEditor is not { } held ||
            !ReferenceEquals(held, armedMailRuleEditorCopy) ||
            !IsMailRuleEditorCopyAvailable ||
            held.SelectedPersistedId is not { } sourceId ||
            held.SelectedPersistedBase is not { } original)
        {
            MailRuleStatus = "The preserved draft copy choice changed. Review its saved source again before making a copy.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RotateNativeHeldMailRuleActionToken();
        var draft = held.Draft;
        if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.Pattern) ||
            !IsLegacyMailRuleDraft(draft) || !Enum.IsDefined(draft.ActionKind))
        {
            MailRuleStatus = "The preserved draft needs a name and match text. No copy was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NeedsRuleInput);
            return;
        }

        var proposalBase = TryCaptureMailRulesProposalBase();
        if (proposalBase is null)
        {
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }

        var rules = proposalBase.Value.Snapshot?.Rules.ToList() ?? new List<MailRuleDefinition>();
        var sourceMatches = rules.Where(rule => string.Equals(rule.Id, sourceId, StringComparison.Ordinal)).ToArray();
        if (sourceMatches.Length != 1 || !SameExactMailRule(sourceMatches[0], original) ||
            rules.Any(rule => string.IsNullOrWhiteSpace(rule.Id) ||
                              string.IsNullOrWhiteSpace(rule.Name) || rule.Order <= 0) ||
            rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != rules.Count ||
            rules.Select(rule => rule.Order).Distinct().Count() != rules.Count ||
            rules.Any(rule => rule.Order == int.MaxValue))
        {
            MailRuleStatus = "The saved source row, rule identities, or order changed. No copy was created; keep the draft for conflict review.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        var pattern = draft.Pattern.Trim();
        if (rules.Any(rule => rule.MatchField == draft.MatchField &&
                              string.Equals(rule.Pattern.Trim(), pattern, StringComparison.OrdinalIgnoreCase)))
        {
            MailRuleStatus = "A current rule already uses this match field and text. Review it before a separate copy; no copy was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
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
                MailRuleStatus = "The preserved destination folder is missing or ambiguous. No copy was created.";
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
                MailRuleStatus = "The preserved label or category is missing or ambiguous. No copy was created.";
                RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
                return;
            }
            (targetId, targetName, targetPath, targetAccountId) =
                (identity.Id, identity.Name, identity.ProviderPath, identity.AccountId);
        }

        var saved = new MailRuleDefinition(
            Id: $"rule-{Guid.NewGuid():N}",
            Name: draft.Name.Trim(),
            Order: NextPersistedMailRuleOrder(rules),
            IsEnabled: draft.IsEnabled,
            MatchField: draft.MatchField,
            Pattern: pattern,
            ActionKind: draft.ActionKind,
            TargetId: targetId,
            TargetName: targetName,
            TargetProviderPath: targetPath,
            TargetAccountId: targetAccountId,
            StopProcessing: draft.StopProcessing);
        if (rules.Any(rule => string.Equals(rule.Id, saved.Id, StringComparison.Ordinal)))
        {
            MailRuleStatus = "The new copy identity is ambiguous. No copy was created.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        rules.Add(saved);
        // A file write may be uncertain after an exception. One held revision
        // gets one copy attempt, even if a later reload cannot show the result.
        attemptedHeldMailRuleCopyRevision = held.UserRevision;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorDiscard = null;
        armedMailRuleEditorRebase = null;
        heldMailRuleCopyInFlight = true;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorCopyAvailable));
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseAvailable));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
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
            MailRuleStatus = "The copy attempt could not be confirmed. It will not retry from this held draft; review saved rules before discarding it.";
            StatusText = "Preserved rule copy unconfirmed";
            AddAudit("TAPAL", "Preserved rule copy unconfirmed", exception.GetType().Name);
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }
        finally
        {
            heldMailRuleCopyInFlight = false;
            armedMailRuleEditorDiscard = null;
            OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        }
        if (!outcome.Saved)
        {
            MailRuleStatus = "The copy attempt was not confirmed. It will not retry from this held draft; review saved rules before discarding it.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.SaveAcknowledged);
        AddAudit("User", "Preserved rule copied as new", "Explicit held attached local rule draft");
        await mailRulesLoadCommitGate.WaitAsync(CancellationToken.None);
        try
        {
            if (outcome.ReloadGeneration != Volatile.Read(ref mailRulesLoadGeneration) ||
                !loadedMailRuleSnapshotKnown ||
                heldMailRuleEditor is not { } current ||
                current.UserRevision != held.UserRevision || current.Draft != held.Draft ||
                !current.OriginallyAttached || current.SelectedPersistedId != sourceId ||
                current.SelectedPersistedBase is not { } currentBase ||
                !SameExactMailRule(currentBase, original) ||
                loadedMailRuleSnapshot?.Rules.Count(rule =>
                    string.Equals(rule.Id, saved.Id, StringComparison.Ordinal) && rule == saved) != 1)
            {
                MailRuleStatus = "The copy was saved, but its current row could not be verified. The preserved draft remains held for review.";
                return;
            }
            var visible = MailRules.Where(rule =>
                string.Equals(rule.Id, saved.Id, StringComparison.Ordinal)).ToArray();
            if (visible.Length != 1)
            {
                MailRuleStatus = "The copy was saved, but its visible row could not be verified. The preserved draft remains held for review.";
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
            MailRuleStatus = $"Created a separate reviewed copy: {saved.Name}";
            StatusText = "Preserved rule copied as new";
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }
}
