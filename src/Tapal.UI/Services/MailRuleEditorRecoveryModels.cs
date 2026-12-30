// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

// The existing editor owner/draft/target definitions are relocated once,
// so the original live editor and a future typed recovery projection share
// one App-owned shape. A deserialized description is never a live original
// owner, selected row, fresh New authorization, custody lease or Apply grant.
internal enum MailRuleEditorDisposition
{
    NewDraft,
    Attached,
    DetachedForReview,
    ReviewRequired
}

internal sealed record MailRuleEditorTarget(
    string Id, string AccountId, string Name, string? ProviderPath);

internal sealed record MailRuleEditorDraft(
    string Name,
    MailRuleMatchField MatchField,
    string Pattern,
    MailRuleActionKind ActionKind,
    bool StopProcessing,
    bool IsEnabled,
    MailRuleEditorTarget? MoveTarget,
    MailRuleEditorTarget? LabelTarget);

internal sealed record MailRuleEditorOwner(
    long UserRevision,
    MailRuleEditorDisposition Disposition,
    string? SelectedPersistedId,
    string? PersistedDocumentFingerprint,
    MailRuleDefinition? SelectedPersistedBase,
    MailRuleEditorDraft Draft,
    bool ExplicitNewOrigin,
    bool OriginallyAttached);

