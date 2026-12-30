// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed record CanonicalPreferenceScopeItemViewModel(
    CanonicalPreferenceScope Scope,
    string ScopeBadge,
    string Description);

public sealed record SettingsSearchMatchViewModel(
    string SectionId,
    string SectionTitle,
    string MatchReason,
    CanonicalPreferenceScope Scope,
    string ScopeBadge,
    string ScopeDescription,
    ICommand OpenCommand);

public sealed record ShortcutBindingItemViewModel(
    string ActionId,
    string CommandLabel,
    string DefaultGesture,
    string ActiveGesture,
    string AccessibleEquivalentLabel,
    bool IsDestructiveOrSensitive,
    bool RequiresReviewBeforeExecute,
    string HelpGroup,
    ICommand SelectCommand)
{
    public string ProtectionBadge => IsDestructiveOrSensitive || RequiresReviewBeforeExecute
        ? "Protected (Review Gated)"
        : "Remappable";

    public bool CanSelectForRemap => !IsDestructiveOrSensitive && !RequiresReviewBeforeExecute;
}

public sealed partial class MainWindowViewModel
{
    private static readonly IReadOnlyList<CanonicalPreferenceScopeItemViewModel> CanonicalScopeLegend =
    [
        new(CanonicalPreferenceScope.DeviceLocal, "Device Local",
            "Saved only on this device (appearance, Context Rail order, shortcut profile)."),
        new(CanonicalPreferenceScope.AccountScoped, "Account Scoped",
            "Applies to the selected mail account (notifications, Quiet hours, cleanup)."),
        new(CanonicalPreferenceScope.SendingIdentityScoped, "Sending Identity",
            "Applies per From address or alias (signatures, Undo Send defaults, automatic Cc/Bcc)."),
        new(CanonicalPreferenceScope.ProviderCapabilityScoped, "Provider Capability",
            "Governed by what IMAP, Gmail, or Microsoft Graph actually supports for this connection."),
        new(CanonicalPreferenceScope.SessionTransient, "Session Transient",
            "Stays active only for the current session or pending review without altering saved state.")
    ];

    private TapalShortcutProfileService? shortcutProfileService;
    private ObservableCollection<ShortcutBindingItemViewModel>? shortcutBindings;
    private ObservableCollection<SettingsSearchMatchViewModel>? settingsSearchResults;

    [ObservableProperty]
    private string settingsSearchQuery = string.Empty;

    [ObservableProperty]
    private string selectedShortcutActionId = "mail.compose";

    [ObservableProperty]
    private string proposedShortcutGesture = string.Empty;

    [ObservableProperty]
    private string shortcutRemapFeedback =
        "Choose a non-destructive action and gesture to preview conflicts before applying.";

    [ObservableProperty]
    private bool canApplyShortcutRemap;

    internal TapalShortcutProfileService ShortcutProfiles =>
        shortcutProfileService ??= new TapalShortcutProfileService();

    public IReadOnlyList<CanonicalPreferenceScopeItemViewModel> CanonicalPreferenceScopes => CanonicalScopeLegend;

    public ObservableCollection<ShortcutBindingItemViewModel> ShortcutBindings
    {
        get
        {
            if (shortcutBindings is null)
            {
                shortcutBindings = [];
                RefreshShortcutBindings();
            }

            return shortcutBindings;
        }
    }

    public ObservableCollection<SettingsSearchMatchViewModel> SettingsSearchResults
    {
        get
        {
            if (settingsSearchResults is null)
            {
                settingsSearchResults = [];
                RefreshSettingsSearchResults();
            }

            return settingsSearchResults;
        }
    }

    public ShortcutProfileKind ActiveShortcutProfile => ShortcutProfiles.ActiveProfile;

    public string ActiveShortcutProfileLabel => $"Active shortcut profile: {ActiveShortcutProfile}";

    public string ShortcutProfileDisclosure =>
        "Select a non-destructive keyboard shortcut preset on this device without mutating mailbox rules or server state.";

    public bool CanReturnFromSettings => !string.IsNullOrWhiteSpace(ShortcutProfiles.LastSettingsReturnOrigin);

    public string SettingsSearchReturnSummary => CanReturnFromSettings
        ? $"Return to {FormatSettingsOriginLabel(ShortcutProfiles.LastSettingsReturnOrigin!)}"
        : "Origin route is recorded automatically when opening Settings from another workspace.";

    partial void OnSettingsSearchQueryChanged(string value) => RefreshSettingsSearchResults();

    partial void OnSelectedShortcutActionIdChanged(string value) => CanApplyShortcutRemap = false;

    partial void OnProposedShortcutGestureChanged(string value) => CanApplyShortcutRemap = false;

    internal void RecordCurrentRouteBeforeSettings()
    {
        if (IsSettingsSection)
        {
            return;
        }

        string? origin = SelectedCompanionItem?.Kind switch
        {
            CompanionRailKind.Contacts => "contacts",
            CompanionRailKind.Files => "files",
            CompanionRailKind.Ai => "assistant",
            _ => SelectedNavigationItem.Section switch
            {
                ShellSection.Inbox => "mail",
                ShellSection.Clean => "clean",
                ShellSection.Calendar => "calendar",
                ShellSection.Journal => "journal",
                ShellSection.Tasks => "tasks",
                ShellSection.Audit => "audit",
                ShellSection.Providers => "providers",
                ShellSection.Chat => "chat",
                _ => "mail"
            }
        };

        ShortcutProfiles.RecordSettingsReturnOrigin(origin);
        OnPropertyChanged(nameof(CanReturnFromSettings));
        OnPropertyChanged(nameof(SettingsSearchReturnSummary));
    }

    [RelayCommand]
    private void SelectTapalDefaultShortcuts() => SelectShortcutProfile(ShortcutProfileKind.TapalDefault);

    [RelayCommand]
    private void SelectAppleMailShortcuts() => SelectShortcutProfile(ShortcutProfileKind.AppleMail);

    [RelayCommand]
    private void SelectGmailWebShortcuts() => SelectShortcutProfile(ShortcutProfileKind.GmailWeb);

    [RelayCommand]
    private void SelectOutlookDesktopShortcuts() => SelectShortcutProfile(ShortcutProfileKind.OutlookDesktop);

    [RelayCommand]
    private void SelectFastTriageShortcuts() => SelectShortcutProfile(ShortcutProfileKind.FastTriage);

    [RelayCommand]
    private void SelectMinimalSafeShortcuts() => SelectShortcutProfile(ShortcutProfileKind.MinimalSafe);

    [RelayCommand]
    private void ResetShortcutProfile()
    {
        ShortcutProfiles.SelectProfile(ShortcutProfileKind.TapalDefault);
        ShortcutProfiles.ResetToActiveProfileDefaults();
        ProposedShortcutGesture = string.Empty;
        CanApplyShortcutRemap = false;
        ShortcutRemapFeedback = "Shortcut profile and custom overrides reset to Tapal Default.";
        RefreshShortcutBindings();
        OnPropertyChanged(nameof(ActiveShortcutProfile));
        OnPropertyChanged(nameof(ActiveShortcutProfileLabel));
    }

    [RelayCommand]
    private void SelectShortcutForRemap(ShortcutBindingItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedShortcutActionId = item.ActionId;
        ProposedShortcutGesture = item.ActiveGesture;
        CanApplyShortcutRemap = false;
        ShortcutRemapFeedback = item.CanSelectForRemap
            ? $"Editing '{item.CommandLabel}'. Enter a new gesture and click Preview Remap."
            : "Sensitive or review-gated commands cannot be remapped to bypass confirmation.";
    }

    [RelayCommand]
    private void PreviewShortcutRemap()
    {
        var preview = ShortcutProfiles.PreviewRemap(SelectedShortcutActionId, ProposedShortcutGesture);
        CanApplyShortcutRemap = preview.CanApply;
        ShortcutRemapFeedback = preview.CanApply
            ? $"Preview ready: assign '{preview.ProposedGesture}' to '{preview.ActionId}' on this device only."
            : preview.RefusalReason ?? "Shortcut remap refused.";
    }

    [RelayCommand(CanExecute = nameof(CanApplyShortcutRemap))]
    private void ApplyShortcutRemap()
    {
        var result = ShortcutProfiles.TryApplyRemap(SelectedShortcutActionId, ProposedShortcutGesture);
        CanApplyShortcutRemap = false;
        if (!result.CanApply)
        {
            ShortcutRemapFeedback = result.RefusalReason ?? "Shortcut remap refused.";
            return;
        }

        RefreshShortcutBindings();
        ShortcutRemapFeedback = $"Applied '{result.ProposedGesture}' to '{result.ActionId}' (Device Local).";
        StatusText = $"Updated shortcut for {result.ActionId}";
    }

    partial void OnCanApplyShortcutRemapChanged(bool value) => ApplyShortcutRemapCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void ClearSettingsSearch() => SettingsSearchQuery = string.Empty;

    [RelayCommand]
    private void OpenSettingsSearchMatch(SettingsSearchMatchViewModel? match)
    {
        if (match is null)
        {
            return;
        }

        var targetSection = match.SectionId switch
        {
            "notifications" => SettingsSectionNotifications,
            "sender" => SettingsSectionComposing,
            "routing" => SettingsSectionAccounts,
            _ => SettingsSectionGeneral
        };

        EnsureContentWorkspaceVisible();
        SelectedSettingsSection = NormalizeSettingsSection(targetSection);
        if (!IsSettingsSection)
        {
            SelectedNavigationItem = NavigationItems.First(item => item.Section == ShellSection.Settings);
            SelectedCompanionItem = null;
        }

        StatusText = $"{match.SectionTitle} ({match.ScopeBadge})";
    }

    [RelayCommand(CanExecute = nameof(CanReturnFromSettings))]
    private void ReturnFromSettings()
    {
        var origin = ShortcutProfiles.ConsumeSettingsReturnRoute("mail");
        switch (origin)
        {
            case "clean":
                OpenCleaningWorkspace();
                break;
            case "calendar":
                if (CanOpenCalendarWorkspace) OpenCalendarWorkspace();
                else OpenMailWorkspace();
                break;
            case "journal":
                if (CanOpenJournalWorkspace) OpenJournalWorkspace();
                else OpenMailWorkspace();
                break;
            case "tasks":
                if (CanOpenTasksWorkspace) OpenTasksWorkspace();
                else OpenMailWorkspace();
                break;
            case "contacts":
                OpenContactsCompanion();
                break;
            case "files":
                OpenFilesCompanion();
                break;
            case "assistant":
                OpenAiCompanion();
                break;
            case "audit":
                OpenAuditWorkspace();
                break;
            case "providers":
                OpenProvidersWorkspace();
                break;
            default:
                OpenMailWorkspace();
                break;
        }
    }

    internal void SelectShortcutProfile(ShortcutProfileKind profile)
    {
        ShortcutProfiles.SelectProfile(profile);
        CanApplyShortcutRemap = false;
        ShortcutRemapFeedback = $"Selected {profile} preset (Device Local).";
        RefreshShortcutBindings();
        OnPropertyChanged(nameof(ActiveShortcutProfile));
        OnPropertyChanged(nameof(ActiveShortcutProfileLabel));
    }

    internal ShortcutRemapPreviewResult TryRemapNonDestructiveShortcut(string actionId, string proposedGesture)
    {
        var result = ShortcutProfiles.TryApplyRemap(actionId, proposedGesture);
        if (result.CanApply)
        {
            RefreshShortcutBindings();
        }

        return result;
    }

    internal IReadOnlyList<SettingsSearchMatch> SearchSettingsPreferences(string? query) =>
        ShortcutProfiles.SearchSettingsSections(query);

    private void RefreshShortcutBindings()
    {
        if (shortcutBindings is null)
        {
            return;
        }

        shortcutBindings.Clear();
        foreach (var b in ShortcutProfiles.GetBindings())
        {
            shortcutBindings.Add(new ShortcutBindingItemViewModel(
                b.ActionId,
                b.CommandLabel,
                b.DefaultGesture,
                b.ActiveGesture,
                b.AccessibleEquivalentLabel,
                b.IsDestructiveOrSensitive,
                b.RequiresReviewBeforeExecute,
                b.HelpGroup,
                SelectShortcutForRemapCommand));
        }
    }

    private void RefreshSettingsSearchResults()
    {
        if (settingsSearchResults is null)
        {
            return;
        }

        settingsSearchResults.Clear();
        foreach (var m in ShortcutProfiles.SearchSettingsSections(SettingsSearchQuery))
        {
            var meta = CanonicalScopeLegend.First(item => item.Scope == m.Scope);
            settingsSearchResults.Add(new SettingsSearchMatchViewModel(
                m.SectionId,
                m.SectionTitle,
                m.MatchReason,
                m.Scope,
                meta.ScopeBadge,
                meta.Description,
                OpenSettingsSearchMatchCommand));
        }
    }

    private static string FormatSettingsOriginLabel(string origin) => origin switch
    {
        "clean" => "Cleanup",
        "calendar" => "Calendar",
        "journal" => "Journal",
        "tasks" => "Tasks",
        "contacts" => "Contacts",
        "files" => "Files",
        "assistant" => "Assistant",
        "audit" => "Activity",
        "providers" => "Mail Setup",
        "chat" => "Chat",
        _ => "Mail"
    };
}
