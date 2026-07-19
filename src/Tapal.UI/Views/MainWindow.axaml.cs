using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.ComponentModel;
using System.Windows.Input;
using Tapal.App.Diagnostics;
using Tapal.App.Services;
using Tapal.App.ViewModels;

namespace Tapal.App.Views;

public partial class MainWindow : UserControl
{
    private const double CompactOnboardingBreakpoint = 720;
    private const double CompactMailboxWidthBreakpoint = 720;
    private const double CompactMailboxHeightBreakpoint = 560;
    private const double TabletMailboxWidthBreakpoint = 1180;
    private const double NarrowTabletReaderBreakpoint = 900;
    private const double CompactCommandBarHorizontalInset = 16;
    private const string WindowDragBackgroundTag = "WindowDragBackground";
    private const string AccountRailResizeTag = "AccountRail";
    private const string ConversationListResizeTag = "ConversationList";
    private const string ContextRailResizeTag = "ContextRail";
    private readonly IBackgroundSyncRuntime? backgroundSyncRuntime;
    private MainWindowViewModel? backgroundRuntimeViewModel;
    private bool isAttached;
    private bool hasAppliedSmokeSequence;
    private Task startupCompletionTask = Task.CompletedTask;
    private Control? activePaneResizeHandle;
    private IPointer? activePaneResizePointer;
    private string? activePaneResizeTarget;
    private double activePaneResizeStartX;
    private double activePaneResizeStartWidth;
    private bool? usesCompactOnboardingLayout;
    private MailboxLayoutMode? mailboxLayoutMode;
    private bool? usesNarrowTabletReaderLayout;
    private Grid? responsiveMailWorkspaceRoot;
    private Grid? responsiveMailboxWorkspace;
    private bool isResponsiveLayoutRefreshArmed;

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
        SizeChanged += OnMainWindowSizeChanged;
        ArmResponsiveLayoutRefresh();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
    }

    private async void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (isAttached)
        {
            return;
        }

        isAttached = true;
        Dispatcher.UIThread.Post(
            () => RefreshResponsiveLayouts(Bounds.Size),
            DispatcherPriority.Loaded);
        AppStartupTrace.Write("MainWindow.Opened: entered.");
        if (DataContext is MainWindowViewModel viewModel)
        {
            try
            {
                if (!viewModel.IsInitialized)
                {
                    await viewModel.InitializeStartupFoundationAsync();
                }

                AppStartupTrace.Write("MainWindow.Opened: first-frame foundation initialized.");
                backgroundRuntimeViewModel = viewModel;
                viewModel.PropertyChanged += OnViewModelPropertyChanged;
                if (backgroundSyncRuntime is not null)
                {
                    backgroundSyncRuntime.CycleCompleted += OnBackgroundSyncCycleCompleted;
                    StartBackgroundRuntimeWhenReady(viewModel);
                }

                startupCompletionTask = ScheduleStartupCompletion(viewModel);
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
    }

    private async Task CompleteStartupAfterFirstFrameAsync(MainWindowViewModel viewModel)
    {
        try
        {
            await viewModel.CompleteStartupAsync();
            AppStartupTrace.Write("MainWindow.Opened: deferred view model initialization completed.");

            if (!hasAppliedSmokeSequence)
            {
                await SmokeWorkspaceSequenceRunner.ApplyIfRequestedAsync(viewModel);
                hasAppliedSmokeSequence = true;
            }
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("MainWindow.Opened: deferred view model initialization failed", exception);
        }
    }

    private Task ScheduleStartupCompletion(MainWindowViewModel viewModel)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(
            async () =>
            {
                await CompleteStartupAfterFirstFrameAsync(viewModel);
                completion.TrySetResult();
            },
            DispatcherPriority.Background);
        return completion.Task;
    }

    private async void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs args)
    {
        if (!isAttached)
        {
            return;
        }

        isAttached = false;
        if (backgroundRuntimeViewModel is not null)
        {
            backgroundRuntimeViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            backgroundRuntimeViewModel = null;
        }

        if (backgroundSyncRuntime is not null)
        {
            backgroundSyncRuntime.CycleCompleted -= OnBackgroundSyncCycleCompleted;
            await backgroundSyncRuntime.StopAsync(CancellationToken.None);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainWindowViewModel.IsStartupComplete) &&
            sender is MainWindowViewModel viewModel)
        {
            StartBackgroundRuntimeWhenReady(viewModel);
        }

        if (args.PropertyName is nameof(MainWindowViewModel.IsMailWorkspaceVisible) or
            nameof(MainWindowViewModel.IsInboxMailLayoutVisible))
        {
            ArmResponsiveLayoutRefresh();
        }
    }

    private void StartBackgroundRuntimeWhenReady(MainWindowViewModel viewModel)
    {
        if (viewModel.IsStartupComplete)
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

    private void OnMainWindowSizeChanged(object? sender, SizeChangedEventArgs args) =>
        RefreshResponsiveLayouts(args.NewSize);

    private void OnMainWindowLayoutUpdated(object? sender, EventArgs args)
    {
        RefreshMailboxResponsiveLayout(Bounds.Size);
        var mailWorkspaceIsExpected =
            DataContext is not MainWindowViewModel { IsMailWorkspaceVisible: false };
        var hasRequiredMailbox =
            DataContext is not MainWindowViewModel { IsInboxMailLayoutVisible: true } ||
            responsiveMailboxWorkspace is not null;
        if (!mailWorkspaceIsExpected ||
            (responsiveMailWorkspaceRoot is not null && hasRequiredMailbox))
        {
            LayoutUpdated -= OnMainWindowLayoutUpdated;
            isResponsiveLayoutRefreshArmed = false;
        }
    }

    private void ArmResponsiveLayoutRefresh()
    {
        if (isResponsiveLayoutRefreshArmed)
        {
            return;
        }

        isResponsiveLayoutRefreshArmed = true;
        LayoutUpdated += OnMainWindowLayoutUpdated;
    }

    private void RefreshResponsiveLayouts(Size viewportSize)
    {
        RefreshOnboardingResponsiveLayout(viewportSize.Width);
        RefreshMailboxResponsiveLayout(viewportSize);
    }

    private void RefreshOnboardingResponsiveLayout(double viewportWidth)
    {
        if (viewportWidth <= 0)
        {
            return;
        }

        var useCompactLayout = viewportWidth < CompactOnboardingBreakpoint;
        if (usesCompactOnboardingLayout == useCompactLayout)
        {
            return;
        }

        var workspace = this.FindControl<Grid>("OnboardingWorkspace");
        if (workspace is null)
        {
            return;
        }

        usesCompactOnboardingLayout = useCompactLayout;
        ApplyOnboardingGridLayout(workspace, useCompactLayout);
        AppStartupTrace.Write(
            $"Onboarding viewport: width={viewportWidth:0.##}; compact={useCompactLayout}.");
        if (useCompactLayout)
        {
            if (!workspace.Classes.Contains("CompactViewport"))
            {
                workspace.Classes.Add("CompactViewport");
            }

            return;
        }

        workspace.Classes.Remove("CompactViewport");
    }

    private static void ApplyOnboardingGridLayout(Grid workspace, bool useCompactLayout)
    {
        workspace.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*" : "5*,8,6*");

        var actionPane = workspace.FindControl<Border>("OnboardingActionPane");
        var architectureGrid = workspace.FindControl<Grid>("OnboardingArchitectureGrid");
        var step1 = workspace.FindControl<Border>("OnboardingArchitectureStep1");
        var step2 = workspace.FindControl<Border>("OnboardingArchitectureStep2");
        var step3 = workspace.FindControl<Border>("OnboardingArchitectureStep3");
        var step4 = workspace.FindControl<Border>("OnboardingArchitectureStep4");
        if (actionPane is null || architectureGrid is null ||
            step1 is null || step2 is null || step3 is null || step4 is null)
        {
            return;
        }

        Grid.SetColumn(actionPane, useCompactLayout ? 0 : 2);
        architectureGrid.ColumnDefinitions = new ColumnDefinitions(useCompactLayout ? "*,*" : "*,*,*,*");
        architectureGrid.RowDefinitions = new RowDefinitions(useCompactLayout ? "Auto,Auto" : "Auto");
        architectureGrid.RowSpacing = useCompactLayout ? 12 : 0;

        Grid.SetColumn(step1, 0);
        Grid.SetRow(step1, 0);
        Grid.SetColumn(step2, 1);
        Grid.SetRow(step2, 0);
        Grid.SetColumn(step3, useCompactLayout ? 0 : 2);
        Grid.SetRow(step3, useCompactLayout ? 1 : 0);
        Grid.SetColumn(step4, useCompactLayout ? 1 : 3);
        Grid.SetRow(step4, useCompactLayout ? 1 : 0);
    }

    private void RefreshMailboxResponsiveLayout(Size viewportSize)
    {
        var viewportWidth = viewportSize.Width;
        if (viewportWidth <= 0)
        {
            return;
        }

        var mailWorkspaceRoot = FindVisualControl<Grid>("MailWorkspaceRoot");
        if (mailWorkspaceRoot is null)
        {
            return;
        }

        var mailboxWorkspace = FindVisualControl<Grid>("MailboxWorkspace");
        var layoutMode = ResolveMailboxLayoutMode(viewportSize);
        var useNarrowTabletReaderLayout =
            layoutMode == MailboxLayoutMode.Tablet && viewportWidth < NarrowTabletReaderBreakpoint;
        var globalLayoutNeedsRefresh =
            mailboxLayoutMode != layoutMode ||
            usesNarrowTabletReaderLayout != useNarrowTabletReaderLayout ||
            !ReferenceEquals(responsiveMailWorkspaceRoot, mailWorkspaceRoot);
        var mailboxLayoutNeedsRefresh =
            mailboxWorkspace is not null &&
            !ReferenceEquals(responsiveMailboxWorkspace, mailboxWorkspace);
        if (!globalLayoutNeedsRefresh && !mailboxLayoutNeedsRefresh)
        {
            ConstrainCompactCommandBar(mailWorkspaceRoot, layoutMode, viewportWidth);
            return;
        }

        mailboxLayoutMode = layoutMode;
        usesNarrowTabletReaderLayout = useNarrowTabletReaderLayout;
        responsiveMailWorkspaceRoot = mailWorkspaceRoot;
        responsiveMailboxWorkspace = mailboxWorkspace;
        SetClass(mailWorkspaceRoot, "CompactViewport", layoutMode == MailboxLayoutMode.Compact);
        SetClass(mailWorkspaceRoot, "TabletViewport", layoutMode == MailboxLayoutMode.Tablet);
        SetClass(mailWorkspaceRoot, "NarrowTabletViewport", useNarrowTabletReaderLayout);
        ApplyGlobalCommandBarLayout(mailWorkspaceRoot, layoutMode, viewportWidth);

        if (DataContext is MainWindowViewModel viewModel)
        {
            viewModel.IsCompactMailboxLayout = layoutMode == MailboxLayoutMode.Compact;
            viewModel.IsTabletMailboxLayout = layoutMode == MailboxLayoutMode.Tablet;
        }

        if (mailboxWorkspace is not null)
        {
            ApplyMailboxGridLayout(mailboxWorkspace, layoutMode, useNarrowTabletReaderLayout);
        }

        AppStartupTrace.Write(
            $"Mailbox viewport: width={viewportWidth:0.##}; height={viewportSize.Height:0.##}; mode={layoutMode}.");
    }

    private static MailboxLayoutMode ResolveMailboxLayoutMode(Size viewportSize)
    {
        var hasCompactHeight =
            viewportSize.Height > 0 && viewportSize.Height < CompactMailboxHeightBreakpoint;
        if (viewportSize.Width < CompactMailboxWidthBreakpoint || hasCompactHeight)
        {
            return MailboxLayoutMode.Compact;
        }

        var isNativeMobilePlatform = OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
        return isNativeMobilePlatform || viewportSize.Width < TabletMailboxWidthBreakpoint
            ? MailboxLayoutMode.Tablet
            : MailboxLayoutMode.Desktop;
    }

    private static void ApplyGlobalCommandBarLayout(
        Grid mailWorkspaceRoot,
        MailboxLayoutMode layoutMode,
        double viewportWidth)
    {
        var useCompactLayout = layoutMode == MailboxLayoutMode.Compact;
        mailWorkspaceRoot.ColumnDefinitions =
            new ColumnDefinitions(useCompactLayout ? "*,0,0,0" : "*,Auto,Auto,Auto");

        ConstrainCompactCommandBar(mailWorkspaceRoot, layoutMode, viewportWidth);

        var statusBarLayout = FindVisualControl<Grid>(mailWorkspaceRoot, "StatusBarLayout");

        if (statusBarLayout is not null)
        {
            statusBarLayout.ColumnDefinitions =
                new ColumnDefinitions(useCompactLayout ? "0,*,0" : "Auto,*,Auto");
        }
    }

    private static void ConstrainCompactCommandBar(
        Grid mailWorkspaceRoot,
        MailboxLayoutMode layoutMode,
        double viewportWidth)
    {
        var compactCommandBar =
            FindVisualControl<Grid>(mailWorkspaceRoot, "CompactGlobalCommandBarLayout");
        if (compactCommandBar is null)
        {
            return;
        }

        if (layoutMode != MailboxLayoutMode.Compact)
        {
            compactCommandBar.Width = double.NaN;
            compactCommandBar.MaxWidth = double.PositiveInfinity;
            return;
        }

        var availableWidth = Math.Max(0, viewportWidth - CompactCommandBarHorizontalInset);
        compactCommandBar.Width = availableWidth;
        compactCommandBar.MaxWidth = availableWidth;
    }

    private static void ApplyMailboxGridLayout(
        Grid mailboxWorkspace,
        MailboxLayoutMode layoutMode,
        bool useNarrowTabletReaderLayout)
    {
        var useCompactLayout = layoutMode == MailboxLayoutMode.Compact;
        mailboxWorkspace.ColumnDefinitions =
            new ColumnDefinitions(layoutMode switch
            {
                MailboxLayoutMode.Compact => "0,0,*,0,0",
                MailboxLayoutMode.Tablet => "0,0,Auto,Auto,*",
                _ => "Auto,Auto,Auto,Auto,*"
            });

        var contentWorkspace = FindVisualControl<Border>(mailboxWorkspace, "ContentWorkspacePane");
        var readerHeader = FindVisualControl<Grid>(mailboxWorkspace, "ReaderHeaderLayout");
        var readerSender = FindVisualControl<StackPanel>(mailboxWorkspace, "ReaderSenderSummary");
        var readerMetadata = FindVisualControl<StackPanel>(mailboxWorkspace, "ReaderMetadata");
        var readerActions = FindVisualControl<ScrollViewer>(mailboxWorkspace, "ReaderActionScroller");
        if (contentWorkspace is not null)
        {
            Grid.SetColumn(contentWorkspace, useCompactLayout ? 2 : 4);
        }

        if (readerHeader is null || readerSender is null || readerMetadata is null || readerActions is null)
        {
            return;
        }

        readerHeader.ColumnDefinitions = new ColumnDefinitions(
            useCompactLayout
                ? "*,Auto"
                : useNarrowTabletReaderLayout
                    ? "44,*"
                    : "44,*,Auto");
        readerHeader.RowDefinitions = new RowDefinitions(
            useNarrowTabletReaderLayout ? "Auto,Auto,Auto" : "Auto,Auto");

        Grid.SetRow(readerSender, 0);
        Grid.SetColumn(readerSender, useCompactLayout ? 0 : 1);

        Grid.SetRow(readerMetadata, useNarrowTabletReaderLayout ? 1 : 0);
        Grid.SetColumn(
            readerMetadata,
            useCompactLayout ? 1 : useNarrowTabletReaderLayout ? 1 : 2);
        readerMetadata.HorizontalAlignment =
            useNarrowTabletReaderLayout ? Avalonia.Layout.HorizontalAlignment.Left : Avalonia.Layout.HorizontalAlignment.Right;

        Grid.SetRow(readerActions, useNarrowTabletReaderLayout ? 2 : 1);
        Grid.SetColumn(readerActions, useCompactLayout ? 0 : 1);
        Grid.SetColumnSpan(readerActions, useNarrowTabletReaderLayout ? 1 : 2);
    }

    private enum MailboxLayoutMode
    {
        Compact,
        Tablet,
        Desktop
    }

    private T? FindVisualControl<T>(string name)
        where T : Control =>
        FindVisualControl<T>(this, name);

    private static T? FindVisualControl<T>(Control root, string name)
        where T : Control =>
        root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(control => string.Equals(control.Name, name, StringComparison.Ordinal));

    private static void SetClass(Control control, string className, bool enabled)
    {
        if (enabled)
        {
            if (!control.Classes.Contains(className))
            {
                control.Classes.Add(className);
            }

            return;
        }

        control.Classes.Remove(className);
    }

    private void OnCompactMessageRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        QueueCompactMailboxReaderOpen(viewModel);
    }

    private void OnCompactMessageListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter ||
            DataContext is not MainWindowViewModel { IsCompactMailboxLayout: true } viewModel)
        {
            return;
        }

        e.Handled = true;
        QueueCompactMailboxReaderOpen(viewModel);
    }

    private static void QueueCompactMailboxReaderOpen(MainWindowViewModel viewModel)
    {
        AppStartupTrace.Write("Compact message reader: open queued after input.");
        Dispatcher.UIThread.Post(
            () =>
            {
                TryExecuteCommand(viewModel.OpenCompactMailboxReaderCommand);
                AppStartupTrace.Write("Compact message reader: open command completed.");
            },
            DispatcherPriority.Background);
    }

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

        if (TopLevel.GetTopLevel(this) is Window window)
        {
            window.BeginMoveDrag(e);
        }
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
            var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storageProvider is null)
            {
                viewModel.StatusText = "Attachment picker is unavailable on this device.";
                return;
            }

            var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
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
