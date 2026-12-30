// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private bool HasUnstoredMailRulesEditorRawRequest => MailRulesEditorRawIngressDescriptions()
        .GroupBy(item => item.Field).Select(group => group.MaxBy(item => item.HistoricalRawIntentRevision)!)
        .Any(item => !item.FieldStored && !RequestedMailRuleFieldMatchesBacking(item));

    private bool RequestedMailRuleFieldMatchesBacking(MailRulesEditorRequestedInput item)
    {
        var current = CaptureMailRuleEditorDraft();
        return item.Field switch
        {
            MailRulesEditorRawField.Name => item.RequestedDraft.Name == current.Name,
            MailRulesEditorRawField.MatchField => item.RequestedDraft.MatchField == current.MatchField,
            MailRulesEditorRawField.Pattern => item.RequestedDraft.Pattern == current.Pattern,
            MailRulesEditorRawField.ActionKind => item.RequestedDraft.ActionKind == current.ActionKind,
            MailRulesEditorRawField.StopProcessing => item.RequestedDraft.StopProcessing == current.StopProcessing,
            MailRulesEditorRawField.IsEnabled => item.RequestedDraft.IsEnabled == current.IsEnabled,
            MailRulesEditorRawField.MoveTarget => item.RequestedDraft.MoveTarget == current.MoveTarget,
            MailRulesEditorRawField.LabelTarget => item.RequestedDraft.LabelTarget == current.LabelTarget,
            MailRulesEditorRawField.Selection => item.RequestedSelectedRule is null ? selectedMailRule is null :
                selectedMailRule is { } row && SameExactMailRule(item.RequestedSelectedRule, row.Rule),
            _ => false
        };
    }

    private bool CanStartMailRulesEditorAction => CanEnterMailRulesEditorOriginalAction &&
        !mailRulesEditorRecoveryBusy && !HasUnsettledMailRulesEditorOriginalOwners &&
        !HasUnsettledMailRulesEditorRecoveryOperations;
    // The Settings row keeps Check visible; this only reveals the contextual
    // help and less-needed actions when input or a checked result exists.
    public bool IsMailRulesEditorRecoveryVisible => mailRulesEditorUnfinishedWorkService is not null &&
        (mailRulesEditorRawDirty || mailRulesEditorRecoveryStatusKey.Length != 0 || mailRulesEditorBoundCheckpoint is not null);
    public string MailRulesEditorRecoveryCheckLabel => ShellLocalization["settings.unfinished-work.action.check"].Text;
    public string MailRulesEditorRecoveryKeepLabel => ShellLocalization["settings.unfinished-work.action.keep"].Text;
    public string MailRulesEditorRecoveryResumeLabel => ShellLocalization["settings.unfinished-work.action.resume"].Text;
    public string MailRulesEditorRecoveryDiscardLabel => ShellLocalization["settings.unfinished-work.action.discard"].Text;
    public string MailRulesEditorRecoveryHelpText => ShellLocalization["settings.rules.unfinished-work.help"].Text;
    public string MailRulesEditorRecoveryStatus => ShellLocalization["settings.rules.unfinished-work.status." +
        (mailRulesEditorRecoveryStatusKey.Length == 0 ? "ready" : mailRulesEditorRecoveryStatusKey)].Text;

    private bool NotifyMailRulesEditorRecovery(Func<bool>? continuation = null)
    {
        var context = mailRulesEditorContextRevision; var raw = mailRulesEditorRawIntentOrdinal;
        var language = LocalizationCaptionRevision; var action = mailRulesEditorActionOrdinal;
        var snapshot = mailRulesEditorRecovery?.Current; var busy = mailRulesEditorRecoveryBusy;
        bool Current() => continuation?.Invoke() != false && CanPresentMailRulesEditorRecovery &&
            context == mailRulesEditorContextRevision && raw == mailRulesEditorRawIntentOrdinal &&
            language == LocalizationCaptionRevision && action == mailRulesEditorActionOrdinal &&
            ReferenceEquals(snapshot, mailRulesEditorRecovery?.Current) && busy == mailRulesEditorRecoveryBusy;
        foreach (var name in new[] { nameof(IsMailRulesEditorRecoveryVisible), nameof(MailRulesEditorRecoveryStatus),
            nameof(MailRulesEditorRecoveryCheckLabel), nameof(MailRulesEditorRecoveryKeepLabel),
            nameof(MailRulesEditorRecoveryResumeLabel), nameof(MailRulesEditorRecoveryDiscardLabel),
            nameof(MailRulesEditorRecoveryHelpText) })
        {
            if (!Current()) return false;
            OnPropertyChanged(name);
        }
        foreach (IRelayCommand command in new IRelayCommand[] { CheckMailRulesEditorDraftCommand, KeepMailRulesEditorDraftCommand,
            ResumeMailRulesEditorDraftCommand, DiscardMailRulesEditorDraftCommand,
            NewMailRuleCommand, RequestDiscardHeldMailRuleEditorDraftCommand, ConfirmDiscardHeldMailRuleEditorDraftCommand,
            RequestCreateHeldMailRuleAsNewCommand, RequestCopyHeldMailRuleAsNewCommand, RequestRebaseHeldMailRuleCommand,
            SaveMailRuleCommand, DeleteMailRuleCommand, MoveMailRuleUpCommand, MoveMailRuleDownCommand,
            ApplyMailRulesCommand, ImportMailRulesCommand, ConfirmCreateHeldMailRuleAsNewCommand,
            ConfirmCopyHeldMailRuleAsNewCommand, ConfirmRebaseHeldMailRuleCommand })
        {
            if (!Current()) return false;
            command.NotifyCanExecuteChanged();
        }
        return Current();
    }
}
