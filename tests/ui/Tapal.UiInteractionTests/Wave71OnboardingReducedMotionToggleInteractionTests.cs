// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Innvt.Framework.Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Data.Store;

namespace Tapal.UiInteractionTests;

public sealed class Wave71OnboardingReducedMotionToggleInteractionTests
{
    [AvaloniaFact]
    public async Task Wave71_PostShow_IsReducedMotionEnabled_LiveToggle_DoesNotThrow_And_PreservesAgreementToggleTheme()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w71-reduced-motion-").FullName;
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
            Assert.True(vm.IsOnboardingWelcomeStep);

            // Simulate pending native macOS ReducedMotion snapshot (= true) before first frame.
            vm.IsReducedMotionEnabled = true;

            var view = new MainWindow { DataContext = vm };
            window = new Window
            {
                Width = 1280,
                Height = 820,
                Content = view,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var flowHost = Assert.Single(
                view.GetVisualDescendants().OfType<InnvtOnboardingFlowHost>(),
                static control => control.Name == "TapalOnboardingFlowHost");
            Assert.True(flowHost.IsReducedMotion);

            var toggle = Assert.Single(
                flowHost.GetVisualDescendants().OfType<ToggleButton>(),
                static control => control.Name == "PART_AgreementToggle");
            var body = Assert.Single(
                flowHost.GetVisualDescendants().OfType<Border>(),
                static control => control.Name == "PART_AgreementBody");

            var initialTheme = toggle.Theme;
            Assert.NotNull(initialTheme);
            Assert.Contains("reduce-motion", toggle.Classes);
            Assert.False(body.IsVisible);

            // Flip IsReducedMotionEnabled true -> false after first Show/layout (reproduces macOS attach refresh).
            vm.IsReducedMotionEnabled = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.False(flowHost.IsReducedMotion);
            Assert.Same(initialTheme, toggle.Theme);
            Assert.DoesNotContain("reduce-motion", toggle.Classes);

            // Expand agreement card and toggle back false -> true -> false without throwing InvalidOperationException.
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(body.IsVisible);

            vm.IsReducedMotionEnabled = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(initialTheme, toggle.Theme);
            Assert.Contains("reduce-motion", toggle.Classes);
            Assert.True(body.IsVisible);

            vm.IsReducedMotionEnabled = false;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Same(initialTheme, toggle.Theme);
            Assert.DoesNotContain("reduce-motion", toggle.Classes);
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

            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
