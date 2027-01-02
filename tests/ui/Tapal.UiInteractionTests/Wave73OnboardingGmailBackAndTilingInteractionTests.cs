// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Avalonia.Presentation;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Bootstrap;
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.UiInteractionTests;

public sealed class Wave73OnboardingGmailBackAndTilingInteractionTests
{
    [AvaloniaFact]
    public async Task Wave73_Step3_SampleRemoved_GmailAndAllProviders_BackPointerAndClick_NeverHang()
    {
        var scenarios = new[]
        {
            (Width: 1280d, Height: 820d, Theme: ThemeVariant.Light, ReducedMotion: false),
            (Width: 720d, Height: 900d, Theme: ThemeVariant.Dark, ReducedMotion: false),
            (Width: 480d, Height: 480d, Theme: ThemeVariant.Light, ReducedMotion: true),
        };

        foreach (var scenario in scenarios)
        {
            var root = Directory.CreateTempSubdirectory("tapal-w73-gmail-back-").FullName;
            ServiceProvider? services = null;
            MainWindowViewModel? vm = null;
            Window? window = null;

            try
            {
                services = global::Tapal.App.Composition.AppCompositionRoot.Build(
                    root,
                    prefersReducedMotion: scenario.ReducedMotion,
                    prefersDarkTheme: scenario.Theme == ThemeVariant.Dark,
                    liveUiPresentationActor: true);
                var store = services.GetRequiredService<ILocalMailStore>();
                await store.InitializeAsync(CancellationToken.None);

                vm = services.GetRequiredService<MainWindowViewModel>();
                await vm.InitializeAsync();
                Assert.Equal(scenario.ReducedMotion, vm.IsReducedMotionEnabled);
                Assert.True(vm.IsFirstRunOnboardingActive);
                Assert.True(vm.IsOnboardingWelcomeStep);

                var view = new MainWindow { DataContext = vm };
                window = new Window
                {
                    Title = "Tapal",
                    RequestedThemeVariant = scenario.Theme,
                    Content = view,
                };
                InnvtWindowChrome.SetEnableUnifiedChrome(window, true);
                InnvtWindowChrome.ApplyDesktopWindowDefaults(
                    window,
                    defaultWidth: scenario.Width,
                    defaultHeight: scenario.Height,
                    minWidth: InnvtWindowChrome.DefaultTilingSafeMinWidth,
                    minHeight: InnvtWindowChrome.DefaultTilingSafeMinHeight,
                    allowTransparency: true);

                Assert.Equal(480d, InnvtWindowChrome.DefaultTilingSafeMinWidth);
                Assert.Equal(480d, InnvtWindowChrome.DefaultTilingSafeMinHeight);
                Assert.Equal(256, InnvtOverlayDragHelper.MaxVisualAncestorDepth);
                Assert.Equal(480d, window.MinWidth);
                Assert.Equal(480d, window.MinHeight);
                window.Show();
                Settle(window);

                var flowHost = FindByName<InnvtOnboardingFlowHost>(view, "TapalOnboardingFlowHost");
                Assert.Equal("Connect your email", flowHost.QuickStartTitle);
                Assert.Equal("Add your first account now, or open Tapal and set it up anytime.", flowHost.QuickStartSubtitle);
                Assert.DoesNotContain(
                    view.GetVisualDescendants().OfType<Button>(),
                    static b => b.Name == "ExploreSampleMailButton" ||
                                string.Equals(b.Content?.ToString(), "Try Sample Mail", StringComparison.Ordinal));

                // Navigate Step 1 -> Step 2 -> Step 3 ("Connect your workspace").
                flowHost.CurrentStep = InnvtOnboardingStep.ProductQuickStart;
                Settle(window);
                Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);

                var isDesktopViewport = scenario.Width >= 720d && scenario.Height >= 820d;

                // Exercise Gmail via real MouseDown/MouseUp (with Command fallback only on compact 480x480) -> Inline Step 3B (inside TapalOnboardingFlowHost) -> Back to 3A.
                var gmailButton = FindByName<Button>(view, "QuickStartGmailButton");
                var gmailPointerClicked = ClickWithPointer(window, gmailButton);
                if (isDesktopViewport)
                {
                    Assert.True(gmailPointerClicked, $"Expected real pointer hit on QuickStartGmailButton at {scenario.Width}x{scenario.Height}.");
                }
                else if (!vm.IsOnboardingQuickStartFormVisible)
                {
                    InvokeButtonCommand(window, gmailButton);
                }

                Assert.True(vm.IsOnboardingQuickStartFormVisible, $"Expected inline Step 3B connect form after Gmail click at {scenario.Width}x{scenario.Height}.");
                Assert.False(vm.IsOnboardingQuickStartPickerVisible);
                Assert.False(vm.IsOnboardingSetupStep);
                Assert.Equal("gmail-imap", vm.Onboarding.SelectedProvider?.Id);
                Assert.Equal("https://myaccount.google.com/apppasswords", vm.Onboarding.ExternalAppPasswordUrl);
                Assert.Equal("Connect Gmail", vm.OnboardingQuickStartTitle);
                Assert.Contains("App Password", vm.OnboardingQuickStartSubtitle, StringComparison.Ordinal);

                // Ensure legacy GET STARTED · 2 of 4 / OnboardingActionPane is completely retired.
                Assert.Null(view.FindControl<Border>("OnboardingActionPane"));

                var backButton = FindByName<Button>(view, "OnboardingBackToProvidersButton");
                Assert.True(backButton.IsEnabled);

                var backTimer = Stopwatch.StartNew();
                var backPointerClicked = ClickWithPointer(window, backButton);
                if (isDesktopViewport)
                {
                    Assert.True(backPointerClicked, $"Expected real pointer hit on OnboardingBackToProvidersButton at {scenario.Width}x{scenario.Height}.");
                }
                else if (vm.IsOnboardingQuickStartFormVisible)
                {
                    InvokeButtonCommand(window, backButton);
                }
                backTimer.Stop();

                Assert.True(backTimer.Elapsed < TimeSpan.FromSeconds(5), $"OnboardingBackToProvidersButton took too long: {backTimer.Elapsed}");
                Assert.True(vm.IsOnboardingQuickStartPickerVisible);
                Assert.False(vm.IsOnboardingQuickStartFormVisible);
                Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);

                // Also repeat pointer + click <- All providers across iCloud, Outlook, and Other Email.
                foreach (var (buttonName, expectedProviderId) in new[]
                         {
                             ("QuickStartIcloudButton", "icloud"),
                             ("QuickStartOutlookButton", "microsoft-graph"),
                             ("QuickStartImapButton", "custom-imap-smtp"),
                         })
                {
                    var trigger = FindByName<Button>(view, buttonName);
                    var triggerClicked = ClickWithPointer(window, trigger);
                    if (isDesktopViewport)
                    {
                        Assert.True(triggerClicked, $"Expected real pointer hit on {buttonName} at {scenario.Width}x{scenario.Height}.");
                    }
                    else if (!vm.IsOnboardingQuickStartFormVisible)
                    {
                        InvokeButtonCommand(window, trigger);
                    }

                    Assert.True(vm.IsOnboardingQuickStartFormVisible);
                    Assert.Equal(expectedProviderId, vm.Onboarding.SelectedProvider?.Id);
                    Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);

                    backTimer.Restart();
                    var loopBackClicked = ClickWithPointer(window, backButton);
                    if (isDesktopViewport)
                    {
                        Assert.True(loopBackClicked, $"Expected real pointer hit on OnboardingBackToProvidersButton after {buttonName} at {scenario.Width}x{scenario.Height}.");
                    }
                    else if (vm.IsOnboardingQuickStartFormVisible)
                    {
                        InvokeButtonCommand(window, backButton);
                    }
                    backTimer.Stop();

                    Assert.True(backTimer.Elapsed < TimeSpan.FromSeconds(5));
                    Assert.True(vm.IsOnboardingQuickStartPickerVisible);
                    Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);
                }

                // Tiling viewport resizes (Left Half 720x900, Quarter 720x450, Compact 480x480) lay out cleanly.
                foreach (var tile in new[] { (720d, 900d), (720d, 450d), (480d, 480d) })
                {
                    window.Width = tile.Item1;
                    window.Height = tile.Item2;
                    Settle(window);
                    Assert.True(window.Bounds.Width >= 480d);
                    Assert.True(window.Bounds.Height >= 450d);
                }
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
    public async Task Wave73_Step3_ContinueWithoutMail_SkipSetupForNow_And_OnboardingClosePreflight_SucceedCleanly()
    {
        var root = CreateCanonicalTempDirectory("tapal-w73-skip-close-");
        ExplicitProfileStartupSession? session = null;
        ServiceProvider? services = null;
        MainWindowViewModel? vm = null;
        Window? window = null;

        try
        {
            var physicalPlatform = new LocalDevelopmentPlatformServices(root, prefersReducedMotion: false, prefersDarkTheme: false);
            physicalPlatform.SetNetworkAvailableForTesting(false);
            await physicalPlatform.SecretStore.SaveAsync(
                AccountSetupUnfinishedWorkContract.EncryptionKeyName,
                Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
                CancellationToken.None);
            session = new ExplicitProfileStartupSession(
                physicalPlatform,
                physicalPlatform.Paths.DataDirectory,
                static creator => new DesktopRuleContinuityNativeBacking(creator));
            var prep = await session.CreateDistinctAsync(CancellationToken.None);
            await session.JoinAdmittedAsync();
            Assert.Equal(ExplicitProfileStartupDisposition.PreparedRouting, prep.Disposition);
            services = await session.CreateProviderAsync(prep, CancellationToken.None);
            await session.JoinAdmittedAsync();

            var store = services.GetRequiredService<ILocalMailStore>();
            await store.InitializeAsync(CancellationToken.None);

            vm = services.GetRequiredService<MainWindowViewModel>();
            await vm.InitializeAsync();
            Assert.True(vm.IsAccountSetupRecoveryConfigured);

            var view = new MainWindow { DataContext = vm };
            window = new Window
            {
                Title = "Tapal",
                Width = 1280,
                Height = 820,
                Content = view,
            };
            window.Show();
            Settle(window);

            // Navigate Step 1 -> Step 2 -> Step 3 ("Connect your workspace").
            var flowHost = FindByName<InnvtOnboardingFlowHost>(view, "TapalOnboardingFlowHost");
            flowHost.CurrentStep = InnvtOnboardingStep.ProductQuickStart;
            Settle(window);
            Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);

            // Enter Gmail -> type partial email -> ordinary desktop close preflight stays unblocked (returns true).
            Assert.True(ClickWithPointer(window, FindByName<Button>(view, "QuickStartGmailButton")));
            Assert.True(vm.IsOnboardingQuickStartFormVisible);
            Assert.True(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());

            var emailBox = FindByName<TextBox>(view, "OnboardingEmailTextBox");
            emailBox.Text = "alice@example.com";
            Settle(window);
            Assert.True(await vm.PrepareAccountSetupOrdinaryDesktopCloseAsync());

            // "<- All providers" returns cleanly from Step 3B -> Step 3A Picker.
            Assert.True(ClickWithPointer(window, FindByName<Button>(view, "OnboardingBackToProvidersButton")));
            Assert.True(vm.IsOnboardingQuickStartPickerVisible);
            Assert.False(vm.IsOnboardingQuickStartFormVisible);
            Assert.Equal(InnvtOnboardingStep.ProductQuickStart, vm.OnboardingFlowStep);

            // "Skip for now" inside TapalOnboardingFlowHost enters Workspace cleanly.
            var finishButton = flowHost.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Name == "PART_QuickStartFinishButton" ||
                             string.Equals(AutomationProperties.GetName(b), "Skip for now", StringComparison.Ordinal));
            Assert.True(ClickWithPointer(window, finishButton));
            await WaitUntilAsync(window, () => vm.IsMailWorkspaceVisible && !vm.IsFirstRunOnboardingActive, TimeSpan.FromSeconds(5));
            Assert.False(vm.IsOnboardingWizardOpen);
            Assert.True(vm.IsMailWorkspaceVisible);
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
                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is IComposerRecoveryAttachmentOutputLifetime attach)
                    {
                        await attach.CloseComposerRecoveryAttachmentOutputsAsync();
                    }
                }
                catch
                {
                }

                try
                {
                    if (services.GetService<IProfileMutationDomainLifetime>() is { } dom)
                    {
                        await dom.CloseProfileMutationDomainAsync();
                    }
                }
                catch
                {
                }

                try
                {
                    if (services.GetService<IProfileDocumentMutationBindingLifetime>() is { } doc)
                    {
                        await doc.CloseProfileDocumentBindingsAsync();
                    }
                }
                catch
                {
                }

                await services.DisposeAsync();
            }

            if (session is not null)
            {
                await session.DisposeAsync();
            }

            TryDeleteDirectory(root);
        }
    }

    private static T FindByName<T>(Visual root, string name) where T : Control =>
        Assert.Single(root.GetVisualDescendants().OfType<T>(), c => c.Name == name);

    private static void InvokeButtonCommand(Window window, Button button)
    {
        Assert.NotNull(button.Command);
        Assert.True(button.Command.CanExecute(button.CommandParameter), $"Command for {button.Name} cannot execute.");
        button.Command.Execute(button.CommandParameter);
        Settle(window);
    }

    private static bool ClickWithPointer(Window window, Control control)
    {
        control.BringIntoView();
        Settle(window);
        if (!control.IsEffectivelyVisible || control.Bounds.Width <= 0 || control.Bounds.Height <= 0)
        {
            return false;
        }

        var center = control.TranslatePoint(new Point(control.Bounds.Width / 2d, control.Bounds.Height / 2d), window);
        if (center is null ||
            center.Value.X < 0 || center.Value.Y < 0 ||
            center.Value.X > window.ClientSize.Width || center.Value.Y > window.ClientSize.Height)
        {
            return false;
        }

        window.MouseDown(center.Value, MouseButton.Left);
        Settle(window);
        window.MouseUp(center.Value, MouseButton.Left);
        Settle(window);
        return true;
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick(1);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task WaitUntilAsync(Window window, Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            Settle(window);
        }

        Assert.True(predicate());
    }

    private static string CreateCanonicalTempDirectory(string prefix)
    {
        var baseDir = Path.GetFullPath(Path.GetTempPath());
        if (OperatingSystem.IsMacOS())
        {
            if (baseDir.StartsWith("/var/", StringComparison.Ordinal))
            {
                baseDir = "/private" + baseDir;
            }
            else if (baseDir.StartsWith("/tmp/", StringComparison.Ordinal))
            {
                baseDir = "/private" + baseDir;
            }
        }

        var path = Path.Combine(baseDir, prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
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
