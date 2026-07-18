using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Mcp;
using Tapal.Providers.ImapSmtp.Configuration;
using Tapal.Release;

namespace Tapal.App.ViewModels;

internal static class FileSizeLabels
{
    public static string Format(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes.ToString(CultureInfo.InvariantCulture)} B";
        }

        if (bytes < 1024L * 1024L)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        if (bytes < 1024L * 1024L * 1024L)
        {
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F1} GB";
    }
}

public enum CompanionRailKind
{
    Calendar,
    Contacts,
    Tasks,
    Files,
    Ai
}

public enum OnboardingState
{
    NotStarted,
    Active,
    Completed
}

public enum UiDensity
{
    Compact,
    Comfortable,
    HighDensity
}

public enum ThemeMode
{
    System,
    Light,
    Dark
}

public enum CalendarViewMode
{
    Agenda,
    Day,
    Week,
    Month
}

public enum LoadingStateKind
{
    Loading,
    Empty,
    Error,
    Ready
}

public enum MailboxSourceKind
{
    Header,
    Favorite,
    SmartMailbox,
    Category,
    Account,
    Folder
}

public enum MailboxSourceFilterKind
{
    None,
    Flagged,
    Today,
    Attachments,
    Unread
}

public sealed class CompanionRailItemViewModel
{
    public CompanionRailItemViewModel(
        CompanionRailKind kind,
        string icon,
        string title,
        string description)
    {
        Kind = kind;
        Icon = icon;
        Title = title;
        Description = description;
    }

    public CompanionRailKind Kind { get; }

    public string Icon { get; }

    public string Title { get; }

    public string Description { get; }
}

public sealed class LocalTaskItemViewModel
{
    public LocalTaskItemViewModel(LocalTaskItem item)
    {
        Item = item;
    }

    public LocalTaskItem Item { get; }

    public string Id => Item.Id;

    public string Title => Item.Title;

    public string Notes => Item.Notes;

    public LocalTaskStatus Status => Item.Status;

    public string StatusLabel => Status switch
    {
        LocalTaskStatus.InProgress => "In progress",
        LocalTaskStatus.Completed => "Completed",
        LocalTaskStatus.Cancelled => "Cancelled",
        _ => "Open"
    };

    public string DueLabel => Item.DueAtUtc is null
        ? "No due date"
        : $"Due {Item.DueAtUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}";

    public string ReminderLabel => Item.ReminderAtUtc is null
        ? "No reminder"
        : Item.ReminderNotifiedAtUtc is not null
            ? $"Reminder delivered {Item.ReminderNotifiedAtUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}"
            : Item.NativeReminderScheduledForUtc is not null
                ? $"Reminder scheduled with macOS for {Item.NativeReminderScheduledForUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}"
                : $"Reminder {Item.ReminderAtUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}";

    public bool HasSourceMessage => !string.IsNullOrWhiteSpace(Item.SourceMessageId);

    public string SourceLabel => HasSourceMessage
        ? $"From mail: {Item.SourceMessageSubject ?? "Untitled message"}"
        : "No source message";

    public string SourceDetail => HasSourceMessage
        ? $"{Item.SourceSender ?? "Unknown sender"} · return opens the exact local message"
        : "This task was created directly in Tapal.";

    public string WritebackLabel => Item.WritebackReviewState switch
    {
        TaskWritebackReviewState.ReviewRequested => "Provider writeback review requested",
        TaskWritebackReviewState.Rejected => "Provider writeback declined",
        TaskWritebackReviewState.Applied => "Provider writeback applied",
        TaskWritebackReviewState.Failed => "Provider writeback needs attention",
        _ => "Local only"
    };

    public string AccessibilityLabel =>
        $"{Title}. {StatusLabel}. {DueLabel}. {ReminderLabel}. {SourceLabel}. {WritebackLabel}.";

    public string AccessibilityHelpText =>
        "Select this task to edit its local title, notes, status, due date, reminder, source-message return, or provider writeback review state.";
}

public sealed record LocalTaskStatusOptionViewModel(LocalTaskStatus Status, string Label);

public sealed class AttachmentMemoryItemViewModel : ViewModelBase
{
    public AttachmentMemoryItemViewModel(
        AttachmentMemoryItem item,
        Func<AttachmentViewModel, Task> saveAsync,
        Func<AttachmentViewModel, Task> previewAsync,
        Func<AttachmentViewModel, Task> openAsync,
        Func<AttachmentViewModel, Task> recoverAsync,
        Func<AttachmentMemoryItemViewModel, Task> openSourceAsync,
        Func<AttachmentMemoryItemViewModel, Task> useInComposerAsync)
    {
        Item = item;
        AttachmentActions = new AttachmentViewModel(
            item.Attachment,
            saveAsync,
            previewAsync,
            openAsync,
            recoverAsync);
        OpenSourceCommand = new AsyncRelayCommand(() => openSourceAsync(this));
        UseInComposerCommand = new AsyncRelayCommand(
            () => useInComposerAsync(this),
            () => CanUseInComposer);
        AttachmentActions.PropertyChanged += (_, eventArgs) =>
        {
            if (eventArgs.PropertyName != nameof(AttachmentViewModel.IsBlocked))
            {
                return;
            }

            OnPropertyChanged(nameof(CanUseInComposer));
            OnPropertyChanged(nameof(AccessibilityLabel));
            UseInComposerCommand.NotifyCanExecuteChanged();
        };
    }

    public AttachmentMemoryItem Item { get; }

    public AttachmentViewModel AttachmentActions { get; }

    public string Id => Item.Attachment.Id;

    public string Name => Item.Attachment.FileName;

    public string ContentType => Item.Attachment.ContentType;

    public string SizeLabel => FileSizeLabels.Format(Item.Attachment.SizeBytes);

    public string SourceLabel => string.IsNullOrWhiteSpace(Item.MessageSubject)
        ? "(no subject)"
        : Item.MessageSubject;

    public string SenderLabel => string.IsNullOrWhiteSpace(Item.Sender)
        ? "Unknown sender"
        : Item.Sender;

    public string AccountLabel => string.IsNullOrWhiteSpace(Item.AccountDisplayName)
        ? Item.AccountAddress
        : $"{Item.AccountDisplayName} · {Item.AccountAddress}";

    public string DateLabel => Item.MessageDate.ToLocalTime().ToString("MMM d, yyyy HH:mm", CultureInfo.CurrentCulture);

    public string DuplicateLabel => Item.MatchingContentCount > 1
        ? $"Same file content appears in {Item.MatchingContentCount.ToString(CultureInfo.InvariantCulture)} messages"
        : "One local copy";

    public string AvailabilityLabel => Item.IsAvailableLocally
        ? "Available on this Mac"
        : "Content needs recovery";

    public string AccountStateLabel => Item.IsAccountEnabled ? "Connected account" : "Retained local archive";

    public bool CanUseInComposer => Item.IsAvailableLocally && !AttachmentActions.IsBlocked;

    public IAsyncRelayCommand OpenSourceCommand { get; }

    public IAsyncRelayCommand UseInComposerCommand { get; }

    public string AccessibilityLabel =>
        $"{Name}. {SizeLabel}. {ContentType}. From {SourceLabel}. {AccountLabel}. {DateLabel}. {AvailabilityLabel}. {AttachmentActions.SecurityLabel}";

    public string AccessibilityHelpText =>
        "Preview or save a safe local copy, recover missing content, prepare it in a draft, or return to the exact source message. Opening still requires confirmation.";
}

public class MailToolbarActionViewModel
{
    public MailToolbarActionViewModel(
        string iconKey,
        string label,
        string shortcut,
        bool isEnabled = true)
    {
        IconKey = iconKey;
        Label = label;
        Shortcut = shortcut;
        IsEnabled = isEnabled;
    }

    public string IconKey { get; }

    public string Label { get; }

    public string Shortcut { get; }

    public bool IsEnabled { get; }
}

public sealed class ToolbarActionViewModel : MailToolbarActionViewModel
{
    public ToolbarActionViewModel(
        string icon,
        string label,
        string shortcut,
        bool isEnabled = true)
        : base(icon, label, shortcut, isEnabled)
    {
    }
}

public sealed class FolderMoveTargetViewModel
{
    public FolderMoveTargetViewModel(MailFolder folder)
    {
        FolderId = folder.Id;
        AccountId = folder.AccountId;
        Name = folder.Name;
        Kind = folder.Kind;
        ProviderPath = folder.ProviderPath;
    }

    public string FolderId { get; }

    public string AccountId { get; }

    public string Name { get; }

    public WellKnownFolder Kind { get; }

    public string? ProviderPath { get; }

    public string DisplayName => Kind == WellKnownFolder.Custom ? Name : $"{Name} ({Kind})";
}

public sealed class LabelCategoryTargetViewModel
{
    public LabelCategoryTargetViewModel(MailLabel label)
    {
        Id = label.Id;
        AccountId = label.AccountId;
        Name = label.Name;
        Color = label.Color;
        ProviderPath = label.ProviderPath;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string Name { get; }

    public string? Color { get; }

    public string? ProviderPath { get; }

    public string DisplayName => Name;

    public string KindLabel => "Label/category";

    public bool CanReplayToProvider => !string.IsNullOrWhiteSpace(ProviderPath);
}

public sealed class MessageLabelViewModel
{
    public MessageLabelViewModel(MailLabel label)
    {
        Id = label.Id;
        AccountId = label.AccountId;
        Name = label.Name;
        Color = label.Color;
        ProviderPath = label.ProviderPath;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string Name { get; }

    public string? Color { get; }

    public string? ProviderPath { get; }

    public string KindLabel => "Label/category";

    public bool CanReplayToProvider => !string.IsNullOrWhiteSpace(ProviderPath);
}

public sealed class MailRuleViewModel
{
    public MailRuleViewModel(MailRuleDefinition rule)
    {
        Rule = rule;
    }

    public MailRuleDefinition Rule { get; }

    public string Id => Rule.Id;

    public string Name => Rule.Name;

    public int Order => Rule.Order;

    public string OrderLabel => $"#{Rule.Order}";

    public string ConditionLabel => $"{Rule.MatchField} contains '{Rule.Pattern}'";

    public string ActionLabel => Rule.ActionKind switch
    {
        MailRuleActionKind.MarkRead => "Mark read",
        MailRuleActionKind.Flag => "Flag",
        MailRuleActionKind.MoveToFolder => $"Move to {Rule.TargetName ?? "missing folder"}",
        MailRuleActionKind.ApplyLabel => $"Apply {Rule.TargetName ?? "missing label"}",
        _ => Rule.ActionKind.ToString()
    };

    public string StopLabel => Rule.StopProcessing ? "Stops next rules" : "Continues";

    public string EnabledLabel => Rule.IsEnabled ? "Enabled" : "Disabled";
}

public sealed class MailRuleMatchFieldOptionViewModel(MailRuleMatchField field, string displayName)
{
    public MailRuleMatchField Field { get; } = field;

    public string DisplayName { get; } = displayName;
}

public sealed class MailRuleActionKindOptionViewModel(MailRuleActionKind actionKind, string displayName)
{
    public MailRuleActionKind ActionKind { get; } = actionKind;

    public string DisplayName { get; } = displayName;
}

public sealed class MailRulePreviewViewModel
{
    public MailRulePreviewViewModel(MailRulePreview preview)
    {
        Preview = preview;
    }

    public MailRulePreview Preview { get; }

    public string RuleName => Preview.RuleName;

    public string Subject => Preview.Subject;

    public string Summary => Preview.Summary;

    public string Status => Preview.HasConflict ? "Conflict" : "Ready";

    public string Conflict => Preview.Conflict;

    public bool HasConflict => Preview.HasConflict;
}

public sealed class MailImportReviewItemViewModel
{
    public MailImportReviewItemViewModel(
        string severity,
        string source,
        string title,
        string detail,
        string nextStep)
    {
        Severity = severity;
        Source = source;
        Title = title;
        Detail = detail;
        NextStep = nextStep;
    }

    public string Severity { get; }

    public string Source { get; }

    public string Title { get; }

    public string Detail { get; }

    public string NextStep { get; }

    public string AccessibilityLabel => $"{Severity}. {Title}. {Source}. {Detail} {NextStep}";
}

public sealed class MailboxSourceItemViewModel
{
    public MailboxSourceItemViewModel(
        MailboxSourceKind kind,
        string title,
        string? countLabel = null,
        string? accountId = null,
        string? folderId = null,
        bool isWarning = false,
        string? detail = null,
        MailboxSourceFilterKind filterKind = MailboxSourceFilterKind.None,
        string? savedSearchId = null,
        string? labelId = null,
        string? labelColor = null)
    {
        Kind = kind;
        Title = title;
        CountLabel = countLabel ?? string.Empty;
        AccountId = accountId;
        FolderId = folderId;
        IsWarning = isWarning;
        Detail = detail ?? string.Empty;
        FilterKind = filterKind;
        SavedSearchId = savedSearchId;
        LabelId = labelId;
        LabelColor = labelColor ?? string.Empty;
    }

    public MailboxSourceKind Kind { get; }

    public string Title { get; }

    public string CountLabel { get; }

    public string? AccountId { get; }

    public string? FolderId { get; }

    public bool IsHeader => Kind == MailboxSourceKind.Header;

    public bool IsSelectable => Kind != MailboxSourceKind.Header;

    public bool IsWarning { get; }

    public string Detail { get; }

    public MailboxSourceFilterKind FilterKind { get; }

    public string? SavedSearchId { get; }

    public string? LabelId { get; }

    public string LabelColor { get; }

    public bool HasCount => !string.IsNullOrWhiteSpace(CountLabel);

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

public sealed class MailShellViewModel
{
    public string WindowTitle => "All Inboxes";

    public string ToolbarTitle => "TAPAL";
}

public sealed class MessageListRowViewModel
{
    public MessageListRowViewModel(MessageRowViewModel row)
    {
        Row = row;
    }

    public MessageRowViewModel Row { get; }

    public string Sender => Row.Sender;

    public string Subject => Row.Subject;

    public string Preview => Row.Preview;

    public string DateLabel => Row.DateLabel;

    public bool IsUnread => Row.IsUnread;

    public bool IsFlagged => Row.IsFlagged;

    public bool HasAttachments => Row.HasAttachments;
}

public sealed class ReadingPaneViewModel
{
    public ReadingPaneViewModel(MessageDetailViewModel detail)
    {
        Detail = detail;
    }

    public MessageDetailViewModel Detail { get; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Detail.MessageId);
}

public sealed class SetupAssistantViewModel
{
    public string Title => "GET STARTED";
}

public sealed class CompanionInspectorViewModel
{
    public CompanionInspectorViewModel(CompanionRailItemViewModel item, LoadingStateViewModel loading)
    {
        Item = item;
        Loading = loading;
    }

    public CompanionRailItemViewModel Item { get; }

    public LoadingStateViewModel Loading { get; }
}

public sealed class CoachMarkViewModel
{
    public CoachMarkViewModel(string target, string title, string body, bool isCompleted = false)
    {
        Target = target;
        Title = title;
        Body = body;
        IsCompleted = isCompleted;
    }

    public string Target { get; }

    public string Title { get; }

    public string Body { get; }

    public bool IsCompleted { get; }
}

public sealed partial class LoadingStateViewModel : ViewModelBase
{
    public LoadingStateViewModel(LoadingStateKind state, string title, string detail)
    {
        this.state = state;
        this.title = title;
        this.detail = detail;
    }

    [ObservableProperty]
    private LoadingStateKind state;

    [ObservableProperty]
    private string title;

    [ObservableProperty]
    private string detail;

    public bool IsLoading => State == LoadingStateKind.Loading;

    public bool IsEmpty => State == LoadingStateKind.Empty;

    public bool IsError => State == LoadingStateKind.Error;

    public bool IsReady => State == LoadingStateKind.Ready;

    partial void OnStateChanged(LoadingStateKind value)
    {
        OnPropertyChanged(nameof(IsLoading));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsReady));
    }

    public void SetLoading(string detail)
    {
        State = LoadingStateKind.Loading;
        Detail = detail;
    }

    public void SetReady(string detail)
    {
        State = LoadingStateKind.Ready;
        Detail = detail;
    }

    public void SetEmpty(string detail)
    {
        State = LoadingStateKind.Empty;
        Detail = detail;
    }

    public void SetError(string detail)
    {
        State = LoadingStateKind.Error;
        Detail = detail;
    }
}

public sealed class MailWorkspaceViewModel
{
    public string Title => "Mail";

    public string Subtitle => "Inbox, folders, search, compose, and reading pane stay together.";
}

public sealed class SavedSearchViewModel
{
    public SavedSearchViewModel(
        string id,
        string name,
        string searchText,
        string from,
        string to,
        string after,
        string before,
        string? folderId,
        string? folderName,
        string? labelId,
        string? labelName,
        bool unreadOnly,
        bool flaggedOnly,
        bool hasAttachments,
        bool hasOpenReminder = false,
        bool isCleanupCandidate = false,
        bool importedOnly = false)
    {
        Id = string.IsNullOrWhiteSpace(id) ? $"saved-search-{Guid.NewGuid():N}" : id;
        Name = name;
        SearchText = searchText;
        From = from;
        To = to;
        After = after;
        Before = before;
        FolderId = folderId;
        FolderName = folderName;
        LabelId = labelId;
        LabelName = labelName;
        UnreadOnly = unreadOnly;
        FlaggedOnly = flaggedOnly;
        HasAttachments = hasAttachments;
        HasOpenReminder = hasOpenReminder;
        IsCleanupCandidate = isCleanupCandidate;
        ImportedOnly = importedOnly;
    }

    public SavedSearchViewModel(SavedSearchDefinition definition)
        : this(
            definition.Id,
            definition.Name,
            definition.SearchText,
            definition.From,
            definition.To,
            definition.After,
            definition.Before,
            definition.FolderId,
            definition.FolderName,
            definition.LabelId,
            definition.LabelName,
            definition.UnreadOnly,
            definition.FlaggedOnly,
            definition.HasAttachments,
            definition.HasOpenReminder,
            definition.IsCleanupCandidate,
            definition.ImportedOnly)
    {
    }

    public string Id { get; }

    public string Name { get; }

    public string SearchText { get; }

    public string From { get; }

    public string To { get; }

    public string After { get; }

    public string Before { get; }

    public string? FolderId { get; }

    public string? FolderName { get; }

    public string? LabelId { get; }

    public string? LabelName { get; }

    public bool UnreadOnly { get; }

    public bool FlaggedOnly { get; }

    public bool HasAttachments { get; }

    public bool HasOpenReminder { get; }

    public bool IsCleanupCandidate { get; }

    public bool ImportedOnly { get; }

    public string Detail
    {
        get
        {
            var chips = new List<string>();
            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                chips.Add($"text:{SearchText}");
            }

            if (!string.IsNullOrWhiteSpace(From))
            {
                chips.Add($"from:{From}");
            }

            if (!string.IsNullOrWhiteSpace(To))
            {
                chips.Add($"to:{To}");
            }

            if (!string.IsNullOrWhiteSpace(After))
            {
                chips.Add($"after:{After}");
            }

            if (!string.IsNullOrWhiteSpace(Before))
            {
                chips.Add($"before:{Before}");
            }

            if (!string.IsNullOrWhiteSpace(FolderName))
            {
                chips.Add($"folder:{FolderName}");
            }

            if (!string.IsNullOrWhiteSpace(LabelName))
            {
                chips.Add($"label:{LabelName}");
            }

            if (UnreadOnly)
            {
                chips.Add("unread");
            }

            if (FlaggedOnly)
            {
                chips.Add("flagged");
            }

            if (HasAttachments)
            {
                chips.Add("has:attachment");
            }

            if (HasOpenReminder)
            {
                chips.Add("has:open-reminder");
            }

            if (IsCleanupCandidate)
            {
                chips.Add("in:cleanup-scan");
            }

            if (ImportedOnly)
            {
                chips.Add("source:imported");
            }

            return chips.Count == 0 ? "No filters" : string.Join("  ", chips);
        }
    }
}

public sealed class SearchFolderFilterViewModel
{
    public SearchFolderFilterViewModel(
        string? folderId,
        string name,
        string? accountId,
        bool isAllFolders)
    {
        FolderId = folderId;
        Name = name;
        AccountId = accountId;
        IsAllFolders = isAllFolders;
    }

    public string? FolderId { get; }

    public string Name { get; }

    public string? AccountId { get; }

    public bool IsAllFolders { get; }

    public string DisplayName => IsAllFolders ? "All folders" : Name;
}

public sealed class SearchLabelFilterViewModel
{
    public SearchLabelFilterViewModel(MailLabel label)
    {
        Id = label.Id;
        AccountId = label.AccountId;
        Name = label.Name;
        Color = label.Color ?? string.Empty;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string Name { get; }

    public string Color { get; }

    public string DisplayName => Name;

    public string KindLabel => "Label/category";

    public bool HasColor => !string.IsNullOrWhiteSpace(Color);
}

public sealed partial class AccountNodeViewModel : ViewModelBase
{
    public AccountNodeViewModel(
        string id,
        string name,
        string provider,
        string address,
        long total,
        long unread,
        bool isUnified,
        SyncHealth? health = null,
        bool isSyncEnabled = true,
        bool isLocalArchive = false,
        string notificationMode = NotificationAccountPolicy.UseGlobal,
        string focusNotificationMode = NotificationAccountPolicy.UseGlobal)
    {
        Id = id;
        Name = name;
        Provider = provider;
        Address = address;
        Total = total;
        Unread = unread;
        IsUnified = isUnified;
        Health = health;
        IsSyncEnabled = isSyncEnabled;
        IsLocalArchive = isLocalArchive;
        NotificationMode = NotificationAccountPolicy.Normalize(notificationMode);
        FocusNotificationMode = NotificationAccountPolicy.Normalize(focusNotificationMode);
    }

    public string Id { get; }

    public string Name { get; }

    public string Provider { get; }

    public string Address { get; }

    public long Total { get; }

    public long Unread { get; }

    public bool IsUnified { get; }

    public SyncHealth? Health { get; }

    public bool IsSyncEnabled { get; }

    public bool IsLocalArchive { get; }

    public string NotificationMode { get; }

    public string FocusNotificationMode { get; }

    public bool IsSyncPaused => !IsUnified && !IsSyncEnabled && !IsLocalArchive;

    public bool IsSampleMailbox =>
        !IsUnified &&
        string.Equals(Id, SampleMailboxSeeder.AccountId, StringComparison.OrdinalIgnoreCase);

    public bool IsSampleMailboxBadgeVisible => IsSampleMailbox;

    public string SampleMailboxBadgeText => IsSampleMailbox ? "Sample" : string.Empty;

    public bool IsAccountHealthRowVisible => !IsUnified;

    public bool IsHealthSyncingState =>
        !IsUnified &&
        Health?.State == SyncHealthState.Syncing;

    public bool IsHealthRateLimitedState =>
        !IsUnified &&
        Health?.State == SyncHealthState.RateLimited;

    public bool IsHealthErrorState =>
        !IsUnified &&
        Health?.State is
            SyncHealthState.AuthExpired or
            SyncHealthState.Faulted or
            SyncHealthState.NeedsAppPassword or
            SyncHealthState.ServerRejected;

    public bool IsHealthWarningState =>
        !IsHealthErrorState &&
        !IsHealthSyncingState &&
        (IsSyncPaused || IsLocalArchive || Health?.State is
            SyncHealthState.ManualActionRequired or
            SyncHealthState.Offline or
            SyncHealthState.Paused or
            SyncHealthState.RateLimited or
            SyncHealthState.NotConfigured);

    public bool HasHealthWarning =>
        !IsUnified &&
        (IsSyncPaused || IsLocalArchive || Health?.State is SyncHealthState.AuthExpired or
            SyncHealthState.Faulted or
            SyncHealthState.ManualActionRequired or
            SyncHealthState.NeedsAppPassword or
            SyncHealthState.Offline or
            SyncHealthState.Paused or
            SyncHealthState.RateLimited or
            SyncHealthState.ServerRejected);

    public string HealthSummary => IsSampleMailbox
        ? "Sample mail only. No real account is connected or changed."
        : IsLocalArchive
            ? "Local archive. Provider access is removed; downloaded mail remains on this Mac."
        : IsSyncPaused
            ? "Paused. Tapal is not contacting this provider; downloaded mail remains available."
        : Health is null
        ? "Sync health unknown."
        : Health.RetryStatus is { Length: > 0 } retry
            ? $"{Health.State}: {retry}"
            : Health.UserAction is { Length: > 0 } action
                ? $"{Health.State}: {action}"
                : Health.State.ToString();

    public string HealthBadge => IsSampleMailbox
        ? "SAMPLE"
        : IsLocalArchive
            ? "LOCAL"
            : IsSyncPaused
                ? "PAUSED"
                : Health?.State switch
                {
                    SyncHealthState.Ready or SyncHealthState.Connected => "READY",
                    SyncHealthState.Syncing => "SYNCING",
                    SyncHealthState.Offline => "OFFLINE",
                    SyncHealthState.AuthExpired => "SIGN IN",
                    SyncHealthState.RateLimited => "PAUSED",
                    SyncHealthState.ServerRejected => "SERVER",
                    SyncHealthState.NeedsAppPassword => "APP PASSWORD",
                    SyncHealthState.ManualActionRequired => "ACTION",
                    SyncHealthState.Faulted => "ERROR",
                    SyncHealthState.Paused => "PAUSED",
                    SyncHealthState.NotConfigured => "SETUP",
                    _ => "UNKNOWN"
                };

    public string HealthTitle => IsSampleMailbox
        ? "Sample mail uses local synthetic data"
        : IsLocalArchive
            ? $"{Name} is a local archive"
            : IsSyncPaused
                ? $"{Name} sync is paused"
                : Health?.State switch
                {
                    SyncHealthState.Ready => $"{Name} is ready",
                    SyncHealthState.Connected => $"{Name} is connected",
                    SyncHealthState.Syncing => $"{Name} is syncing",
                    SyncHealthState.Offline => $"{Name} is offline",
                    SyncHealthState.AuthExpired => $"{Name} needs sign-in",
                    SyncHealthState.RateLimited => $"{Name} is paused by the provider",
                    SyncHealthState.ServerRejected => $"{Name} was rejected by the server",
                    SyncHealthState.NeedsAppPassword => $"{Name} needs an app password",
                    SyncHealthState.ManualActionRequired => $"{Name} needs a provider step",
                    SyncHealthState.Faulted => $"{Name} sync needs attention",
                    SyncHealthState.Paused => $"{Name} sync is paused",
                    SyncHealthState.NotConfigured => $"{Name} setup is not complete",
                    _ => $"{Name} sync health is unknown"
                };

    public string HealthDetail => IsSampleMailbox
        ? "This mailbox exists only to demonstrate Tapal's real shell, Daily Brief, cleanup review, contacts, files, and agenda context."
        : IsLocalArchive
            ? "Downloaded mail remains readable on this Mac. Tapal no longer has provider credentials and will not sync or send from this archive."
        : IsSyncPaused
            ? "Tapal is not contacting this provider. Downloaded mail remains readable and account settings are retained for resume."
        : Health?.State switch
        {
            SyncHealthState.Ready or SyncHealthState.Connected =>
                $"{Address} can be used from the mailbox. Tapal will continue tracking provider health here.",
            SyncHealthState.Syncing =>
                "Sync is running in the background. Cached mail remains readable while new changes arrive.",
            SyncHealthState.Offline =>
                "Tapal could not reach the provider. Queued mail work will stay local and retry when the account recovers.",
            SyncHealthState.AuthExpired =>
                "The provider session expired. Select this account and reconnect it in Settings.",
            SyncHealthState.RateLimited =>
                "The mail service asked Tapal to pause. Tapal keeps local state and waits before trying again.",
            SyncHealthState.ServerRejected =>
                "The provider rejected the current settings or credential. Review account details before retrying.",
            SyncHealthState.NeedsAppPassword =>
                "This provider requires an app password or equivalent credential before sync can continue.",
            SyncHealthState.ManualActionRequired =>
                FirstNonEmpty(Health.UserAction, "Complete the provider step shown in the recovery guidance, then refresh."),
            SyncHealthState.Faulted =>
                FirstNonEmpty(Health.RetryStatus, "Tapal paused automatic sync. Support keeps the redacted technical details."),
            SyncHealthState.Paused =>
                "Tapal is not contacting this provider. Downloaded mail remains readable.",
            SyncHealthState.NotConfigured =>
                "This account exists locally, but provider credentials or sync settings are not fully configured.",
            _ => "Tapal has not recorded a provider health result for this account yet."
        };

    public string HealthTimingLabel
    {
        get
        {
            if (Health?.NextRetryAt is { } nextRetry)
            {
                return $"Next retry: {FormatHealthTime(nextRetry)}";
            }

            if (Health?.LastSuccessfulSync is { } lastSync)
            {
                return $"Last synced: {FormatHealthTime(lastSync)}";
            }

            if (Health?.LastAttemptAt is { } lastAttempt)
            {
                return $"Last checked: {FormatHealthTime(lastAttempt)}";
            }

            return "No sync attempt recorded yet.";
        }
    }

    public string HealthNextStep => IsSampleMailbox
        ? "Connect a real mailbox when you are ready; sample mail cannot send, unsubscribe, delete, or change provider mail."
        : IsLocalArchive
            ? "Keep this archive for local search, or delete its downloaded data from account management."
        : IsSyncPaused
            ? "Resume this account in Settings when you want Tapal to contact the provider again."
        : Health?.State switch
        {
            SyncHealthState.Ready or SyncHealthState.Connected =>
                "Use Refresh from Mail when you want Tapal to check for new mail.",
            SyncHealthState.Syncing =>
                "Let this sync finish before starting another provider operation.",
            SyncHealthState.Offline =>
                FirstNonEmpty(Health.UserAction, "Check network or mail-service status, then refresh this mailbox."),
            SyncHealthState.RateLimited =>
                FirstNonEmpty(Health.UserAction, Health.RetryStatus, "Wait for the mail-service retry window, then refresh."),
            SyncHealthState.AuthExpired or SyncHealthState.NeedsAppPassword =>
                FirstNonEmpty(Health.UserAction, "Select this account, then reconnect it in Settings."),
            SyncHealthState.ServerRejected =>
                FirstNonEmpty(Health.UserAction, "Review provider settings and credential, then reconnect."),
            SyncHealthState.ManualActionRequired =>
                FirstNonEmpty(Health.UserAction, "Complete the provider step, then refresh."),
            SyncHealthState.Faulted =>
                FirstNonEmpty(Health.RetryStatus, "Retry once. If it fails again, open Support for the redacted bundle."),
            SyncHealthState.Paused =>
                "Resume this account in Settings when you want Tapal to contact the provider again.",
            SyncHealthState.NotConfigured =>
                "Finish account setup before expecting sync or send to work.",
            _ => "Select this account when you want to review or reconnect it."
        };

    public string HealthAccessibilityLabel =>
        $"{Name} account health. {HealthBadge}. {HealthTitle}. {HealthDetail} {HealthTimingLabel} {HealthNextStep}";

    public string CountLabel => Unread > 0 ? $"{Unread} unread" : $"{Total} messages";

    public string AccessibilityLabel => IsUnified
        ? $"{Name}, {CountLabel}"
        : IsSampleMailbox
            ? $"{Name}, sample mail only, {Address}, {CountLabel}"
        : $"{Name}, {Provider} account {Address}, {CountLabel}";

    public string AccessibilityHelpText => IsSampleMailbox
        ? "Synthetic local sample mailbox. No provider account is connected, sent from, cleaned, or changed."
        : HasHealthWarning
        ? $"{HealthTitle}. {HealthNextStep}"
        : "Choose this account to show its folders and messages.";

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static string FormatHealthTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public string Initials
    {
        get
        {
            var source = string.IsNullOrWhiteSpace(Name) ? Address : Name;
            var parts = source
                .Split([' ', '.', '@', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
            {
                return "M";
            }

            return string.Concat(parts.Take(2).Select(part => char.ToUpperInvariant(part[0])));
        }
    }
}

public sealed class SyncHealthTimelineItemViewModel
{
    public SyncHealthTimelineItemViewModel(
        string accountName,
        SyncHealthTimelineEntry entry)
    {
        AccountName = accountName;
        OccurredAt = entry.OccurredAt;
        TimeLabel = entry.OccurredAt.ToLocalTime().ToString("MMM d, HH:mm", CultureInfo.CurrentCulture);
        State = entry.State.ToString();
        Summary = entry.Summary;
        Detail = entry.RetryStatus is { Length: > 0 }
            ? entry.RetryStatus
            : entry.UserAction ?? string.Empty;
        NextRetryLabel = entry.NextRetryAt is null
            ? string.Empty
            : $"Next retry: {entry.NextRetryAt.Value.ToLocalTime():MMM d, HH:mm}";
    }

    public string AccountName { get; }

    public DateTimeOffset OccurredAt { get; }

    public string TimeLabel { get; }

    public string State { get; }

    public string Summary { get; }

    public string Detail { get; }

    public string NextRetryLabel { get; }

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);

    public bool HasNextRetry => !string.IsNullOrWhiteSpace(NextRetryLabel);
}

public sealed class SyncBacklogItemViewModel
{
    public SyncBacklogItemViewModel(QueuedMailOperation operation)
    {
        Id = operation.Id;
        Kind = operation.Kind.ToString();
        AccountId = operation.AccountId;
        MessageLabel = string.IsNullOrWhiteSpace(operation.MessageId)
            ? "Account-level operation"
            : $"Message {operation.MessageId}";
        CreatedLabel = $"Queued {operation.CreatedAt.ToLocalTime():MMM d, HH:mm}";
        IsPausedByUser = operation.IsPaused;
        AvailabilityLabel = IsPausedByUser
            ? "Paused by you"
            : operation.AvailableAt is null
            ? "Ready to finish"
            : operation.AvailableAt.Value <= DateTimeOffset.UtcNow
                ? $"Due since {operation.AvailableAt.Value.ToLocalTime():MMM d, HH:mm}"
                : $"Scheduled {operation.AvailableAt.Value.ToLocalTime():MMM d, HH:mm}";
        AttemptLabel = operation.AttemptCount == 0
            ? "Not tried yet"
            : $"{operation.AttemptCount} retry attempt(s)";
        LastAttemptLabel = operation.LastAttemptAt is null
            ? string.Empty
            : $"Last retry {operation.LastAttemptAt.Value.ToLocalTime():MMM d, HH:mm}";
        Error = operation.LastError ?? string.Empty;
        IsProcessing = operation.ReplayLeaseExpiresAt > DateTimeOffset.UtcNow;
        IsRemoteConflict = operation.HasConflict;
        IsScheduled = operation.AvailableAt is not null && operation.AvailableAt.Value > DateTimeOffset.UtcNow;
        IsPausedForProviderRetry = !string.IsNullOrWhiteSpace(Error) && IsScheduled;
        NeedsReview = !IsRemoteConflict &&
                      (operation.RequiresReview || (!string.IsNullOrWhiteSpace(Error) && !IsScheduled));
        IsReadyForReplay = !IsProcessing &&
                           !IsPausedByUser &&
                           !IsRemoteConflict &&
                           !NeedsReview &&
                           string.IsNullOrWhiteSpace(Error) &&
                           !IsScheduled;
        ResolutionLabel = IsProcessing
            ? "Tapal is finishing this provider action. It can be retried after the recovery window if the app stops."
            : IsPausedByUser
            ? "Paused by you; open Cleanup to resume or cancel this provider replay."
            : IsRemoteConflict
            ? "Stopped after a remote message change; Tapal will not retry this action"
            : IsPausedForProviderRetry
            ? "Paused by the mail service; Tapal will resume after the wait window unless you cancel it."
            : !string.IsNullOrWhiteSpace(Error)
                ? "Needs review or cancellation before Tapal tries again"
                : IsScheduled
                ? "Scheduled for later"
                : "Ready to finish";
        StatusBadge = IsProcessing
            ? "IN PROGRESS"
            : IsPausedByUser
            ? "PAUSED BY YOU"
            : IsRemoteConflict
            ? "CONFLICT"
            : IsPausedForProviderRetry
            ? "PAUSED"
            : NeedsReview
                ? "REVIEW"
                : IsScheduled
                    ? "SCHEDULED"
                    : "READY";
        ProviderWorkTitle = IsProcessing
            ? $"{Kind} is finishing now"
            : IsPausedByUser
            ? $"{Kind} is paused by you"
            : IsRemoteConflict
            ? $"{Kind} stopped after provider mail changed"
            : IsPausedForProviderRetry
            ? $"{Kind} is paused by the mail service"
            : NeedsReview
                ? $"{Kind} needs review"
                : IsScheduled
                    ? $"{Kind} is scheduled"
                    : $"{Kind} is ready to finish";
        ProviderWorkDetail = IsProcessing
            ? $"{MessageLabel} on {AccountId} is currently being applied to the mail service under a recovery lease."
            : IsPausedByUser
            ? $"{MessageLabel} on {AccountId} remains queued locally. Tapal will not send this change to the mail service until you resume it."
            : IsRemoteConflict
            ? $"{MessageLabel} on {AccountId}, or its destination, changed at the mail service. Tapal stopped the queued action instead of retrying against stale mail."
            : IsPausedForProviderRetry
            ? $"{MessageLabel} on {AccountId} hit a mail-service wait window. Tapal kept the local state and will try again later."
            : NeedsReview
                ? $"{MessageLabel} on {AccountId} could not finish safely. The advanced error remains in the list below for review."
                : IsScheduled
                    ? $"{MessageLabel} on {AccountId} is waiting until the scheduled time."
                    : $"{MessageLabel} on {AccountId} can finish during the next sync.";
        ProviderWorkNextStep = IsProcessing
            ? "Wait for this action to finish. If Tapal stops, it becomes retryable after the recovery window."
            : IsPausedByUser
            ? "Open Cleaning Assistant or Settings > Cleanup to resume or cancel the latest cleanup replay."
            : IsRemoteConflict
            ? "Refresh the mailbox to inspect current provider state, then dismiss this stopped local action."
            : IsPausedForProviderRetry
            ? $"{AvailabilityLabel}. Cancel only if you no longer want Tapal to finish this mail action."
            : NeedsReview
                ? "Review Sent or Drafts first. Cancel this local retry only after confirming no further provider action is needed."
                : IsScheduled
                    ? $"{AvailabilityLabel}. Tapal will keep it local until then."
                    : "Run sync or refresh when you are ready for Tapal to finish pending mail work.";
        ProviderWorkSafetyNote = IsProcessing
            ? "This queue stores operation metadata, not message bodies. Active provider work cannot be presented as cancelled after it has started."
            : IsPausedByUser
            ? "Pausing preserves local changes, the original provider retry window, and the private batch receipt."
            : IsRemoteConflict
            ? "The provider mutation was not applied and Tapal will not retry it automatically. Dismissing removes only this stopped local queue item."
            : NeedsReview
                ? "The provider outcome may already have happened. Cancelling discards only Tapal's local retry; it cannot undo a sent message or remove a saved draft."
            : "This queue stores operation metadata, not message bodies. Cancelling removes pending mail work; it does not erase local audit history.";
        AccessibilityLabel =
            $"{StatusBadge}. {ProviderWorkTitle}. {ProviderWorkDetail} {ProviderWorkNextStep} {ProviderWorkSafetyNote}";
    }

    public string Id { get; }

    public string Kind { get; }

    public string AccountId { get; }

    public string MessageLabel { get; }

    public string CreatedLabel { get; }

    public string AvailabilityLabel { get; }

    public string AttemptLabel { get; }

    public string LastAttemptLabel { get; }

    public string Error { get; }

    public string ResolutionLabel { get; }

    public bool IsScheduled { get; }

    public bool IsProcessing { get; }

    public bool IsRemoteConflict { get; }

    public bool IsPausedByUser { get; }

    public bool IsPausedForProviderRetry { get; }

    public bool NeedsReview { get; }

    public bool IsReadyForReplay { get; }

    public string StatusBadge { get; }

    public string ProviderWorkTitle { get; }

    public string ProviderWorkDetail { get; }

    public string ProviderWorkNextStep { get; }

    public string ProviderWorkSafetyNote { get; }

    public string AccessibilityLabel { get; }

    public bool HasLastAttempt => !string.IsNullOrWhiteSpace(LastAttemptLabel);

    public bool HasError => !string.IsNullOrWhiteSpace(Error);
}

public sealed partial class FolderNodeViewModel : ObservableObject
{
    public FolderNodeViewModel(
        string id,
        string accountId,
        string name,
        WellKnownFolder kind,
        string? providerPath,
        long total,
        long unread,
        bool isUnified)
    {
        Id = id;
        AccountId = accountId;
        Name = name;
        Kind = kind;
        ProviderPath = providerPath;
        Total = total;
        Unread = unread;
        IsUnified = isUnified;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string Name { get; }

    public WellKnownFolder Kind { get; }

    public string? ProviderPath { get; }

    public long Total { get; }

    public long Unread { get; }

    public bool IsUnified { get; }

    [ObservableProperty]
    private bool isSelected;

    public bool IsUnifiedAggregate => IsUnified && !string.Equals(Id, "unified-inbox", StringComparison.Ordinal);

    public string CountLabel => Unread > 0 ? $"{Unread}" : Total.ToString();

    public string AccessibilityLabel => Unread > 0
        ? $"{Name}, {Unread.ToString(CultureInfo.InvariantCulture)} unread, {Total.ToString(CultureInfo.InvariantCulture)} total"
        : $"{Name}, {Total.ToString(CultureInfo.InvariantCulture)} messages";

    public string AccessibilityHelpText => IsUnified
        ? $"Filter All inboxes by {Name}."
        : $"Filter the selected account by {Name}.";
}

public enum MessageRowSignalKind
{
    Account,
    Folder,
    Label,
    State
}

public sealed class MessageRowSignalChipViewModel
{
    public MessageRowSignalChipViewModel(MessageRowSignalKind kind, string value)
    {
        Kind = kind;
        Value = value.Trim();
    }

    public MessageRowSignalKind Kind { get; }

    public string Value { get; }

    public string KindLabel => Kind switch
    {
        MessageRowSignalKind.Account => "Account",
        MessageRowSignalKind.Folder => "Folder",
        MessageRowSignalKind.Label => "Label",
        _ => "State"
    };

    public string DisplayText => Value;

    public string AccessibilityLabel => Kind switch
    {
        MessageRowSignalKind.Account => $"In account {Value}",
        MessageRowSignalKind.Folder => $"In {Value}",
        MessageRowSignalKind.Label => $"Label or category {Value}",
        _ => Value
    };

    public bool IsAccount => Kind == MessageRowSignalKind.Account;

    public bool IsFolder => Kind == MessageRowSignalKind.Folder;

    public bool IsLabel => Kind == MessageRowSignalKind.Label;

    public bool IsState => Kind == MessageRowSignalKind.State;
}

public sealed partial class MessageRowViewModel : ViewModelBase
{
    public MessageRowViewModel(
        MailMessageSummary summary,
        Action? selectionChanged = null,
        IReadOnlyList<MessageRowSignalChipViewModel>? signalChips = null,
        int threadMessageCount = 1,
        int previewLineCount = 1,
        string? senderDisplay = null,
        string? senderDetail = null,
        bool emphasizeUnread = true)
    {
        Summary = summary;
        SelectionChanged = selectionChanged;
        SignalChips = new ObservableCollection<MessageRowSignalChipViewModel>(signalChips ?? []);
        ThreadMessageCount = Math.Max(1, threadMessageCount);
        PreviewLineCount = Math.Clamp(previewLineCount, 0, 3);
        SenderDisplay = string.IsNullOrWhiteSpace(senderDisplay) ? Sender : senderDisplay.Trim();
        SenderDetail = string.IsNullOrWhiteSpace(senderDetail) ? Sender : senderDetail.Trim();
        EmphasizeUnread = emphasizeUnread;
    }

    public MailMessageSummary Summary { get; private set; }

    public Action? SelectionChanged { get; init; }

    public ObservableCollection<MessageRowSignalChipViewModel> SignalChips { get; }

    public IReadOnlyList<MessageRowSignalChipViewModel> VisibleSignalChips =>
        SignalChips
            .Where(chip => !chip.IsState)
            .Take(3)
            .ToArray();

    public int ThreadMessageCount { get; }

    public int PreviewLineCount { get; }

    public bool HasSignalChips => SignalChips.Count > 0;

    public bool HasVisibleSignalChips => VisibleSignalChips.Count > 0;

    public bool IsThreadGroup => ThreadMessageCount > 1;

    public string ThreadCountLabel => IsThreadGroup
        ? ThreadMessageCount.ToString(CultureInfo.InvariantCulture)
        : string.Empty;

    public string Id => Summary.Id;

    public string AccountId => Summary.AccountId;

    public string FolderId => Summary.FolderId;

    public string ProviderMessageId => Summary.ProviderMessageId ?? Summary.Id;

    public string ThreadId => Summary.ThreadId ?? BuildLocalThreadId(Summary);

    public string Sender => Summary.From;

    public string SenderDisplay { get; private set; }

    public string SenderDetail { get; private set; }

    public string SenderAvatarInitials => AvatarIdentity.BuildInitials(SenderDisplay, Sender);

    public string SenderAvatarColor => AvatarIdentity.StableColor(string.IsNullOrWhiteSpace(Sender)
        ? SenderDisplay
        : Sender);

    public string SenderAvatarAccessibilityLabel =>
        string.IsNullOrWhiteSpace(SenderDisplay) && string.IsNullOrWhiteSpace(Sender)
            ? "No sender avatar"
            : $"Avatar for {SenderDisplay}, initials {SenderAvatarInitials}";

    public bool HasSenderDetail => !string.Equals(SenderDisplay, SenderDetail, StringComparison.OrdinalIgnoreCase);

    public string Subject => string.IsNullOrWhiteSpace(Summary.Subject) ? "(No subject)" : Summary.Subject;

    public string Preview => Summary.BodyPreview;

    public bool IsPreviewVisible => PreviewLineCount > 0 && !string.IsNullOrWhiteSpace(Preview);

    public string DateLabel => Summary.Date.LocalDateTime.ToString("MMM d, HH:mm");

    public string UnreadIndicator => Summary.IsRead ? string.Empty : "Unread";

    public string FlagIndicator => Summary.IsFlagged ? "Flagged" : string.Empty;

    public string AttachmentIndicator => Summary.HasAttachments ? "Attached" : string.Empty;

    public bool IsUnread => !Summary.IsRead;

    public bool EmphasizeUnread { get; }

    public bool IsUnreadEmphasized => IsUnread && EmphasizeUnread;

    public bool IsFlagged => Summary.IsFlagged;

    public bool HasAttachments => Summary.HasAttachments;

    public string AccessibilityLabel
    {
        get
        {
            var states = new List<string>();
            if (IsUnread)
            {
                states.Add("Unread");
            }

            if (IsFlagged)
            {
                states.Add("Flagged");
            }

            if (HasAttachments)
            {
                states.Add("Has attachments");
            }

            if (IsSelected)
            {
                states.Add("Marked for bulk action");
            }

            var stateText = states.Count == 0
                ? "Read"
                : string.Join(", ", states);
            var signalText = SignalChips.Count == 0
                ? string.Empty
                : $" {string.Join(". ", SignalChips.Select(chip => chip.AccessibilityLabel))}.";
            var threadText = IsThreadGroup
                ? $" Conversation with {ThreadMessageCount.ToString(CultureInfo.InvariantCulture)} messages."
                : string.Empty;
            var previewText = IsPreviewVisible
                ? $" {Preview}."
                : " Preview hidden.";

            return $"{stateText}. From {SenderDetail}. {Subject}. {DateLabel}.{previewText}{threadText}{signalText}";
        }
    }

    public string AccessibilityHelpText =>
        "Select this conversation to read it. Use Ctrl+Down and Ctrl+Up to move between messages.";

    public string BulkSelectionAccessibilityLabel => IsSelected
        ? $"Remove {Subject} from bulk selection"
        : $"Select {Subject} for bulk action";

    [ObservableProperty]
    private bool isSelected;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(AccessibilityLabel));
        OnPropertyChanged(nameof(BulkSelectionAccessibilityLabel));
        SelectionChanged?.Invoke();
    }

    public void ReplaceSummary(MailMessageSummary summary)
    {
        Summary = summary;
        OnPropertyChanged(string.Empty);
    }

    public void ApplySenderDisplay(string? display, string? detail)
    {
        SenderDisplay = string.IsNullOrWhiteSpace(display) ? Sender : display.Trim();
        SenderDetail = string.IsNullOrWhiteSpace(detail) ? Sender : detail.Trim();
        OnPropertyChanged(nameof(SenderDisplay));
        OnPropertyChanged(nameof(SenderDetail));
        OnPropertyChanged(nameof(SenderAvatarInitials));
        OnPropertyChanged(nameof(SenderAvatarColor));
        OnPropertyChanged(nameof(SenderAvatarAccessibilityLabel));
        OnPropertyChanged(nameof(HasSenderDetail));
        OnPropertyChanged(nameof(AccessibilityLabel));
    }

    public void ReplaceSignalChips(IReadOnlyList<MessageRowSignalChipViewModel> signalChips)
    {
        SignalChips.Clear();
        foreach (var signalChip in signalChips)
        {
            SignalChips.Add(signalChip);
        }

        OnPropertyChanged(nameof(HasSignalChips));
        OnPropertyChanged(nameof(VisibleSignalChips));
        OnPropertyChanged(nameof(HasVisibleSignalChips));
        OnPropertyChanged(nameof(AccessibilityLabel));
    }

    private static string BuildLocalThreadId(MailMessageSummary summary)
    {
        var subject = NormalizeThreadSubject(summary.Subject);
        var participants = summary.To
            .Concat(summary.Cc)
            .Append(summary.From)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        var basis = $"{summary.AccountId}|{subject}|{string.Join(",", participants)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(basis));
        return $"local-thread-{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }

    private static string NormalizeThreadSubject(string value)
    {
        var subject = value.Trim();
        while (subject.StartsWith("re:", StringComparison.OrdinalIgnoreCase) ||
               subject.StartsWith("fw:", StringComparison.OrdinalIgnoreCase) ||
               subject.StartsWith("fwd:", StringComparison.OrdinalIgnoreCase))
        {
            subject = subject[subject.IndexOf(':')..].TrimStart(':', ' ');
        }

        return string.IsNullOrWhiteSpace(subject)
            ? "(no subject)"
            : subject.ToLowerInvariant();
    }
}

public sealed partial class AttachmentViewModel : ViewModelBase
{
    public AttachmentViewModel(
        AttachmentMetadata attachment,
        Func<AttachmentViewModel, Task>? saveAsync = null,
        Func<AttachmentViewModel, Task>? previewAsync = null,
        Func<AttachmentViewModel, Task>? openAsync = null,
        Func<AttachmentViewModel, Task>? recoverAsync = null)
    {
        Attachment = attachment;
        Name = attachment.FileName;
        ContentType = attachment.ContentType;
        SizeBytes = attachment.SizeBytes;
        Decision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(attachment);
        SaveStatus = IsBlocked
            ? "Save disabled by safety policy."
            : "Ready to save locally.";
        OpenStatus = IsBlocked
            ? "Open disabled by safety policy."
            : "Open requires confirmation.";
        SaveCommand = new AsyncRelayCommand(
            async () =>
            {
                if (saveAsync is not null)
                {
                    await saveAsync(this);
                }
            },
            () => CanSave);
        PreviewCommand = new AsyncRelayCommand(
            async () =>
            {
                if (previewAsync is not null)
                {
                    await previewAsync(this);
                }
            },
            () => CanPreview);
        OpenCommand = new AsyncRelayCommand(
            async () =>
            {
                if (openAsync is not null)
                {
                    await openAsync(this);
                }
            },
            () => CanOpen);
        RecoverCommand = new AsyncRelayCommand(
            async () =>
            {
                if (recoverAsync is not null)
                {
                    await recoverAsync(this);
                }
            },
            () => CanRecover);
    }

    public AttachmentMetadata Attachment { get; }

    public string Id => Attachment.Id;

    public string Name { get; }

    public string ContentType { get; }

    public long SizeBytes { get; }

    public AttachmentOpenDecision Decision { get; }

    public string SizeLabel => FileSizeLabels.Format(SizeBytes);

    public string OpenStateLabel => IsBlocked ? "Blocked" : "Confirm";

    public bool IsBlocked =>
        Decision != AttachmentOpenDecision.AllowWithConfirmation || IsContentBlocked;

    public bool CanSave => !IsBlocked;

    public bool CanPreview => !IsBlocked;

    public bool CanOpen => !IsBlocked;

    public bool CanRecover => !IsBlocked;

    [ObservableProperty]
    private bool isContentBlocked;

    [ObservableProperty]
    private string contentBlockReason = string.Empty;

    public IAsyncRelayCommand SaveCommand { get; }

    public IAsyncRelayCommand PreviewCommand { get; }

    public IAsyncRelayCommand OpenCommand { get; }

    public IAsyncRelayCommand RecoverCommand { get; }

    [ObservableProperty]
    private string saveStatus;

    [ObservableProperty]
    private string openStatus;

    [ObservableProperty]
    private bool isOpenConfirmationArmed;

    public string OpenActionLabel => IsOpenConfirmationArmed ? "Confirm Open" : "Open";

    partial void OnIsOpenConfirmationArmedChanged(bool value)
    {
        OnPropertyChanged(nameof(OpenActionLabel));
        OnPropertyChanged(nameof(OpenActionAccessibilityLabel));
        OnPropertyChanged(nameof(OpenActionHelpText));
    }

    [ObservableProperty]
    private string previewStatus = "Preview not loaded.";

    [ObservableProperty]
    private string previewText = string.Empty;

    [ObservableProperty]
    private Bitmap? previewImage;

    public bool HasPreview => !string.IsNullOrWhiteSpace(PreviewText);

    partial void OnPreviewTextChanged(string value) => OnPropertyChanged(nameof(HasPreview));

    public bool HasImagePreview => PreviewImage is not null;

    partial void OnPreviewImageChanged(Bitmap? value) => OnPropertyChanged(nameof(HasImagePreview));

    public string SecurityLabel =>
        IsContentBlocked
            ? $"Blocked after content inspection: {ContentBlockReason}"
            :
        Decision switch
        {
            AttachmentOpenDecision.AllowWithConfirmation => "Requires confirmation before opening.",
            AttachmentOpenDecision.BlockDangerousType => "Blocked: executable or script-like attachment type.",
            AttachmentOpenDecision.BlockOversized => "Blocked: attachment exceeds the high-profile review size limit.",
            AttachmentOpenDecision.BlockInvalidName => "Blocked: attachment name or metadata is invalid or unsafe.",
            _ => "Blocked by attachment safety policy."
        };

    public string AccessibilityLabel =>
        $"{Name}. {SizeLabel}. {ContentType}. {SecurityLabel}";

    public string AccessibilityHelpText =>
        IsBlocked
            ? "Attachment is blocked by Tapal's safety policy. Preview, open, save, and recovery actions are disabled for this file."
            : "Attachment is allowed after review. Preview reads safe local text or metadata, Open prepares a safe local copy after confirmation, Save exports locally, and Recover retries missing content.";

    public void BlockUnsafeContent(string reason)
    {
        ContentBlockReason = string.IsNullOrWhiteSpace(reason)
            ? "Unsafe content was detected."
            : reason.Trim();
        IsContentBlocked = true;
        PreviewImage = null;
        PreviewText = string.Empty;
        PreviewStatus = "Preview blocked after attachment content inspection.";
        SaveStatus = "Save blocked after attachment content inspection.";
        OpenStatus = "Open blocked after attachment content inspection.";
        IsOpenConfirmationArmed = false;
    }

    partial void OnIsContentBlockedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(OpenStateLabel));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanPreview));
        OnPropertyChanged(nameof(CanOpen));
        OnPropertyChanged(nameof(CanRecover));
        OnPropertyChanged(nameof(SecurityLabel));
        OnPropertyChanged(nameof(AccessibilityLabel));
        OnPropertyChanged(nameof(AccessibilityHelpText));
        SaveCommand.NotifyCanExecuteChanged();
        PreviewCommand.NotifyCanExecuteChanged();
        OpenCommand.NotifyCanExecuteChanged();
        RecoverCommand.NotifyCanExecuteChanged();
    }

    partial void OnContentBlockReasonChanged(string value)
    {
        OnPropertyChanged(nameof(SecurityLabel));
        OnPropertyChanged(nameof(AccessibilityLabel));
    }

    public string PreviewActionAccessibilityLabel => $"Preview attachment {Name}";

    public string PreviewActionHelpText =>
        "Loads a local preview when safe. Text files show safe text, image files show an in-app preview, and other binary files show metadata only.";

    public string OpenActionAccessibilityLabel =>
        IsOpenConfirmationArmed ? $"Confirm opening attachment {Name}" : $"Open attachment {Name}";

    public string OpenActionHelpText =>
        IsOpenConfirmationArmed
            ? "Confirm that Tapal should prepare a safe local copy for opening. The file is exported to the local attachments/open folder."
            : "Arms a confirmation step before Tapal prepares a safe local copy. Blocked attachments cannot be opened.";

    public string SaveActionAccessibilityLabel => $"Save attachment {Name}";

    public string SaveActionHelpText =>
        "Exports this attachment to Tapal's local attachments export folder when allowed by the safety policy.";

    public string RecoverActionAccessibilityLabel => $"Recover attachment {Name}";

    public string RecoverActionHelpText =>
        "Retries provider sync for this attachment when local content is missing and the file is allowed by the safety policy.";
}

public sealed class CalendarEventViewModel
{
    public CalendarEventViewModel(
        CalendarEvent calendarEvent,
        DateTimeOffset? occurrenceStartsAt = null,
        DateTimeOffset? occurrenceEndsAt = null,
        int occurrenceIndex = 0)
    {
        Event = calendarEvent;
        OccurrenceStartsAt = occurrenceStartsAt ?? calendarEvent.StartsAt;
        OccurrenceEndsAt = occurrenceEndsAt ?? calendarEvent.EndsAt;
        OccurrenceIndex = Math.Max(0, occurrenceIndex);
    }

    public CalendarEvent Event { get; }

    public string Id => Event.Id;

    public string OccurrenceKey => OccurrenceIndex == 0
        ? Event.Id
        : $"{Event.Id}@{OccurrenceStartsAt.UtcDateTime:yyyyMMddTHHmmssZ}";

    public DateTimeOffset OccurrenceStartsAt { get; }

    public DateTimeOffset OccurrenceEndsAt { get; }

    public int OccurrenceIndex { get; }

    public bool IsRecurrenceOccurrence => OccurrenceIndex > 0;

    public bool IsRecurrenceException => !string.IsNullOrWhiteSpace(Event.RecurrenceParentId);

    public bool IsRecurrenceCancellation =>
        string.Equals(Event.RecurrenceExceptionKind, "Cancelled", StringComparison.OrdinalIgnoreCase);

    public string OccurrenceLabel => IsRecurrenceCancellation
        ? "Cancelled occurrence"
        : IsRecurrenceException
        ? "Edited occurrence"
        : !IsRecurring
        ? "One-time event"
        : IsRecurrenceOccurrence
            ? $"Occurrence {OccurrenceIndex + 1} of local series"
            : "Series start";

    public string Summary => Event.Summary;

    public string TimeLabel => $"{OccurrenceStartsAt.LocalDateTime:MMM d, HH:mm} - {OccurrenceEndsAt.LocalDateTime:HH:mm}";

    public string Location => Event.Location ?? string.Empty;

    public string Organizer => Event.OrganizerEmail ?? string.Empty;

    public string Attendees => string.Join(", ", Event.AttendeeEmails);

    public bool IsRecurring => !string.IsNullOrWhiteSpace(Event.RecurrenceRule);

    public string RecurrenceLabel => IsRecurrenceCancellation
        ? "Cancelled local occurrence"
        : IsRecurrenceException
        ? "Edited local occurrence"
        : IsRecurring
        ? $"Repeats: {Event.RecurrenceRule}"
        : "Does not repeat";

    public IReadOnlyList<int> ReminderOffsets => NormalizeReminderOffsets(Event.ReminderOffsetsMinutesBefore, Event.ReminderMinutesBefore);

    public string ReminderLabel => ReminderOffsets.Count == 0
        ? "No reminder"
        : ReminderOffsets.Count == 1
            ? ReminderOffsetSentence(ReminderOffsets[0])
            : $"Reminders: {string.Join(", ", ReminderOffsets.Select(ReminderOffsetPhrase))}";

    public string TimeZoneLabel => string.IsNullOrWhiteSpace(Event.TimeZoneId)
        ? "Timezone: local"
        : $"Timezone: {Event.TimeZoneId}";

    public string AvailabilityLabel => $"Availability: {AvailabilityDisplayName(Event.AvailabilityStatus)}";

    public string AccessibilityLabel => string.IsNullOrWhiteSpace(Location)
        ? $"{Summary}, {TimeLabel}, {RecurrenceLabel}, {OccurrenceLabel}, {ReminderLabel}, {TimeZoneLabel}, {AvailabilityLabel}"
        : $"{Summary}, {TimeLabel}, {Location}, {RecurrenceLabel}, {OccurrenceLabel}, {ReminderLabel}, {TimeZoneLabel}, {AvailabilityLabel}";

    public string AccessibilityHelpText => string.IsNullOrWhiteSpace(Attendees)
        ? $"Select this event to review or edit it in the calendar form. {RecurrenceLabel}. {OccurrenceHelpText} {ReminderLabel}. {TimeZoneLabel}. {AvailabilityLabel}."
        : $"Select this event to review or edit it. Attendees: {Attendees}. {RecurrenceLabel}. {OccurrenceHelpText} {ReminderLabel}. {TimeZoneLabel}. {AvailabilityLabel}.";

    private string OccurrenceHelpText => IsRecurrenceCancellation
        ? "This local cancellation suppresses one generated series occurrence."
        : IsRecurrenceException
        ? "This is a local exception for one occurrence; deleting it restores the generated series occurrence."
        : !IsRecurring
        ? "This is a local one-time event."
        : IsRecurrenceOccurrence
            ? "This is an expanded occurrence; saving changes creates a local exception for this occurrence."
            : "Editing changes the local series.";

    private static string ReminderOffsetSentence(int minutes) => minutes == 0
        ? "Reminder: at start"
        : $"Reminder: {ReminderOffsetLabel(minutes)} before";

    private static string ReminderOffsetPhrase(int minutes) => minutes == 0
        ? "at start"
        : $"{ReminderOffsetLabel(minutes)} before";

    private static IReadOnlyList<int> NormalizeReminderOffsets(IReadOnlyList<int>? offsets, int? fallback)
    {
        var values = (offsets ?? [])
            .Concat(fallback is { } minutes ? [minutes] : [])
            .Where(minutes => minutes is >= 0 and <= 10080)
            .Distinct()
            .ToArray();
        return values;
    }

    private static string ReminderOffsetLabel(int minutes)
    {
        if (minutes % 1440 == 0)
        {
            var days = minutes / 1440;
            return days == 1 ? "1 day" : $"{days} days";
        }

        if (minutes % 60 == 0)
        {
            var hours = minutes / 60;
            return hours == 1 ? "1 hour" : $"{hours} hours";
        }

        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }

    private static string AvailabilityDisplayName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "Busy";
        }

        return value.Trim().Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant() switch
        {
            "FREE" or "TRANSPARENT" => "Free",
            "TENTATIVE" => "Tentative",
            "OUTOFOFFICE" or "OOF" => "Out of office",
            _ => "Busy"
        };
    }
}

public sealed class CalendarConflictViewModel
{
    public CalendarConflictViewModel(
        CalendarEventViewModel first,
        CalendarEventViewModel second,
        DateTimeOffset overlapStartsAt,
        DateTimeOffset overlapEndsAt)
    {
        First = first;
        Second = second;
        OverlapStartsAt = overlapStartsAt;
        OverlapEndsAt = overlapEndsAt;
    }

    public CalendarEventViewModel First { get; }

    public CalendarEventViewModel Second { get; }

    public DateTimeOffset OverlapStartsAt { get; }

    public DateTimeOffset OverlapEndsAt { get; }

    public string Summary => $"{First.Summary} overlaps {Second.Summary}";

    public string TimeLabel => $"{OverlapStartsAt.LocalDateTime:MMM d, HH:mm} - {OverlapEndsAt.LocalDateTime:HH:mm}";

    public string DetailLabel =>
        $"{First.TimeLabel} and {Second.TimeLabel}. {First.AvailabilityLabel}; {Second.AvailabilityLabel}.";

    public string AccessibilityLabel =>
        $"Calendar availability conflict. {Summary}. Overlap {TimeLabel}. {DetailLabel}";

    public bool Includes(CalendarEventViewModel calendarEvent) =>
        string.Equals(First.OccurrenceKey, calendarEvent.OccurrenceKey, StringComparison.Ordinal) ||
        string.Equals(Second.OccurrenceKey, calendarEvent.OccurrenceKey, StringComparison.Ordinal);
}

public sealed class CalendarReminderAlertViewModel
{
    public CalendarReminderAlertViewModel(
        string key,
        CalendarEventViewModel calendarEvent,
        int minutesBefore,
        DateTimeOffset reminderAtUtc,
        DateTimeOffset nowUtc,
        bool isDelivered)
    {
        Key = key;
        Event = calendarEvent;
        MinutesBefore = minutesBefore;
        ReminderAtUtc = reminderAtUtc.ToUniversalTime();
        NowUtc = nowUtc.ToUniversalTime();
        IsDelivered = isDelivered;
    }

    public string Key { get; }

    public CalendarEventViewModel Event { get; }

    public int MinutesBefore { get; }

    public DateTimeOffset ReminderAtUtc { get; }

    public DateTimeOffset NowUtc { get; }

    public bool IsDelivered { get; }

    public bool IsDue => ReminderAtUtc <= NowUtc;

    public string Summary => Event.Summary;

    public string EventTimeLabel => Event.TimeLabel;

    public string ReminderLeadLabel => MinutesBefore == 0
        ? "At start"
        : $"{ReminderOffsetLabel(MinutesBefore)} before";

    public string StatusLabel => IsDelivered
        ? "Notified"
        : IsDue
            ? "Due now"
            : $"Upcoming {ReminderAtUtc.ToLocalTime():MMM d, HH:mm}";

    public string DetailLabel => $"{ReminderLeadLabel}; {EventTimeLabel}";

    public string NotificationTitle => $"Tapal reminder: {Summary}";

    public string NotificationBody => $"{EventTimeLabel}. {ReminderLeadLabel}.";

    public string AccessibilityLabel =>
        $"Calendar reminder {Summary}. {StatusLabel}. {DetailLabel}.";

    private static string ReminderOffsetLabel(int minutes)
    {
        if (minutes % 1440 == 0)
        {
            var days = minutes / 1440;
            return days == 1 ? "1 day" : $"{days} days";
        }

        if (minutes % 60 == 0)
        {
            var hours = minutes / 60;
            return hours == 1 ? "1 hour" : $"{hours} hours";
        }

        return minutes == 1 ? "1 minute" : $"{minutes} minutes";
    }
}

public sealed partial class CalendarEditorViewModel : ViewModelBase
{
    [ObservableProperty]
    private string eventId = string.Empty;

    [ObservableProperty]
    private string uid = string.Empty;

    [ObservableProperty]
    private string summary = string.Empty;

    [ObservableProperty]
    private string startsAt = string.Empty;

    [ObservableProperty]
    private string endsAt = string.Empty;

    [ObservableProperty]
    private string location = string.Empty;

    [ObservableProperty]
    private string organizerEmail = string.Empty;

    [ObservableProperty]
    private string attendeeEmails = string.Empty;

    [ObservableProperty]
    private string recurrenceRule = string.Empty;

    [ObservableProperty]
    private string reminderMinutesBefore = string.Empty;

    [ObservableProperty]
    private string timeZoneId = string.Empty;

    [ObservableProperty]
    private string availabilityStatus = string.Empty;

    [ObservableProperty]
    private string recurrenceParentId = string.Empty;

    [ObservableProperty]
    private string recurrenceOriginalStartsAt = string.Empty;

    public bool IsEditingExisting => !string.IsNullOrWhiteSpace(EventId);

    public bool IsEditingRecurrenceException =>
        !string.IsNullOrWhiteSpace(RecurrenceParentId) &&
        !string.IsNullOrWhiteSpace(RecurrenceOriginalStartsAt);

    public string AccessibilityLabel => IsEditingExisting
        ? $"Edit calendar event {SummaryOrUntitled}"
        : IsEditingRecurrenceException
            ? $"Edit occurrence exception {SummaryOrUntitled}"
            : "New calendar event editor";

    public string HelpText => IsEditingExisting
        ? "Update the selected local calendar event, then save the changes or delete the event."
        : IsEditingRecurrenceException
            ? "Save this occurrence as a local exception. The rest of the recurring series stays unchanged."
        : "Create a local calendar event. Provider calendar sync and invite delivery are separate production work.";

    public string SaveActionAccessibilityLabel => IsEditingExisting
        ? "Save calendar event changes"
        : IsEditingRecurrenceException
            ? "Save occurrence exception"
        : "Create calendar event";

    public string SaveActionHelpText => IsEditingExisting
        ? "Saves edits to the selected local calendar event."
        : IsEditingRecurrenceException
            ? "Creates a local one-off exception for this occurrence without changing provider calendars."
        : "Creates a local calendar event draft in Tapal's calendar store.";

    public string DeleteActionAccessibilityLabel => IsEditingExisting
        ? $"Delete calendar event {SummaryOrUntitled}"
        : "Delete selected calendar event";

    public string DeleteActionHelpText => IsEditingExisting
        ? "Deletes the selected local calendar event from Tapal's local calendar store."
        : "Select an event from the event list before deleting.";

    private string SummaryOrUntitled => string.IsNullOrWhiteSpace(Summary)
        ? "Untitled event"
        : Summary;

    public void Reset(DateTimeOffset now)
    {
        EventId = string.Empty;
        Uid = string.Empty;
        Summary = string.Empty;
        StartsAt = now.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        EndsAt = now.AddHours(1).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        Location = string.Empty;
        OrganizerEmail = string.Empty;
        AttendeeEmails = string.Empty;
        RecurrenceRule = string.Empty;
        ReminderMinutesBefore = string.Empty;
        TimeZoneId = string.Empty;
        AvailabilityStatus = string.Empty;
        RecurrenceParentId = string.Empty;
        RecurrenceOriginalStartsAt = string.Empty;
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
    }

    public void Load(CalendarEvent calendarEvent)
    {
        Load(calendarEvent, calendarEvent.StartsAt, calendarEvent.EndsAt, calendarEvent.RecurrenceParentId, calendarEvent.RecurrenceOriginalStartsAt);
    }

    public void Load(CalendarEventViewModel occurrence)
    {
        if (occurrence.IsRecurrenceOccurrence && !occurrence.IsRecurrenceException)
        {
            Load(
                occurrence.Event with { RecurrenceRule = null },
                occurrence.OccurrenceStartsAt,
                occurrence.OccurrenceEndsAt,
                occurrence.Event.Id,
                occurrence.OccurrenceStartsAt);
            EventId = string.Empty;
            return;
        }

        Load(occurrence.Event, occurrence.OccurrenceStartsAt, occurrence.OccurrenceEndsAt, occurrence.Event.RecurrenceParentId, occurrence.Event.RecurrenceOriginalStartsAt);
    }

    private void Load(
        CalendarEvent calendarEvent,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        string? recurrenceParentId,
        DateTimeOffset? recurrenceOriginalStartsAt)
    {
        EventId = calendarEvent.Id;
        Uid = calendarEvent.ExternalUid ?? string.Empty;
        Summary = calendarEvent.Summary;
        StartsAt = startsAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        EndsAt = endsAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        Location = calendarEvent.Location ?? string.Empty;
        OrganizerEmail = calendarEvent.OrganizerEmail ?? string.Empty;
        AttendeeEmails = string.Join(", ", calendarEvent.AttendeeEmails);
        RecurrenceRule = calendarEvent.RecurrenceRule ?? string.Empty;
        var reminderOffsets = NormalizeReminderOffsets(calendarEvent.ReminderOffsetsMinutesBefore, calendarEvent.ReminderMinutesBefore);
        ReminderMinutesBefore = reminderOffsets.Count == 0
            ? string.Empty
            : string.Join(", ", reminderOffsets.Select(minutes => minutes.ToString(CultureInfo.InvariantCulture)));
        TimeZoneId = calendarEvent.TimeZoneId ?? string.Empty;
        AvailabilityStatus = calendarEvent.AvailabilityStatus ?? string.Empty;
        RecurrenceParentId = recurrenceParentId ?? string.Empty;
        RecurrenceOriginalStartsAt = recurrenceOriginalStartsAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
    }

    private static IReadOnlyList<int> NormalizeReminderOffsets(IReadOnlyList<int>? offsets, int? fallback)
    {
        var values = (offsets ?? [])
            .Concat(fallback is { } minutes ? [minutes] : [])
            .Where(minutes => minutes is >= 0 and <= 10080)
            .Distinct()
            .ToArray();
        return values;
    }

    partial void OnEventIdChanged(string value) => NotifyCalendarEditorStateChanged();

    partial void OnSummaryChanged(string value) => NotifyCalendarEditorStateChanged();

    partial void OnRecurrenceParentIdChanged(string value) => NotifyCalendarEditorStateChanged();

    partial void OnRecurrenceOriginalStartsAtChanged(string value) => NotifyCalendarEditorStateChanged();

    private void NotifyCalendarEditorStateChanged()
    {
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(IsEditingRecurrenceException));
        OnPropertyChanged(nameof(AccessibilityLabel));
        OnPropertyChanged(nameof(HelpText));
        OnPropertyChanged(nameof(SaveActionAccessibilityLabel));
        OnPropertyChanged(nameof(SaveActionHelpText));
        OnPropertyChanged(nameof(DeleteActionAccessibilityLabel));
        OnPropertyChanged(nameof(DeleteActionHelpText));
    }
}

public sealed class ContactViewModel
{
    public ContactViewModel(Contact contact, ContactCard? card = null, SenderPreferenceViewModel? senderPreference = null)
    {
        Contact = contact;
        Card = card;
        SenderPreference = senderPreference;
    }

    public Contact Contact { get; }

    public ContactCard? Card { get; }

    public SenderPreferenceViewModel? SenderPreference { get; }

    public string Id => Contact.Id;

    public string DisplayName => Contact.DisplayName;

    public string PrimaryEmail => Contact.EmailAddresses.FirstOrDefault() ?? string.Empty;

    public string Emails => string.Join(", ", Contact.EmailAddresses);

    public string AvatarInitials => AvatarIdentity.BuildInitials(DisplayName, PrimaryEmail);

    public string AvatarColor => AvatarIdentity.StableColor(string.IsNullOrWhiteSpace(PrimaryEmail)
        ? $"{Id}|{DisplayName}"
        : PrimaryEmail);

    public string AvatarPhotoUri => Contact.PhotoUri ?? string.Empty;

    public bool HasAvatarPhoto => !string.IsNullOrWhiteSpace(AvatarPhotoUri);

    public Bitmap? AvatarPhotoSource => LoadAvatarPhotoSource();

    public bool CanDisplayAvatarPhoto => AvatarIdentity.IsLocalPhotoReference(AvatarPhotoUri);

    public bool ShowAvatarInitials => !CanDisplayAvatarPhoto;

    public string AvatarPhotoLabel => HasAvatarPhoto
        ? CanDisplayAvatarPhoto
            ? "Contact photo"
            : "Provider photo available"
        : "Initials avatar";

    public string AvatarAccessibilityLabel =>
        HasAvatarPhoto
            ? $"{AvatarPhotoLabel} for {DisplayNameOrEmail()}, initials fallback {AvatarInitials}"
            : $"Avatar for {DisplayNameOrEmail()}, initials {AvatarInitials}";

    public string EmailLabel => string.IsNullOrWhiteSpace(Emails)
        ? "No email address"
        : Emails;

    public bool IsFavorite => Contact.IsFavorite;

    public string FavoriteLabel => IsFavorite
        ? "VIP contact"
        : "Standard contact";

    public string OrganizationLabel => string.IsNullOrWhiteSpace(Contact.Organization)
        ? "No organization"
        : Contact.Organization;

    public string NotesPreview
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Contact.Notes))
            {
                return "No notes";
            }

            var normalized = Contact.Notes.ReplaceLineEndings(" ").Trim();
            return normalized.Length <= 120
                ? normalized
                : normalized[..117] + "...";
        }
    }

    public string HistoryLabel => Card is null
        ? "No linked mail yet"
        : $"{Card.RelatedMessageCount} related message(s)";

    public string SenderSafetyLabel => SenderPreference?.Kind switch
    {
        nameof(SenderPreferenceKind.Blocked) => "Blocked sender",
        nameof(SenderPreferenceKind.Safe) => "Safe sender",
        _ => "No sender safety preference"
    };

    public string SenderSafetyDetail
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PrimaryEmail))
            {
                return "Sender safety needs an email address.";
            }

            return SenderPreference?.Kind switch
            {
                nameof(SenderPreferenceKind.Blocked) =>
                    $"Future cleanup treats {PrimaryEmail} as blocked. Current mail stays in place until Apply Blocked is confirmed.",
                nameof(SenderPreferenceKind.Safe) =>
                    $"Future cleanup treats {PrimaryEmail} as trusted and avoids disposable-mail suggestions for this sender.",
                _ =>
                    $"No safe or blocked sender preference is saved for {PrimaryEmail}. Saving one guides future cleanup only."
            };
        }
    }

    public string SenderSafetyNote => SenderPreference is null || string.IsNullOrWhiteSpace(SenderPreference.Note)
        ? "No sender safety note"
        : SenderPreference.Note;

    public string ProviderLinkLabel => string.IsNullOrWhiteSpace(Contact.ExternalUid)
        ? "Local-only contact"
        : "Provider-linked contact";

    public string ProviderLinkDetail
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Contact.ExternalUid))
            {
                return "Provider address books are not changed by local contact edits.";
            }

            return "Provider resource id is stored for account-scoped contact writeback; provider changes still require a confirmed account action.";
        }
    }

    public string LastMessageLabel => Card?.LastMessageAt is { } lastMessageAt
        ? $"Last message {lastMessageAt.LocalDateTime:MMM d, HH:mm}"
        : "No recent message";

    public string AccessibilityLabel =>
        $"{DisplayName}, {EmailLabel}, {FavoriteLabel}, {OrganizationLabel}, {NotesPreview}, {ProviderLinkLabel}, {AvatarPhotoLabel}, {SenderSafetyLabel}, {HistoryLabel}, {LastMessageLabel}";

    public string AccessibilityHelpText =>
        "Local contact context. Use this person for recipient search and mail-history review without leaving the mailbox.";

    private string DisplayNameOrEmail()
    {
        if (!string.IsNullOrWhiteSpace(DisplayName))
        {
            return DisplayName;
        }

        return string.IsNullOrWhiteSpace(PrimaryEmail)
            ? "local contact"
            : PrimaryEmail;
    }

    private bool avatarPhotoSourceLoaded;

    private Bitmap? avatarPhotoSource;

    private Bitmap? LoadAvatarPhotoSource()
    {
        if (avatarPhotoSourceLoaded)
        {
            return avatarPhotoSource;
        }

        avatarPhotoSourceLoaded = true;
        avatarPhotoSource = AvatarIdentity.TryLoadLocalPhoto(AvatarPhotoUri);
        return avatarPhotoSource;
    }
}

public sealed class ContactMergeCandidateViewModel : ObservableObject
{
    private ContactMergeSurvivorOptionViewModel? selectedSurvivor;

    public ContactMergeCandidateViewModel(
        Contact primaryContact,
        IReadOnlyList<Contact> duplicateContacts,
        IReadOnlyList<string> mergedEmailAddresses)
    {
        PrimaryContact = primaryContact;
        DuplicateContacts = duplicateContacts;
        MergedEmailAddresses = mergedEmailAddresses;
        foreach (var contact in AllContacts)
        {
            SurvivorOptions.Add(new ContactMergeSurvivorOptionViewModel(contact));
        }

        selectedSurvivor = SurvivorOptions.FirstOrDefault();
    }

    public Contact PrimaryContact { get; }

    public IReadOnlyList<Contact> DuplicateContacts { get; }

    public IReadOnlyList<string> MergedEmailAddresses { get; }

    public ObservableCollection<ContactMergeSurvivorOptionViewModel> SurvivorOptions { get; } = [];

    public ContactMergeSurvivorOptionViewModel? SelectedSurvivor
    {
        get => selectedSurvivor;
        set
        {
            if (!SetProperty(ref selectedSurvivor, value))
            {
                return;
            }

            OnPropertyChanged(nameof(SelectedSurvivorContact));
            OnPropertyChanged(nameof(SelectedSurvivorLabel));
            OnPropertyChanged(nameof(PrimaryName));
            OnPropertyChanged(nameof(PrimaryEmail));
            OnPropertyChanged(nameof(NonSurvivorContacts));
            OnPropertyChanged(nameof(DuplicateNames));
            OnPropertyChanged(nameof(Detail));
            OnPropertyChanged(nameof(NextStep));
            OnPropertyChanged(nameof(AccessibilityLabel));
            OnPropertyChanged(nameof(AccessibilityHelpText));
        }
    }

    public Contact SelectedSurvivorContact => SelectedSurvivor?.Contact ?? PrimaryContact;

    public string SelectedSurvivorLabel => $"Survivor: {ContactDisplayName(SelectedSurvivorContact)}";

    public IReadOnlyList<Contact> NonSurvivorContacts =>
        AllContacts
            .Where(contact => !string.Equals(contact.Id, SelectedSurvivorContact.Id, StringComparison.Ordinal))
            .ToArray();

    public string PrimaryName => string.IsNullOrWhiteSpace(SelectedSurvivorContact.DisplayName)
        ? PrimaryEmail
        : SelectedSurvivorContact.DisplayName;

    public string PrimaryEmail => SelectedSurvivorContact.EmailAddresses.FirstOrDefault() ?? string.Empty;

    public string DuplicateCountLabel => $"{DuplicateContacts.Count + 1} matching cards";

    public string MergedEmailLabel => string.Join(", ", MergedEmailAddresses);

    public IReadOnlyList<Contact> AllContacts =>
        new[] { PrimaryContact }.Concat(DuplicateContacts).ToArray();

    public string ResolutionKey =>
        string.Join(
            "|",
            AllContacts
                .Select(contact => contact.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .OrderBy(id => id, StringComparer.Ordinal));

    public string DuplicateNames => string.Join(
        ", ",
        NonSurvivorContacts.Select(ContactDisplayName));

    public string Detail =>
        HasProviderConflict
            ? $"Review {DuplicateNames} against {PrimaryName}; keep {MergedEmailAddresses.Count} email address(es) only after resolving provider links."
            : $"Merge {DuplicateNames} into {PrimaryName}; keep {MergedEmailAddresses.Count} email address(es). {SelectedSurvivorLabel}.";

    public IReadOnlyList<string> ProviderLinkIds =>
        new[] { PrimaryContact }
            .Concat(DuplicateContacts)
            .Select(contact => contact.ExternalUid?.Trim())
            .Where(providerId => !string.IsNullOrWhiteSpace(providerId))
            .Select(providerId => providerId!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public int ProviderLinkCount => ProviderLinkIds.Count;

    public bool HasProviderConflict => ProviderLinkCount > 1;

    public bool CanMerge => !HasProviderConflict;

    public string ProviderLinkDetail
    {
        get
        {
            return ProviderLinkCount switch
            {
                0 => "All matching cards are local-only.",
                1 => "One provider link will be preserved on the merged local card and can be reviewed for explicit provider sync.",
                _ => "Provider conflict: multiple provider links exist. Refresh provider contacts and choose the correct survivor before merging."
            };
        }
    }

    public string NextStep =>
        HasProviderConflict
            ? $"Do not merge yet. {ProviderLinkDetail} Provider address books are not changed."
            : $"Choose the survivor card, then merge duplicates locally. Provider address books are not changed by Merge. {ProviderLinkDetail}";

    public string AccessibilityLabel =>
        $"Duplicate contact candidate. {PrimaryName}. {DuplicateCountLabel}. {Detail}. {ProviderLinkDetail}";

    public string AccessibilityHelpText => NextStep;

    private static string ContactDisplayName(Contact contact) =>
        string.IsNullOrWhiteSpace(contact.DisplayName)
            ? contact.EmailAddresses.FirstOrDefault() ?? contact.Id
            : contact.DisplayName;
}

public sealed record ContactMergeSurvivorOptionViewModel(Contact Contact)
{
    public string Label => string.IsNullOrWhiteSpace(Contact.DisplayName)
        ? Contact.EmailAddresses.FirstOrDefault() ?? Contact.Id
        : Contact.DisplayName;

    public string Detail
    {
        get
        {
            var email = Contact.EmailAddresses.FirstOrDefault() ?? "No email";
            var provider = string.IsNullOrWhiteSpace(Contact.ExternalUid)
                ? "local-only"
                : $"provider-linked: {Contact.ExternalUid}";
            return $"{email}. {provider}.";
        }
    }

    public string AccessibilityLabel => $"{Label}. {Detail}";

    public override string ToString() => Label;
}

internal static class AvatarIdentity
{
    private static readonly char[] InitialSplitters =
    [
        ' ',
        '.',
        '-',
        '_',
        '@',
        '+',
        '\'',
        '"',
        '(',
        ')',
        '[',
        ']',
        '{',
        '}',
        ',',
        ';',
        ':',
        '/',
        '<',
        '>'
    ];

    private static readonly string[] Palette =
    [
        "#451911",
        "#5A2118",
        "#6B271C",
        "#7B2D20",
        "#8A3223",
        "#9E3A26",
        "#7C2B1F",
        "#6A2419",
        "#542018",
        "#3B1510"
    ];

    public static string BuildInitials(string? displayName, string? emailAddress)
    {
        var source = string.IsNullOrWhiteSpace(displayName)
            ? emailAddress
            : displayName;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "@";
        }

        var emailLocalPart = source.IndexOf('@', StringComparison.Ordinal) is var atIndex && atIndex > 0
            ? source[..atIndex]
            : source;
        var tokens = emailLocalPart
            .Split(InitialSplitters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Any(char.IsLetterOrDigit))
            .ToArray();
        if (tokens.Length == 0)
        {
            return "@";
        }

        var initials = new StringBuilder(capacity: 2);
        foreach (var token in tokens)
        {
            var character = token.FirstOrDefault(char.IsLetterOrDigit);
            if (character == default)
            {
                continue;
            }

            initials.Append(char.ToUpperInvariant(character));
            if (initials.Length == 2)
            {
                return initials.ToString();
            }
        }

        if (initials.Length == 1)
        {
            var fallback = tokens[0].Skip(1).FirstOrDefault(char.IsLetterOrDigit);
            if (fallback != default)
            {
                initials.Append(char.ToUpperInvariant(fallback));
            }
        }

        return initials.Length == 0
            ? "@"
            : initials.ToString();
    }

    public static string StableColor(string seed)
    {
        if (string.IsNullOrWhiteSpace(seed))
        {
            return Palette[0];
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed.Trim().ToLowerInvariant()));
        var index = BitConverter.ToUInt32(bytes, 0) % Palette.Length;
        return Palette[index];
    }

    public static Bitmap? TryLoadLocalPhoto(string? photoUri)
    {
        if (string.IsNullOrWhiteSpace(photoUri))
        {
            return null;
        }

        try
        {
            var normalized = photoUri.Trim();
            if (normalized.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                var comma = normalized.IndexOf(',', StringComparison.Ordinal);
                if (comma < 0 ||
                    !normalized[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                var bytes = Convert.FromBase64String(normalized[(comma + 1)..]);
                return new Bitmap(new MemoryStream(bytes));
            }

            var path = normalized.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(normalized).LocalPath
                : normalized;
            return File.Exists(path)
                ? new Bitmap(path)
                : null;
        }
        catch (Exception exception) when (exception is FormatException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public static bool IsLocalPhotoReference(string? photoUri)
    {
        if (string.IsNullOrWhiteSpace(photoUri))
        {
            return false;
        }

        var normalized = photoUri.Trim();
        if (normalized.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) &&
            normalized.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (normalized.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                return File.Exists(new Uri(normalized).LocalPath);
            }
            catch (UriFormatException)
            {
                return false;
            }
        }

        return !Uri.IsWellFormedUriString(normalized, UriKind.Absolute) &&
            File.Exists(normalized);
    }
}

public sealed class AiPriorityItemViewModel
{
    public AiPriorityItemViewModel(AiPriorityInboxItem item)
    {
        Id = item.Message.Id;
        Subject = item.Message.Subject;
        Sender = item.Message.From;
        Score = item.Score;
        Reason = item.Reason;
        Preview = item.Message.BodyPreview;
        DateLabel = item.Message.Date.LocalDateTime.ToString("MMM d, HH:mm");
        ConfidenceLabel = $"{item.ConfidencePercent}% confidence";
        SuggestedAction = item.SuggestedAction;
        SourceSummary = FormatSourceSummary(item.SourceMessages);
    }

    public string Id { get; }

    public string Subject { get; }

    public string Sender { get; }

    public int Score { get; }

    public string Reason { get; }

    public string Preview { get; }

    public string DateLabel { get; }

    public string ConfidenceLabel { get; }

    public string SuggestedAction { get; }

    public string SourceSummary { get; }

    private static string FormatSourceSummary(IReadOnlyList<AiSourceMessage> sourceMessages) =>
        sourceMessages.Count == 0
            ? "No source messages"
            : string.Join(
                "; ",
                sourceMessages
                    .Take(3)
                    .Select(message => $"{message.Sender}: {message.Subject}"));
}

public sealed class AiSuggestionViewModel
{
    public AiSuggestionViewModel(string title, string detail)
    {
        Title = title;
        Detail = detail;
    }

    public string Title { get; }

    public string Detail { get; }
}

public sealed class LocalModelViewModel
{
    public LocalModelViewModel(LocalModelDescriptor descriptor)
    {
        Name = descriptor.Name;
        Path = descriptor.Path;
        SizeBytes = descriptor.SizeBytes;
        Format = descriptor.Format;
        Health = descriptor.Health;
        MemoryEstimate = descriptor.MemoryEstimate;
        IsImported = descriptor.IsImported;
    }

    public string Name { get; }

    public string Path { get; }

    public long SizeBytes { get; }

    public string Format { get; }

    public string Health { get; }

    public string MemoryEstimate { get; }

    public bool IsImported { get; }

    public bool IsReady => string.Equals(Health, "Ready", StringComparison.OrdinalIgnoreCase);

    public string SourceLabel => IsImported ? "Added path" : "Model folder";

    public string SizeLabel => FormatBytes(SizeBytes);

    public string AccessibilityLabel =>
        $"{Name}, {Health}, {Format}, {SourceLabel}, {SizeLabel}. {MemoryEstimate}";

    public string AccessibilityHelpText =>
        "Cataloged local model reference. Current Assistant workflows do not execute model weights yet; files stay on this device and references can be refreshed from the Local AI readiness controls.";

    private static string FormatBytes(long sizeBytes)
    {
        if (sizeBytes <= 0)
        {
            return "Size unavailable";
        }

        var value = (double)sizeBytes;
        var unitIndex = 0;
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{sizeBytes} B"
            : $"{value.ToString("0.#", CultureInfo.CurrentCulture)} {units[unitIndex]}";
    }
}

public sealed class AiSemanticSearchHitViewModel
{
    public AiSemanticSearchHitViewModel(AiSemanticSearchHit hit)
    {
        Subject = string.IsNullOrWhiteSpace(hit.Message.Subject) ? "(No subject)" : hit.Message.Subject;
        Sender = hit.Message.From;
        Preview = hit.Message.BodyPreview;
        Reason = hit.Reason;
        ScoreLabel = $"{hit.Score:P0} match";
        DateLabel = hit.Message.Date.LocalDateTime.ToString("MMM d, HH:mm");
    }

    public string Subject { get; }

    public string Sender { get; }

    public string Preview { get; }

    public string Reason { get; }

    public string ScoreLabel { get; }

    public string DateLabel { get; }

    public string AccessibilityLabel =>
        $"{Subject}, {ScoreLabel}, from {Sender}, {DateLabel}. {Reason}";

    public string AccessibilityHelpText =>
        "Local semantic-search result. Open the message from the mailbox before taking mail actions.";
}

public sealed class CleaningGroupViewModel : ViewModelBase
{
    private string learnedDecisionLabel = string.Empty;
    private string learnedDecisionDetail = string.Empty;

    public CleaningGroupViewModel(
        CleaningGroupCandidate group,
        CleaningGroupPreference? preference = null)
    {
        Id = group.Id;
        Kind = group.Kind.ToString();
        Title = group.Title;
        Detail = group.Detail;
        EvidenceSummary = group.EvidenceSummary;
        Count = group.Count;
        EligibleCount = group.EligibleCount;
        ProtectedCount = group.ProtectedCount;
        UnreadCount = group.UnreadCount;
        AccountCount = group.AccountCount;
        FolderCount = group.FolderCount;
        AccountIds = group.AccountIds;
        Risk = group.Risk.ToString();
        ConfidenceLabel = $"{group.ConfidencePercent}% confidence";
        RecommendedAction = group.RecommendedAction;
        UnsubscribeStatus = group.UnsubscribeStatus;
        Signals = group.Signals;
        MessageIds = group.MessageIds;
        EligibleMessageIds = group.EligibleMessageIds;
        ProtectedMessageIds = group.ProtectedMessageIds;
        UnsubscribeOptions = group.UnsubscribeOptions.Select(option => new CleaningUnsubscribeOptionViewModel(option)).ToArray();
        OneClickUnsubscribeOption = UnsubscribeOptions.FirstOrDefault(option => option.IsOneClick);
        MailtoUnsubscribeOption = UnsubscribeOptions.FirstOrDefault(option => option.IsMailto);
        WebUnsubscribeOption = UnsubscribeOptions.FirstOrDefault(option => option.IsWeb);
        Samples = group.Samples.Select(sample => new CleaningMessageSampleViewModel(sample)).ToArray();
        CountLabel = group.Count == 1 ? "1 message" : $"{group.Count} messages";
        EligibilityLabel = BuildEligibilityLabel(group.EligibleCount, group.ProtectedCount);
        ScopeLabel = $"{group.AccountCount} account(s), {group.FolderCount} folder(s)";
        DateRangeLabel = $"{group.OldestMessageAt.LocalDateTime:MMM d, yyyy} - {group.NewestMessageAt.LocalDateTime:MMM d, yyyy}";
        UnreadLabel = group.UnreadCount == 0 ? "No unread mail" : $"{group.UnreadCount} unread";
        SignalSummary = group.Signals.Count == 0 ? "No extra signals" : string.Join(", ", group.Signals);
        UnsubscribeActionSummary = group.UnsubscribeOptions.Count == 0
            ? "No standards-based unsubscribe option found."
            : $"{group.UnsubscribeOptions.Count} standards-based unsubscribe option(s) found.";
        PreviewSummary = $"{group.RecommendedAction}: {EligibilityLabel}. {group.EvidenceSummary}";
        ApplyPreference(preference);
    }

    private static string BuildEligibilityLabel(int eligibleCount, int protectedCount)
    {
        var eligible = eligibleCount == 1 ? "1 eligible" : $"{eligibleCount} eligible";
        if (protectedCount <= 0)
        {
            return $"{eligible}; no protected messages";
        }

        var protectedLabel = protectedCount == 1
            ? "1 protected"
            : $"{protectedCount} protected";
        return $"{eligible}; {protectedLabel} skipped";
    }

    public void ApplyPreference(CleaningGroupPreference? preference)
    {
        LearnedDecisionLabel = BuildLearnedDecisionLabel(preference);
        LearnedDecisionDetail = BuildLearnedDecisionDetail(preference);
    }

    private static string BuildLearnedDecisionLabel(CleaningGroupPreference? preference)
    {
        if (preference is null)
        {
            return string.Empty;
        }

        return preference.Kind switch
        {
            CleaningGroupPreferenceKind.Keep => "Learned: keep for review",
            CleaningGroupPreferenceKind.NeverSuggest => "Learned: hide from suggestions",
            CleaningGroupPreferenceKind.AlwaysApplyAction when !string.IsNullOrWhiteSpace(preference.ActionLabel) =>
                $"Learned: {preference.ActionLabel}",
            CleaningGroupPreferenceKind.AlwaysApplyAction => "Learned: remember action",
            _ => string.Empty
        };
    }

    private static string BuildLearnedDecisionDetail(CleaningGroupPreference? preference)
    {
        if (preference is null)
        {
            return string.Empty;
        }

        return preference.Kind switch
        {
            CleaningGroupPreferenceKind.Keep =>
                "Saved locally: keep this group visible for review. Clear preferences to reverse it.",
            CleaningGroupPreferenceKind.NeverSuggest =>
                "Saved locally: hide this group from future Cleaning Assistant suggestions. Clear preferences to reverse it.",
            CleaningGroupPreferenceKind.AlwaysApplyAction when !string.IsNullOrWhiteSpace(preference.ActionLabel) =>
                $"Saved locally: suggest {preference.ActionLabel} for this group. Clear preferences to reverse it.",
            CleaningGroupPreferenceKind.AlwaysApplyAction =>
                "Saved locally: remember the selected action for this group. Clear preferences to reverse it.",
            _ => string.Empty
        };
    }

    public string Id { get; }

    public string Kind { get; }

    public string KindLabel => Kind switch
    {
        nameof(CleaningGroupKind.MailingList) => "Subscription",
        nameof(CleaningGroupKind.Sender) => "Sender",
        nameof(CleaningGroupKind.Domain) => "Domain",
        nameof(CleaningGroupKind.Campaign) => "Campaign",
        nameof(CleaningGroupKind.Category) => "Category",
        nameof(CleaningGroupKind.Folder) => "Folder",
        nameof(CleaningGroupKind.OldUnread) => "Old unread",
        nameof(CleaningGroupKind.Attachment) => "Attachments",
        nameof(CleaningGroupKind.Review) => "Protected review",
        _ => Kind
    };

    public string KindDetail => Kind switch
    {
        nameof(CleaningGroupKind.MailingList) => "Recurring list mail with unsubscribe signals.",
        nameof(CleaningGroupKind.Sender) => "Repeated sender mail that can be handled together.",
        nameof(CleaningGroupKind.Domain) => "Repeated domain mail that can be handled together.",
        nameof(CleaningGroupKind.Campaign) => "Repeated subject or campaign pattern grouped for one decision.",
        nameof(CleaningGroupKind.Category) => "Category-style mail grouped for one decision.",
        nameof(CleaningGroupKind.Folder) => "Folder concentration that may need cleanup.",
        nameof(CleaningGroupKind.OldUnread) => "Unread mail old enough to review as a batch.",
        nameof(CleaningGroupKind.Attachment) => "Attachment-heavy mail grouped for review.",
        nameof(CleaningGroupKind.Review) => "Protected mail that should stay review-first.",
        _ => "Cleanup group ready for review."
    };

    public string Title { get; }

    public string Detail { get; }

    public string EvidenceSummary { get; }

    public int Count { get; }

    public int EligibleCount { get; }

    public int ProtectedCount { get; }

    public int UnreadCount { get; }

    public int AccountCount { get; }

    public int FolderCount { get; }

    public IReadOnlyList<string> AccountIds { get; }

    public string Risk { get; }

    public bool IsLowRisk => string.Equals(Risk, nameof(CleaningRiskLevel.Low), StringComparison.OrdinalIgnoreCase);

    public bool IsMediumRisk => string.Equals(Risk, nameof(CleaningRiskLevel.Medium), StringComparison.OrdinalIgnoreCase);

    public bool IsHighRisk => string.Equals(Risk, nameof(CleaningRiskLevel.High), StringComparison.OrdinalIgnoreCase);

    public string RiskBadgeLabel => IsHighRisk
        ? "Review first"
        : IsMediumRisk
            ? "Check scope"
            : "Ready";

    public bool IsMailingListGroup => string.Equals(Kind, nameof(CleaningGroupKind.MailingList), StringComparison.OrdinalIgnoreCase);

    public bool IsSenderGroup =>
        string.Equals(Kind, nameof(CleaningGroupKind.Sender), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Kind, nameof(CleaningGroupKind.Domain), StringComparison.OrdinalIgnoreCase);

    public bool IsCategoryGroup =>
        string.Equals(Kind, nameof(CleaningGroupKind.Campaign), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Kind, nameof(CleaningGroupKind.Category), StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Kind, nameof(CleaningGroupKind.Folder), StringComparison.OrdinalIgnoreCase);

    public bool IsOldUnreadGroup => string.Equals(Kind, nameof(CleaningGroupKind.OldUnread), StringComparison.OrdinalIgnoreCase);

    public bool IsAttachmentGroup => string.Equals(Kind, nameof(CleaningGroupKind.Attachment), StringComparison.OrdinalIgnoreCase);

    public bool IsReviewGroup => string.Equals(Kind, nameof(CleaningGroupKind.Review), StringComparison.OrdinalIgnoreCase);

    public string ConfidenceLabel { get; }

    public string RecommendedAction { get; }

    public string UnsubscribeStatus { get; }

    public IReadOnlyList<string> Signals { get; }

    public IReadOnlyList<string> MessageIds { get; }

    public IReadOnlyList<string> EligibleMessageIds { get; }

    public IReadOnlyList<string> ProtectedMessageIds { get; }

    public IReadOnlyList<CleaningUnsubscribeOptionViewModel> UnsubscribeOptions { get; }

    public CleaningUnsubscribeOptionViewModel? OneClickUnsubscribeOption { get; }

    public bool HasOneClickUnsubscribeOption => OneClickUnsubscribeOption is not null;

    public CleaningUnsubscribeOptionViewModel? MailtoUnsubscribeOption { get; }

    public bool HasMailtoUnsubscribeOption => MailtoUnsubscribeOption is not null;

    public CleaningUnsubscribeOptionViewModel? WebUnsubscribeOption { get; }

    public bool HasWebUnsubscribeOption => WebUnsubscribeOption is not null;

    public string SubscriptionCleanupBadge =>
        HasOneClickUnsubscribeOption
            ? "One-click ready"
            : HasMailtoUnsubscribeOption
                ? "Draft ready"
                : HasWebUnsubscribeOption
                    ? "Manual link"
                    : "No header";

    public string SubscriptionCleanupTitle =>
        HasOneClickUnsubscribeOption
            ? "One-click unsubscribe ready"
            : HasMailtoUnsubscribeOption
                ? "Unsubscribe draft available"
                : HasWebUnsubscribeOption
                    ? "Web unsubscribe link detected"
                    : "No safe unsubscribe path";

    public string SubscriptionCleanupDetail
    {
        get
        {
            if (HasOneClickUnsubscribeOption)
            {
                return "Tapal can send the standards-based RFC 8058 one-click POST after you choose an unsubscribe action and confirm. Follow-up archive or mark-read cleanup runs only after the request succeeds.";
            }

            if (HasMailtoUnsubscribeOption)
            {
                return "Tapal can prepare a visible unsubscribe email draft from the header. You review and send it manually; follow-up cleanup stays separate.";
            }

            if (HasWebUnsubscribeOption)
            {
                return "A web unsubscribe URL exists, but Tapal will not scrape arbitrary pages. Keep, archive, junk, block, or create a rule while web unsubscribe automation remains manual.";
            }

            return "This group has no standards-based unsubscribe header. Use archive, mark read, junk, sender trust, or a reviewed rule instead.";
        }
    }

    public IReadOnlyList<CleaningMessageSampleViewModel> Samples { get; }

    public string CountLabel { get; }

    public string EligibilityLabel { get; }

    public bool HasProtectedMessages => ProtectedCount > 0;

    public string ScopeLabel { get; }

    public string DateRangeLabel { get; }

    public string UnreadLabel { get; }

    public string SignalSummary { get; }

    public string UnsubscribeActionSummary { get; }

    public string PreviewSummary { get; }

    public string AccessibilityLabel =>
        $"{KindLabel} cleanup decision, {Title}. {RiskBadgeLabel}; {Risk} risk. {CountLabel}; {EligibilityLabel}; {UnreadLabel}; {ScopeLabel}. Recommended action: {RecommendedAction}. {ConfidenceLabel}. Evidence: {EvidenceSummary}";

    public string AccessibilityHelpText =>
        "Select this cleanup group to review samples, provider coverage, risk, and the exact action before Tapal changes mail.";

    public string LearnedDecisionLabel
    {
        get => learnedDecisionLabel;
        private set
        {
            if (SetProperty(ref learnedDecisionLabel, value))
            {
                OnPropertyChanged(nameof(HasLearnedDecision));
            }
        }
    }

    public string LearnedDecisionDetail
    {
        get => learnedDecisionDetail;
        private set => SetProperty(ref learnedDecisionDetail, value);
    }

    public bool HasLearnedDecision => !string.IsNullOrWhiteSpace(LearnedDecisionLabel);
}

public sealed record CleaningGroupFilterViewModel(
    string Id,
    string Label,
    string Detail,
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> GroupIds)
{
    public bool Matches(CleaningGroupViewModel group)
    {
        if (Kinds.Count == 0 && GroupIds.Count == 0)
        {
            return true;
        }

        return Kinds.Contains(group.Kind, StringComparer.OrdinalIgnoreCase) ||
               GroupIds.Contains(group.Id, StringComparer.OrdinalIgnoreCase);
    }

    public string DisplayName => Label;
}

public sealed record CleaningActionOptionViewModel(
    string ActionKey,
    string Label,
    string Detail,
    bool IsDestructive,
    bool IsPreviewOnly = false);

public sealed record CleaningApprovalChecklistItemViewModel(
    string Number,
    string Title,
    string State,
    string Detail,
    bool IsWarning)
{
    public string AccessibilityLabel => $"{Number}. {Title}: {State}. {Detail}";
}

public sealed class CleaningOperationBatchViewModel
{
    public CleaningOperationBatchViewModel(
        string id,
        string title,
        string timeLabel,
        string stateLabel,
        string countLabel,
        string replayLabel,
        string recoveryLabel,
        double progressValue,
        bool isProgressVisible,
        bool isWarning,
        IReadOnlyList<string> itemPreview)
    {
        Id = id;
        Title = title;
        TimeLabel = timeLabel;
        StateLabel = stateLabel;
        CountLabel = countLabel;
        ReplayLabel = replayLabel;
        RecoveryLabel = recoveryLabel;
        ProgressValue = progressValue;
        IsProgressVisible = isProgressVisible;
        IsWarning = isWarning;
        ItemPreview = itemPreview;
    }

    public string Id { get; }

    public string Title { get; }

    public string TimeLabel { get; }

    public string StateLabel { get; }

    public string CountLabel { get; }

    public string ReplayLabel { get; }

    public string RecoveryLabel { get; }

    public double ProgressValue { get; }

    public bool IsProgressVisible { get; }

    public bool IsWarning { get; }

    public IReadOnlyList<string> ItemPreview { get; }

    public string AccessibilityLabel =>
        $"{Title}. {StateLabel}. {CountLabel}. {ReplayLabel}. {RecoveryLabel}";
}

public sealed class CleaningUnsubscribeOptionViewModel
{
    public CleaningUnsubscribeOptionViewModel(CleaningUnsubscribeOption option)
    {
        Kind = option.Kind;
        Target = option.Target;
        Method = option.Method;
        Detail = option.Detail;
        Summary = $"{option.Kind}: {option.Method}";
    }

    public string Kind { get; }

    public bool IsOneClick => string.Equals(Kind, "One-click", StringComparison.OrdinalIgnoreCase);

    public bool IsMailto => string.Equals(Kind, "Mailto", StringComparison.OrdinalIgnoreCase);

    public bool IsWeb => string.Equals(Kind, "Web", StringComparison.OrdinalIgnoreCase);

    public string Target { get; }

    public string Method { get; }

    public string Detail { get; }

    public string Summary { get; }
}

public sealed class CleaningMessageSampleViewModel
{
    public CleaningMessageSampleViewModel(CleaningMessageSample sample)
    {
        Subject = string.IsNullOrWhiteSpace(sample.Subject) ? "(No subject)" : sample.Subject;
        Sender = sample.Sender;
        Preview = sample.Preview;
        DateLabel = sample.Date.LocalDateTime.ToString("MMM d, HH:mm");
        StateLabel = sample.IsRead ? "Read" : "Unread";
        RiskLabel = sample.IsHighRisk
            ? $"Protected: {string.Join(", ", sample.RiskFlags)}"
            : "No protected signal";
    }

    public string Subject { get; }

    public string Sender { get; }

    public string Preview { get; }

    public string DateLabel { get; }

    public string StateLabel { get; }

    public string RiskLabel { get; }

    public string AccessibilityLabel =>
        $"{Subject}. {StateLabel}. From {Sender}. {RiskLabel}.";

    public string AccessibilityHelpText =>
        "Sample message used to explain why this cleanup group was suggested. Review it before approving any grouped cleanup decision.";
}

public sealed partial class AiApprovalItemViewModel : ViewModelBase
{
    public AiApprovalItemViewModel(
        string id,
        string kind,
        string title,
        string detail,
        string suggestedAction,
        IReadOnlyList<string> sourceMessageIds)
    {
        Id = id;
        Kind = kind;
        Title = title;
        Detail = detail;
        SuggestedAction = suggestedAction;
        SourceMessageIds = sourceMessageIds;
    }

    public string Id { get; }

    public string Kind { get; }

    public string Title { get; }

    public string Detail { get; }

    public string SuggestedAction { get; }

    public IReadOnlyList<string> SourceMessageIds { get; }

    public string SourceLabel => SourceMessageIds.Count == 0
        ? "No linked source messages"
        : $"{SourceMessageIds.Count} source message(s)";

    public string AccessibilityLabel =>
        $"{Kind} approval, {Title}, {Status}. Suggested action: {SuggestedAction}. {SourceLabel}.";

    public string AccessibilityHelpText =>
        "Assistant approval item. Approve only after reviewing the suggested action; dismiss leaves mail unchanged.";

    public bool IsPending => string.Equals(Status, "Pending approval", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty]
    private string status = "Pending approval";

    partial void OnStatusChanged(string value)
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(AccessibilityLabel));
    }

    public void MarkApproved(string status) => Status = status;

    public void MarkDismissed() => Status = "Dismissed";
}

public sealed class AiWorkflowResultViewModel
{
    public static AiWorkflowResultViewModel Empty { get; } =
        new(
            "No workflow run yet",
            "Run an Assistant workflow locally to generate suggestions.",
            "Suggest only",
            [],
            "No local workflow has been run in this session.",
            "Choose a workflow",
            "0% confidence",
            []);

    public AiWorkflowResultViewModel(AiWorkflowResult result)
        : this(
            result.Title,
            result.Summary,
            result.Disposition == AiActionDisposition.RequiresApproval ? "Requires approval" : "Suggest only",
            result.Suggestions,
            result.Explanation,
            result.SuggestedAction,
            $"{result.ConfidencePercent}% confidence",
            result.SourceMessages.Select(message => new AiSourceMessageViewModel(message)).ToArray())
    {
    }

    private AiWorkflowResultViewModel(
        string title,
        string summary,
        string disposition,
        IReadOnlyList<string> suggestions,
        string explanation,
        string suggestedAction,
        string confidenceLabel,
        IReadOnlyList<AiSourceMessageViewModel> sourceMessages)
    {
        Title = title;
        Summary = summary;
        Disposition = disposition;
        Suggestions = suggestions;
        Explanation = explanation;
        SuggestedAction = suggestedAction;
        ConfidenceLabel = confidenceLabel;
        SourceMessages = sourceMessages;
    }

    public string Title { get; }

    public string Summary { get; }

    public string Disposition { get; }

    public IReadOnlyList<string> Suggestions { get; }

    public string Explanation { get; }

    public string SuggestedAction { get; }

    public string ConfidenceLabel { get; }

    public IReadOnlyList<AiSourceMessageViewModel> SourceMessages { get; }

    public string AccessibilityLabel =>
        $"{Title}. {Disposition}. {ConfidenceLabel}. Suggested action: {SuggestedAction}. {Summary}";

    public string AccessibilityHelpText =>
        "Local Assistant workflow result. Suggestions are review-only and do not modify, move, delete, or send mail without explicit user approval.";
}

public sealed class AiSourceMessageViewModel
{
    public AiSourceMessageViewModel(AiSourceMessage sourceMessage)
    {
        MessageId = sourceMessage.MessageId;
        Subject = sourceMessage.Subject;
        Sender = sourceMessage.Sender;
        Preview = sourceMessage.Preview;
    }

    public string MessageId { get; }

    public string Subject { get; }

    public string Sender { get; }

    public string Preview { get; }

    public string Summary => $"{Sender}: {Subject}";
}

public sealed class RemoteMessageImageViewModel : ViewModelBase, IDisposable
{
    private Bitmap? image;
    private string status;
    private bool isLoading;

    public RemoteMessageImageViewModel(RemoteMessageImageSource source)
    {
        Source = source;
        status = source.SafetyReason;
    }

    public RemoteMessageImageSource Source { get; }

    public string Host => Source.Host;

    public string AlternativeText => Source.AlternativeText;

    public bool IsLikelyTracker => Source.IsLikelyTracker;

    public bool CanRequestLoad => Source.CanLoad && !Source.IsLikelyTracker && !IsLoading;

    public Bitmap? Image
    {
        get => image;
        private set
        {
            if (ReferenceEquals(image, value))
            {
                return;
            }

            image?.Dispose();
            SetProperty(ref image, value);
            OnPropertyChanged(nameof(HasImage));
            OnPropertyChanged(nameof(IsBlockedPlaceholderVisible));
        }
    }

    public bool HasImage => Image is not null;

    public int LoadedBytes { get; private set; }

    public bool IsBlockedPlaceholderVisible => !HasImage;

    public string Status
    {
        get => status;
        private set => SetProperty(ref status, value);
    }

    public bool IsLoading
    {
        get => isLoading;
        private set
        {
            if (SetProperty(ref isLoading, value))
            {
                OnPropertyChanged(nameof(CanRequestLoad));
            }
        }
    }

    public string AccessibilityLabel => Source.AccessibilityLabel;

    public string AccessibilityHelpText =>
        HasImage
            ? $"Loaded remote image from {Host}."
            : Status;

    public void SetLoading()
    {
        IsLoading = true;
        Status = $"Loading a reviewed image from {Host}...";
        OnPropertyChanged(nameof(AccessibilityHelpText));
    }

    public void SetLoaded(Bitmap loadedImage, int loadedBytes, string detail)
    {
        Image = loadedImage;
        LoadedBytes = loadedBytes;
        IsLoading = false;
        Status = detail;
        OnPropertyChanged(nameof(AccessibilityHelpText));
    }

    public void SetUnavailable(string detail)
    {
        Image = null;
        LoadedBytes = 0;
        IsLoading = false;
        Status = detail;
        OnPropertyChanged(nameof(AccessibilityHelpText));
    }

    public void ResetBlocked()
    {
        Image = null;
        LoadedBytes = 0;
        IsLoading = false;
        Status = Source.SafetyReason;
        OnPropertyChanged(nameof(AccessibilityHelpText));
    }

    public void Dispose()
    {
        Image = null;
        LoadedBytes = 0;
    }
}

public sealed class MessageDetailViewModel
{
    public static MessageDetailViewModel Empty { get; } =
        new(
            messageId: string.Empty,
            subject: "No message selected",
            from: string.Empty,
            fromDisplay: string.Empty,
            to: string.Empty,
            toDisplay: string.Empty,
            cc: string.Empty,
            ccDisplay: string.Empty,
            dateLabel: string.Empty,
            plainTextBody: string.Empty,
            safeHtmlText: string.Empty,
            displayBody: string.Empty,
            summaryPreview: string.Empty,
            summaryMetadata: string.Empty,
            printableText: string.Empty,
            messageHeaders: string.Empty,
            rawSource: string.Empty,
            accessibilitySummary: "No message selected",
            links: [],
            remoteImages: [],
            attachments: [],
            threadMessages: [],
            labels: []);

    public MessageDetailViewModel(
        string messageId,
        string subject,
        string from,
        string fromDisplay,
        string to,
        string toDisplay,
        string cc,
        string ccDisplay,
        string dateLabel,
        string plainTextBody,
        string safeHtmlText,
        string displayBody,
        string summaryPreview,
        string summaryMetadata,
        string printableText,
        string messageHeaders,
        string rawSource,
        string accessibilitySummary,
        IReadOnlyList<SafeMessageLink> links,
        IReadOnlyList<RemoteMessageImageViewModel> remoteImages,
        IReadOnlyList<AttachmentViewModel> attachments,
        IReadOnlyList<MessageRowViewModel> threadMessages,
        IReadOnlyList<MessageLabelViewModel> labels)
    {
        MessageId = messageId;
        Subject = subject;
        From = from;
        FromDisplay = fromDisplay;
        To = to;
        ToDisplay = toDisplay;
        Cc = cc;
        CcDisplay = ccDisplay;
        DateLabel = dateLabel;
        PlainTextBody = plainTextBody;
        SafeHtmlText = safeHtmlText;
        DisplayBody = displayBody;
        SummaryPreview = summaryPreview;
        SummaryMetadata = summaryMetadata;
        PrintableText = printableText;
        MessageHeaders = messageHeaders;
        RawSource = rawSource;
        AccessibilitySummary = accessibilitySummary;
        Links = links;
        RemoteImages = remoteImages;
        Attachments = attachments;
        ThreadMessages = threadMessages;
        Labels = labels;
    }

    public string MessageId { get; }

    public string Subject { get; }

    public string From { get; }

    public string FromDisplay { get; }

    public string SenderAvatarInitials => AvatarIdentity.BuildInitials(FromDisplay, From);

    public string SenderAvatarColor => AvatarIdentity.StableColor(string.IsNullOrWhiteSpace(From)
        ? FromDisplay
        : From);

    public string SenderAvatarAccessibilityLabel =>
        string.IsNullOrWhiteSpace(FromDisplay) && string.IsNullOrWhiteSpace(From)
            ? "No sender avatar selected"
            : $"Avatar for {SenderDisplayName()}, initials {SenderAvatarInitials}";

    public string To { get; }

    public string ToDisplay { get; }

    public string Cc { get; }

    public string CcDisplay { get; }

    public string DateLabel { get; }

    public string PlainTextBody { get; }

    public string SafeHtmlText { get; }

    public string DisplayBody { get; }

    public string SummaryPreview { get; }

    public string SummaryMetadata { get; }

    public string PrintableText { get; }

    public string MessageHeaders { get; }

    public string RawSource { get; }

    public string AccessibilitySummary { get; }

    public IReadOnlyList<SafeMessageLink> Links { get; }

    public IReadOnlyList<RemoteMessageImageViewModel> RemoteImages { get; }

    public IReadOnlyList<AttachmentViewModel> Attachments { get; }

    public IReadOnlyList<MessageRowViewModel> ThreadMessages { get; }

    public IReadOnlyList<MessageLabelViewModel> Labels { get; }

    public bool HasAttachments => Attachments.Count > 0;

    public bool HasLinks => Links.Count > 0;

    public bool HasRemoteImages => RemoteImages.Count > 0;

    public bool HasLabels => Labels.Count > 0;

    public bool HasThread => ThreadMessages.Count > 1;

    public bool HasRawSource => !string.IsNullOrWhiteSpace(RawSource);

    public bool HasMessageHeaders => !string.IsNullOrWhiteSpace(MessageHeaders);

    public bool HasSummaryPreview => !string.IsNullOrWhiteSpace(SummaryPreview);

    private string SenderDisplayName()
    {
        if (!string.IsNullOrWhiteSpace(FromDisplay))
        {
            return FromDisplay;
        }

        return string.IsNullOrWhiteSpace(From)
            ? "selected sender"
            : From;
    }
}

public sealed partial class ComposeDraftViewModel : ViewModelBase
{
    public ComposeDraftViewModel()
    {
        Attachments.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasAttachments));
            OnPropertyChanged(nameof(AttachmentSummary));
            OnPropertyChanged(nameof(AttachmentSizeSummary));
            OnPropertyChanged(nameof(HasLargeAttachments));
        };
    }

    [ObservableProperty]
    private string from = string.Empty;

    [ObservableProperty]
    private string to = string.Empty;

    [ObservableProperty]
    private string cc = string.Empty;

    [ObservableProperty]
    private string bcc = string.Empty;

    [ObservableProperty]
    private string subject = string.Empty;

    [ObservableProperty]
    private string body = string.Empty;

    public ObservableCollection<ComposerAttachmentViewModel> Attachments { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    public string AttachmentSummary => Attachments.Count == 1
        ? "1 attachment"
        : $"{Attachments.Count.ToString(CultureInfo.InvariantCulture)} attachments";

    public long AttachmentBytes => Attachments.Sum(attachment => attachment.SizeBytes);

    public string AttachmentSizeSummary => HasAttachments
        ? FileSizeLabels.Format(AttachmentBytes)
        : "0 B";

    public bool HasLargeAttachments => Attachments.Any(attachment => attachment.IsLarge);

    public void Clear()
    {
        To = string.Empty;
        Cc = string.Empty;
        Bcc = string.Empty;
        Subject = string.Empty;
        Body = string.Empty;
        Attachments.Clear();
    }
}

public enum ComposerPreviewBlockKind
{
    Paragraph,
    Bullet,
    Quote
}

public sealed class ComposerPreviewBlockViewModel
{
    public ComposerPreviewBlockViewModel(
        ComposerPreviewBlockKind kind,
        IReadOnlyList<ComposerPreviewInlineViewModel> inlines)
    {
        Kind = kind;
        Inlines = inlines;
    }

    public ComposerPreviewBlockKind Kind { get; }

    public IReadOnlyList<ComposerPreviewInlineViewModel> Inlines { get; }

    public bool IsBullet => Kind == ComposerPreviewBlockKind.Bullet;

    public bool IsQuote => Kind == ComposerPreviewBlockKind.Quote;

    public string Prefix => Kind switch
    {
        ComposerPreviewBlockKind.Bullet => "-",
        ComposerPreviewBlockKind.Quote => ">",
        _ => string.Empty
    };
}

public sealed class ComposerPreviewInlineViewModel
{
    public ComposerPreviewInlineViewModel(string text, bool isBold, bool isItalic)
    {
        Text = text;
        IsBold = isBold;
        IsItalic = isItalic;
    }

    public string Text { get; }

    public bool IsBold { get; }

    public bool IsItalic { get; }
}

public sealed class ComposerIdentityViewModel
{
    public ComposerIdentityViewModel(
        string id,
        string accountId,
        string displayName,
        string emailAddress,
        string source,
        string signatureText,
        bool canSend = true,
        string? disabledReason = null)
    {
        Id = id;
        AccountId = accountId;
        DisplayName = displayName;
        EmailAddress = emailAddress;
        Source = source;
        SignatureText = signatureText;
        CanSend = canSend;
        DisabledReason = disabledReason;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string DisplayName { get; }

    public string EmailAddress { get; }

    public string Source { get; }

    public string SignatureText { get; }

    public bool CanSend { get; }

    public string? DisabledReason { get; }

    public string Label => $"{DisplayName} <{EmailAddress}>";

    public string Detail
    {
        get
        {
            var baseLabel = string.IsNullOrWhiteSpace(SignatureText) ? Source : $"{Source} with signature";
            return CanSend
                ? baseLabel
                : $"{baseLabel} ({DisabledReason ?? "read-only import"})";
        }
    }
}

public sealed class ComposerTemplateViewModel
{
    public ComposerTemplateViewModel(ComposerTemplate template)
    {
        Id = template.Id;
        Name = template.Name;
        Subject = template.Subject;
        Body = template.Body;
        UpdatedAtUtc = template.UpdatedAtUtc;
        IsBuiltIn = template.IsBuiltIn;
    }

    public string Id { get; }

    public string Name { get; }

    public string Subject { get; }

    public string Body { get; }

    public DateTimeOffset UpdatedAtUtc { get; }

    public bool IsBuiltIn { get; }

    public string Detail => IsBuiltIn
        ? "Built-in"
        : $"Saved {UpdatedAtUtc.ToLocalTime():MMM d, HH:mm}";
}

public sealed class MailReminderViewModel
{
    public MailReminderViewModel(MailReminder reminder)
    {
        Id = reminder.Id;
        MessageId = reminder.MessageId;
        AccountId = reminder.AccountId;
        Subject = reminder.Subject;
        Sender = reminder.Sender;
        Kind = reminder.Kind.ToString();
        DueAtUtc = reminder.DueAtUtc;
        Note = reminder.Note;
        NotifiedAtUtc = reminder.NotifiedAtUtc;
    }

    public string Id { get; }

    public string MessageId { get; }

    public string AccountId { get; }

    public string Subject { get; }

    public string Sender { get; }

    public string Kind { get; }

    public DateTimeOffset DueAtUtc { get; }

    public string Note { get; }

    public DateTimeOffset? NotifiedAtUtc { get; }

    public string DueLabel => $"Due {DueAtUtc.ToLocalTime():MMM d, HH:mm}";

    public string NotificationLabel => NotifiedAtUtc is null
        ? "Waiting in Tapal"
        : $"Notified {NotifiedAtUtc.Value.ToLocalTime():MMM d, HH:mm}";

    public string Detail => string.IsNullOrWhiteSpace(Note)
        ? Sender
        : $"{Sender}: {Note}";
}

public sealed class SenderPreferenceViewModel
{
    public SenderPreferenceViewModel(SenderPreference preference)
    {
        EmailAddress = preference.EmailAddress;
        DisplayName = preference.DisplayName;
        Kind = preference.Kind.ToString();
        Note = preference.Note;
        CreatedAtUtc = preference.CreatedAtUtc;
    }

    public string EmailAddress { get; }

    public string DisplayName { get; }

    public string Kind { get; }

    public string Note { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    public string KindLabel => Kind switch
    {
        nameof(SenderPreferenceKind.Blocked) => "Blocked sender",
        nameof(SenderPreferenceKind.Safe) => "Safe sender",
        _ => "Sender preference"
    };

    public string Title => string.IsNullOrWhiteSpace(DisplayName)
        ? EmailAddress
        : $"{DisplayName} <{EmailAddress}>";

    public string Detail => string.IsNullOrWhiteSpace(Note)
        ? $"Saved {CreatedAtUtc.ToLocalTime():MMM d, HH:mm}"
        : Note;
}

public sealed class SenderNotificationPreferenceViewModel
{
    public SenderNotificationPreferenceViewModel(SenderNotificationPreference preference)
    {
        EmailAddress = preference.EmailAddress;
        DisplayName = preference.DisplayName;
        Mode = NotificationSenderPolicy.Normalize(preference.Mode);
        Note = preference.Note;
        CreatedAtUtc = preference.CreatedAtUtc;
    }

    public string EmailAddress { get; }

    public string DisplayName { get; }

    public string Mode { get; }

    public string Note { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    public string Title => string.IsNullOrWhiteSpace(DisplayName)
        ? EmailAddress
        : $"{DisplayName} <{EmailAddress}>";

    public string Detail => string.IsNullOrWhiteSpace(Note)
        ? NotificationSenderPolicy.Description(Mode)
        : Note;
}

public sealed partial class ComposerAttachmentViewModel : ViewModelBase
{
    private const long LargeAttachmentWarningBytes = 10L * 1024L * 1024L;

    private readonly Action<ComposerAttachmentViewModel>? removeAction;

    public ComposerAttachmentViewModel(
        string fileName,
        string contentType,
        byte[] content,
        Action<ComposerAttachmentViewModel>? removeAction = null)
    {
        FileName = fileName;
        ContentType = contentType;
        Content = content;
        this.removeAction = removeAction;
    }

    public string FileName { get; }

    public string ContentType { get; }

    public byte[] Content { get; }

    public string TypeLabel => string.IsNullOrWhiteSpace(ContentType) ? "file" : ContentType;

    public long SizeBytes => Content.LongLength;

    public string SizeLabel => FileSizeLabels.Format(SizeBytes);

    public string DetailLabel => $"{SizeLabel} - {TypeLabel}";

    public bool IsLarge => SizeBytes >= LargeAttachmentWarningBytes;

    public string SizeReviewLabel => IsLarge
        ? "Large file; some providers may reject it. Consider a link if send fails."
        : "Ready to send.";

    public string AccessibilityLabel => $"{FileName}. {DetailLabel}. {SizeReviewLabel}";

    [RelayCommand]
    private void Remove() => removeAction?.Invoke(this);
}

public sealed partial class OnboardingViewModel : ViewModelBase
{
    private static readonly ProviderProfile GmailOAuthProviderProfile = new(
        "gmail",
        "Gmail",
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        [MailAuthenticationKind.OAuth2Bearer],
        "Secure Google sign-in. Tapal never asks you to paste an OAuth token.");

    private static readonly ProviderProfile MicrosoftOAuthProviderProfile = new(
        "microsoft-graph",
        "Outlook / Microsoft 365",
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 0, MailTransportSecurity.SslTls),
        [MailAuthenticationKind.OAuth2Bearer],
        "Secure Microsoft sign-in for Outlook.com, Hotmail, and Microsoft 365.");

    private static readonly ProviderProfile CustomProviderProfile = new(
        "custom-imap-smtp",
        "Custom IMAP/SMTP",
        new MailServerEndpoint(string.Empty, 993, MailTransportSecurity.SslTls),
        new MailServerEndpoint(string.Empty, 587, MailTransportSecurity.StartTls),
        [MailAuthenticationKind.BasicPassword, MailAuthenticationKind.AppPassword, MailAuthenticationKind.OAuth2Bearer],
        "Enter the IMAP and SMTP settings from your mail host.");

    private static readonly IReadOnlyList<ProviderProfile> ProviderChoices =
        new[] { GmailOAuthProviderProfile, MicrosoftOAuthProviderProfile }
            .Concat(WellKnownProviderProfiles.All.Where(profile => profile.Id != "outlook-imap"))
            .Concat(new[] { CustomProviderProfile })
            .ToArray();

    private static readonly ProviderProfile DefaultProviderProfile = CustomProviderProfile;

    private bool credentialUserNameWasEdited;
    private bool isSyncingCredentialUserName;
    private bool isSyncingProviderChoice;

    public OnboardingViewModel()
    {
        SyncSelectedProviderChoice(SelectedProvider.Id);
        RefreshProviderDiagnostics();
    }

    public IReadOnlyList<ProviderProfile> ProviderOptions { get; } = ProviderChoices;

    public IReadOnlyList<ProviderSetupChoiceViewModel> ProviderChoiceCards { get; } =
    [
        new("gmail", "Gmail", "Sign in with Google. No server settings or pasted tokens.", "Secure sign-in"),
        new("microsoft-graph", "Outlook / Microsoft", "Sign in with Microsoft for Outlook.com, Hotmail, and Microsoft 365.", "Secure sign-in"),
        new("icloud", "iCloud", "Apple Mail accounts can use an app-specific password when required.", "App password"),
        new("yahoo", "Yahoo", "Yahoo Mail can use app password or guided sign-in where available.", "App password"),
        new("fastmail", "Fastmail", "Fastmail accounts can use the provider's app-password flow.", "App password"),
        new("godaddy-professional", "GoDaddy", "GoDaddy Professional Email and hosted business mail.", "Hosted mail"),
        new("custom-imap-smtp", "Other mail host", "Use this only when Tapal cannot detect your provider.", "More options", IsManualSetup: true)
    ];

    public string ProviderSupportSummary => HasUsableEmailAddress
        ? "Tapal supports Gmail, Outlook, Microsoft 365, iCloud, Yahoo, Fastmail, GoDaddy, hosted mail, and custom domains; mail-service details stay guided from here."
        : "Use the email address people already send to. Tapal will choose the simplest setup path after the address looks valid.";

    public string SetupGuideStageLabel
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Check";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Advanced";
            }

            if (HasUsableEmailAddress && IsManualServerEntry)
            {
                return "Details";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "Options";
            }

            if (HasUsableEmailAddress)
            {
                return "Sign in";
            }

            return "Email";
        }
    }

    public string SetupGuideTitle => SetupGuideStageLabel switch
    {
        "Check" => "Review the setup check only if you asked for it",
        "Advanced" => "Use mail-host details only for custom providers",
        "Details" => "Use mail-host details only if needed",
        "Options" => "Service options are open",
        "Sign in" => "Use the recommended sign-in path",
        _ => "Start with one email address"
    };

    public string SetupGuideDetail
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Setup checks summarize the current path without exposing message content. They stay hidden during normal setup.";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Incoming and outgoing servers are for custom mail hosts. Gmail, Outlook, iCloud, Yahoo, Fastmail, and other known providers should not require this screen first.";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "You can choose a provider or authentication method here, then return to the simpler sign-in view when you are done.";
            }

            if (!HasUsableEmailAddress)
            {
                return "Tapal needs only the address first. Mail-service choices, sign-in guidance, and setup checks wait until they are useful.";
            }

            return IsManualServerEntry
                ? "Tapal did not find a simple hosted path yet. Continue only if you have setup details from your mail provider, or choose another mail service."
                : $"{SelectedMailServiceLabel} is recognized. Tapal keeps advanced details hidden and asks for the smallest sign-in detail needed.";
        }
    }

    public string SetupGuideNextStep
    {
        get
        {
            if (IsProviderDiagnosticsPanelVisible)
            {
                return "Next: review any warning, then test again or connect when the path is clear.";
            }

            if (IsManualServerSettingsVisible)
            {
                return "Next: enter the incoming and outgoing mail details exactly as your mail host provides them.";
            }

            if (IsAdvancedServerSettingsOpen)
            {
                return "Next: choose a mail service. Use Other mail host only when Tapal cannot recognize the provider.";
            }

            if (!HasUsableEmailAddress)
            {
                return "Next: type the address you already use.";
            }

            return IsManualServerEntry
                ? "Next: open service options if you have mail-host details."
                : IsNativeOAuthProvider
                    ? $"Next: continue to {SelectedMailServiceLabel} in your browser."
                : "Next: add the sign-in detail for this provider.";
        }
    }

    public string SetupGuideSafetyNote => !HasUsableEmailAddress && !IsAdvancedServerSettingsOpen
        ? "Tapal will not ask for passwords or mail-service details before the address looks valid."
        : IsNativeOAuthProvider
            ? "Your provider handles the password in its browser page. Tapal stores the resulting session securely on this device."
            : "Sign-in secrets and mail-service details stay on this device; setup checks and audit summaries avoid message bodies.";

    public string SetupGuideAccessibilityLabel =>
        $"Account setup guide. Stage: {SetupGuideStageLabel}. {SetupGuideTitle}. {SetupGuideNextStep}";

    public IReadOnlyList<OnboardingSetupGuideStepViewModel> SetupGuideSteps
    {
        get
        {
            var hasEmail = HasUsableEmailAddress;
            var hasRecommendation = hasEmail && !IsAdvancedServerSettingsOpen && !IsManualServerEntry;
            var signInVisible = IsCredentialEntryVisible;
            var advancedVisible = IsAdvancedServerSettingsOpen || IsProviderDiagnosticsPanelVisible;
            var customDetailsNeeded = hasEmail && IsManualServerEntry;

            return
            [
                BuildSetupGuideStep("01", "Email", hasEmail, !hasEmail, "One address starts detection."),
                BuildSetupGuideStep("02", "Recommendation", hasEmail, false, "Tapal picks the calmest mail-service path."),
                BuildSetupGuideStep("03", "Sign in", signInVisible && !hasRecommendation && !IsManualServerSettingsVisible, hasRecommendation, "Only the needed credential is shown."),
                BuildSetupGuideStep("04", "Advanced", advancedVisible || customDetailsNeeded, IsAdvancedServerSettingsOpen || customDetailsNeeded, "Mail-service details and setup checks stay optional.")
            ];
        }
    }

    public bool IsSetupGuideTimelineVisible =>
        HasUsableEmailAddress || IsAdvancedServerSettingsOpen || IsProviderDiagnosticsPanelVisible;

    public IReadOnlyList<MailAuthenticationKind> AuthenticationOptions { get; } =
        Enum.GetValues<MailAuthenticationKind>();

    public IReadOnlyList<MailTransportSecurity> SecurityOptions { get; } =
        Enum.GetValues<MailTransportSecurity>();

    [ObservableProperty]
    private ProviderProfile selectedProvider = DefaultProviderProfile;

    [ObservableProperty]
    private MailAuthenticationKind selectedAuthenticationKind = DefaultProviderProfile.SupportedAuthentication[0];

    [ObservableProperty]
    private string displayName = string.Empty;

    [ObservableProperty]
    private string emailAddress = string.Empty;

    [ObservableProperty]
    private string identityName = string.Empty;

    [ObservableProperty]
    private string aliasList = string.Empty;

    [ObservableProperty]
    private string credentialUserName = string.Empty;

    [ObservableProperty]
    private string secret = string.Empty;

    [ObservableProperty]
    private string incomingHost = DefaultProviderProfile.Imap.Host;

    [ObservableProperty]
    private string incomingPort = DefaultProviderProfile.Imap.Port.ToString();

    [ObservableProperty]
    private MailTransportSecurity incomingSecurity = DefaultProviderProfile.Imap.Security;

    [ObservableProperty]
    private string outgoingHost = DefaultProviderProfile.Smtp.Host;

    [ObservableProperty]
    private string outgoingPort = DefaultProviderProfile.Smtp.Port.ToString();

    [ObservableProperty]
    private MailTransportSecurity outgoingSecurity = DefaultProviderProfile.Smtp.Security;

    [ObservableProperty]
    private int maxMessagesPerFolder = 250;

    [ObservableProperty]
    private bool downloadBodies = true;

    [ObservableProperty]
    private bool isAdvancedServerSettingsOpen;

    [ObservableProperty]
    private bool isProviderDiagnosticsVisible;

    [ObservableProperty]
    private string providerRecommendation = "Enter your email and Tapal will suggest the calmest setup path.";

    [ObservableProperty]
    private string providerDiagnosticsSummary = string.Empty;

    [ObservableProperty]
    private ProviderSetupChoiceViewModel? selectedProviderChoice;

    public ObservableCollection<ProviderDiagnosticItemViewModel> ProviderDiagnostics { get; } = [];

    public string ProviderNotes => SelectedProvider.Notes;

    public bool HasUsableEmailAddress =>
        !string.IsNullOrWhiteSpace(EmailAddress) &&
        EmailAddress.Contains('@', StringComparison.Ordinal);

    public bool IsProviderSelectionVisible => HasUsableEmailAddress || IsAdvancedServerSettingsOpen;

    public bool IsProviderChoiceCardsVisible => IsProviderSelectionVisible && IsAdvancedServerSettingsOpen;

    public bool IsCredentialEntryVisible => HasUsableEmailAddress || IsAdvancedServerSettingsOpen;

    public bool IsNativeOAuthProvider =>
        SelectedProvider.Id is "gmail" or "microsoft-graph";

    public bool IsSecretEntryVisible => IsCredentialEntryVisible && !IsNativeOAuthProvider;

    public string ConnectAccountLabel => SelectedProvider.Id switch
    {
        "gmail" => "Continue with Google",
        "microsoft-graph" => "Continue with Microsoft",
        _ => "Connect Account"
    };

    public bool IsSetupRecommendationVisible => HasUsableEmailAddress && !IsAdvancedServerSettingsOpen;

    public bool IsAuthenticationSummaryVisible => IsCredentialEntryVisible && !IsAdvancedServerSettingsOpen;

    public bool IsAuthenticationOptionsVisible => IsCredentialEntryVisible && IsAdvancedServerSettingsOpen;

    public bool IsManualServerEntry =>
        string.Equals(SelectedProvider.Id, CustomProviderProfile.Id, StringComparison.OrdinalIgnoreCase);

    public bool IsManualServerSettingsVisible => IsAdvancedServerSettingsOpen && IsManualServerEntry;

    public string ManualServerCardTitle => "Other mail host details";

    public string ManualServerCardDetail =>
        "Use this only when your mail provider gives you incoming and outgoing server settings. Common Gmail, Outlook, iCloud, Yahoo, Fastmail, and GoDaddy accounts should stay on the recommended sign-in path.";

    public string ManualServerIncomingSummary => string.IsNullOrWhiteSpace(IncomingHost)
        ? "Incoming mail host not entered yet"
        : $"Incoming mail: {IncomingHost.Trim()}:{IncomingPort.Trim()}";

    public string ManualServerOutgoingSummary => string.IsNullOrWhiteSpace(OutgoingHost)
        ? "Outgoing mail host not entered yet"
        : $"Outgoing mail: {OutgoingHost.Trim()}:{OutgoingPort.Trim()}";

    public string ManualServerSecuritySummary =>
        $"Security: incoming {FriendlySecurityLabel(IncomingSecurity)}, outgoing {FriendlySecurityLabel(OutgoingSecurity)}";

    public string ManualServerReadinessLabel =>
        string.IsNullOrWhiteSpace(IncomingHost) || string.IsNullOrWhiteSpace(OutgoingHost)
            ? "Waiting for host details"
            : "Ready for setup check";

    public string ManualServerAccessibilityLabel =>
        $"{ManualServerCardTitle}. {ManualServerReadinessLabel}. {ManualServerIncomingSummary}. {ManualServerOutgoingSummary}. {ManualServerSecuritySummary}";

    public string ProviderSummaryTitle => IsManualServerEntry
        ? "Details needed from your mail host"
        : "Recommended setup path";

    private string SelectedMailServiceLabel => SelectedProviderChoice?.Title ?? SelectedProvider.DisplayName;

    public string ProviderPathSummary => !HasUsableEmailAddress
        ? "Start with the address you already use."
        : IsManualServerEntry
            ? "Tapal can still connect this mailbox. Open service options only if your mail host gives you incoming and outgoing details."
            : SelectedAuthenticationKind == MailAuthenticationKind.OAuth2Bearer
                ? "Tapal found a secure sign-in path. Advanced mail-service details stay hidden unless sign-in needs attention."
                : "Tapal found the mail service. Use the password type shown below; advanced details stay hidden unless setup needs attention.";

    public string AuthenticationChoiceLabel => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer => "Secure sign-in",
        MailAuthenticationKind.AppPassword => "App password",
        MailAuthenticationKind.BasicPassword => "Password",
        _ => SelectedAuthenticationKind.ToString()
    };

    public string CredentialHelpText => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer when IsNativeOAuthProvider =>
            "Tapal will open your provider's secure sign-in page. Your password is entered only with Google or Microsoft, never into Tapal.",
        MailAuthenticationKind.OAuth2Bearer =>
            "Use the secure sign-in method supported by your mail host. Manual OAuth configuration is available only in service options.",
        MailAuthenticationKind.AppPassword =>
            "Use the app password from your mail service. Tapal stores it locally and uses it only to sync this account.",
        MailAuthenticationKind.BasicPassword =>
            "Use the password your mail host allows for mail apps. Tapal stores it locally and uses it only to sync this account.",
        _ =>
            "Use the sign-in detail required by your mail service. Tapal stores it locally and uses it only to sync this account."
    };

    public bool IsProviderRecoveryGuidanceVisible => IsCredentialEntryVisible;

    public string ProviderRecoveryTitle => SelectedProvider.Id switch
    {
        "gmail" => "Continue securely with Google",
        "microsoft-graph" => "Continue securely with Microsoft",
        "gmail-imap" => "Use Google sign-in first",
        "outlook-imap" or "godaddy-microsoft-365" => "Use Microsoft sign-in first",
        "icloud" => "Use an Apple app-specific password",
        "yahoo" => "Use a Yahoo app password",
        "fastmail" => "Use a Fastmail app password",
        "godaddy-professional" => "Use GoDaddy's sign-in method",
        "custom-imap-smtp" => "Use your mail host's setup details",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword => "Use a provider app password",
            MailAuthenticationKind.OAuth2Bearer => "Use secure sign-in first",
            _ => "Use your provider's mail password"
        }
    };

    public string ProviderRecoveryPrimaryText => SelectedProvider.Id switch
    {
        "gmail" =>
            "Tapal opens Google in your browser and receives only the permission result. It stores refreshable access securely on this Mac.",
        "microsoft-graph" =>
            "Tapal opens Microsoft in your browser and receives only the permission result. Your organization may ask an administrator to approve mail access.",
        "gmail-imap" =>
            "Tapal's production path is Sign in with Google. App passwords stay as a fallback only when secure sign-in is not available.",
        "outlook-imap" or "godaddy-microsoft-365" =>
            "Tapal's production path is Microsoft sign-in for Outlook.com and Microsoft 365. Some organizations may ask an admin to approve mail access.",
        "icloud" =>
            "Create an app-specific password at account.apple.com under Sign-In and Security, then paste it into Tapal.",
        "yahoo" =>
            "Create an app password from Yahoo Account Security, then paste the generated one-time password into Tapal.",
        "fastmail" =>
            "Create a Fastmail app password in Settings, Privacy & Security, Connected apps & API tokens, then choose mail access.",
        "godaddy-professional" =>
            "Use the password or app password your GoDaddy mailbox allows. If sending fails, confirm authenticated SMTP is enabled for the mailbox.",
        "custom-imap-smtp" =>
            "Keep your provider's help page nearby for incoming server, outgoing server, ports, security, and password type.",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword =>
                "Create the app password in your mail provider's security settings, then paste it into Tapal.",
            MailAuthenticationKind.OAuth2Bearer =>
                "Use the provider's secure sign-in path first. Tapal will keep advanced mail-service details hidden unless sign-in needs attention.",
            _ =>
                "Use the password your mail host allows for desktop mail apps."
        }
    };

    public string ProviderRecoverySecondaryText => SelectedProvider.Id switch
    {
        "gmail" =>
            "You can cancel before approval. Tapal does not create the account until Google completes secure sign-in.",
        "microsoft-graph" =>
            "You can cancel before approval. Tapal does not create the account until Microsoft completes secure sign-in.",
        "gmail-imap" =>
            "If you must use an app password, Google requires 2-Step Verification and may hide the option for work, school, security-key-only, or Advanced Protection accounts.",
        "outlook-imap" or "godaddy-microsoft-365" =>
            "If IMAP is disabled by policy, Tapal should guide a Microsoft reconnect instead of asking you to debug server settings.",
        "icloud" =>
            "Changing your Apple Account password revokes app-specific passwords, so Tapal should ask for a new one if sync stops.",
        "yahoo" =>
            "If Yahoo does not show the option, try a browser you normally use without private browsing; Yahoo controls eligibility.",
        "fastmail" =>
            "Fastmail uses one password per third-party app, so you can revoke Tapal without changing your main password.",
        "godaddy-professional" =>
            "Microsoft 365 hosted accounts should use the Microsoft sign-in path when it is available.",
        "custom-imap-smtp" =>
            "Tapal will hide these details again after setup so the mailbox feels simple day to day.",
        _ => SelectedAuthenticationKind switch
        {
            MailAuthenticationKind.AppPassword =>
                "If the provider rejects the password, create a fresh app password and paste it once.",
            MailAuthenticationKind.OAuth2Bearer =>
                "If sign-in expires later, Tapal should show a reconnect prompt instead of a technical error.",
            _ =>
                "If the provider rejects the password, check whether it requires an app password for third-party mail apps."
        }
    };

    public bool IsProviderDiagnosticsPromptVisible => HasUsableEmailAddress && !IsNativeOAuthProvider;

    public bool IsProviderDiagnosticsPanelVisible => IsProviderDiagnosticsVisible && HasUsableEmailAddress;

    public string ProviderSelectionStatus =>
        !HasUsableEmailAddress
            ? "Type your email to get the simplest setup path."
            : IsManualServerEntry
                ? "Other mail host selected. Tapal will guide mail-service details only when they are needed."
                : $"{SelectedMailServiceLabel} selected. Tapal will ask only for the details needed to connect.";

    public string SecretWatermark => SelectedAuthenticationKind switch
    {
        MailAuthenticationKind.OAuth2Bearer => "Secure sign-in token",
        MailAuthenticationKind.AppPassword => "App password",
        MailAuthenticationKind.BasicPassword => "Mail password",
        _ => "Sign-in secret"
    };

    private static OnboardingSetupGuideStepViewModel BuildSetupGuideStep(
        string number,
        string label,
        bool isReady,
        bool isCurrent,
        string detail)
    {
        var state = isCurrent
            ? "Now"
            : isReady
                ? "Ready"
                : "Later";

        return new OnboardingSetupGuideStepViewModel(
            number,
            label,
            state,
            detail,
            isCurrent,
            isReady);
    }

    private static string FriendlySecurityLabel(MailTransportSecurity security) => security switch
    {
        MailTransportSecurity.SslTls => "SSL/TLS",
        MailTransportSecurity.StartTls => "STARTTLS",
        MailTransportSecurity.None => "none",
        _ => security.ToString()
    };

    private void NotifySetupGuideChanged()
    {
        OnPropertyChanged(nameof(SetupGuideStageLabel));
        OnPropertyChanged(nameof(SetupGuideTitle));
        OnPropertyChanged(nameof(SetupGuideDetail));
        OnPropertyChanged(nameof(SetupGuideNextStep));
        OnPropertyChanged(nameof(SetupGuideSafetyNote));
        OnPropertyChanged(nameof(SetupGuideAccessibilityLabel));
        OnPropertyChanged(nameof(SetupGuideSteps));
        OnPropertyChanged(nameof(IsSetupGuideTimelineVisible));
    }

    private void NotifyManualServerCardChanged()
    {
        OnPropertyChanged(nameof(ManualServerCardTitle));
        OnPropertyChanged(nameof(ManualServerCardDetail));
        OnPropertyChanged(nameof(ManualServerIncomingSummary));
        OnPropertyChanged(nameof(ManualServerOutgoingSummary));
        OnPropertyChanged(nameof(ManualServerSecuritySummary));
        OnPropertyChanged(nameof(ManualServerReadinessLabel));
        OnPropertyChanged(nameof(ManualServerAccessibilityLabel));
    }

    partial void OnSelectedProviderChanged(ProviderProfile value)
    {
        IncomingHost = value.Imap.Host;
        IncomingPort = value.Imap.Port.ToString();
        IncomingSecurity = value.Imap.Security;
        OutgoingHost = value.Smtp.Host;
        OutgoingPort = value.Smtp.Port.ToString();
        OutgoingSecurity = value.Smtp.Security;
        SelectedAuthenticationKind = value.SupportedAuthentication[0];
        OnPropertyChanged(nameof(ProviderNotes));
        OnPropertyChanged(nameof(IsManualServerEntry));
        OnPropertyChanged(nameof(IsManualServerSettingsVisible));
        OnPropertyChanged(nameof(ProviderSelectionStatus));
        OnPropertyChanged(nameof(ProviderSummaryTitle));
        OnPropertyChanged(nameof(ProviderPathSummary));
        OnPropertyChanged(nameof(IsNativeOAuthProvider));
        OnPropertyChanged(nameof(IsSecretEntryVisible));
        OnPropertyChanged(nameof(ConnectAccountLabel));
        NotifyManualServerCardChanged();
        NotifyProviderRecoveryGuidanceChanged();
        NotifySetupGuideChanged();
        SyncSelectedProviderChoice(value.Id);
        RefreshProviderDiagnostics();
    }

    partial void OnSelectedProviderChoiceChanged(ProviderSetupChoiceViewModel? value)
    {
        if (isSyncingProviderChoice || value is null)
        {
            return;
        }

        var provider = ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, value.ProviderId, StringComparison.OrdinalIgnoreCase));
        if (provider is null)
        {
            return;
        }

        SelectedProvider = provider;
        if (value.IsManualSetup)
        {
            IsAdvancedServerSettingsOpen = true;
        }
    }

    partial void OnSelectedAuthenticationKindChanged(MailAuthenticationKind value)
    {
        OnPropertyChanged(nameof(SecretWatermark));
        OnPropertyChanged(nameof(AuthenticationChoiceLabel));
        OnPropertyChanged(nameof(CredentialHelpText));
        OnPropertyChanged(nameof(ProviderPathSummary));
        NotifyProviderRecoveryGuidanceChanged();
        NotifySetupGuideChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnEmailAddressChanged(string value)
    {
        SyncCredentialUserName(value);
        OnPropertyChanged(nameof(HasUsableEmailAddress));
        OnPropertyChanged(nameof(IsProviderSelectionVisible));
        OnPropertyChanged(nameof(IsProviderChoiceCardsVisible));
        OnPropertyChanged(nameof(IsCredentialEntryVisible));
        OnPropertyChanged(nameof(IsSecretEntryVisible));
        OnPropertyChanged(nameof(IsSetupRecommendationVisible));
        OnPropertyChanged(nameof(IsAuthenticationSummaryVisible));
        OnPropertyChanged(nameof(IsAuthenticationOptionsVisible));
        OnPropertyChanged(nameof(ProviderSupportSummary));
        OnPropertyChanged(nameof(ProviderSelectionStatus));
        OnPropertyChanged(nameof(ProviderSummaryTitle));
        OnPropertyChanged(nameof(ProviderPathSummary));
        NotifyProviderRecoveryGuidanceChanged();
        NotifySetupGuideChanged();

        if (string.IsNullOrWhiteSpace(value) || !value.Contains('@', StringComparison.Ordinal))
        {
            ProviderRecommendation = "Enter your email and Tapal will suggest the calmest setup path.";
            IsProviderDiagnosticsVisible = false;
            OnPropertyChanged(nameof(IsProviderDiagnosticsPromptVisible));
            OnPropertyChanged(nameof(IsProviderDiagnosticsPanelVisible));
            NotifySetupGuideChanged();
            RefreshProviderDiagnostics();
            return;
        }

        var discovery = ProviderProfileResolver.Discover(value);
        var setup = ProviderProfileResolver.Resolve(value);
        var provider = ResolveSetupProvider(discovery, setup);
        ProviderRecommendation = BuildProviderRecommendation(discovery, setup, provider);

        if (provider is not null && provider != SelectedProvider)
        {
            SelectedProvider = provider;
        }

        OnPropertyChanged(nameof(ProviderSelectionStatus));
        OnPropertyChanged(nameof(IsProviderDiagnosticsPromptVisible));
        OnPropertyChanged(nameof(IsProviderDiagnosticsPanelVisible));
        NotifySetupGuideChanged();

        RefreshProviderDiagnostics();
    }

    partial void OnIsAdvancedServerSettingsOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProviderSelectionVisible));
        OnPropertyChanged(nameof(IsProviderChoiceCardsVisible));
        OnPropertyChanged(nameof(IsCredentialEntryVisible));
        OnPropertyChanged(nameof(IsSecretEntryVisible));
        OnPropertyChanged(nameof(IsSetupRecommendationVisible));
        OnPropertyChanged(nameof(IsAuthenticationSummaryVisible));
        OnPropertyChanged(nameof(IsAuthenticationOptionsVisible));
        OnPropertyChanged(nameof(IsManualServerSettingsVisible));
        OnPropertyChanged(nameof(ProviderPathSummary));
        NotifyManualServerCardChanged();
        NotifyProviderRecoveryGuidanceChanged();
        NotifySetupGuideChanged();
    }

    partial void OnIsProviderDiagnosticsVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(IsProviderDiagnosticsPanelVisible));
        NotifySetupGuideChanged();
    }

    partial void OnIncomingHostChanged(string value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnIncomingPortChanged(string value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnIncomingSecurityChanged(MailTransportSecurity value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnOutgoingHostChanged(string value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnOutgoingPortChanged(string value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    partial void OnOutgoingSecurityChanged(MailTransportSecurity value)
    {
        NotifyManualServerCardChanged();
        RefreshProviderDiagnostics();
    }

    private void RefreshProviderDiagnostics()
    {
        var report = ProviderSetupDiagnostics.Analyze(
            CreateProviderDiagnosticsRequest());

        ApplyProviderDiagnosticsReport(report);
    }

    public ProviderDiagnosticsRequest CreateProviderDiagnosticsRequest() =>
        new(
            EmailAddress,
            SelectedProvider,
            new MailServerEndpoint(
                IncomingHost,
                TryParsePort(IncomingPort),
                IncomingSecurity),
            new MailServerEndpoint(
                OutgoingHost,
                TryParsePort(OutgoingPort),
                OutgoingSecurity),
            SelectedAuthenticationKind,
            CredentialUserName,
            Secret);

    public void ApplyProviderDiagnosticsReport(ProviderDiagnosticsReport report)
    {
        ProviderDiagnostics.Clear();
        foreach (var item in report.Items)
        {
            ProviderDiagnostics.Add(new ProviderDiagnosticItemViewModel(item));
        }

        ProviderDiagnosticsSummary = report.Summary;
    }

    partial void OnCredentialUserNameChanged(string value)
    {
        if (isSyncingCredentialUserName)
        {
            return;
        }

        credentialUserNameWasEdited = !string.IsNullOrWhiteSpace(value);
    }

    private static int TryParsePort(string value) =>
        int.TryParse(value, out var port) ? port : 0;

    private void NotifyProviderRecoveryGuidanceChanged()
    {
        OnPropertyChanged(nameof(IsProviderRecoveryGuidanceVisible));
        OnPropertyChanged(nameof(ProviderRecoveryTitle));
        OnPropertyChanged(nameof(ProviderRecoveryPrimaryText));
        OnPropertyChanged(nameof(ProviderRecoverySecondaryText));
    }

    private ProviderProfile? ResolveSetupProvider(
        ProviderDiscoveryResult discovery,
        ProviderSetupRecommendation setup)
    {
        var discoveryProvider = ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, discovery.Id, StringComparison.OrdinalIgnoreCase));
        if (discoveryProvider is not null)
        {
            return discoveryProvider;
        }

        if (setup.Profile is not null)
        {
            return ProviderOptions.FirstOrDefault(
                item => string.Equals(item.Id, setup.Profile.Id, StringComparison.OrdinalIgnoreCase));
        }

        return ProviderOptions.FirstOrDefault(
            item => string.Equals(item.Id, setup.Id, StringComparison.OrdinalIgnoreCase));
    }

    private void SyncSelectedProviderChoice(string providerId)
    {
        var choice = ProviderChoiceCards.FirstOrDefault(
            item => string.Equals(item.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));
        if (choice == SelectedProviderChoice)
        {
            return;
        }

        isSyncingProviderChoice = true;
        try
        {
            SelectedProviderChoice = choice;
        }
        finally
        {
            isSyncingProviderChoice = false;
        }
    }

    private static string BuildProviderRecommendation(
        ProviderDiscoveryResult discovery,
        ProviderSetupRecommendation setup,
        ProviderProfile? selectedProvider)
    {
        if (setup.RequiresManualServerEntry)
        {
            return "Other mail host: use the details from your mail provider. Tapal keeps advanced details closed so common accounts stay simple.";
        }

        return discovery.SetupFlow == AccountSetupFlow.OAuth
            ? $"{discovery.DisplayName}: secure provider sign-in is ready. {discovery.UserAction}"
            : $"{discovery.DisplayName}: {discovery.UserAction}";
    }

    private void SyncCredentialUserName(string value)
    {
        if (credentialUserNameWasEdited)
        {
            return;
        }

        try
        {
            isSyncingCredentialUserName = true;
            CredentialUserName = value;
        }
        finally
        {
            isSyncingCredentialUserName = false;
        }
    }
}

public sealed partial class MailClientSettingsViewModel : ViewModelBase
{
    [ObservableProperty]
    private int syncFrequencyMinutes = 15;

    [ObservableProperty]
    private int storageLimitGb = 20;

    [ObservableProperty]
    private bool downloadBodies = true;

    [ObservableProperty]
    private bool downloadAttachments;

    [ObservableProperty]
    private string signatureHtml = string.Empty;

    [ObservableProperty]
    private string aliases = string.Empty;
}

public sealed class ProviderCapabilityViewModel
{
    public ProviderCapabilityViewModel(ProviderCapabilityProfile profile)
    {
        Id = profile.Id;
        DisplayName = FriendlyDisplayName(profile);
        Kind = profile.Kind.ToString();
        Status = profile.Status;
        KindLabel = FriendlyKindLabel(profile);
        StatusLabel = FriendlyStatusLabel(profile.Status);
        SetupNotes = string.Join("  ", profile.SetupNotes.Select(FriendlySetupNote));
        Capabilities = CapabilityLabels(profile.Capabilities);
        CertificationGates = BuildCertificationGates(profile).ToArray();
        CertificationGateSummary =
            $"{CertificationGates.Count(gate => gate.IsReady)} ready, " +
            $"{CertificationGates.Count(gate => gate.IsPending)} pending, " +
            $"{CertificationGates.Count(gate => gate.IsBlocked)} blocked connection checks.";
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string Kind { get; }

    public string Status { get; }

    public string StatusLabel { get; }

    public string KindLabel { get; }

    public string Monogram => DisplayName[..1].ToUpperInvariant();

    public string SetupNotes { get; }

    public string Capabilities { get; }

    public IReadOnlyList<ProviderCertificationGateViewModel> CertificationGates { get; }

    public string CertificationGateSummary { get; }

    public string CertificationLabel => IsProductionCertified
        ? "Verified"
        : IsDisabled ? "Hidden" : "Preview";

    public string UserNextStep
    {
        get
        {
            if (IsProductionCertified)
            {
                return "Ready to connect and use for daily mail.";
            }

            if (IsDisabled)
            {
                return "This older connection method stays hidden for now.";
            }

            return SetupPathLabel == "Secure provider sign-in"
                ? "Start secure sign-in, then confirm the mailbox behaves correctly."
                : "Use the password and mail settings supplied by this service.";
        }
    }

    public bool CanStartSetup => !IsDisabled;

    public string SetupProviderId => Id switch
    {
        "gmail" => "gmail",
        "microsoft-graph" => "microsoft-graph",
        "godaddy-microsoft-365" => "microsoft-graph",
        "imap-smtp" => "custom-imap-smtp",
        _ => Id
    };

    public string SetupPathLabel
    {
        get
        {
            if (Status.Contains("native-backend", StringComparison.OrdinalIgnoreCase) ||
                Status.Contains("oauth-first", StringComparison.OrdinalIgnoreCase))
            {
                return "Secure provider sign-in";
            }

            if (Status.Contains("profile", StringComparison.OrdinalIgnoreCase) ||
                Status.Contains("hardened", StringComparison.OrdinalIgnoreCase))
            {
                return "Guided mail-host setup";
            }

            return IsDisabled ? "Hidden legacy setup" : "Mail service setup";
        }
    }

    public string CertificationGap
    {
        get
        {
            if (IsProductionCertified)
            {
                return "Verification is complete for sign-in, sync, send, folders, search, attachments, queued changes, and recovery.";
            }

            if (IsDisabled)
            {
                return "Not shown in normal setup until legacy mail retrieval, queued changes, and recovery are safe enough for daily use.";
            }

            if (SetupPathLabel == "Secure provider sign-in")
            {
                return "Still needs: browser sign-in, session refresh, disconnect/reconnect recovery, send/draft/move/search checks, rate-limit handling, and expired sign-in recovery.";
            }

            return "Still needs: live sign-in, secure connection proof, folder mapping, send recovery, app-password guidance, throttling behavior, and service-specific help.";
        }
    }

    public string RecoveryPath
    {
        get
        {
            if (IsDisabled)
            {
                return "Repair path: hidden from normal setup; use import/export only until legacy mail retrieval and recovery are verified.";
            }

            if (SetupPathLabel == "Secure provider sign-in")
            {
                return "Repair path: use guided account setup, then Settings > Accounts for reconnect, sign-in refresh, disconnect recovery, and account health review.";
            }

            return "Repair path: use Settings > Accounts, re-enter the app password or service password, run connection checks, verify folder mapping, and reconnect.";
        }
    }

    public string DetailAccessibilityLabel =>
        $"{DisplayName}. {SetupPathLabel}. {CertificationLabel}. {CertificationGateSummary} {CertificationGap} {RecoveryPath}";

    public string AccessibilityLabel => $"{DisplayName} mail service support";

    public string AccessibilityHelpText => $"{KindLabel}; {StatusLabel}; {Capabilities}; {SetupNotes}";

    public bool IsProductionCertified =>
        Status.Contains("certified", StringComparison.OrdinalIgnoreCase);

    public bool IsDisabled =>
        Status.Contains("disabled", StringComparison.OrdinalIgnoreCase);

    private static string CapabilityLabels(ProviderCapabilities capabilities)
    {
        var labels = new List<string>();
        if (capabilities.SupportsThreading)
        {
            labels.Add("conversation threads");
        }

        if (capabilities.SupportsLabels)
        {
            labels.Add("labels/categories");
        }

        if (capabilities.SupportsServerSearch)
        {
            labels.Add("mail-service search");
        }

        if (capabilities.SupportsIdle)
        {
            labels.Add("live updates");
        }

        if (capabilities.SupportsDrafts)
        {
            labels.Add("drafts");
        }

        if (capabilities.SupportsAttachments)
        {
            labels.Add("attachments");
        }

        if (capabilities.SupportsPermanentDelete)
        {
            labels.Add("permanent delete");
        }

        return labels.Count == 0 ? "limited" : string.Join(", ", labels);
    }

    private static IReadOnlyList<ProviderCertificationGateViewModel> BuildCertificationGates(ProviderCapabilityProfile profile)
    {
        var disabled = profile.Status.Contains("disabled", StringComparison.OrdinalIgnoreCase);
        var certified = profile.Status.Contains("certified", StringComparison.OrdinalIgnoreCase);
        var native = profile.Status.Contains("native-backend", StringComparison.OrdinalIgnoreCase) ||
                     profile.Status.Contains("oauth-first", StringComparison.OrdinalIgnoreCase);
        var guided = profile.Status.Contains("profile", StringComparison.OrdinalIgnoreCase) ||
                     profile.Status.Contains("hardened", StringComparison.OrdinalIgnoreCase);

        if (disabled)
        {
            return
            [
                Gate("Normal setup", "Blocked", "Hidden from normal setup until legacy retrieval, retention, queued changes, and recovery behavior are verified."),
                Gate("Import/sync", "Blocked", "Legacy retrieval exists only as a hidden path and must prove duplicate handling, leave-on-server behavior, and restart recovery."),
                Gate("Send and queued changes", "Blocked", "Legacy mail has no full remote-change model, so send, draft, move, delete, read-state, and retry behavior need a separate verified path."),
                Gate("User recovery", "Blocked", "Recovery must explain what POP can and cannot do before the path is offered to normal users.")
            ];
        }

        var authStatus = certified ? "Ready" : "Pending";
        var authDetail = native
            ? "Browser sign-in, session refresh, disconnect handling, and reconnect UI must pass real-account verification."
            : "Live credential or app-password sign-in, secure connection posture, service help, and sign-in error recovery must pass real-account verification.";

        var syncStatus = certified ? "Ready" : "Pending";
        var syncDetail = native
            ? "Mailbox sync, pagination, rate limits, and delta/retry behavior must be verified for this service."
            : guided
                ? "Folder discovery, message-state tracking, live updates or polling, rate limits, and partial-failure recovery must be verified."
                : "Mailbox sync behavior must be verified for this setup path.";

        return
        [
            Gate("Authentication", authStatus, authDetail),
            Gate("Mailbox sync", syncStatus, syncDetail),
            Gate(
                "Send and drafts",
                profile.Capabilities.SupportsDrafts ? authStatus : "Blocked",
                profile.Capabilities.SupportsDrafts
                    ? "Send, draft save, retry, cancellation, and service rejection recovery must pass end-to-end verification."
                    : "This setup path does not expose a safe send/draft workflow yet."),
            Gate(
                "Folders and labels",
                profile.Capabilities.SupportsLabels ? authStatus : guided ? "Pending" : "Blocked",
                profile.Capabilities.SupportsLabels
                    ? "Labels/categories and folder moves must round-trip without leaking service quirks into the UI."
                    : guided
                        ? "Folder mapping, archive/junk/trash detection, and move recovery must be verified through Tapal's shared organization model."
                        : "Remote organization is not available for this path yet."),
            Gate(
                "Search",
                profile.Capabilities.SupportsServerSearch ? authStatus : "Blocked",
                profile.Capabilities.SupportsServerSearch
                    ? "Mail-service search, local fallback, pagination, and service-specific query limits must be verified."
                    : "Remote search is unavailable, so production use needs clear local-search fallback messaging."),
            Gate(
                "Attachments",
                profile.Capabilities.SupportsAttachments ? authStatus : "Blocked",
                profile.Capabilities.SupportsAttachments
                    ? "Download, safe-open, save-all, blocked-file, and large-attachment behavior must pass service-specific tests."
                    : "Attachment handling is not ready for this setup path."),
            Gate(
                "Queued changes",
                certified ? "Ready" : "Pending",
                "Queued read, flag, move, delete, junk, label/category, send, and draft changes must survive throttling, disconnects, restart, and cancellation."),
            Gate(
                "Unsubscribe and recovery",
                certified ? "Ready" : "Pending",
                "List-Unsubscribe handling, sign-in expiry, rate limits, app-password changes, and user-facing recovery must be proven for this service.")
        ];
    }

    private static string FriendlyDisplayName(ProviderCapabilityProfile profile) =>
        profile.Id switch
        {
            "gmail" => "Gmail",
            "microsoft-graph" => "Outlook / Microsoft",
            "imap-smtp" => "Other mail host",
            "gmail-imap" => "Gmail manual setup",
            "outlook-imap" => "Outlook manual setup",
            "pop3" => "Legacy POP mail",
            _ => profile.DisplayName
        };

    private static string FriendlyKindLabel(ProviderCapabilityProfile profile) =>
        profile.Id switch
        {
            "gmail" => "Gmail service",
            "microsoft-graph" => "Outlook and Microsoft 365 service",
            "imap-smtp" => "Manual mail-host setup",
            "pop3" => "Legacy retrieval setup",
            _ when profile.Kind is MailProviderKind.ImapSmtp => "Manual mail-host setup",
            _ when profile.Kind is MailProviderKind.MicrosoftGraph => "Microsoft-hosted service",
            _ => "Mail service"
        };

    private static string FriendlyStatusLabel(string status)
    {
        if (status.Contains("certified", StringComparison.OrdinalIgnoreCase))
        {
            return "Ready";
        }

        if (status.Contains("disabled", StringComparison.OrdinalIgnoreCase))
        {
            return "Hidden";
        }

        if (status.Contains("native-backend", StringComparison.OrdinalIgnoreCase) ||
            status.Contains("oauth-first", StringComparison.OrdinalIgnoreCase))
        {
            return "Sign-in preview";
        }

        return "Setup preview";
    }

    private static string FriendlySetupNote(string note) =>
        note switch
        {
            "OAuth2 required" => "Secure browser sign-in required",
            "Native labels and threads" => "Keeps Gmail labels and conversations",
            "Rate limits surfaced with retry-after" => "Shows wait guidance when Gmail slows requests",
            "Outlook.com, Hotmail, M365, Exchange Online" => "Works toward Outlook.com, Hotmail, Microsoft 365, and Exchange Online",
            "Categories mapped to Tapal labels" => "Maps Microsoft categories to Tapal labels",
            "Custom IMAP/SMTP supported" => "Manual mail-host details supported",
            "POP3 import mode" => "Legacy POP retrieval remains hidden by default",
            "iCloud, Yahoo, Fastmail setup profiles" => "Includes common iCloud, Yahoo, and Fastmail setup profiles",
            "IMAP/SMTP with Apple app-specific password" => "Uses an Apple app-specific password",
            "IMAP/SMTP with app password or OAuth2 where available" => "Uses an app password or provider sign-in where available",
            "IMAP/SMTP with Fastmail app password" => "Uses a Fastmail app password",
            "Works through the generic provider engine" => "Uses the manual mail-host setup path",
            "IMAP/SMTP through secureserver.net" => "Uses GoDaddy mail-host settings",
            "Requires provider password or app password" => "Requires the service password or an app password",
            "SMTP sign-in may need to be enabled" => "Sending may need to be enabled in the service",
            "Use Microsoft Graph OAuth where available" => "Use Microsoft sign-in where available",
            "IMAP may be disabled by tenant policy" => "Your organization may block manual mail-host access",
            "Fallback path when Gmail API OAuth consent is not configured" => "Fallback when secure Gmail sign-in is not ready",
            "Native Gmail API is preferred" => "Secure Gmail sign-in is preferred",
            "Fallback path for Microsoft accounts" => "Fallback for Microsoft accounts",
            "Native Microsoft Graph is preferred" => "Microsoft sign-in is preferred",
            "POP support remains provider-engine work and is hidden from the current app UI" => "Legacy POP setup remains hidden until safe enough for daily use",
            _ => note
        };

    private static ProviderCertificationGateViewModel Gate(string area, string status, string detail) =>
        new(area, status, detail);
}

public sealed class ProviderCertificationGateViewModel
{
    public ProviderCertificationGateViewModel(string area, string status, string detail)
    {
        Area = area;
        Status = status;
        Detail = detail;
    }

    public string Area { get; }

    public string Status { get; }

    public string Detail { get; }

    public bool IsReady => string.Equals(Status, "Ready", StringComparison.OrdinalIgnoreCase);

    public bool IsPending => string.Equals(Status, "Pending", StringComparison.OrdinalIgnoreCase);

    public bool IsBlocked => string.Equals(Status, "Blocked", StringComparison.OrdinalIgnoreCase);

    public string AccessibilityLabel => $"{Area}. {Status}. {Detail}";
}

public sealed class ProductionReadinessItemViewModel
{
    public ProductionReadinessItemViewModel(
        string area,
        string status,
        string detail)
    {
        Area = area;
        Status = status;
        Detail = detail;
    }

    public string Area { get; }

    public string Status { get; }

    public string Detail { get; }
}

public sealed class ProviderDiagnosticItemViewModel
{
    public ProviderDiagnosticItemViewModel(ProviderDiagnosticItem item)
    {
        Area = item.Area;
        Severity = item.Severity.ToString();
        Detail = item.Detail;
    }

    public string Area { get; }

    public string Severity { get; }

    public string Detail { get; }
}

public sealed record ProviderSetupChoiceViewModel(
    string ProviderId,
    string Title,
    string Detail,
    string Badge,
    bool IsManualSetup = false)
{
    public string AccessibilityLabel => $"{Title}: {Detail}";
}

public sealed record OnboardingSetupGuideStepViewModel(
    string Number,
    string Label,
    string State,
    string Detail,
    bool IsCurrent,
    bool IsReady)
{
    public string AccessibilityLabel => $"{Number} {Label}: {State}. {Detail}";
}

public sealed class AuditLogEntryViewModel
{
    public AuditLogEntryViewModel(DateTimeOffset timestamp, string actor, string action, string target)
    {
        Timestamp = timestamp;
        Actor = actor;
        Action = action;
        Target = target;
        DisplayActor = BuildDisplayActor(actor, action, target);
        DisplayAction = BuildDisplayAction(action);
        DisplayTarget = BuildDisplayTarget(action, target);
    }

    public DateTimeOffset Timestamp { get; }

    public string TimeLabel => Timestamp.LocalDateTime.ToString("HH:mm:ss");

    public string Actor { get; }

    public string Action { get; }

    public string Target { get; }

    public string DisplayActor { get; }

    public string DisplayAction { get; }

    public string DisplayTarget { get; }

    public string AccessibilityLabel => $"{TimeLabel}. {DisplayActor}. {DisplayAction}. {DisplayTarget}";

    private static string BuildDisplayActor(string actor, string action, string target)
    {
        if (IsLoopbackHelperTarget(action, target) ||
            action.StartsWith("MCP ", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper";
        }

        if (actor.StartsWith("Agent:", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper";
        }

        if (string.Equals(actor, "TAPAL", StringComparison.OrdinalIgnoreCase))
        {
            return "Tapal";
        }

        if (string.Equals(actor, "AI", StringComparison.OrdinalIgnoreCase))
        {
            return "Assistant";
        }

        return actor;
    }

    private static string BuildDisplayAction(string action)
    {
        if (string.Equals(action, "Store initialized", StringComparison.OrdinalIgnoreCase))
        {
            return "Local mailbox opened";
        }

        if (string.Equals(action, "MCP loopback started", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper access started";
        }

        if (string.Equals(action, "MCP loopback stopped", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper access stopped";
        }

        if (string.Equals(action, "MCP loopback failed", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper access failed";
        }

        if (string.Equals(action, "MCP one-time token cleared", StringComparison.OrdinalIgnoreCase))
        {
            return "One-time helper pass cleared";
        }

        if (string.Equals(action, "MCP client created", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper access created";
        }

        if (string.Equals(action, "MCP client revoked", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper access revoked";
        }

        if (string.Equals(action, "MCP app configs previewed", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper app setup previewed";
        }

        if (string.Equals(action, "MCP app configs installed", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper app setup installed";
        }

        if (string.Equals(action, "MCP app config rollback", StringComparison.OrdinalIgnoreCase))
        {
            return "Helper app setup rolled back";
        }

        if (action.StartsWith("MCP ", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("Helper ", action.AsSpan(4));
        }

        if (action.StartsWith("AI ", StringComparison.OrdinalIgnoreCase))
        {
            return string.Concat("Assistant ", action.AsSpan(3));
        }

        return action;
    }

    private static string BuildDisplayTarget(string action, string target)
    {
        if (string.Equals(action, "Store initialized", StringComparison.OrdinalIgnoreCase) ||
            target.Contains("SQLite", StringComparison.OrdinalIgnoreCase))
        {
            return "Local mail index ready";
        }

        if (IsLoopbackHelperTarget(action, target))
        {
            if (action.Contains("failed", StringComparison.OrdinalIgnoreCase))
            {
                return "Local helper connection could not start";
            }

            if (action.Contains("stopped", StringComparison.OrdinalIgnoreCase))
            {
                return "Local helper connection stopped";
            }

            return "Local helper connection ready";
        }

        return target;
    }

    private static bool IsLoopbackHelperTarget(string action, string target) =>
        action.Contains("MCP loopback", StringComparison.OrdinalIgnoreCase) ||
        target.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
        target.Contains("localhost", StringComparison.OrdinalIgnoreCase) ||
        target.Contains("/mcp", StringComparison.OrdinalIgnoreCase);
}

public sealed class PackageTargetViewModel
{
    public PackageTargetViewModel(PackageTarget target)
    {
        Id = target.Id;
        Platform = target.Platform.ToString();
        RuntimeIdentifier = target.RuntimeIdentifier;
        ArtifactKind = target.ArtifactKind;
        Signing = target.RequiresSigning ? "Signing required" : "Signing not required";
        Notarization = target.RequiresNotarization ? "Notarization required" : "Notarization not required";
        Credentials = target.SigningEnvironmentVariables.Count == 0
            ? "No release secrets needed"
            : string.Join(", ", target.SigningEnvironmentVariables);
    }

    public string Id { get; }

    public string Platform { get; }

    public string RuntimeIdentifier { get; }

    public string ArtifactKind { get; }

    public string Signing { get; }

    public string Notarization { get; }

    public string Credentials { get; }
}

public sealed class PerformanceBudgetViewModel
{
    public PerformanceBudgetViewModel(PerformanceBudget budget)
    {
        Metric = budget.Metric;
        Target = budget.Target;
        Measurement = budget.Measurement;
        Limit = budget switch
        {
            { MaxMilliseconds: not null } => $"<= {budget.MaxMilliseconds} ms",
            { MaxMegabytes: not null } => $"<= {budget.MaxMegabytes} MB",
            { MinimumItemsPerMinute: not null } => $">= {budget.MinimumItemsPerMinute} items/min",
            _ => "Tracked"
        };
    }

    public string Metric { get; }

    public string Target { get; }

    public string Limit { get; }

    public string Measurement { get; }
}

public sealed class SecurityReviewItemViewModel
{
    public SecurityReviewItemViewModel(SecurityReviewItem item)
    {
        Area = item.Area;
        Control = item.Control;
        Evidence = item.Evidence;
    }

    public string Area { get; }

    public string Control { get; }

    public string Evidence { get; }
}

public sealed record UndoMove(string MessageId, string PreviousFolderId, string ActionLabel);

public sealed partial class McpClientViewModel : ViewModelBase
{
    public McpClientViewModel(
        AgentClient client,
        string tokenPreview,
        string oneTimeToken)
    {
        Id = client.Id;
        DisplayName = client.DisplayName;
        TokenPreview = tokenPreview;
        this.oneTimeToken = oneTimeToken;
        PolicyLabel = McpClientPolicies.Describe(client.Policy);
        ScopeSummary = string.Join(", ", client.Policy.Permissions.OrderBy(permission => permission).Select(PermissionLabel));
        RateLimitLabel = $"{client.Policy.RequestsPerMinute} requests/min";
        TokenLabel = tokenPreview == "stored" ? "Token stored as hash only" : $"Token {tokenPreview}";
        CreatedLabel = client.CreatedAt.LocalDateTime.ToString("MMM d, HH:mm");
        LastSeenLabel = client.LastSeenAt?.LocalDateTime.ToString("MMM d, HH:mm") ?? "Never";
        isRevoked = client.RevokedAt is not null;
    }

    public string Id { get; }

    public string DisplayName { get; }

    public string TokenPreview { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOneTimeToken))]
    private string oneTimeToken;

    public string PolicyLabel { get; }

    public string ScopeSummary { get; }

    public string RateLimitLabel { get; }

    public string TokenLabel { get; }

    public string CreatedLabel { get; }

    public string LastSeenLabel { get; }

    public string StatusLabel => IsRevoked ? "Revoked" : "Active";

    public bool HasOneTimeToken => !string.IsNullOrWhiteSpace(OneTimeToken);

    [ObservableProperty]
    private bool isRevoked;

    partial void OnIsRevokedChanged(bool value) => OnPropertyChanged(nameof(StatusLabel));

    public void MarkRevoked() => IsRevoked = true;

    public void ClearOneTimeToken() => OneTimeToken = string.Empty;

    private static string PermissionLabel(AgentPermission permission) =>
        permission switch
        {
            AgentPermission.ReadMail => "mail read",
            AgentPermission.DraftMail => "draft",
            AgentPermission.SendMail => "send",
            AgentPermission.ModifyMail => "mail modify",
            AgentPermission.DeleteMail => "delete",
            AgentPermission.ReadCalendar => "calendar read",
            AgentPermission.ModifyCalendar => "calendar modify",
            AgentPermission.ReadContacts => "contacts read",
            AgentPermission.UseAi => "local AI",
            _ => permission.ToString()
        };
}

public sealed record McpPolicyOptionViewModel(
    McpClientPolicyPreset Preset,
    string Name,
    string Description)
{
    public string AccessibilityName => $"{Name}. {Description}";

    public override string ToString() => Name;
}

public sealed record CommandPaletteItemViewModel(
    string ActionKey,
    string Title,
    string Detail,
    string Shortcut);

public sealed record ShortcutItemViewModel(
    string Title,
    string Detail,
    string Shortcut)
{
    public string AccessibilityLabel => $"{Title}. Shortcut {Shortcut}. {Detail}";
}

public sealed record ShortcutGroupViewModel(
    string Name,
    IReadOnlyList<ShortcutItemViewModel> Items)
{
    public string AccessibilityLabel => $"{Name} shortcuts, {Items.Count} items.";
}

public sealed record McpConfigTargetViewModel(
    McpConfigTarget Target,
    string Name,
    string Description,
    string InstallPath,
    bool IsAutomatic);

public sealed partial class McpConnectionTargetViewModel : ViewModelBase
{
    public McpConnectionTargetViewModel(McpConfigTargetProfile profile)
    {
        Target = profile.Target;
        Name = profile.DisplayName;
        Description = profile.Description;
        InstallPath = profile.ConfigPath;
        IsAutomatic = profile.IsAutomatic;
        RestartHint = profile.RestartHint;
        Status = profile.IsAutomatic ? "Ready to configure" : "Bridge required";
    }

    public McpConfigTarget Target { get; }

    public string Name { get; }

    public string Description { get; }

    public string InstallPath { get; }

    public bool IsAutomatic { get; }

    public string RestartHint { get; }

    public string CapabilityLabel => IsAutomatic ? "Automatic" : "Needs bridge";

    [ObservableProperty]
    private string status;

    public void Apply(McpConfigDryRunResult result)
    {
        Status = result.CanInstall
            ? $"Preview ready: {result.Operations.Count} file change(s). {result.Detail}"
            : result.Detail;
    }

    public void Apply(McpConfigInstallResult result)
    {
        Status = result.IsInstalled
            ? $"Configured. {result.Detail}"
            : result.Detail;
    }

    public void MarkRollback()
    {
        Status = IsAutomatic
            ? "Rolled back last install. Preview changes before configuring again."
            : "Bridge required";
    }
}
