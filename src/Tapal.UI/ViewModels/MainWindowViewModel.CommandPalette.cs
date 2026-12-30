using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static readonly CommandPaletteItemViewModel[] DefaultCommandPaletteItems =
    [
        new("compose", "New Message", "Open the composer.", "Ctrl+N"),
        new("format-bold", "Bold Text", "Insert bold plain-text markers in the open composer.", "Ctrl+B"),
        new("format-italic", "Italic Text", "Insert italic plain-text markers in the open composer.", "Ctrl+I"),
        new("format-bulleted-list", "Bulleted List", "Insert a plain-text bullet list starter in the open composer.", "Ctrl+Shift+8"),
        new("format-quote-block", "Quote Block", "Insert a quoted-text starter in the open composer.", "Ctrl+Shift+Q"),
        new("reply", "Reply", "Reply to the selected message.", "Ctrl+R"),
        new("reply-all", "Reply All", "Reply to sender and copied recipients.", "Shift+Ctrl+R"),
        new("forward", "Forward", "Forward the selected message.", "Shift+Ctrl+F"),
        new("archive", "Archive", "Move the selected message to Archive.", "Ctrl+Shift+A"),
        new("delete", "Delete", "Move the selected message to Trash.", "Delete"),
        new("junk", "Junk", "Move the selected message to Junk.", "Shift+Ctrl+J"),
        new("move", "Move", "Move to the selected folder target.", "Shift+Ctrl+M"),
        new("undo-message", "Review or Undo Message Move", "Restore only a move with a verified original placement and account; older entries remain held for review.", "Ctrl+K, Undo"),
        new("snooze", "Snooze", "Snooze the selected message reminder.", "Ctrl+Shift+S"),
        new("follow-up", "Follow Up", "Add a follow-up reminder to the selected message.", "Ctrl+Shift+U"),
        new("label", "Label", "Apply the selected label or category.", "Ctrl+Shift+Y"),
        new("flag", "Flag", "Toggle the selected message flag.", "Ctrl+Shift+L"),
        new("search", "Search", "Focus and select the current mailbox search.", "Ctrl+F"),
        new("advanced-search", "Toggle Advanced Search", "Show or hide structured mail search filters (From, To, Subject, Date, Folder).", "Ctrl+K, Filters"),
        new("refresh", "Refresh Mail", "Sync the current account folders and message list.", "F5"),
        new("mail", "Mail Workspace", "Return to the mailbox, message list, and reading pane.", "Ctrl+K, Mail"),
        new("cleaning", "Cleaning Assistant", "Open the cleanup workspace for scans, groups, previews, and history.", "Ctrl+K, Clean"),
        new("apply-cleanup", "Apply Cleanup Decision", "Apply the selected Cleaning Assistant action. Protected or destructive work still keeps its existing review and confirmation gates.", "Ctrl+K, Apply"),
        new("calendar", "Calendar", "Open the Calendar workspace for agenda, month, events, and reminders.", "Ctrl+K, Calendar"),
        new("journal", "Journal", "Open private local notes and original source links.", "Ctrl+K, Journal"),
        new("contacts", "Contacts", "Open the contacts companion panel beside the mailbox.", "Ctrl+K, Contacts"),
        new("tasks", "Tasks", "Open durable local tasks and message follow-through.", "Ctrl+K, Tasks"),
        new("files", "Files", "Search and safely reuse attachments across local mail.", "Ctrl+K, Files"),
        new("settings", "Settings", "Open the settings control center from the right workspace rail.", "Ctrl+K, Settings"),
        new("appearance", "Appearance Settings", "Open theme and motion controls.", "Ctrl+K, Appearance"),
        new("privacy", "Privacy Settings", "Open privacy controls for remote content, attachments, local Assistant suggestions, and support redaction.", "Ctrl+K, Privacy"),
        new("notifications", "Notifications", "Open focus, badge, privacy, quiet-hours, and attention controls.", "Ctrl+K, Notifications"),
        new("safety", "Safety", "Open blocked senders, safe senders, and Junk cleanup preview.", "Ctrl+K, Safety"),
        new("audit", "Activity", "Open local activity history for user and helper actions.", "Ctrl+K, Activity"),
        new("ai", "Assistant", "Open private Assistant suggestions and model status.", "Ctrl+K, Assistant"),
        new("agents", "Helpers", "Open trusted local helper access, app-change previews, and audit shortcuts.", "Ctrl+K, Helpers"),
        new("next-message", "Next Message", "Select the next visible message.", "Ctrl+Down"),
        new("previous-message", "Previous Message", "Select the previous visible message.", "Ctrl+Up"),
        new("toggle-right-rail", "Toggle Context Rail", "Show or hide the Context Rail and restore visible navigation.", "Ctrl+K, Rail"),
        new("reset-right-rail", "Reset Context Rail Modules", "Restore default Context Rail module order, visibility, and startup mode.", "Ctrl+K, Reset Rail"),
        new("shortcuts", "Shortcut Overlay", "Show keyboard shortcuts.", "Ctrl+/")
    ];
    private static readonly ShortcutGroupViewModel[] DefaultShortcutGroups =
    [
        new(
            "Navigation",
            [
                new("Commands", "Search and run Tapal actions.", "Ctrl+K"),
                new("Keyboard Shortcuts", "Open this grouped shortcut reference.", "Ctrl+/"),
                new("Mail Workspace", "Return to the mailbox and reading pane.", "Ctrl+K, Mail"),
                new("Cleaning Assistant", "Open the cleanup workspace.", "Ctrl+K, Clean"),
                new("Calendar", "Open the Calendar workspace.", "Ctrl+K, Calendar"),
                new("Journal", "Open private notes and their source links.", "Ctrl+K, Journal"),
                new("Contacts", "Open the contacts companion panel beside mail.", "Ctrl+K, Contacts"),
                new("Tasks", "Open local tasks linked to mail.", "Ctrl+K, Tasks"),
                new("Files", "Search, preview, and reuse local mail attachments.", "Ctrl+K, Files"),
                new("Settings", "Open the settings control center from the right workspace rail.", "Ctrl+K, Settings")
            ]),
        new(
            "Mail",
            [
                new("Search", "Focus and select the current mailbox search.", "Ctrl+F"),
                new("Refresh", "Refresh mail for the selected account or folder.", "F5"),
                new("Reply", "Reply to the selected message.", "Ctrl+R"),
                new("Reply All", "Reply to all recipients.", "Shift+Ctrl+R"),
                new("Forward", "Forward the selected message.", "Shift+Ctrl+F"),
                new("Archive", "Move the selected message to Archive.", "Ctrl+Shift+A"),
                new("Delete", "Move the selected message to Trash.", "Delete"),
                new("Move To Junk", "Move the selected message to Junk.", "Shift+Ctrl+J"),
                new("Move To Folder", "Move the selected message to the chosen folder.", "Shift+Ctrl+M"),
                new("Flag", "Toggle the selected message flag.", "Ctrl+Shift+L")
            ]),
        new(
            "Compose",
            [
                new("New Message", "Open the focused composer.", "Ctrl+N"),
                new("Send", "Queue or send the current draft when it is safe.", "Ctrl+Enter"),
                new("Bold Text", "Insert bold plain-text markers in the open composer.", "Ctrl+B"),
                new("Italic Text", "Insert italic plain-text markers in the open composer.", "Ctrl+I"),
                new("Bulleted List", "Insert a plain-text bullet list starter in the open composer.", "Ctrl+Shift+8"),
                new("Quote Block", "Insert a quoted-text starter in the open composer.", "Ctrl+Shift+Q")
            ]),
        new(
            "Clean",
            [
                new("Open Cleaning Assistant", "Scan, review groups, preview actions, and inspect history.", "Ctrl+K, Clean"),
                new("Apply Cleanup Decision", "Apply the selected cleanup action. Protected or destructive work still keeps its review and confirmation gates.", "Ctrl+K, Apply"),
                new("Snooze", "Add or update a reminder for the selected message.", "Ctrl+Shift+S"),
                new("Follow Up", "Add a follow-up reminder to the selected message.", "Ctrl+Shift+U")
            ]),
        new(
            "Search And Organization",
            [
                new("Apply Label Or Category", "Apply the selected provider-neutral label/category.", "Ctrl+Shift+Y"),
                new("Next Message", "Select the next visible message.", "Ctrl+Down"),
                new("Previous Message", "Select the previous visible message.", "Ctrl+Up")
            ]),
        new(
            "Settings",
            [
                new("Settings", "Open Accounts, Notifications, Privacy, Cleanup, Helpers, Support, and About Tapal from the right workspace rail.", "Ctrl+K, Settings"),
                new("Appearance Settings", "Open theme and reduced-motion controls.", "Ctrl+K, Appearance"),
                new("Notifications", "Open focus, badge, quiet-hours, and notification privacy controls.", "Ctrl+K, Notifications"),
                new("Privacy", "Open Privacy from settings or the empty-mailbox shell.", "Ctrl+K, Privacy"),
                new("Safety", "Open sender safety, blocked senders, and Junk cleanup.", "Ctrl+K, Safety")
            ]),
        new(
            "Helpers",
            [
                new("Helpers", "Open trusted local helper access and app-change previews.", "Ctrl+K, Helpers"),
                new("Activity", "Open local activity history.", "Ctrl+K, Activity"),
                new("Assistant", "Open private Assistant suggestions and model status.", "Ctrl+K, Assistant")
            ])
    ];

    public ObservableCollection<CommandPaletteItemViewModel> CommandPaletteItems { get; } = [];

    public IReadOnlyList<ShortcutGroupViewModel> ShortcutGroups { get; } = DefaultShortcutGroups;

    private bool isCommandPaletteOpen;
    private long commandPaletteSessionRevision;
    private long commandPaletteItemSelectionRevision;
    private long commandPaletteQueryIntentRevision;
    private long commandPalettePublishedQueryRevision;
    private int commandPaletteRefreshDepth;
    private bool commandPaletteProjectionHeld;

    private bool isShortcutOverlayOpen;

    private string commandPaletteQuery = string.Empty;

    public string CommandPaletteQuery
    {
        get => commandPaletteQuery;
        set
        {
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
            var intent = checked(++commandPaletteQueryIntentRevision);
            if (string.Equals(commandPaletteQuery, value, StringComparison.Ordinal))
            {
                RefreshCommandPaletteItems();
                return;
            }
            OnPropertyChanging(nameof(CommandPaletteQuery));
            if (intent != commandPaletteQueryIntentRevision) return;
            commandPaletteQuery = value;
            RefreshCommandPaletteItems();
            if (string.Equals(commandPaletteQuery, value, StringComparison.Ordinal))
                OnPropertyChanged(nameof(CommandPaletteQuery));
        }
    }

    private CommandPaletteItemViewModel? selectedCommandPaletteItem;

    public CommandPaletteItemViewModel? SelectedCommandPaletteItem
    {
        get => selectedCommandPaletteItem;
        set
        {
            if (statusPresentationActor is { IsCurrentActor: false })
                throw new global::Tapal.App.ViewModels.StatusPresentationAffinityException();
            var intent = checked(++commandPaletteItemSelectionRevision);
            if (EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                    selectedCommandPaletteItem, value)) return;
            OnPropertyChanging(nameof(SelectedCommandPaletteItem));
            OnPropertyChanging(nameof(CanRunSelectedCommandPaletteAction));
            if (intent != commandPaletteItemSelectionRevision) return;
            selectedCommandPaletteItem = value;
            if (!EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                    selectedCommandPaletteItem, value)) return;
            OnPropertyChanged(nameof(SelectedCommandPaletteItem));
            if (!EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                    selectedCommandPaletteItem, value)) return;
            OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction));
            if (EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                    selectedCommandPaletteItem, value))
                RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged();
        }
    }

    public bool HasCommandPaletteResults =>
        !commandPaletteProjectionHeld && CommandPaletteItems.Count > 0;

    public bool CanRunSelectedCommandPaletteAction =>
        !commandPaletteProjectionHeld &&
        commandPalettePublishedQueryRevision == commandPaletteQueryIntentRevision &&
        SelectedCommandPaletteItem is not null && AllowsPreviewPaletteAction(SelectedCommandPaletteItem.ActionKey) &&
        CommandPaletteItems.Contains(SelectedCommandPaletteItem) &&
        (SelectedCommandPaletteItem.ActionKey != "undo-message" || CanUndoMessage) &&
        (!TargetsCurrentMailbox(SelectedCommandPaletteItem.ActionKey) ||
            HasVerifiedMailContentPresentation) &&
        (!ConsumesSelectedMailReader(SelectedCommandPaletteItem.ActionKey) ||
            CaptureCurrentVerifiedMailReader() is
                { Completion.Kind: MailReaderCompletionKind.VerifiedContent });

    private sealed record CommandPaletteTargetStamp(
        MessageRowViewModel Row, long SummaryRevision,
        string AccountId, string MessageId, string LocalIncarnationToken);

    private sealed record CommandPaletteMailWitness(
        long PresentationGeneration,
        MailContentListReceipt List,
        MailReaderAdmissionWitness ReaderAdmission,
        CommandPaletteTargetStamp[] TargetRows,
        VerifiedMailReaderReceipt? Reader,
        bool RequiresMoveTarget,
        FolderMoveTargetViewModel? MoveTarget,
        bool RequiresLabelTarget,
        LabelCategoryTargetViewModel? LabelTarget,
        ReminderActionIntent? Reminder,
        long BulkSelectionIntentRevision,
        long MoveTargetIntentRevision,
        long LabelTargetIntentRevision);

    private sealed record CommandPaletteInvocation(
        CommandPaletteItemViewModel Item,
        CommandPaletteMailWitness? Mail,
        long SessionRevision,
        long ItemSelectionRevision,
        long QueryIntentRevision);

    private static bool TargetsCurrentMailbox(string actionKey) => actionKey is
        "reply" or "reply-all" or "forward" or "archive" or "delete" or
        "junk" or "move" or "snooze" or "follow-up" or "label" or "flag" or
        "next-message" or "previous-message";

    private static bool ConsumesSelectedMailReader(string actionKey) =>
        actionKey is "reply" or "reply-all" or "forward";

    private CommandPaletteInvocation? CaptureCommandPaletteInvocation()
    {
        if (!CanRunSelectedCommandPaletteAction ||
            SelectedCommandPaletteItem is not { } item ||
            statusPresentationActor is { IsCurrentActor: false }) return null;
        if (!TargetsCurrentMailbox(item.ActionKey))
            return new CommandPaletteInvocation(item, null,
                commandPaletteSessionRevision, commandPaletteItemSelectionRevision,
                commandPaletteQueryIntentRevision);
        if (!HasVerifiedMailContentPresentation ||
            mailContentListReceipt is not { } list) return null;
        // Capture values before closing the palette or clearing its query:
        // either notification can replace a summary on the same row object.
        var readerAdmission = CaptureMailReaderAdmissionWitness();
        var targets = TargetRows().ToArray();
        if (readerAdmission.Row is not null &&
                string.IsNullOrWhiteSpace(readerAdmission.RowLocalIncarnationToken) ||
            targets.Any(row => string.IsNullOrWhiteSpace(
                row.Summary.LocalIncarnationToken))) return null;
        var stamps = targets.Select(row => new CommandPaletteTargetStamp(
            row, row.SummaryRevision, row.AccountId, row.Id,
            row.Summary.LocalIncarnationToken!)).ToArray();
        var requiresMoveTarget = item.ActionKey == "move";
        var requiresLabelTarget = item.ActionKey == "label";
        var witness = new CommandPaletteMailWitness(
            mailContentPresentationLeaseGate.Generation, list,
            readerAdmission, stamps,
            ConsumesSelectedMailReader(item.ActionKey)
                ? CaptureCurrentVerifiedMailReader() : null,
            requiresMoveTarget, requiresMoveTarget ? SelectedMoveTarget : null,
            requiresLabelTarget, requiresLabelTarget ? SelectedLabelTarget : null,
            item.ActionKey is "snooze" or "follow-up"
                ? CaptureReminderActionIntent() : null,
            Interlocked.Read(ref bulkSelectionIntentRevision),
            Interlocked.Read(ref selectedMoveTargetIntentRevision),
            Interlocked.Read(ref selectedReaderLabelTargetIntentRevision));
        if (ConsumesSelectedMailReader(item.ActionKey) &&
            witness.Reader?.Completion.Kind !=
                MailReaderCompletionKind.VerifiedContent)
            return null;
        return OwnsCommandPaletteMailWitness(witness)
            ? new CommandPaletteInvocation(item, witness,
                commandPaletteSessionRevision, commandPaletteItemSelectionRevision,
                commandPaletteQueryIntentRevision) : null;
    }

    private bool OwnsCommandPaletteMailWitness(CommandPaletteMailWitness witness)
    {
        if (!OwnsMailReaderAdmissionWitness(witness.ReaderAdmission) ||
            !mailContentPresentationLeaseGate.CanRead(witness.PresentationGeneration) ||
            !ReferenceEquals(mailContentListReceipt, witness.List) ||
            !OwnsMailContentListReceipt(witness.List) ||
            (witness.Reader is not null &&
                !ReferenceEquals(CaptureCurrentVerifiedMailReader(), witness.Reader)) ||
            Interlocked.Read(ref bulkSelectionIntentRevision) != witness.BulkSelectionIntentRevision ||
            (witness.RequiresMoveTarget &&
                (Interlocked.Read(ref selectedMoveTargetIntentRevision) != witness.MoveTargetIntentRevision ||
                 !ReferenceEquals(SelectedMoveTarget, witness.MoveTarget))) ||
            (witness.RequiresLabelTarget &&
                (Interlocked.Read(ref selectedReaderLabelTargetIntentRevision) != witness.LabelTargetIntentRevision ||
                 !ReferenceEquals(SelectedLabelTarget, witness.LabelTarget))) ||
            (witness.Reminder is { } reminder &&
                (!string.Equals(ReminderDelayDays, reminder.SnoozeDelayDays,
                    StringComparison.Ordinal) ||
                 !string.Equals(FollowUpDelayDays, reminder.FollowUpDelayDays,
                    StringComparison.Ordinal) ||
                 !string.Equals(FollowUpNote, reminder.FollowUpNote,
                    StringComparison.Ordinal) ||
                 Volatile.Read(ref mailReminderSelectionRevision) !=
                    reminder.SelectedReminderRevision))) return false;
        var currentTargets = TargetRows().ToArray();
        if (currentTargets.Length != witness.TargetRows.Length) return false;
        for (var index = 0; index < currentTargets.Length; index++)
        {
            var row = currentTargets[index];
            var stamp = witness.TargetRows[index];
            if (!ReferenceEquals(row, stamp.Row) ||
                row.SummaryRevision != stamp.SummaryRevision ||
                !string.Equals(row.AccountId, stamp.AccountId, StringComparison.Ordinal) ||
                !string.Equals(row.Id, stamp.MessageId, StringComparison.Ordinal) ||
                !string.Equals(row.Summary.LocalIncarnationToken,
                    stamp.LocalIncarnationToken, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private bool OwnsCommandPaletteInvocation(
        CommandPaletteInvocation invocation, long expectedSessionRevision,
        long expectedQueryIntentRevision) =>
        commandPaletteSessionRevision == expectedSessionRevision &&
        commandPaletteItemSelectionRevision == invocation.ItemSelectionRevision &&
        commandPaletteQueryIntentRevision == expectedQueryIntentRevision &&
        ReferenceEquals(SelectedCommandPaletteItem, invocation.Item) &&
        CommandPaletteItems.Contains(invocation.Item) &&
        (invocation.Mail is null || OwnsCommandPaletteMailWitness(invocation.Mail));

    public bool IsCommandPaletteRailItemActive => IsCommandPaletteOpen;

    public bool IsShortcutsRailItemActive => IsShortcutOverlayOpen;

    public bool IsCommandPaletteRailItemVisible => !IsNoAccountStarterRailMode || IsCommandPaletteRailItemActive;

    public bool IsShortcutsRailItemVisible => !IsNoAccountStarterRailMode || IsShortcutsRailItemActive;

    private void OnIsCommandPaletteOpenChanged(bool value)
    {
        commandPaletteSessionRevision = checked(commandPaletteSessionRevision + 1);
        NotifyRightRailItemStateChanged();
    }

    private void OnIsShortcutOverlayOpenChanged(bool value) =>
        NotifyRightRailItemStateChanged();

    [RelayCommand]
    private void OpenCommandPalette()
    {
        IsGlobalSearchFocusRequested = false;
        IsCompactContextRailOpen = false;
        IsCommandPaletteOpen = true;
        IsShortcutOverlayOpen = false;
        RefreshCommandPaletteItems();
        SelectedCommandPaletteItem ??= CommandPaletteItems.FirstOrDefault();
        StatusText = "Commands open";
    }

    [RelayCommand]
    private void CloseCommandPalette()
    {
        IsGlobalSearchFocusRequested = false;
        IsCommandPaletteOpen = false;
        CommandPaletteQuery = string.Empty;
        StatusText = "Mailbox ready";
    }

    [RelayCommand]
    private void ToggleShortcutOverlay()
    {
        IsShortcutOverlayOpen = !IsShortcutOverlayOpen;
        if (IsShortcutOverlayOpen)
        {
            IsCommandPaletteOpen = false;
            StatusText = "Shortcut overlay open";
        }
    }

    [RelayCommand]
    private void CloseShortcutOverlay()
    {
        IsShortcutOverlayOpen = false;
        StatusText = "Mailbox ready";
    }

    [RelayCommand]
    private void CloseOverlays()
    {
        if (IsMailSubscriptionsOpen)
        {
            CloseObservedMailingLists();
            return;
        }
        var returningToWelcome = IsFirstRunOnboardingActive && IsSampleWalkthroughVisible;
        IsSampleWalkthroughVisible = false;
        IsCommandPaletteOpen = false;
        IsShortcutOverlayOpen = false;
        CommandPaletteQuery = string.Empty;
        StatusText = returningToWelcome ? "Welcome ready" : "Mailbox ready";
    }

    [RelayCommand(CanExecute = nameof(CanRunSelectedCommandPaletteAction))]
    private Task RunSelectedCommandPaletteActionAsync() =>
        RunSelectedCommandPaletteActionCoreAsync(CaptureCommandPaletteInvocation());

    private async Task RunSelectedCommandPaletteActionCoreAsync(CommandPaletteInvocation? invocation)
    {
        if (invocation is null ||
            !OwnsCommandPaletteInvocation(invocation,
                invocation.SessionRevision, invocation.QueryIntentRevision))
        {
            return;
        }

        var actionKey = invocation.Item.ActionKey;
        if (!AllowsPreviewPaletteAction(actionKey)) return;
        var actionTitle = invocation.Item.Title;
        var closingOpenPalette = IsCommandPaletteOpen;
        IsCommandPaletteOpen = false;
        var expectedClosedRevision = checked(invocation.SessionRevision +
            (closingOpenPalette ? 1 : 0));
        if (!OwnsCommandPaletteInvocation(invocation,
                expectedClosedRevision, invocation.QueryIntentRevision)) return;
        var clearingQuery = CommandPaletteQuery.Length != 0;
        if (clearingQuery) CommandPaletteQuery = string.Empty;
        var expectedClearedQueryRevision = checked(invocation.QueryIntentRevision +
            (clearingQuery ? 1 : 0));
        if (!OwnsCommandPaletteInvocation(invocation,
                expectedClosedRevision, expectedClearedQueryRevision)) return;
        switch (actionKey)
        {
            case "compose":
                ComposeNew();
                break;
            case "format-bold":
                RunComposerFormattingCommand(InsertComposerBold, "Bold");
                break;
            case "format-italic":
                RunComposerFormattingCommand(InsertComposerItalic, "Italic");
                break;
            case "format-bulleted-list":
                RunComposerFormattingCommand(InsertComposerBulletList, "Bulleted list");
                break;
            case "format-quote-block":
                RunComposerFormattingCommand(InsertComposerQuoteBlock, "Quote block");
                break;
            case "reply":
                await ReplyAsync();
                break;
            case "reply-all":
                await ReplyAllAsync();
                break;
            case "forward":
                await ForwardAsync(CancellationToken.None);
                break;
            case "archive":
                await ArchiveAsync();
                break;
            case "delete":
                Delete();
                break;
            case "junk":
                await MoveToJunkAsync();
                break;
            case "move":
                await MoveToSelectedFolderAsync();
                break;
            case "undo-message":
                await UndoCommand.ExecuteAsync(null);
                break;
            case "snooze":
                if (invocation.Mail?.Reminder is { } snooze)
                    await SaveObservedMessageReminderAsync(
                        snooze, Tapal.App.Services.MailReminderKind.Snooze);
                break;
            case "follow-up":
                if (invocation.Mail?.Reminder is { } followUp)
                    await SaveObservedMessageReminderAsync(
                        followUp, Tapal.App.Services.MailReminderKind.FollowUp);
                break;
            case "label":
                await ApplySelectedLabelAsync();
                break;
            case "flag":
                await ToggleFlagAsync();
                break;
            case "search":
                FocusGlobalSearch();
                break;
            case "advanced-search":
                ToggleAdvancedSearch();
                break;
            case "refresh":
                await RefreshAsync();
                break;
            case "mail":
                OpenMailWorkspace();
                break;
            case "cleaning":
                OpenCleaningWorkspace();
                break;
            case "apply-cleanup":
                await ApplyCleaningGroupActionAsync();
                break;
            case "calendar":
                OpenCalendarCompanion();
                break;
            case "journal":
                OpenJournalWorkspace();
                break;
            case "contacts":
                OpenContactsCompanion();
                break;
            case "tasks":
                OpenTasksCompanion();
                break;
            case "files":
                OpenFilesCompanion();
                break;
            case "settings":
                OpenSettingsCompanion();
                break;
            case "appearance":
                OpenSettingsCompanion();
                SelectedSettingsSection = SettingsSectionGeneral;
                StatusText = "Appearance settings";
                break;
            case "privacy":
                OpenPrivacySettings();
                break;
            case "notifications":
                OpenSettingsCompanion();
                SelectedSettingsSection = SettingsSectionNotifications;
                StatusText = "Notifications settings";
                break;
            case "safety":
                OpenSettingsCompanion();
                SelectedSettingsSection = SettingsSectionSafety;
                StatusText = "Safety settings";
                break;
            case "audit":
                OpenAuditCompanion();
                break;
            case "ai":
                OpenAiCompanion();
                break;
            case "agents":
                OpenMcpCompanion();
                break;
            case "next-message":
                await SelectNextMessageAsync();
                break;
            case "previous-message":
                await SelectPreviousMessageAsync();
                break;
            case "toggle-right-rail":
                ToggleRightRail();
                break;
            case "reset-right-rail":
                await ResetRightRailCustomizationAsync();
                break;
            case "shortcuts":
                IsShortcutOverlayOpen = true;
                break;
        }

        if (!disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor))
        {
            _ = AddAuditOwned(
                "User",
                "Commands action",
                actionTitle,
                () => !disposed && (statusPresentationActor is null || statusPresentationActor.IsCurrentActor));
        }
    }

    private void RunComposerFormattingCommand(Action action, string label)
    {
        if (!CanFormatComposer())
        {
            StatusText = $"Open the composer before using {label} formatting";
            return;
        }

        action();
    }

    [RelayCommand]
    private async Task SelectNextMessageAsync()
    {
        await SelectRelativeMessageAsync(1);
    }

    [RelayCommand]
    private async Task SelectPreviousMessageAsync()
    {
        await SelectRelativeMessageAsync(-1);
    }

    private async Task SelectRelativeMessageAsync(int direction)
    {
        var accountFlight = CaptureSelectedAccountFlight();
        var viewGeneration = mailWorkspaceSession.ViewGeneration;
        if (!OwnsSelectedAccountFlight(accountFlight)) return;
        if (Messages.Count == 0)
        {
            StatusText = "No visible messages to select";
            return;
        }

        var currentIndex = SelectedMessage is null ? -1 : Messages.IndexOf(SelectedMessage);
        var nextIndex = currentIndex < 0
            ? 0
            : Math.Clamp(currentIndex + direction, 0, Messages.Count - 1);
        if (currentIndex == nextIndex && SelectedMessage is not null)
        {
            StatusText = direction > 0 ? "Already at the last visible message" : "Already at the first visible message";
            return;
        }

        var target = Messages[nextIndex];
        if (!OwnsSelectedAccountFlight(accountFlight) ||
            viewGeneration != mailWorkspaceSession.ViewGeneration ||
            !Messages.Contains(target)) return;
        SelectedMessage = target;
        // The selection hook may notify observers or start another reader.
        // Recheck this command's account, row and view before its own read.
        if (!OwnsSelectedAccountFlight(accountFlight) ||
            viewGeneration != mailWorkspaceSession.ViewGeneration ||
            !ReferenceEquals(selectedMessage, target) ||
            !messageRows.StagedContains(target)) return;

        var completion = await ReadSelectedMessageAsync(CancellationToken.None);
        bool OwnsCompletion() =>
            completion.Kind == MailReaderCompletionKind.VerifiedContent &&
            completion.AccountSetterRevision == accountFlight.SetterRevision &&
            ReferenceEquals(completion.Account, accountFlight.Account) &&
            ReferenceEquals(completion.Row, target) &&
            completion.ReaderGeneration == mailWorkspaceSession.ReaderGeneration &&
            ReferenceEquals(SelectedMessageDetail, completion.VerifiedDetail) &&
            OwnsSelectedAccountFlight(accountFlight) &&
            viewGeneration == mailWorkspaceSession.ViewGeneration &&
            ReferenceEquals(SelectedMessage, target) &&
            Messages.Contains(target);
        if (OwnsCompletion())
            SetStatusText($"Selected {target.Subject}", _ => OwnsCompletion());
    }

    private void RefreshCommandPaletteItems()
    {
        // A nested query edit can arrive inside Clear/Add notifications. It
        // reserves its intent immediately, but only the outer dispatcher may
        // mutate this stable ObservableCollection after that event unwinds.
        commandPaletteProjectionHeld = true;
        if (commandPaletteRefreshDepth != 0) return;
        commandPaletteRefreshDepth++;
        try
        {
            OnPropertyChanged(nameof(HasCommandPaletteResults));
            OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction));
            RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged();
            for (var attempt = 0; attempt < 16; attempt++)
            {
                var queryRevision = commandPaletteQueryIntentRevision;
                var selectionRevision = commandPaletteItemSelectionRevision;
                var query = CommandPaletteQuery.Trim();
                var items = string.IsNullOrWhiteSpace(query)
                    ? DefaultCommandPaletteItems
                    : DefaultCommandPaletteItems
                        .Where(item =>
                            item.ActionKey.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            item.Detail.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            item.Shortcut.Contains(query, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                var selectedKey = SelectedCommandPaletteItem?.ActionKey;
                CommandPaletteItems.Clear();
                if (queryRevision != commandPaletteQueryIntentRevision ||
                    selectionRevision != commandPaletteItemSelectionRevision) continue;
                foreach (var item in items)
                {
                    if (queryRevision != commandPaletteQueryIntentRevision ||
                        selectionRevision != commandPaletteItemSelectionRevision) break;
                    CommandPaletteItems.Add(item);
                }
                if (queryRevision != commandPaletteQueryIntentRevision ||
                    selectionRevision != commandPaletteItemSelectionRevision) continue;

                var nextItem = SelectCommandPaletteItem(
                    CommandPaletteItems, query, selectedKey);
                var changesItem = !EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                    selectedCommandPaletteItem, nextItem);
                if (changesItem) SelectedCommandPaletteItem = nextItem;
                var expectedSelectionRevision = checked(selectionRevision +
                    (changesItem ? 1 : 0));
                if (queryRevision != commandPaletteQueryIntentRevision ||
                    expectedSelectionRevision != commandPaletteItemSelectionRevision ||
                    !EqualityComparer<CommandPaletteItemViewModel?>.Default.Equals(
                        selectedCommandPaletteItem, nextItem)) continue;

                commandPalettePublishedQueryRevision = queryRevision;
                commandPaletteProjectionHeld = false;
                OnPropertyChanged(nameof(HasCommandPaletteResults));
                OnPropertyChanged(nameof(CanRunSelectedCommandPaletteAction));
                RunSelectedCommandPaletteActionCommand.NotifyCanExecuteChanged();
                if (queryRevision == commandPaletteQueryIntentRevision &&
                    expectedSelectionRevision == commandPaletteItemSelectionRevision &&
                    !commandPaletteProjectionHeld) return;
                commandPaletteProjectionHeld = true;
            }
            // Repeated synchronous observer churn stays visibly unavailable;
            // the next explicit query/selection edit can retry a full page.
            commandPaletteProjectionHeld = true;
        }
        catch
        {
            commandPaletteProjectionHeld = true;
            throw;
        }
        finally { commandPaletteRefreshDepth--; }
    }

    private static CommandPaletteItemViewModel? SelectCommandPaletteItem(
        IEnumerable<CommandPaletteItemViewModel> items,
        string query,
        string? selectedKey)
    {
        var candidates = items.ToArray();
        if (candidates.Length == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return candidates.FirstOrDefault(item => item.ActionKey == selectedKey) ?? candidates[0];
        }

        return candidates.FirstOrDefault(item => item.ActionKey.Equals(query, StringComparison.OrdinalIgnoreCase)) ??
               candidates.FirstOrDefault(item => item.Title.Equals(query, StringComparison.OrdinalIgnoreCase)) ??
               candidates.FirstOrDefault(item => item.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase)) ??
               candidates.FirstOrDefault(item => item.ActionKey.StartsWith(query, StringComparison.OrdinalIgnoreCase)) ??
               candidates.FirstOrDefault(item => item.ActionKey == selectedKey) ??
               candidates[0];
    }

}
