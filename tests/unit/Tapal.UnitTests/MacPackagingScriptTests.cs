using System.Text.RegularExpressions;

namespace Tapal.UnitTests;

public sealed class MacPackagingScriptTests
{
    private static readonly Regex HunkHeaderPattern = new(
        @"^@@ -\d+(?:,(?<oldCount>\d+))? \+\d+(?:,(?<newCount>\d+))? @@",
        RegexOptions.Compiled);

    [Fact]
    public void Package_script_creates_macos_app_bundle_dmg_and_signing_hooks()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "package-tapal.sh"));

        Assert.Contains("$app_name.app", script, StringComparison.Ordinal);
        Assert.Contains("Info.plist", script, StringComparison.Ordinal);
        Assert.Contains("CFBundleIconFile", script, StringComparison.Ordinal);
        Assert.Contains("LSFileQuarantineEnabled", script, StringComparison.Ordinal);
        Assert.Contains("tapal.icns", script, StringComparison.Ordinal);
        Assert.Contains("hdiutil create", script, StringComparison.Ordinal);
        Assert.Contains("ln -s /Applications", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_PACKAGE_USE_BUILD_OUTPUT", script, StringComparison.Ordinal);
        Assert.Contains("win-x64|win-arm64", script, StringComparison.Ordinal);
        Assert.Contains("published_executable_name=\"Tapal\"", script, StringComparison.Ordinal);
        Assert.Contains("published_executable_name=\"Tapal.exe\"", script, StringComparison.Ordinal);
        Assert.Contains("executable_name=\"Tapal\"", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_MACOS_AVALONIA_NATIVE_DYLIB", script, StringComparison.Ordinal);
        Assert.Contains("--print-source-policy defaultDylib", script, StringComparison.Ordinal);
        Assert.Contains("libAvaloniaNative.dylib", script, StringComparison.Ordinal);
        Assert.Contains("Avalonia Native: $native_runtime_state", script, StringComparison.Ordinal);
        Assert.Contains("nm -gU", script, StringComparison.Ordinal);
        Assert.Contains("--print-source-policy requiredExports", script, StringComparison.Ordinal);
        Assert.Contains("Run scripts/native/build-patched-avalonia-native.sh before packaging.", script, StringComparison.Ordinal);
        Assert.Contains("build-macos-notification-bridge.sh", script, StringComparison.Ordinal);
        Assert.Contains("libTapalNotifications.dylib", script, StringComparison.Ordinal);
        Assert.Contains("app-owned UserNotifications bridge", script, StringComparison.Ordinal);
        Assert.Contains("self-contained RID local build output", script, StringComparison.Ordinal);
        Assert.Contains("rm -rf \"$publish_dir/publish\"", script, StringComparison.Ordinal);
        Assert.Contains("xattr -cr \"$app_root\"", script, StringComparison.Ordinal);
        Assert.Contains("rm -rf \"$dmg_stage\"", script, StringComparison.Ordinal);
        Assert.Contains("codesign", script, StringComparison.Ordinal);
        Assert.Contains("notarytool submit", script, StringComparison.Ordinal);
        Assert.Contains("stapler staple", script, StringComparison.Ordinal);
        Assert.Contains("TapalGmailOAuthClientId", script, StringComparison.Ordinal);
        Assert.Contains("TapalMicrosoftOAuthClientId", script, StringComparison.Ordinal);
        Assert.Contains("TapalMicrosoftOAuthTenant", script, StringComparison.Ordinal);
        Assert.Contains("check-shipping-assemblies.sh\" \"$publish_dir", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Macos_notification_bridge_uses_user_notifications_without_osascript()
    {
        var root = RepositoryRoot();
        var source = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.Platform",
            "Native",
            "macOS",
            "TapalNotifications.m"));
        var platform = File.ReadAllText(Path.Combine(
            root,
            "src",
            "Tapal.Platform",
            "LocalDevelopmentPlatformServices.cs"));
        var buildScript = File.ReadAllText(Path.Combine(
            root,
            "scripts",
            "native",
            "build-macos-notification-bridge.sh"));

        Assert.Contains("UNUserNotificationCenter", source, StringComparison.Ordinal);
        Assert.Contains("requestAuthorizationWithOptions", source, StringComparison.Ordinal);
        Assert.Contains("getNotificationSettingsWithCompletionHandler", source, StringComparison.Ordinal);
        Assert.Contains("addNotificationRequest", source, StringComparison.Ordinal);
        Assert.Contains("setBadgeCount", source, StringComparison.Ordinal);
        Assert.Contains("willPresentNotification", source, StringComparison.Ordinal);
        Assert.Contains("didReceiveNotificationResponse", source, StringComparison.Ordinal);
        Assert.Contains("UNNotificationActionOptionForeground", source, StringComparison.Ordinal);
        Assert.Contains("tapal_notifications_set_activation_callback", source, StringComparison.Ordinal);
        Assert.Contains("tapal_notifications_schedule", source, StringComparison.Ordinal);
        Assert.Contains("tapal_notifications_remove_pending_with_prefix", source, StringComparison.Ordinal);
        Assert.Contains("UNTimeIntervalNotificationTrigger", source, StringComparison.Ordinal);
        Assert.Contains("getPendingNotificationRequestsWithCompletionHandler", source, StringComparison.Ordinal);
        Assert.Contains("removePendingNotificationRequestsWithIdentifiers", source, StringComparison.Ordinal);
        Assert.Contains("TapalActivationTargetKey", source, StringComparison.Ordinal);
        Assert.Contains("TapalIsKnownActivationTarget", source, StringComparison.Ordinal);
        Assert.DoesNotContain("tapal.delete", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tapal.archive", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tapal.send", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tapal.unsubscribe", source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-framework UserNotifications", buildScript, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(root, "scripts", "smoke-macos-notification-bridge.sh")));
        Assert.True(File.Exists(Path.Combine(root, "tests", "integration", "Tapal.IntegrationTests", "Native", "macos-notification-bridge-probe.c")));
        Assert.DoesNotContain("osascript", platform, StringComparison.Ordinal);
        Assert.DoesNotContain("display notification", platform, StringComparison.Ordinal);
    }

    [Fact]
    public void Patched_avalonia_native_script_builds_overlay_from_source_patch()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "native", "build-patched-avalonia-native.sh"));
        var renderTimerPatch = File.ReadAllText(Path.Combine(root, "patches", "avalonia-native", "macos-cvdisplaylink-main-display-fallback.patch"));
        var accessibilityPatch = File.ReadAllText(Path.Combine(root, "patches", "avalonia-native", "macos-accessibility-window-role.patch"));
        var applicationWindowsPatch = File.ReadAllText(Path.Combine(root, "patches", "avalonia-native", "macos-accessibility-application-windows.patch"));

        Assert.Contains("CVDisplayLinkCreateWithActiveCGDisplays", renderTimerPatch, StringComparison.Ordinal);
        Assert.Contains("scripts/bootstrap-owned-sdk.py", script, StringComparison.Ordinal);
        Assert.Contains("captured_source_sdk_policy", script, StringComparison.Ordinal);
        Assert.Contains("'version': '12.1.4'", script, StringComparison.Ordinal);
        Assert.Contains("'commit': '2d79ba55fae1b1e71c69f93a668080c9029e6a31'", script, StringComparison.Ordinal);
        Assert.Contains("The current pinned Avalonia tree has no Numerge gitlink", script, StringComparison.Ordinal);
        Assert.Contains("artifacts/native/avalonia", script, StringComparison.Ordinal);
        Assert.Contains("CVDisplayLinkCreateWithCGDisplay", renderTimerPatch, StringComparison.Ordinal);
        Assert.Contains("CGMainDisplayID", renderTimerPatch, StringComparison.Ordinal);
        Assert.Contains("'apply', '--recount', '--check'", script, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCommandPaletteCanRun", script, StringComparison.Ordinal);
        Assert.Contains("diff --git a/native/Avalonia.Native/src/OSX/AvnWindow.mm", accessibilityPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityWindowRole", accessibilityPatch, StringComparison.Ordinal);
        Assert.Contains("accessibilityTopLevelUIElement", accessibilityPatch, StringComparison.Ordinal);
        Assert.Contains("accessibilityWindow", accessibilityPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("diff --git a/native/Avalonia.Native/src/OSX/AvnWindow.mm", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("#include \"InnvtNativeSurfaceAbi.mm\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("innvt::native_surface::application_hooks::Roots()", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("innvt::native_surface::application_hooks::Root(", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalNativeSurfaceRootFactoryV1", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalNativeSurfaceTreeRetireV1", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityEnabledAttribute", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("[NSThread isMainThread]", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("dispatch_once(&onceToken", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCommandPaletteState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("commandPaletteAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityGetStartedElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityButtonRole", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityPressAction", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalDispatchAccessibilityAction", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityGetStartedVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityGetStartedVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityLayoutChangedNotification", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("actionId:@\"get-started\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("originalCallback.Forward(", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilitySetupActionElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilitySetupEmailElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilitySetupTextElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityMailSearchElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityTextFieldRole", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("accessibilitySetValue", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-email:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-username", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-secret", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-incoming-host", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-outgoing-host", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-open-service-options", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-provider:gmail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-provider:custom-imap-smtp", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-skip-all", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-show-diagnostics", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-connect-account", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-skip-step", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("!isSkipStepAction || (!s_tapalAccessibilityAccountSetupVisible && !s_tapalAccessibilityFinishSetupVisible)", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("!isSkipAllAction || !s_tapalAccessibilityFinishSetupVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("setup-next", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySetupVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityAccountSetupVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySetupFinishState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySetupPrimaryActionTitle", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySetupCredentialState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySetupCredentialVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySetupSecretEntered", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityHomeActionElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityHomeVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("home-connect-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("home-privacy-choices", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("home-guided-setup", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("home-open-cleaning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityHomeVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityDailyMailActionElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDailyMailVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-review-unread", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-open-cleaning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-toggle-message-tools", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-preview-selected-attachment", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-open-priority", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correct-priority", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-undo", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-lane-now", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-lane-action", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-lane-read", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-lane-later", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-lane-review", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-apply", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("daily-correction-cancel", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDailyMailHasPriorityItem", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDailyMailCorrectionEditorOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDailyMailCanSaveCorrection", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDailyMailCanUndoCorrection", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityDailyMailVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityCleanActionElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-scan-all-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-cancel-scan", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-connect-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-back-to-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-toggle-overview-details", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-toggle-decision-details", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-apply-decision", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-confirm-decision", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("clean-cancel-decision", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCleanVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCleanDecisionState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanHasVisibleGroups", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanCanApplyDecision", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanConfirmationOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanOverviewDetailsExpanded", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanDecisionDetailsExpanded", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanScanRunning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilitySettingsNavElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-accounts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-rules", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-safety", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-cleanup", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-privacy", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-agents", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-diagnostics", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-open-about", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Accounts settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open General settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Viewing settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Mail settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Writing settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Rules settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Safety settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Notifications settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Cleanup settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Privacy settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Helpers settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open Support settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("title:@\"Open About Tapal settings\"", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityRightRailVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityRightRailExpanded", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityRightRailItemMask", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalRightRailMaskForAction", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityPaneTogglesVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rightRailAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("paneToggleAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-collapse-menu", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-expand-menu", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Collapse Context Rail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Expand Context Rail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Collapse app menu rail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Expand app menu rail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-accounts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-expand-accounts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-message-list", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-expand-message-list", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-cleaning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-calendar", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-contacts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-tasks", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-files", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-ai", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Files panel", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Assistant panel", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Opens the private assistant companion panel.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Open AI panel", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Opens the AI assistant companion panel.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-providers", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Mail Setup", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Opens account connection, sign-in help, and mail-service status.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Opens mail setup, account capability, and provider diagnostics.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-agents", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Helpers settings", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Opens trusted local helper access settings.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Open Agents settings", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Opens local helper and agent access settings.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-audit", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Activity", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Opens local activity history.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Open Audit workspace", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Opens the audit log workspace.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-settings", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-command", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open Commands", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Search and run Tapal actions. Keyboard shortcut: Ctrl+K.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Open Command Palette", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Opens the app-wide command menu for navigation and actions.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("rail-open-shortcuts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityRightRailVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityRightRailExpanded", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityRightRailItems", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("(s_tapalAccessibilityRightRailItemMask & railMask) != 0", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityPaneToggles", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-content", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-expand-content", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-status", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("pane-expand-status", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityMailboxFilters", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityMailSelectionState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityMailSearchState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailSearchAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mail-search:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mail-search-clear", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalShellLocalizationForWindow(_window)", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Clear search filters", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailboxFilterAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailSelectionAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-inbox", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-sent", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-drafts", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-archive", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-junk", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailbox-filter-trash", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mail-selection-start", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mail-selection-finish", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Select messages for bulk action", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Finish selecting messages", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityComposeVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityComposerOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composerAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("compose-new-message", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-format-bold", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-format-italic", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-format-bulleted-list", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-format-quote-block", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityComposerTextElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Composer To", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Composer Subject", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Composer Body", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-to:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-subject:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-body:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-save-draft", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-send", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composer-close", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityComposerState", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityComposerFields", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySelectedMessageActionsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("selectedMessageActionAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-reply", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-reply-all", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-forward", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-archive", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-delete", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-junk", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-move", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-flag", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-snooze", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-follow-up", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-previous", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-next", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("message-toggle-tools", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySelectedMessageActionsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDestructiveConfirmationOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("destructiveConfirmationAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("destructive-cancel", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("destructive-confirm", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityDestructiveConfirmationVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityPrivacyToggleElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("NSAccessibilityCheckBoxRole", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-toggle-remote-content", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-toggle-attachment-confirmation", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-toggle-local-ai", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-toggle-local-embeddings", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-reset", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Open privacy, remote content, attachment, and local Assistant suggestions settings.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Open privacy, remote content, attachment, and local AI settings.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Enable local-only Assistant suggestions", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Lets Tapal summarize and suggest locally through Assistant without cloud assistance.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Allow private meaning search on this Mac", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Lets Tapal build a private meaning-search index locally. Mail content stays on this Mac.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Cloud AI unavailable in this release", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("Cloud AI is unavailable in this release; optional Assistant suggestions run locally.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Enable local-only AI suggestions", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Lets Tapal summarize and suggest locally through Assistant without cloud AI.", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Allow local embeddings on this device", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.DoesNotContain("Cloud AI remains off", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityGeneralSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityMailSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityComposingSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityViewingSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("generalSettingsAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("mailSettingsAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("composingSettingsAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("viewingSettingsAccessibilityChildren", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-use-system-theme", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-use-light-theme", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-use-dark-theme", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-toggle-reduced-motion", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-toggle-high-contrast", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-reset-appearance", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-general-reset-workspace-layout", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-clear-sender-trust", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-clear-sender-interruptions", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-clear-contact-merge-learning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-notifications-reset-daily-brief-learning", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-privacy-clear-remote-content-trust", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-save-reminder-defaults", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-reset-reminder-defaults", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-refresh-reminders", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-complete-selected-reminder", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-new-label-category", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-mail-save-label-category", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-save-identity", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-insert-signature", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-save-template", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-insert-template", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-delete-template", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-toggle-vacation", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-save-vacation", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-reset-vacation", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-composing-prepare-vacation-draft", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-name:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-pattern:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-new", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-toggle-enabled", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-save", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-delete", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-preview", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-dry-run", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-apply", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-export", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-import", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-move-up", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-rules-move-down", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-sender-email:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-sender-note:", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-use-blocked-sender", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-use-safe-sender", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-save-sender", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-remove-selected-sender", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-apply-blocked-senders", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-confirm-blocked-cleanup", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-safety-cancel-blocked-cleanup", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-scan-all-mail", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-cancel-scan", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-open-workspace", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-clear-preferences", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-cleanup-cancel-latest-replay", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-start-mcp", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-stop-mcp", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-preview-app-changes", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-configure-apps", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-rollback-app-configs", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-clear-access-pass", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-agents-revoke-client", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-refresh-backlog", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-cancel-selected-replay", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-request-reviewed-retry", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-cancel-reviewed-retry", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-confirm-reviewed-retry", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-export-bundle", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-choose-import-file", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-diagnostics-choose-import-folder", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-density-comfortable", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-density-compact", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-density-high", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-preview-none", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-preview-one-line", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-preview-two-lines", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-preview-three-lines", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-group-conversations", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-show-every-message", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-keep-unread", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-mark-opened-read", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-reader-header-compact", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-reader-header-standard", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-reader-header-detailed", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-use-smart-addresses", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-show-raw-addresses", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-use-unread-emphasis", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-use-quiet-unread", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-show-reader-summary", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-hide-reader-summary", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("settings-viewing-reset", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityGeneralSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityAccountsSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityMailSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityComposingSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityRulesSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityRulesFields", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySafetySettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySafetyFields", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityCleanupSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityAgentsSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityDiagnosticsSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityViewingSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityPrivacySettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilityPrivacyChoices", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalSetAvaloniaNativeAccessibilitySetupEmailValue", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalCreateOriginalNativeRoot", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityWindowElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityRulesTextElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilitySafetyTextElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilitySafetyConfirmationOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityCleanupSettingsVisible", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityAgentsHasSelectedClient", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityAgentsHasOneTimeToken", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDiagnosticsCanCancelBacklogItem", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDiagnosticsCanRetryBacklogItem", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("s_tapalAccessibilityDiagnosticsRetryConfirmationOpen", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("TapalAccessibilityWindowElement : InnvtNativeSurfaceElement", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("[NSApplication sharedApplication].windows", applicationWindowsPatch, StringComparison.Ordinal);
        Assert.Contains("patches/avalonia-native", script, StringComparison.Ordinal);
        Assert.Contains("macos-native-surface-registration.patch", script, StringComparison.Ordinal);
        Assert.Contains("InnvtNativeSurfaceAbiV1", script, StringComparison.Ordinal);
        Assert.Contains("TapalNativeSurfaceRootFactoryV1", script, StringComparison.Ordinal);
        Assert.Contains("bootstrap-owned-sdk.py", script, StringComparison.Ordinal);
        Assert.Contains("publish_native_source_pair", script, StringComparison.Ordinal);
        Assert.Contains("'--branch'", script, StringComparison.Ordinal);
        Assert.Contains("xcodebuild", script, StringComparison.Ordinal);
        Assert.Contains("artifacts/native/avalonia", script, StringComparison.Ordinal);
        Assert.Contains("libAvaloniaNative.dylib", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Native_patch_hunk_headers_match_their_body_line_counts()
    {
        var root = RepositoryRoot();
        var patchDir = Path.Combine(root, "patches", "avalonia-native");

        foreach (var patchPath in Directory.GetFiles(patchDir, "*.patch"))
        {
            var lines = File.ReadAllLines(patchPath);
            for (var index = 0; index < lines.Length; index++)
            {
                var match = HunkHeaderPattern.Match(lines[index]);
                if (!match.Success)
                {
                    continue;
                }

                var expectedOld = ParseHunkCount(match.Groups["oldCount"].Value);
                var expectedNew = ParseHunkCount(match.Groups["newCount"].Value);
                var oldCount = 0;
                var newCount = 0;

                index++;
                for (; index < lines.Length; index++)
                {
                    var line = lines[index];
                    if (line.StartsWith("@@ ", StringComparison.Ordinal) ||
                        line.StartsWith("diff --git ", StringComparison.Ordinal))
                    {
                        index--;
                        break;
                    }

                    if (line.StartsWith(" ", StringComparison.Ordinal))
                    {
                        oldCount++;
                        newCount++;
                    }
                    else if (line.StartsWith("+", StringComparison.Ordinal) &&
                             !line.StartsWith("+++", StringComparison.Ordinal))
                    {
                        newCount++;
                    }
                    else if (line.StartsWith("-", StringComparison.Ordinal) &&
                             !line.StartsWith("---", StringComparison.Ordinal))
                    {
                        oldCount++;
                    }
                }

                Assert.Equal(expectedOld, oldCount);
                Assert.Equal(expectedNew, newCount);
            }
        }
    }

    [Fact]
    public void Packaged_macos_ui_smoke_checks_native_launch_window_and_accessibility_gate()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-packaged-ui.sh"));

        Assert.Contains("launchctl setenv TAPAL_HOME \"$home_dir\"", script, StringComparison.Ordinal);
        Assert.Contains("launchctl unsetenv TAPAL_HOME", script, StringComparison.Ordinal);
        Assert.Contains("open -n \"$app_path\"", script, StringComparison.Ordinal);
        Assert.Contains("MainWindow.Opened: completed.", script, StringComparison.Ordinal);
        Assert.Contains("Render timer fallback: disabled.", script, StringComparison.Ordinal);
        Assert.Contains("CGWindowListCopyWindowInfo", script, StringComparison.Ordinal);
        Assert.Contains("kCGWindowIsOnscreen", script, StringComparison.Ordinal);
        Assert.Contains("candidates.max", script, StringComparison.Ordinal);
        Assert.Contains("width >= 1180 && height >= 760", script, StringComparison.Ordinal);
        Assert.Contains("kAXWindowsAttribute", script, StringComparison.Ordinal);
        Assert.Contains("AXWindow", script, StringComparison.Ordinal);
        Assert.Contains("CFEqual", script, StringComparison.Ordinal);
        Assert.Contains("uniqueWindows.count != 1", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_ALLOW_AX_GAP", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_KEEP_APP", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_SEED_MAILBOX", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_WORKSPACE_SEQUENCE", script, StringComparison.Ordinal);
        Assert.Contains("Smoke workspace sequence: completed;", script, StringComparison.Ordinal);
        Assert.Contains("workspace_step_count * 3", script, StringComparison.Ordinal);
        Assert.Contains("workspace_timeout_seconds", script, StringComparison.Ordinal);
        Assert.Contains("exited before completing the requested smoke workspace sequence", script, StringComparison.Ordinal);
        Assert.Contains("Smoke mailbox seed: completed.", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_RESOURCE_TRACE", script, StringComparison.Ordinal);
        Assert.Contains("Resource snapshot: stage=main-window-opened;", script, StringComparison.Ordinal);
        Assert.Contains("Resource snapshot: stage=main-window-opened-after-full-gc; forcedFullGc=True;", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_MAX_MANAGED_BYTES", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_MAX_WORKING_SET_BYTES", script, StringComparison.Ordinal);
        Assert.Contains("managed_bytes > max_managed_bytes", script, StringComparison.Ordinal);
        Assert.Contains("working_set_bytes > max_working_set_bytes", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_TMPDIR", script, StringComparison.Ordinal);
        Assert.Contains("/private/tmp", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_macos_workspace_churn_smoke_repeats_companion_routes_under_resource_budgets()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-workspace-churn.sh"));

        Assert.Contains("TAPAL_SMOKE_WORKSPACE_CYCLES", script, StringComparison.Ordinal);
        Assert.Contains("cycles > 16", script, StringComparison.Ordinal);
        Assert.Contains("mail,calendar,contacts,tasks,files,assistant", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_SEED_MAILBOX=1", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_WORKSPACE_SEQUENCE=\"$sequence\"", script, StringComparison.Ordinal);
        Assert.Contains("smoke-macos-packaged-ui.sh", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_macos_visual_smoke_captures_window_pixels_without_weakening_ax_gate()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-packaged-visual.sh"));
        var strictAxScript = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-packaged-ui.sh"));

        Assert.Contains("launchctl setenv TAPAL_HOME \"$home_dir\"", script, StringComparison.Ordinal);
        Assert.Contains("launchctl unsetenv TAPAL_HOME", script, StringComparison.Ordinal);
        Assert.Contains("open -n \"$app_path\"", script, StringComparison.Ordinal);
        Assert.Contains("MainWindow.Opened: completed.", script, StringComparison.Ordinal);
        Assert.Contains("Render timer fallback: disabled.", script, StringComparison.Ordinal);
        Assert.Contains("CGWindowListCopyWindowInfo", script, StringComparison.Ordinal);
        Assert.Contains("import AppKit", script, StringComparison.Ordinal);
        Assert.Contains("mainScreenVisibleSize", script, StringComparison.Ordinal);
        Assert.Contains("CGMainDisplayID", script, StringComparison.Ordinal);
        Assert.Contains("visibleSize.width - 40", script, StringComparison.Ordinal);
        Assert.Contains("visibleSize.height - 80", script, StringComparison.Ordinal);
        Assert.Contains("screencapture -x -l", script, StringComparison.Ordinal);
        Assert.Contains("Grant Screen Recording permission", script, StringComparison.Ordinal);
        Assert.Contains("CGImageSourceCreateWithURL", script, StringComparison.Ordinal);
        Assert.Contains("meanLuma", script, StringComparison.Ordinal);
        Assert.Contains("brightRatio", script, StringComparison.Ordinal);
        Assert.Contains("colorBuckets", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_VISUAL_SMOKE_SIZES", script, StringComparison.Ordinal);
        Assert.Contains("minimum:1180x760", script, StringComparison.Ordinal);
        Assert.Contains("laptop:1366x768", script, StringComparison.Ordinal);
        Assert.Contains("desktop:1440x900", script, StringComparison.Ordinal);
        Assert.Contains("ultrawide:1800x980", script, StringComparison.Ordinal);
        Assert.Contains("/usr/bin/osascript", script, StringComparison.Ordinal);
        Assert.Contains("System Events", script, StringComparison.Ordinal);
        Assert.Contains("unix id", script, StringComparison.Ordinal);
        Assert.Contains("AXStandardWindow", script, StringComparison.Ordinal);
        Assert.Contains("AXGrowArea", script, StringComparison.Ordinal);
        Assert.Contains("set position of targetWindow", script, StringComparison.Ordinal);
        Assert.Contains("set size of targetWindow", script, StringComparison.Ordinal);
        Assert.Contains("System Events Accessibility", script, StringComparison.Ordinal);
        Assert.Contains("fell below target size", script, StringComparison.Ordinal);
        Assert.Contains("tapal-window-$profile_safe.png", script, StringComparison.Ordinal);
        Assert.Contains("profiles=${captured_profiles[*]}", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_VISUAL_SMOKE_OUTPUT_DIR", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_VISUAL_SMOKE_KEEP_APP", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_SEED_MAILBOX", script, StringComparison.Ordinal);
        Assert.Contains("Smoke mailbox seed: completed.", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_VISUAL_SMOKE_TMPDIR", script, StringComparison.Ordinal);
        Assert.Contains("/private/tmp", script, StringComparison.Ordinal);
        Assert.Contains("AXWindow", strictAxScript, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_ALLOW_AX_GAP", strictAxScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_macos_state_visual_smoke_captures_core_product_states()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-packaged-state-visual.sh"));

        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_OUTPUT_DIR", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_SIZE", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_THEME_MODE", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_DENSITY", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_REDUCED_MOTION", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_HIGH_CONTRAST", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_SCOPE", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_VARIANT", script, StringComparison.Ordinal);
        Assert.Contains("appearance-preferences.json", script, StringComparison.Ordinal);
        Assert.Contains("\"schemaVersion\": 2", script, StringComparison.Ordinal);
        Assert.Contains("full|card-core|card-home", script, StringComparison.Ordinal);
        Assert.Contains("file_prefix=\"$variant_label-\"", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_WINDOW_SIZE", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SMOKE_SEED_MAILBOX", script, StringComparison.Ordinal);
        Assert.Contains("Smoke mailbox seed: completed.", script, StringComparison.Ordinal);
        Assert.Contains("open -n \"$app_path\"", script, StringComparison.Ordinal);
        Assert.Contains("MainWindow.Opened: completed.", script, StringComparison.Ordinal);
        Assert.Contains("Render timer fallback: disabled.", script, StringComparison.Ordinal);
        Assert.Contains("AXUIElementPerformAction", script, StringComparison.Ordinal);
        Assert.Contains("VNRecognizeTextRequest", script, StringComparison.Ordinal);
        Assert.Contains("capture_state_when_text_ready", script, StringComparison.Ordinal);
        Assert.Contains("capture_state_when_text_ready \"no-account-home\" \"clear years\"", script, StringComparison.Ordinal);
        Assert.Contains("state_scope\" == \"card-home", script, StringComparison.Ordinal);
        Assert.Contains("kAXPressAction", script, StringComparison.Ordinal);
        Assert.Contains("Native accessibility action handled", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title", script, StringComparison.Ordinal);
        Assert.Contains("screencapture -x -l", script, StringComparison.Ordinal);
        Assert.Contains("CGImageSourceCreateWithURL", script, StringComparison.Ordinal);
        Assert.Contains("meanLuma", script, StringComparison.Ordinal);
        Assert.Contains("brightRatio", script, StringComparison.Ordinal);
        Assert.Contains("colorBuckets", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"welcome\"", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title \"Get Started\" 0 4", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Get Started\"", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title \"Skip setup for now\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"account-setup\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Skip setup for now\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"cleaning-assistant-empty\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Viewing settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-viewing\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-viewing-signals\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Mail settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-mail\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-mail-labels\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Writing settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-writing\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-writing-vacation\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Rules settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-rules\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-rules-preview\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Safety settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-safety\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Cleanup settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-cleanup\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Privacy settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-privacy\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Helpers settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-helpers\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Support settings\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-support\"", script, StringComparison.Ordinal);
        Assert.Contains("scroll_window_down", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-support-import-mail\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open About Tapal settings\"", script, StringComparison.Ordinal);
        Assert.Contains("scroll_window_up", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"settings-about\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-mailbox\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Collapse Account Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-accounts", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title \"Expand Account Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-accounts-collapsed\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Expand Account Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-expand-accounts", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-accounts-restored\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Collapse Conversation List\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-message-list", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title \"Expand Conversation List\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-message-list-collapsed\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Expand Conversation List\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-expand-message-list", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-message-list-restored\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Collapse Content Workspace\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-content", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-content-workspace-collapsed\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-expand-content", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Collapse Status Bar\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-collapse-status", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-status-bar-collapsed\"", script, StringComparison.Ordinal);
        Assert.Contains("pane-expand-status", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Collapse Context Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("wait_accessibility_title \"Expand Context Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-app-menu-collapsed\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Expand Context Rail\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-app-menu-restored\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Calendar panel\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-calendar-panel\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Contacts panel\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Tasks panel\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-contacts-panel\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Assistant panel\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-assistant-panel\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Mail Setup\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-mail-setup\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Activity\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-activity\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Commands\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-commands\"", script, StringComparison.Ordinal);
        Assert.Contains("press_escape_key", script, StringComparison.Ordinal);
        Assert.Contains("key code 53", script, StringComparison.Ordinal);
        Assert.DoesNotContain("press_accessibility_title \"Close Commands\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Keyboard shortcuts\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-shortcuts\"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("press_accessibility_title \"Close keyboard shortcuts\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"Open Mail workspace\"", script, StringComparison.Ordinal);
        Assert.Contains("press_accessibility_title \"New message\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"composer\"", script, StringComparison.Ordinal);
        Assert.Contains("capture_state \"seeded-cleaning-assistant\"", script, StringComparison.Ordinal);
        Assert.Contains("states=${captured_states[*]}", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_macos_card_appearance_matrix_crosses_theme_density_motion_and_contrast()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "smoke-macos-card-appearance-matrix.sh"));

        Assert.Contains("themes=(Light Dark)", script, StringComparison.Ordinal);
        Assert.Contains("densities=(Comfortable Compact \"High Density\")", script, StringComparison.Ordinal);
        Assert.Contains("reduced_motion_values=(0 1)", script, StringComparison.Ordinal);
        Assert.Contains("high_contrast_values=(0 1)", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_STATE_VISUAL_SMOKE_SCOPE=\"card-core\"", script, StringComparison.Ordinal);
        Assert.Contains("smoke-macos-packaged-state-visual.sh", script, StringComparison.Ordinal);
        Assert.Contains("expected_capture_count=$((variant_count * 10))", script, StringComparison.Ordinal);
        Assert.Contains("card-appearance-matrix.tsv", script, StringComparison.Ordinal);
        Assert.Contains("variants=$variant_count captures=$capture_count", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Verify_script_mounts_dmg_and_checks_bundle_shape()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "verify-macos-dmg.sh"));

        Assert.Contains("hdiutil attach", script, StringComparison.Ordinal);
        Assert.Contains("Tapal.app", script, StringComparison.Ordinal);
        Assert.Contains("Contents/MacOS/Tapal", script, StringComparison.Ordinal);
        Assert.Contains("Info.plist", script, StringComparison.Ordinal);
        Assert.Contains("LSFileQuarantineEnabled", script, StringComparison.Ordinal);
        Assert.Contains("Tapal.app must enable Launch Services file quarantine", script, StringComparison.Ordinal);
        Assert.Contains("codesign --verify", script, StringComparison.Ordinal);
        Assert.Contains("spctl --assess", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Packaged_macos_app_zip_preserves_extended_attributes_with_ditto_without_norsrc()
    {
        var root = RepositoryRoot();
        var script = File.ReadAllText(Path.Combine(root, "scripts", "package-tapal.sh"));

        Assert.Contains("ditto -c -k --sequesterRsrc --keepParent \"$app_root\" \"$app_zip_path\"", script, StringComparison.Ordinal);
        Assert.Contains("TAPAL_PACKAGE_SKIP_APP_ZIP", script, StringComparison.Ordinal);
        Assert.Contains("$app_name-$version-$rid.app.zip", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--norsrc", script, StringComparison.Ordinal);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }

    private static int ParseHunkCount(string count)
    {
        return string.IsNullOrEmpty(count)
            ? 1
            : int.Parse(count, System.Globalization.CultureInfo.InvariantCulture);
    }
}
