using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media.Imaging;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.App.Localization;
using Tapal.Core.Contracts;
using Tapal.Core.Calendar;
using Tapal.Core.Domain;
using Tapal.Core.Security;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;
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

public sealed class LocalTaskItemViewModel : ViewModelBase
{
    private TapalShellLocalizationState? priorityLocalization;
    public LocalTaskItemViewModel(LocalTaskItem item) : this(item, null) { }
    public LocalTaskItemViewModel(LocalTaskItem item, TapalShellLocalizationState? localization)
    {
        Item = item;
        priorityLocalization = localization;
    }

    public bool HasPriority => Item.Priority != LocalTaskPriority.None;
    public string PriorityLabel => priorityLocalization?[TapalLocalizationResources.TaskPriorityLabelKey(Item.Priority)].Text ??
        TapalLocalizationResources.OriginalTaskPriorityLabel(Item.Priority);
    public string PriorityAccessibilityLabel => priorityLocalization?.Format("tasks.priority.accessibility", [PriorityLabel]).Text ??
        TapalLocalizationResources.OriginalTaskPriorityAccessibility(Item.Priority);
    internal void RefreshPriorityLocalization(TapalShellLocalizationState localization, Func<bool> stillOwns)
    {
        if (!stillOwns()) return;
        priorityLocalization = localization;
        OnPropertyChanged(nameof(PriorityLabel));
        if (stillOwns()) OnPropertyChanged(nameof(PriorityAccessibilityLabel));
        if (stillOwns()) OnPropertyChanged(nameof(AccessibilityLabel));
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
                ? $"Reminder scheduled with the operating system for {Item.NativeReminderScheduledForUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}"
                : $"Reminder {Item.ReminderAtUtc.Value.ToLocalTime():MMM d, yyyy HH:mm}";

    public bool HasSourceMessage => !string.IsNullOrWhiteSpace(Item.SourceMessageId);

    public string SourceLabel => HasSourceMessage
        ? $"From mail: {Item.SourceMessageSubject ?? "Untitled message"}"
        : "No source message";

    public string SourceDetail => !HasSourceMessage
        ? "This task was created directly in Tapal."
        : LocalTaskSourceIdentity.TryGetPersistedClaim(Item, out _)
            ? $"{Item.SourceSender ?? "Unknown sender"} · Return verifies the original local message before opening it."
            : $"{Item.SourceSender ?? "Unknown sender"} · this older source link has no verified local identity.";

    public string WritebackLabel => Item.WritebackReviewState switch
    {
        TaskWritebackReviewState.ReviewRequested => "Provider writeback review requested",
        TaskWritebackReviewState.Rejected => "Provider writeback declined",
        TaskWritebackReviewState.Applied => "Provider writeback applied",
        TaskWritebackReviewState.Failed => "Provider writeback needs attention",
        _ => "Local only"
    };

    public string AccessibilityLabel =>
        $"{Title}. {StatusLabel}. {PriorityAccessibilityLabel}. {DueLabel}. {ReminderLabel}. {SourceLabel}. {WritebackLabel}.";

    public string AccessibilityHelpText =>
        "Select this task to edit its local title, notes, status, priority, due date, reminder, source-message return, or provider writeback review state.";
}

public sealed record LocalTaskStatusOptionViewModel(LocalTaskStatus Status, string Label);
public sealed record LocalTaskPriorityOptionViewModel(LocalTaskPriority? Priority, string Label);

public sealed class AttachmentMemoryItemViewModel : ViewModelBase, IDisposable
{
    public AttachmentMemoryItemViewModel(
        AttachmentMemoryItem item,
        Func<AttachmentViewModel, Task> saveAsync,
        Func<AttachmentViewModel, Task> previewAsync,
        Func<AttachmentViewModel, Task> openAsync,
        Func<AttachmentViewModel, Task> recoverAsync,
        Func<AttachmentMemoryItemViewModel, Task> openSourceAsync,
        Func<AttachmentMemoryItemViewModel, Task> useInComposerAsync,
        Func<AttachmentMemoryItemViewModel, bool>? canAct = null,
        Func<AttachmentMemoryItemViewModel, bool>? canOpenSource = null)
    {
        Item = item;
        sourceLease = canOpenSource ?? (candidate => canAct?.Invoke(candidate) ?? true);
        AttachmentActions = new AttachmentViewModel(
            item.Attachment,
            saveAsync,
            previewAsync,
            openAsync,
            recoverAsync,
            () => canAct?.Invoke(this) ?? true,
            requiresFullAccountRecoveryConfirmation: true);
        OpenSourceCommand = new AsyncRelayCommand(
            () => openSourceAsync(this), () => CanOpenSource);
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

    private readonly Func<AttachmentMemoryItemViewModel, bool> sourceLease;
    // All row actions share one latest-intent witness because their feedback
    // and global headline are shared, even when their durable effects differ.
    private long rowActionIntent;

    private long ReserveRowAction() => Interlocked.Increment(ref rowActionIntent);
    private bool OwnsRowAction(long intent) => intent == Volatile.Read(ref rowActionIntent);

    internal long ReserveSaveAction() => ReserveRowAction();
    internal bool OwnsSaveAction(long intent) => OwnsRowAction(intent);
    internal long ReservePreviewAction() => ReserveRowAction();
    internal bool OwnsPreviewAction(long intent) => OwnsRowAction(intent);
    internal long ReserveOpenAction() => ReserveRowAction();
    internal bool OwnsOpenAction(long intent) => OwnsRowAction(intent);
    internal long ReserveRecoverAction() => ReserveRowAction();
    internal bool OwnsRecoverAction(long intent) => OwnsRowAction(intent);
    internal long ReserveComposerAction() => ReserveRowAction();
    internal bool OwnsComposerAction(long intent) => OwnsRowAction(intent);
    internal long ReserveSourceAction() => ReserveRowAction();
    internal bool OwnsSourceAction(long intent) => OwnsRowAction(intent);

    public void Dispose()
    {
        _ = ReserveRowAction();
        AttachmentActions.Dispose();
    }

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

    public string DateLabel => Item.HasKnownMessageDate
        ? Item.MessageDate.ToLocalTime().ToString("MMM d, yyyy HH:mm", CultureInfo.CurrentCulture)
        : "Unknown date";

    public string DuplicateLabel => Item.MatchingContentCount > 1
        ? $"Same file content appears in {Item.MatchingContentCount.ToString(CultureInfo.InvariantCulture)} messages"
        : "One local copy";

    public string AvailabilityLabel => Item.IsAvailableLocally
        ? "Available on this device"
        : "Content needs recovery";

    public string AccountStateLabel => Item.IsAccountEnabled ? "Enabled account · local metadata" : "Retained local archive";

    public bool CanAct => AttachmentActions.HasActionLease;

    public bool CanOpenSource => sourceLease(this);

    public bool CanUseInComposer =>
        CanAct && Item.IsAvailableLocally && !AttachmentActions.IsBlocked;

    internal void NotifyActionEligibilityChanged() => NotifyActionEligibilityChanged(null);

    internal void NotifyActionEligibilityChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanAct));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanOpenSource));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanUseInComposer));
        if (continuation?.Invoke() == false) return;
        OpenSourceCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        UseInComposerCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        AttachmentActions.NotifyActionEligibilityChanged(continuation);
    }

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
    private readonly Func<TapalShellLocalizationState>? currentLocalization;
    public MailRuleViewModel(MailRuleDefinition rule, Func<TapalShellLocalizationState>? currentLocalization = null)
    {
        Rule = rule; this.currentLocalization = currentLocalization;
    }
    private string FutureText(string key) => TapalLocalizationResources.FutureRuleText(currentLocalization?.Invoke(), key);
    private bool IsFutureIntent => Rule.MatchField == MailRuleMatchField.ExactFutureListId;

    public MailRuleDefinition Rule { get; }

    public string Id => Rule.Id;

    public string Name => Rule.Name;

    public int Order => Rule.Order;

    public string OrderLabel => $"#{Rule.Order}";

    public string ConditionLabel => IsFutureIntent
        ? FutureText("mail.rules.future.condition") + ": " + (Rule.FutureListRoutingScope?.ObservedListId ?? FutureText("mail.rules.future.scope-unavailable"))
        : $"{Rule.MatchField} contains '{Rule.Pattern}'";

    public string ScopeLabel => IsFutureIntent
        ? Rule.FutureListRoutingScope is { } scope
            ? scope.AccountId + " · " + scope.SourceFolderProviderPath + " → " + scope.DestinationFolderProviderPath
            : FutureText("mail.rules.future.scope-unavailable")
        : Rule.MatchAccountId is null
        ? "All visible accounts; local Preview/Apply"
        : Rule.MatchFolderIds is { } folders
            ? Rule.Id.StartsWith("thunderbird-rule-", StringComparison.Ordinal) &&
              Rule.ThunderbirdImportRunFingerprint is null
                ? "Historical Thunderbird folder scope needs review before Preview/Apply"
                : $"Source account, fixed {folders.Count} imported folder(s)" +
                  (Rule.ThunderbirdImportRunFingerprint is null ? string.Empty : ", bound to import generation") +
                  "; new folders excluded; local Preview/Apply"
            : "Source account only; local Preview/Apply";

    public string ActionLabel => IsFutureIntent ? FutureText("mail.rules.future.action") : Rule.ActionKind switch
    {
        MailRuleActionKind.MarkRead => "Mark read",
        MailRuleActionKind.Flag => "Flag",
        MailRuleActionKind.MoveToFolder => $"Move to {Rule.TargetName ?? "missing folder"}",
        MailRuleActionKind.ApplyLabel => $"Apply {Rule.TargetName ?? "missing label"}",
        _ => Rule.ActionKind.ToString()
    };

    public string StopLabel => IsFutureIntent ? FutureText("mail.rules.future.no-existing-effects") : Rule.StopProcessing ? "Stops next rules" : "Continues";

    public string EnabledLabel => IsFutureIntent ? FutureText("mail.rules.future.saved-intent") : Rule.IsEnabled ? "Enabled" : "Disabled";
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
        string nextStep,
        string sourceSelectionContext)
    {
        Severity = severity;
        Source = source;
        Title = title;
        Detail = detail;
        NextStep = nextStep;
        SourceSelectionContext = sourceSelectionContext;
    }

    public string Severity { get; }

    public string Source { get; }

    public string Title { get; }

    public string Detail { get; }

    public string NextStep { get; }

    public string SourceSelectionContext { get; }

    public string AccessibilityLabel =>
        $"{SourceSelectionContext} {Severity}. {Title}. {Source}. {Detail} {NextStep}";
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

public enum LoadingStateTransitionKind
{
    HeldBeforeCommit,
    CommittedCurrent,
    CommittedSuperseded,
    CommittedViewUnconfirmed
}

/// <summary>
/// A callback may fail after storage changed. Keep that result distinct from
/// a refused transition so producers never report a completed read as failed.
/// </summary>
public readonly record struct LoadingStateTransitionReceipt(
    LoadingStateTransitionKind Kind, Exception? NotificationFailure = null)
{
    public bool StorageCommitted => Kind != LoadingStateTransitionKind.HeldBeforeCommit;
    public bool ViewConfirmed => Kind == LoadingStateTransitionKind.CommittedCurrent &&
        NotificationFailure is null;
    public bool IsConfirmed => ViewConfirmed;
}

public sealed partial class LoadingStateViewModel : ViewModelBase
{
    // This ephemeral witness names the existing transition counter, including
    // equal intents; it is not another persistent presentation owner.
    internal readonly record struct TransitionWitness(LoadingStateViewModel? Owner, long Intent);

    internal TransitionWitness CaptureTransitionWitness() =>
        new(this, Volatile.Read(ref transitionIntent));

    internal bool OwnsTransitionWitness(TransitionWitness witness) =>
        ReferenceEquals(witness.Owner, this) && witness.Intent == Volatile.Read(ref transitionIntent);

    private sealed record Presentation(LoadingStateKind State, string Detail);

    private sealed class PendingNotifications(Presentation snapshot, int remaining)
    {
        internal Presentation Snapshot { get; } = snapshot;
        internal int Remaining = remaining;
        internal bool IsDraining;
        internal Func<bool>? ReentrantRecoveryOwner;
        internal bool ReentrantRecoveryAttempted;
    }

    private const int StateBit = 1 << 0;
    private const int DetailBit = 1 << 1;
    private const int LoadingBit = 1 << 2;
    private const int EmptyBit = 1 << 3;
    private const int ErrorBit = 1 << 4;
    private const int ReadyBit = 1 << 5;
    private static readonly string[] NotificationNames =
    [
        nameof(IsLoading), nameof(IsEmpty), nameof(IsError), nameof(IsReady),
        nameof(State), nameof(Detail)
    ];
    private static readonly int[] NotificationBits =
    [LoadingBit, EmptyBit, ErrorBit, ReadyBit, StateBit, DetailBit];

    private readonly object presentationGate = new();
    private Presentation presentation;
    private PendingNotifications? pendingNotifications;
    private long transitionIntent;
    internal Func<bool>? NotificationContinuation { get; private set; }

    public LoadingStateViewModel(LoadingStateKind state, string title, string detail)
    {
        presentation = new(state, detail);
        this.title = title;
    }

    [ObservableProperty]
    private string title;

    public LoadingStateKind State
    {
        get => Volatile.Read(ref presentation).State;
        set => ThrowLegacyFailure(TryUpdate(current => current with { State = value },
            static () => true));
    }

    public string Detail
    {
        get => Volatile.Read(ref presentation).Detail;
        set => ThrowLegacyFailure(TryUpdate(current => current with { Detail = value },
            static () => true));
    }

    public bool IsLoading => Volatile.Read(ref presentation).State == LoadingStateKind.Loading;
    public bool IsEmpty => Volatile.Read(ref presentation).State == LoadingStateKind.Empty;
    public bool IsError => Volatile.Read(ref presentation).State == LoadingStateKind.Error;
    public bool IsReady => Volatile.Read(ref presentation).State == LoadingStateKind.Ready;

    public LoadingStateTransitionReceipt TrySetOwned(
        LoadingStateKind state, string detail, Func<bool> owns) =>
        TryUpdate(_ => new(state, detail), owns);

    internal LoadingStateTransitionReceipt TrySetOwned(
        LoadingStateKind state, string detail, Func<bool> owns,
        TransitionWitness expected, out TransitionWitness? admitted,
        Action<Exception>? retainFailure = null) =>
        TryUpdate(_ => new(state, detail), owns, retainFailure,
            expected, out admitted, commitErrorOnChangingFailure: false);

    public LoadingStateTransitionReceipt TrySetLoadingOwned(string detail, Func<bool> owns) =>
        TrySetOwned(LoadingStateKind.Loading, detail, owns);

    internal LoadingStateTransitionReceipt TrySetLoadingOwned(
        string detail, Func<bool> owns, Action<Exception>? retainFailure) =>
        TryUpdate(_ => new(LoadingStateKind.Loading, detail), owns, retainFailure);

    public LoadingStateTransitionReceipt TrySetReadyOwned(string detail, Func<bool> owns) =>
        TrySetOwned(LoadingStateKind.Ready, detail, owns);

    internal LoadingStateTransitionReceipt TrySetReadyOwned(
        string detail, Func<bool> owns, Action<Exception>? retainFailure) =>
        TryUpdate(_ => new(LoadingStateKind.Ready, detail), owns, retainFailure);

    public LoadingStateTransitionReceipt TrySetEmptyOwned(string detail, Func<bool> owns) =>
        TrySetOwned(LoadingStateKind.Empty, detail, owns);

    public LoadingStateTransitionReceipt TrySetErrorOwned(string detail, Func<bool> owns) =>
        TrySetOwned(LoadingStateKind.Error, detail, owns);

    internal LoadingStateTransitionReceipt TrySetErrorOwned(
        string detail, Func<bool> owns, Action<Exception>? retainFailure) =>
        TryUpdate(_ => new(LoadingStateKind.Error, detail), owns, retainFailure);

    internal LoadingStateTransitionReceipt TrySetReadyOwned(
        string detail, Func<bool> owns, TransitionWitness expected,
        out TransitionWitness? admitted, Action<Exception>? retainFailure) =>
        TryUpdate(_ => new(LoadingStateKind.Ready, detail), owns, retainFailure,
            expected, out admitted, commitErrorOnChangingFailure: false);

    internal LoadingStateTransitionReceipt TrySetErrorAfterFailureOwned(
        string detail, Func<bool> owns, TransitionWitness expected,
        out TransitionWitness? admitted, Action<Exception>? retainFailure) =>
        TryUpdate(_ => new(LoadingStateKind.Error, detail), owns, retainFailure,
            expected, out admitted, commitErrorOnChangingFailure: true);

    public void SetLoading(string detail) =>
        ThrowLegacyFailure(TrySetLoadingOwned(detail, static () => true));

    public void SetReady(string detail) =>
        ThrowLegacyFailure(TrySetReadyOwned(detail, static () => true));

    public void SetEmpty(string detail) =>
        ThrowLegacyFailure(TrySetEmptyOwned(detail, static () => true));

    public void SetError(string detail) =>
        ThrowLegacyFailure(TrySetErrorOwned(detail, static () => true));

    private static void ThrowLegacyFailure(LoadingStateTransitionReceipt receipt)
    {
        if (receipt.NotificationFailure is { } failure)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private LoadingStateTransitionReceipt TryUpdate(
        Func<Presentation, Presentation> select, Func<bool> owns) =>
        TryUpdate(select, owns, null);

    // The reached owned Files caller retains an observed error before an
    // equal nested transition's recovery can report a later callback error.
    // The recorder conveys diagnostics only; it cannot change ownership.
    private static void RetainLoadingFailure(Action<Exception>? retainFailure, Exception error)
    {
        if (retainFailure is null) return;
        try { retainFailure(error); }
        catch (Exception) { }
    }

    private LoadingStateTransitionReceipt TryUpdate(
        Func<Presentation, Presentation> select, Func<bool> owns,
        Action<Exception>? retainFailure) =>
        TryUpdate(select, owns, retainFailure, null, out _, commitErrorOnChangingFailure: false);

    private LoadingStateTransitionReceipt TryUpdate(
        Func<Presentation, Presentation> select, Func<bool> owns,
        Action<Exception>? retainFailure, TransitionWitness? expected,
        out TransitionWitness? admitted, bool commitErrorOnChangingFailure)
    {
        admitted = null;
        ArgumentNullException.ThrowIfNull(select);
        ArgumentNullException.ThrowIfNull(owns);
        if (!owns()) return new(LoadingStateTransitionKind.HeldBeforeCommit);
        // Even an equal intent supersedes an older callback-paused setter.
        long intent;
        if (expected is { } original)
        {
            if (!ReferenceEquals(original.Owner, this))
                return new(LoadingStateTransitionKind.HeldBeforeCommit);
            intent = unchecked(original.Intent + 1);
            if (Interlocked.CompareExchange(ref transitionIntent, intent, original.Intent) != original.Intent)
                return new(LoadingStateTransitionKind.HeldBeforeCommit);
            // Expose this genuine admission before select or observers can fail.
            admitted = new TransitionWitness(this, intent);
        }
        else
            intent = Interlocked.Increment(ref transitionIntent);
        bool Current() => intent == Volatile.Read(ref transitionIntent) && owns();
        if (!Current()) return new(LoadingStateTransitionKind.HeldBeforeCommit);
        var prior = Volatile.Read(ref presentation);
        var next = select(prior);
        var stateChanged = prior.State != next.State;
        var detailChanged = !string.Equals(prior.Detail, next.Detail, StringComparison.Ordinal);
        Exception? changingFailure = null;
        if (stateChanged || detailChanged)
        {
            try
            {
                if (stateChanged)
                {
                    OnPropertyChanging(nameof(State));
                    if (!Current() || !ReferenceEquals(Volatile.Read(ref presentation), prior))
                        return new(LoadingStateTransitionKind.HeldBeforeCommit);
                }
                if (detailChanged)
                {
                    OnPropertyChanging(nameof(Detail));
                    if (!Current() || !ReferenceEquals(Volatile.Read(ref presentation), prior))
                        return new(LoadingStateTransitionKind.HeldBeforeCommit);
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                RetainLoadingFailure(retainFailure, error);
                if (!commitErrorOnChangingFailure)
                    return new(LoadingStateTransitionKind.HeldBeforeCommit, error);
                // Failure-only Error may replace stale Ready storage, but the
                // failed observer can never certify a confirmed visual state.
                changingFailure = error;
            }
            catch (Exception error) when (retainFailure is not null)
            {
                RetainLoadingFailure(retainFailure, error);
                throw;
            }
            lock (presentationGate)
            {
                if (!Current() || !ReferenceEquals(Volatile.Read(ref presentation), prior))
                    return new(LoadingStateTransitionKind.HeldBeforeCommit, changingFailure);
                var bits = (stateChanged ?
                        StateBit | LoadingBit | EmptyBit | ErrorBit | ReadyBit : 0) |
                    (detailChanged ? DetailBit : 0);
                if (pendingNotifications is { } pending &&
                    ReferenceEquals(pending.Snapshot, prior))
                    bits |= pending.Remaining;
                pendingNotifications = new PendingNotifications(next, bits);
                Volatile.Write(ref presentation, next);
            }
        }
        else
            next = prior;

        var failure = DrainCurrentNotifications(next, Current, retainFailure);
        if (changingFailure is not null)
            return new(LoadingStateTransitionKind.CommittedViewUnconfirmed, changingFailure);
        if (failure is not null)
            return new(LoadingStateTransitionKind.CommittedViewUnconfirmed, failure);
        if (!ReferenceEquals(Volatile.Read(ref presentation), next) || !Current())
            return new(LoadingStateTransitionKind.CommittedSuperseded);
        return pendingNotifications is null
            ? new(LoadingStateTransitionKind.CommittedCurrent)
            : new(LoadingStateTransitionKind.CommittedViewUnconfirmed);
    }

    private Exception? DrainCurrentNotifications(Presentation expected, Func<bool> owns,
        Action<Exception>? retainFailure)
    {
        if (!ReferenceEquals(Volatile.Read(ref presentation), expected)) return null;
        var pending = pendingNotifications;
        if (pending is null || !ReferenceEquals(pending.Snapshot, expected)) return null;
        if (pending.IsDraining)
        {
            pending.ReentrantRecoveryOwner = owns;
            return null;
        }
        pending.IsDraining = true;
        try
        {
            for (var index = 0; index < NotificationNames.Length; index++)
            {
                if (!ReferenceEquals(Volatile.Read(ref presentation), expected) ||
                    !ReferenceEquals(pendingNotifications, pending)) return null;
                var bit = NotificationBits[index];
                if ((pending.Remaining & bit) == 0) continue;
                if (!owns()) return null;
                var previousContinuation = NotificationContinuation;
                NotificationContinuation = owns;
                try { OnPropertyChanged(NotificationNames[index]); }
                finally { NotificationContinuation = previousContinuation; }
                if (!owns()) return null;
                if (!ReferenceEquals(Volatile.Read(ref presentation), expected) ||
                    !ReferenceEquals(pendingNotifications, pending)) return null;
                pending.Remaining &= ~bit;
            }
            if (ReferenceEquals(pendingNotifications, pending))
                pendingNotifications = null;
            return null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            RetainLoadingFailure(retainFailure, error);
            var recovery = pending.ReentrantRecoveryOwner;
            pending.ReentrantRecoveryOwner = null;
            pending.IsDraining = false;
            if (!pending.ReentrantRecoveryAttempted && recovery is not null &&
                ReferenceEquals(Volatile.Read(ref presentation), expected) &&
                ReferenceEquals(pendingNotifications, pending))
            {
                pending.ReentrantRecoveryAttempted = true;
                _ = DrainCurrentNotifications(expected, recovery, retainFailure);
            }
            return error;
        }
        catch (Exception error) when (retainFailure is not null)
        {
            // An excluded callback failure must also be observed before the
            // existing finally attempts a queued equal-intent successor.
            RetainLoadingFailure(retainFailure, error);
            throw;
        }
        finally
        {
            pending.IsDraining = false;
            // An equal nested transition may own the same snapshot with a newer
            // intent. Its queued tail must use that newer continuation after the
            // old draining turn retires, rather than inherit the retired owner.
            var successor = pending.ReentrantRecoveryOwner;
            pending.ReentrantRecoveryOwner = null;
            if (!pending.ReentrantRecoveryAttempted && successor is not null &&
                ReferenceEquals(Volatile.Read(ref presentation), expected) &&
                ReferenceEquals(pendingNotifications, pending) && successor())
            {
                pending.ReentrantRecoveryAttempted = true;
                _ = DrainCurrentNotifications(expected, successor, retainFailure);
            }
        }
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
        bool importedOnly = false,
        string subject = "",
        SavedSearchAccountScope? accountScope = null,
        bool readOnly = false,
        bool draftsOnly = false,
        MailSearchImportance importance = MailSearchImportance.Any,
        bool vipContactsOnly = false)
    {
        Id = string.IsNullOrWhiteSpace(id) ? $"saved-search-{Guid.NewGuid():N}" : id;
        Name = name;
        SearchText = searchText;
        Subject = subject;
        AccountScope = accountScope;
        From = from;
        To = to;
        After = after;
        Before = before;
        FolderId = folderId;
        FolderName = folderName;
        LabelId = labelId;
        LabelName = labelName;
        _ = MailSearchQuery.ResolveReadState(unreadOnly, readOnly);
        UnreadOnly = unreadOnly;
        ReadOnly = readOnly;
        DraftsOnly = draftsOnly;
        VipContactsOnly = vipContactsOnly;
        _ = MailSearchImportancePolicy.Resolve(importance);
        Importance = importance;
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
            definition.ImportedOnly,
            definition.Subject,
            definition.AccountScope,
            definition.ReadOnly,
            definition.DraftsOnly,
            definition.Importance ?? MailSearchImportance.Any,
            definition.VipContactsOnly ?? false)
    {
    }

    public string Id { get; }

    public string Name { get; }

    public string SearchText { get; }

    public string Subject { get; }

    public SavedSearchAccountScope? AccountScope { get; }

    public string From { get; }

    public string To { get; }

    public string After { get; }

    public string Before { get; }

    public string? FolderId { get; }

    public string? FolderName { get; }

    public string? LabelId { get; }

    public string? LabelName { get; }

    public bool UnreadOnly { get; }

    public bool ReadOnly { get; }

    public bool DraftsOnly { get; }

    public bool VipContactsOnly { get; }

    public MailSearchImportance Importance { get; }

    public bool FlaggedOnly { get; }

    public bool HasAttachments { get; }

    public bool HasOpenReminder { get; }

    public bool IsCleanupCandidate { get; }

    public bool ImportedOnly { get; }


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
    private HistoricalMailOwnershipObservation? localMailOwnership;
    private bool localMailOwnershipSkippedByViewLimit;
    private bool localMailOwnershipIsStale;
    private bool localMailOwnershipIsChecking;
    private long localMailOwnershipIntentRevision;
    private long localMailOwnershipStateRevision;
    private bool localMailOwnershipNotificationHeld;
    private int localMailOwnershipNotificationDepth;

    public void SetLocalMailOwnership(
        HistoricalMailOwnershipObservation? observation,
        bool skippedByViewLimit = false,
        bool checking = false)
    {
        if (observation is not null &&
            !string.Equals(observation.AccountId, Id, StringComparison.Ordinal))
            throw new InvalidOperationException("A historical mail ownership observation belongs to another account.");

        // Even an equal-value nested call is a newer intent. The manual
        // SetProperty-equivalent sequence checks it after PropertyChanging,
        // before the older call can overwrite the newer observation.
        var intent = checked(++localMailOwnershipIntentRevision);
        var changed = !EqualityComparer<HistoricalMailOwnershipObservation?>.Default.Equals(
            localMailOwnership, observation);
        if (changed)
        {
            // SetProperty's CallerMemberName here was SetLocalMailOwnership.
            OnPropertyChanging(nameof(SetLocalMailOwnership));
            if (intent != localMailOwnershipIntentRevision) return;
            var writtenState = checked(++localMailOwnershipStateRevision);
            localMailOwnership = observation;
            OnPropertyChanged(nameof(SetLocalMailOwnership));
            if (intent != localMailOwnershipIntentRevision)
            {
                // A newer equal-value intent may have left the stored value
                // unchanged. Finish only the current value's derived events;
                // never write this older call's remaining flags.
                if (writtenState == localMailOwnershipStateRevision)
                    NotifyLocalMailOwnershipDerived(writtenState);
                return;
            }
        }

        var flagsChanged = localMailOwnershipSkippedByViewLimit != skippedByViewLimit ||
            localMailOwnershipIsStale || localMailOwnershipIsChecking != checking;
        if (flagsChanged)
        {
            checked { ++localMailOwnershipStateRevision; }
            localMailOwnershipSkippedByViewLimit = skippedByViewLimit;
            localMailOwnershipIsStale = false;
            localMailOwnershipIsChecking = checking;
        }
        if (changed || flagsChanged)
            NotifyLocalMailOwnershipDerived(localMailOwnershipStateRevision);
    }

    internal bool OwnsLocalMailOwnershipPublication(
        long intent, HistoricalMailOwnershipObservation? observation,
        bool skippedByViewLimit, bool checking) =>
        intent == localMailOwnershipIntentRevision &&
        ReferenceEquals(localMailOwnership, observation) &&
        localMailOwnershipSkippedByViewLimit == skippedByViewLimit &&
        !localMailOwnershipIsStale && localMailOwnershipIsChecking == checking &&
        !localMailOwnershipNotificationHeld;

    internal bool TrySetOwnedLocalMailOwnership(
        HistoricalMailOwnershipObservation? observation,
        bool skippedByViewLimit, bool checking, Func<bool> current, out long intent,
        out string? notificationFaultType)
    {
        intent = 0;
        notificationFaultType = null;
        if (!current() || (observation is not null &&
            !string.Equals(observation.AccountId, Id, StringComparison.Ordinal))) return false;
        intent = checked(++localMailOwnershipIntentRevision);
        var ownedIntent = intent;
        bool Owns() => current() && ownedIntent == localMailOwnershipIntentRevision;
        localMailOwnershipNotificationHeld = true;
        try
        {
            if (!ReferenceEquals(localMailOwnership, observation))
            {
                if (!Owns()) return false;
                OnPropertyChanging(nameof(SetLocalMailOwnership));
                if (!Owns()) return false;
                checked { ++localMailOwnershipStateRevision; }
                localMailOwnership = observation;
                OnPropertyChanged(nameof(SetLocalMailOwnership));
                if (!Owns()) return false;
            }
            var changed = localMailOwnershipSkippedByViewLimit != skippedByViewLimit ||
                localMailOwnershipIsStale || localMailOwnershipIsChecking != checking;
            if (!Owns()) return false;
            if (changed) checked { ++localMailOwnershipStateRevision; }
            localMailOwnershipSkippedByViewLimit = skippedByViewLimit;
            localMailOwnershipIsStale = false;
            localMailOwnershipIsChecking = checking;
            return TryNotifyOwnedLocalMailOwnershipDerived(ownedIntent,
                localMailOwnershipStateRevision, current, out notificationFaultType) &&
                OwnsLocalMailOwnershipPublication(ownedIntent, observation, skippedByViewLimit, checking);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            notificationFaultType = error.GetType().Name;
            if (Owns()) HoldLocalMailOwnershipWithoutNotifications();
            return false;
        }
        finally
        {
            // Derived-event failure also needs a conservative stored state.
            // A later owned hold/replay delivers it; an equal stale state may
            // not silently erase this current-value notification debt.
            if (notificationFaultType is not null && Owns())
                HoldLocalMailOwnershipWithoutNotifications();
        }
    }

    private void HoldLocalMailOwnershipWithoutNotifications()
    {
        checked { ++localMailOwnershipIntentRevision; ++localMailOwnershipStateRevision; }
        localMailOwnershipIsStale = true;
        localMailOwnershipIsChecking = false;
        localMailOwnershipNotificationHeld = true;
    }

    internal bool TryMarkOwnedLocalMailOwnershipStale(
        Func<bool> current, out string? notificationFaultType) =>
        TryMarkOwnedLocalMailOwnershipStale(current, out _, out notificationFaultType);

    internal bool TryMarkOwnedLocalMailOwnershipStale(
        Func<bool> current, out long intent, out string? notificationFaultType)
    {
        intent = 0;
        notificationFaultType = null;
        if (!current()) return false;
        intent = checked(++localMailOwnershipIntentRevision);
        if (!localMailOwnershipSkippedByViewLimit && !localMailOwnershipIsStale)
        {
            checked { ++localMailOwnershipStateRevision; }
            localMailOwnershipIsStale = true;
            localMailOwnershipIsChecking = false;
            localMailOwnershipNotificationHeld = true;
        }
        if (!localMailOwnershipNotificationHeld)
            return current() && intent == localMailOwnershipIntentRevision;
        return TryNotifyOwnedLocalMailOwnershipDerived(intent,
            localMailOwnershipStateRevision, current, out notificationFaultType);
    }

    private bool TryNotifyOwnedLocalMailOwnershipDerived(
        long intent, long state, Func<bool> current, out string? notificationFaultType)
    {
        notificationFaultType = null;
        bool Owns() => current() && intent == localMailOwnershipIntentRevision &&
            state == localMailOwnershipStateRevision;
        if (!Owns()) return false;
        if (localMailOwnershipNotificationDepth != 0)
        {
            localMailOwnershipNotificationHeld = true;
            return false;
        }
        localMailOwnershipNotificationDepth++;
        try
        {
            OnPropertyChanged(nameof(LocalMailOwnershipSummary));
            if (!Owns()) return false;
            OnPropertyChanged(nameof(LocalMailOwnershipAccessibilityLabel));
            if (!Owns()) return false;
            localMailOwnershipNotificationHeld = false;
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The owner retains only this type, never mailbox-bearing messages
            // or stacks. Keep debt even if this was an equal-value replay.
            notificationFaultType = error.GetType().Name;
            return false;
        }
        finally { localMailOwnershipNotificationDepth--; }
    }

    public void MarkLocalMailOwnershipStale() => _ = MarkLocalMailOwnershipStaleCore();

    // A mutation entry must verify this exact stale intent after every callback.
    // A nested Set or another Mark is a distinct intent even if the displayed
    // value happens to be identical after the callback returns.
    internal long MarkLocalMailOwnershipStaleForMutation() => MarkLocalMailOwnershipStaleCore();

    internal bool OwnsLocalMailOwnershipMutationStale(long intent) =>
        intent == localMailOwnershipIntentRevision &&
        (localMailOwnershipSkippedByViewLimit || localMailOwnershipIsStale);

    internal bool OwnsConfirmedLocalMailOwnershipMutationStale(long intent) =>
        OwnsLocalMailOwnershipMutationStale(intent) && !localMailOwnershipNotificationHeld;

    private long MarkLocalMailOwnershipStaleCore()
    {
        // A newer mutation's stale intent supersedes an older clean result even
        // when this node is already stale or skipped and no value changes.
        var intent = checked(++localMailOwnershipIntentRevision);
        if (localMailOwnershipSkippedByViewLimit || localMailOwnershipIsStale) return intent;
        checked { ++localMailOwnershipStateRevision; }
        localMailOwnershipIsStale = true;
        localMailOwnershipIsChecking = false;
        NotifyLocalMailOwnershipDerived(localMailOwnershipStateRevision);
        return intent;
    }

    private void NotifyLocalMailOwnershipDerived(long state)
    {
        OnPropertyChanged(nameof(LocalMailOwnershipSummary));
        // An equal-value nested intent leaves the current state unchanged and
        // this call finishes the ordinary Summary-before-Accessibility order.
        // A nested state change owns its own dependent notifications.
        if (state != localMailOwnershipStateRevision) return;
        OnPropertyChanged(nameof(LocalMailOwnershipAccessibilityLabel));
    }

    public string LocalMailOwnershipSummary
    {
        get
        {
            if (localMailOwnershipSkippedByViewLimit)
                return "Local mail ownership was not checked in this view because the account scan limit was reached. Select this account to prioritize a new check.";
            if (localMailOwnershipIsStale)
                return localMailOwnership is null
                    ? "Local mail ownership may have changed; a new check is pending."
                    : "Local mail ownership may have changed; the prior check is stale. " +
                      DescribeLocalMailOwnership(localMailOwnership);
            if (localMailOwnershipIsChecking) return "Checking local mail ownership; no current clean result is established.";
            if (localMailOwnership is null) return "Local mail ownership check pending.";
            return DescribeLocalMailOwnership(localMailOwnership);
        }
    }

    private static string DescribeLocalMailOwnership(HistoricalMailOwnershipObservation result)
    {
        if (result.Status == HistoricalMailOwnershipStatus.UnsupportedHistory)
            return "Local mail ownership check unavailable while mailbox history needs review.";
        if (result.Status == HistoricalMailOwnershipStatus.Unavailable ||
            result.FolderLinkCount is null || result.LabelLinkCount is null)
            return "Local mail ownership check unavailable. No clean result was established.";

        var lowerBound = result.FolderLinkCount.Value + result.LabelLinkCount.Value;
        var incomplete = result.Status != HistoricalMailOwnershipStatus.Complete;
        if (lowerBound > 0)
            return $"At least {lowerBound.ToString(CultureInfo.InvariantCulture)} retained folder/label association(s) need review." +
                (incomplete ? " Scan incomplete." : string.Empty) +
                (result.AccountExists == false ? " Local account row is missing." : string.Empty);
        if (result.AccountExists != true)
            return "Local account row is missing or unverified. Mail ownership was not established.";
        return incomplete
            ? "Local mail ownership scan incomplete. No clean result was established."
            : $"At {result.ObservedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} local time, the local mail ownership snapshot found no retained folder/label association problems.";
    }

    public string LocalMailOwnershipAccessibilityLabel => $"{Name}. {LocalMailOwnershipSummary}";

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
        string focusNotificationMode = NotificationAccountPolicy.UseGlobal,
        string? accountIncarnationId = null,
        NotificationSoundSelection? soundOverride = null)
    {
        Id = id;
        AccountIncarnationId =
            !isUnified &&
            !LegacySampleMailboxIdentity.IsReservedAccountId(id) &&
            Guid.TryParseExact(accountIncarnationId, "N", out var incarnation) &&
            incarnation != Guid.Empty &&
            string.Equals(incarnation.ToString("N"), accountIncarnationId, StringComparison.Ordinal)
                ? accountIncarnationId
                : null;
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
        SoundOverride = soundOverride is null ? null :
            soundOverride.IsValid ? soundOverride : NotificationSoundSelection.Silent;
    }

    public string Id { get; }

    // The account-list publication carries the exact local-row policy with
    // its generation. A configured account without a SQL row has no witness.
    public AccountSpecialFolderPolicySnapshot? SpecialFolderPolicySnapshot { get; internal set; }

    internal bool TrySetSpecialFolderPolicySnapshot(
        AccountSpecialFolderPolicySnapshot expected, AccountSpecialFolderPolicySnapshot next)
    {
        if (!Equals(SpecialFolderPolicySnapshot, expected) ||
            next.AccountId != Id || next.LocalGeneration != expected.LocalGeneration ||
            next.AccountIncarnationId != expected.AccountIncarnationId) return false;
        SpecialFolderPolicySnapshot = next;
        OnPropertyChanged(nameof(SpecialFolderPolicySnapshot));
        return true;
    }


    /// <summary>Canonical local account incarnation, or null when unverified or not a local account.</summary>
    public string? AccountIncarnationId { get; }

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

    public NotificationSoundSelection? SoundOverride { get; }

    public bool IsSyncPaused => !IsUnified && !IsSyncEnabled && !IsLocalArchive;

    public bool IsLegacySampleCandidate =>
        !IsUnified && LegacySampleMailboxIdentity.IsReservedAccountId(Id);

    public bool IsSampleMailbox =>
        IsLegacySampleCandidate &&
        string.Equals(Name, "Sample Mail", StringComparison.Ordinal) &&
        string.Equals(Address, LegacySampleMailboxIdentity.PrimaryAddress, StringComparison.Ordinal) &&
        string.Equals(Provider, MailProviderKind.Maildir.ToString(), StringComparison.Ordinal);

    public bool IsSampleMailboxBadgeVisible => IsLegacySampleCandidate;

    public string SampleMailboxBadgeText => IsLegacySampleCandidate ? "Review" : string.Empty;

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

    public string HealthSummary => IsLegacySampleCandidate
        ? "Historical local sample account candidate. Stored rows are preserved for review."
        : IsLocalArchive
            ? "Local archive. Provider access is removed; downloaded mail remains on this device."
        : IsSyncPaused
            ? "Paused. Tapal is not contacting this provider; downloaded mail remains available."
        : Health is null
        ? "Sync health unknown."
        : Health.RetryStatus is { Length: > 0 } retry
            ? $"{Health.State}: {retry}"
            : Health.UserAction is { Length: > 0 } action
                ? $"{Health.State}: {action}"
                : Health.State.ToString();

    public string HealthBadge => IsLegacySampleCandidate
        ? "REVIEW"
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

    public string HealthTitle => IsLegacySampleCandidate
        ? "Historical local mail needs ownership review"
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
                    SyncHealthState.ManualActionRequired => $"{Name} needs your review",
                    SyncHealthState.Faulted => $"{Name} sync needs attention",
                    SyncHealthState.Paused => $"{Name} sync is paused",
                    SyncHealthState.NotConfigured => $"{Name} setup is not complete",
                    _ => $"{Name} sync health is unknown"
                };

    public string HealthDetail => IsLegacySampleCandidate
        ? "This reserved account matches an earlier sample route, but its stored rows have no authenticated creation receipt. Combined views exclude it; no data is deleted automatically."
        : IsLocalArchive
            ? "Downloaded mail remains readable on this device. Tapal no longer has provider credentials and will not sync or send from this archive."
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

    public string HealthNextStep => IsLegacySampleCandidate
        ? "Review this local account separately before exporting or changing any retained rows. Connect a real mailbox for normal mail actions."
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

    // The configured-only row carries the provider profile ID, while a local
    // Gmail row carries the enum name. No local account row means its zero
    // placeholder is not an observed mailbox count.
    private bool IsConfiguredOnlyGmail => string.Equals(Provider, "gmail", StringComparison.Ordinal);

    // Gmail and mixed-account counts are observations of locally fetched
    // label windows. A bounded first page cannot establish provider totals.
    public bool HasObservedCount => IsUnified ||
        string.Equals(Provider, MailProviderKind.Gmail.ToString(), StringComparison.Ordinal);

    public string CountLabel => IsConfiguredOnlyGmail
        ? "Inventory not loaded"
        : IsUnified
        ? Unread > 0 ? $"{Unread} unread folder entries" : $"{Total} folder entries"
        : HasObservedCount
            ? Unread > 0 ? $"{Unread} unread label entries" : $"{Total} label entries"
            : Unread > 0 ? $"{Unread} unread" : $"{Total} messages";

    public string AccessibilityLabel => IsConfiguredOnlyGmail
        ? $"{Name}, Gmail account {Address}, mailbox inventory not loaded; zero local rows does not establish a provider total"
        : IsUnified
            ? $"{Name}, {CountLabel} summed across folders; one message can appear more than once"
        : IsLegacySampleCandidate
            ? $"{Name}, historical local mail held for review, {Address}, {CountLabel}"
        : HasObservedCount
            ? $"{Name}, {Provider} account {Address}, {CountLabel} observed across Gmail labels; one message can appear in several labels, and more provider pages may exist"
            : $"{Name}, {Provider} account {Address}, {CountLabel}";

    public string AccessibilityHelpText => IsConfiguredOnlyGmail
        ? "Finish the first successful Gmail sync before treating any mailbox count as observed."
        : IsLegacySampleCandidate
            ? "Historical local sample account candidate. Its origin is unverified; review its retained rows separately before any action."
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

public sealed class SyncBacklogItemViewModel : ObservableObject
{
    private readonly Innvt.Framework.Core.Lifetime.SourceSerializedObservablePublication<DisplaySnapshot> display;
    private static readonly string[] DisplayProperties =
    [
        nameof(Id),
        nameof(IdentityAvailable),
        nameof(OutboundPayloadWithinReplayBudget),
        nameof(Kind),
        nameof(OperationKind),
        nameof(AccountId),
        nameof(QueueStatus),
        nameof(ReviewGeneration),
        nameof(MessageId),
        nameof(AttemptCount),
        nameof(LastAttemptAt),
        nameof(ErrorPreview),
        nameof(ErrorWasTruncated),
        nameof(MessageLabel),
        nameof(CreatedLabel),
        nameof(AvailabilityLabel),
        nameof(AttemptLabel),
        nameof(LastAttemptLabel),
        nameof(Error),
        nameof(ResolutionLabel),
        nameof(IsAwaitingUndoWindow),
        nameof(PresentationGeneration),
        nameof(IsScheduled),
        nameof(IsProcessing),
        nameof(IsRemoteConflict),
        nameof(IsPausedByUser),
        nameof(IsPausedForProviderRetry),
        nameof(NeedsReview),
        nameof(IsReadyForReplay),
        nameof(StatusBadge),
        nameof(ProviderWorkTitle),
        nameof(ProviderWorkDetail),
        nameof(ProviderWorkNextStep),
        nameof(ProviderWorkSafetyNote),
        nameof(AccessibilityLabel),
        nameof(HasLastAttempt),
        nameof(HasError)
    ];

    public SyncBacklogItemViewModel(QueuedMailOperation operation)
        : this(QueuedMailOperationSummary.FromOperation(operation)) { }

    public SyncBacklogItemViewModel(QueuedMailOperationSummary operation)
    {
        // Construction receives immutable data; only an original serialized
        // page publication opens a notification cohort. Reads need no actor.
        display = new(this, new DisplaySnapshot(operation), DisplayProperties.Length);
    }

    internal object DisplayIdentity => display.Read().Identity;

    internal static bool SameObservedIdentity(QueuedMailOperationSummary first,
        QueuedMailOperationSummary second) => first.IdentityAvailable && second.IdentityAvailable &&
        string.Equals(first.Id, second.Id, StringComparison.Ordinal) &&
        string.Equals(first.AccountId, second.AccountId, StringComparison.Ordinal) &&
        first.Kind == second.Kind && first.CreatedAt == second.CreatedAt;

    internal bool CanRefreshFrom(QueuedMailOperationSummary operation)
    {
        var current = display.Read().Value;
        return current.IdentityAvailable && operation.IdentityAvailable &&
            string.Equals(current.Id, operation.Id, StringComparison.Ordinal) &&
            string.Equals(current.AccountId, operation.AccountId, StringComparison.Ordinal) &&
            current.OperationKind == operation.Kind && current.CreatedAt == operation.CreatedAt;
    }

    internal bool TryRefreshFrom(QueuedMailOperationSummary operation, Func<bool> owns)
    {
        if (!owns() || !CanRefreshFrom(operation)) return false;
        // The original page gate/actor owns serialization and currentness.
        // Shared overlap refusal never admits another source or dispatcher.
        if (!display.TryBegin(this, out var stamp)) return false;
        var result = display.TryPublish(this, stamp,
            _ => new DisplaySnapshot(operation), DisplayProperties, owns,
            static (_, _) => false, OnPropertyChanging, OnPropertyChanged);
        return result is Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Committed or
            Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Unchanged;
    }

    public string Id => display.Read().Value.Id;

    public bool IdentityAvailable => display.Read().Value.IdentityAvailable;

    public bool OutboundPayloadWithinReplayBudget => display.Read().Value.OutboundPayloadWithinReplayBudget;

    public string Kind => display.Read().Value.Kind;

    public MessageOperationKind OperationKind => display.Read().Value.OperationKind;

    public string AccountId => display.Read().Value.AccountId;

    public string QueueStatus => display.Read().Value.QueueStatus;

    public long ReviewGeneration => display.Read().Value.ReviewGeneration;

    public string? MessageId => display.Read().Value.MessageId;

    public int AttemptCount => display.Read().Value.AttemptCount;

    public DateTimeOffset? LastAttemptAt => display.Read().Value.LastAttemptAt;

    public string? ErrorPreview => display.Read().Value.ErrorPreview;

    public bool ErrorWasTruncated => display.Read().Value.ErrorWasTruncated;

    public string MessageLabel => display.Read().Value.MessageLabel;

    public string CreatedLabel => display.Read().Value.CreatedLabel;

    public string AvailabilityLabel => display.Read().Value.AvailabilityLabel;

    public string AttemptLabel => display.Read().Value.AttemptLabel;

    public string LastAttemptLabel => display.Read().Value.LastAttemptLabel;

    public string Error => display.Read().Value.Error;

    public string ResolutionLabel => display.Read().Value.ResolutionLabel;

    public bool IsAwaitingUndoWindow => display.Read().Value.IsAwaitingUndoWindow;

    public string? PresentationGeneration => display.Read().Value.PresentationGeneration;

    public bool IsScheduled => display.Read().Value.IsScheduled;

    public bool IsProcessing => display.Read().Value.IsProcessing;

    public bool IsRemoteConflict => display.Read().Value.IsRemoteConflict;

    public bool IsPausedByUser => display.Read().Value.IsPausedByUser;

    public bool IsPausedForProviderRetry => display.Read().Value.IsPausedForProviderRetry;

    public bool NeedsReview => display.Read().Value.NeedsReview;

    public bool IsReadyForReplay => display.Read().Value.IsReadyForReplay;

    public string StatusBadge => display.Read().Value.StatusBadge;

    public string ProviderWorkTitle => display.Read().Value.ProviderWorkTitle;

    public string ProviderWorkDetail => display.Read().Value.ProviderWorkDetail;

    public string ProviderWorkNextStep => display.Read().Value.ProviderWorkNextStep;

    public string ProviderWorkSafetyNote => display.Read().Value.ProviderWorkSafetyNote;

    public string AccessibilityLabel => display.Read().Value.AccessibilityLabel;

    public bool HasLastAttempt => display.Read().Value.HasLastAttempt;

    public bool HasError => display.Read().Value.HasError;

    // The original calculation lives once, in an immutable typed backing root.
    // This metadata projection never grants fresh queue/effect authority.
    private sealed class DisplaySnapshot
    {
        internal DateTimeOffset CreatedAt { get; }

        internal DisplaySnapshot(QueuedMailOperationSummary operation)
        {
            CreatedAt = operation.CreatedAt;
            Id = operation.Id;
            IdentityAvailable = operation.IdentityAvailable;
            OutboundPayloadWithinReplayBudget = operation.OutboundPayloadWithinReplayBudget;
            OperationKind = operation.Kind;
            Kind = operation.Kind.ToString();
            AccountId = operation.AccountId;
            QueueStatus = operation.QueueStatus;
            ReviewGeneration = operation.ReviewGeneration;
            MessageId = operation.MessageId;
            AttemptCount = operation.AttemptCount;
            LastAttemptAt = operation.LastAttemptAt;
            ErrorPreview = operation.LastError;
            ErrorWasTruncated = operation.ErrorWasTruncated;
            MessageLabel = string.IsNullOrWhiteSpace(operation.MessageId)
                ? "Account-level operation"
                : $"Message {operation.MessageId}";
            CreatedLabel = operation.CreatedAt == DateTimeOffset.MinValue
                ? "Queued time unavailable"
                : $"Queued {operation.CreatedAt.ToLocalTime():MMM d, HH:mm}";
            IsAwaitingUndoWindow = operation.IsAwaitingUndoWindow;
            PresentationGeneration = operation.UndoPresentationGeneration;
            IsPausedByUser = operation.IsPaused;
            AvailabilityLabel = !IdentityAvailable
                ? "Local queue history needs review"
                : !OutboundPayloadWithinReplayBudget
                ? "Outgoing request exceeds replay limit"
                : IsAwaitingUndoWindow
                ? "Held for the Undo window"
                : IsPausedByUser
                ? "Paused by you"
                : operation.AvailableAt is null
                ? "Ready to finish"
                : operation.AvailableAt.Value <= DateTimeOffset.UtcNow
                    ? $"Due since {operation.AvailableAt.Value.ToLocalTime():MMM d, HH:mm}"
                    : $"Scheduled {operation.AvailableAt.Value.ToLocalTime():MMM d, HH:mm}";
            AttemptLabel = !IdentityAvailable
                ? "Attempt details unavailable"
                : operation.AttemptCount == 0
                ? "Not tried yet"
                : $"{operation.AttemptCount} retry attempt(s)";
            LastAttemptLabel = operation.LastAttemptAt is null
                ? string.Empty
                : $"Last retry {operation.LastAttemptAt.Value.ToLocalTime():MMM d, HH:mm}";
            Error = (operation.LastError ?? string.Empty) +
                (operation.ErrorWasTruncated ? " [display shortened]" : string.Empty);
            IsProcessing = operation.ReplayLeaseExpiresAt > DateTimeOffset.UtcNow;
            IsRemoteConflict = operation.HasConflict;
            IsScheduled = operation.AvailableAt is not null && operation.AvailableAt.Value > DateTimeOffset.UtcNow;
            IsPausedForProviderRetry = !string.IsNullOrWhiteSpace(Error) && IsScheduled;
            NeedsReview = !IsRemoteConflict &&
                          (!IdentityAvailable || !OutboundPayloadWithinReplayBudget || operation.RequiresReview ||
                           (!string.IsNullOrWhiteSpace(Error) && !IsScheduled));
            IsReadyForReplay = !IsAwaitingUndoWindow && !IsProcessing &&
                               !IsPausedByUser &&
                               IdentityAvailable &&
                               OutboundPayloadWithinReplayBudget &&
                               !IsRemoteConflict &&
                               !NeedsReview &&
                               string.IsNullOrWhiteSpace(Error) &&
                               !IsScheduled;
            ResolutionLabel = !IdentityAvailable
                ? "This retained queue row cannot be used for an action. Review local storage and ownership."
                : !OutboundPayloadWithinReplayBudget
                ? "The outgoing request exceeds the replay limit. Check Sent or Drafts before cancelling its local retry."
                : IsAwaitingUndoWindow
                ? "Use this message’s Undo notice to cancel or resume a full Undo window."
                : IsProcessing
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
            StatusBadge = !IdentityAvailable || !OutboundPayloadWithinReplayBudget
                ? "REVIEW"
                : IsAwaitingUndoWindow
                ? "UNDO HOLD"
                : IsProcessing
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
            ProviderWorkTitle = IsAwaitingUndoWindow
                ? "Send is held for Undo"
                : IsProcessing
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
            ProviderWorkDetail = IsAwaitingUndoWindow
                ? "This message is held locally and cannot be claimed by provider sync."
                : IsProcessing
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
            ProviderWorkNextStep = IsAwaitingUndoWindow
                ? "Keep its Undo notice visible for the full interval, or cancel this send."
                : IsProcessing
                ? "Wait for this action to finish. If Tapal stops, it becomes retryable after the recovery window."
                : IsPausedByUser
                ? "Open Cleaning Assistant or Settings > Cleanup to resume or cancel the latest cleanup replay."
                : IsRemoteConflict
                ? "Refresh the mailbox to inspect current provider state, then dismiss this stopped local action."
                : IsPausedForProviderRetry
                ? $"{AvailabilityLabel}. Cancel only if you no longer want Tapal to finish this mail action."
                : NeedsReview
                    ? "Review the recorded failure and affected mail folder first; for Send or SaveDraft, check Sent or Drafts. Cancel this local retry only after confirming no further provider action is needed."
                    : IsScheduled
                        ? $"{AvailabilityLabel}. Tapal will keep it local until then."
                        : "Run sync or refresh when you are ready for Tapal to finish pending mail work.";
            ProviderWorkSafetyNote = IsAwaitingUndoWindow
                ? "Closing or suspending Tapal keeps this message held. Resume starts a new full Undo interval."
                : IsProcessing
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
            if (!IdentityAvailable)
            {
                ProviderWorkTitle = "A queued action is held for local review";
                ProviderWorkDetail = "Its identity or stored owner needs review. Tapal has not changed its original queue record.";
                ProviderWorkNextStep = "Review local storage and ownership before attempting an action on this record.";
                ProviderWorkSafetyNote = "This retained action cannot be cancelled or retried from this view.";
                AccessibilityLabel = $"{ProviderWorkTitle}. {ProviderWorkDetail} {ProviderWorkNextStep} {ProviderWorkSafetyNote}";
            }
            else if (!OutboundPayloadWithinReplayBudget)
            {
                ProviderWorkNextStep = "The retained outgoing request exceeds the replay limit. Check Sent or Drafts, then cancel the local retry if appropriate.";
                ProviderWorkSafetyNote = "Tapal will not retry this oversized request from the queue.";
                AccessibilityLabel = $"{StatusBadge}. {ProviderWorkTitle}. {ProviderWorkDetail} {ProviderWorkNextStep} {ProviderWorkSafetyNote}";
            }
        }

        public string Id { get; }

        public bool IdentityAvailable { get; }

        public bool OutboundPayloadWithinReplayBudget { get; }

        public string Kind { get; }

        public MessageOperationKind OperationKind { get; }

        public string AccountId { get; }

        public string QueueStatus { get; }

        public long ReviewGeneration { get; }

        public string? MessageId { get; }

        public int AttemptCount { get; }

        public DateTimeOffset? LastAttemptAt { get; }

        public string? ErrorPreview { get; }

        public bool ErrorWasTruncated { get; }

        public string MessageLabel { get; }

        public string CreatedLabel { get; }

        public string AvailabilityLabel { get; }

        public string AttemptLabel { get; }

        public string LastAttemptLabel { get; }

        public string Error { get; }

        public string ResolutionLabel { get; }

        public bool IsAwaitingUndoWindow { get; }

        public string? PresentationGeneration { get; }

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
}

public sealed partial class FolderNodeViewModel : ObservableObject
{
    public const string AllMailScopeId = "tapal-virtual-all-mail-scope";

    public FolderNodeViewModel(
        string id,
        string accountId,
        string name,
        WellKnownFolder kind,
        string? providerPath,
        long total,
        long unread,
        bool isUnified,
        bool hasObservedCount = false)
    {
        Id = id;
        AccountId = accountId;
        Name = name;
        Kind = kind;
        ProviderPath = providerPath;
        Total = total;
        Unread = unread;
        IsUnified = isUnified;
        HasObservedCount = hasObservedCount;
    }

    public string Id { get; }

    public string AccountId { get; }

    public string Name { get; }

    public WellKnownFolder Kind { get; }

    public string? ProviderPath { get; }

    public long Total { get; }

    public long Unread { get; }

    public bool IsUnified { get; }

    public bool HasObservedCount { get; }

    // A synthetic navigation scope owns its policy cohort from entry. A later
    // preference save must not silently change an already-open list or page.
    internal IReadOnlyList<AccountSpecialFolderPolicySnapshot>? SpecialFolderNavigationCohort { get; set; }

    [ObservableProperty]
    private bool isSelected;

    public bool IsAllMailAggregate =>
        string.Equals(Id, AllMailScopeId, StringComparison.Ordinal) && Kind == WellKnownFolder.AllMail;

    public bool IsUnifiedAggregate => IsUnified &&
        !string.Equals(Id, "unified-inbox", StringComparison.Ordinal) && !IsAllMailAggregate;

    public string CountLabel => IsAllMailAggregate
        ? string.Empty
        : HasObservedCount
            ? $"{(Unread > 0 ? Unread : Total).ToString(CultureInfo.InvariantCulture)} observed"
            : Unread > 0 ? $"{Unread}" : Total.ToString(CultureInfo.InvariantCulture);

    public string AccessibilityLabel => IsAllMailAggregate
        ? "All Mail, every locally stored folder entry in this account scope; query count appears after opening."
        : HasObservedCount
            ? $"{Name}, {Unread.ToString(CultureInfo.InvariantCulture)} observed unread and {Total.ToString(CultureInfo.InvariantCulture)} observed folder entries. Additional provider messages may exist."
            : Unread > 0
                ? $"{Name}, {Unread.ToString(CultureInfo.InvariantCulture)} unread, {Total.ToString(CultureInfo.InvariantCulture)} total"
                : $"{Name}, {Total.ToString(CultureInfo.InvariantCulture)} messages";

    public string AccessibilityHelpText => IsAllMailAggregate
        ? "Show locally stored entries from every folder in this account scope, including Junk and Trash. Provider duplicates can appear."
        : IsUnified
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

internal sealed record MailSelectionFlag(bool Value)
{
    private static readonly MailSelectionFlag Off = new(false);
    private static readonly MailSelectionFlag On = new(true);
    internal static MailSelectionFlag For(bool value) => value ? On : Off;
}

public sealed partial class MessageRowViewModel : ViewModelBase
{
    private long summaryRevision;
    private TapalShellLocalizationState? focusLocalization;

    public MessageRowViewModel(
        MailMessageSummary summary,
        Action? selectionChanged = null,
        IReadOnlyList<MessageRowSignalChipViewModel>? signalChips = null,
        int threadMessageCount = 1,
        int previewLineCount = 1,
        string? senderDisplay = null,
        string? senderDetail = null,
        bool emphasizeUnread = true,
        InboxPresentationMode inboxMode = InboxPresentationMode.Classic,
        bool senderGroupStart = false,
        bool hasGmailCategoryScope = false,
        TapalShellLocalizationState? localization = null,
        InboxGroupingDimension groupedDimension = InboxGroupingDimension.Sender,
        bool listGroupStart = false,
        string? listGroupLabel = null,
        bool categoryGroupStart = false,
        string? categoryGroupLabel = null)
    {
        bulkSelectionPublication = new(this, MailSelectionFlag.For(false), 1);
        Summary = summary;
        focusLocalization = localization;
        InboxMode = inboxMode;
        GroupedDimension = groupedDimension;
        IsSenderGroupStart = senderGroupStart;
        IsListGroupStart = listGroupStart;
        ListGroupLabel = listGroupLabel ?? string.Empty;
        IsCategoryGroupStart = categoryGroupStart;
        CategoryGroupLabel = categoryGroupLabel ?? string.Empty;
        HasGmailCategoryScope = hasGmailCategoryScope;
        SelectionChanged = selectionChanged;
        SignalChips = new ObservableCollection<MessageRowSignalChipViewModel>(signalChips ?? []);
        ThreadMessageCount = Math.Max(1, threadMessageCount);
        PreviewLineCount = Math.Clamp(previewLineCount, 0, 3);
        SenderDisplay = string.IsNullOrWhiteSpace(senderDisplay) ? Sender : senderDisplay.Trim();
        SenderDetail = string.IsNullOrWhiteSpace(senderDetail) ? Sender : senderDetail.Trim();
        EmphasizeUnread = emphasizeUnread;
    }

    public MailMessageSummary Summary { get; private set; }

    public RecordedMailImportanceViewModel ImportanceIndicator =>
        RecordedMailImportanceViewModel.For(Summary.RecordedImportance);

    // An immutable witness for future actor-owned row publication. This alone
    // does not serialize off-thread replacement with a list snapshot.
    internal long SummaryRevision => Interlocked.Read(ref summaryRevision);

    public InboxPresentationMode InboxMode { get; }

    public InboxGroupingDimension GroupedDimension { get; }

    public bool IsSenderGroupStart { get; }

    public bool IsListGroupStart { get; }

    public string ListGroupLabel { get; }

    public bool IsCategoryGroupStart { get; }

    public string CategoryGroupLabel { get; }

    // A local Gmail account row and Grouped presentation must both be present.
    // The summary itself supplies the store-guarded latest observation.
    private bool HasGmailCategoryScope { get; }

    public string ProviderCategoryContext => HasGmailCategoryScope &&
        Summary.CategoryEvidence is { Source: InboxClassificationSource.VerifiedProviderCategory } evidence &&
        ResolveGmailCategoryName(evidence.Key) is { } category
            ? $"Gmail category: {category} (last locally observed)"
            : string.Empty;

    public bool HasProviderCategoryContext => ProviderCategoryContext.Length > 0;

    internal static string? ResolveGmailCategoryName(string? key) => key switch
    {
        "CATEGORY_PERSONAL" => "Personal",
        "CATEGORY_SOCIAL" => "Social",
        "CATEGORY_PROMOTIONS" => "Promotions",
        "CATEGORY_UPDATES" => "Updates",
        "CATEGORY_FORUMS" => "Forums",
        _ => null
    };

    public string InboxModeContext => InboxMode switch
    {
        // The query's value-bound observation supplies Why. Current flags or
        // a later Contacts read cannot reconstruct a missing observation.
        InboxPresentationMode.Focus => TapalLocalizationResources.FocusReasonLabel(
            focusLocalization, Summary.FocusReason),
        InboxPresentationMode.Grouped when GroupedDimension == InboxGroupingDimension.Category && IsCategoryGroupStart => CategoryGroupLabel,
        InboxPresentationMode.Grouped when GroupedDimension == InboxGroupingDimension.MailingList && IsListGroupStart => ListGroupLabel,
        InboxPresentationMode.Grouped when GroupedDimension == InboxGroupingDimension.Sender && IsSenderGroupStart => $"Sender group: {SenderDisplay}",
        _ => string.Empty
    };

    public bool HasInboxModeContext => !string.IsNullOrEmpty(InboxModeContext);

    internal bool RefreshFocusLocalization(
        TapalShellLocalizationState localization, Func<bool> stillOwns)
    {
        if (!stillOwns()) return false;
        focusLocalization = localization;
        // A prior observer can fail after the store. Replay must deliver the
        // same notices even when this exact localization is already stored.
        OnPropertyChanged(nameof(InboxModeContext));
        if (!stillOwns()) return false;
        OnPropertyChanged(nameof(HasInboxModeContext));
        if (!stillOwns()) return false;
        OnPropertyChanged(nameof(AccessibilityLabel));
        return stillOwns();
    }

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

    public string DateLabel => Summary.HasKnownDate ? Summary.Date.LocalDateTime.ToString("MMM d, HH:mm") : "Unknown date";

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

            var modeText = HasInboxModeContext ? $" {InboxModeContext}." : string.Empty;
            var categoryText = HasProviderCategoryContext ? $" {ProviderCategoryContext}." : string.Empty;
            return $"{stateText}. From {SenderDetail}. {Subject}. {DateLabel}.{previewText}{threadText}{signalText}{modeText}{categoryText}";
        }
    }

    public string AccessibilityHelpText =>
        "Select this conversation to read it. Use Ctrl+Down and Ctrl+Up to move between messages.";

    public string BulkSelectionAccessibilityLabel => IsSelected
        ? $"Remove {Subject} from bulk selection"
        : $"Select {Subject} for bulk action";

    private readonly Innvt.Framework.Core.Lifetime.SourceSerializedObservablePublication<MailSelectionFlag> bulkSelectionPublication;

    internal Func<MessageRowViewModel, MainWindowViewModel.BulkSelectionRowInput?>? BulkSelectionInputReceiver { get; init; }
    internal Action<MainWindowViewModel.BulkSelectionRowInput>? BulkSelectionChanged { get; init; }

    public bool IsSelected
    {
        get => bulkSelectionPublication.Read().Value.Value;
        set
        {
            if (IsSelected == value) return;
            var receiver = BulkSelectionInputReceiver;
            if (receiver is null)
            {
                if (BulkSelectionChanged is null)
                    _ = PublishBulkSelection(value, null, static () => true);
                return;
            }
            if (BulkSelectionChanged is null) return;
            var original = receiver(this);
            if (original is not null) _ = TrySetBulkSelectionOwned(value, original);
        }
    }

    internal Innvt.Framework.Core.Lifetime.ObservablePublicationResult TrySetBulkSelectionOwned(
        bool value, MainWindowViewModel.BulkSelectionRowInput originalInput)
    {
        if (!ReferenceEquals(originalInput.Row, this) || !originalInput.IsCurrent())
            return Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Refused;
        if (IsSelected == value) return Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Unchanged;
        return PublishBulkSelection(value, originalInput, originalInput.IsCurrent);
    }

    internal Innvt.Framework.Core.Lifetime.ObservablePublicationResult TrySetBulkSelectionProjection(
        bool value, Func<bool> stillOriginal)
    {
        if (!stillOriginal()) return Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Refused;
        if (IsSelected == value) return Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Unchanged;
        return PublishBulkSelection(value, null, stillOriginal);
    }

    private Innvt.Framework.Core.Lifetime.ObservablePublicationResult PublishBulkSelection(
        bool value, MainWindowViewModel.BulkSelectionRowInput? originalInput, Func<bool> stillOriginal)
    {
        if (!bulkSelectionPublication.TryBegin(this, out var stamp))
            return Innvt.Framework.Core.Lifetime.ObservablePublicationResult.Refused;
        var summary = Summary;
        var revision = SummaryRevision;
        var changed = BulkSelectionChanged;
        bool Current() => bulkSelectionPublication.IsCurrent(this, stamp) &&
            ReferenceEquals(Summary, summary) && SummaryRevision == revision && stillOriginal();
        return bulkSelectionPublication.TryPublish(this, stamp,
            _ => MailSelectionFlag.For(value), [nameof(IsSelected)], Current,
            static (before, after) => before.Value == after.Value,
            OnPropertyChanging, _ =>
            {
                if (!Current()) return;
                OnPropertyChanged(nameof(AccessibilityLabel));
                if (!Current()) return;
                OnPropertyChanged(nameof(BulkSelectionAccessibilityLabel));
                if (!Current()) return;
                if (originalInput is not null) changed!(originalInput);
                else SelectionChanged?.Invoke();
                if (Current()) OnPropertyChanged(nameof(IsSelected));
            });
    }

    public void ReplaceSummary(MailMessageSummary summary,
        Action<MailMessageSummary, long, MailMessageSummary, long>? stored = null)
    {
        var previous = Summary;
        var previousRevision = SummaryRevision;
        AdvanceSummaryRevision();
        Summary = summary;
        // The original reader receives its actual storage observation before
        // a Changed subscriber can throw or introduce a newer row intent.
        stored?.Invoke(previous, previousRevision, summary, SummaryRevision);
        OnPropertyChanged(string.Empty);
    }

    private void AdvanceSummaryRevision()
    {
        while (true)
        {
            var current = Interlocked.Read(ref summaryRevision);
            if (current == long.MaxValue)
                throw new InvalidOperationException("The message-row summary revision is exhausted.");
            if (Interlocked.CompareExchange(ref summaryRevision, current + 1, current) == current)
                return;
        }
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

public sealed partial class AttachmentViewModel : ViewModelBase, IDisposable
{
    public AttachmentViewModel(
        AttachmentMetadata attachment,
        Func<AttachmentViewModel, Task>? saveAsync = null,
        Func<AttachmentViewModel, Task>? previewAsync = null,
        Func<AttachmentViewModel, Task>? openAsync = null,
        Func<AttachmentViewModel, Task>? recoverAsync = null,
        Func<bool>? canAct = null,
        bool requiresFullAccountRecoveryConfirmation = false)
    {
        Attachment = attachment;
        Name = attachment.FileName;
        ContentType = attachment.ContentType;
        SizeBytes = attachment.SizeBytes;
        Decision = AttachmentOpenPolicy.HighProfileDefault.Evaluate(attachment);
        actionLease = canAct ?? (static () => true);
        this.requiresFullAccountRecoveryConfirmation =
            requiresFullAccountRecoveryConfirmation;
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

    private readonly Func<bool> actionLease;
    private readonly bool requiresFullAccountRecoveryConfirmation;

    public bool HasActionLease => actionLease();

    internal void NotifyActionEligibilityChanged() => NotifyActionEligibilityChanged(null);

    internal void NotifyActionEligibilityChanged(Func<bool>? continuation)
    {
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(HasActionLease));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanSave));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanPreview));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanOpen));
        if (continuation?.Invoke() == false) return;
        OnPropertyChanged(nameof(CanRecover));
        if (continuation?.Invoke() == false) return;
        SaveCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        PreviewCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        OpenCommand.NotifyCanExecuteChanged();
        if (continuation?.Invoke() == false) return;
        RecoverCommand.NotifyCanExecuteChanged();
    }

    public string SizeLabel => FileSizeLabels.Format(SizeBytes);

    public string OpenStateLabel => IsBlocked ? "Blocked" : "Confirm";

    public bool IsBlocked =>
        Decision != AttachmentOpenDecision.AllowWithConfirmation || IsContentBlocked;

    public bool CanSave => HasActionLease && !IsBlocked;

    public bool CanPreview => HasActionLease && !IsBlocked;

    public bool CanOpen => HasActionLease && !IsBlocked;

    public bool CanRecover => HasActionLease && !IsBlocked;

    private sealed record UnsafeContentBlock(string Reason);
    private UnsafeContentBlock? unsafeContentBlock;

    // The reason and blocked decision become visible in one atomic read.
    // A presentation lease never reverses a proven unsafe-content block.
    public bool IsContentBlocked => Volatile.Read(ref unsafeContentBlock) is not null;
    public string ContentBlockReason => Volatile.Read(ref unsafeContentBlock)?.Reason ?? string.Empty;

    public IAsyncRelayCommand SaveCommand { get; }

    public IAsyncRelayCommand PreviewCommand { get; }

    public IAsyncRelayCommand OpenCommand { get; }

    public IAsyncRelayCommand RecoverCommand { get; }

    private sealed class ActionStatusCell(string initial)
    {
        internal string Value = initial;
        internal long Intent;
        internal int NotificationDepth;
        internal bool PendingNotification;
        internal bool NotificationHeld;
    }

    private readonly ActionStatusCell saveStatusCell = new(string.Empty);
    private readonly ActionStatusCell openStatusCell = new(string.Empty);

    internal readonly record struct ActionStatusReceipt(
        bool Stored, bool Confirmed, Exception? NotificationFault);

    public string SaveStatus
    {
        get => Volatile.Read(ref saveStatusCell.Value);
        set
        {
            var receipt = TrySetSaveStatusOwned(value, static () => true);
            if (receipt.NotificationFault is { } fault)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    public string OpenStatus
    {
        get => Volatile.Read(ref openStatusCell.Value);
        set
        {
            var receipt = TrySetOpenStatusOwned(value, static () => true);
            if (receipt.NotificationFault is { } fault)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    internal ActionStatusReceipt TrySetSaveStatusOwned(string value, Func<bool> owns) =>
        TrySetActionStatusOwned(saveStatusCell, nameof(SaveStatus), value, owns);

    internal ActionStatusReceipt TrySetOpenStatusOwned(string value, Func<bool> owns) =>
        TrySetActionStatusOwned(openStatusCell, nameof(OpenStatus), value, owns);

    private ActionStatusReceipt TrySetActionStatusOwned(
        ActionStatusCell cell, string propertyName, string value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(ref cell.Intent);
        bool OwnsIntent() => Volatile.Read(ref previewDisposed) == 0 &&
            owns() && intent == Volatile.Read(ref cell.Intent);
        if (!OwnsIntent()) return new(false, false, null);
        var prior = Volatile.Read(ref cell.Value);
        if (string.Equals(prior, value, StringComparison.Ordinal))
        {
            if (!cell.NotificationHeld && cell.NotificationDepth == 0 &&
                !cell.PendingNotification)
                return new(true, OwnsIntent(), null);
            var replayFault = NotifyActionStatus(cell, propertyName);
            return new(true, replayFault is null && !cell.NotificationHeld &&
                cell.NotificationDepth == 0 && !cell.PendingNotification &&
                OwnsIntent(), replayFault);
        }
        try { OnPropertyChanging(propertyName); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return new(false, false, error); }
        if (!OwnsIntent() ||
            !ReferenceEquals(Interlocked.CompareExchange(ref cell.Value, value, prior), prior))
            return new(false, false, null);
        var fault = NotifyActionStatus(cell, propertyName);
        return new(true, fault is null && !cell.NotificationHeld &&
            OwnsIntent() && cell.NotificationDepth == 0 &&
            !cell.PendingNotification, fault);
    }

    private Exception? NotifyActionStatus(ActionStatusCell cell, string propertyName)
    {
        cell.PendingNotification = true;
        if (cell.NotificationDepth != 0) return null;
        Exception? firstFault = null;
        var deliveries = 0;
        while (cell.PendingNotification && deliveries++ < 16)
        {
            cell.PendingNotification = false;
            cell.NotificationDepth++;
            try { OnPropertyChanged(propertyName); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { firstFault ??= error; }
            finally { cell.NotificationDepth--; }
        }
        if (cell.PendingNotification)
        {
            firstFault ??= new InvalidOperationException(
                "The attachment action status changed repeatedly during notification.");
            cell.PendingNotification = false;
        }
        // A thrown subscriber may have prevented a later binding from seeing
        // the stored value. A later owned equal-value publication replays it.
        cell.NotificationHeld = firstFault is not null;
        return firstFault;
    }

    private bool isOpenConfirmationArmed;
    private long openConfirmationIntentRevision;
    private int openConfirmationNotificationDepth;
    private bool openConfirmationNotificationPending;
    private bool openConfirmationNotificationHeld;

    internal long OpenConfirmationIntentRevision =>
        Volatile.Read(ref openConfirmationIntentRevision);

    // A retired reader is already masked. Clearing its first-click authority
    // without a callback prevents a stale row from offering a second click.
    internal void RetireOpenConfirmationWithoutNotifications()
    {
        Interlocked.Increment(ref openConfirmationIntentRevision);
        Volatile.Write(ref isOpenConfirmationArmed, false);
        // Keep any raw-event debt on a retained row. A later owned, equal
        // false publication must still be able to reconcile its bindings.
    }

    internal readonly record struct OpenConfirmationReceipt(
        bool Stored, bool Confirmed, Exception? NotificationFault);

    public bool IsOpenConfirmationArmed
    {
        get => isOpenConfirmationArmed;
        set
        {
            var receipt = TrySetOpenConfirmationOwned(value, static () => true);
            if (receipt.NotificationFault is { } fault)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    public string OpenActionLabel => IsOpenConfirmationArmed ? "Confirm Open" : "Open";

    internal OpenConfirmationReceipt TrySetOpenConfirmationOwned(
        bool value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        var intent = Interlocked.Increment(ref openConfirmationIntentRevision);
        bool OwnsIntent() => Volatile.Read(ref previewDisposed) == 0 &&
            owns() && intent == Volatile.Read(ref openConfirmationIntentRevision);
        if (!OwnsIntent()) return new(false, false, null);
        if (isOpenConfirmationArmed == value)
        {
            if (!openConfirmationNotificationHeld &&
                openConfirmationNotificationDepth == 0 &&
                !openConfirmationNotificationPending)
                return new(true, OwnsIntent(), null);
            var replayFault = NotifyOpenConfirmation();
            return new(true, replayFault is null &&
                !openConfirmationNotificationHeld &&
                openConfirmationNotificationDepth == 0 &&
                !openConfirmationNotificationPending && OwnsIntent(), replayFault);
        }
        try { OnPropertyChanging(nameof(IsOpenConfirmationArmed)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return new(false, false, error); }
        if (!OwnsIntent()) return new(false, false, null);
        isOpenConfirmationArmed = value;
        var fault = NotifyOpenConfirmation();
        return new(true, fault is null && !openConfirmationNotificationHeld &&
            OwnsIntent() &&
            openConfirmationNotificationDepth == 0 &&
            !openConfirmationNotificationPending, fault);
    }

    private Exception? NotifyOpenConfirmation()
    {
        openConfirmationNotificationPending = true;
        if (openConfirmationNotificationDepth != 0) return null;
        Exception? firstFault = null;
        var deliveries = 0;
        while (openConfirmationNotificationPending && deliveries++ < 16)
        {
            openConfirmationNotificationPending = false;
            openConfirmationNotificationDepth++;
            try
            {
                foreach (var name in new[] { nameof(OpenActionLabel),
                    nameof(OpenActionAccessibilityLabel), nameof(OpenActionHelpText),
                    nameof(IsOpenConfirmationArmed) })
                {
                    try { OnPropertyChanged(name); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { firstFault ??= error; }
                }
            }
            finally { openConfirmationNotificationDepth--; }
        }
        if (openConfirmationNotificationPending)
        {
            firstFault ??= new InvalidOperationException(
                "The attachment open confirmation changed repeatedly during notification.");
            openConfirmationNotificationPending = false;
        }
        openConfirmationNotificationHeld = firstFault is not null;
        return firstFault;
    }

    private bool isRecoveryConfirmationArmed;
    private long recoveryConfirmationIntentRevision;
    private int recoveryConfirmationNotificationDepth;
    private bool recoveryConfirmationNotificationPending;

    internal readonly record struct RecoveryConfirmationReceipt(
        bool Stored, bool Confirmed, Exception? NotificationFault);

    public bool IsRecoveryConfirmationArmed =>
        Volatile.Read(ref isRecoveryConfirmationArmed);

    // Files-page retirement first masks the whole row collection. Clearing
    // this old row's arm must not invoke a callback from inside that hold or
    // disposal boundary; a new row can only arm through a new user action.
    internal void RetireRecoveryConfirmationWithoutNotifications()
    {
        Interlocked.Increment(ref recoveryConfirmationIntentRevision);
        Volatile.Write(ref isRecoveryConfirmationArmed, false);
    }

    public string RecoveryActionLabel =>
        !requiresFullAccountRecoveryConfirmation ? "Recover" :
        IsRecoveryConfirmationArmed ? "Confirm Full Account Sync" : "Check Recovery";

    internal RecoveryConfirmationReceipt TrySetRecoveryConfirmationOwned(
        bool value, Func<bool> owns)
    {
        ArgumentNullException.ThrowIfNull(owns);
        if (!requiresFullAccountRecoveryConfirmation)
            return new(false, false, null);
        var intent = Interlocked.Increment(ref recoveryConfirmationIntentRevision);
        bool OwnsIntent() => Volatile.Read(ref previewDisposed) == 0 &&
            owns() && intent == Volatile.Read(ref recoveryConfirmationIntentRevision);
        if (!OwnsIntent()) return new(false, false, null);
        if (IsRecoveryConfirmationArmed == value)
            return new(true, OwnsIntent(), null);
        try { OnPropertyChanging(nameof(IsRecoveryConfirmationArmed)); }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return new(false, false, error); }
        if (!OwnsIntent()) return new(false, false, null);
        Volatile.Write(ref isRecoveryConfirmationArmed, value);
        var fault = NotifyRecoveryConfirmation();
        return new(true, fault is null && OwnsIntent() &&
            recoveryConfirmationNotificationDepth == 0 &&
            !recoveryConfirmationNotificationPending, fault);
    }

    private Exception? NotifyRecoveryConfirmation()
    {
        recoveryConfirmationNotificationPending = true;
        if (recoveryConfirmationNotificationDepth != 0) return null;
        Exception? firstFault = null;
        var deliveries = 0;
        while (recoveryConfirmationNotificationPending && deliveries++ < 16)
        {
            recoveryConfirmationNotificationPending = false;
            recoveryConfirmationNotificationDepth++;
            try
            {
                foreach (var name in new[] { nameof(RecoveryActionLabel),
                    nameof(RecoverActionAccessibilityLabel), nameof(RecoverActionHelpText),
                    nameof(IsRecoveryConfirmationArmed) })
                {
                    try { OnPropertyChanged(name); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { firstFault ??= error; }
                }
            }
            finally { recoveryConfirmationNotificationDepth--; }
        }
        if (recoveryConfirmationNotificationPending)
        {
            firstFault ??= new InvalidOperationException(
                "The attachment recovery confirmation changed repeatedly during notification.");
            recoveryConfirmationNotificationPending = false;
        }
        return firstFault;
    }

    private sealed record PreviewPresentation(Bitmap? Image, string Text, string Status);
    private PreviewPresentation previewPresentation =
        new(null, string.Empty, "Preview not loaded.");
    private long previewIntentRevision;
    private int previewDisposed;
    private int previewNotificationDepth;
    private bool previewNotificationPending;
    private bool previewNotificationHeld;

    internal readonly record struct PreviewPublicationReceipt(
        bool Stored, bool Confirmed, Exception? NotificationFault);

    public string PreviewStatus
    {
        get => Volatile.Read(ref previewPresentation).Status;
        set => SetLegacyPreview(value, static (prior, changed) => prior with { Status = changed });
    }

    public string PreviewText
    {
        get => Volatile.Read(ref previewPresentation).Text;
        set => SetLegacyPreview(value, static (prior, changed) => prior with { Text = changed });
    }

    public Bitmap? PreviewImage
    {
        get => Volatile.Read(ref previewPresentation).Image;
        set
        {
            var prior = Volatile.Read(ref previewPresentation);
            var receipt = TryPublishPreviewOwnedCore(value, prior.Text, prior.Status,
                static () => true, prior);
            if (!receipt.Stored && value is not null &&
                !ReferenceEquals(prior.Image, value) &&
                !ReferenceEquals(Volatile.Read(ref previewPresentation).Image, value))
                value.Dispose();
            if (receipt.NotificationFault is { } fault)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
        }
    }

    public bool HasPreview => !string.IsNullOrWhiteSpace(PreviewText);
    public bool HasImagePreview => PreviewImage is not null;

    private void SetLegacyPreview(string value,
        Func<PreviewPresentation, string, PreviewPresentation> change)
    {
        ArgumentNullException.ThrowIfNull(value);
        // Re-read after any nested callback; a legacy property edit still
        // publishes through the same atomic state and notification owner.
        var prior = Volatile.Read(ref previewPresentation);
        var next = change(prior, value);
        var receipt = TryPublishPreviewOwnedCore(next.Image, next.Text, next.Status,
            static () => true, prior);
        if (receipt.NotificationFault is { } fault)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fault).Throw();
    }

    internal PreviewPublicationReceipt TryPublishPreviewOwned(
        Bitmap? image, string text, string status, Func<bool> owns) =>
        TryPublishPreviewOwnedCore(image, text, status, owns, expected: null);

    internal PreviewPublicationReceipt TrySetPreviewStatusOwned(
        string status, Func<bool> owns)
    {
        var prior = Volatile.Read(ref previewPresentation);
        return TryPublishPreviewOwnedCore(prior.Image, prior.Text, status, owns, prior);
    }

    private PreviewPublicationReceipt TryPublishPreviewOwnedCore(
        Bitmap? image, string text, string status, Func<bool> owns,
        PreviewPresentation? expected)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(owns);
        // Reserve before equality or PropertyChanging. An equal nested edit
        // is still a newer intent and prevents the older setter from storing.
        var intent = Interlocked.Increment(ref previewIntentRevision);
        bool OwnsIntent() => Volatile.Read(ref previewDisposed) == 0 &&
            owns() && intent == Volatile.Read(ref previewIntentRevision);
        if (!OwnsIntent()) return new(false, false, null);
        var prior = Volatile.Read(ref previewPresentation);
        if (expected is not null && !ReferenceEquals(expected, prior))
            return new(false, false, null);
        var imageChanged = !ReferenceEquals(prior.Image, image);
        var textChanged = !string.Equals(prior.Text, text, StringComparison.Ordinal);
        var statusChanged = !string.Equals(prior.Status, status, StringComparison.Ordinal);
        if (!imageChanged && !textChanged && !statusChanged)
        {
            if (!previewNotificationHeld && previewNotificationDepth == 0 &&
                !previewNotificationPending)
                return new(true, OwnsIntent(), null);
            var replayFault = NotifyPreviewPresentation();
            return new(true, replayFault is null && !previewNotificationHeld &&
                previewNotificationDepth == 0 && !previewNotificationPending &&
                OwnsIntent(), replayFault);
        }
        try
        {
            if (imageChanged) OnPropertyChanging(nameof(PreviewImage));
            if (!OwnsIntent() || !ReferenceEquals(Volatile.Read(ref previewPresentation), prior))
                return new(false, false, null);
            if (textChanged) OnPropertyChanging(nameof(PreviewText));
            if (!OwnsIntent() || !ReferenceEquals(Volatile.Read(ref previewPresentation), prior))
                return new(false, false, null);
            if (statusChanged) OnPropertyChanging(nameof(PreviewStatus));
            if (!OwnsIntent() || !ReferenceEquals(Volatile.Read(ref previewPresentation), prior))
                return new(false, false, null);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { return new(false, false, error); }
        var next = new PreviewPresentation(image, text, status);
        if (!ReferenceEquals(Interlocked.CompareExchange(ref previewPresentation, next, prior), prior))
            return new(false, false, null);
        Exception? fault = null;
        if (imageChanged && prior.Image is not null)
        {
            try { prior.Image.Dispose(); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { fault = error; }
        }
        var notificationFault = NotifyPreviewPresentation();
        fault ??= notificationFault;
        return new(true, fault is null && !previewNotificationHeld &&
            previewNotificationDepth == 0 && !previewNotificationPending && OwnsIntent() &&
            ReferenceEquals(Volatile.Read(ref previewPresentation), next), fault);
    }

    private Exception? NotifyPreviewPresentation()
    {
        previewNotificationPending = true;
        if (previewNotificationDepth != 0)
        {
            previewNotificationHeld = true;
            return null;
        }
        Exception? firstFault = null;
        var deliveries = 0;
        while (previewNotificationPending && deliveries++ < 16)
        {
            previewNotificationPending = false;
            previewNotificationDepth++;
            try
            {
                // PropertyChanged carries no old value. If a listener admits
                // a newer preview, every later listener observes that newer
                // atomic snapshot and the nested publication requests replay.
                foreach (var name in new[] { nameof(PreviewImage), nameof(PreviewText),
                    nameof(PreviewStatus), nameof(HasImagePreview), nameof(HasPreview) })
                {
                    try { OnPropertyChanged(name); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { firstFault ??= error; }
                }
            }
            finally { previewNotificationDepth--; }
        }
        if (previewNotificationPending)
        {
            firstFault ??= new InvalidOperationException(
                "The attachment preview changed repeatedly during notification.");
            previewNotificationPending = false;
        }
        // A callback may publish a newer atomic snapshot while an older
        // notification is active. The outermost pass replays the latest
        // snapshot; any fault leaves debt for a later owned equal-value retry.
        previewNotificationHeld = firstFault is not null;
        return firstFault;
    }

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
            : requiresFullAccountRecoveryConfirmation
                ? "Attachment is allowed after review. Preview reads safe local text or metadata, Open prepares a safe local copy after confirmation, Save exports locally, and Check Recovery may offer full original-account sync with a separate confirmation."
                : "Attachment is allowed after review. Preview reads safe local text or metadata, Open prepares a safe local copy after confirmation, Save exports locally, and Recover retries missing content.";

    public void BlockUnsafeContent(string reason, Func<bool>? ownerCurrent = null,
        Action<Action>? safetyActorDispatch = null)
    {
        var normalized = string.IsNullOrWhiteSpace(reason)
            ? "Unsafe content was detected."
            : reason.Trim();
        // This commit has no callback or presentation-owner check before it.
        // Even if an off-actor inspector races a held/released Files result,
        // every subsequent CanSave/CanOpen/CanRecover/CanPreview read is false.
        var firstBlock = Interlocked.CompareExchange(
            ref unsafeContentBlock, new UnsafeContentBlock(normalized), null) is null;
        // Preview supplies its exact actor callback. Legacy callers preserve
        // their original inline notification and cleanup behavior; global
        // Avalonia presence must not move a bound headless owner's callbacks.
        void Dispatch(Action action)
        {
            if (safetyActorDispatch is { } bound) bound(action);
            else action();
        }
        if (firstBlock) Dispatch(NotifyUnsafeContentBlocked);

        Dispatch(() =>
        {
            if (ownerCurrent?.Invoke() == false) return;
            PreviewImage = null;
            if (ownerCurrent?.Invoke() == false) return;
            PreviewText = string.Empty;
            if (ownerCurrent?.Invoke() == false) return;
            PreviewStatus = "Preview blocked after attachment content inspection.";
            if (ownerCurrent?.Invoke() == false) return;
            SaveStatus = "Save blocked after attachment content inspection.";
            if (ownerCurrent?.Invoke() == false) return;
            OpenStatus = "Open blocked after attachment content inspection.";
            if (ownerCurrent?.Invoke() == false) return;
            IsOpenConfirmationArmed = false;
            if (requiresFullAccountRecoveryConfirmation)
            {
                var recovery = TrySetRecoveryConfirmationOwned(false,
                    ownerCurrent ?? (static () => true));
                if (recovery.NotificationFault is { } fault) throw fault;
            }
        });
    }

    private void NotifyUnsafeContentBlocked()
    {
        OnPropertyChanged(nameof(ContentBlockReason));
        OnPropertyChanged(nameof(IsContentBlocked));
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

    private Bitmap? unconfirmedRetiredPreview;
    private Exception? previewRetirementFailure;
    internal bool HasUnconfirmedRetiredPreview => unconfirmedRetiredPreview is not null;
    internal Exception? PreviewRetirementFailure => previewRetirementFailure;

    public void Dispose()
    {
        if (Volatile.Read(ref previewDisposed) != 0)
        {
            if (previewRetirementFailure is { } priorFailure)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(priorFailure).Throw();
            return;
        }
        var beforeDestructiveRetirement = Volatile.Read(ref previewPresentation).Image;
        if (Interlocked.Exchange(ref previewDisposed, 1) != 0) return;
        unconfirmedRetiredPreview = beforeDestructiveRetirement;
        try
        {
            Interlocked.Increment(ref previewIntentRevision);
            Interlocked.Increment(ref openConfirmationIntentRevision);
            Interlocked.Increment(ref recoveryConfirmationIntentRevision);
            Interlocked.Increment(ref saveStatusCell.Intent);
            Interlocked.Increment(ref openStatusCell.Intent);
            while (true)
            {
                var prior = Volatile.Read(ref previewPresentation);
                if (prior.Image is null) { unconfirmedRetiredPreview = null; return; }
                unconfirmedRetiredPreview = prior.Image;
                var cleared = prior with { Image = null };
                if (!ReferenceEquals(Interlocked.CompareExchange(
                        ref previewPresentation, cleared, prior), prior)) continue;
                prior.Image.Dispose();
                unconfirmedRetiredPreview = null;
                return;
            }
        }
        catch (Exception error) { previewRetirementFailure ??= error; throw; }
    }

    public string PreviewActionAccessibilityLabel => $"Preview attachment {Name}";

    public string PreviewActionHelpText =>
        "Loads a local preview when safe. Text files show safe text, image files show an in-app preview, and other binary files show metadata only.";

    public string OpenActionAccessibilityLabel =>
        IsOpenConfirmationArmed ? $"Confirm default-app handoff for attachment {Name}" :
            $"Open attachment {Name}";

    public string OpenActionHelpText =>
        IsOpenConfirmationArmed
            ? "Confirm the inspected local export and operating-system handoff to the default app. Tapal cannot observe whether that app finishes opening the file."
            : "First click arms confirmation. A second click exports an inspected local copy and asks the operating system to open it. Blocked attachments cannot be opened.";

    public string SaveActionAccessibilityLabel => $"Save attachment {Name}";

    public string SaveActionHelpText =>
        "Exports this attachment to Tapal's local attachments export folder when allowed by the safety policy.";

    public string RecoverActionAccessibilityLabel =>
        !requiresFullAccountRecoveryConfirmation
            ? $"Recover attachment {Name}"
            : IsRecoveryConfirmationArmed
            ? $"Confirm full account sync for attachment {Name}"
            : $"Check recovery for attachment {Name}";

    public string RecoverActionHelpText =>
        !requiresFullAccountRecoveryConfirmation
            ? "Retries provider sync for this attachment when local content is missing and the file is allowed by the safety policy."
            : IsRecoveryConfirmationArmed
            ? "Confirm a full sync of the original account. The sync may also replay queued provider actions. This is not an attachment-only or read-only download."
            : "Checks this attachment and its original account first. If content is missing, a separate confirmation is required before full account sync, which may replay queued provider actions.";
}

public sealed class ContactViewModel
{
    private readonly Func<string?, bool>? isCachedProviderPhotoUri;

    public ContactViewModel(
        Contact contact,
        ContactCard? card = null,
        SenderPreferenceViewModel? senderPreference = null,
        Func<string?, bool>? isCachedProviderPhotoUri = null)
    {
        Contact = contact;
        Card = card;
        SenderPreference = senderPreference;
        this.isCachedProviderPhotoUri = isCachedProviderPhotoUri;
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

    public bool CanDisplayAvatarPhoto => AvatarPhotoSource is not null;

    public bool ShowAvatarInitials => !CanDisplayAvatarPhoto;

    public string AvatarPhotoLabel => HasAvatarPhoto
        ? CanDisplayAvatarPhoto
            ? "Contact photo"
            : "Photo unavailable locally"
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
        : Card is { RelatedMessageCount: > 0 } ? "Message dates unknown" : "No recent message";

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
        avatarPhotoSource = AvatarIdentity.TryLoadAdmittedPhoto(AvatarPhotoUri, isCachedProviderPhotoUri);
        return avatarPhotoSource;
    }
}

public sealed class ContactMergeCandidateViewModel : ObservableObject
{
    private ContactMergeSurvivorOptionViewModel? selectedSurvivor;
    private long survivorSelectionRevision;

    // A-B-A survivor choices revoke an older review even when the same card
    // is selected again before its confirmation is invoked.
    public long SurvivorSelectionRevision => survivorSelectionRevision;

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
            if (ReferenceEquals(selectedSurvivor, value)) return;
            var originalRevision = survivorSelectionRevision;
            var nextRevision = checked(originalRevision + 1);
            // Revoke a prior approval before the first observable callback;
            // even a throwing or reentrant setter is a newer choice attempt.
            survivorSelectionRevision = nextRevision;
            OnPropertyChanging(nameof(SelectedSurvivor));
            // A changing observer may make a newer choice before this setter
            // assigns its backing field. Do not restore the older choice.
            if (survivorSelectionRevision != nextRevision) return;
            selectedSurvivor = value;
            OnPropertyChanged(nameof(SelectedSurvivor));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(SelectedSurvivorContact));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(SelectedSurvivorLabel));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(PrimaryName));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(PrimaryEmail));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(NonSurvivorContacts));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(DuplicateNames));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(HasProviderConflict));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(CanMerge));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(Detail));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(ProviderLinkDetail));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(NextStep));
            if (survivorSelectionRevision != nextRevision) return;
            OnPropertyChanged(nameof(AccessibilityLabel));
            if (survivorSelectionRevision != nextRevision) return;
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

    public string ResolutionKey => ContactMergeDecisionProvenance.CreateResolutionKey(AllContacts);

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

    private IReadOnlyList<(string AccountId, string ProviderId)> ProviderBindings =>
        AllContacts
            .Where(contact => !string.IsNullOrWhiteSpace(contact.ExternalUid))
            .Select(contact => (contact.SourceAccountId?.Trim() ?? string.Empty, contact.ExternalUid!.Trim()))
            .Distinct()
            .ToArray();

    public int ProviderLinkCount => ProviderBindings.Count;

    public bool HasProviderConflict
    {
        get
        {
            var bindings = ProviderBindings;
            if (bindings.Any(binding => binding.AccountId.Length == 0) || bindings.Count > 1)
            {
                return true;
            }

            if (bindings.Count == 0)
            {
                return false;
            }

            var survivor = SelectedSurvivorContact;
            return !string.Equals(survivor.SourceAccountId?.Trim(), bindings[0].AccountId, StringComparison.Ordinal) ||
                !string.Equals(survivor.ExternalUid?.Trim(), bindings[0].ProviderId, StringComparison.Ordinal);
        }
    }

    public bool CanMerge => !HasProviderConflict;

    public string ProviderLinkDetail
    {
        get
        {
            if (ProviderBindings.Any(binding => binding.AccountId.Length == 0))
            {
                return "Provider conflict: a linked card has no proven source account. Keep these cards separate.";
            }

            return ProviderLinkCount switch
            {
                0 => "All matching cards are local-only.",
                > 1 => "Provider conflict: multiple account-scoped links exist. Keep these cards separate.",
                _ when HasProviderConflict => "Choose the provider-linked card as survivor before merging.",
                _ => "The survivor's provider link will be preserved on the merged local card and can be reviewed for explicit provider sync."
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
        DateLabel = item.Message.HasKnownDate ? item.Message.Date.LocalDateTime.ToString("MMM d, HH:mm") : "Unknown date";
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
        RegistrationPath = descriptor.RegistrationPath;
        Sha256 = descriptor.Sha256;
        VerifiedAtUtc = descriptor.VerifiedAtUtc;
        CanVerify = descriptor.CanVerify;
        CanForget = descriptor.CanForget;
    }

    public string Name { get; }

    public string Path { get; }

    public long SizeBytes { get; }

    public string Format { get; }

    public string Health { get; }

    public string MemoryEstimate { get; }

    public bool IsImported { get; }

    public string RegistrationPath { get; }

    public string? Sha256 { get; }

    public DateTimeOffset? VerifiedAtUtc { get; }

    public bool CanVerify { get; }

    public bool CanForget { get; }

    public bool IsReady => string.Equals(Health, "Verified", StringComparison.OrdinalIgnoreCase);

    public string SourceLabel => !IsImported
        ? $"Discovered model file: {RegistrationPath}"
        : string.Equals(RegistrationPath, Path, StringComparison.Ordinal)
            ? $"Added model file: {RegistrationPath}"
            : $"Added model folder: {RegistrationPath}";

    public string SizeLabel => FormatBytes(SizeBytes);

    public string VerificationLabel => Sha256 is not null && VerifiedAtUtc is not null
        ? $"SHA-256 {Sha256[..12]}; verified {VerifiedAtUtc.Value.ToLocalTime():g}"
        : Health == "Needs verification"
            ? "Verify this file before a local runtime can use it."
            : "Verification is not current.";

    public string AccessibilityLabel =>
        $"{Name}, {Health}, {Format}, {SourceLabel}, {SizeLabel}. {MemoryEstimate}. {VerificationLabel}";

    public string AccessibilityHelpText =>
        "Cataloged local model reference. Current Assistant workflows do not execute model weights yet. Verify recomputes its local fingerprint; Forget removes only Tapal's reference and never deletes the model file.";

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
        DateLabel = hit.Message.HasKnownDate ? hit.Message.Date.LocalDateTime.ToString("MMM d, HH:mm") : "Unknown date";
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

public sealed record CleaningPreferenceAccountOptionViewModel(string AccountId, string Label);

public sealed record CleaningSavedChoiceViewModel(string AccountId, string GroupId, string Label);

public sealed record CleaningLegacyChoiceViewModel(string Label);

public sealed class CleaningGroupViewModel : ViewModelBase
{
    private string learnedDecisionLabel = string.Empty;
    private string learnedDecisionDetail = string.Empty;

    public CleaningGroupViewModel(
        CleaningGroupCandidate group,
        CleaningGroupPreference? preference = null,
        string? accountDisplayLabel = null)
    {
        Id = group.Id;
        PreferenceGroupId = string.IsNullOrWhiteSpace(group.SourceGroupId) ? group.Id : group.SourceGroupId;
        PreferenceRemovalGroupId = preference?.GroupId ?? PreferenceGroupId;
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
        HasNoSafeSamples = Samples.Count == 0;
        NoSafeSamplesLabel = group.ProtectedCount > 0
            ? $"No safe representative samples are available. {group.ProtectedCount} protected message(s) are excluded; review the protected count and risk signals above."
            : "No safe representative samples are available for this group.";
        CountLabel = group.Count == 1 ? "1 message" : $"{group.Count} messages";
        EligibilityLabel = BuildEligibilityLabel(group.EligibleCount, group.ProtectedCount);
        ScopeLabel = accountDisplayLabel is null
            ? $"{group.AccountCount} account(s), {group.FolderCount} folder(s)"
            : $"Account: {accountDisplayLabel}; {group.FolderCount} folder(s)";
        DateRangeLabel = !group.HasKnownDates
            ? "Unknown dates"
            : $"{group.OldestMessageAt.LocalDateTime:MMM d, yyyy} - {group.NewestMessageAt.LocalDateTime:MMM d, yyyy}" +
              (group.UnknownDateCount > 0 ? $" · {group.UnknownDateCount} unknown date(s)" : string.Empty);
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
            CleaningGroupPreferenceKind.Keep => "Saved for this account: keep for review",
            CleaningGroupPreferenceKind.NeverSuggest => "Saved for this account: hide from suggestions",
            CleaningGroupPreferenceKind.AlwaysApplyAction when !string.IsNullOrWhiteSpace(preference.ActionLabel) =>
                $"Saved for this account: {preference.ActionLabel}",
            CleaningGroupPreferenceKind.AlwaysApplyAction => "Saved for this account: remember action",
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
                "You chose to keep this group for this account. Clear the choice to reverse it.",
            CleaningGroupPreferenceKind.NeverSuggest =>
                "You chose to hide this group for this account. Clear the choice to reverse it.",
            CleaningGroupPreferenceKind.AlwaysApplyAction when !string.IsNullOrWhiteSpace(preference.ActionLabel) =>
                $"You chose to suggest {preference.ActionLabel} for this account. Mail actions still need approval.",
            CleaningGroupPreferenceKind.AlwaysApplyAction =>
                "You chose to remember an action for this account. Mail actions still need approval.",
            _ => string.Empty
        };
    }

    public string Id { get; }

    public string PreferenceGroupId { get; }

    // Forget targets the actually displayed saved choice; new saves still
    // use PreferenceGroupId and cannot inherit an older action scope.
    public string PreferenceRemovalGroupId { get; }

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

    public bool HasNoSafeSamples { get; }

    public string NoSafeSamplesLabel { get; }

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
        AccountLabel = $"Account: {sample.AccountId}";
        DateLabel = sample.HasKnownDate ? sample.Date.LocalDateTime.ToString("MMM d, HH:mm") : "Unknown date";
        StateLabel = sample.IsRead ? "Read" : "Unread";
        MetadataLabel = $"{DateLabel} · {AccountLabel}";
    }

    public string Subject { get; }

    public string Sender { get; }

    public string AccountLabel { get; }

    public string DateLabel { get; }

    public string MetadataLabel { get; }

    public string StateLabel { get; }

    public string AccessibilityLabel =>
        $"{Subject}. {StateLabel}. From {Sender}. {MetadataLabel}.";

    public string AccessibilityHelpText =>
        "Sample message metadata used to explain why this cleanup group was suggested. Review it before approving any grouped cleanup decision.";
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
    // The bitmap and every property derived from it move in one actor-owned
    // snapshot. A notification can reenter selection, but it cannot observe
    // the new bitmap with the previous loading/status/byte-count fields.
    private sealed record Presentation(
        Bitmap? Image, int LoadedBytes, bool IsLoading, string Status,
        RemoteMessageDecodedBudget.Candidate? DecodedOwner);

    // A callback may reenter another image action after storage has changed.
    // Keep the undelivered property family with that exact snapshot so an
    // equal-state action can finish a faulted notification without reviving
    // an older snapshot or recursively notifying the same property.
    private sealed class PendingPropertyNotifications(
        Presentation snapshot, int remaining)
    {
        public Presentation Snapshot { get; } = snapshot;
        public int Remaining { get; set; } = remaining;
        public bool IsDraining { get; set; }
        public Func<bool>? ReentrantRecoveryOwner { get; set; }
        public bool ReentrantRecoveryAttempted { get; set; }
    }

    private static readonly string[] PresentationPropertyNames =
    [
        nameof(Image), nameof(LoadedBytes), nameof(IsLoading), nameof(Status),
        nameof(HasImage), nameof(IsBlockedPlaceholderVisible),
        nameof(CanRequestLoad), nameof(AccessibilityHelpText)
    ];

    private Presentation presentation;
    private PendingPropertyNotifications? pendingPropertyNotifications;
    private readonly object presentationStorageGate = new();
    private bool disposed;

    public RemoteMessageImageViewModel(RemoteMessageImageSource source)
        : this(source, new RemoteMessageDecodedBudget())
    {
    }

    internal RemoteMessageImageViewModel(
        RemoteMessageImageSource source, RemoteMessageDecodedBudget decodedBudget)
    {
        Source = source;
        this.decodedBudget = decodedBudget;
        presentation = new(null, 0, false, source.SafetyReason, null);
    }

    private readonly RemoteMessageDecodedBudget decodedBudget;

    public RemoteMessageImageSource Source { get; }

    public string Host => Source.Host;

    public string AlternativeText => Source.AlternativeText;

    public bool IsLikelyTracker => Source.IsLikelyTracker;

    public bool CanRequestLoad
    {
        get
        {
            var current = Volatile.Read(ref presentation);
            return !Volatile.Read(ref disposed) && Source.CanLoad &&
                !Source.IsLikelyTracker &&
                !current.IsLoading && current.Image is null;
        }
    }

    public Bitmap? Image => Volatile.Read(ref presentation).Image;

    public bool HasImage => Volatile.Read(ref presentation).Image is not null;

    public int LoadedBytes => Volatile.Read(ref presentation).LoadedBytes;

    public bool IsBlockedPlaceholderVisible =>
        Volatile.Read(ref presentation).Image is null;

    public string Status => Volatile.Read(ref presentation).Status;

    public bool IsLoading => Volatile.Read(ref presentation).IsLoading;

    public string AccessibilityLabel => Source.AccessibilityLabel;

    public string AccessibilityHelpText
    {
        get
        {
            var current = Volatile.Read(ref presentation);
            return current.Image is not null
                ? $"Loaded remote image from {Host}."
                : current.Status;
        }
    }

    public void SetLoading()
    {
        _ = TrySetLoadingOwned(() => true);
    }

    // The remote producer owns a decoded bitmap until the actor reaches the
    // exact image storage assignment. The callback transfers custody at that
    // point, even if a later observer throws or selects another message.
    internal bool TryAdoptLoaded(
        Bitmap loadedImage, int loadedBytes, string detail,
        Func<bool> stillOwns, Action adopted, out bool budgetRefused,
        out RemoteMessageDecodedBudget.Candidate? candidateCustody)
    {
        ArgumentNullException.ThrowIfNull(loadedImage);
        ArgumentNullException.ThrowIfNull(stillOwns);
        ArgumentNullException.ThrowIfNull(adopted);
        budgetRefused = false;
        candidateCustody = null;
        if (!stillOwns()) return false;
        if (!decodedBudget.TryReserve(loadedImage, out candidateCustody) ||
            candidateCustody is null)
        {
            budgetRefused = true;
            return false;
        }
        // The producer retains candidateCustody across any later hold/report
        // await until this storage invokes adopted or the producer finally
        // disposes the candidate. A rejected candidate is never uncharged
        // while its bitmap is still alive.
        return TryApplyOwned(
            new(loadedImage, loadedBytes, false, detail, candidateCustody),
            stillOwns, adopted);
    }

    internal bool TrySetLoadingOwned(Func<bool> stillOwns)
    {
        var current = Volatile.Read(ref presentation);
        return TryApplyOwned(current with
        {
            IsLoading = true,
            Status = $"Loading a reviewed image from {Host}..."
        }, stillOwns);
    }

    internal bool TrySetUnavailableOwned(string detail, Func<bool> stillOwns)
    {
        return TryApplyOwned(new(null, 0, false, detail, null), stillOwns);
    }

    internal bool TryResetBlockedOwned(Func<bool> stillOwns) =>
        TrySetUnavailableOwned(Source.SafetyReason, stillOwns);

    private bool TryApplyOwned(
        Presentation next, Func<bool> stillOwns, Action? adopted = null)
    {
        ArgumentNullException.ThrowIfNull(stillOwns);
        if (Volatile.Read(ref disposed)) return false;
        if (!stillOwns()) return false;
        var prior = Volatile.Read(ref presentation);
        var imageChanged = !ReferenceEquals(prior.Image, next.Image);
        if (!imageChanged &&
            !ReferenceEquals(prior.DecodedOwner, next.DecodedOwner))
            return false;
        var loadingChanged = prior.IsLoading != next.IsLoading;
        var statusChanged = !string.Equals(prior.Status, next.Status,
            StringComparison.Ordinal);
        var bytesChanged = prior.LoadedBytes != next.LoadedBytes;
        if (!imageChanged && !loadingChanged && !statusChanged && !bytesChanged)
            return DrainCurrentPropertyNotifications(prior, stillOwns);

        bool Before(string property)
        {
            OnPropertyChanging(property);
            return stillOwns() && ReferenceEquals(Volatile.Read(ref presentation), prior);
        }
        if (imageChanged && !Before(nameof(Image))) return false;
        if (loadingChanged && !Before(nameof(IsLoading))) return false;
        if (statusChanged && !Before(nameof(Status))) return false;
        if (bytesChanged && !Before(nameof(LoadedBytes))) return false;
        if (!stillOwns() || !ReferenceEquals(Volatile.Read(ref presentation), prior))
            return false;
        var changedProperties =
            (imageChanged ? (1 << 0) | (1 << 4) | (1 << 5) : 0) |
            (bytesChanged ? 1 << 1 : 0) |
            (loadingChanged ? 1 << 2 : 0) |
            (statusChanged ? 1 << 3 : 0) |
            ((imageChanged || loadingChanged) ? 1 << 6 : 0) |
            ((imageChanged || statusChanged) ? 1 << 7 : 0);
        if (pendingPropertyNotifications is { } pending &&
            ReferenceEquals(pending.Snapshot, prior))
            changedProperties |= pending.Remaining;
        lock (presentationStorageGate)
        {
            if (disposed || !stillOwns() ||
                !ReferenceEquals(Volatile.Read(ref presentation), prior) ||
                (next.DecodedOwner is { } nextOwner &&
                 !nextOwner.IsOwnedBy(decodedBudget)))
                return false;
            pendingPropertyNotifications =
                new PendingPropertyNotifications(next, changedProperties);
            Volatile.Write(ref presentation, next);
            // This callback only marks producer custody as transferred; it
            // does not notify observers. Retirement uses the same gate, so a
            // concurrent Dispose cannot resurrect a stored image.
            adopted?.Invoke();
        }
        if (imageChanged)
        {
            // Keep the old logical bytes reserved until its bitmap really
            // retires; a newer detail can begin decoding in the meantime.
            if (prior.DecodedOwner is { } priorOwner)
                priorOwner.Dispose();
            else
                prior.Image?.Dispose();
        }
        return DrainCurrentPropertyNotifications(next, stillOwns);
    }

    private bool DrainCurrentPropertyNotifications(
        Presentation expected, Func<bool> stillOwns)
    {
        if (!ReferenceEquals(Volatile.Read(ref presentation), expected)) return false;
        var pending = pendingPropertyNotifications;
        if (pending is null || !ReferenceEquals(pending.Snapshot, expected))
            return stillOwns();
        // An equal-state B reentering A's notification is held. A still owes
        // the current snapshot's tail even if B superseded A's operation.
        if (pending.IsDraining)
        {
            pending.ReentrantRecoveryOwner = stillOwns;
            return false;
        }
        pending.IsDraining = true;
        try
        {
            for (var index = 0; index < PresentationPropertyNames.Length; index++)
            {
                if (!ReferenceEquals(Volatile.Read(ref presentation), expected) ||
                    !ReferenceEquals(pendingPropertyNotifications, pending))
                    return false;
                var propertyBit = 1 << index;
                if ((pending.Remaining & propertyBit) == 0) continue;
                // Retire the bit only after the callback returns. A thrown
                // observer leaves this property available to the next
                // actor-owned equal-state recovery attempt.
                OnPropertyChanged(PresentationPropertyNames[index]);
                if (!ReferenceEquals(Volatile.Read(ref presentation), expected) ||
                    !ReferenceEquals(pendingPropertyNotifications, pending))
                    return false;
                pending.Remaining &= ~propertyBit;
            }
            if (ReferenceEquals(pendingPropertyNotifications, pending))
                pendingPropertyNotifications = null;
            return stillOwns() &&
                ReferenceEquals(Volatile.Read(ref presentation), expected);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // If B entered on A's callback and A's observer then threw, B
            // could not drain the same receipt while A was inside it. Make
            // one bounded attempt under B's current owner before preserving
            // A's original callback fault for its actor publication receipt.
            var recoveryOwner = pending.ReentrantRecoveryOwner;
            pending.ReentrantRecoveryOwner = null;
            pending.IsDraining = false;
            if (!pending.ReentrantRecoveryAttempted && recoveryOwner is not null &&
                ReferenceEquals(Volatile.Read(ref presentation), expected) &&
                ReferenceEquals(pendingPropertyNotifications, pending))
            {
                pending.ReentrantRecoveryAttempted = true;
                try
                {
                    if (recoveryOwner())
                        _ = DrainCurrentPropertyNotifications(expected, recoveryOwner);
                }
                catch (Exception retryError) when (retryError is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Reentrant image notification recovery held: {retryError.GetType().Name}");
                }
            }
            throw;
        }
        finally
        {
            pending.IsDraining = false;
        }
    }

    public void SetUnavailable(string detail)
    {
        _ = TrySetUnavailableOwned(detail, () => true);
    }

    public void ResetBlocked()
    {
        _ = TryResetBlockedOwned(() => true);
    }

    private Presentation? unconfirmedRetiredPresentation;
    private Exception? remoteRetirementFailure;
    internal bool HasUnconfirmedRetiredPresentation => unconfirmedRetiredPresentation is not null;
    internal Exception? RemoteRetirementFailure => remoteRetirementFailure;

    public void Dispose()
    {
        Presentation prior;
        lock (presentationStorageGate)
        {
            if (disposed)
            {
                if (remoteRetirementFailure is { } priorFailure)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(priorFailure).Throw();
                return;
            }
            prior = Volatile.Read(ref presentation);
            if (prior.DecodedOwner is not null || prior.Image is not null)
                unconfirmedRetiredPresentation = prior;
            try
            {
                disposed = true;
                Interlocked.Exchange(ref presentation,
                    new Presentation(null, 0, false, Source.SafetyReason, null));
                pendingPropertyNotifications = null;
            }
            catch (Exception error) { remoteRetirementFailure ??= error; throw; }
        }
        try
        {
            if (prior.DecodedOwner is { } priorOwner) priorOwner.Dispose();
            else prior.Image?.Dispose();
            unconfirmedRetiredPresentation = null;
        }
        catch (Exception error) { remoteRetirementFailure ??= error; throw; }
    }
}

public sealed class MessageDetailViewModel
{
    private const int MaximumRemoteContentWitnessHtmlCharacters = 1_000_000;
    private const int MaximumRemoteContentWitnessSenderCharacters = 8_192;

    // This is an ephemeral same-process witness. It retains only a digest of
    // the original HTML, normalized sender and usable-projection state.
    internal static string? CreateRemoteContentWitness(MailMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.HtmlBody?.Length > MaximumRemoteContentWitnessHtmlCharacters ||
            message.Summary.From.Length > MaximumRemoteContentWitnessSenderCharacters)
            return null;

        var normalizedSender = SenderPreferenceService.NormalizeEmail(message.Summary.From);
        if (normalizedSender.Length > MaximumRemoteContentWitnessSenderCharacters) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> versionAndProjection = stackalloc byte[2];
        versionAndProjection[0] = 1;
        versionAndProjection[1] = message.HasUsableProjection ? (byte)1 : (byte)0;
        hash.AppendData(versionAndProjection);
        AppendWitnessField(hash, normalizedSender);
        AppendWitnessField(hash, message.HtmlBody);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static void AppendWitnessField(IncrementalHash hash, string? value)
    {
        Span<byte> header = stackalloc byte[5];
        header[0] = value is null ? (byte)0 : (byte)1;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], value?.Length ?? 0);
        hash.AppendData(header);
        if (value is null) return;
        const int chunkCharacters = 4_096;
        for (var offset = 0; offset < value.Length; offset += chunkCharacters)
        {
            var length = Math.Min(chunkCharacters, value.Length - offset);
            hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan(offset, length)));
        }
    }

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
        IReadOnlyList<MessageLabelViewModel> labels,
        ProviderContentObservation? contentObservation = null,
        bool hasUsableProjection = false,
        bool htmlDisplayLimited = false,
        bool interactiveContentLimited = false)
    {
        ContentObservation = contentObservation ?? ProviderContentObservation.LegacyUnobserved;
        HasUsableProjection = hasUsableProjection;
        HtmlDisplayLimited = htmlDisplayLimited;
        InteractiveContentLimited = interactiveContentLimited;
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

    // Same-message view hint only. A copied/portable DTO never reissues raw-MIME evidence.
    public MailImportance RecordedImportance { get; init; } = MailImportance.Unknown;

    public RecordedMailImportanceViewModel ImportanceIndicator =>
        RecordedMailImportanceViewModel.For(RecordedImportance);

    public ProviderContentObservation ContentObservation { get; }

    public bool HasUsableProjection { get; }

    public bool HtmlDisplayLimited { get; }

    public bool InteractiveContentLimited { get; }

    public bool HasReaderContentNotice => HtmlDisplayLimited || InteractiveContentLimited;

    public string HtmlDisplayNotice =>
        (HtmlDisplayLimited
            ? "The HTML version is too large or complex to display safely. The plain-text version is shown when available; use the raw source for full content."
            : string.Empty) +
        (InteractiveContentLimited
            ? (HtmlDisplayLimited ? " " : string.Empty) +
              "Tapal may have omitted links or remote images because the message exceeded the reader's size, time, or item limits. Review the raw source for full content."
            : string.Empty);

    public string ContentStatus => HasUsableProjection ? string.Empty :
        "Message content is unavailable. The original may still be exported as EML.";

    public string MessageId { get; }

    // Set by the coherent selected-message reader. A detail with no stamp is
    // not authority for later ID-based content or state effects.
    public string? AccountId { get; init; }

    public string? LocalIncarnationToken { get; init; }

    // Null is a fail-closed witness (including oversized source HTML).
    internal string? RemoteContentWitness { get; init; }

    // Opaque digest of the exact body/recipients/attachment projection read for this detail.
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SelectedOriginalContentWitness { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? SelectedOriginalAccountIncarnationId { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal LocalArchiveMessageSource? LocalArchiveSource { get; init; }

    // A Smart Address copy keeps the same reviewed source and exact image
    // objects. Other reader details receive a new lineage at construction.
    internal object RemoteContentLineage { get; init; } = new();

    // Captured with the coherent reader snapshot; never displayed or serialized.
    internal string? RawPointerWitness { get; init; }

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

    public string ReaderMetaLine =>
        string.IsNullOrWhiteSpace(FromDisplay) ? DateLabel
        : string.IsNullOrWhiteSpace(DateLabel) ? FromDisplay
        : $"{FromDisplay} · to You · {DateLabel}";

    public string PlainTextBody { get; }

    public string SafeHtmlText { get; }

    public string DisplayBody { get; }

    public string SummaryPreview { get; }

    public string SummaryMetadata { get; }

    public string PrintableText { get; }

    public string MessageHeaders { get; }

    public string RawSource { get; }

    public MailReaderRawStatus RawMimeStatus { get; init; } = MailReaderRawStatus.AbsentPointer;

    public bool HasRawDisplayLimitNotice =>
        RawMimeStatus == MailReaderRawStatus.NotLoadedAtDisplayLimit;

    public string RawDisplayLimitNotice => HasRawDisplayLimitNotice
        ? "Raw source was not shown within the 64 MiB reader limit. The original bytes have not been verified here; the current EML export may also be unavailable."
        : string.Empty;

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
        Attachments = new ComposerAttachmentCollection(this);
        Attachments.CollectionChanged += (_, _) =>
        {
            Interlocked.Increment(ref editRevision);
            OnPropertyChanged(nameof(HasAttachments));
            OnPropertyChanged(nameof(AttachmentSummary));
            OnPropertyChanged(nameof(AttachmentSizeSummary));
            OnPropertyChanged(nameof(HasLargeAttachments));
        };
    }

    private string from = string.Empty;
    private string to = string.Empty;
    private string cc = string.Empty;
    private string bcc = string.Empty;
    private string subject = string.Empty;
    private string body = string.Empty;
    private long fromRevision, toRevision, ccRevision, bccRevision;
    private long subjectRevision, bodyRevision, editRevision;
    private int clearInProgress;

    internal long EditRevision => Interlocked.Read(ref editRevision);

    public string From
    {
        get => from;
        set => TrySetComposerField(ref from, ref fromRevision, value, nameof(From));
    }

    public string To
    {
        get => to;
        set => TrySetComposerField(ref to, ref toRevision, value, nameof(To));
    }

    public string Cc
    {
        get => cc;
        set => TrySetComposerField(ref cc, ref ccRevision, value, nameof(Cc));
    }

    public string Bcc
    {
        get => bcc;
        set => TrySetComposerField(ref bcc, ref bccRevision, value, nameof(Bcc));
    }

    public string Subject
    {
        get => subject;
        set => TrySetComposerField(ref subject, ref subjectRevision, value, nameof(Subject));
    }

    public string Body
    {
        get => body;
        set => TrySetComposerField(ref body, ref bodyRevision, value, nameof(Body));
    }

    internal Func<bool>? NotificationContinuation { get; private set; }


    private ComposerRecipientDefaultsState? recipientDefaults;
    private long recipientDefaultsRevision;
    private bool recipientDefaultsSourceObserved;
    internal bool HasObservedRecipientDefaultsSource => recipientDefaultsSourceObserved;
    private long recipientDefaultsCcRevision = -1;
    private long recipientDefaultsBccRevision = -1;
    public ComposerRecipientDefaultsState? RecipientDefaults => recipientDefaults;
    internal long CcEditRevision => Interlocked.Read(ref ccRevision);
    internal long BccEditRevision => Interlocked.Read(ref bccRevision);

    internal ComposerRecipientDefaultsState? CaptureRecipientDefaults() => recipientDefaults is not { } source ? null : source with
    {
        CcEdited = source.CcEdited || CcEditRevision != recipientDefaultsCcRevision || Cc != source.CcApplied,
        BccEdited = source.BccEdited || BccEditRevision != recipientDefaultsBccRevision || Bcc != source.BccApplied
    };

    // Same original draft input custody and equal-attempt intent. This is data
    // on this editor, not another draft/session owner or a recipient parser.
    internal bool TrySetRecipientDefaultsOwned(ComposerRecipientDefaultsState? value, Func<bool> owns, bool observedSource = false)
    {
        if (!TryEnterComposerInput()) return false;
        long intent = 0;
        try
        {
            intent = Interlocked.Increment(ref recipientDefaultsRevision);
            Interlocked.Increment(ref editRevision);
            if (!owns()) return false;
            bool Current() => Interlocked.Read(ref recipientDefaultsRevision) == intent && owns();
            OnPropertyChanging(nameof(RecipientDefaults));
            if (IsOrdinaryCloseInputSealed || !Current()) return false;
            recipientDefaults = value;
            // This editor-local fact is never serialized or restored as authority.
            recipientDefaultsSourceObserved = value is not null && observedSource;
            recipientDefaultsCcRevision = value is { CcEdited: false } && Cc == value.CcApplied ? CcEditRevision : -1;
            recipientDefaultsBccRevision = value is { BccEdited: false } && Bcc == value.BccApplied ? BccEditRevision : -1;
            var previous = NotificationContinuation;
            NotificationContinuation = Current;
            try { OnPropertyChanged(nameof(RecipientDefaults)); }
            finally { NotificationContinuation = previous; }
            return Current() && ReferenceEquals(recipientDefaults, value);
        }
        catch
        {
            if (value is not null && Interlocked.Read(ref recipientDefaultsRevision) == intent && ReferenceEquals(recipientDefaults, value))
                recipientDefaults = value with { RequiresReview = true };
            throw;
        }
        finally { ExitComposerInput(); }
    }

    // Action owners can reserve a complete draft step before PropertyChanging.
    // The ordinary public setters retain their existing binding contract.
    internal bool TrySetFromOwned(string value, Func<bool> owns) =>
        TrySetComposerField(ref from, ref fromRevision, value, nameof(From), owns);

    internal bool TrySetToOwned(string value, Func<bool> owns) =>
        TrySetComposerField(ref to, ref toRevision, value, nameof(To), owns);

    internal bool TrySetCcOwned(string value, Func<bool> owns) =>
        TrySetComposerField(ref cc, ref ccRevision, value, nameof(Cc), owns);

    internal bool TrySetSubjectOwned(string value, Func<bool> owns) =>
        TrySetComposerField(ref subject, ref subjectRevision, value, nameof(Subject), owns);

    internal bool TrySetBodyOwned(string value, Func<bool> owns) =>
        TrySetComposerField(ref body, ref bodyRevision, value, nameof(Body), owns);

    // Recovery uses the SAME field setter for ordinary and owned application.
    // The closed product field set includes Bcc without a second mutation path.
    internal bool TrySetRecoveryField(string property, string value, Func<bool>? owns = null) => property switch
    {
        nameof(From) => TrySetComposerField(ref from, ref fromRevision, value, property, owns),
        nameof(To) => TrySetComposerField(ref to, ref toRevision, value, property, owns),
        nameof(Cc) => TrySetComposerField(ref cc, ref ccRevision, value, property, owns),
        nameof(Bcc) => TrySetComposerField(ref bcc, ref bccRevision, value, property, owns),
        nameof(Subject) => TrySetComposerField(ref subject, ref subjectRevision, value, property, owns),
        nameof(Body) => TrySetComposerField(ref body, ref bodyRevision, value, property, owns),
        _ => throw new ArgumentOutOfRangeException(nameof(property))
    };

    // A nested setter owns its latest intent even when its value is equal.
    // Conditional clear additionally refuses an unrelated field/attachment
    // edit during a synchronous notification. This is not a cross-thread
    // atomic editor transaction; the caller still owns its actor and draft.
    private bool TrySetComposerField(
        ref string storage, ref long revision, string value, string property,
        Func<bool>? ownerCurrent = null)
    {
        if (!TryEnterComposerInput()) return false;
        try
        {
            var intent = Interlocked.Increment(ref revision);
            Interlocked.Increment(ref editRevision);
            if (ownerCurrent is not null && !ownerCurrent()) return false;
            if (string.Equals(storage, value, StringComparison.Ordinal))
                return Interlocked.Read(ref revision) == intent &&
                    (ownerCurrent is null || ownerCurrent());
            OnPropertyChanging(property);
            if (IsOrdinaryCloseInputSealed) return false;
            if (ownerCurrent is not null && !ownerCurrent()) return false;
            if (Interlocked.Read(ref revision) != intent) return false;
            storage = value;
            var previousContinuation = NotificationContinuation;
            NotificationContinuation = ownerCurrent is null ? null : () =>
                ReadComposerFieldRevision(property) == intent && ownerCurrent();
            try { OnPropertyChanged(property); }
            finally { NotificationContinuation = previousContinuation; }
            return Interlocked.Read(ref revision) == intent &&
                string.Equals(storage, value, StringComparison.Ordinal) &&
                (ownerCurrent is null || ownerCurrent());
        }
        finally { ExitComposerInput(); }
    }
    private long ReadComposerFieldRevision(string property) => property switch
    {
        nameof(From) => Interlocked.Read(ref fromRevision),
        nameof(To) => Interlocked.Read(ref toRevision),
        nameof(Cc) => Interlocked.Read(ref ccRevision),
        nameof(Bcc) => Interlocked.Read(ref bccRevision),
        nameof(Subject) => Interlocked.Read(ref subjectRevision),
        nameof(Body) => Interlocked.Read(ref bodyRevision),
        _ => -1
    };

    public ObservableCollection<ComposerAttachmentViewModel> Attachments { get; }

    public bool HasAttachments => Attachments.Count > 0;

    public string AttachmentSummary => Attachments.Count == 1
        ? "1 attachment"
        : $"{Attachments.Count.ToString(CultureInfo.InvariantCulture)} attachments";

    public long AttachmentBytes => Attachments.Sum(attachment => attachment.SizeBytes);

    public string AttachmentSizeSummary => HasAttachments
        ? FileSizeLabels.Format(AttachmentBytes)
        : "0 B";

    public bool HasLargeAttachments => Attachments.Any(attachment => attachment.IsLarge);

    public void Clear() => _ = TryClearOwned(static () => true);

    internal bool TryClearOwned(Func<bool> ownerCurrent)
    {
        ArgumentNullException.ThrowIfNull(ownerCurrent);
        if (Interlocked.CompareExchange(ref clearInProgress, 1, 0) != 0)
            return false;
        try
        {
            var expectedEdit = Interlocked.Read(ref editRevision);
            bool OwnsClear() => ownerCurrent() &&
                Interlocked.Read(ref editRevision) == expectedEdit;
            bool ClearField(ref string storage, ref long revision, string property)
            {
                if (!OwnsClear()) return false;
                expectedEdit = unchecked(expectedEdit + 1);
                return TrySetComposerField(ref storage, ref revision,
                    string.Empty, property, OwnsClear);
            }
            if (!ClearField(ref to, ref toRevision, nameof(To)) ||
                !ClearField(ref cc, ref ccRevision, nameof(Cc)) ||
                !ClearField(ref bcc, ref bccRevision, nameof(Bcc)) ||
                !ClearField(ref subject, ref subjectRevision, nameof(Subject)) ||
                !ClearField(ref body, ref bodyRevision, nameof(Body)) ||
                !OwnsClear()) return false;
            expectedEdit = unchecked(expectedEdit + 1);
            if (!TrySetRecipientDefaultsOwned(null, OwnsClear)) return false;
            expectedEdit = unchecked(expectedEdit + 1);
            Attachments.Clear();
            return OwnsClear();
        }
        finally { Interlocked.Exchange(ref clearInProgress, 0); }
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
        string? disabledReason = null,
        MailProviderKind? providerKind = null,
        string? accountIncarnationId = null,
        MailIdentityRecipientDefaults? recipientDefaults = null,
        bool recipientDefaultsUnavailable = false)
    {
        Id = id;
        AccountId = accountId;
        DisplayName = displayName;
        EmailAddress = emailAddress;
        Source = source;
        SignatureText = signatureText;
        CanSend = canSend;
        DisabledReason = disabledReason;
        ProviderKind = providerKind;
        AccountIncarnationId = accountIncarnationId;
        RecipientDefaults = recipientDefaults;
        RecipientDefaultsUnavailable = recipientDefaultsUnavailable;
    }

    public MailIdentityRecipientDefaults? RecipientDefaults { get; }
    public bool RecipientDefaultsUnavailable { get; }

    public string Id { get; }

    public string AccountId { get; }

    public string? AccountIncarnationId { get; }

    public MailProviderKind? ProviderKind { get; }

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
        Snapshot = MailReminderSnapshot.Capture(reminder);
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

    public MailReminderSnapshot Snapshot { get; }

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

    private string signatureHtml = string.Empty;

    private string aliases = string.Empty;
    private string recipientIdentityId = string.Empty;
    private string automaticCc = string.Empty;
    private string automaticBcc = string.Empty;

    public string RecipientIdentityId
    {
        get => recipientIdentityId;
        set => _ = SetIdentityField(ref recipientIdentityId, value, nameof(RecipientIdentityId));
    }
    public string AutomaticCc
    {
        get => automaticCc;
        set => _ = SetIdentityField(ref automaticCc, value, nameof(AutomaticCc));
    }
    public string AutomaticBcc
    {
        get => automaticBcc;
        set => _ = SetIdentityField(ref automaticBcc, value, nameof(AutomaticBcc));
    }

    // Every ordinary editor attempt invalidates an older async identity
    // read before equality or PropertyChanging observers can reenter. A
    // projection checks both this revision and its account owner before
    // storing either field, rather than relying on a post-setter check.
    private long identityEditRevision;
    internal long IdentityEditRevision => Volatile.Read(ref identityEditRevision);
    private int identityInputTransitionDepth;
    internal bool IsIdentityInputTransitionInProgress => Volatile.Read(ref identityInputTransitionDepth) != 0;
    private Action<long, bool>? identityRecoveryCapture;
    private Action? identityRecoveryTransitionExited;
    internal void BindIdentityRecoveryCapture(Action<long, bool> capture, Action transitionExited)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(transitionExited);
        if (identityRecoveryCapture is not null && (!identityRecoveryCapture.Equals(capture) ||
                identityRecoveryTransitionExited?.Equals(transitionExited) != true))
            throw new InvalidOperationException("The original identity editor already has a recovery owner.");
        identityRecoveryCapture = capture;
        identityRecoveryTransitionExited = transitionExited;
    }
    internal void UnbindIdentityRecoveryCapture(Action<long, bool> capture)
    {
        if (identityRecoveryCapture?.Equals(capture) != true) return;
        identityRecoveryCapture = null; identityRecoveryTransitionExited = null;
    }

    public string SignatureHtml
    {
        get => signatureHtml;
        set => _ = SetIdentityField(ref signatureHtml, value, nameof(SignatureHtml));
    }

    public string Aliases
    {
        get => aliases;
        set => _ = SetIdentityField(ref aliases, value, nameof(Aliases));
    }

    internal bool TryPublishIdentitySettings(
        string signature, string aliasText, long expectedEditRevision,
        Func<bool> stillOwns, Action<long> recordOwnAttempt,
        string? defaultsIdentityId = null, string? defaultCc = null, string? defaultBcc = null)
    {
        ArgumentNullException.ThrowIfNull(stillOwns);
        ArgumentNullException.ThrowIfNull(recordOwnAttempt);
        if (IdentityEditRevision != expectedEditRevision || !stillOwns()) return false;
        return SetIdentityField(ref signatureHtml, signature, nameof(SignatureHtml),
                stillOwns, recordOwnAttempt) &&
            SetIdentityField(ref aliases, aliasText, nameof(Aliases),
                stillOwns, recordOwnAttempt) &&
            TryPublishRecipientDefaults(defaultsIdentityId, defaultCc, defaultBcc,
                IdentityEditRevision, stillOwns, recordOwnAttempt);
    }

    internal bool TryPublishRecipientDefaults(string? identityId, string? cc, string? bcc,
        long expectedEditRevision, Func<bool> stillOwns, Action<long> recordOwnAttempt, Action? completedProjection = null)
    {
        if (IdentityEditRevision != expectedEditRevision || !stillOwns()) return false;
        // Keep the original editor transition across the whole identity/Cc/Bcc
        // projection. Exit observers cannot Save a partly displayed identity.
        Interlocked.Increment(ref identityInputTransitionDepth);
        var accepted = false;
        try
        {
            accepted = SetIdentityField(ref recipientIdentityId, identityId!, nameof(RecipientIdentityId), stillOwns, recordOwnAttempt) &&
                SetIdentityField(ref automaticCc, cc!, nameof(AutomaticCc), stillOwns, recordOwnAttempt) &&
                SetIdentityField(ref automaticBcc, bcc!, nameof(AutomaticBcc), stillOwns, recordOwnAttempt) && stillOwns();
            if (accepted) completedProjection?.Invoke();
        }
        finally
        {
            if (Interlocked.Decrement(ref identityInputTransitionDepth) == 0)
                identityRecoveryTransitionExited?.Invoke();
        }
        return accepted && stillOwns();
    }

    internal bool TryPublishAliases(string aliasText, long expectedEditRevision,
        Func<bool> stillOwns, Action<long> recordOwnAttempt)
    {
        if (IdentityEditRevision != expectedEditRevision || !stillOwns()) return false;
        return SetIdentityField(ref aliases, aliasText, nameof(Aliases), stillOwns, recordOwnAttempt);
    }

    private bool SetIdentityField(
        ref string field, string value, string propertyName,
        Func<bool>? stillOwns = null, Action<long>? recordOwnAttempt = null)
    {
        // Entry custody precedes every callback, including recordOwnAttempt.
        // Nested attempts retain the outer transition until its own finally.
        Interlocked.Increment(ref identityInputTransitionDepth);
        long attempt = 0;
        var accepted = false;
        try
        {
            attempt = Interlocked.Increment(ref identityEditRevision);
            recordOwnAttempt?.Invoke(attempt);
            if (EqualityComparer<string>.Default.Equals(field, value))
            {
                if (attempt == IdentityEditRevision && stillOwns?.Invoke() != false)
                {
                    identityRecoveryCapture?.Invoke(attempt, recordOwnAttempt is not null);
                    accepted = attempt == IdentityEditRevision && stillOwns?.Invoke() != false;
                }
            }
            else if (stillOwns?.Invoke() != false)
            {
                OnPropertyChanging(propertyName);
                if (attempt == IdentityEditRevision && stillOwns?.Invoke() != false)
                {
                    field = value;
                    identityRecoveryCapture?.Invoke(attempt, recordOwnAttempt is not null);
                    OnPropertyChanged(propertyName);
                    accepted = attempt == IdentityEditRevision && stillOwns?.Invoke() != false;
                }
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref identityInputTransitionDepth) == 0)
                identityRecoveryTransitionExited?.Invoke();
        }
        // Exit notification may admit a newer operation after the raw store.
        // Check that ownership again before a multi-field projection continues.
        if (!accepted || attempt != IdentityEditRevision || stillOwns?.Invoke() == false) return false;
        return attempt == IdentityEditRevision;
    }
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
                ? "Folder discovery, message-state tracking, scheduled polling, rate limits, and partial-failure recovery must be verified."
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
            "iCloud, Yahoo, Fastmail, and Zoho setup profiles" => "Includes common iCloud, Yahoo, Fastmail, and Zoho setup profiles",
            "IMAP/SMTP with Apple app-specific password" => "Uses an Apple app-specific password",
            "IMAP/SMTP with app password or OAuth2 where available" => "Uses an app password or provider sign-in where available",
            "IMAP/SMTP with Fastmail app password" => "Uses a Fastmail app password",
            "IMAP/SMTP with Zoho app-specific password" => "Uses a Zoho app-specific password when account policy requires it",
            "Account-specific datacenter settings remain authoritative" => "Uses the exact server details shown in the Zoho account",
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
            return "Selected helper pass cleared";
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
        if (string.Equals(action, "Store initialized", StringComparison.OrdinalIgnoreCase))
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

    private string oneTimeToken;

    public string PolicyLabel { get; }

    public string ScopeSummary { get; }

    public string RateLimitLabel { get; }

    public string TokenLabel { get; }

    public string CreatedLabel { get; }

    public string LastSeenLabel { get; }

    public string StatusLabel => IsRevoked ? "Revoked" : "Active";

    public bool HasOneTimeToken => !string.IsNullOrWhiteSpace(OneTimeToken);

    private bool isRevoked;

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
        NeedsBridge = profile.InstallMode == McpConfigInstallMode.BridgeRequired;
        IsAutomatic = profile.IsAutomatic;
        RestartHint = profile.RestartHint;
        Status = IsAutomatic ? "Automatic setup held: external-file custody and batch recovery pending."
            : NeedsBridge ? "Bridge required"
            : "Automatic setup unavailable on this platform.";
    }

    public McpConfigTarget Target { get; }

    public string Name { get; }

    public string Description { get; }

    public string InstallPath { get; }

    public bool IsAutomatic { get; }

    public bool NeedsBridge { get; }

    public string RestartHint { get; }

    public string CapabilityLabel => IsAutomatic ? "Automatic setup held"
        : NeedsBridge ? "Needs bridge" : "Automatic setup unavailable";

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
            ? "Rolled back last install. Automatic setup remains held; review the target manually."
            : NeedsBridge ? "Bridge required"
            : "Automatic setup unavailable on this platform.";
    }
}
