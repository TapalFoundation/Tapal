using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Globalization;
using System.ComponentModel;
using System.Windows.Input;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

public partial class MainWindow : Window
{
    private const string SmokeWindowSizeEnvironmentVariable = "TAPAL_SMOKE_WINDOW_SIZE";
    private const string WindowDragBackgroundTag = "WindowDragBackground";
    private const string AccountRailResizeTag = "AccountRail";
    private const string ConversationListResizeTag = "ConversationList";
    private const string ContextRailResizeTag = "ContextRail";
    private static readonly Uri AppIconUri = new("avares://Tapal.App/Assets/tapal-bird.png");
    private readonly IBackgroundSyncRuntime? backgroundSyncRuntime;
    private MainWindowViewModel? backgroundRuntimeViewModel;
    private Control? activePaneResizeHandle;
    private IPointer? activePaneResizePointer;
    private string? activePaneResizeTarget;
    private double activePaneResizeStartX;
    private double activePaneResizeStartWidth;

    public static readonly AttachedProperty<bool> FocusWhenTrueProperty =
        AvaloniaProperty.RegisterAttached<MainWindow, InputElement, bool>("FocusWhenTrue");

    static MainWindow()
    {
        FocusWhenTrueProperty.Changed.AddClassHandler<InputElement>((element, args) =>
        {
            if (args.NewValue is true)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!element.GetValue(FocusWhenTrueProperty))
                    {
                        return;
                    }

                    element.Focus(NavigationMethod.Tab);
                    if (element is TextBox textBox)
                    {
                        textBox.SelectAll();
                    }
                }, DispatcherPriority.Input);
            }
        });
    }

    public MainWindow()
        : this(null)
    {
    }

    public MainWindow(IBackgroundSyncRuntime? backgroundSyncRuntime)
    {
        this.backgroundSyncRuntime = backgroundSyncRuntime;
        AppStartupTrace.Write("MainWindow: constructor entered.");
        AppResourceDiagnostics.WriteSnapshot("main-window-constructor-entered");
        InitializeComponent();
        AppStartupTrace.Write("MainWindow: XAML initialized.");
        AppResourceDiagnostics.WriteSnapshot("main-window-xaml-initialized");
        AddHandler(InputElement.KeyDownEvent, OnGlobalShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(InputElement.KeyDownEvent, OnFirstRunOnboardingShortcutKeyDown, RoutingStrategies.Tunnel);
        ApplySmokeWindowSizeOverride();
        SetWindowIcon();
        AppStartupTrace.Write("MainWindow: icon set.");
        Opened += async (_, _) =>
        {
            AppStartupTrace.Write("MainWindow.Opened: entered.");
            if (DataContext is MainWindowViewModel viewModel)
            {
                try
                {
                    await viewModel.InitializeAsync();
                    AppStartupTrace.Write("MainWindow.Opened: view model initialized.");
                    if (backgroundSyncRuntime is not null)
                    {
                        backgroundSyncRuntime.CycleCompleted += OnBackgroundSyncCycleCompleted;
                        backgroundRuntimeViewModel = viewModel;
                        viewModel.PropertyChanged += OnViewModelPropertyChanged;
                        StartBackgroundRuntimeWhenReady(viewModel);
                    }
                    await SmokeWorkspaceSequenceRunner.ApplyIfRequestedAsync(viewModel);
                }
                catch (Exception exception)
                {
                    AppStartupTrace.WriteException("MainWindow.Opened: view model initialization failed", exception);
                    throw;
                }
            }

            AppResourceDiagnostics.WriteSnapshot("main-window-opened");
            AppResourceDiagnostics.WriteSnapshot("main-window-opened-after-full-gc", forceFullCollection: true);
            AppStartupTrace.Write("MainWindow.Opened: completed.");
        };
        Closed += async (_, _) =>
        {
            if (backgroundSyncRuntime is null)
            {
                return;
            }

            backgroundSyncRuntime.CycleCompleted -= OnBackgroundSyncCycleCompleted;
            if (backgroundRuntimeViewModel is not null)
            {
                backgroundRuntimeViewModel.PropertyChanged -= OnViewModelPropertyChanged;
                backgroundRuntimeViewModel = null;
            }

            await backgroundSyncRuntime.StopAsync(CancellationToken.None);
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.IsInitialized) &&
            sender is MainWindowViewModel viewModel)
        {
            StartBackgroundRuntimeWhenReady(viewModel);
        }
    }

    private void StartBackgroundRuntimeWhenReady(MainWindowViewModel viewModel)
    {
        if (viewModel.IsInitialized)
        {
            backgroundSyncRuntime?.Start();
        }
    }

    private void OnBackgroundSyncCycleCompleted(
        object? sender,
        BackgroundSyncCycleCompletedEventArgs args)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (DataContext is not MainWindowViewModel viewModel)
            {
                return;
            }

            try
            {
                await viewModel.RefreshBackgroundSyncStateAsync(args.AccountHealth);
            }
            catch (Exception exception)
            {
                AppStartupTrace.WriteException("Background sync UI refresh failed", exception);
            }
        });
    }

    public static bool GetFocusWhenTrue(InputElement element) => element.GetValue(FocusWhenTrueProperty);

    public static void SetFocusWhenTrue(InputElement element, bool value) => element.SetValue(FocusWhenTrueProperty, value);

    private void OnGlobalShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var handled = e.Key switch
        {
            Key.OemQuestion when e.KeyModifiers == KeyModifiers.Control =>
                TryExecuteCommand(viewModel.ToggleShortcutOverlayCommand),
            _ => false
        };

        if (handled)
        {
            e.Handled = true;
        }
    }

    private void OnFirstRunOnboardingShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel ||
            !viewModel.IsFirstRunOnboardingActive)
        {
            return;
        }

        var handled = e.Key switch
        {
            Key.Return when e.KeyModifiers == KeyModifiers.None =>
                TryExecuteCommand(viewModel.ConfirmOnboardingShortcutCommand),
            Key.Right when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.ConfirmOnboardingShortcutCommand),
            Key.Left when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.PreviousOnboardingShortcutCommand),
            Key.S when e.KeyModifiers == KeyModifiers.Alt =>
                TryExecuteCommand(viewModel.SkipCurrentOnboardingShortcutCommand),
            Key.Escape when e.KeyModifiers == KeyModifiers.Shift =>
                TryExecuteCommand(viewModel.SkipAllOnboardingShortcutCommand),
            _ => false
        };

        if (handled)
        {
            e.Handled = true;
        }
    }

    private static bool TryExecuteCommand(ICommand command)
    {
        if (!command.CanExecute(null))
        {
            return false;
        }

        command.Execute(null);
        return true;
    }

    private void OnWindowDragRegionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            !IsWindowDragBackground(e.Source as Control) ||
            IsFromInteractiveElement(e.Source as Control))
        {
            return;
        }

        BeginMoveDrag(e);
    }

    private void OnPaneResizePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control ||
            control.Tag is not string target ||
            DataContext is not MainWindowViewModel viewModel ||
            !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            return;
        }

        activePaneResizeHandle = control;
        activePaneResizePointer = e.Pointer;
        activePaneResizeTarget = target;
        activePaneResizeStartX = e.GetPosition(this).X;
        activePaneResizeStartWidth = GetPaneWidth(viewModel, target);
        e.Pointer.Capture(control);
        e.Handled = true;
    }

    private void OnPaneResizePointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender != activePaneResizeHandle ||
            e.Pointer != activePaneResizePointer ||
            activePaneResizeTarget is null ||
            DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var delta = e.GetPosition(this).X - activePaneResizeStartX;
        if (activePaneResizeTarget == ContextRailResizeTag)
        {
            delta = -delta;
        }

        ResizePane(viewModel, activePaneResizeTarget, activePaneResizeStartWidth + delta);
        e.Handled = true;
    }

    private void OnPaneResizePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender != activePaneResizeHandle || e.Pointer != activePaneResizePointer)
        {
            return;
        }

        e.Pointer.Capture(null);
        CompletePaneResize();
        e.Handled = true;
    }

    private void OnPaneResizePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (sender == activePaneResizeHandle)
        {
            CompletePaneResize();
        }
    }

    private void OnPaneResizeKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Control { Tag: string target } ||
            DataContext is not MainWindowViewModel viewModel ||
            e.Key is not (Key.Left or Key.Right))
        {
            return;
        }

        var delta = e.Key == Key.Right ? 12 : -12;
        if (target == ContextRailResizeTag)
        {
            delta = -delta;
        }

        ResizePane(viewModel, target, GetPaneWidth(viewModel, target) + delta);
        viewModel.StatusText = $"{GetPaneDisplayName(target)} resized";
        e.Handled = true;
    }

    private void CompletePaneResize()
    {
        if (activePaneResizeTarget is not null && DataContext is MainWindowViewModel viewModel)
        {
            viewModel.StatusText = $"{GetPaneDisplayName(activePaneResizeTarget)} resized";
        }

        activePaneResizeHandle = null;
        activePaneResizePointer = null;
        activePaneResizeTarget = null;
    }

    private static double GetPaneWidth(MainWindowViewModel viewModel, string target) => target switch
    {
        AccountRailResizeTag => viewModel.SidebarPaneWidth,
        ConversationListResizeTag => viewModel.MessageListPaneWidth,
        ContextRailResizeTag => viewModel.RightRailPaneWidth,
        _ => 0
    };

    private static void ResizePane(MainWindowViewModel viewModel, string target, double width)
    {
        switch (target)
        {
            case AccountRailResizeTag:
                viewModel.ResizeSidebarPane(width);
                break;
            case ConversationListResizeTag:
                viewModel.ResizeMessageListPane(width);
                break;
            case ContextRailResizeTag:
                viewModel.ResizeRightRailPane(width);
                break;
        }
    }

    private static string GetPaneDisplayName(string target) => target switch
    {
        AccountRailResizeTag => "Account Rail",
        ConversationListResizeTag => "Conversation List",
        ContextRailResizeTag => "Context Rail",
        _ => "Pane"
    };

    private void SetWindowIcon()
    {
        using var iconStream = AssetLoader.Open(AppIconUri);
        Icon = new WindowIcon(iconStream);
    }

    private void ApplySmokeWindowSizeOverride()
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

        Width = Math.Max(MinWidth, requestedWidth);
        Height = Math.Max(MinHeight, requestedHeight);
        AppStartupTrace.Write($"MainWindow: smoke window size override applied {Width:0}x{Height:0}.");
    }

    private void OnOnboardingPromisesPointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.PauseOnboardingTrustRotation();
        }
    }

    private void OnOnboardingPromisesPointerExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.ResumeOnboardingTrustRotation();
        }
    }

    private async void OnAttachFilesClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach files",
                AllowMultiple = true
            });
            await AddStorageItemsToComposerAsync(viewModel, files);
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Attachment picker failed: {exception.Message}";
        }
    }

    private void OnComposerBoldClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("bold");

    private void OnComposerItalicClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("italic");

    private void OnComposerBulletListClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("bulleted-list");

    private void OnComposerQuoteBlockClicked(object? sender, RoutedEventArgs e) =>
        ApplyComposerFormattingFromSelection("quote-block");

    private void OnComposerBodyKeyDown(object? sender, KeyEventArgs e)
    {
        var controlShift = KeyModifiers.Control | KeyModifiers.Shift;
        var handled =
            e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control
                ? ApplyComposerFormattingFromSelection("bold")
                : e.Key == Key.I && e.KeyModifiers == KeyModifiers.Control
                    ? ApplyComposerFormattingFromSelection("italic")
                    : e.Key == Key.D8 && e.KeyModifiers == controlShift
                        ? ApplyComposerFormattingFromSelection("bulleted-list")
                        : e.Key == Key.Q && e.KeyModifiers == controlShift &&
                          ApplyComposerFormattingFromSelection("quote-block");

        if (handled)
        {
            e.Handled = true;
        }
    }

    private bool ApplyComposerFormattingFromSelection(string formatKey)
    {
        if (DataContext is not MainWindowViewModel viewModel)
        {
            return false;
        }

        var composerBodyTextBox = this
            .GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(control => string.Equals(control.Name, "ComposerBodyTextBox", StringComparison.Ordinal));
        if (composerBodyTextBox is null)
        {
            return false;
        }

        var applied = viewModel.ApplyComposerSelectionFormatting(
            formatKey,
            composerBodyTextBox.SelectionStart,
            composerBodyTextBox.SelectionEnd);
        if (applied)
        {
            composerBodyTextBox.Focus(NavigationMethod.Tab);
        }

        return applied;
    }

    private void OnComposerAttachmentDragOver(object? sender, DragEventArgs e)
    {
#pragma warning disable CS0618
        var files = e.Data.GetFiles();
#pragma warning restore CS0618
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.IsComposerOpen || !ContainsLocalFiles(files))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnComposerAttachmentDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not MainWindowViewModel viewModel || !viewModel.IsComposerOpen)
        {
            return;
        }

        try
        {
#pragma warning disable CS0618
            var files = e.Data.GetFiles();
#pragma warning restore CS0618
            await AddStorageItemsToComposerAsync(viewModel, files);
        }
        catch (Exception exception)
        {
            viewModel.StatusText = $"Attachment drop failed: {exception.Message}";
        }
    }

    private static async Task AddStorageItemsToComposerAsync(
        MainWindowViewModel viewModel,
        IEnumerable<IStorageItem>? items)
    {
        var paths = items?
            .OfType<IStorageFile>()
            .Select(item => item.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToArray() ?? [];
        await viewModel.AddComposerAttachmentFilesAsync(paths);
    }

    private static bool ContainsLocalFiles(IEnumerable<IStorageItem>? items) =>
        items?
            .OfType<IStorageFile>()
            .Any(item => !string.IsNullOrWhiteSpace(item.TryGetLocalPath())) == true;

    private static bool IsWindowDragBackground(Control? control) =>
        string.Equals(control?.Tag as string, WindowDragBackgroundTag, StringComparison.Ordinal);

    private static bool IsFromInteractiveElement(Control? control)
    {
        while (control is not null)
        {
            if (control is Button or TextBox or ComboBox or CheckBox or SelectingItemsControl or
                ScrollBar or GridSplitter or Thumb)
            {
                return true;
            }

            control = control.Parent as Control;
        }

        return false;
    }
}
