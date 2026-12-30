// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum AdaptiveActionSurface
{
    List = 0,
    Reader = 1,
    Composer = 2,
    Cleanup = 3,
    ContextMenu = 4
}

public enum AdaptivePreferenceScopeTier
{
    Device = 0,
    Workspace = 1,
    Account = 2,
    Identity = 3,
    Provider = 4
}

public enum DestructiveOutcomeDisposition
{
    StillCancellablePreCommit = 0,
    TrashRecoverable = 1,
    PostEffectUndo = 2,
    Irreversible = 3
}

public sealed record SurfaceActionBudgetPartition(
    AdaptiveActionSurface Surface,
    int MaxVisibleActions,
    IReadOnlyList<MailActionId> VisibleActions,
    IReadOnlyList<MailActionId> OverflowActions,
    string OverflowMenuLabel,
    MailActionId SafetyPathAction);

public sealed record GestureSafetySpec(
    string GestureName,
    MailActionId MappedAction,
    bool IsReversibleByDefault,
    bool HasNonGestureCommandEquivalent,
    MailActionId CommandEquivalentAction);

public sealed record DestructiveActionReceipt(
    MailActionId Action,
    DestructiveOutcomeDisposition Disposition,
    bool IsPreCommitDelay,
    bool IsMovedToTrashWithUndoStack,
    bool RequiresExplicitConfirmation,
    string Summary);

public sealed record TypedPreferenceScopeDescriptor(
    string PreferenceId,
    AdaptivePreferenceScopeTier ScopeTier,
    string DefaultValueSummary,
    string PreviewValueSummary,
    bool SupportsPreviewCancelReset,
    string RestartBehavior,
    string TransferAndPlatformScope);

public sealed record ReviewSelectionFreezeTicket(
    Guid TicketId,
    string ActiveFilterKey,
    string ActiveGroupKey,
    IReadOnlyList<string> FrozenSelectedMessageIds,
    DateTimeOffset FrozenAtUtc);

public sealed record RefreshMembershipChangeExplanation(
    int AddedCount,
    int RemovedCount,
    string ExplanationSummary);

/// <summary>
/// Implements CMP-012 adaptive action budgets, labeled overflow, reorder/reset,
/// reversible gestures, pre-commit vs Trash-recoverable vs irreversible receipts,
/// typed preference scopes, and review selection/membership freeze guards.
/// </summary>
public sealed class TapalAdaptiveActionBudgetService
{
    private readonly Dictionary<AdaptiveActionSurface, int> budgets = new()
    {
        [AdaptiveActionSurface.List] = 3,
        [AdaptiveActionSurface.Reader] = 4,
        [AdaptiveActionSurface.Composer] = 3,
        [AdaptiveActionSurface.Cleanup] = 4,
        [AdaptiveActionSurface.ContextMenu] = 5
    };

    private readonly Dictionary<AdaptiveActionSurface, IReadOnlyList<MailActionId>> defaultOrders = new()
    {
        [AdaptiveActionSurface.List] = [MailActionId.Archive, MailActionId.DeleteToTrash, MailActionId.ToggleRead, MailActionId.ToggleStar, MailActionId.SnoozeOrRemind, MailActionId.MoveToFolder],
        [AdaptiveActionSurface.Reader] = [MailActionId.Reply, MailActionId.ReplyAll, MailActionId.Forward, MailActionId.Archive, MailActionId.DeleteToTrash, MailActionId.Unsubscribe, MailActionId.DeletePermanently],
        [AdaptiveActionSurface.Composer] = [MailActionId.Forward, MailActionId.DeleteToTrash, MailActionId.SnoozeOrRemind, MailActionId.ApplyLabel],
        [AdaptiveActionSurface.Cleanup] = [MailActionId.Archive, MailActionId.DeleteToTrash, MailActionId.Unsubscribe, MailActionId.ApplyLabel, MailActionId.DeletePermanently],
        [AdaptiveActionSurface.ContextMenu] = [MailActionId.Reply, MailActionId.Forward, MailActionId.Archive, MailActionId.ToggleRead, MailActionId.MoveToFolder, MailActionId.DeleteToTrash, MailActionId.DeletePermanently]
    };

    private readonly Dictionary<AdaptiveActionSurface, IReadOnlyList<MailActionId>> customOrders = new();

    public IReadOnlyList<MailActionId> GetSurfaceActions(AdaptiveActionSurface surface) =>
        customOrders.TryGetValue(surface, out var custom) ? custom : defaultOrders[surface];

    public SurfaceActionBudgetPartition PartitionSurfaceActions(AdaptiveActionSurface surface)
    {
        var ordered = GetSurfaceActions(surface);
        var limit = budgets[surface];
        var visible = ordered.Take(limit).ToArray();
        var overflow = ordered.Skip(limit).ToArray();
        var safetyAction = ordered.Contains(MailActionId.Archive)
            ? MailActionId.Archive
            : ordered[0];

        return new SurfaceActionBudgetPartition(
            surface,
            limit,
            visible,
            overflow,
            OverflowMenuLabel: $"More actions ({overflow.Length})",
            SafetyPathAction: safetyAction);
    }

    public SurfaceActionBudgetPartition ReorderSurfaceActions(
        AdaptiveActionSurface surface,
        IReadOnlyList<MailActionId> reordered)
    {
        ArgumentNullException.ThrowIfNull(reordered);
        var baseline = defaultOrders[surface];
        if (reordered.Count == 0 || reordered.Any(id => !baseline.Contains(id)))
        {
            throw new ArgumentException("Reordered actions must match valid surface commands.", nameof(reordered));
        }

        customOrders[surface] = reordered.Distinct().ToArray();
        return PartitionSurfaceActions(surface);
    }

    public SurfaceActionBudgetPartition ResetSurfaceActions(AdaptiveActionSurface surface)
    {
        customOrders.Remove(surface);
        return PartitionSurfaceActions(surface);
    }

    public static bool ValidateGestureReversibility(GestureSafetySpec spec, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.HasNonGestureCommandEquivalent)
        {
            failureReason = "Gesture must never be the exclusive path; a command equivalent is required.";
            return false;
        }
        if (!spec.IsReversibleByDefault || spec.MappedAction == MailActionId.DeletePermanently)
        {
            failureReason = "Default gestures must remain reversible and cannot map directly to permanent deletion.";
            return false;
        }

        failureReason = string.Empty;
        return true;
    }

    public static DestructiveActionReceipt BuildDestructiveReceipt(
        MailActionId action,
        bool isStillPreCommitPending,
        bool wasMovedToTrashWithUndoEntry)
    {
        if (action == MailActionId.DeletePermanently)
        {
            return new DestructiveActionReceipt(
                action,
                DestructiveOutcomeDisposition.Irreversible,
                IsPreCommitDelay: false,
                IsMovedToTrashWithUndoStack: false,
                RequiresExplicitConfirmation: true,
                Summary: "Permanently deleted after explicit confirmation; cannot be recovered.");
        }

        if (isStillPreCommitPending && !wasMovedToTrashWithUndoEntry)
        {
            return new DestructiveActionReceipt(
                action,
                DestructiveOutcomeDisposition.StillCancellablePreCommit,
                IsPreCommitDelay: true,
                IsMovedToTrashWithUndoStack: false,
                RequiresExplicitConfirmation: false,
                Summary: "Action is still cancellable inside the bounded pre-commit window before commit.");
        }

        if (wasMovedToTrashWithUndoEntry || action == MailActionId.DeleteToTrash)
        {
            // Explicitly distinguish Trash-recoverable post-effect undo from a pre-commit delay!
            return new DestructiveActionReceipt(
                action,
                DestructiveOutcomeDisposition.TrashRecoverable,
                IsPreCommitDelay: false,
                IsMovedToTrashWithUndoStack: true,
                RequiresExplicitConfirmation: false,
                Summary: "Moved to Trash after commit; recoverable via post-effect Undo stack or Trash folder (not pre-commit delay).");
        }

        return new DestructiveActionReceipt(
            action,
            DestructiveOutcomeDisposition.PostEffectUndo,
            IsPreCommitDelay: false,
            IsMovedToTrashWithUndoStack: false,
            RequiresExplicitConfirmation: false,
            Summary: "Provider mutation committed; reversible via post-effect Undo.");
    }

    public static TypedPreferenceScopeDescriptor BuildScopeDescriptor(
        string preferenceId,
        AdaptivePreferenceScopeTier tier,
        string defaultValueSummary,
        string previewValueSummary) =>
        new(
            preferenceId,
            tier,
            defaultValueSummary,
            previewValueSummary,
            SupportsPreviewCancelReset: true,
            RestartBehavior: tier == AdaptivePreferenceScopeTier.Device
                ? "Persists in encrypted local store and restores identically on app restart."
                : "Restores per scoped key without altering unrelated accounts or identities.",
            TransferAndPlatformScope: $"Local encrypted persistence; {tier} scope; desktop & mobile Hosts.");

    public static ReviewSelectionFreezeTicket FreezeSelectionForReview(
        string activeFilterKey,
        string activeGroupKey,
        IReadOnlyList<string> selectedMessageIds,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(selectedMessageIds);
        return new ReviewSelectionFreezeTicket(
            Guid.NewGuid(),
            activeFilterKey ?? string.Empty,
            activeGroupKey ?? string.Empty,
            selectedMessageIds.ToArray(),
            nowUtc);
    }

    public static RefreshMembershipChangeExplanation ExplainPostReviewRefreshDiff(
        ReviewSelectionFreezeTicket frozenTicket,
        IReadOnlyCollection<string> liveMessageIdsAfterRefresh)
    {
        ArgumentNullException.ThrowIfNull(frozenTicket);
        ArgumentNullException.ThrowIfNull(liveMessageIdsAfterRefresh);

        var frozenSet = frozenTicket.FrozenSelectedMessageIds.ToHashSet(StringComparer.Ordinal);
        var added = liveMessageIdsAfterRefresh.Count(id => !frozenSet.Contains(id));
        var removed = frozenSet.Count(id => !liveMessageIdsAfterRefresh.Contains(id, StringComparer.Ordinal));

        return new RefreshMembershipChangeExplanation(
            added,
            removed,
            $"Frozen review selection stayed pinned during mutation; subsequent refresh added {added} and removed {removed} item(s).");
    }
}
