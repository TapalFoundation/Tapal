// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json.Serialization;
using Tapal.Core.Contracts;
using Tapal.App.ViewModels;

namespace Tapal.App.Services;

// Copied input/history never reconstructs a view row, issuer, fresh New arm,
// writer, action Task or SQL journal. Recovery remains inert until current review.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] MailRulesEditorRawInput CurrentInput,
    [property: JsonRequired] IReadOnlyList<MailRulesEditorSubmittedAction> OriginalActions,
    [property: JsonRequired] IReadOnlyList<MailRulesEditorRawInput> ImportedRawHistory);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorRawInput(
    [property: JsonRequired] long RawIntentRevision,
    [property: JsonRequired] MailRuleEditorDraft BackingDraft,
    [property: JsonRequired] IReadOnlyList<MailRulesEditorRequestedInput> RawIngress,
    [property: JsonRequired] SettingsIdentitySelectedAccount? SelectedAccount,
    [property: JsonRequired] string? SelectedFolderId,
    [property: JsonRequired] MailRuleDefinition? SelectedRuleDescription,
    [property: JsonRequired] MailRuleEditorOwner? OriginalEditorIntent,
    [property: JsonRequired] MailRuleEditorOwner? HeldEditor,
    [property: JsonRequired] MailRulesEditorRetryHistory RetryHistory,
    [property: JsonRequired] MailRulesDocumentDescription OriginalDocument,
    [property: JsonRequired] MailRulesDocumentDescription LatestDocument);

internal enum MailRulesEditorRawField
{
    Name, MatchField, Pattern, ActionKind, StopProcessing, IsEnabled, MoveTarget, LabelTarget, Selection
}

// Keep the latest request per field and any superseded failed/unresolved
// original ingress. A nested success cannot erase its outer failed request.
// Every request is copied before equality checks or Changing/Changed callbacks.
// Requested selection and backed selection are separate, including null. A
// serialized row is a description; it cannot be installed as a live selection.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorRequestedInput(
    [property: JsonRequired] long HistoricalRawIntentRevision,
    [property: JsonRequired] MailRulesEditorRawField Field,
    [property: JsonRequired] MailRuleEditorDraft RequestedDraft,
    [property: JsonRequired] bool SelectionWasRequested,
    [property: JsonRequired] MailRuleDefinition? RequestedSelectedRule,
    [property: JsonRequired] MailRuleEditorDraft BackingBefore,
    [property: JsonRequired] MailRuleEditorDraft BackingAfter,
    [property: JsonRequired] bool FieldStored,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

// Consumed/attempted revisions are retained so a recovered description never
// supplies a fresh New/copy/rebase authorization or a second generated rule ID.
// A new runtime session must hold imported work for explicit current review.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorRetryHistory(
    [property: JsonRequired] long ConsumedEditorRevision,
    [property: JsonRequired] long AttemptedCreateRevision,
    [property: JsonRequired] long AttemptedCopyRevision,
    [property: JsonRequired] long AttemptedRebaseRevision,
    [property: JsonRequired] bool ExplicitNewOriginDescription);

internal enum MailRulesDocumentDescriptionKind
{
    Unobserved = 0,
    MissingReturned = 1,
    DocumentReturned = 2,
    HeldForReview = 3,
    DocumentIdentityReturned = 4
}

// The complete original publication-request rows retain their exact order,
// duplicate/blank identities, null scope and hidden Thunderbird fields.
// Raw typing instead carries DocumentIdentityReturned, expressly without rows;
// it does not rescan/copy the complete saved document on each keystroke. Neither
// description reconstructs an issuer or writer. Authentic mutation admission
// stays with MailRuleService and the original file/profile owners.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesDocumentDescription(
    [property: JsonRequired] MailRulesDocumentDescriptionKind Kind,
    [property: JsonRequired] string? Generation,
    [property: JsonRequired] string? Fingerprint,
    [property: JsonRequired] IReadOnlyList<MailRuleDefinition>? Rules);

internal enum MailRulesEditorOriginalOperation
{
    Save = 0,
    CreateHeldAsNew = 1,
    CopyHeldAsNew = 2,
    RebaseHeld = 3,
    Delete = 4,
    MoveUp = 5,
    MoveDown = 6,
    Import = 7,
    Apply = 8
}

internal enum MailRulesEditorOriginalBodyObservation
{
    NotEntered = 0,
    RefusedBeforeBody = 1,
    EnteredOutcomeUnknown = 2,
    BodyReturned = 3
}

// A returned false is the actual expected-document mismatch: no proposed
// replacement was published. It is not a promise that the private loader made
// no migration, nor proof of cleanup. An exception retains publication unknown.
internal enum MailRulesEditorDocumentPublicationObservation
{
    NotInvoked = 0,
    EnteredOutcomeUnknown = 1,
    ExpectedDocumentMismatchReturned = 2,
    ProposedReplacementReturned = 3
}

// These are separate copied observations of actual lower owners. A known
// bool/SQL result does not prove either retirement returned. Imported required
// but unobserved cleanup must keep Discard held after inert Resume.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorRetirementDescription(
    [property: JsonRequired] bool ManagedDocumentRetirementRequired,
    [property: JsonRequired] bool ManagedDocumentRetirementObserved,
    [property: JsonRequired] bool OriginalApplyOwnersRetirementRequired,
    [property: JsonRequired] bool OriginalApplyOwnersRetirementObserved,
    [property: JsonRequired] bool OriginalNoEffectCaptureOwnersRequired,
    [property: JsonRequired] bool OriginalNoEffectCaptureOwnersObserved);

// Every admitted original remains distinct. These immutable facts are copied
// at the original seams; the live receiver separately owns the encompassing
// Task, exact lower Task, writer settlement and first/secondary failures.
// Existing Apply execution/journal/result owners are reused, never recreated.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorSubmittedAction(
    [property: JsonRequired] long HistoricalActionSequence,
    [property: JsonRequired] MailRulesEditorOriginalOperation Operation,
    [property: JsonRequired] MailRulesEditorRawInput InputAtAdmission,
    [property: JsonRequired] MailRulesEditorOriginalBodyObservation BodyObservation,
    [property: JsonRequired] MailRulesEditorDocumentPublicationObservation PublicationObservation,
    [property: JsonRequired] MailRulesEditorRetirementDescription Retirement,
    [property: JsonRequired] MailRulesDocumentDescription? OriginalExpectedDocument,
    [property: JsonRequired] IReadOnlyList<MailRuleDefinition>? ProposedRules,
    [property: JsonRequired] IReadOnlyList<string>? OriginalTouchedIds,
    [property: JsonRequired] string? OriginalGeneratedRuleId,
    [property: JsonRequired] RuleOriginalApplyResult? ReturnedOriginalApplyDescription,
    [property: JsonRequired] MailRulesEditorPreviewCaptureDescription? ReturnedOriginalPreviewCaptureDescription,
    [property: JsonRequired] bool FullReturnObserved,
    [property: JsonRequired] bool FailedUnknown,
    [property: JsonRequired] bool OriginalImportEntered,
    [property: JsonRequired] bool OriginalImportReturnObserved,
    [property: JsonRequired] MailRuleImportExportResult? ReturnedOriginalImportDescription,
    [property: JsonRequired] bool OriginalNativeAttemptEntered,
    [property: JsonRequired] NativeRulesAttemptResult? ReturnedOriginalNativeDescription);

// App-owned descriptive bytes and scalar return facts only. In particular,
// this never deserializes/reconstructs the internal domain capture constructor,
// its issuer, actual SQL return, original operation or no-effect/retry authority.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record MailRulesEditorPreviewCaptureDescription(
    [property: JsonRequired] string ExecutionId,
    [property: JsonRequired] string DatabaseEpoch,
    [property: JsonRequired] long JournalHeadRevision,
    [property: JsonRequired] string RequestFingerprint,
    [property: JsonRequired] string CaptureSha256,
    [property: JsonRequired] RuleOriginalPreviewCaptureDisposition Disposition,
    [property: JsonRequired] int FormatVersion,
    [property: JsonRequired] string DocumentGeneration,
    [property: JsonRequired] string DocumentFingerprint,
    [property: JsonRequired] string WholeReason,
    [property: JsonRequired] string CaptureBase64);
