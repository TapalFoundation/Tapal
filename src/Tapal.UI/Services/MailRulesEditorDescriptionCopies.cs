// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

// The bounded codec validates the complete shape before
// calling these copies. These records describe history only; no selected row,
// issuer, original Task, retry arm, SQL receipt authority or close permission is
// reconstructed. The live and codec callers will use this one product copier.
internal static class MailRulesEditorDescriptionCopies
{
    internal static MailRuleEditorDraft Draft(MailRuleEditorDraft value) => value with
    {
        MoveTarget = value.MoveTarget is { } move ? move with { } : null,
        LabelTarget = value.LabelTarget is { } label ? label with { } : null
    };

    internal static MailRuleEditorOwner Owner(MailRuleEditorOwner value) => value with
    {
        SelectedPersistedBase = value.SelectedPersistedBase is { } rule ? MailRuleRawDescriptions.Copy(rule) : null,
        Draft = Draft(value.Draft)
    };

    internal static IReadOnlyList<MailRuleDefinition> Rules(IReadOnlyList<MailRuleDefinition> values) =>
        Array.AsReadOnly(values.Select(MailRuleRawDescriptions.Copy).ToArray());

    internal static MailRulesDocumentDescription Document(MailRulesDocumentDescription value) => value with
    {
        Rules = value.Rules is { } rules ? Rules(rules) : null
    };

    internal static MailRulesEditorRequestedInput Requested(MailRulesEditorRequestedInput value) => value with
    {
        RequestedDraft = Draft(value.RequestedDraft),
        RequestedSelectedRule = value.RequestedSelectedRule is { } rule ? MailRuleRawDescriptions.Copy(rule) : null,
        BackingBefore = Draft(value.BackingBefore),
        BackingAfter = Draft(value.BackingAfter)
    };

    internal static MailRulesEditorRawInput Raw(MailRulesEditorRawInput value) => value with
    {
        BackingDraft = Draft(value.BackingDraft),
        RawIngress = Array.AsReadOnly(value.RawIngress.Select(Requested).ToArray()),
        SelectedAccount = value.SelectedAccount is { } account ? account with { } : null,
        SelectedRuleDescription = value.SelectedRuleDescription is { } rule ? MailRuleRawDescriptions.Copy(rule) : null,
        OriginalEditorIntent = value.OriginalEditorIntent is { } original ? Owner(original) : null,
        HeldEditor = value.HeldEditor is { } held ? Owner(held) : null,
        RetryHistory = value.RetryHistory with { },
        OriginalDocument = Document(value.OriginalDocument),
        LatestDocument = Document(value.LatestDocument)
    };

    internal static RuleOriginalApplyResult ApplyResult(RuleOriginalApplyResult value) => value with
    {
        Groups = Array.AsReadOnly(value.Groups.Select(group => group with
        {
            Actions = Array.AsReadOnly(group.Actions.Select(action => action with { }).ToArray())
        }).ToArray()),
        HeldSources = Array.AsReadOnly(value.HeldSources.Select(held => held with { }).ToArray())
    };

    internal static MailRulesEditorSubmittedAction Action(MailRulesEditorSubmittedAction value) => value with
    {
        InputAtAdmission = Raw(value.InputAtAdmission),
        Retirement = value.Retirement with { },
        OriginalExpectedDocument = value.OriginalExpectedDocument is { } original ? Document(original) : null,
        ProposedRules = value.ProposedRules is { } rules ? Rules(rules) : null,
        OriginalTouchedIds = value.OriginalTouchedIds is { } touched ? Array.AsReadOnly(touched.ToArray()) : null,
        ReturnedOriginalApplyDescription = value.ReturnedOriginalApplyDescription is { } returned ? ApplyResult(returned) : null,
        ReturnedOriginalPreviewCaptureDescription = value.ReturnedOriginalPreviewCaptureDescription is { } preview ? preview with { } : null,
        ReturnedOriginalImportDescription = value.ReturnedOriginalImportDescription is { } import ? import with { } : null,
        ReturnedOriginalNativeDescription = value.ReturnedOriginalNativeDescription is { } native ? native with { } : null
    };

    internal static MailRulesEditorUnfinishedInput Input(MailRulesEditorUnfinishedInput value) => value with
    {
        CurrentInput = Raw(value.CurrentInput),
        OriginalActions = Array.AsReadOnly(value.OriginalActions.Select(Action).ToArray()),
        ImportedRawHistory = Array.AsReadOnly(value.ImportedRawHistory.Select(Raw).ToArray())
    };
}
