// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum MailActionScopeKind
{
    SelectedMessage = 0,
    VisibleThread = 1,
    LoadedMailboxSlice = 2,
    VirtualFullMailbox = 3
}

public enum BulkMailOperationKind
{
    MarkRead = 0,
    Archive = 1,
    Delete = 2,
    MoveToFolder = 3,
    Unsubscribe = 4,
    BlockSender = 5,
    MarkJunk = 6
}

public sealed record AttachmentSourceAttribution(
    string AttachmentId,
    string FileName,
    string SourceMessageId,
    string AccountId,
    string Subject);

public sealed record ThreadToggleContinuitySnapshot(
    string ThreadId,
    string FocusedMessageId,
    string? ActiveReplyDraftId,
    bool WasExpanded,
    IReadOnlyList<AttachmentSourceAttribution> AttachmentSources);

public sealed record BulkSelectionItemDescriptor(
    string MessageId,
    string AccountId,
    string FolderName,
    string? CategoryName,
    bool IsProtectedMail,
    bool IsLoadedInCurrentView);

public sealed record BulkActionScopeReceipt(
    MailActionScopeKind ScopeKind,
    BulkMailOperationKind OperationKind,
    int TotalSelectedCount,
    IReadOnlyList<string> DistinctAccounts,
    IReadOnlyList<string> DistinctFolders,
    IReadOnlyList<string> DistinctCategories,
    int ProtectedSkippedCount,
    int LoadedCount,
    int VirtualUnloadedCount,
    bool RequiresFrozenPreview,
    string? FrozenPreviewToken,
    bool RoutesToReviewedCleaningPath,
    string ScopeSummary);

/// <summary>
/// Makes conversation and bulk-action scope explicit (<c>H4-240..241</c>, <c>§8.6</c>):
/// selected message vs visible thread vs mailbox, reply/focus continuity across expand/collapse,
/// per-attachment source-message attribution, protected skips, frozen previews, and Cleaning handoff.
/// </summary>
public sealed class TapalConversationAndBulkScopeService
{
    public ThreadToggleContinuitySnapshot CaptureThreadToggleContinuity(
        string threadId,
        string focusedMessageId,
        string? activeReplyDraftId,
        bool isExpanded,
        IReadOnlyList<AttachmentSourceAttribution> attachmentSources)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(focusedMessageId);
        return new ThreadToggleContinuitySnapshot(
            threadId,
            focusedMessageId,
            activeReplyDraftId,
            isExpanded,
            attachmentSources.ToArray());
    }

    public string ResolveFocusAfterThreadToggle(
        ThreadToggleContinuitySnapshot prior,
        IReadOnlyList<string> visibleMessageIdsAfterToggle)
    {
        ArgumentNullException.ThrowIfNull(prior);
        if (visibleMessageIdsAfterToggle.Contains(prior.FocusedMessageId, StringComparer.Ordinal))
        {
            return prior.FocusedMessageId;
        }

        return visibleMessageIdsAfterToggle.Count > 0 ? visibleMessageIdsAfterToggle[0] : prior.FocusedMessageId;
    }

    public BulkActionScopeReceipt EvaluateBulkActionScope(
        MailActionScopeKind scopeKind,
        BulkMailOperationKind operationKind,
        IReadOnlyList<BulkSelectionItemDescriptor> selectedItems)
    {
        ArgumentNullException.ThrowIfNull(selectedItems);

        var accounts = selectedItems.Select(static i => i.AccountId).Where(static a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal).OrderBy(static a => a, StringComparer.Ordinal).ToArray();
        var folders = selectedItems.Select(static i => i.FolderName).Where(static f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.Ordinal).OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        var categories = selectedItems.Select(static i => i.CategoryName)
            .Where(static c => !string.IsNullOrWhiteSpace(c))
            .Select(static c => c!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static c => c, StringComparer.Ordinal)
            .ToArray();

        var protectedSkipped = selectedItems.Count(static i => i.IsProtectedMail);
        var loadedCount = selectedItems.Count(static i => i.IsLoadedInCurrentView);
        var virtualCount = selectedItems.Count - loadedCount;

        var routesToCleaning = operationKind is BulkMailOperationKind.Unsubscribe
            or BulkMailOperationKind.BlockSender
            or BulkMailOperationKind.MarkJunk;

        var isIrreversible = operationKind is BulkMailOperationKind.Delete
            or BulkMailOperationKind.BlockSender
            or BulkMailOperationKind.MarkJunk;

        var requiresFrozenPreview = accounts.Length > 1 || selectedItems.Count > 1 || isIrreversible;
        var previewToken = requiresFrozenPreview
            ? $"bulk-preview:{scopeKind}:{operationKind}:{selectedItems.Count}:{string.Join('+', accounts)}"
            : null;

        var summary =
            $"Scope={scopeKind}; Action={operationKind}; Selected={selectedItems.Count} (loaded={loadedCount}, virtual={virtualCount}, protectedSkipped={protectedSkipped}); Accounts={accounts.Length}; Folders={folders.Length}.";

        return new BulkActionScopeReceipt(
            scopeKind,
            operationKind,
            selectedItems.Count,
            accounts,
            folders,
            categories,
            protectedSkipped,
            loadedCount,
            virtualCount,
            requiresFrozenPreview,
            previewToken,
            routesToCleaning,
            summary);
    }
}
