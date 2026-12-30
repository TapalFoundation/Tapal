// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// Preserve requested and backing input before any observable callback.
public sealed partial class MainWindowViewModel
{
    private sealed class OriginalMailRulesRawIngress(MailRulesEditorRequestedInput description)
    {
        internal MailRulesEditorRequestedInput Current = description;
        internal Exception? ActualCallbackFailure;
        internal Exception? ActualFinalCaptureFailure, ActualFinalNotificationFailure;
        internal bool FinalObservationCaptured, FinalNotificationsReturned;
    }
    private readonly Dictionary<MailRulesEditorRawField, OriginalMailRulesRawIngress> mailRulesEditorRawRequests = new();
    private readonly List<OriginalMailRulesRawIngress> mailRulesEditorRawOwners = new();
    private IReadOnlyList<MailRulesEditorRequestedInput> mailRulesEditorHistoricalRawIngress = Array.Empty<MailRulesEditorRequestedInput>();
    private readonly List<MailRulesEditorOriginalAction> mailRulesEditorOriginalActions = new();
    private IReadOnlyList<MailRulesEditorSubmittedAction> mailRulesEditorHistoricalActions = Array.Empty<MailRulesEditorSubmittedAction>();
    private FormRecoverySession<MailRulesEditorUnfinishedInput>? mailRulesEditorRecovery;
    private MailRulesEditorUnfinishedWorkService? mailRulesEditorUnfinishedWorkService;
    private MailRulesDocumentDescription mailRulesEditorOriginalDocument = new(MailRulesDocumentDescriptionKind.Unobserved, null, null, null);
    private bool mailRulesEditorRawDirty;
    private bool mailRulesEditorRecoveryClosed;
    private int mailRulesEditorRawIngressDepth;
    private long mailRulesEditorRawIntentOrdinal;
    private long mailRulesEditorContextRevision;
    private Exception? mailRulesEditorBookkeepingFailure;
    private Exception? mailRulesEditorRawFinalCaptureFailure, mailRulesEditorRawFinalNotificationFailure;
    private OriginalMailRulesRawIngress? mailRulesEditorFirstUnarchivedRaw;
    private long rulesSelectionAssignment, rulesNameAssignment, rulesMatchFieldAssignment, rulesPatternAssignment,
        rulesActionKindAssignment, rulesStopAssignment, rulesEnabledAssignment, rulesMoveAssignment, rulesLabelAssignment;

    private MailRulesDocumentDescription CaptureMailRulesLoadedDocument() => !loadedMailRuleSnapshotKnown
        ? new(MailRulesDocumentDescriptionKind.HeldForReview, null, null, null)
        : loadedMailRuleSnapshot is { } snapshot
            ? new(MailRulesDocumentDescriptionKind.DocumentIdentityReturned, snapshot.Generation, snapshot.Fingerprint, null)
            : new(MailRulesDocumentDescriptionKind.MissingReturned, null, null, null);

    private MailRulesEditorRawInput CaptureMailRulesEditorRawInput()
    {
        var account = selectedAccount;
        var accountDescription = account is null ? null : new SettingsIdentitySelectedAccount(account.Id,
            account.AccountIncarnationId, account.Name, account.Provider, account.Address, account.IsUnified, account.IsLocalArchive);
        return new(mailRulesEditorRawIntentOrdinal, CaptureMailRuleEditorDraft(),
            Array.AsReadOnly(MailRulesEditorRawIngressDescriptions().ToArray()),
            accountDescription, selectedFolder?.Id, selectedMailRule?.Rule,
            lastUserMailRuleEditorIntent, heldMailRuleEditor,
            new(consumedMailRuleEditorRevision, attemptedHeldMailRuleCreateRevision,
                attemptedHeldMailRuleCopyRevision, attemptedHeldMailRuleRebaseRevision, mailRuleEditorExplicitNewDraft),
            mailRulesEditorOriginalDocument, CaptureMailRulesLoadedDocument());
    }

    private MailRulesEditorUnfinishedInput CaptureMailRulesEditorUnfinishedInput() => new(2,
        CaptureMailRulesEditorRawInput(), Array.AsReadOnly(mailRulesEditorHistoricalActions
            .Concat(mailRulesEditorOriginalActions.Select(action => action.CopyPortableObservation())).ToArray()),
        mailRulesEditorImportedRawHistory);

    private void AcceptMailRulesEditorUnfinishedInput()
    {
        var input = MailRulesEditorUnfinishedWorkContract.CaptureInput(CaptureMailRulesEditorUnfinishedInput());
        if (mailRulesEditorRecovery is null)
            mailRulesEditorRecovery = new(this, input, mailRulesEditorUnfinishedWorkService?.Store);
        else mailRulesEditorRecovery.AcceptInput(input);
        // Only the complete successfully captured observation can release a
        // superseded success-only live owner. This is no Discard permission.
        foreach (var owner in mailRulesEditorRawOwners)
            if (owner.Current.ReturnObserved && !owner.Current.FailedUnknown && owner.ActualCallbackFailure is null &&
                input.CurrentInput.RawIngress.Any(item => item.HistoricalRawIntentRevision == owner.Current.HistoricalRawIntentRevision))
                owner.FinalObservationCaptured = true;
    }

    private void PreflightMailRulesEditorProspectiveInput(MailRulesEditorUnfinishedInput input)
    {
        var current = mailRulesEditorRecovery?.Current;
        MailRulesEditorUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(new(input,
            current is null ? 1 : checked(current.InputVersion + 1), current?.SubmissionVersion ?? 0,
            current?.ImmutablePayload.Submissions ?? Array.Empty<FormSubmittedInput<MailRulesEditorUnfinishedInput>>()));
    }

    // A requested value is retained before equality/Changing/Changed and before
    // any original backing store. Any callback may issue a newer equal/ABA
    // request or throw; its actual requested and backing facts stay distinct.
    // The generic property transition itself is the existing App owner.
    private bool SetMailRulesEditorRawField<T>(ref T field, T value, string name,
        ref long assignment, Func<long> readAssignment, MailRulesEditorRawField rawField,
        Func<MailRuleEditorDraft, T, MailRuleEditorDraft> projectRequested,
        Action<T, Func<bool>>? originalChanged = null)
    {
        if (disposed || startupShutdownRequested || mailRulesEditorRecoveryClosed ||
            mailRulesEditorFirstUnarchivedRaw is not null || mailRulesEditorBookkeepingFailure is not null ||
            mailRulesEditorPendingImportedInput is not null) return false;
        mailRulesEditorRawIngressDepth = checked(mailRulesEditorRawIngressDepth + 1);
        OriginalMailRulesRawIngress? original = null; Exception? failure = null;
        try
        {
            var before = CaptureMailRuleEditorDraft();
            var ordinal = checked(mailRulesEditorRawIntentOrdinal + 1);
            var requested = projectRequested(before, value);
            original = new(new(ordinal, rawField, requested, rawField == MailRulesEditorRawField.Selection,
                rawField == MailRulesEditorRawField.Selection && value is MailRuleViewModel row ? row.Rule : null,
                before, before, false, false, false));
            mailRulesEditorFirstUnarchivedRaw ??= original;
            var prior = CaptureMailRulesEditorUnfinishedInput();
            var prospectiveRequests = prior.CurrentInput.RawIngress
                .Where(request => request.HistoricalRawIntentRevision != ordinal &&
                    (request.Field != rawField || !IsSuccessfulMailRulesRawDescription(request)))
                .Append(original.Current).OrderBy(request => request.HistoricalRawIntentRevision).ToArray();
            var baseline = mailRulesEditorRawDirty ? mailRulesEditorOriginalDocument : CaptureMailRulesLoadedDocument();
            var prospective = prior with { CurrentInput = prior.CurrentInput with
            {
                RawIntentRevision = ordinal,
                RawIngress = Array.AsReadOnly(prospectiveRequests),
                OriginalDocument = baseline
            } };
            PreflightMailRulesEditorProspectiveInput(prospective);
            if (!mailRulesEditorRawDirty) mailRulesEditorOriginalDocument = baseline;
            // Strong custody precedes replacing the latest field slot. An
            // outer ingress may still be active or later fail after reentry.
            mailRulesEditorRawOwners.Add(original);
            mailRulesEditorRawRequests[rawField] = original;
            if (ReferenceEquals(mailRulesEditorFirstUnarchivedRaw, original)) mailRulesEditorFirstUnarchivedRaw = null;
            mailRulesEditorRawIntentOrdinal = ordinal;
            mailRulesEditorContextRevision = checked(mailRulesEditorContextRevision + 1);
            mailRulesEditorRawDirty = true;
            AcceptMailRulesEditorUnfinishedInput();
            var retained = original;
            bool Owns() => !disposed && !startupShutdownRequested && !mailRulesEditorRecoveryClosed &&
                mailRulesEditorRawIntentOrdinal == ordinal &&
                mailRulesEditorRawRequests.TryGetValue(rawField, out var latest) && ReferenceEquals(latest, retained);
            _ = NotifyMailRulesEditorRecovery(Owns);
            var stored = TrySetMailRefreshField(ref field, value, name, ref assignment, readAssignment, Owns, current =>
            {
                retained.Current = retained.Current with { BackingAfter = CaptureMailRuleEditorDraft(), FieldStored = true };
                if (current()) AcceptMailRulesEditorUnfinishedInput();
                if (current()) originalChanged?.Invoke(value, current);
            });
            if (stored && !retained.Current.FieldStored && Owns() && EqualityComparer<T>.Default.Equals(field, value))
            {
                retained.Current = retained.Current with { BackingAfter = CaptureMailRuleEditorDraft(), FieldStored = true };
                AcceptMailRulesEditorUnfinishedInput();
            }
            return stored;
        }
        catch (Exception error)
        {
            failure = error;
            if (original is not null) original.ActualCallbackFailure ??= error;
            mailRulesEditorBookkeepingFailure ??= error;
            throw;
        }
        finally
        {
            Exception? finalFailure = null;
            try
            {
                if (original is not null)
                {
                    original.Current = original.Current with { BackingAfter = CaptureMailRuleEditorDraft(),
                        ReturnObserved = failure is null, FailedUnknown = failure is not null };
                    // Even a superseded outer request can fail. Its original
                    // final request/backing facts must reach complete capture.
                    if (!mailRulesEditorRecoveryClosed) AcceptMailRulesEditorUnfinishedInput();
                }
            }
            catch (Exception secondary)
            {
                finalFailure = secondary;
                if (original is null) mailRulesEditorRawFinalCaptureFailure ??= secondary;
                else
                {
                    original.ActualFinalCaptureFailure ??= secondary;
                    original.Current = original.Current with { ReturnObserved = false, FailedUnknown = true };
                }
                mailRulesEditorBookkeepingFailure ??= secondary;
            }
            finally
            {
                mailRulesEditorRawIngressDepth--;
                if (mailRulesEditorRawIngressDepth == 0)
                    try
                    {
                        if (CanPresentMailRulesEditorRecovery) _ = NotifyMailRulesEditorRecovery();
                        if (original is not null) original.FinalNotificationsReturned = true;
                        RetireSupersededMailRulesEditorSuccessOnlyOwners();
                    }
                    catch (Exception secondary)
                    {
                        finalFailure ??= secondary;
                        if (original is null) mailRulesEditorRawFinalNotificationFailure ??= secondary;
                        else
                        {
                            original.ActualFinalNotificationFailure ??= secondary;
                            original.Current = original.Current with { ReturnObserved = false, FailedUnknown = true };
                        }
                        mailRulesEditorBookkeepingFailure ??= secondary;
                    }
                else if (original is not null)
                    // Nested ingress has no final publication of its own.
                    original.FinalNotificationsReturned = true;
            }
            // Preserve an original body/callback A. Final capture/notification
            // B stays separately held; it is thrown only when there was no A.
            if (failure is null && finalFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(finalFailure).Throw();
        }
    }

    // Original action intake uses this before any New/arm/gate/status/native
    // queue callback, not only just before the eventual write.
    // All admitted requests are captured from this completed original ingress;
    // imported New/retry counters never supply fresh runtime authorization.
    private bool CanEnterMailRulesEditorOriginalAction => !disposed && !startupShutdownRequested &&
        !mailRulesEditorRecoveryClosed && mailRulesEditorRawIngressDepth == 0 &&
        mailRulesEditorFirstUnarchivedRaw is null && mailRulesEditorBookkeepingFailure is null &&
        mailRulesEditorPendingImportedInput is null && !HasUnstoredMailRulesEditorRawRequest;

    public MailRuleViewModel? SelectedMailRule
    {
        get => selectedMailRule;
        set => _ = SetMailRulesEditorRawField(ref selectedMailRule, value, nameof(SelectedMailRule),
            ref rulesSelectionAssignment, () => Volatile.Read(ref rulesSelectionAssignment), MailRulesEditorRawField.Selection,
            static (draft, _) => draft, (requested, current) => OnMailRulesEditorSelectedRowChanged(requested, userSelection: true, current));
    }
    public string MailRuleName
    {
        get => mailRuleName;
        set => _ = SetMailRulesEditorRawField(ref mailRuleName, value, nameof(MailRuleName),
            ref rulesNameAssignment, () => Volatile.Read(ref rulesNameAssignment), MailRulesEditorRawField.Name,
            static (draft, requested) => draft with { Name = requested }, (_, current) => NotifyMailRulesEditorUserField(current));
    }
    public MailRuleMatchField SelectedMailRuleMatchField
    {
        get => selectedMailRuleMatchField;
        set => _ = SetMailRulesEditorRawField(ref selectedMailRuleMatchField, value, nameof(SelectedMailRuleMatchField),
            ref rulesMatchFieldAssignment, () => Volatile.Read(ref rulesMatchFieldAssignment), MailRulesEditorRawField.MatchField,
            static (draft, requested) => draft with { MatchField = requested }, (_, current) => NotifyMailRulesEditorUserField(current));
    }
    public string MailRulePattern
    {
        get => mailRulePattern;
        set => _ = SetMailRulesEditorRawField(ref mailRulePattern, value, nameof(MailRulePattern),
            ref rulesPatternAssignment, () => Volatile.Read(ref rulesPatternAssignment), MailRulesEditorRawField.Pattern,
            static (draft, requested) => draft with { Pattern = requested }, (_, current) => NotifyMailRulesEditorUserField(current));
    }
    public MailRuleActionKind SelectedMailRuleActionKind
    {
        get => selectedMailRuleActionKind;
        set => _ = SetMailRulesEditorRawField(ref selectedMailRuleActionKind, value, nameof(SelectedMailRuleActionKind),
            ref rulesActionKindAssignment, () => Volatile.Read(ref rulesActionKindAssignment), MailRulesEditorRawField.ActionKind,
            static (draft, requested) => draft with { ActionKind = requested }, (_, current) => NotifyMailRulesEditorUserField(current, actionKind: true));
    }
    public bool MailRuleStopProcessing
    {
        get => mailRuleStopProcessing;
        set => _ = SetMailRulesEditorRawField(ref mailRuleStopProcessing, value, nameof(MailRuleStopProcessing),
            ref rulesStopAssignment, () => Volatile.Read(ref rulesStopAssignment), MailRulesEditorRawField.StopProcessing,
            static (draft, requested) => draft with { StopProcessing = requested }, (_, current) => NotifyMailRulesEditorUserField(current));
    }
    public bool MailRuleIsEnabled
    {
        get => mailRuleIsEnabled;
        set => _ = SetMailRulesEditorRawField(ref mailRuleIsEnabled, value, nameof(MailRuleIsEnabled),
            ref rulesEnabledAssignment, () => Volatile.Read(ref rulesEnabledAssignment), MailRulesEditorRawField.IsEnabled,
            static (draft, requested) => draft with { IsEnabled = requested }, (_, current) => NotifyMailRulesEditorUserField(current));
    }
    public FolderMoveTargetViewModel? SelectedRuleMoveTarget
    {
        get => selectedRuleMoveTarget;
        set => _ = SetMailRulesEditorRawField(ref selectedRuleMoveTarget, value, nameof(SelectedRuleMoveTarget),
            ref rulesMoveAssignment, () => Volatile.Read(ref rulesMoveAssignment), MailRulesEditorRawField.MoveTarget,
            static (draft, requested) => draft with { MoveTarget = requested is null ? null :
                new(requested.FolderId, requested.AccountId, requested.Name, requested.ProviderPath) }, (_, current) => NotifyMailRulesEditorUserField(current, summaries: false));
    }
    public LabelCategoryTargetViewModel? SelectedRuleLabelTarget
    {
        get => selectedRuleLabelTarget;
        set => _ = SetMailRulesEditorRawField(ref selectedRuleLabelTarget, value, nameof(SelectedRuleLabelTarget),
            ref rulesLabelAssignment, () => Volatile.Read(ref rulesLabelAssignment), MailRulesEditorRawField.LabelTarget,
            static (draft, requested) => draft with { LabelTarget = requested is null ? null :
                new(requested.Id, requested.AccountId, requested.Name, requested.ProviderPath) }, (_, current) => NotifyMailRulesEditorUserField(current, summaries: false));
    }
}
