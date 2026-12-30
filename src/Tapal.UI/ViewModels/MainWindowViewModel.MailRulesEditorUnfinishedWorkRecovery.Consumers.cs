// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using CommunityToolkit.Mvvm.Input;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Innvt.Framework.Core.Recovery;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

// Inert recovery keeps imported history separate from current live owners.
public sealed partial class MainWindowViewModel
{
    private IReadOnlyList<MailRulesEditorRawInput> mailRulesEditorImportedRawHistory = Array.Empty<MailRulesEditorRawInput>();
    private MailRulesEditorUnfinishedInput? mailRulesEditorPendingImportedInput;
    private MailRulesEditorOrdinaryCloseCapture? mailRulesEditorOrdinaryCloseCapture;
    private sealed record MailRulesEditorOrdinaryCloseCapture(FormRecoverySnapshot<MailRulesEditorUnfinishedInput>? Snapshot,
        long Context, long RawIntent, MailRulesEditorOriginalEntry Entry);

    private static bool IsKnownMailRulesEditorHistoricalAction(MailRulesEditorSubmittedAction action) =>
        action.FullReturnObserved && !action.FailedUnknown &&
        action.BodyObservation is MailRulesEditorOriginalBodyObservation.RefusedBeforeBody or MailRulesEditorOriginalBodyObservation.BodyReturned &&
        action.PublicationObservation != MailRulesEditorDocumentPublicationObservation.EnteredOutcomeUnknown &&
        (!action.Retirement.ManagedDocumentRetirementRequired || action.Retirement.ManagedDocumentRetirementObserved) &&
        (!action.Retirement.OriginalApplyOwnersRetirementRequired || action.Retirement.OriginalApplyOwnersRetirementObserved) &&
        (!action.Retirement.OriginalNoEffectCaptureOwnersRequired || action.Retirement.OriginalNoEffectCaptureOwnersObserved);

    private bool CanResumeMailRulesEditorDraft => CanCheckMailRulesEditorDraft && !mailRulesEditorRawDirty &&
        mailRulesEditorPendingImportedInput is null &&
        !mailRulesEditorOriginalActions.Any(owner => ReferenceEquals(owner.OriginalSession, mailRulesEditorRecovery));

    private bool CanDiscardMailRulesEditorDraft => CanKeepMailRulesEditorDraft &&
        HasOnlyKnownMailRulesEditorActionHistory;

    private bool HasOnlyKnownMailRulesEditorActionHistory =>
        mailRulesEditorPendingImportedInput is null &&
        mailRulesEditorHistoricalActions.All(IsKnownMailRulesEditorHistoricalAction) &&
        mailRulesEditorOriginalActions.All(owner => IsKnownMailRulesEditorHistoricalAction(owner.CopyPortableObservation())) &&
        (mailRulesEditorRecovery?.Current.ImmutablePayload.Submissions.All(item =>
            item.Description == FormSubmissionDescription.Returned) ?? true);

    [RelayCommand(CanExecute = nameof(CanResumeMailRulesEditorDraft))]
    private Task ResumeMailRulesEditorDraftAsync() => !CanResumeMailRulesEditorDraft ? Task.CompletedTask :
        StartMailRulesEditorRecovery(async (session, current) =>
        {
            if (!await ReadMailRulesEditorCheckpoint(session, current) || !current() ||
                mailRulesEditorReadFrame?.ActualKnownOutcome?.Observation is not { } observed ||
                observed.Record is not { State: VersionedDocumentState.Active, ImmutablePayload: { } payload }) return;
            var captured = MailRulesEditorUnfinishedWorkContract.Capture(payload);
            var input = captured.ImmutableRawInput;
            var actionOrdinal = Math.Max(mailRulesEditorActionOrdinal,
                input.OriginalActions.Select(action => action.HistoricalActionSequence).DefaultIfEmpty(0).Max());
            var rawOrdinal = Math.Max(mailRulesEditorRawIntentOrdinal, input.CurrentInput.RawIntentRevision);
            var nextRaw = checked(rawOrdinal + 1);
            var nextContext = checked(mailRulesEditorContextRevision + 1);
            var nextEditor = checked(mailRuleEditorUserRevision + 1);
            var origins = input.ImportedRawHistory.Append(input.CurrentInput).Select(MailRulesEditorDescriptionCopies.Raw).ToArray();
            if (origins.Length > MailRulesEditorUnfinishedWorkContract.MaximumImportedRawOrigins) return;
            var imported = Array.AsReadOnly(origins);
            var prospective = input with { ImportedRawHistory = imported };
            // Complete capacity, deep copies and all scalar labels precede the
            // shared transition or a backing store. Imported counters are labels.
            _ = MailRulesEditorUnfinishedWorkContract.CaptureInput(prospective);
            MailRulesEditorUnfinishedWorkDocumentCodec.PreflightCompleteProspectivePayload(
                new FormRecoveryPayload<MailRulesEditorUnfinishedInput>(prospective,
                    captured.HistoricalInputVersion, captured.HistoricalSubmissionVersion,
                    captured.Submissions));
            var draft = MailRulesEditorDescriptionCopies.Draft(input.CurrentInput.BackingDraft);
            var originalDescription = input.CurrentInput.HeldEditor ?? input.CurrentInput.OriginalEditorIntent;
            var held = new MailRuleEditorOwner(nextEditor, MailRuleEditorDisposition.ReviewRequired,
                originalDescription?.SelectedPersistedId, originalDescription?.PersistedDocumentFingerprint,
                originalDescription?.SelectedPersistedBase is { } original ? MailRuleRawDescriptions.Copy(original) : null,
                draft, ExplicitNewOrigin: false, OriginallyAttached: false);
            var nativeToken = Guid.NewGuid().ToString("N");
            if (!current()) return;
            mailRulesEditorPendingImportedInput = prospective;
            if (!session.Resume(mailRulesEditorReadFrame)) { mailRulesEditorPendingImportedInput = null; return; }
            mailRulesEditorHistoricalActions = input.OriginalActions;
            mailRulesEditorImportedRawHistory = imported;
            mailRulesEditorHistoricalRawIngress = input.CurrentInput.RawIngress;
            mailRulesEditorRawRequests.Clear();
            mailRulesEditorActionOrdinal = actionOrdinal;
            mailRulesEditorRawIntentOrdinal = nextRaw;
            mailRulesEditorContextRevision = nextContext;
            mailRuleEditorUserRevision = nextEditor;
            mailRulesEditorOriginalDocument = input.CurrentInput.OriginalDocument;
            mailRulesEditorBoundCheckpoint = observed;
            mailRulesEditorRawDirty = true;
            mailRulesEditorOrdinaryCloseCapture = null;
            // No row, issuer, New/copy/rebase arm, account or folder is rebuilt.
            // All original selected/target/context descriptions remain in origins.
            heldMailRuleEditor = held; lastUserMailRuleEditorIntent = held;
            lastObservedMailRuleEditorSelection = null; selectedMailRule = null;
            mailRuleEditorExplicitNewDraft = false;
            armedMailRuleEditorDiscard = null; armedMailRuleEditorCreate = null;
            armedMailRuleEditorCopy = null; armedMailRuleEditorRebase = null;
            nativeHeldMailRuleActionToken = nativeToken;
            mailRuleName = draft.Name; selectedMailRuleMatchField = draft.MatchField;
            mailRulePattern = draft.Pattern; selectedMailRuleActionKind = draft.ActionKind;
            mailRuleStopProcessing = draft.StopProcessing; mailRuleIsEnabled = draft.IsEnabled;
            // Presentation may resolve only an existing exact current target.
            // It grants no mutation admission, and unresolved raw targets remain.
            _ = TryResolveMailRuleEditorTargets(draft, out var move, out var label);
            selectedRuleMoveTarget = move; selectedRuleLabelTarget = label;
            AcceptMailRulesEditorUnfinishedInput();
            mailRulesEditorPendingImportedInput = null;
            var snapshot = session.Current;
            bool Owns() => CanPresentMailRulesEditorRecovery && ReferenceEquals(session, mailRulesEditorRecovery) &&
                ReferenceEquals(snapshot, session.Current) && mailRulesEditorRawIntentOrdinal == nextRaw &&
                mailRulesEditorContextRevision == nextContext;
            mailRulesEditorRecoveryStatusKey = input.OriginalActions.All(IsKnownMailRulesEditorHistoricalAction) ? "resumed" : "history-held";
            foreach (var name in new[] { nameof(SelectedMailRule), nameof(MailRuleName), nameof(SelectedMailRuleMatchField),
                nameof(MailRulePattern), nameof(SelectedMailRuleActionKind), nameof(MailRuleStopProcessing),
                nameof(MailRuleIsEnabled), nameof(SelectedRuleMoveTarget), nameof(SelectedRuleLabelTarget),
                nameof(NativeHeldMailRuleActionToken), nameof(IsMailRuleEditorHeldForReview), nameof(IsMailRuleEditorEditable),
                nameof(MailRuleEditorReviewStatus) })
            { if (!Owns()) return; OnPropertyChanged(name); }
            if (Owns()) NotifyRulesSettingsSummariesChanged(Owns);
        });

    [RelayCommand(CanExecute = nameof(CanDiscardMailRulesEditorDraft))]
    private Task DiscardMailRulesEditorDraftAsync() => !CanDiscardMailRulesEditorDraft ? Task.CompletedTask :
        StartMailRulesEditorRecovery(async (session, current) =>
        {
            if (!HasOnlyKnownMailRulesEditorActionHistory || mailRulesEditorBoundCheckpoint is null ||
                !await ReadMailRulesEditorCheckpoint(session, current) || !current() ||
                !MatchesMailRulesEditorBoundCheckpoint(mailRulesEditorReadFrame?.ActualKnownOutcome?.Observation) ||
                !HasOnlyKnownMailRulesEditorActionHistory) return;
            // Explicit Discard retires only this genuinely observed checkpoint.
            // It neither rewrites saved Rules nor replays a historical action.
            var frame = session.ReserveDiscard();
            RetainMailRulesEditorRecoveryFact(frame);
            var result = await RunMailRulesEditorRecoveryOperation(session, frame);
            if (!current() || result.Disposition != FormRecoveryCompletion.CurrentRetirement ||
                !HasOnlyKnownMailRulesEditorActionHistory) return;
            mailRulesEditorBoundCheckpoint = null;
            mailRulesEditorRawDirty = false;
            mailRulesEditorOrdinaryCloseCapture = null;
            mailRulesEditorRecoveryStatusKey = "discarded";
            // Current visible raw remains available until the user closes or
            // edits it; only the explicit unfinished-work checkpoint is retired.
            // A callback edit has a fresh ordinal and invalidates this currentness.
            if (current()) NotifyRulesSettingsSummariesChanged(current);
        });

    internal async Task<bool> PrepareMailRulesEditorOrdinaryDesktopCloseAsync()
    {
        mailRulesEditorOrdinaryCloseCapture = null;
        if (!CanPresentMailRulesEditorRecovery || HasUnsettledMailRulesEditorOriginalOwners ||
            HasUnsettledMailRulesEditorRecoveryOwners || mailRulesEditorPendingImportedInput is not null) return false;
        // A clean settled editor never probes unavailable storage to veto Quit.
        if (mailRulesEditorRawDirty && mailRulesEditorRecovery?.HasCurrentCheckpoint != true)
        {
            if (!CanKeepMailRulesEditorDraft) return false;
            await StartMailRulesEditorRecovery(KeepMailRulesEditorCheckpoint);
            // The genuine Keep parent returns before its final command refresh.
            // Join those already-created observers before accepting ordinary Quit.
            await Task.WhenAll(mailRulesEditorCompletionObservers.ToArray());
        }
        if (!CanPresentMailRulesEditorRecovery || HasUnsettledMailRulesEditorOriginalOwners ||
            HasUnsettledMailRulesEditorRecoveryOwners || mailRulesEditorPendingImportedInput is not null ||
            mailRulesEditorRawDirty && mailRulesEditorRecovery?.HasCurrentCheckpoint != true) return false;
        mailRulesEditorOrdinaryCloseCapture = new(mailRulesEditorRecovery?.Current,
            mailRulesEditorContextRevision, mailRulesEditorRawIntentOrdinal, CaptureMailRulesEditorOriginalEntry());
        return true;
    }

    internal bool IsMailRulesEditorOrdinaryDesktopClosePrepared => mailRulesEditorOrdinaryCloseCapture is { } captured &&
        CanPresentMailRulesEditorRecovery && !HasUnsettledMailRulesEditorOriginalOwners && !HasUnsettledMailRulesEditorRecoveryOwners &&
        mailRulesEditorPendingImportedInput is null && captured.Context == mailRulesEditorContextRevision &&
        captured.RawIntent == mailRulesEditorRawIntentOrdinal && ReferenceEquals(captured.Snapshot, mailRulesEditorRecovery?.Current) &&
        OwnsMailRulesEditorEntry(captured.Entry) &&
        (!mailRulesEditorRawDirty || mailRulesEditorRecovery?.HasCurrentCheckpoint == true);

    internal bool TryConsumeMailRulesEditorOrdinaryDesktopClose() => IsMailRulesEditorOrdinaryDesktopClosePrepared;
    internal void ReleaseMailRulesEditorOrdinaryDesktopClose() => mailRulesEditorOrdinaryCloseCapture = null;
}
