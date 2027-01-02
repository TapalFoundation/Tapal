// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiInteractionTests;

public sealed class Wave72OnboardingBackAndSettingsBackupInteractionTests
{
    [AvaloniaFact]
    public async Task Wave72_OnboardingStep2AndStep3_CrispSplitBackFooter_CompactResponsive_AndNavigation()
    {
        foreach (var viewport in new[]
                 {
                     (Width: 1280d, Height: 820d, Theme: ThemeVariant.Light),
                     (Width: 390d, Height: 844d, Theme: ThemeVariant.Dark),
                 })
        {
            var root = Directory.CreateTempSubdirectory("tapal-w72-onb-back-").FullName;
            ServiceProvider? services = null;
            MainWindowViewModel? vm = null;
            Window? window = null;

            try
            {
                services = global::Tapal.App.Composition.AppCompositionRoot.Build(root, liveUiPresentationActor: true);
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);

                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                vm.IsReducedMotionEnabled = true;

                var view = new MainWindow { DataContext = vm };
                window = new Window
                {
                    Width = viewport.Width,
                    Height = viewport.Height,
                    RequestedThemeVariant = viewport.Theme,
                    Content = view,
                };
                window.Show();
                Settle(window);

                var flowHost = Assert.Single(
                    view.GetVisualDescendants().OfType<InnvtOnboardingFlowHost>(),
                    static c => c.Name == "TapalOnboardingFlowHost");

                flowHost.CurrentStep = InnvtOnboardingStep.Backup;
                Settle(window);

                var step2Back = FindByName<Button>(flowHost, "PART_BackupBackButton");
                var step2BackIcon = FindByName<IconView>(step2Back, "PART_BackupBackButton_Icon");
                var setupLaterBtn = FindByName<Button>(flowHost, "PART_SetupLaterButton");
                var continueBtn = FindByName<Button>(flowHost, "PART_BackupContinueButton");
                var initialBackTheme = step2Back.Theme;

                Assert.Equal("chevron-left", step2BackIcon.IconId);
                Assert.True(step2Back.Bounds.Width >= 96d, $"Step 2 Back button too narrow: {step2Back.Bounds.Width:F1}");
                Assert.True(step2Back.Bounds.Height >= 40d, $"Step 2 Back button too short: {step2Back.Bounds.Height:F1}");
                Assert.NotNull(initialBackTheme);
                if (step2Back.Background is ISolidColorBrush backBrush)
                {
                    Assert.False(backBrush.Color == Color.FromRgb(0x00, 0x78, 0xD4));
                }

                if (viewport.Width >= 1000d)
                {
                    var backX = step2Back.TranslatePoint(new Point(0, 0), flowHost)!.Value.X;
                    var laterX = setupLaterBtn.TranslatePoint(new Point(0, 0), flowHost)!.Value.X;
                    var contX = continueBtn.TranslatePoint(new Point(0, 0), flowHost)!.Value.X;
                    Assert.True(backX < laterX, "Back button must stay on the left away from right-aligned actions.");
                    Assert.True(laterX < contX, "Set up later must precede primary Continue.");
                }

                // Live ReducedMotion toggle preserves single ControlTheme cleanly.
                vm.IsReducedMotionEnabled = false;
                Settle(window);
                Assert.Same(initialBackTheme, step2Back.Theme);
                vm.IsReducedMotionEnabled = true;
                Settle(window);
                Assert.Same(initialBackTheme, step2Back.Theme);

                // Continue -> Step 3 -> verify PART_QuickStartBackButton -> Back -> Step 2 -> Back -> Step 1.
                continueBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                Assert.Equal(InnvtOnboardingStep.ProductQuickStart, flowHost.CurrentStep);

                var step3Back = FindByName<Button>(flowHost, "PART_QuickStartBackButton");
                var step3BackIcon = FindByName<IconView>(step3Back, "PART_QuickStartBackButton_Icon");
                Assert.Equal("chevron-left", step3BackIcon.IconId);
                Assert.True(step3Back.Bounds.Width >= 96d);
                Assert.True(step3Back.Bounds.Height >= 40d);

                step3Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                Assert.Equal(InnvtOnboardingStep.Backup, flowHost.CurrentStep);

                step2Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Settle(window);
                Assert.Equal(InnvtOnboardingStep.Welcome, flowHost.CurrentStep);
            }
            finally
            {
                window?.Close();
                if (vm is not null)
                {
                    await vm.DisposeAsync();
                }

                if (services is not null)
                {
                    await services.DisposeAsync();
                }

                TryDeleteDirectory(root);
            }
        }
    }

    [AvaloniaFact]
    public async Task Wave72_SettingsBackupDestinationView_LiveSwitchConflictModal_And_PostShowReducedMotionToggle()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w72-settings-ui-").FullName;
        var conflictTargetRoot = Path.Combine(root, "ConflictBackupRoot");
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            var platformProbe = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platformProbe.Paths.ConfigDirectory);
            TapalOnboardingGateService.MarkCompletedInConfigDirectory(
                platformProbe.Paths.ConfigDirectory,
                InnvtBackupProvider.LocalOnly,
                InnvtBackupCadence.Daily,
                TapalOnboardingGateService.CurrentAppVersion);

            services = global::Tapal.App.Composition.AppCompositionRoot.Build(root, liveUiPresentationActor: true);
            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);
            await store.UpsertAccountAsync(
                new MailAccount("acc-ui-mig", "Backup Owner", "owner@example.invalid", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);

            var migrationService = services.GetRequiredService<TapalBackupMigrationService>();
            var gateService = services.GetRequiredService<TapalOnboardingGateService>();

            // Pre-seed conflict target with a valid snapshot matching this workspace key, then return to LocalOnly.
            var seedSwitch = await migrationService.SwitchDestinationAsync(
                new InnvtBackupDestinationChangeRequestedArgs(
                    InnvtBackupProvider.CustomFolder,
                    conflictTargetRoot,
                    InnvtBackupCadence.Daily,
                    InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit));
            Assert.True(seedSwitch.IsSuccess);
            var switchBack = await migrationService.SwitchDestinationAsync(
                new InnvtBackupDestinationChangeRequestedArgs(
                    InnvtBackupProvider.LocalOnly,
                    null,
                    InnvtBackupCadence.Daily,
                    InnvtBackupOldDestinationDisposition.KeepOldCopy));
            Assert.True(switchBack.IsSuccess);

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            Assert.True(vm.IsMailWorkspaceVisible);

            var view = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1280,
                Height = 860,
                RequestedThemeVariant = ThemeVariant.Light,
                Content = view,
            };
            window.Show();
            Settle(window);

            vm.ShowSettingsSectionCommand.Execute("accounts");
            Settle(window);

            var settingsView = Assert.Single(
                view.GetVisualDescendants().OfType<InnvtBackupDestinationSettingsView>(),
                static c => c.Name == "SettingsBackupDestinationView");
            Assert.Equal(InnvtBackupProvider.LocalOnly, settingsView.ActiveProvider);

            var changeBtn = FindByName<Button>(settingsView, "PART_ChangeDestinationButton");
            var initialChangeTheme = changeBtn.Theme;

            changeBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            Assert.True(vm.IsBackupDestinationPickerOpen);
            Assert.True(settingsView.IsDestinationPickerOpen);

            FindByName<Button>(settingsView, $"PART_SettingsTile_{InnvtBackupProvider.CustomFolder}")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Settle(window);
            vm.BackupCustomPath = conflictTargetRoot;
            Settle(window);

            // Clicking Switch opens MigrationSheet in ConflictResolution mode with matching key -> Restore enabled.
            FindByName<Button>(settingsView, "PART_ApplyDestinationButton")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var conflictDeadline = DateTime.UtcNow.AddSeconds(5);
            while ((!settingsView.MigrationSheet.IsOpen ||
                    settingsView.MigrationSheet.Mode != InnvtBackupMigrationSheetMode.ConflictResolution) &&
                   DateTime.UtcNow < conflictDeadline)
            {
                await Task.Delay(25);
                Settle(window);
            }

            Assert.True(settingsView.MigrationSheet.IsOpen);
            Assert.Equal(InnvtBackupMigrationSheetMode.ConflictResolution, settingsView.MigrationSheet.Mode);
            var restoreBtn = FindByName<Button>(settingsView.MigrationSheet, "PART_ConflictRestoreButton");
            var overwriteBtn = FindByName<Button>(settingsView.MigrationSheet, "PART_ConflictOverwriteButton");
            var cancelBtn = FindByName<Button>(settingsView.MigrationSheet, "PART_ConflictCancelButton");
            Assert.True(restoreBtn.IsEnabled);
            Assert.True(overwriteBtn.IsVisible);
            Assert.True(cancelBtn.IsVisible);

            // Overwrite completes migration, closes modal, commits gate preference, and updates Settings UI & VM.
            overwriteBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var completeDeadline = DateTime.UtcNow.AddSeconds(5);
            while ((settingsView.MigrationSheet.IsOpen ||
                    vm.ActiveBackupProvider != InnvtBackupProvider.CustomFolder) &&
                   DateTime.UtcNow < completeDeadline)
            {
                await Task.Delay(25);
                Settle(window);
            }

            Assert.False(settingsView.MigrationSheet.IsOpen);
            Assert.Equal(InnvtBackupProvider.CustomFolder, vm.ActiveBackupProvider);
            Assert.Equal(InnvtBackupProvider.CustomFolder, gateService.CurrentState.BackupProvider);
            var expectedTargetDir = gateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, conflictTargetRoot);
            Assert.Equal(expectedTargetDir, vm.ActiveBackupDirectoryPath);
            Assert.True(File.Exists(Path.Combine(expectedTargetDir, "tapal.db")));
            Assert.NotNull(vm.LastBackupUtc);

            // Post-Show ReducedMotion toggle must never throw or recreate button themes.
            vm.IsReducedMotionEnabled = true;
            Settle(window);
            Assert.Same(initialChangeTheme, changeBtn.Theme);
            vm.IsReducedMotionEnabled = false;
            Settle(window);
            Assert.Same(initialChangeTheme, changeBtn.Theme);
        }
        finally
        {
            window?.Close();
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            if (services is not null)
            {
                await services.DisposeAsync();
            }

            TryDeleteDirectory(root);
        }
    }

    private static T FindByName<T>(Visual root, string name) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>(), c => c.Name == name);

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
