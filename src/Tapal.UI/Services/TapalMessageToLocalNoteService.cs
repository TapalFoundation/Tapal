// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record LocalNoteFromMailDraftState(
    string DraftId,
    string DatabaseEpoch,
    MailSourceLifetimeClaim SourceMail,
    string Title,
    string Body,
    bool IncludeAttachmentMetadataPreview,
    bool IsSourceCurrentlyAvailable,
    bool IsDeleted,
    bool IsProviderSynchronized,
    string PrivacyPreview);

public sealed record LocalNoteSourceReturnDecision(
    bool CanReturnToSource,
    string? TargetMessageId,
    string DisclosureMessage);

/// <summary>
/// Mail-to-local-note lifecycle coordinator (<c>L2878</c>), reusing canonical <see cref="JournalMailReference"/>
/// semantics without creating a duplicate note store, task-as-note conflation, or provider-sync overclaims.
/// </summary>
public sealed class TapalMessageToLocalNoteService
{
    public LocalNoteFromMailDraftState CreateDraftFromMessage(
        string databaseEpoch,
        MailSourceLifetimeClaim sourceMail,
        string? suggestedTitle,
        string? initialBody,
        bool includeAttachmentMetadataPreview = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseEpoch);
        ArgumentNullException.ThrowIfNull(sourceMail);

        return new LocalNoteFromMailDraftState(
            DraftId: Guid.NewGuid().ToString("N"),
            DatabaseEpoch: databaseEpoch,
            SourceMail: sourceMail,
            Title: string.IsNullOrWhiteSpace(suggestedTitle) ? "Mail Note" : suggestedTitle.Trim(),
            Body: initialBody ?? string.Empty,
            IncludeAttachmentMetadataPreview: includeAttachmentMetadataPreview,
            IsSourceCurrentlyAvailable: true,
            IsDeleted: false,
            IsProviderSynchronized: false,
            PrivacyPreview: includeAttachmentMetadataPreview
                ? "Stored privately in local encrypted journal with attachment names only (never uploaded)."
                : "Stored privately in local encrypted journal; source attachments are omitted.");
    }

    public JournalMailReference BuildJournalLinkReference(LocalNoteFromMailDraftState draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return new JournalMailReference(draft.DatabaseEpoch, draft.SourceMail);
    }

    public LocalNoteFromMailDraftState SoftDelete(LocalNoteFromMailDraftState draft) =>
        draft with { IsDeleted = true };

    public LocalNoteFromMailDraftState Restore(LocalNoteFromMailDraftState draft) =>
        draft with { IsDeleted = false };

    public LocalNoteSourceReturnDecision EvaluateReturnToSource(
        LocalNoteFromMailDraftState draft,
        MailSourceLifetimeClaim? currentStoreClaim)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.IsDeleted)
        {
            return new(false, null, "Restore this local note before returning to its source message.");
        }

        if (currentStoreClaim is null ||
            !string.Equals(currentStoreClaim.AccountId, draft.SourceMail.AccountId, StringComparison.Ordinal) ||
            !string.Equals(currentStoreClaim.MessageId, draft.SourceMail.MessageId, StringComparison.Ordinal) ||
            !string.Equals(currentStoreClaim.MessageLocalIncarnationToken, draft.SourceMail.MessageLocalIncarnationToken, StringComparison.Ordinal))
        {
            return new(false, null, "The original source message is unavailable or its local incarnation changed.");
        }

        return new(true, currentStoreClaim.MessageId, "Verified original source message available locally.");
    }
}
