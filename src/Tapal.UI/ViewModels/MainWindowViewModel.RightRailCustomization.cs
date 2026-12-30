// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class RightRailDisplayItemViewModel : ObservableObject
{
    private readonly MainWindowViewModel owner;
    internal RightRailModuleDescriptor Descriptor { get; }
    private readonly Action<RightRailDisplayItemViewModel, int>? moveCallback;
    private readonly Action<RightRailDisplayItemViewModel>? toggleVisibilityCallback;

    internal RightRailDisplayItemViewModel(
        MainWindowViewModel owner,
        RightRailModuleDescriptor descriptor,
        string label,
        string iconId,
        string? sectionHeader,
        bool showSectionHeader,
        bool isVisible,
        bool isEnabled,
        bool isActive,
        bool isHiddenByPreference,
        int tabIndex,
        string accessibilityName,
        string accessibilityHelpText,
        ICommand command,
        bool canMoveUp,
        bool canMoveDown,
        Action<RightRailDisplayItemViewModel, int>? moveCallback = null,
        Action<RightRailDisplayItemViewModel>? toggleVisibilityCallback = null)
    {
        this.owner = owner;
        Descriptor = descriptor;
        Label = label;
        IconId = iconId;
        SectionHeader = sectionHeader;
        ShowSectionHeader = showSectionHeader;
        IsVisible = isVisible;
        IsEnabled = isEnabled;
        IsActive = isActive;
        IsHiddenByPreference = isHiddenByPreference;
        TabIndex = tabIndex;
        AccessibilityName = accessibilityName;
        AccessibilityHelpText = accessibilityHelpText;
        Command = command;
        CanMoveUp = canMoveUp;
        CanMoveDown = canMoveDown;
        this.moveCallback = moveCallback;
        this.toggleVisibilityCallback = toggleVisibilityCallback;
        MoveUpCommand = new RelayCommand(() => this.moveCallback?.Invoke(this, -1), () => CanMoveUp);
        MoveDownCommand = new RelayCommand(() => this.moveCallback?.Invoke(this, 1), () => CanMoveDown);
        ToggleVisibilityCommand = new RelayCommand(() => this.toggleVisibilityCallback?.Invoke(this));
    }

    internal MainWindowViewModel Owner => owner;
    public string Id => Descriptor.Id;
    public string NativeActionId => Descriptor.NativeActionId;
    public string GroupId => Descriptor.GroupId;
    public bool IsLockedCore => Descriptor.IsLockedCore;
    public string Label { get; }
    public string IconId { get; }
    public string? SectionHeader { get; }
    public bool ShowSectionHeader { get; }
    public bool IsVisible { get; }
    public bool IsEnabled { get; }
    public bool IsActive { get; }
    public bool IsHiddenByPreference { get; }
    public int TabIndex { get; }
    public string AccessibilityName { get; }
    public string AccessibilityHelpText { get; }
    public ICommand Command { get; }
    public bool CanHide => !IsLockedCore;
    public bool CanMoveUp { get; }
    public bool CanMoveDown { get; }
    public string VisibilityToggleLabel => IsLockedCore
        ? "Protected Core"
        : IsHiddenByPreference ? "Show" : "Hide";
    public string LockedCoreExplanation => IsLockedCore
        ? "Required core destination — always reachable from the Context Rail."
        : "Optional workspace — can be hidden or reordered on this device.";
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand ToggleVisibilityCommand { get; }
}

public sealed partial class MainWindowViewModel
{
    private RightRailModulePreferenceDocument rightRailModulePreferences = RightRailModulePreferenceService.Defaults();
    private bool rightRailCustomizationInitialized;

    public ObservableCollection<RightRailDisplayItemViewModel> RightRailDisplayItems { get; } = [];

    public ObservableCollection<RightRailDisplayItemViewModel> RightRailPreviewItems { get; } = [];

    public ObservableCollection<RightRailDisplayItemViewModel> RightRailCustomizationItems { get; } = [];

    [ObservableProperty]
    private bool isRightRailPreferenceHeld;

    [ObservableProperty]
    private string rightRailCustomizationStatus =
        "Customize visible Context Rail modules and startup state on this device. Core destinations remain reachable.";

    public string RightRailStartupMode => rightRailModulePreferences.StartupMode;

    public bool IsRightRailStartupRestoreLast =>
        string.Equals(rightRailModulePreferences.StartupMode, RightRailModulePreferenceService.RestoreLastStartupMode, StringComparison.Ordinal);

    public bool IsRightRailStartupExpanded =>
        string.Equals(rightRailModulePreferences.StartupMode, RightRailModulePreferenceService.ExpandedStartupMode, StringComparison.Ordinal);

    public bool IsRightRailStartupCollapsed =>
        string.Equals(rightRailModulePreferences.StartupMode, RightRailModulePreferenceService.CollapsedStartupMode, StringComparison.Ordinal);

    private void InitializeRightRailCustomization()
    {
        rightRailCustomizationInitialized = true;
        SyncRightRailDisplayItems();
    }

    internal async Task LoadRightRailModulePreferencesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var (loaded, held) = await rightRailModulePreferenceService.LoadWithStatusAsync(cancellationToken);
            if (disposed) return;
            rightRailModulePreferences = held ? RightRailModulePreferenceService.Defaults() : RightRailModulePreferenceService.Normalize(loaded);
            IsRightRailPreferenceHeld = held;
            if (!held)
            {
                if (string.Equals(rightRailModulePreferences.StartupMode, RightRailModulePreferenceService.CollapsedStartupMode, StringComparison.Ordinal))
                {
                    SetRightRailStartupVisibility(visible: false);
                }
                else if (string.Equals(rightRailModulePreferences.StartupMode, RightRailModulePreferenceService.ExpandedStartupMode, StringComparison.Ordinal))
                {
                    SetRightRailStartupVisibility(visible: true);
                }
            }
            RightRailCustomizationStatus = held
                ? "Saved Context Rail module preferences are unavailable; defaults are shown without modifying the damaged file."
                : BuildRightRailCustomizationStatus(rightRailModulePreferences);
            SyncRightRailDisplayItems();
            NotifyRightRailStartupModeChanged();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Right rail preference load held: {error.GetType().Name}");
            if (!disposed)
            {
                IsRightRailPreferenceHeld = true;
                RightRailCustomizationStatus = "Context Rail customization could not be loaded; defaults remain active.";
                SyncRightRailDisplayItems();
            }
        }
    }

    private void SetRightRailStartupVisibility(bool visible)
    {
        if (IsRightRailVisible == visible) return;
        isRightRailVisible = visible;
        OnPropertyChanged(nameof(IsRightRailVisible));
        OnPropertyChanged(nameof(IsResponsiveRightRailVisible));
        OnPropertyChanged(nameof(ResponsiveRightRailPaneWidth));
        OnPropertyChanged(nameof(ResponsiveRightRailPaneOpacity));
        OnPropertyChanged(nameof(ResponsiveRightRailContentOpacity));
        OnPropertyChanged(nameof(RightRailPaneWidth));
        OnPropertyChanged(nameof(RightRailPaneOpacity));
        OnPropertyChanged(nameof(RightRailContentOpacity));
        OnPropertyChanged(nameof(IsRightRailCollapsed));
        OnPropertyChanged(nameof(RightRailPaneToggleLabel));
        OnPropertyChanged(nameof(RightRailPaneToggleToolTip));
        OnPropertyChanged(nameof(RailRestoreCommandBarLabel));
    }

    internal async Task<bool> SetRightRailModuleHiddenAsync(string moduleId, bool hidden, CancellationToken cancellationToken = default)
    {
        var descriptor = RightRailModuleCatalog.All.FirstOrDefault(m => string.Equals(m.Id, moduleId, StringComparison.Ordinal));
        if (descriptor is null) return false;
        if (hidden && descriptor.IsLockedCore)
        {
            RightRailCustomizationStatus =
                $"{descriptor.Label} is a protected core destination and stays visible on the Context Rail.";
            return false;
        }

        var nextHidden = rightRailModulePreferences.HiddenModuleIds.ToHashSet(StringComparer.Ordinal);
        if (hidden) nextHidden.Add(descriptor.Id);
        else nextHidden.Remove(descriptor.Id);

        var candidate = rightRailModulePreferences with { HiddenModuleIds = [.. nextHidden] };
        await ApplyRightRailPreferencesAsync(candidate, cancellationToken);
        return true;
    }

    internal async Task<bool> MoveRightRailModuleAsync(string moduleId, int delta, CancellationToken cancellationToken = default)
    {
        var order = RightRailModulePreferenceService.Normalize(rightRailModulePreferences).ModuleOrder.ToList();
        var index = order.IndexOf(moduleId);
        if (index < 0) return false;
        var target = index + delta;
        if (target < 0 || target >= order.Count) return false;
        (order[index], order[target]) = (order[target], order[index]);
        var candidate = rightRailModulePreferences with { ModuleOrder = [.. order] };
        await ApplyRightRailPreferencesAsync(candidate, cancellationToken);
        return true;
    }

    [RelayCommand]
    private Task UseRightRailStartupRestoreLastAsync() =>
        ApplyRightRailStartupModeAsync(RightRailModulePreferenceService.RestoreLastStartupMode);

    [RelayCommand]
    private Task UseRightRailStartupExpandedAsync() =>
        ApplyRightRailStartupModeAsync(RightRailModulePreferenceService.ExpandedStartupMode);

    [RelayCommand]
    private Task UseRightRailStartupCollapsedAsync() =>
        ApplyRightRailStartupModeAsync(RightRailModulePreferenceService.CollapsedStartupMode);

    internal Task ApplyRightRailStartupModeAsync(string startupMode, CancellationToken cancellationToken = default) =>
        ApplyRightRailPreferencesAsync(rightRailModulePreferences with { StartupMode = startupMode }, cancellationToken);

    [RelayCommand]
    private async Task ResetRightRailCustomizationAsync()
    {
        try
        {
            var receipt = await rightRailModulePreferenceService.ResetAsync(CancellationToken.None);
            if (disposed) return;
            rightRailModulePreferences = receipt.Document;
            IsRightRailPreferenceHeld = false;
            RightRailCustomizationStatus = BuildRightRailCustomizationStatus(rightRailModulePreferences);
            SyncRightRailDisplayItems();
            NotifyRightRailStartupModeChanged();
            StatusText = "Context Rail modules reset to default order";
            AddAudit("User", "Context Rail modules reset", "Default order, visibility, and startup mode restored");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Right rail preference reset held: {error.GetType().Name}");
            if (!disposed)
            {
                IsRightRailPreferenceHeld = true;
                RightRailCustomizationStatus = "Context Rail modules could not be reset cleanly. Existing file was left unchanged.";
            }
        }
    }

    private async Task ApplyRightRailPreferencesAsync(
        RightRailModulePreferenceDocument candidate,
        CancellationToken cancellationToken)
    {
        try
        {
            var receipt = await rightRailModulePreferenceService.ApplyAsync(candidate, cancellationToken);
            if (disposed) return;
            rightRailModulePreferences = receipt.Document;
            IsRightRailPreferenceHeld = false;
            RightRailCustomizationStatus = BuildRightRailCustomizationStatus(rightRailModulePreferences);
            SyncRightRailDisplayItems();
            NotifyRightRailStartupModeChanged();
            StatusText = "Context Rail customization saved on this device";
            AddAudit("User", "Context Rail modules updated", "Device-local rail customization saved");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Debug.WriteLine($"Right rail preference apply held: {error.GetType().Name}");
            if (!disposed)
            {
                IsRightRailPreferenceHeld = true;
                RightRailCustomizationStatus = "Could not save Context Rail customization; existing saved file remains untouched.";
            }
        }
    }

    internal void SyncRightRailDisplayItems()
    {
        if (!rightRailCustomizationInitialized) return;

        var normalized = RightRailModulePreferenceService.Normalize(rightRailModulePreferences);
        var hiddenIds = normalized.HiddenModuleIds.ToHashSet(StringComparer.Ordinal);
        var catalogById = RightRailModuleCatalog.All.ToDictionary(item => item.Id, StringComparer.Ordinal);

        RightRailDisplayItems.Clear();
        RightRailCustomizationItems.Clear();
        RightRailPreviewItems.Clear();

        string? lastVisibleGroup = null;
        var expanded = IsRightRailExpandedLabelMode;
        for (var orderIndex = 0; orderIndex < normalized.ModuleOrder.Length; orderIndex++)
        {
            var id = normalized.ModuleOrder[orderIndex];
            if (!catalogById.TryGetValue(id, out var descriptor)) continue;

            var hiddenByPref = !descriptor.IsLockedCore && hiddenIds.Contains(descriptor.Id);
            var eligible = !hiddenByPref && IsRightRailDescriptorEligible(descriptor.Kind);
            var active = IsRightRailDescriptorActive(descriptor.Kind);
            var enabled = IsRightRailDescriptorEnabled(descriptor.Kind);
            var (label, iconId, a11yName, a11yHelp, command, _) = DescribeRightRailModule(descriptor);
            var tabIndex = 300 + orderIndex * 5;
            var sectionHeader = expanded ? FormatRightRailGroupHeader(descriptor.GroupId) : null;
            var showHeader = expanded && eligible &&
                !string.Equals(lastVisibleGroup, descriptor.GroupId, StringComparison.Ordinal);
            if (eligible)
            {
                lastVisibleGroup = descriptor.GroupId;
            }

            var displayItem = new RightRailDisplayItemViewModel(
                this,
                descriptor,
                label,
                iconId,
                sectionHeader,
                showHeader,
                eligible,
                enabled,
                active,
                hiddenByPref,
                tabIndex,
                a11yName,
                a11yHelp,
                command,
                canMoveUp: orderIndex > 0,
                canMoveDown: orderIndex + 1 < normalized.ModuleOrder.Length,
                moveCallback: (item, delta) => _ = MoveRightRailModuleAsync(item.Id, delta),
                toggleVisibilityCallback: item => _ = SetRightRailModuleHiddenAsync(item.Id, !item.IsHiddenByPreference));

            RightRailDisplayItems.Add(displayItem);
            RightRailCustomizationItems.Add(displayItem);
            if (eligible)
            {
                RightRailPreviewItems.Add(displayItem);
            }
        }

        _ = ResolvePostMutationFocusModuleId(LastResolvedRailFocusModuleId);
        OnPropertyChanged(nameof(RightRailAccessibilityItemMask));
        OnPropertyChanged(nameof(CanRestoreDefaultRailLayout));
        OnPropertyChanged(nameof(RailRestoreCommandBarLabel));
    }

    internal bool IsRightRailHiddenByPreference(string moduleId) =>
        rightRailModulePreferences.HiddenModuleIds.Contains(moduleId, StringComparer.Ordinal);

    internal IReadOnlyList<RightRailModuleDescriptor> GetOrderedAccessibleRightRailDescriptors()
    {
        if (rightRailCustomizationInitialized && RightRailDisplayItems.Count > 0)
        {
            return RightRailDisplayItems
                .Where(static item => item.IsVisible)
                .Select(static item => item.Descriptor)
                .ToArray();
        }

        return RightRailModuleCatalog.All;
    }

    private void NotifyRightRailStartupModeChanged()
    {
        OnPropertyChanged(nameof(RightRailStartupMode));
        OnPropertyChanged(nameof(IsRightRailStartupRestoreLast));
        OnPropertyChanged(nameof(IsRightRailStartupExpanded));
        OnPropertyChanged(nameof(IsRightRailStartupCollapsed));
    }

    private static string BuildRightRailCustomizationStatus(RightRailModulePreferenceDocument doc)
    {
        var hiddenCount = doc.HiddenModuleIds.Length;
        var modeText = doc.StartupMode switch
        {
            RightRailModulePreferenceService.ExpandedStartupMode => "default expanded",
            RightRailModulePreferenceService.CollapsedStartupMode => "default collapsed",
            _ => "restore last state"
        };
        return hiddenCount == 0
            ? $"All 14 destinations shown ({modeText}). Core destinations remain protected."
            : $"{hiddenCount} optional destination(s) hidden ({modeText}). Core destinations remain reachable.";
    }

    private bool IsRightRailDescriptorEligible(RightRailModuleKind kind) => kind switch
    {
        RightRailModuleKind.Mail => IsMailRailItemVisible,
        RightRailModuleKind.Cleanup => IsCleanRailItemVisible,
        RightRailModuleKind.Calendar => IsCalendarRailItemVisible,
        RightRailModuleKind.Journal => IsJournalRailItemVisible,
        RightRailModuleKind.Contacts => IsContactsRailItemVisible,
        RightRailModuleKind.Tasks => IsTasksRailItemVisible,
        RightRailModuleKind.Files => IsFilesRailItemVisible,
        RightRailModuleKind.Assistant => IsAiRailItemVisible,
        RightRailModuleKind.MailSetup => IsProvidersRailItemVisible,
        RightRailModuleKind.Helpers => IsAgentsRailItemVisible,
        RightRailModuleKind.Activity => IsAuditRailItemVisible,
        RightRailModuleKind.Settings => IsSettingsRailItemVisible,
        RightRailModuleKind.Commands => IsCommandPaletteRailItemVisible,
        RightRailModuleKind.Shortcuts => IsShortcutsRailItemVisible,
        _ => false
    };

    private bool IsRightRailDescriptorEnabled(RightRailModuleKind kind) => kind switch
    {
        RightRailModuleKind.Calendar => CanOpenCalendarWorkspace,
        RightRailModuleKind.Journal => CanOpenJournalWorkspace,
        _ => true
    };

    private bool IsRightRailDescriptorActive(RightRailModuleKind kind) => kind switch
    {
        RightRailModuleKind.Mail => IsMailRailItemActive,
        RightRailModuleKind.Cleanup => IsCleanRailItemActive,
        RightRailModuleKind.Calendar => IsCalendarRailItemActive,
        RightRailModuleKind.Journal => IsJournalRailItemActive,
        RightRailModuleKind.Contacts => IsContactsRailItemActive,
        RightRailModuleKind.Tasks => IsTasksRailItemActive,
        RightRailModuleKind.Files => IsFilesRailItemActive,
        RightRailModuleKind.Assistant => IsAiRailItemActive,
        RightRailModuleKind.MailSetup => IsProvidersRailItemActive,
        RightRailModuleKind.Helpers => IsAgentsRailItemActive,
        RightRailModuleKind.Activity => IsAuditRailItemActive,
        RightRailModuleKind.Settings => IsSettingsRailItemActive,
        RightRailModuleKind.Commands => IsCommandPaletteRailItemActive,
        RightRailModuleKind.Shortcuts => IsShortcutsRailItemActive,
        _ => false
    };

    private (string Label, string IconId, string A11yName, string A11yHelp, ICommand Command, int TabIndex)
        DescribeRightRailModule(RightRailModuleDescriptor descriptor) => descriptor.Kind switch
    {
        RightRailModuleKind.Mail => ("Mail", "mail", "Open Mail workspace", "Return to the mail workspace.", OpenMailWorkspaceCommand, 300),
        RightRailModuleKind.Cleanup => ("Cleanup", "cleanup", "Open Cleaning Assistant", "Opens the primary cleanup workspace for grouping and bulk actions.", OpenCleaningWorkspaceCommand, 310),
        RightRailModuleKind.Calendar => ("Calendar", "calendar", ShellLocalization["calendar.workspace.title"].Text, ShellLocalization["calendar.workspace.help"].Text, OpenCalendarCompanionCommand, 320),
        RightRailModuleKind.Journal => (ShellLocalization["journal.title"].Text, "document", ShellLocalization["journal.title"].Text, ShellLocalization["journal.help"].Text, OpenJournalWorkspaceCommand, 325),
        RightRailModuleKind.Contacts => ("Contacts", "profile", "Open Contacts panel", "Opens the contacts companion panel.", OpenContactsCompanionCommand, 330),
        RightRailModuleKind.Tasks => ("Tasks", "checklist", "Open Tasks panel", "Opens durable local tasks linked back to source mail.", OpenTasksCompanionCommand, 335),
        RightRailModuleKind.Files => ("Files", "folder", "Open Files panel", "Searches, previews, and safely reuses attachments across local mail.", OpenFilesCompanionCommand, 337),
        RightRailModuleKind.Assistant => ("Assistant", "sparkles", "Open Assistant panel", "Opens the private assistant companion panel.", OpenAiCompanionCommand, 340),
        RightRailModuleKind.MailSetup => ("Mail Setup", "devices", "Open Mail Setup", "Opens account connection, sign-in help, and mail-service status.", OpenProvidersWorkspaceCommand, 350),
        RightRailModuleKind.Helpers => ("Helpers", "connected-nodes", "Open Helpers settings", "Opens trusted local helper access settings.", OpenMcpCompanionCommand, 360),
        RightRailModuleKind.Activity => ("Activity", "clipboard-check", "Open Activity", "Opens local activity history.", OpenAuditWorkspaceCommand, 370),
        RightRailModuleKind.Settings => ("Settings", "settings", "Open Settings", "Opens the full Settings control center.", OpenSettingsCompanionCommand, 380),
        RightRailModuleKind.Commands => ("Commands", "search", "Open Commands", "Search and run Tapal actions. Keyboard shortcut: Ctrl+K.", OpenCommandPaletteCommand, 385),
        RightRailModuleKind.Shortcuts => ("Shortcuts", "keyboard", "Keyboard shortcuts", "Opens the grouped keyboard shortcut overlay. Keyboard shortcut: Ctrl+?.", ToggleShortcutOverlayCommand, 390),
        _ => (descriptor.Label, "settings", descriptor.Label, descriptor.Label, OpenSettingsCompanionCommand, 399)
    };

    private static string FormatRightRailGroupHeader(string groupId) => groupId switch
    {
        "mail-cleanup" => "Mail & Cleanup",
        "people" => "People",
        "follow-through" => "Follow through",
        "assist" => "Assist",
        "setup-support" => "Setup & Support",
        _ => groupId
    };

    private TapalShellAdaptiveBudgetService? shellAdaptiveBudgetService;
    internal TapalShellAdaptiveBudgetService ShellAdaptiveBudget =>
        shellAdaptiveBudgetService ??= new TapalShellAdaptiveBudgetService();

    public string? LastResolvedRailFocusModuleId { get; private set; } = "mail";

    public bool CanRestoreDefaultRailLayout
    {
        get
        {
            var defaults = RightRailModulePreferenceService.Defaults();
            return rightRailModulePreferences.HiddenModuleIds.Length > 0
                || !string.Equals(rightRailModulePreferences.StartupMode, defaults.StartupMode, StringComparison.Ordinal)
                || !rightRailModulePreferences.ModuleOrder.SequenceEqual(defaults.ModuleOrder, StringComparer.Ordinal);
        }
    }

    public string RailRestoreCommandBarLabel =>
        IsRightRailVisible ? "Hide Context Rail" : "Show Navigation Rail";

    [RelayCommand]
    private Task RestoreDefaultRailLayoutAsync() => ResetRightRailCustomizationAsync();

    internal string ResolvePostMutationFocusModuleId(string? previousFocusedId)
    {
        var visible = RightRailDisplayItems.Where(static i => i.IsVisible).ToArray();
        string resolved;
        if (!string.IsNullOrWhiteSpace(previousFocusedId) &&
            visible.Any(i => string.Equals(i.Id, previousFocusedId, StringComparison.Ordinal)))
        {
            resolved = previousFocusedId!;
        }
        else if (visible.Length > 0)
        {
            resolved = visible[0].Id;
        }
        else
        {
            resolved = "mail";
        }

        if (!string.Equals(LastResolvedRailFocusModuleId, resolved, StringComparison.Ordinal))
        {
            LastResolvedRailFocusModuleId = resolved;
            OnPropertyChanged(nameof(LastResolvedRailFocusModuleId));
        }

        return resolved;
    }

    internal TapalShellAdaptiveLayoutBudget ComputeAdaptiveShellBudget(double windowWidthDip) =>
        ShellAdaptiveBudget.ComputeLayoutBudget(
            windowWidthDip,
            RightRailDisplayItems.Count(static i => i.IsVisible),
            IsRightRailCollapsed,
            IsRightRailExpandedLabelMode);

    internal IReadOnlyList<string> GetRailCommandPaletteActionIds() =>
        RightRailDisplayItems.Where(static i => i.IsVisible).Select(static i => i.NativeActionId).ToArray();
}
