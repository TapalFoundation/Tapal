namespace Tapal.UiTests;

public sealed class MacNativeAccessibilityBridgeTests
{
    [Fact]
    public void Dynamic_state_changes_are_coalesced_before_native_refresh()
    {
        var source = File.ReadAllText(Path.Combine(
            RepositoryRoot(),
            "src",
            "Tapal.App",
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
            "Tapal.App",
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
