using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private void RequestRebaseHeldMailRule()
    {
        if (!CanStartMailRulesEditorAction) return;
        if (!IsMailRuleEditorRebaseAvailable)
        {
            MailRuleStatus = "This held draft has a changed, scoped, imported, or unproven source, or no effective edit. Keep it for separate conflict review.";
            return;
        }
        armedMailRuleEditorDiscard = null;
        armedMailRuleEditorCreate = null;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorRebase = heldMailRuleEditor;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCreateArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorCopyArmed));
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        MailRuleStatus = "Review the held edits and unchanged saved source. Confirming updates that same rule ID; an earlier action may already have saved. No mail changes until Apply.";
    }

    [RelayCommand]
    private void CancelRebaseHeldMailRule()
    {
        armedMailRuleEditorRebase = null;
        RotateNativeHeldMailRuleActionToken();
        OnPropertyChanged(nameof(IsMailRuleEditorRebaseArmed));
        if (heldMailRuleEditor is not null)
            MailRuleStatus = "Preserved rule draft kept for review.";
    }

    [RelayCommand(CanExecute = nameof(CanStartMailRulesEditorAction))]
    private Task ConfirmRebaseHeldMailRuleAsync() => TrackMailRulesEditorOriginalAction(
        MailRulesEditorOriginalOperation.RebaseHeld, original => RunMailRulesActionAsync(
            () => RebaseHeldMailRuleCoreAsync(original), originalAction: original));

    private async Task RebaseHeldMailRuleCoreAsync(MailRulesEditorOriginalAction? originalAction = null)
    {
        if (heldMailRuleEditor is not { } held ||
            !ReferenceEquals(held, armedMailRuleEditorRebase) ||
            !IsMailRuleEditorRebaseAvailable ||
            held.SelectedPersistedId is not { } sourceId ||
            held.SelectedPersistedBase is not { } original)
        {
            MailRuleStatus = "The preserved draft rebase choice changed. Review its saved source again before updating it.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RotateNativeHeldMailRuleActionToken();
        var draft = held.Draft;
        if (string.IsNullOrWhiteSpace(draft.Name) || string.IsNullOrWhiteSpace(draft.Pattern) ||
            !IsLegacyMailRuleDraft(draft) || !Enum.IsDefined(draft.ActionKind))
        {
            MailRuleStatus = "The preserved draft needs a name and match text. No rule was updated.";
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
        var sourceMatches = rules.Select((rule, index) => (rule, index))
            .Where(entry => string.Equals(entry.rule.Id, sourceId, StringComparison.Ordinal)).ToArray();
        if (sourceMatches.Length != 1 || !SameExactMailRule(sourceMatches[0].rule, original) ||
            rules.Any(rule => string.IsNullOrWhiteSpace(rule.Id) ||
                              string.IsNullOrWhiteSpace(rule.Name) || rule.Order <= 0) ||
            rules.Select(rule => rule.Id).Distinct(StringComparer.Ordinal).Count() != rules.Count ||
            rules.Select(rule => rule.Order).Distinct().Count() != rules.Count)
        {
            MailRuleStatus = "The saved source row, rule identities, or order changed. No rebase was made; keep the draft for conflict review.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        var pattern = draft.Pattern.Trim();
        if (rules.Any(rule => !string.Equals(rule.Id, sourceId, StringComparison.Ordinal) &&
                              rule.MatchField == draft.MatchField &&
                              string.Equals(rule.Pattern.Trim(), pattern, StringComparison.OrdinalIgnoreCase)))
        {
            MailRuleStatus = "Another current rule uses this match field and text. No rebase was made; review the conflict.";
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
                MailRuleStatus = "The preserved destination folder is missing or ambiguous. No rule was updated.";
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
                MailRuleStatus = "The preserved label or category is missing or ambiguous. No rule was updated.";
                RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
                return;
            }
            (targetId, targetName, targetPath, targetAccountId) =
                (identity.Id, identity.Name, identity.ProviderPath, identity.AccountId);
        }

        // Keep the same identity, order, and source scope/provenance fields.
        // This slice only admits an unscoped, non-custodied base.
        var saved = sourceMatches[0].rule with
        {
            Name = draft.Name.Trim(),
            IsEnabled = draft.IsEnabled,
            MatchField = draft.MatchField,
            Pattern = pattern,
            ActionKind = draft.ActionKind,
            TargetId = targetId,
            TargetName = targetName,
            TargetProviderPath = targetPath,
            TargetAccountId = targetAccountId,
            StopProcessing = draft.StopProcessing
        };
        if (SameExactMailRule(saved, sourceMatches[0].rule))
        {
            MailRuleStatus = "The reviewed draft has no effective rule change. The saved source remains unchanged.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.NoChange);
            return;
        }

        rules[sourceMatches[0].index] = saved;
        // A file write may be uncertain after an exception. Neither rebase nor
        // copy can be attempted again from this held revision after this point.
        attemptedHeldMailRuleRebaseRevision = held.UserRevision;
        armedMailRuleEditorRebase = null;
        armedMailRuleEditorCopy = null;
        armedMailRuleEditorDiscard = null;
        heldMailRuleRebaseInFlight = true;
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
                proposalBase.Value, rules, [sourceId], CancellationToken.None, held.UserRevision, originalAction);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            MailRuleStatus = "The rebase attempt could not be confirmed. It will not retry from this held draft; review saved rules before discarding it.";
            StatusText = "Preserved rule rebase unconfirmed";
            AddAudit("TAPAL", "Preserved rule rebase unconfirmed", exception.GetType().Name);
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }
        finally
        {
            heldMailRuleRebaseInFlight = false;
            armedMailRuleEditorDiscard = null;
            OnPropertyChanged(nameof(IsMailRuleEditorDiscardArmed));
        }
        if (!outcome.Saved)
        {
            MailRuleStatus = "The rebase attempt was not confirmed. It will not retry from this held draft; review saved rules before discarding it.";
            RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.EditorReviewRequired, reviewRequired: true);
            return;
        }

        RecordNativeRulesDomainOutcome(NativeRulesDomainOutcome.SaveAcknowledged);
        AddAudit("User", "Preserved rule rebased", "Explicit held attached unscoped same-ID edit");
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
                    string.Equals(rule.Id, sourceId, StringComparison.Ordinal) &&
                    SameExactMailRule(rule, saved)) != 1)
            {
                MailRuleStatus = "The rebase was saved, but its current row could not be verified. The preserved draft remains held for review.";
                return;
            }
            var visible = MailRules.Where(rule =>
                string.Equals(rule.Id, sourceId, StringComparison.Ordinal)).ToArray();
            if (visible.Length != 1)
            {
                MailRuleStatus = "The rebase was saved, but its visible row could not be verified. The preserved draft remains held for review.";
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
            MailRuleStatus = $"Updated the reviewed saved rule: {saved.Name}";
            StatusText = "Preserved rule rebased";
        }
        finally
        {
            mailRulesLoadCommitGate.Release();
        }
    }
}
