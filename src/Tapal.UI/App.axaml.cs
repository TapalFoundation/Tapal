using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Data.Core;
using Avalonia.Data.Core.Plugins;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using System;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;

namespace Tapal.App;

public partial class App : Avalonia.Application
{
    private const string SmokeWindowSizeEnvironmentVariable = "TAPAL_SMOKE_WINDOW_SIZE";
    private static readonly Uri AppIconUri = new("avares://Tapal.App/Assets/tapal-bird.png");
    private ServiceProvider? services;

    public static Func<string?, ServiceProvider>? ServiceProviderFactory { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: entered.");
        DisableAvaloniaDataAnnotationValidation();
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: validation plugins configured.");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime diagnosticDesktop &&
            TryShowDiagnosticStartupWindow(diagnosticDesktop))
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        var serviceProviderFactory = ServiceProviderFactory ??
            throw new InvalidOperationException("The platform host did not configure Tapal services.");
        services = serviceProviderFactory(Environment.GetEnvironmentVariable("TAPAL_HOME"));
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: services built.");

        try
        {
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: constructing main view.");
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: resolving main view model.");
            var mainViewModel = services.GetRequiredService<MainWindowViewModel>();
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main view model resolved.");
            var mainView = new MainWindow(
                services.GetRequiredService<IBackgroundSyncRuntime>())
            {
                DataContext = mainViewModel,
            };
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main view constructed.");

            if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            {
                singleView.MainView = mainView;
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: single view assigned.");
            }
            else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainWindow = CreateDesktopWindow(mainView);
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
            else
            {
                throw new InvalidOperationException("The platform host did not provide a supported Avalonia lifetime.");
            }
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("App.OnFrameworkInitializationCompleted: main view creation failed", exception);
            ShowStartupFailure(exception);
        }

        if (ApplicationLifetime is IControlledApplicationLifetime controlled)
        {
            controlled.Exit += (_, _) => services?.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static Window CreateDesktopWindow(MainWindow mainView)
    {
        var window = new Window
        {
            Title = "Tapal",
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            SystemDecorations = SystemDecorations.Full,
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.PreferSystemChrome,
            ExtendClientAreaTitleBarHeightHint = 34,
            CanResize = true,
            Width = 1440,
            Height = 900,
            MinWidth = 1180,
            MinHeight = 760,
            Content = mainView,
        };

        using var iconStream = AssetLoader.Open(AppIconUri);
        window.Icon = new WindowIcon(iconStream);
        ApplySmokeWindowSizeOverride(window);
        return window;
    }

    private static void ApplySmokeWindowSizeOverride(Window window)
    {
        var requestedSize = Environment.GetEnvironmentVariable(SmokeWindowSizeEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(requestedSize))
        {
            return;
        }

        var parts = requestedSize.Split(
            ['x', 'X'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2 ||
            !double.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestedWidth) ||
            !double.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestedHeight))
        {
            AppStartupTrace.Write($"MainWindow: ignored invalid smoke window size '{requestedSize}'.");
            return;
        }

        window.Width = Math.Max(window.MinWidth, requestedWidth);
        window.Height = Math.Max(window.MinHeight, requestedHeight);
        AppStartupTrace.Write($"MainWindow: smoke window size override applied {window.Width:0}x{window.Height:0}.");
    }

    private void ShowStartupFailure(Exception exception)
    {
        var message = new TextBlock
        {
            Text = "Tapal could not open its communication workspace.\n\n" +
                   MainWindowViewModel.DescribeStartupFailure(exception),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24),
        };

        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new ScrollViewer { Content = message };
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: fallback single view shown.");
            return;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var fallback = new Window
            {
                Title = "Tapal Startup Error",
                Width = 720,
                Height = 420,
                Content = message,
            };
            desktop.MainWindow = fallback;
            fallback.Show();
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: fallback startup window shown.");
        }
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

    private static void DisableAvaloniaDataAnnotationValidation()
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
