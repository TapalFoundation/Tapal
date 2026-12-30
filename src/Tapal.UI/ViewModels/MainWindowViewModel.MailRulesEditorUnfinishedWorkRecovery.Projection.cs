// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Explicit original presentation currentness. A public equal or reentrant
    // request still advances its raw intent and stops this older projection.
    // No ambient scope authorizes a setter or suppresses a public callback.
    private Func<bool> CaptureMailRulesEditorProjectionCurrent(Func<bool>? sourceOwner = null)
    {
        var raw = mailRulesEditorRawIntentOrdinal;
        var context = mailRulesEditorContextRevision;
        var account = selectedAccount;
        var folder = selectedFolder;
        return () => !disposed && !startupShutdownRequested && !mailRulesEditorRecoveryClosed &&
            raw == mailRulesEditorRawIntentOrdinal && context == mailRulesEditorContextRevision &&
            ReferenceEquals(account, selectedAccount) && ReferenceEquals(folder, selectedFolder) &&
            sourceOwner?.Invoke() != false;
    }

    private bool ProjectMailRulesEditorSelection(MailRuleViewModel? value,
        Func<bool>? sourceOwner = null, bool refreshEqual = false)
    {
        var current = CaptureMailRulesEditorProjectionCurrent(sourceOwner);
        var equal = ReferenceEquals(selectedMailRule, value);
        if (!TrySetFolderProjectionField(ref selectedMailRule, value, nameof(SelectedMailRule), current,
                projected => OnMailRulesEditorSelectedRowChanged(projected, userSelection: false, current))) return false;
        // Original deliberate discard/readback also refreshes an equal row.
        // This remains explicit internal projection, not a second user ingress.
        if (equal && refreshEqual && current()) OnMailRulesEditorSelectedRowChanged(value, userSelection: false, current);
        return current();
    }

    private void NotifyMailRulesEditorUserField(Func<bool> current, bool actionKind = false, bool summaries = true)
    {
        if (!current()) return;
        if (actionKind) NotifyMailRuleActionKindChanged(current);
        else if (summaries) NotifyRulesSettingsSummariesChanged(current);
        if (current()) RecordUserMailRuleEditorIntent(current);
    }

    // The original row identity, held-draft, delayed-null and target fallback
    // decisions have one implementation. Its caller explicitly says whether
    // it owns public user ingress or a guarded internal presentation.
    private void OnMailRulesEditorSelectedRowChanged(MailRuleViewModel? value,
        bool userSelection, Func<bool> current)
    {
        if (!current() || ProtectUnpublishedMailRuleEditorSelection(value, current)) return;
        if (!current()) return;
        if (heldMailRuleEditor is { } held && (userSelection || value is not null))
        {
            RestoreHeldMailRuleEditorPresentation(held, current);
            return;
        }
        if (userSelection && value is not null && MailRules.Count(rule => ReferenceEquals(rule, value)) != 1)
        {
            if (lastUserMailRuleEditorIntent is { } owner && owner.UserRevision > consumedMailRuleEditorRevision)
                HoldMailRuleEditorDraft(owner, current);
            else _ = ProjectMailRulesEditorSelection(MailRules.FirstOrDefault(), current);
            return;
        }
        if (userSelection && value is null &&
            lastUserMailRuleEditorIntent is { Disposition: MailRuleEditorDisposition.Attached } attached &&
            attached.UserRevision > consumedMailRuleEditorRevision &&
            lastObservedMailRuleEditorSelection is { } currentRow &&
            MailRules.Count(rule => ReferenceEquals(rule, currentRow)) == 1 &&
            string.Equals(attached.PersistedDocumentFingerprint, loadedMailRuleSnapshot?.Fingerprint, StringComparison.Ordinal) &&
            TryResolveMailRuleEditorTargets(attached.Draft, out var moveTarget, out var labelTarget))
        {
            if (ProjectMailRulesEditorSelection(currentRow, current) && current())
                ProjectMailRuleEditorDraft(attached.Draft, moveTarget, labelTarget, current);
            return;
        }
        if (value is null)
        {
            NotifyRulesSettingsSummariesChanged(current);
            if (userSelection && current()) RecordUserMailRuleEditorIntent(current);
            return;
        }
        var rule = value.Rule;
        if (rule.MatchField == MailRuleMatchField.ExactFutureListId)
        {
            // The full saved description remains selected/recoverable. This is
            // read-only intent, not a user-edited legacy draft or activation.
            mailRuleEditorExplicitNewDraft = false;
            lastObservedMailRuleEditorSelection = value;
            lastUserMailRuleEditorIntent = null;
            consumedMailRuleEditorRevision = mailRuleEditorUserRevision;
            NotifyRulesSettingsSummariesChanged(current);
            return;
        }
        var move = string.IsNullOrWhiteSpace(rule.TargetId) ? SelectedRuleMoveTarget :
            MoveTargets.FirstOrDefault(target => string.Equals(target.FolderId, rule.TargetId, StringComparison.Ordinal)) ?? SelectedRuleMoveTarget;
        var label = string.IsNullOrWhiteSpace(rule.TargetId) ? SelectedRuleLabelTarget :
            LabelTargets.FirstOrDefault(target => string.Equals(target.Id, rule.TargetId, StringComparison.Ordinal)) ?? SelectedRuleLabelTarget;
        var draft = new MailRuleEditorDraft(rule.Name, rule.MatchField, rule.Pattern, rule.ActionKind,
            rule.StopProcessing, rule.IsEnabled, null, null);
        ProjectMailRuleEditorDraft(draft, move, label, current);
        if (!current()) return;
        NotifyRulesSettingsSummariesChanged(current);
        if (userSelection && current())
        {
            mailRuleEditorExplicitNewDraft = false;
            RecordUserMailRuleEditorIntent(current);
        }
    }
}
