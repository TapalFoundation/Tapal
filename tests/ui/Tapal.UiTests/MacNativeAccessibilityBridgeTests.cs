namespace Tapal.UiTests;

public sealed class MacNativeAccessibilityBridgeTests
{
    [Fact]
    public void Dynamic_state_changes_are_coalesced_before_native_refresh()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot(),
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.cs"));

        Assert.Contains("private static void QueueAccessibilityStateRefresh(string stage)", source, StringComparison.Ordinal);
        Assert.Contains("accessibilityRefreshQueued", source, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Background", source, StringComparison.Ordinal);
        Assert.Contains(
            "QueueAccessibilityStateRefresh(\"Onboarding accessibility state changed\")",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "QueueAccessibilityStateRefresh(\"Composer field accessibility state changed\")",
            source,
            StringComparison.Ordinal);
        Assert.Contains(
            "QueueAccessibilityStateRefresh(\"Native accessibility action handled\")",
            source,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "TryUpdateOnboardingAccessibilityState(\"Onboarding accessibility state changed\")",
            source,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Account_lifecycle_and_notification_settings_are_forwarded_to_the_native_accessibility_bridge()
    {
        var root = RepositoryRoot();
        var bridge = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.cs"));
        var patch = File.ReadAllText(Path.Combine(
            root,
            "patches",
            "avalonia-native",
            "macos-accessibility-application-windows.patch"));

        Assert.Contains(
            "TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(accountsSettingsVisible ? 1 : 0)",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains(
            "EntryPoint = \"TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible\"",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains(
            "TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains(
            "EntryPoint = \"TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState\"",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityAccountsSettingsVisible", patch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityAccountsRemovalConfirmationOpen", patch, StringComparison.Ordinal);
        Assert.Contains("accountSettingsAccessibilityChildren", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-select-next", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-reconnect-selected", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-toggle-sync", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-review-removal", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-toggle-keep-local", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-cancel-removal", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-confirm-removal", patch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityCheckBoxRole", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-notifications-global", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-notifications-priority", patch, StringComparison.Ordinal);
        Assert.Contains("settings-accounts-notifications-quiet", patch, StringComparison.Ordinal);
        Assert.Contains(
            "extern \"C\" void TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible(int visible)",
            patch,
            StringComparison.Ordinal);
        Assert.Contains(
            "extern \"C\" void TapalSetAvaloniaNativeAccessibilityAccountsLifecycleState(",
            patch,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Command_palette_state_and_modal_controls_are_forwarded_to_the_native_accessibility_bridge()
    {
        var root = RepositoryRoot();
        var bridge = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.cs"));
        var patch = File.ReadAllText(Path.Combine(
            root,
            "patches",
            "avalonia-native",
            "macos-accessibility-application-windows.patch"));

        Assert.Contains("nameof(MainWindowViewModel.IsCommandPaletteOpen)", bridge, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.CommandPaletteQuery)", bridge, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.CanRunSelectedCommandPaletteAction)", bridge, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun(", bridge, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCommandPaletteCanRun", patch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCommandPaletteState(", bridge, StringComparison.Ordinal);
        Assert.Contains(
            "EntryPoint = \"TapalSetAvaloniaNativeAccessibilityCommandPaletteState\"",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCommandPaletteVisible", patch, StringComparison.Ordinal);
        Assert.Contains("commandPaletteAccessibilityChildren", patch, StringComparison.Ordinal);
        Assert.Contains("Command search", patch, StringComparison.Ordinal);
        Assert.Contains("command-palette-search:", patch, StringComparison.Ordinal);
        Assert.Contains("command-palette-close", patch, StringComparison.Ordinal);
        Assert.Contains("command-palette-run-selected", patch, StringComparison.Ordinal);
        Assert.Contains(
            "extern \"C\" void TapalSetAvaloniaNativeAccessibilityCommandPaletteState(",
            patch,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Deferred_overlays_restore_keyboard_focus_without_overriding_destination_focus()
    {
        var root = RepositoryRoot();
        var source = File.ReadAllText(Path.Combine(root, "src", "Tapal.UI", "Views", "MainWindow.axaml.cs"));
        Assert.Contains("UpdateOverlayReturnFocus(", source, StringComparison.Ordinal);
        Assert.Contains("overlayViewModel,", source, StringComparison.Ordinal);
        Assert.Contains("sampleWalkthroughClosed:", source, StringComparison.Ordinal);
        Assert.Contains("WeakReference<InputElement>? overlayReturnFocus", source, StringComparison.Ordinal);
        Assert.Contains("CanRestoreWorkspaceFocus(current)", source, StringComparison.Ordinal);
        Assert.Contains("CanRestoreWorkspaceFocus(previous)", source, StringComparison.Ordinal);
        Assert.Contains("TopLevel.GetTopLevel(element) is not null", source, StringComparison.Ordinal);
        Assert.Contains("Focus(NavigationMethod.Tab)", source, StringComparison.Ordinal);
        Assert.Contains("DispatcherPriority.Background", source, StringComparison.Ordinal);
        var xaml = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        Assert.Equal("True", (string?)xaml.Root?.Attribute("Focusable"));
        Assert.Equal("False", (string?)xaml.Root?.Attribute("IsTabStop"));
    }

    [Fact]
    public void Mail_actions_use_responsive_region_visibility_and_palette_results_accept_return()
    {
        var root = RepositoryRoot();
        var bridge = File.ReadAllText(Path.Combine(root, "src", "Tapal.UI", "Diagnostics", "MacNativeAccessibilityBridge.cs"));
        var patch = File.ReadAllText(Path.Combine(root, "patches", "avalonia-native", "macos-accessibility-application-windows.patch"));
        var xaml = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "Tapal.UI", "Views", "MainWindow.axaml"));
        System.Xml.Linq.XNamespace ui = "https://github.com/avaloniaui";
        var results = Assert.Single(xaml.Descendants(ui + "ListBox"), element =>
            (string?)element.Attribute("Classes") == "CommandPaletteResults");
        Assert.Contains(results.Descendants(ui + "KeyBinding"), element =>
            (string?)element.Attribute("Gesture") == "Return" &&
            (string?)element.Attribute("Command") == "{Binding RunSelectedCommandPaletteActionCommand}");
        Assert.Contains(xaml.Descendants(ui + "TextBlock"), element =>
            (string?)element.Attribute("Text") == "No matching commands" &&
            (string?)element.Attribute("IsVisible") == "{Binding !HasCommandPaletteResults}");
        Assert.Contains("viewModel.IsResponsiveMessageListPaneVisible &&", bridge, StringComparison.Ordinal);
        Assert.Contains("viewModel.IsResponsiveContentWorkspaceVisible &&", bridge, StringComparison.Ordinal);
        Assert.Contains("? !s_tapalAccessibilitySelectedMessageActionsVisible", patch, StringComparison.Ordinal);
        Assert.Contains(": !s_tapalAccessibilityMailboxFiltersVisible", patch, StringComparison.Ordinal);
    }

    [Fact]
    public void Cleaning_scan_running_state_is_forwarded_to_native_accessibility_actions()
    {
        var root = RepositoryRoot();
        var bridge = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.cs"));
        var patch = File.ReadAllText(Path.Combine(
            root,
            "patches",
            "avalonia-native",
            "macos-accessibility-application-windows.patch"));

        Assert.Contains("nameof(MainWindowViewModel.IsCleaningAssistantScanRunning)", bridge, StringComparison.Ordinal);
        Assert.Contains("viewModel.IsCleaningAssistantScanRunning ? 1 : 0", bridge, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanScanRunning", patch, StringComparison.Ordinal);
        Assert.Contains("clean-cancel-scan", patch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-cancel-scan", patch, StringComparison.Ordinal);
        Assert.Contains("Stop Cleaning Assistant scan", patch, StringComparison.Ordinal);
    }

    [Fact]
    public void Files_workspace_state_and_actions_are_forwarded_to_the_native_accessibility_bridge()
    {
        var root = RepositoryRoot();
        var bridge = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.cs"));
        var filesBridge = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.UI",
            "Diagnostics",
            "MacNativeAccessibilityBridge.NativeFilesFirst.cs"));
        var patch = File.ReadAllText(Path.Combine(
            root,
            "patches",
            "avalonia-native",
            "macos-accessibility-application-windows.patch"));

        Assert.Contains("nameof(MainWindowViewModel.IsFilesInspector)", bridge, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.AttachmentMemorySearchText)", bridge, StringComparison.Ordinal);
        Assert.Contains("nameof(MainWindowViewModel.AttachmentMemoryCompanionSummary)", bridge, StringComparison.Ordinal);
        Assert.Contains("CaptureNativeFilesSourceSubscriptions", filesBridge, StringComparison.Ordinal);
        Assert.Contains("source.CollectionChanged += sourceHandler", filesBridge, StringComparison.Ordinal);
        Assert.Contains("QueueNativeFilesNotification", filesBridge, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityFilesState(", bridge, StringComparison.Ordinal);
        Assert.Contains(
            "EntryPoint = \"TapalSetAvaloniaNativeAccessibilityFilesState\"",
            bridge,
            StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityFilesVisible", patch, StringComparison.Ordinal);
        Assert.Contains("filesAccessibilityChildren", patch, StringComparison.Ordinal);
        Assert.Contains("files-search:", patch, StringComparison.Ordinal);
        Assert.Contains("files-preview-first", patch, StringComparison.Ordinal);
        Assert.Contains("files-confirm-open-first", patch, StringComparison.Ordinal);
        Assert.Contains("files-add-first-to-draft", patch, StringComparison.Ordinal);
        Assert.Contains("files-open-first-source", patch, StringComparison.Ordinal);
        Assert.Contains("files-load-more", patch, StringComparison.Ordinal);
        Assert.Contains(
            "extern \"C\" void TapalSetAvaloniaNativeAccessibilityFilesState(",
            patch,
            StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
