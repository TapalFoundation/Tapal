// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum MailActionId
{
    Reply = 0,
    ReplyAll = 1,
    Forward = 2,
    Archive = 3,
    DeleteToTrash = 4,
    DeletePermanently = 5,
    ToggleRead = 6,
    ToggleStar = 7,
    SnoozeOrRemind = 8,
    MoveToFolder = 9,
    ApplyLabel = 10,
    Unsubscribe = 11
}

[Flags]
public enum MailActionSurface
{
    None = 0,
    Row = 1 << 0,
    Reader = 1 << 1,
    Bulk = 1 << 2,
    CommandPalette = 1 << 3,
    Keyboard = 1 << 4,
    NativeAccessibility = 1 << 5,
    AllDailySurfaces = Row | Reader | Bulk | CommandPalette | Keyboard | NativeAccessibility
}

public enum MailActionRecoveryKind
{
    PreCommitCancel = 0,
    TrashRecoverable = 1,
    PostEffectUndo = 2,
    IrreversibleExplicitConfirm = 3
}

public sealed record MailActionExecutionContext(
    string? AccountId,
    string? ProviderProfileId,
    bool HasSelection,
    int SelectedCount,
    bool CanModifyProviderMailbox,
    bool SupportsMoveOrArchive,
    bool SupportsLabels,
    bool SupportsUnsubscribeHeader,
    bool HasVerifiedSendIdentity);

public sealed record MailActionAvailability(
    bool IsEnabled,
    string DisabledReason,
    string RecoveryGuidance);

public sealed record MailActionDescriptor(
    MailActionId Id,
    string CanonicalCommandName,
    string Label,
    string KeyboardShortcut,
    string AccessibilityName,
    string AccessibilityHint,
    MailActionSurface SupportedSurfaces,
    MailActionRecoveryKind RecoveryKind,
    string SourceSummary,
    string ConsequenceSummary)
{
    public MailActionAvailability EvaluateAvailability(MailActionExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.HasSelection || context.SelectedCount <= 0)
        {
            return new MailActionAvailability(
                false,
                $"Select at least one message before running {Label}.",
                "Select a message row or open a message in the reader first.");
        }

        if (Id is MailActionId.Reply or MailActionId.ReplyAll or MailActionId.Forward &&
            !context.HasVerifiedSendIdentity)
        {
            return new MailActionAvailability(
                false,
                $"Cannot {Label}: account has no active sender identity.",
                "Verify or choose a configured sender identity in Account Settings.");
        }

        if (Id is MailActionId.Archive or MailActionId.DeleteToTrash or MailActionId.DeletePermanently or
            MailActionId.ToggleRead or MailActionId.ToggleStar or MailActionId.MoveToFolder or MailActionId.ApplyLabel &&
            !context.CanModifyProviderMailbox)
        {
            return new MailActionAvailability(
                false,
                $"Cannot {Label}: {context.ProviderProfileId ?? "account"} mailbox is read-only or disconnected.",
                "Reconnect or verify write permissions for the selected account before retrying.");
        }

        if (Id is MailActionId.Archive or MailActionId.MoveToFolder && !context.SupportsMoveOrArchive)
        {
            return new MailActionAvailability(
                false,
                $"{Label} is unavailable for this provider/mailbox.",
                "Check provider folder capabilities or keep message locally indexed.");
        }

        if (Id == MailActionId.ApplyLabel && !context.SupportsLabels)
        {
            return new MailActionAvailability(
                false,
                "Labels are not supported by this provider.",
                "Use Move to Folder instead for providers without native labels.");
        }

        if (Id == MailActionId.Unsubscribe && !context.SupportsUnsubscribeHeader)
        {
            return new MailActionAvailability(
                false,
                "No verified List-Unsubscribe header is present on the selected message.",
                "Inspect sender headers in the reader or block future messages from New Sender controls.");
        }

        return new MailActionAvailability(true, string.Empty, ConsequenceSummary);
    }
}

/// <summary>
/// Unified reviewed daily-mail action descriptor &amp; 6-surface command-parity contract
/// covering Row, Reader, Bulk, CommandPalette, Keyboard, and NativeAccessibility.
/// </summary>
public sealed class TapalMailActionDescriptorCatalog
{
    public static readonly IReadOnlyList<MailActionDescriptor> All =
    [
        new(MailActionId.Reply, "mail.reply", "Reply", "R", "Reply to sender", "Reply to sender", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PreCommitCancel, "Opens draft in composer using selected identity.", "Creates local reply draft before any send."),
        new(MailActionId.ReplyAll, "mail.reply-all", "Reply All", "Shift+R", "Reply to all recipients", "Reply to all recipients", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PreCommitCancel, "Copies To/Cc recipients into local draft.", "Creates local reply-all draft before any send."),
        new(MailActionId.Forward, "mail.forward", "Forward", "F", "Forward message", "Forward message", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PreCommitCancel, "Copies selected message body and reviewed attachments.", "Creates local forward draft before any send."),
        new(MailActionId.Archive, "mail.archive", "Archive", "E", "Archive message", "Move message out of Inbox", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Uses provider Archive/All Mail operation.", "Removes message from Inbox while retaining it in Archive."),
        new(MailActionId.DeleteToTrash, "mail.delete-trash", "Move to Trash", "Delete", "Move message to Trash", "Move message to Trash folder", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.TrashRecoverable, "Moves message to provider Trash.", "Recoverable from Trash until provider retention expires."),
        new(MailActionId.DeletePermanently, "mail.delete-permanent", "Delete Permanently", "Shift+Delete", "Delete message permanently", "Permanently remove message after confirmation", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.IrreversibleExplicitConfirm, "Executes permanent provider purge.", "Irreversible deletion; requires explicit review confirmation."),
        new(MailActionId.ToggleRead, "mail.toggle-read", "Mark Read / Unread", "U", "Toggle read state", "Toggle read or unread state", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Updates local and provider read flag.", "Reversible flag toggle."),
        new(MailActionId.ToggleStar, "mail.toggle-star", "Star / Unstar", "S", "Toggle star flag", "Star or unstar message", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Updates local and provider flagged state.", "Reversible flag toggle."),
        new(MailActionId.SnoozeOrRemind, "mail.remind", "Remind Me", "B", "Set local mail reminder", "Schedule follow-up reminder", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Stores reminder in encrypted local store.", "Reversible local reminder; never modifies provider mailbox."),
        new(MailActionId.MoveToFolder, "mail.move", "Move to Folder", "V", "Move message to folder", "Move message to chosen folder", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Relocates message within provider folders.", "Move recorded with undo-stack entry."),
        new(MailActionId.ApplyLabel, "mail.label", "Apply Label", "L", "Apply provider label", "Apply or toggle provider label", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.PostEffectUndo, "Attaches provider label when supported.", "Label update recorded with undo entry."),
        new(MailActionId.Unsubscribe, "mail.unsubscribe", "Unsubscribe", "Shift+U", "Unsubscribe from sender list", "Review and execute List-Unsubscribe", MailActionSurface.AllDailySurfaces, MailActionRecoveryKind.IrreversibleExplicitConfirm, "Shows exact HTTP/Mailto target before request.", "Sends reviewed unsubscribe request only after confirmation.")
    ];

    private static readonly IReadOnlyDictionary<MailActionId, MailActionDescriptor> ById =
        All.ToDictionary(d => d.Id);

    public MailActionDescriptor GetRequired(MailActionId id) => ById[id];

    public bool ValidateFullSurfaceParity(out IReadOnlyList<string> gaps)
    {
        var issues = new List<string>();
        foreach (var item in All)
        {
            if (item.SupportedSurfaces != MailActionSurface.AllDailySurfaces)
            {
                issues.Add($"{item.Id} missing one or more required surfaces: {item.SupportedSurfaces}");
            }
            if (string.IsNullOrWhiteSpace(item.CanonicalCommandName) ||
                string.IsNullOrWhiteSpace(item.AccessibilityName) ||
                string.IsNullOrWhiteSpace(item.KeyboardShortcut))
            {
                issues.Add($"{item.Id} missing canonical metadata.");
            }
        }

        gaps = issues.AsReadOnly();
        return issues.Count == 0;
    }
}
