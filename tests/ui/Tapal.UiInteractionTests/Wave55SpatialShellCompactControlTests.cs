// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Tapal.UiInteractionTests;

public sealed class Wave55SpatialShellCompactControlTests
{
    [AvaloniaFact]
    public void InnvtSpatialShell_portrait_compact_below_680pt_shows_and_invokes_AskAva_and_Settings_while_desktop_680pt_plus_restores_sidebar_ownership()
    {
        var askAvaCommandCount = 0;
        var askAvaEventCount = 0;
        var settingsCommandCount = 0;
        var settingsEventCount = 0;

        var shell = CreateTapalShell(
            askAvaCommand: new DelegateCommand(() => askAvaCommandCount++),
            settingsCommand: new DelegateCommand(() => settingsCommandCount++));
        shell.AskAvaInvoked += (_, _) => askAvaEventCount++;
        shell.SettingsInvoked += (_, _) => settingsEventCount++;

        var window = new Window
        {
            Width = 390,
            Height = 844,
            Content = shell,
        };

        try
        {
            window.Show();
            PumpUi(window);

            var sidebar = FindRequiredControl<GlassSurface>(shell, "PART_SidebarSurface");
            var mobileOrnament = FindRequiredControl<GlassSurface>(shell, "PART_MobileOrnament");
            var compactPanel = FindRequiredControl<StackPanel>(shell, "PART_CompactActionsPanel");
            var compactAskAva = FindRequiredControl<Button>(shell, "PART_CompactAskAvaButton");
            var compactAskAvaMark = FindRequiredControl<ShapePath>(shell, "PART_CompactAskAvaMark");
            var compactSettings = FindRequiredControl<Button>(shell, "PART_CompactSettingsButton");
            var compactSettingsIcon = FindRequiredControl<IconView>(shell, "PART_CompactSettingsIcon");
            var zone3AskAva = FindRequiredControl<Button>(shell, "PART_AskAvaButton");
            var zone3Settings = FindRequiredControl<Button>(shell, "PART_SettingsButton");

            // Portrait mobile < 680pt: sidebar hides, ornament + 44x44 compact Ask Ava & Settings appear.
            Assert.True(shell.IsCompactLayout);
            Assert.False(sidebar.IsVisible);
            Assert.True(mobileOrnament.IsVisible);
            Assert.True(compactPanel.IsVisible);
            Assert.True(compactAskAva.IsVisible);
            Assert.True(compactSettings.IsVisible);
            Assert.True(compactAskAva.Focusable);
            Assert.True(compactSettings.Focusable);
            Assert.True(compactAskAva.Bounds.Width >= 44d);
            Assert.True(compactAskAva.Bounds.Height >= 44d);
            Assert.True(compactSettings.Bounds.Width >= 44d);
            Assert.True(compactSettings.Bounds.Height >= 44d);
            Assert.Contains("innvt-spatial-compact-action", compactAskAva.Classes);
            Assert.Contains("innvt-spatial-compact-action", compactSettings.Classes);
            Assert.Equal("Ask Ava", AutomationProperties.GetName(compactAskAva));
            Assert.Equal("Settings", AutomationProperties.GetName(compactSettings));
            Assert.Equal(18d, compactAskAvaMark.Width);
            Assert.Equal(18d, compactAskAvaMark.Height);
            Assert.NotNull(compactAskAvaMark.Data);
            Assert.Contains("685.9", InnvtBrandMarks.AvaSereneHoverMonochromePathData, StringComparison.Ordinal);
            Assert.Equal("settings", compactSettingsIcon.IconId);
            Assert.Equal(18d, compactSettingsIcon.IconSize);

            compactAskAva.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            compactSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, askAvaCommandCount);
            Assert.Equal(1, askAvaEventCount);
            Assert.Equal(1, settingsCommandCount);
            Assert.Equal(1, settingsEventCount);

            // Narrow 320pt portrait keeps both compact triggers visible and >= 44pt.
            ResizeWindow(window, 320d, 640d);
            Assert.True(shell.IsCompactLayout);
            Assert.True(compactAskAva.IsVisible);
            Assert.True(compactSettings.IsVisible);
            Assert.True(compactAskAva.Bounds.Width >= 44d);
            Assert.True(compactSettings.Bounds.Width >= 44d);

            // Breakpoint >= 680pt and desktop 1280pt restore Zone 3 sidebar ownership and hide compact header triggers.
            foreach (var desktopWidth in new[] { 680d, 1280d })
            {
                ResizeWindow(window, desktopWidth, 800d);
                Assert.False(shell.IsCompactLayout);
                Assert.True(sidebar.IsVisible);
                Assert.False(mobileOrnament.IsVisible);
                Assert.False(compactPanel.IsVisible);
                Assert.False(compactAskAva.IsVisible);
                Assert.False(compactSettings.IsVisible);
                Assert.True(zone3AskAva.IsVisible);
                Assert.True(zone3Settings.IsVisible);
            }

            zone3AskAva.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            zone3Settings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(2, askAvaCommandCount);
            Assert.Equal(2, askAvaEventCount);
            Assert.Equal(2, settingsCommandCount);
            Assert.Equal(2, settingsEventCount);

            // Shrinking back below 680pt cleanly restores compact header ownership.
            ResizeWindow(window, 390d, 844d);
            Assert.True(shell.IsCompactLayout);
            Assert.False(sidebar.IsVisible);
            Assert.True(compactPanel.IsVisible);
            Assert.True(compactAskAva.IsVisible);
            Assert.True(compactSettings.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InnvtSpatialShell_compact_triggers_honor_ShowAskAva_and_null_commands_fail_closed()
    {
        var askAvaInvoked = 0;
        var settingsCalls = 0;

        var shell = CreateTapalShell(askAvaCommand: null, settingsCommand: null);
        shell.AskAvaInvoked += (_, _) => askAvaInvoked++;

        var window = new Window
        {
            Width = 390,
            Height = 844,
            Content = shell,
        };

        try
        {
            window.Show();
            PumpUi(window);

            var compactPanel = FindRequiredControl<StackPanel>(shell, "PART_CompactActionsPanel");
            var compactAskAva = FindRequiredControl<Button>(shell, "PART_CompactAskAvaButton");
            var compactSettings = FindRequiredControl<Button>(shell, "PART_CompactSettingsButton");

            Assert.True(shell.IsCompactLayout);
            Assert.False(compactPanel.IsVisible);
            Assert.False(compactAskAva.IsVisible);
            Assert.False(compactSettings.IsVisible);

            shell.ShowAskAva = true;
            PumpUi(window);
            Assert.True(compactPanel.IsVisible);
            Assert.True(compactAskAva.IsVisible);
            Assert.False(compactSettings.IsVisible);

            compactAskAva.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, askAvaInvoked);

            shell.SettingsCommand = new DelegateCommand(() => settingsCalls++);
            PumpUi(window);
            Assert.True(compactSettings.IsVisible);

            compactSettings.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, settingsCalls);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void InnvtSpatialShell_Wave25B_AskAva_and_Settings_active_highlights_clear_primary_nav_across_compact_and_desktop()
    {
        var shell = CreateTapalShell(
            askAvaCommand: new DelegateCommand(() => { }),
            settingsCommand: new DelegateCommand(() => { }));

        var window = new Window
        {
            Width = 1280,
            Height = 800,
            Content = shell,
        };

        try
        {
            window.Show();
            PumpUi(window);

            var zone3AskAva = FindRequiredControl<Button>(shell, "PART_AskAvaButton");
            var zone3Settings = FindRequiredControl<Button>(shell, "PART_SettingsButton");
            var askAvaIndicator = FindRequiredControl<Border>(shell, "PART_AskAvaIndicator");
            var settingsIndicator = FindRequiredControl<Border>(shell, "PART_SettingsIndicator");
            var compactAskAva = FindRequiredControl<Button>(shell, "PART_CompactAskAvaButton");
            var compactSettings = FindRequiredControl<Button>(shell, "PART_CompactSettingsButton");

            IReadOnlyList<Button> PrimaryButtons() => shell.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("innvt-spatial-nav") && b.Name is null)
                .ToList();
            IReadOnlyList<Button> OrnamentButtons() => shell.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("innvt-spatial-ornament-btn"))
                .ToList();

            Assert.Equal(4, PrimaryButtons().Count);
            Assert.Equal(4, OrnamentButtons().Count);

            // Baseline: first primary tab ("inbox") is active; utility buttons and indicators are inactive.
            Assert.True(shell.PrimaryNavItems[0].IsActive);
            Assert.Contains("active", PrimaryButtons()[0].Classes);
            Assert.Contains("active", OrnamentButtons()[0].Classes);
            Assert.DoesNotContain("active", zone3AskAva.Classes);
            Assert.DoesNotContain("active", zone3Settings.Classes);
            Assert.DoesNotContain("active", compactAskAva.Classes);
            Assert.DoesNotContain("active", compactSettings.Classes);
            Assert.False(askAvaIndicator.IsVisible);
            Assert.False(settingsIndicator.IsVisible);

            // Opening Ask Ava clears Inbox highlight even when ActiveNavId remains "inbox".
            shell.IsAskAvaActive = true;
            PumpUi(window);
            Assert.All(shell.PrimaryNavItems, item => Assert.False(item.IsActive));
            Assert.All(PrimaryButtons(), btn => Assert.DoesNotContain("active", btn.Classes));
            Assert.All(OrnamentButtons(), btn => Assert.DoesNotContain("active", btn.Classes));
            Assert.Contains("active", zone3AskAva.Classes);
            Assert.Contains("active", compactAskAva.Classes);
            Assert.True(askAvaIndicator.IsVisible);
            Assert.DoesNotContain("active", zone3Settings.Classes);
            Assert.False(settingsIndicator.IsVisible);

            // Switching to Settings highlights Settings across compact and desktop without falling back to primary[0].
            shell.IsAskAvaActive = false;
            shell.IsSettingsActive = true;
            PumpUi(window);
            Assert.All(shell.PrimaryNavItems, item => Assert.False(item.IsActive));
            Assert.All(PrimaryButtons(), btn => Assert.DoesNotContain("active", btn.Classes));
            Assert.All(OrnamentButtons(), btn => Assert.DoesNotContain("active", btn.Classes));
            Assert.Contains("active", zone3Settings.Classes);
            Assert.Contains("active", compactSettings.Classes);
            Assert.True(settingsIndicator.IsVisible);
            Assert.DoesNotContain("active", zone3AskAva.Classes);
            Assert.DoesNotContain("active", compactAskAva.Classes);
            Assert.False(askAvaIndicator.IsVisible);

            // Returning to Inbox clears utility indicators cleanly in both compact and desktop modes.
            ResizeWindow(window, 390d, 844d);
            shell.IsSettingsActive = false;
            shell.ActiveNavId = "inbox";
            PumpUi(window);
            Assert.True(shell.PrimaryNavItems[0].IsActive);
            Assert.Contains("active", OrnamentButtons()[0].Classes);
            Assert.DoesNotContain("active", compactSettings.Classes);
            Assert.False(settingsIndicator.IsVisible);

            // Explicit "settings" ActiveNavId also activates Settings when IsSettingsActive is false.
            shell.ActiveNavId = "settings";
            PumpUi(window);
            Assert.All(shell.PrimaryNavItems, item => Assert.False(item.IsActive));
            Assert.All(OrnamentButtons(), btn => Assert.DoesNotContain("active", btn.Classes));
            Assert.Contains("active", compactSettings.Classes);
            Assert.True(settingsIndicator.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    private static InnvtSpatialShell CreateTapalShell(ICommand? askAvaCommand, ICommand? settingsCommand)
    {
        return new InnvtSpatialShell
        {
            AppName = "Tapal",
            AppIconId = "mail",
            ActiveNavId = "inbox",
            AskAvaLabel = "Ask Ava",
            AskAvaBadge = "50/50",
            AskAvaCommand = askAvaCommand,
            SettingsLabel = "Settings",
            SettingsCommand = settingsCommand,
            PrimaryNavItems =
            {
                new SpatialNavItem { Id = "inbox", Label = "Inbox", IconId = "mail", IsActive = true },
                new SpatialNavItem { Id = "brief", Label = "Today's Brief", IconId = "sparkles" },
                new SpatialNavItem { Id = "clean", Label = "Cleaning Assistant", IconId = "cleanup" },
                new SpatialNavItem { Id = "sent", Label = "Sent & Drafts", IconId = "send" },
            },
            MainContent = new Border(),
        };
    }

    private static void ResizeWindow(Window window, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        PumpUi(window);
    }

    private static void PumpUi(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static T FindRequiredControl<T>(Visual root, string name) where T : Control
    {
        var match = root.GetLogicalDescendants().OfType<T>()
            .FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? root.GetVisualDescendants().OfType<T>()
                .FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));
        return Assert.IsType<T>(match, exactMatch: false);
    }

    private sealed class DelegateCommand(Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => execute();
    }
}
