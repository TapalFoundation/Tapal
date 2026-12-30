// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Core.Contracts;
using Tapal.App.ViewModels;

namespace Tapal.App.Services;

// Product-specific finite description policy. Generic conditional persistence,
// action frames and recovery transitions stay in their existing shared owners.
internal static class MailRulesEditorUnfinishedWorkContract
{
    internal const string FileName = "mail-rules-editor-unfinished-work.json";
    internal const string CanonicalKey = FileName;
    internal const string EncryptionKeyName = "tapal.mail-rules-editor-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.MailRulesEditorUnfinishedWork.v1";
    internal const int MaximumHistoricalActions = 32;
    internal const int MaximumRawIngressDescriptions = 32;
    internal const int MaximumImportedRawOrigins = 32;
    internal const int MaximumRawCharactersPerField = 65_536;
    internal const int MaximumCapturedTextUtf8Bytes = 32 * 1024 * 1024;
    internal const int MaximumPayloadUtf8Bytes = MailRuleService.MaximumRulesFileBytes;
    internal const int MaximumEncryptedFileBytes = 2 * MaximumPayloadUtf8Bytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static FormRecoveryPayload<MailRulesEditorUnfinishedInput> Capture(
        FormRecoveryPayload<MailRulesEditorUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Submissions is null || source.Submissions.Count > MaximumHistoricalActions) throw Unsupported();
        var budget = new DescriptionBudget();
        ValidateInput(source.ImmutableRawInput, budget);
        foreach (var submitted in source.Submissions)
        {
            if (submitted is null || submitted.HistoricalInputVersion <= 0 ||
                submitted.HistoricalActionOrdinal <= 0 || !Enum.IsDefined(submitted.Description)) throw Unsupported();
            // Shared historical labels can precede fresh session ordinals
            // after inert Resume. They are preserved, never adopted as live
            // counters or forced into a fictitious single monotonic session.
            ValidateInput(submitted.ImmutableInput, budget);
        }
        var raw = MailRulesEditorDescriptionCopies.Input(source.ImmutableRawInput);
        var submissions = Array.AsReadOnly(source.Submissions.Select(submitted =>
            new FormSubmittedInput<MailRulesEditorUnfinishedInput>(MailRulesEditorDescriptionCopies.Input(submitted.ImmutableInput),
                submitted.HistoricalInputVersion, submitted.HistoricalActionOrdinal, submitted.Description)).ToArray());
        return new(raw, source.HistoricalInputVersion, source.HistoricalSubmissionVersion, submissions);
    }

    internal static MailRulesEditorUnfinishedInput CaptureInput(MailRulesEditorUnfinishedInput source)
    {
        ValidateInput(source, new DescriptionBudget());
        return MailRulesEditorDescriptionCopies.Input(source);
    }

    private static void ValidateInput(MailRulesEditorUnfinishedInput source, DescriptionBudget budget)
    {
        if (source is null || source.SchemaVersion is not (1 or 2) || source.OriginalActions is null ||
            source.OriginalActions.Count > MaximumHistoricalActions || source.ImportedRawHistory is null ||
            source.ImportedRawHistory.Count > MaximumImportedRawOrigins) throw Unsupported();
        budget.InputSchemaVersion = source.SchemaVersion;
        budget.Node(); ValidateRaw(source.CurrentInput, budget);
        foreach (var originalRaw in source.ImportedRawHistory) ValidateRaw(originalRaw, budget);
        long sequence = 0;
        foreach (var action in source.OriginalActions)
        {
            if (action is null || action.HistoricalActionSequence <= sequence || !Enum.IsDefined(action.Operation) ||
                !Enum.IsDefined(action.BodyObservation) || !Enum.IsDefined(action.PublicationObservation) || action.Retirement is null)
                throw Unsupported();
            sequence = action.HistoricalActionSequence;
            budget.Node(); ValidateRaw(action.InputAtAdmission, budget);
            var entered = action.BodyObservation is MailRulesEditorOriginalBodyObservation.EnteredOutcomeUnknown or
                MailRulesEditorOriginalBodyObservation.BodyReturned;
            var publicationEntered = action.PublicationObservation != MailRulesEditorDocumentPublicationObservation.NotInvoked;
            var retirement = action.Retirement;
            // The same original preparation owners may transfer to Apply.
            // Both descriptive cleanup obligations remain required and must
            // each be observed; transfer does not erase either debt.
            if (publicationEntered && !entered || publicationEntered && action.Operation == MailRulesEditorOriginalOperation.Apply ||
                retirement.ManagedDocumentRetirementRequired != (publicationEntered || action.OriginalImportEntered) ||
                action.OriginalImportEntered && (action.Operation != MailRulesEditorOriginalOperation.Import || !entered) ||
                action.OriginalImportReturnObserved && !action.OriginalImportEntered ||
                action.ReturnedOriginalImportDescription is not null && !action.OriginalImportReturnObserved ||
                action.ReturnedOriginalNativeDescription is not null && !action.OriginalNativeAttemptEntered ||
                retirement.ManagedDocumentRetirementObserved && !retirement.ManagedDocumentRetirementRequired ||
                retirement.OriginalApplyOwnersRetirementObserved && !retirement.OriginalApplyOwnersRetirementRequired ||
                retirement.OriginalNoEffectCaptureOwnersObserved && !retirement.OriginalNoEffectCaptureOwnersRequired ||
                (retirement.OriginalApplyOwnersRetirementRequired || retirement.OriginalNoEffectCaptureOwnersRequired) &&
                    (action.Operation != MailRulesEditorOriginalOperation.Apply || !entered) ||
                (action.ReturnedOriginalApplyDescription is not null || action.ReturnedOriginalPreviewCaptureDescription is not null) &&
                    (action.Operation != MailRulesEditorOriginalOperation.Apply || !entered) ||
                action.ReturnedOriginalApplyDescription is not null && !retirement.OriginalApplyOwnersRetirementRequired ||
                action.ReturnedOriginalPreviewCaptureDescription is not null && !retirement.OriginalNoEffectCaptureOwnersRequired ||
                action.ReturnedOriginalApplyDescription is not null && action.ReturnedOriginalPreviewCaptureDescription is not null ||
                action.OriginalImportEntered && action.OriginalExpectedDocument is null ||
                (action.Operation != MailRulesEditorOriginalOperation.Import && action.OriginalExpectedDocument is not null ||
                    action.ProposedRules is not null || action.OriginalTouchedIds is not null) &&
                    (!entered || action.OriginalExpectedDocument is null || action.ProposedRules is null || action.OriginalTouchedIds is null) ||
                publicationEntered && action.OriginalExpectedDocument is null ||
                action.OriginalGeneratedRuleId is not null && action.ProposedRules is null) throw Unsupported();
            if (action.OriginalExpectedDocument is { } original) ValidateDocument(original, budget);
            if (action.ProposedRules is { } proposed) ValidateRules(proposed, budget);
            if (action.OriginalTouchedIds is { } touched)
            {
                if (touched.Count > MailRuleService.MaximumAdmissionRules) throw Unsupported();
                foreach (var id in touched) budget.Text(id);
            }
            budget.Text(action.OriginalGeneratedRuleId);
            if (action.ReturnedOriginalApplyDescription is { } apply) ValidateApply(apply, budget);
            if (action.ReturnedOriginalPreviewCaptureDescription is { } capture) ValidatePreviewCapture(capture, budget);
            if (action.ReturnedOriginalImportDescription is { } import)
            {
                if (import.RuleCount < 0 || import.RuleCount > MailRuleService.MaximumAdmissionRules) throw Unsupported();
                budget.Node(); budget.Text(import.Path); budget.Text(import.Message);
            }
            if (action.ReturnedOriginalNativeDescription is { } native)
            {
                if (native.AttemptId <= 0 || !Enum.IsDefined(native.Disposition) || !Enum.IsDefined(native.DomainOutcome) ||
                    native.ItemCount < 0 || native.SkippedCount < 0 || native.HeldCount < 0 || native.HeldImportedRulesCount < 0)
                    throw Unsupported();
                budget.Node(); budget.Text(native.Action);
            }
        }
    }

    private static void ValidateRaw(MailRulesEditorRawInput raw, DescriptionBudget budget)
    {
        if (raw is null || raw.RawIntentRevision < 0 || raw.RawIngress is null || raw.RawIngress.Count > MaximumRawIngressDescriptions ||
            raw.RetryHistory is null || raw.RetryHistory.ConsumedEditorRevision < 0 ||
            raw.RetryHistory.AttemptedCreateRevision < 0 || raw.RetryHistory.AttemptedCopyRevision < 0 ||
            raw.RetryHistory.AttemptedRebaseRevision < 0) throw Unsupported();
        budget.Node(); ValidateDraft(raw.BackingDraft, budget);
        long revision = 0;
        foreach (var request in raw.RawIngress)
        {
            if (request is null || request.HistoricalRawIntentRevision <= revision ||
                request.HistoricalRawIntentRevision > raw.RawIntentRevision || !Enum.IsDefined(request.Field) ||
                request.SelectionWasRequested != (request.Field == MailRulesEditorRawField.Selection) ||
                !request.SelectionWasRequested && request.RequestedSelectedRule is not null ||
                request.ReturnObserved && request.FailedUnknown) throw Unsupported();
            revision = request.HistoricalRawIntentRevision;
            budget.Node(); ValidateDraft(request.RequestedDraft, budget);
            ValidateDraft(request.BackingBefore, budget); ValidateDraft(request.BackingAfter, budget);
            if (request.RequestedSelectedRule is { } rule) ValidateRule(rule, budget);
        }
        if (raw.SelectedAccount is { } account)
        {
            budget.Text(account.AccountId); budget.Text(account.AccountIncarnationId); budget.Text(account.Name);
            budget.Text(account.Provider); budget.Text(account.Address);
        }
        budget.Text(raw.SelectedFolderId);
        if (raw.SelectedRuleDescription is { } selected) ValidateRule(selected, budget);
        if (raw.OriginalEditorIntent is { } original) ValidateOwner(original, budget);
        if (raw.HeldEditor is { } held) ValidateOwner(held, budget);
        ValidateDocument(raw.OriginalDocument, budget); ValidateDocument(raw.LatestDocument, budget);
    }

    private static void ValidateDraft(MailRuleEditorDraft draft, DescriptionBudget budget)
    {
        if (draft is null) throw Unsupported();
        budget.Node(); budget.Text(draft.Name); budget.Text(draft.Pattern);
        // Raw unsupported enum values are descriptive integers. They cannot
        // become an admitted Rule, and are deliberately retained for review.
        foreach (var target in new[] { draft.MoveTarget, draft.LabelTarget })
            if (target is not null)
            { budget.Text(target.Id); budget.Text(target.AccountId); budget.Text(target.Name); budget.Text(target.ProviderPath); }
    }

    private static void ValidateOwner(MailRuleEditorOwner owner, DescriptionBudget budget)
    {
        if (owner.UserRevision < 0 || !Enum.IsDefined(owner.Disposition)) throw Unsupported();
        budget.Node(); budget.Text(owner.SelectedPersistedId); budget.Text(owner.PersistedDocumentFingerprint);
        if (owner.SelectedPersistedBase is { } selected) ValidateRule(selected, budget);
        ValidateDraft(owner.Draft, budget);
    }

    private static void ValidateDocument(MailRulesDocumentDescription document, DescriptionBudget budget)
    {
        if (document is null || !Enum.IsDefined(document.Kind) ||
            document.Kind == MailRulesDocumentDescriptionKind.DocumentReturned &&
                (document.Rules is null || document.Generation is null || document.Fingerprint is null) ||
            document.Kind == MailRulesDocumentDescriptionKind.DocumentIdentityReturned &&
                (document.Rules is not null || document.Generation is null || document.Fingerprint is null) ||
            document.Kind is MailRulesDocumentDescriptionKind.MissingReturned or MailRulesDocumentDescriptionKind.Unobserved &&
                (document.Generation is not null || document.Fingerprint is not null || document.Rules is not null)) throw Unsupported();
        budget.Node(); budget.Text(document.Generation); budget.Text(document.Fingerprint);
        if (document.Rules is { } rules) ValidateRules(rules, budget);
    }

    private static void ValidateRules(IReadOnlyList<MailRuleDefinition> rules, DescriptionBudget budget)
    {
        if (rules.Count > MailRuleService.MaximumAdmissionRules) throw Unsupported();
        foreach (var rule in rules) ValidateRule(rule, budget);
    }

    private static void ValidateRule(MailRuleDefinition rule, DescriptionBudget budget)
    {
        if (rule is null) throw Unsupported();
        budget.Node(); budget.Text(rule.Id); budget.Text(rule.Name); budget.Text(rule.Pattern);
        budget.Text(rule.TargetId); budget.Text(rule.TargetName); budget.Text(rule.TargetProviderPath);
        budget.Text(rule.TargetAccountId); budget.Text(rule.MatchAccountId);
        budget.Text(rule.ThunderbirdImportRunFingerprint); budget.Text(rule.ThunderbirdImportCreationToken);
        if (rule.MatchFolderIds is { } folders)
        {
            if (folders.Count > MailRuleService.MaximumFolderScopeCount) throw Unsupported();
            long characters = 0;
            foreach (var folder in folders)
            {
                budget.Text(folder); characters += folder?.Length ?? 0;
                if (characters > MailRuleService.MaximumFolderScopeCharacters) throw Unsupported();
            }
        }
        if (rule.FutureListRoutingScope is { } scope)
        {
            if (budget.InputSchemaVersion < 2) throw Unsupported();
            budget.Text(scope.AccountId); budget.Text(scope.AccountIncarnationId); budget.Text(scope.ObservedListId);
            budget.Text(scope.SourceFolderId); budget.Text(scope.SourceFolderProviderPath);
            budget.Text(scope.DestinationFolderId); budget.Text(scope.DestinationFolderProviderPath);
        }
        // Duplicate/blank raw IDs, scope order, null versus empty and hidden
        // Thunderbird custody remain exact history, never normalized here.
    }

    private static void ValidateApply(RuleOriginalApplyResult apply, DescriptionBudget budget)
    {
        if (apply.JournalHeadRevision < 0 || !Enum.IsDefined(apply.Disposition) || apply.Groups is null ||
            apply.Groups.Count > RuleOriginalExecutionCodec.MaximumGroups || apply.HeldSources is null ||
            apply.HeldSources.Count > RuleOriginalExecutionCodec.MaximumGroups) throw Unsupported();
        budget.Node(); budget.Text(apply.ExecutionId); budget.Text(apply.DatabaseEpoch); budget.Text(apply.RosterSha256); budget.Text(apply.HeldReason);
        var count = 0;
        foreach (var group in apply.Groups)
        {
            if (group is null || group.Actions is null || group.Actions.Count > RuleOriginalExecutionCodec.MaximumActions - count) throw Unsupported();
            count += group.Actions.Count;
            budget.Text(group.AccountId); budget.Text(group.MessageId); budget.Text(group.MessageLocalIncarnationToken); budget.Text(group.AccountIncarnationId);
            foreach (var action in group.Actions)
            {
                if (action is null || !Enum.IsDefined(action.Kind) || action.OperationKind is { } kind && !Enum.IsDefined(kind)) throw Unsupported();
                budget.Node(); budget.Text(action.RuleId); budget.Text(action.OperationId); budget.Text(action.PreviousFolderId);
                budget.Text(action.PreviousPlacementGeneration); budget.Text(action.CommittedPlacementGeneration);
            }
        }
        foreach (var held in apply.HeldSources)
        {
            if (held is null) throw Unsupported();
            budget.Node(); budget.Text(held.AccountId); budget.Text(held.MessageId); budget.Text(held.Reason);
        }
    }

    private static void ValidatePreviewCapture(MailRulesEditorPreviewCaptureDescription capture, DescriptionBudget budget)
    {
        if (capture.JournalHeadRevision < 0 || !Enum.IsDefined(capture.Disposition) ||
            capture.FormatVersion != RuleOriginalEncodedPreviewCapture.FormatVersion || capture.CaptureBase64 is null ||
            capture.CaptureBase64.Length > 4L * ((RuleOriginalExecutionCodec.MaximumJsonBytes + 2L) / 3)) throw Unsupported();
        budget.Node(); budget.Text(capture.ExecutionId); budget.Text(capture.DatabaseEpoch); budget.Text(capture.RequestFingerprint);
        budget.Text(capture.CaptureSha256); budget.Text(capture.DocumentGeneration); budget.Text(capture.DocumentFingerprint); budget.Text(capture.WholeReason);
        byte[]? bytes = null;
        try
        {
            bytes = Convert.FromBase64String(capture.CaptureBase64);
            if (bytes.Length is <= 0 or > RuleOriginalExecutionCodec.MaximumJsonBytes ||
                Convert.ToBase64String(bytes) != capture.CaptureBase64 ||
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != capture.CaptureSha256) throw Unsupported();
            budget.OpaqueText(capture.CaptureBase64);
        }
        catch (FormatException error) { throw new InvalidDataException("Keep the original Rules capture description; its encoding is unsupported.", error); }
        finally { if (bytes is not null) Array.Clear(bytes); }
        // Hash/encoding agreement describes retained bytes only. No domain
        // decoder is called and no execution/SQL/issuer receipt is constructed.
    }

    private sealed class DescriptionBudget
    {
        internal int InputSchemaVersion;
        private int remaining = MaximumCapturedTextUtf8Bytes;
        private int nodes;
        internal void Node() { if (++nodes > 1_000_000) throw Unsupported(); }
        internal void Text(string? value)
        {
            if (value is null) return;
            if (value.Length > MaximumRawCharactersPerField) throw Unsupported();
            OpaqueText(value);
        }
        internal void OpaqueText(string value)
        {
            try
            {
                var bytes = StrictUtf8.GetByteCount(value);
                if (bytes > remaining) throw Unsupported();
                remaining -= bytes;
            }
            catch (EncoderFallbackException error)
            { throw new InvalidDataException("Keep the original Rules input; its text is unsupported.", error); }
        }
    }

    private static InvalidDataException Unsupported() =>
        new("Keep the original Rules input and documents; their complete recovery shape or capacity is unsupported.");
}
