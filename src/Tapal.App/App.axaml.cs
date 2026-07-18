using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using System;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;

namespace Tapal.App;

public partial class App : Application
{
    private ServiceProvider? services;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: entered.");
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Avoid duplicate validations from both Avalonia and the CommunityToolkit.
            // More info: https://docs.avaloniaui.net/docs/guides/development-guides/data-validation#manage-validationplugins
            DisableAvaloniaDataAnnotationValidation();
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: validation plugins configured.");

            if (TryShowDiagnosticStartupWindow(desktop))
            {
                base.OnFrameworkInitializationCompleted();
                return;
            }

            services = AppCompositionRoot.Build(Environment.GetEnvironmentVariable("TAPAL_HOME"));
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: services built.");

            try
            {
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: constructing main window.");
                var mainViewModel = services.GetRequiredService<MainWindowViewModel>();
                var mainWindow = new MainWindow(
                    services.GetRequiredService<IBackgroundSyncRuntime>())
                {
                    DataContext = mainViewModel,
                };
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window constructed.");
                desktop.MainWindow = mainWindow;
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: desktop main window assigned.");
                mainWindow.Show();
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window Show called.");
                mainWindow.Activate();
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window Activate called.");
                MacNativeAccessibilityBridge.TryInstallForStartupTrace(
                    "App.OnFrameworkInitializationCompleted: after main window Activate",
                    mainViewModel);
                Dispatcher.UIThread.Post(() =>
                {
                    mainWindow.InvalidateMeasure();
                    mainWindow.InvalidateArrange();
                    mainWindow.InvalidateVisual();
                    if (mainWindow.Content is Control content)
                    {
                        content.InvalidateMeasure();
                        content.InvalidateArrange();
                        content.InvalidateVisual();
                    }

                    AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window invalidated.");
                    MacNativeAccessibilityBridge.TryInstallForStartupTrace(
                        "App.OnFrameworkInitializationCompleted: after main window invalidated",
                        mainViewModel);
                });
            }
            catch (Exception exception)
            {
                AppStartupTrace.WriteException("App.OnFrameworkInitializationCompleted: main window creation failed", exception);
                var fallback = new Window
                {
                    Title = "TAPAL Startup Error",
                    Width = 720,
                    Height = 420,
                    Content = new TextBlock
                    {
                        Text = "TAPAL could not open its main window.\n\n" +
                               $"{MainWindowViewModel.DescribeStartupFailure(exception)}",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        Margin = new Thickness(24)
                    }
                };
                desktop.MainWindow = fallback;
                fallback.Show();
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: fallback startup window shown.");
            }

            desktop.ShutdownRequested += (_, _) => services.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static bool TryShowDiagnosticStartupWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("TAPAL_STARTUP_SIMPLE_WINDOW"),
                "1",
                StringComparison.Ordinal))
        {
            return false;
        }

        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: simple startup window requested.");
        var window = new Window
        {
            Title = "Tapal Startup Paint Check",
            Width = 720,
            Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = Brushes.White,
            Content = new Border
            {
                Background = Brushes.White,
                Padding = new Thickness(36),
                Child = new StackPanel
                {
                    Spacing = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "Tapal paint check",
                            FontSize = 32,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = new SolidColorBrush(Color.Parse("#451911"))
                        },
                        new TextBlock
                        {
                            Text = "If this window is visible, the packaged macOS app can paint simple Avalonia content.",
                            FontSize = 15,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = new SolidColorBrush(Color.Parse("#75534D"))
                        },
                        new Border
                        {
                            Width = 180,
                            Height = 44,
                            CornerRadius = new CornerRadius(8),
                            Background = new SolidColorBrush(Color.Parse("#9E3A26")),
                            Child = new TextBlock
                            {
                                Text = "Visible",
                                Foreground = Brushes.White,
                                FontWeight = FontWeight.SemiBold,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                }
            }
        };

        desktop.MainWindow = window;
        window.Show();
        window.Activate();
        Dispatcher.UIThread.Post(() =>
        {
            window.InvalidateMeasure();
            window.InvalidateArrange();
            window.InvalidateVisual();
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: simple startup window invalidated.");
        });
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: simple startup window shown.");
        return true;
    }

    private void DisableAvaloniaDataAnnotationValidation()
    {
        // Get an array of plugins to remove
        var dataValidationPluginsToRemove =
            BindingPlugins.DataValidators.OfType<DataAnnotationsValidationPlugin>().ToArray();

        // remove each entry found
        foreach (var plugin in dataValidationPluginsToRemove)
        {
            BindingPlugins.DataValidators.Remove(plugin);
        }
    }
}
