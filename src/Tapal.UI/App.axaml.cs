using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using System;
using System.Globalization;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Core.Lifetime;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Diagnostics;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.App.Views;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.App;

public partial class App : Avalonia.Application
{
    private const string SmokeWindowSizeEnvironmentVariable = "TAPAL_SMOKE_WINDOW_SIZE";
    internal static TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);
    internal static TimeSpan PostDeadlineDisposalGrace { get; set; } = TimeSpan.FromMilliseconds(150);
    internal static TimeSpan DesktopExitTimeoutValue { get; set; } = TimeSpan.FromSeconds(30);
    private static readonly Uri AppIconUri = new("avares://Tapal.App/Assets/tapal-bird.png");
    private ServiceProvider? services;
    private IExplicitProfileStartupSession? profileStartup;
    private ExplicitProfileStartupView? profileStartupView;
    private MainWindowViewModel? mainViewModel;
    private IPlatformServices? shutdownPlatformOwner;
    private MainWindow? mainView;
    private IBackgroundSyncRuntime? backgroundSyncRuntime;
    private MailReplyWatchReceiveService? replyWatchReceiveService;
    private MailReplyWatchSentActivationService? sentActivationService;
    private readonly object shutdownGate = new();
    private readonly OperationAdmission rootStartupUiAdmission = new(1);
    private readonly AsyncLocal<InvocationMarker<OperationAdmission.Reservation>?> rootStartupUiExecutingInvocation = new();
    private OperationAdmission.Reservation? rootStartupUiReservation;
    private Action? rootStartupUiCapturedBody;
    private Task? rootStartupUiActual;
    private Task? rootStartupUiOutcomeObserver;
    private Exception? rootStartupUiSetupFailure;
    private Exception? rootStartupUiProducerFailure;
    private Exception? rootStartupUiFirstFailure;
    private Task<bool>? shutdownTask;
    private readonly AsyncLocal<InvocationMarker<Task<bool>>?> sharedShutdownExecutingInvocation = new();
    private SharedShutdownAdmission? sharedShutdownAdmission;
    private DesktopShutdownRequest? desktopShutdownRequest;
    private DesktopShutdownRequest? heldDesktopShutdownRequest;
    private DesktopShutdownRequest? desktopShutdownResumptionRequest;
    private Task? desktopShutdownRequestObserver;
    private bool desktopShutdownRequestObserverStarting;
    private Exception? desktopShutdownRequestFailure;
    private object? journalDesktopClosePreflightOwner;
    private Task? journalDesktopClosePreflight;
    private Exception? journalDesktopClosePreflightFailure;
    private bool journalDesktopClosePreflightStarting;
    private Exception? shutdownFailure;
    private IClassicDesktopStyleApplicationLifetime? shutdownDesktopLifetime;
    private TaskCompletionSource<bool>? desktopExitAcknowledged;
    private bool resumeDesktopShutdown;
    private bool allowDesktopShutdown;
    private volatile bool exitObserved;

    internal static Action<int> ForcedProcessExitHandler { get; set; } = Environment.Exit;

    public static Func<string?, ServiceProvider>? ServiceProviderFactory { get; set; }
    public static Func<string?, IExplicitProfileStartupSession?>? ProfileStartupFactory { get; set; }
    public static bool ExplicitProfileSelectorRequested { get; set; } = true;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: entered.");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime diagnosticDesktop &&
            TryShowDiagnosticStartupWindow(diagnosticDesktop))
        {
            base.OnFrameworkInitializationCompleted();
            return;
        }

        try
        {
            if (!Dispatcher.UIThread.CheckAccess())
                throw new InvalidOperationException("Tapal must construct its live view model on the UI thread.");
            var rootDirectory = Environment.GetEnvironmentVariable("TAPAL_HOME");
            profileStartup = ProfileStartupFactory?.Invoke(rootDirectory);
            if (profileStartup is { } startup)
            {
                Volatile.Write(ref shutdownPlatformOwner, startup.PhysicalPlatformOwner);
                profileStartupView = new ExplicitProfileStartupView(startup, PublishPreparedProvider);
                if (startup.InitialPreparation is { } actualInitialPreparation)
                {
                    ShowProfileStartup(profileStartupView);
                    profileStartupView.OpenInitialPreparation(actualInitialPreparation);
                }
                else if (!ExplicitProfileSelectorRequested)
                {
                    ShowProfileStartup(ExplicitProfileStartupView.CreateSilentLaunchBackdrop(
                        startup.PhysicalPlatformOwner?.PrefersDarkTheme == true));
                    profileStartupView.OpenDefaultWorkspaceSilently(() =>
                    {
                        if (profileStartupView is { } fallbackView)
                        {
                            ShowProfileStartup(fallbackView);
                        }
                    });
                }
                else
                {
                    ShowProfileStartup(profileStartupView);
                    profileStartupView.LoadExistingChoices();
                }
            }
            else
            {
                var serviceProviderFactory = ServiceProviderFactory ??
                    throw new InvalidOperationException("The platform host did not configure Tapal services.");
                PublishPreparedProvider(serviceProviderFactory(rootDirectory));
            }
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("App.OnFrameworkInitializationCompleted: main view creation failed", exception);
            ShowStartupFailure(exception);
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktopLifetime)
        {
            desktopLifetime.ShutdownRequested += (_, args) =>
            {
                if (allowDesktopShutdown || exitObserved) return;
                // Public lifetime args do not expose the OS cause. Cancel this
                // exact unknown request; only real preflight or an independently
                // admitted original flight may later resume desktop exit.
                args.Cancel = true;
                BeginDesktopShutdownRequest(desktopLifetime, args,
                    DesktopShutdownRequestOrigin.UnknownLifetimeRequest, observedWindowCloseReason: null, originalWindow: null);
            };
            if (desktopLifetime.MainWindow is { } mainWindow)
            {
                mainWindow.Closing += (_, args) =>
                {
                    if (allowDesktopShutdown) return;
                    var closeReason = args.CloseReason;
                    if (closeReason == WindowCloseReason.OSShutdown)
                        BeginShutdown(desktopLifetime, resumeDesktop: false,
                            ShutdownAdmissionOrigin.ObservedWindowClosing, args);
                    else
                    {
                        args.Cancel = true;
                        // Window.Close can precede the lifetime request. Retain
                        // this actual ordinary Window event through the SAME
                        // preflight/independent-flight observer path.
                        BeginDesktopShutdownRequest(desktopLifetime, args,
                            DesktopShutdownRequestOrigin.ObservedWindowClosing, closeReason, mainWindow);
                    }
                };
            }
        }
        if (ApplicationLifetime is IControlledApplicationLifetime controlled)
            controlled.Exit += (_, args) =>
            {
                lock (shutdownGate)
                {
                    exitObserved = true;
                    desktopExitAcknowledged?.TrySetResult(true);
                }
                SignalPlatformSecretStoreShutdown();
                // Exit is synchronous, including on mobile and OS shutdown. Do
                // not dispose dependencies ahead of an unfinished helper drain.
                BeginShutdown(null, resumeDesktop: false,
                    ShutdownAdmissionOrigin.ObservedExit, args);
            };

        base.OnFrameworkInitializationCompleted();
    }

    private bool IsShutdownStarted() { lock (shutdownGate) return shutdownTask is not null; }

    private void ShowProfileStartup(Control selector)
    {
        if (ApplicationLifetime is ISingleViewApplicationLifetime singleView) singleView.MainView = selector;
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = CreateDesktopWindow(selector);
            desktop.MainWindow = window; window.Show(); window.Activate();
        }
        else throw new InvalidOperationException("The platform host did not provide a supported Avalonia lifetime.");
    }

    private void PublishPreparedProvider(ServiceProvider actualProvider)
    {
        if (!Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("Live provider handoff requires the UI thread.");
        if (services is not null) throw new InvalidOperationException("An existing provider cannot be replaced during this launch.");
        // Capture before ANY platform/VM/view callback. Shutdown first joins the
        // startup producer/presentation, then sees this late provider and Main.
        services = actualProvider;
        var actualPlatform = actualProvider.GetRequiredService<IPlatformServices>();
        Volatile.Write(ref shutdownPlatformOwner, actualPlatform is IPlatformPhysicalOwnership routed
            ? routed.PhysicalPlatformOwner : actualPlatform);
        if (IsShutdownStarted()) return;
        try
        {
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: services built.");
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: constructing main view.");
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: resolving main view model.");
            replyWatchReceiveService = services.GetRequiredService<MailReplyWatchReceiveService>();
            sentActivationService = services.GetRequiredService<MailReplyWatchSentActivationService>();
            if (IsShutdownStarted()) return;
            var mainViewModel = services.GetRequiredService<MainWindowViewModel>();
            this.mainViewModel = mainViewModel;
            if (IsShutdownStarted()) return;
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main view model resolved.");
            var backgroundSyncRuntime = services.GetRequiredService<IBackgroundSyncRuntime>();
            this.backgroundSyncRuntime = backgroundSyncRuntime;
            if (IsShutdownStarted()) return;
            var mainView = new MainWindow(backgroundSyncRuntime)
            {
                DataContext = mainViewModel,
            };
            this.mainView = mainView;
            if (IsShutdownStarted()) return;
            AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main view constructed.");

            if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            {
                singleView.MainView = mainView;
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: single view assigned.");
            }
            else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                var mainWindow = desktop.MainWindow;
                if (mainWindow is null) mainWindow = CreateDesktopWindow(mainView);
                else mainWindow.Content = mainView;
                mainWindow.RequestedThemeVariant = mainViewModel.SelectedThemeMode == Tapal.App.ViewModels.ThemeMode.System
                    ? ThemeVariant.Default
                    : (mainViewModel.IsDarkSurfaceTheme ? ThemeVariant.Dark : ThemeVariant.Light);
                InnvtWindowChrome.SetEnableUnifiedChrome(mainWindow, true);
                InnvtWindowChrome.ApplyForMaterial(mainWindow, isSolid: mainViewModel.IsCanonicalSolidSurfaceRequired);
                desktop.MainWindow = mainWindow;
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: desktop main window assigned.");
                mainWindow.Show();
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window Show called.");
                mainWindow.Activate();
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window Activate called.");
                MacNativeAccessibilityBridge.TryInstallForStartupTrace(
                    "App.OnFrameworkInitializationCompleted: after main window Activate",
                    mainViewModel, mainWindow);
                QueueLateStartupUiTurn(actualProvider, mainViewModel, mainView, mainWindow, desktop);
            }
            else
            {
                throw new InvalidOperationException("The platform host did not provide a supported Avalonia lifetime.");
            }
        }
        catch (Exception original)
        {
            // Late startup runs through a retained UI producer after the initial
            // framework callback. Keep its provider captured and show a held
            // view without replacing the desktop window's close handlers.
            if (profileStartup is not null && !IsShutdownStarted())
            {
                try { ShowStartupFailure(original); } catch { /* First failure remains authoritative. */ }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw(); throw;
        }
    }

    private void QueueLateStartupUiTurn(ServiceProvider provider, MainWindowViewModel viewModel,
        MainWindow view, Window window, IClassicDesktopStyleApplicationLifetime desktop)
    {
        bool IsCurrent() => !IsShutdownStarted() && ReferenceEquals(services, provider) &&
            ReferenceEquals(mainViewModel, viewModel) && ReferenceEquals(mainView, view) &&
            ReferenceEquals(ApplicationLifetime, desktop) && ReferenceEquals(desktop.MainWindow, window) &&
            ReferenceEquals(window.Content, view);
        OperationAdmission.Reservation? queuedAdmission = null;
        Action body = () =>
        {
            // Exact lexical membership of this actual Action receipt. Core's
            // reservation supplies identity; it does not infer actor membership.
            var prior = rootStartupUiExecutingInvocation.Value;
            var invocation = new InvocationMarker<OperationAdmission.Reservation>(queuedAdmission ??
                throw new InvalidOperationException("The root startup UI admission identity is unconfirmed."));
            rootStartupUiExecutingInvocation.Value = invocation;
            try
            {
                if (!IsCurrent()) return;
                window.InvalidateMeasure();
                if (!IsCurrent()) return;
                window.InvalidateArrange();
                if (!IsCurrent()) return;
                window.InvalidateVisual();
                if (!IsCurrent()) return;
                view.InvalidateMeasure();
                if (!IsCurrent()) return;
                view.InvalidateArrange();
                if (!IsCurrent()) return;
                view.InvalidateVisual();
                if (!IsCurrent()) return;
                AppStartupTrace.Write("App.OnFrameworkInitializationCompleted: main window invalidated.");
                if (!IsCurrent()) return;
                MacNativeAccessibilityBridge.TryInstallForStartupTrace(
                    "App.OnFrameworkInitializationCompleted: after main window invalidated", viewModel, window);
            }
            catch (Exception original)
            {
                lock (shutdownGate)
                {
                    rootStartupUiProducerFailure ??= original;
                    rootStartupUiFirstFailure ??= original;
                }
                try { if (IsCurrent()) viewModel.ReportFirstFrameStartupFailure(original); }
                catch (Exception reporting)
                {
                    lock (shutdownGate)
                    {
                        rootStartupUiSetupFailure ??= reporting;
                        rootStartupUiFirstFailure ??= reporting;
                    }
                }
                throw;
            }
            finally
            {
                // Copied execution contexts share this same witness object;
                // they cannot keep claiming membership after this Action ends.
                invocation.End();
                rootStartupUiExecutingInvocation.Value = prior;
            }
        };
        OperationAdmission.Reservation? reservation;
        lock (shutdownGate)
        {
            if (shutdownTask is not null) return;
            if (!rootStartupUiAdmission.TryReserve(out reservation))
            {
                rootStartupUiSetupFailure ??= new StartupAdmissionHeldException(
                    viewModel.ShellLocalization["startup.root.ui.admission.held"].Text);
                rootStartupUiFirstFailure ??= rootStartupUiSetupFailure;
            }
            else
            {
                rootStartupUiReservation = reservation;
                queuedAdmission = reservation;
                rootStartupUiCapturedBody = body;
            }
        }
        if (reservation is null)
        {
            AppStartupTrace.WriteException("App startup display action held", rootStartupUiSetupFailure!);
            if (IsCurrent()) viewModel.ReportFirstFrameStartupFailure(rootStartupUiSetupFailure!);
            return;
        }
        try
        {
            var observerStart = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var observer = ObserveRootStartupUiOutcomeAsync(observerStart.Task);
            lock (shutdownGate) rootStartupUiOutcomeObserver = observer;
            // Selected public Action receipt: no async-void Post or replacement task.
            var actual = Dispatcher.UIThread.InvokeAsync(body, DispatcherPriority.Normal,
                CancellationToken.None).GetTask();
            lock (shutdownGate) rootStartupUiActual = actual;
            try { reservation.Bind(actual); }
            catch (Exception setup)
            {
                lock (shutdownGate)
                {
                    rootStartupUiSetupFailure ??= setup;
                    rootStartupUiFirstFailure ??= setup;
                }
            }
            observerStart.TrySetResult(true);
        }
        catch (Exception setup)
        {
            // Queue insertion can precede a throwing scheduler setup. No exact
            // returned Task means this retained reservation/body stays held.
            lock (shutdownGate)
            {
                rootStartupUiSetupFailure ??= setup;
                rootStartupUiFirstFailure ??= setup;
            }
            AppStartupTrace.WriteException("App startup display action could not be confirmed", setup);
        }
    }

    private async Task ObserveRootStartupUiOutcomeAsync(Task start)
    {
        await start.ConfigureAwait(false);
        Task actual;
        lock (shutdownGate) actual = rootStartupUiActual!;
        try { await actual.ConfigureAwait(false); }
        catch (Exception original)
        {
            lock (shutdownGate)
            {
                rootStartupUiProducerFailure ??= original;
                rootStartupUiFirstFailure ??= original;
            }
            AppStartupTrace.WriteException("App startup display action failed", original);
        }
    }

    private enum ShutdownAdmissionOrigin
    {
        OrdinaryDesktopPreflight,
        ObservedWindowClosing,
        OriginalNativeRequest,
        ObservedExit,
    }

    // Bound once, at the same reservation that creates the original shared Task.
    // A later request/terminal Task cannot manufacture or replace these facts.
    private sealed class SharedShutdownAdmission(Task<bool> actual,
        ShutdownAdmissionOrigin origin, IPlatformServices? physicalOwner, object? request)
    {
        public Task<bool> Actual { get; } = actual;
        public ShutdownAdmissionOrigin Origin { get; } = origin;
        public IPlatformServices? PhysicalOwner { get; } = physicalOwner;
        public object? Request { get; } = request;
    }

    private enum DesktopShutdownRequestOrigin
    {
        UnknownLifetimeRequest,
        ObservedWindowClosing,
    }

    // Exact original preflight aliases, captured before its awaited form work.
    // This DATA does not admit shutdown or replace a form's own close proof.
    private sealed record OrdinaryDesktopCloseSource(
        MainWindowViewModel? Editor, MainWindow? View,
        OperationAdmission.Reservation? Startup);

    private sealed class DesktopShutdownRequest(
        IClassicDesktopStyleApplicationLifetime lifetime, object request,
        DesktopShutdownRequestOrigin origin, WindowCloseReason? observedWindowCloseReason, Window? originalWindow)
    {
        public IClassicDesktopStyleApplicationLifetime Lifetime { get; } = lifetime;
        public object Request { get; } = request;
        public DesktopShutdownRequestOrigin Origin { get; } = origin;
        public WindowCloseReason? ObservedWindowCloseReason { get; } = observedWindowCloseReason;
        public Window? OriginalWindow { get; } = originalWindow;
        // All mutable request facts are protected by shutdownGate. A settled
        // request is retained for its outcome but can never bless later work.
        public object? PreflightOwner;
        public bool Pending = true;
        public bool ObserverAttached;
        public bool ResumeSourceCheckEntered;
        public bool ResumeSourceCheckCurrent;
        public string Outcome = "Awaiting ordinary preflight";
        public Exception? Failure;
    }

    private void BeginDesktopShutdownRequest(IClassicDesktopStyleApplicationLifetime lifetime,
        object request, DesktopShutdownRequestOrigin origin, WindowCloseReason? observedWindowCloseReason,
        Window? originalWindow)
    {
        var currentLifetime = ReferenceEquals(Current, this) && ReferenceEquals(ApplicationLifetime, lifetime);
        DesktopShutdownRequest captured;
        var foreignSource = false;
        lock (shutdownGate)
        {
            if (exitObserved || allowDesktopShutdown) return;
            if (ReferenceEquals(heldDesktopShutdownRequest?.Request, request)) return;
            if (desktopShutdownRequest is { } prior &&
                (prior.Pending || ReferenceEquals(prior.Request, request)))
            {
                // Coalesce reentrant/duplicate events without replacing the
                // exact request already bound to preflight or the observer.
                if (!ReferenceEquals(prior.Lifetime, lifetime) || prior.Origin != origin ||
                    !ReferenceEquals(prior.OriginalWindow, originalWindow))
                {
                    captured = new(lifetime, request, origin, observedWindowCloseReason, originalWindow);
                    foreignSource = true;
                }
                else
                {
                    captured = prior;
                    if (!captured.Pending) return;
                }
            }
            else
                desktopShutdownRequest = captured = new(lifetime, request, origin, observedWindowCloseReason, originalWindow);
        }
        try
        {
            if (foreignSource)
            {
                HoldDesktopShutdownRequest(captured, "Another exact desktop request owns pending shutdown", null);
                return;
            }
            if (!currentLifetime || !Dispatcher.UIThread.CheckAccess() ||
                !OwnsDesktopShutdownRequestSource(captured))
            {
                HoldDesktopShutdownRequest(captured,
                    "Desktop request held outside its original UI lifetime", null);
                return;
            }
            RequireIndependentDesktopShutdownObservation();
            // Independence callouts may replace lifetime/owners or independently
            // admit a forced flight; re-read actual facts before selecting it.
            if (!OwnsDesktopShutdownRequestSource(captured))
            {
                HoldDesktopShutdownRequest(captured, "Desktop request became stale", null);
                return;
            }
            CancelPendingStartupKeychainWait();
            if (TryAttachDesktopShutdownRequestObserver(captured)) return;
            if (Volatile.Read(ref shutdownTask) is not null)
            {
                HoldDesktopShutdownRequest(captured,
                    "Cached shutdown has no selectable independent observer for this request", null);
                return;
            }
            lock (shutdownGate)
                if (ReferenceEquals(desktopShutdownRequest, captured) && captured.Pending &&
                    journalDesktopClosePreflightOwner is { } preflightOwner)
                    captured.PreflightOwner = preflightOwner;
            BeginShutdown(lifetime, resumeDesktop: true,
                ShutdownAdmissionOrigin.OrdinaryDesktopPreflight, request);
            lock (shutdownGate)
            {
                if (ReferenceEquals(desktopShutdownRequest, captured) && captured.Pending &&
                    !captured.ObserverAttached && captured.PreflightOwner is null)
                {
                    captured.Pending = false;
                    captured.Outcome = "Ordinary preflight did not admit or retain this request";
                }
            }
        }
        catch (Exception error)
        {
            HoldDesktopShutdownRequest(captured,
                "Desktop request held; independence or preflight failed", error);
        }
    }

    private void HoldDesktopShutdownRequest(DesktopShutdownRequest request,
        string outcome, Exception? failure)
    {
        lock (shutdownGate)
        {
            request.Pending = false;
            request.Outcome = outcome;
            heldDesktopShutdownRequest = request;
            RetainDesktopShutdownRequestFailureUnderGate(request, failure);
        }
        if (failure is not null)
            AppStartupTrace.WriteException("App shutdown: canceled desktop request held", failure);
    }

    // Caller owns shutdownGate; only raw retained failure slots are touched.
    private void RetainDesktopShutdownRequestFailureUnderGate(DesktopShutdownRequest? request, Exception? failure)
    {
        if (failure is null) return;
        if (request is not null) request.Failure ??= failure;
        desktopShutdownRequestFailure ??= failure;
    }

    // Unknown lifetime ingress deliberately has no Window observation. For a
    // real Window event, inspect its lexical original Window only on the UI
    // actor, outside shutdownGate; a replacement cannot inherit its request.
    private bool OwnsDesktopShutdownRequestSource(DesktopShutdownRequest request)
    {
        if (!ReferenceEquals(Current, this) || !ReferenceEquals(ApplicationLifetime, request.Lifetime))
            return false;
        if (request.Origin == DesktopShutdownRequestOrigin.UnknownLifetimeRequest)
            return request.OriginalWindow is null;
        return Dispatcher.UIThread.CheckAccess() && request.OriginalWindow is { } window &&
            ReferenceEquals(request.Lifetime.MainWindow, window) &&
            ReferenceEquals(Current, this) && ReferenceEquals(ApplicationLifetime, request.Lifetime);
    }

    private void RequireIndependentDesktopShutdownObservation()
    {
        if (sharedShutdownExecutingInvocation.Value is { } invocation &&
            invocation.IsActiveFor(Volatile.Read(ref shutdownTask)))
            throw new InvalidOperationException("The shared shutdown body cannot observe its own encompassing Task.");
        RequireIndependentShutdown();
    }

    // The original admission guards are also required before selecting a shared
    // Task for outside-flight observation. No callback runs under shutdownGate.
    private void RequireIndependentShutdown()
    {
        if (rootStartupUiExecutingInvocation.Value is { } invocation &&
            invocation.IsActiveFor(Volatile.Read(ref rootStartupUiReservation)))
            throw new InvalidOperationException("The root startup UI Action cannot join its own encompassing shutdown.");
        Volatile.Read(ref mainView)?.RequireIndependentShutdown();
        Volatile.Read(ref mainViewModel)?.RequireIndependentShutdown();
        Volatile.Read(ref replyWatchReceiveService)?.RequireIndependentShutdown();
        Volatile.Read(ref sentActivationService)?.RequireIndependentShutdown();
        if (Volatile.Read(ref backgroundSyncRuntime) is BackgroundSyncRuntime actualRuntime)
            actualRuntime.RequireIndependentShutdown();
    }

    private bool TryAttachDesktopShutdownRequestObserver(DesktopShutdownRequest request)
    {
        // A disposal callback must not create an observer which joins the body
        // containing that callback. Keep the exact canceled request's held truth.
        if (sharedShutdownExecutingInvocation.Value is { } invocation &&
            invocation.IsActiveFor(Volatile.Read(ref shutdownTask)))
        {
            HoldDesktopShutdownRequest(request, "Shared shutdown callback cannot observe itself", null);
            return false;
        }
        var currentLifetime = ReferenceEquals(Current, this) && ReferenceEquals(ApplicationLifetime, request.Lifetime);
        if (Dispatcher.UIThread.CheckAccess() && !OwnsDesktopShutdownRequestSource(request))
        {
            HoldDesktopShutdownRequest(request, "Original desktop request source changed before observation", null);
            return false;
        }
        TaskCompletionSource<bool> start;
        SharedShutdownAdmission admission;
        lock (shutdownGate)
        {
            if (!currentLifetime || !ReferenceEquals(desktopShutdownRequest, request) ||
                !request.Pending || exitObserved) return false;
            if (request.ObserverAttached) return true;
            if (sharedShutdownAdmission is not { } selected ||
                !ReferenceEquals(selected.Actual, shutdownTask) ||
                selected.Origin is not (ShutdownAdmissionOrigin.OrdinaryDesktopPreflight or
                    ShutdownAdmissionOrigin.ObservedWindowClosing or ShutdownAdmissionOrigin.OriginalNativeRequest) ||
                (selected.Origin == ShutdownAdmissionOrigin.OriginalNativeRequest && selected.PhysicalOwner is null))
                return false;
            // An existing observer/setup is not a permit to retry failed disposal
            // or to attach an unrelated, later request to the original flight.
            if (desktopShutdownRequestObserverStarting || desktopShutdownRequestObserver is not null)
            {
                request.Pending = false;
                request.Outcome = "The original flight already has its retained desktop observer";
                return false;
            }
            if (shutdownDesktopLifetime is not null &&
                !ReferenceEquals(shutdownDesktopLifetime, request.Lifetime)) return false;
            admission = selected;
            desktopShutdownRequestObserverStarting = true; // before async prelude/callbacks
            request.ObserverAttached = true;
            request.Outcome = "Joined the independently admitted original shutdown Task";
            shutdownDesktopLifetime ??= request.Lifetime;
            desktopShutdownResumptionRequest = request;
            resumeDesktopShutdown = true;
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        // The initial await prevents synchronous continuation before the actual
        // full observer Task is retained. This observer is NOT a shared drain input.
        try
        {
            var observer = ObserveDesktopShutdownRequestAsync(start.Task, request, admission);
            lock (shutdownGate)
            {
                desktopShutdownRequestObserver = observer;
                desktopShutdownRequestObserverStarting = false;
            }
            start.TrySetResult(true);
        }
        catch (Exception error)
        {
            // No returned observer means setup remains held; never retry the
            // shared shutdown or silently turn canceled ingress into success.
            HoldDesktopShutdownRequest(request, "Desktop observer setup is unconfirmed", error);
        }
        return true;
    }

    private async Task ObserveDesktopShutdownRequestAsync(Task start,
        DesktopShutdownRequest request, SharedShutdownAdmission admission)
    {
        try
        {
            await start.ConfigureAwait(false);
            var succeeded = await admission.Actual.ConfigureAwait(false);
            var currentLifetime = ReferenceEquals(Current, this) && ReferenceEquals(ApplicationLifetime, request.Lifetime);
            lock (shutdownGate)
            {
                if (!currentLifetime || !ReferenceEquals(desktopShutdownRequest, request) ||
                    !request.Pending || !request.ObserverAttached ||
                    !ReferenceEquals(sharedShutdownAdmission, admission) ||
                    !ReferenceEquals(shutdownTask, admission.Actual)) return;
            }
            // The shared body's own tail has already returned. It either saw
            // resume=true and observed Exit, or its earlier false snapshot missed
            // this request. Reuse the same tail after normal true OR false only.
            await ResumeDesktopShutdownAsync(succeeded).ConfigureAwait(false);
            lock (shutdownGate)
                request.Outcome = exitObserved ? "Desktop Exit observed after original shutdown" :
                    "Original shutdown returned; desktop exit remains unconfirmed";
        }
        catch (Exception original)
        {
            // Preserve the raw original fault. Terminal/faulted is not successful
            // cleanup and does not authorize another disposal or invented exit.
            HoldDesktopShutdownRequest(request, "Original shutdown/desktop observer failed", original);
        }
        finally
        {
            lock (shutdownGate) request.Pending = false;
        }
    }

    private void CompleteDesktopShutdownPreflight(object owner)
    {
        lock (shutdownGate)
        {
            if (ReferenceEquals(journalDesktopClosePreflightOwner, owner))
                journalDesktopClosePreflightOwner = null;
            if (desktopShutdownRequest is { } request &&
                ReferenceEquals(request.PreflightOwner, owner) && !request.ObserverAttached)
            {
                request.Pending = false;
                request.Outcome = "Ordinary preflight ended without admitting this request";
            }
        }
    }

    private void BeginShutdown(IClassicDesktopStyleApplicationLifetime? desktopLifetime, bool resumeDesktop,
        ShutdownAdmissionOrigin origin, object? request)
    {
        // Forced/native closure keeps the original direct admission. Ordinary
        // desktop closure first verifies the exact latest unfinished Journal text.
        if (!resumeDesktop || desktopLifetime is null)
        { _ = GetOrStartSharedShutdown(desktopLifetime, resumeDesktop, origin, request); return; }
        if (!Dispatcher.UIThread.CheckAccess() || journalDesktopClosePreflightStarting ||
            journalDesktopClosePreflight is { IsCompleted: false }) return;
        var preflightOwner = new object();
        DesktopShutdownRequest? preflightRequest = null;
        lock (shutdownGate)
        {
            journalDesktopClosePreflightOwner = preflightOwner;
            if (desktopShutdownRequest is { Pending: true } pending &&
                ReferenceEquals(pending.Lifetime, desktopLifetime) && !pending.ObserverAttached)
            {
                pending.PreflightOwner = preflightOwner;
                preflightRequest = pending;
            }
        }
        journalDesktopClosePreflightStarting = true; // before any editor/notification callback
        try { journalDesktopClosePreflight = RunJournalDesktopClosePreflightAsync(desktopLifetime, preflightOwner, preflightRequest); }
        finally { journalDesktopClosePreflightStarting = false; }
    }

    private async Task RunJournalDesktopClosePreflightAsync(IClassicDesktopStyleApplicationLifetime desktopLifetime,
        object preflightOwner, DesktopShutdownRequest? preflightRequest)
    {
        var editor = Volatile.Read(ref mainViewModel);
        var view = Volatile.Read(ref mainView);
        var startup = Volatile.Read(ref rootStartupUiReservation);
        var admitted = false; Exception? first = null;
        try
        {
            var ordinaryCloseSource = new OrdinaryDesktopCloseSource(editor, view, startup);
            // Never convert a refused preflight into a join of an already cached
            // shutdown. A forced flight that began independently remains its own owner.
            if (Volatile.Read(ref shutdownTask) is not null) return;
            if (preflightRequest is not null && !OwnsDesktopShutdownRequestSource(preflightRequest)) return;
            if (editor is not null && editor.TryCheckSoleMemoryUncertainCloseGuard(out _)) return;
            if (editor is not null && !editor.CanCloseWithoutUnfinishedCredentialInput())
            { editor.ReportUnfinishedCredentialCloseHeld(); return; }
            if (editor is not null && !editor.CanBeginComposerInputOrdinaryDesktopClose())
            { editor.ReportComposerInputOrdinaryDesktopCloseHeld(); return; }
            if (editor is not null && !editor.PrepareMcpHelperDraftOrdinaryDesktopClose()) return;
            if (editor is not null && !await editor.PrepareImapHistoryOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareJournalOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareTaskOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareCalendarOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareShellLayoutOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareSettingsIdentityOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareSettingsSenderOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareNotificationDraftOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareMailReminderDefaultsOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareMailRulesEditorOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareComposerTemplateMetadataOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareAccountSetupOrdinaryDesktopCloseAsync())
            { editor.ReportAccountSetupOrdinaryDesktopCloseHeld(); return; }
            if (editor is not null && !await editor.PrepareUndoSendOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareReplyDeadlineOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PrepareContactMergeOrdinaryDesktopCloseAsync()) return;
            if (editor is not null && !await editor.PreparePrivacyChoicesOrdinaryDesktopCloseAsync()) return;
            // All form writers must finish BEFORE the exclusive coverage pause.
            if (editor is not null && !await editor.PrepareComposerInputOrdinaryDesktopCloseAsync()) return;
            // Final source observation and original form consumes are performed
            // once by the ordinary admission path, after its independence checks.
            var actual = GetOrStartSharedShutdown(desktopLifetime, resumeDesktop: true,
                ShutdownAdmissionOrigin.OrdinaryDesktopPreflight, preflightOwner,
                ordinaryDesktopRequest: preflightRequest, ordinaryCloseSource: ordinaryCloseSource);
            // Independence callouts may have admitted a forced flight. Its
            // cached Task is not this ordinary approval; release this preflight's
            // own reservations while the separately attached observer owns exit.
            lock (shutdownGate)
                admitted = sharedShutdownAdmission is { Origin: ShutdownAdmissionOrigin.OrdinaryDesktopPreflight } selected &&
                    ReferenceEquals(selected.Request, preflightOwner) && ReferenceEquals(selected.Actual, actual);
            if (!admitted) return;
            // GetOrStart may synchronously enter shutdown, whose VM close can
            // already be awaiting this producer. Release the exact coverage
            // pause BEFORE awaiting that same genuinely admitted flight.
            if (editor is not null)
                try { await editor.ReleaseComposerInputOrdinaryDesktopCloseAsync(shutdown: true); }
                catch (Exception error) { first ??= error; }
            await actual;
        }
        catch (Exception error) { first ??= error; }
        finally
        {
            // Settle only this run's request before release/reporting callouts.
            // Independent admission already attached its same-flight observer.
            CompleteDesktopShutdownPreflight(preflightOwner);
            if (!admitted && editor is not null && Dispatcher.UIThread.CheckAccess())
            {
                // A refused/cached-other/forced flight cannot inherit ordinary
                // coverage approval. It still releases and joins this exact
                // preflight's original pause/full action before forgetting it.
                try { await editor.ReleaseComposerInputOrdinaryDesktopCloseAsync(shutdown: Volatile.Read(ref shutdownTask) is not null); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseMcpHelperDraftOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseImapHistoryOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseJournalOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseTaskOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseCalendarOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseShellLayoutOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseSettingsIdentityOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseSettingsSenderOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseNotificationDraftOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseMailReminderDefaultsOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseMailRulesEditorOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseComposerTemplateMetadataOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseAccountSetupOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseUndoSendOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseReplyDeadlineOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleaseContactMergeOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
                try { editor.ReleasePrivacyChoicesOrdinaryDesktopClose(); }
                catch (Exception error)
                { first = first is null ? error : ReferenceEquals(first, error) ? first : new AggregateException(first, error); }
            }
            if (first is not null)
            {
                journalDesktopClosePreflightFailure = first;
                AppStartupTrace.Write($"App ordinary Journal close preflight failed: {first}");
            }
        }
    }

    private bool TryConsumeOrdinaryDesktopClose(
        OrdinaryDesktopCloseSource original, IClassicDesktopStyleApplicationLifetime desktopLifetime)
    {
        // Recheck these exact aliases after the last request MainWindow getter.
        // After success the original admission path has no intervening
        // request-source getter or await before its shutdown gate.
        if (!Dispatcher.UIThread.CheckAccess() || !ReferenceEquals(Current, this) ||
            !ReferenceEquals(ApplicationLifetime, desktopLifetime) ||
            !ReferenceEquals(original.Editor, Volatile.Read(ref mainViewModel)) ||
            !ReferenceEquals(original.View, Volatile.Read(ref mainView)) ||
            !ReferenceEquals(original.Startup, Volatile.Read(ref rootStartupUiReservation))) return false;
        var editor = original.Editor;
        if (editor is not null && !editor.TryConsumeImapHistoryOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeJournalOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeTaskOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeCalendarOrdinaryDesktopClose())
        { editor.ReportCalendarOrdinaryDesktopCloseHeld(); return false; }
        if (editor is not null && !editor.TryConsumeShellLayoutOrdinaryDesktopClose())
        { editor.ReportShellLayoutOrdinaryDesktopCloseHeld(); return false; }
        if (editor is not null && !editor.TryConsumeSettingsIdentityOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeSettingsSenderOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeNotificationDraftOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeMailReminderDefaultsOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeMailRulesEditorOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeComposerTemplateMetadataOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeAccountSetupOrdinaryDesktopClose())
        { editor.ReportAccountSetupOrdinaryDesktopCloseHeld(); return false; }
        if (editor is not null && !editor.TryConsumeUndoSendOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeReplyDeadlineOrdinaryDesktopClose()) return false;
        if (editor is not null && !editor.TryConsumeContactMergeOrdinaryDesktopClose()) return false;
        // The final credential check is callback-free. A refusal may report
        // the hold, but returns without admitting or caching shutdown.
        if (editor is not null && !editor.CanCloseWithoutUnfinishedCredentialInput())
        { editor.ReportUnfinishedCredentialCloseHeld(); return false; }
        if (editor is not null && !editor.TryConsumeMcpHelperDraftOrdinaryDesktopClose())
        {
            editor.ReportMcpHelperDraftOrdinaryDesktopCloseHeld();
            return false;
        }
        if (editor is not null && !editor.TryConsumePrivacyChoicesOrdinaryDesktopClose())
        {
            editor.ReportPrivacyChoicesOrdinaryDesktopCloseHeld();
            return false;
        }
        // LAST: every callback-bearing form consumer has returned. Coverage
        // must still name the exact raw input and live exclusive pause, not
        // merely an earlier editor epoch or once-returned read receipt.
        if (editor is not null && !editor.TryConsumeComposerInputOrdinaryDesktopClose())
        {
            editor.ReportComposerInputOrdinaryDesktopCloseHeld();
            return false;
        }
        return true;
    }

    // Native termination callbacks return void. This task observes Tapal's
    // controlled shutdown while the process lives; it cannot make the OS wait.
    public static Task<bool> RequestNativePlatformShutdownAsync(IPlatformServices expectedOwner) =>
        expectedOwner is not null && Current is App app &&
        ReferenceEquals(Volatile.Read(ref app.shutdownPlatformOwner), expectedOwner)
            ? app.GetOrStartSharedShutdown(null, resumeDesktop: false,
                ShutdownAdmissionOrigin.OriginalNativeRequest, expectedOwner, expectedOwner)
            : Task.FromResult(false);

    private Task<bool> GetOrStartSharedShutdown(
        IClassicDesktopStyleApplicationLifetime? desktopLifetime, bool resumeDesktop,
        ShutdownAdmissionOrigin origin, object? request, IPlatformServices? expectedNativeOwner = null,
        DesktopShutdownRequest? ordinaryDesktopRequest = null,
        OrdinaryDesktopCloseSource? ordinaryCloseSource = null)
    {
        // Refuse a producer/receipt/native callback before changing the cached
        // root flight or desktop flags. This root joins these exact owners.
        if (origin == ShutdownAdmissionOrigin.OriginalNativeRequest &&
            sharedShutdownExecutingInvocation.Value is { } invocation &&
            invocation.IsActiveFor(Volatile.Read(ref shutdownTask)))
            throw new InvalidOperationException("A native callback cannot join its own encompassing shutdown.");
        RequireIndependentShutdown();
        var ordinaryRequestCurrent = ordinaryDesktopRequest is null ||
            OwnsDesktopShutdownRequestSource(ordinaryDesktopRequest);
        var currentApp = ReferenceEquals(Current, this);
        var currentDesktop = desktopLifetime is null || ReferenceEquals(ApplicationLifetime, desktopLifetime);
        if (origin == ShutdownAdmissionOrigin.OrdinaryDesktopPreflight)
        {
            if (!currentApp || !currentDesktop || !ordinaryRequestCurrent) return Task.FromResult(false);
            // Preserve a separately admitted flight's actual identity. The caller
            // still verifies the original admission before ordinary approval.
            if (Volatile.Read(ref shutdownTask) is { } independentlyAdmitted) return independentlyAdmitted;
            if (ordinaryCloseSource is null || desktopLifetime is null ||
                !TryConsumeOrdinaryDesktopClose(ordinaryCloseSource, desktopLifetime)) return Task.FromResult(false);
        }
        TaskCompletionSource<bool>? starter = null;
        Task<bool> actual;
        lock (shutdownGate)
        {
            // Recheck AFTER independence callouts, immediately before admission;
            // the outer native identity check alone cannot select a changed owner.
            if (origin == ShutdownAdmissionOrigin.OriginalNativeRequest &&
                (!currentApp || expectedNativeOwner is null ||
                 !ReferenceEquals(Volatile.Read(ref shutdownPlatformOwner), expectedNativeOwner)))
                return Task.FromResult(false);
            if (origin == ShutdownAdmissionOrigin.OrdinaryDesktopPreflight &&
                (!currentApp || !currentDesktop || !ordinaryRequestCurrent)) return Task.FromResult(false);
            // An independently won flight cannot turn this ordinary preflight
            // into approval or change its desktop-resumption flags.
            if (origin == ShutdownAdmissionOrigin.OrdinaryDesktopPreflight && shutdownTask is not null)
                return shutdownTask;
            resumeDesktopShutdown |= resumeDesktop;
            shutdownDesktopLifetime ??= desktopLifetime;
            if (shutdownTask is null)
            {
                // Reserve before ALL closure/cancellation callbacks. Monitor
                // reentrancy cannot start another provider-disposal flight.
                starter = new(TaskCreationOptions.RunContinuationsAsynchronously);
                shutdownTask = starter.Task;
                sharedShutdownAdmission = new(starter.Task, origin,
                    expectedNativeOwner ?? Volatile.Read(ref shutdownPlatformOwner), request);
            }
            actual = shutdownTask;
        }
        // Only actual independent admission can adopt a pending canceled desktop request,
        // including native admission during an awaited ordinary preflight.
        DesktopShutdownRequest? pending;
        lock (shutdownGate) pending = desktopShutdownRequest;
        if (starter is not null && pending is not null) TryAttachDesktopShutdownRequestObserver(pending);
        // No domain/native/observable callback or async body runs under gate.
        // Admission closes before any selector/Main/cancel shutdown callback.
        _ = rootStartupUiAdmission.CloseAdmission();
        if (starter is not null)
        {
            SignalPlatformSecretStoreShutdown();
            _ = RunSharedShutdownFlightAsync(starter);
        }
        return actual;
    }

    private void SignalPlatformSecretStoreShutdown()
    {
        try
        {
            if (Volatile.Read(ref shutdownPlatformOwner)?.SecretStore is MacOSKeychainSecretStore ownerMac)
            {
                ownerMac.BeginShutdown();
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        try
        {
            if (services is { } provider && provider.GetService<ISecretStore>() is MacOSKeychainSecretStore serviceMac)
            {
                serviceMac.BeginShutdown();
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void CancelPendingStartupKeychainWait()
    {
        try
        {
            if (Volatile.Read(ref shutdownPlatformOwner)?.SecretStore is MacOSKeychainSecretStore ownerMac)
            {
                ownerMac.CancelPendingKeychainWait();
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }

        try
        {
            if (services is { } provider && provider.GetService<ISecretStore>() is MacOSKeychainSecretStore serviceMac)
            {
                serviceMac.CancelPendingKeychainWait();
            }
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private async Task RunSharedShutdownFlightAsync(TaskCompletionSource<bool> completion)
    {
        var prior = sharedShutdownExecutingInvocation.Value;
        var invocation = new InvocationMarker<Task<bool>>(completion.Task);
        sharedShutdownExecutingInvocation.Value = invocation;
        try { await RunSharedShutdownBodyAsync(completion).ConfigureAwait(false); }
        finally
        {
            invocation.End();
            sharedShutdownExecutingInvocation.Value = prior;
        }
    }

    private async Task RunSharedShutdownBodyAsync(TaskCompletionSource<bool> completion)
    {
        Exception? firstError = null;
        Task clients = Task.CompletedTask;
        // The pre-service selector can still be completing a provider handoff.
        // Revoke on UI, join every admitted actual producer/presentation, then
        // retire its untransferred platform before capturing any Main owner.
        try
        {
            void PreventProfileAdmissions()
            {
                try { profileStartupView?.PreventNewAdmissions(); } catch (Exception error) { firstError ??= error; }
                try { profileStartup?.PreventNewAdmissions(); } catch (Exception error) { firstError ??= error; }
            }
            if (Dispatcher.UIThread.CheckAccess()) PreventProfileAdmissions();
            else await Dispatcher.UIThread.InvokeAsync(PreventProfileAdmissions,
                DispatcherPriority.Background).GetTask().ConfigureAwait(false);
        }
        catch (Exception error) { firstError ??= error; }
        if (profileStartupView is { } startupView)
            try { await startupView.JoinPresentationAsync().ConfigureAwait(false); } catch (Exception error) { firstError ??= error; }
        if (profileStartup is { } startup)
        {
            try { await startup.JoinAdmittedAsync().ConfigureAwait(false); } catch (Exception error) { firstError ??= error; }
            try { await startup.DisposeAsync().ConfigureAwait(false); } catch (Exception error) { firstError ??= error; }
        }
        await rootStartupUiAdmission.CloseAdmission().ConfigureAwait(false);
        Task? startupObserver;
        lock (shutdownGate) startupObserver = rootStartupUiOutcomeObserver;
        if (startupObserver is not null)
            try { await startupObserver.ConfigureAwait(false); } catch (Exception error) { firstError ??= error; }
        lock (shutdownGate)
        {
            firstError ??= rootStartupUiFirstFailure;
            // Closed actual receipt and outcome observer are now terminal.
            rootStartupUiCapturedBody = null;
            rootStartupUiReservation = null;
            rootStartupUiActual = null;
            rootStartupUiOutcomeObserver = null;
        }
        // Capture exact late aliases now; logical closure must wait for the
        // worker and its accepted UI receipts, including health and layout writes.
        var profileMutationClose = CaptureProfileMutationClose(ref firstError);
        var sourceClose = CaptureSourceStoreClose(ref firstError);
        var providerClose = CaptureClaimedProviderClose(ref firstError);
        try
        {
            var owner = Volatile.Read(ref mainViewModel);
            if (owner is not null)
            {
                try { clients = owner.CloseMcpClientOwnership(); }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    firstError ??= error;
                    clients = owner.CaptureFaultedMcpCloseJoin(error);
                }
            }
            void PreventAdmissionsOnUi()
            {
                // A failure cannot skip the other independent closure. The
                // later actual joins still decide whether physical release is safe.
                try { mainView?.PreventBackgroundSyncRestart(); }
                catch (Exception error) { firstError ??= error; }
                try { mainViewModel?.PreventStartupWorkRestart(); }
                catch (Exception error) { firstError ??= error; }
            }
            try
            {
                if (Dispatcher.UIThread.CheckAccess()) PreventAdmissionsOnUi();
                else await Dispatcher.UIThread.InvokeAsync(PreventAdmissionsOnUi,
                    DispatcherPriority.Background).GetTask().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                firstError ??= error;
                // Unobserved UI admission supplies no startup/worker quiescence
                // witness. Join captured helper work and retain all dependencies.
                try { await clients.ConfigureAwait(false); }
                catch (Exception fault) { firstError ??= fault; }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
            var succeeded = await ShutdownServicesAsync(firstError, profileMutationClose, sourceClose, providerClose);
            completion.TrySetResult(succeeded);
        }
        catch (Exception error)
        {
            // Capture body A before awaited cleanup B. This also covers a failure
            // before ShutdownServicesAsync was reached; no captured close detaches.
            firstError ??= error;
            var originalFailure = firstError;
            firstError = await JoinProfileMutationCloseAsync(profileMutationClose, firstError).ConfigureAwait(false);
            firstError = await JoinSourceStoreCloseAsync(sourceClose, firstError).ConfigureAwait(false);
            firstError = await JoinClaimedProviderCloseAsync(providerClose, firstError).ConfigureAwait(false);
            var actualFailure = shutdownFailure ??= originalFailure;
            AppStartupTrace.WriteException("App shutdown: shared shutdown flight failed; release unconfirmed", actualFailure);
            completion.TrySetException(actualFailure);
            _ = completion.Task.Exception;
        }
    }

    private async Task<bool> ShutdownServicesAsync(Exception? initialFailure,
        ProfileMutationLifetimeCapture? profileMutationClose, SourceStoreLifetimeCapture? sourceClose,
        ClaimedProviderLifetimeCapture? providerClose)
    {
        var succeeded = false;
        Exception? shutdownError = initialFailure;
        using var drainDeadline = new CancellationTokenSource(ShutdownDrainTimeout);
        try
        {
            if (services is { } provider)
            {
                if (profileMutationClose is not null && !ReferenceEquals(profileMutationClose.Provider, provider))
                    throw new InvalidOperationException("The shutdown profile owner belongs to another provider.");
                if (sourceClose is not null && !ReferenceEquals(sourceClose.Provider, provider))
                    throw new InvalidOperationException("The shutdown source owner belongs to another provider.");
                if (providerClose is not null && !ReferenceEquals(providerClose.Provider,provider))
                    throw new InvalidOperationException("The shutdown completion owner belongs to another provider.");
                // The canceled window remains attached. Its first-frame and
                // queued deferred tasks must finish before DI teardown.
                if (mainView is not null)
                    await mainView.DrainStartupCompletionAsync(drainDeadline.Token);
                if (mainViewModel is not null)
                {
                    // None preserves the complete underlying Task.WhenAll.
                    // The deadline limits only this App wait; an abandoned
                    // wait must retain dependencies and skip physical release.
                    var actualStartupDrain = mainViewModel.DrainStartupWorkAsync(CancellationToken.None);
                    _ = actualStartupDrain.ContinueWith(task =>
                    {
                        if (task.IsFaulted) _ = task.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    try { await actualStartupDrain.WaitAsync(drainDeadline.Token); }
                    catch (Exception error) when (!drainDeadline.IsCancellationRequested)
                    {
                        // The actual join has completed: its fault cannot skip
                        // the remaining independent cleanup opportunities.
                        shutdownError ??= error;
                    }
                }
                // Visual-tree detachment starts a stop but cannot be the app's
                // shutdown barrier. Join its worker before disposing its DI
                // dependencies, then drain admitted helper requests.
                if (backgroundSyncRuntime is not null)
                    await backgroundSyncRuntime.QuiesceAsync(drainDeadline.Token);
                if (mainView is not null)
                {
                    mainView.CloseBackgroundResultAdmission();
                    var refreshFailures = await mainView.DrainBackgroundSyncRefreshesAsync(drainDeadline.Token);
                    if (refreshFailures.Count > 0)
                    {
                        shutdownError ??= refreshFailures[0];
                        AppStartupTrace.Write($"App shutdown: {refreshFailures.Count} completed background refresh callback(s) failed.");
                    }
                }
                // Join the real VM producer/publication and physical cleanup
                // before DI can release registry, installer, or platform
                // dependencies. Repeat DI disposal observes the same retained
                // physical cleanup task/fault; no retry turns failure into success.
                if (mainViewModel is not null)
                {
                    try { await mainViewModel.DisposeAsync(); }
                    catch (Exception error) { shutdownError ??= error; }
                }
                var helperMetDeadline = true;
                if (mainViewModel is not null)
                {
                    var helperDisposal = provider.GetRequiredService<HelperAccessCoordinator>()
                        .DisposeAsync().AsTask();
                    try
                    {
                        await helperDisposal.WaitAsync(drainDeadline.Token);
                    }
                    catch (OperationCanceledException) when (drainDeadline.IsCancellationRequested)
                    {
                        helperMetDeadline = false;
                        AppStartupTrace.Write("App shutdown: helper drain exceeded the deadline; applying bounded post-deadline disposal grace.");
                        try { await helperDisposal.WaitAsync(PostDeadlineDisposalGrace); }
                        catch (TimeoutException timeout) { shutdownError ??= timeout; }
                        catch (Exception error) { shutdownError ??= error; }
                    }
                    catch (Exception error) { shutdownError ??= error; }
                }
                if (replyWatchReceiveService is { } replyReceiver)
                {
                    // This cached full close joins every admitted exact original
                    // consumer before profile/source/provider closure. A timed
                    // wait retains the receiver and all dependency aliases.
                    var actualReplyClose = replyReceiver.CloseAsync();
                    try { await actualReplyClose.WaitAsync(drainDeadline.Token); }
                    catch (Exception error) when (!drainDeadline.IsCancellationRequested)
                    {
                        // The cached close reports retained errors only after
                        // its actual admission drain returned. Preserve the first
                        // error and still attempt independent typed owner closes;
                        // those owners decide actual physical retirement. A
                        // timed/unknown wait cannot reach this continuation.
                        shutdownError ??= error;
                    }
                }
                if (sentActivationService is { } sentReceiver)
                {
                    // Background Quiesce has joined the actual worker first.
                    // Keep this cached close before document/SQL owners retire.
                    var actualSentClose = sentReceiver.CloseAsync();
                    try { await actualSentClose.WaitAsync(drainDeadline.Token); }
                    catch (Exception error) when (!drainDeadline.IsCancellationRequested)
                    { shutdownError ??= error; }
                }
                shutdownError = await CloseComposerRecoveryAttachmentsAfterUiDrainAsync(
                    profileMutationClose, shutdownError).ConfigureAwait(false);
                // Every accepted worker/UI producer has now joined. Only here
                // may logical storage/provider admission close. A deadline/fault
                // path before this point keeps CapturedNotStarted owners alive.
                StartCapturedProfileMutationClose(profileMutationClose, ref shutdownError);
                StartCapturedSourceStoreClose(sourceClose, ref shutdownError);
                StartCapturedClaimedProviderClose(providerClose, ref shutdownError);
                // Join all independently started actual closes before DI release.
                shutdownError = await JoinProfileMutationCloseAsync(profileMutationClose, shutdownError).ConfigureAwait(false);
                shutdownError = await JoinSourceStoreCloseAsync(sourceClose, shutdownError).ConfigureAwait(false);
                shutdownError = await JoinClaimedProviderCloseAsync(providerClose, shutdownError).ConfigureAwait(false);
                // Failed but fully settled cleanup may not release the provider
                // or turn a repeated disposal into success. Preserve its first
                // fault after every safe independent attempt has been joined.
                if (shutdownError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(shutdownError).Throw();
                // WaitAsync only bounds the caller's wait; it does not cancel
                // ServiceProvider.DisposeAsync. Once disposal starts, this
                // shutdown task must continue owning the provider until the
                // underlying disposal has actually finished. In particular, a
                // timed-out desktop close must not acknowledge completion while
                // its services are still being torn down in the background.
                var providerDisposal = provider.DisposeAsync().AsTask();
                var disposalMetDeadline = true;
                try
                {
                    await providerDisposal.WaitAsync(drainDeadline.Token);
                }
                catch (OperationCanceledException) when (drainDeadline.IsCancellationRequested)
                {
                    disposalMetDeadline = false;
                    AppStartupTrace.Write("App shutdown: service disposal exceeded the drain deadline; applying bounded post-deadline disposal grace.");
                    try { await providerDisposal.WaitAsync(PostDeadlineDisposalGrace); }
                    catch (TimeoutException timeout) { shutdownError ??= timeout; }
                    catch (Exception error) { shutdownError ??= error; }
                }
                services = null;
                backgroundSyncRuntime = null;
                replyWatchReceiveService = null;
                sentActivationService = null;
                mainView = null;
                mainViewModel = null;
                succeeded = helperMetDeadline && disposalMetDeadline && !drainDeadline.IsCancellationRequested;
            }
            else
            {
                if (shutdownError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(shutdownError).Throw();
                succeeded = true;
            }
        }
        catch (OperationCanceledException exception) when (drainDeadline.IsCancellationRequested)
        {
            shutdownFailure ??= shutdownError ?? exception;
            AppStartupTrace.WriteException("App shutdown: drain deadline expired; exit will report failure", shutdownFailure);
        }
        catch (Exception exception)
        {
            shutdownFailure ??= shutdownError ?? exception;
            AppStartupTrace.WriteException("App shutdown: worker drain, helper drain, or service disposal failed", shutdownFailure);
        }

        finally
        {
            // Join only closes actually started after the worker/UI boundary.
            // Capturing an alias is not permission to close it from this finally;
            // a timed-out/unknown worker still owns these dependencies.
            var joinedFailure = await JoinProfileMutationCloseAsync(profileMutationClose,
                shutdownError ?? shutdownFailure).ConfigureAwait(false);
            joinedFailure = await JoinSourceStoreCloseAsync(sourceClose, joinedFailure).ConfigureAwait(false);
            joinedFailure = await JoinClaimedProviderCloseAsync(providerClose,joinedFailure).ConfigureAwait(false);
            if (joinedFailure is not null)
            {
                shutdownError ??= joinedFailure;
                shutdownFailure ??= joinedFailure;
                succeeded = false;
            }
        }

        return await ResumeDesktopShutdownAsync(succeeded).ConfigureAwait(false);
    }

    private async Task<bool> ResumeDesktopShutdownAsync(bool succeeded)
    {
        TaskCompletionSource<bool>? exitAcknowledged = null;
        IClassicDesktopStyleApplicationLifetime? desktopLifetime;
        DesktopShutdownRequest? request;
        lock (shutdownGate)
        {
            desktopLifetime = shutdownDesktopLifetime;
            request = desktopShutdownResumptionRequest;
            if (resumeDesktopShutdown && !exitObserved && desktopLifetime is not null)
            {
                resumeDesktopShutdown = false;
                exitAcknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                desktopExitAcknowledged = exitAcknowledged;
            }
        }
        if (exitAcknowledged is not null)
        {
            // Do not report a completed shutdown merely because Post accepted
            // a callback. Both Shutdown's return and Exit must be observed.
            var shutdownAttempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestHeld = false;
            // This SAME posted callback may validate and claim source admission.
            // A failed/timed/unconfirmed return closes it instead. Late entry can
            // never turn the default/terminal Task state into permission to exit.
            // 0 = pending validation, 1 = actual current source, 2 = closed unknown.
            var resumeSourceAdmission = 0;
            try
            {
                try
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (exitObserved)
                        {
                            shutdownAttempt.TrySetResult(true);
                            return;
                        }
                        if (request is not null && Volatile.Read(ref resumeSourceAdmission) == 2)
                        {
                            shutdownAttempt.TrySetResult(false);
                            return;
                        }
                        if (request is not null)
                        {
                            lock (shutdownGate) request.ResumeSourceCheckEntered = true;
                            bool sourceCurrent;
                            try { sourceCurrent = OwnsDesktopShutdownRequestSource(request); }
                            catch (Exception original)
                            {
                                requestHeld = true;
                                HoldDesktopShutdownRequest(request, "Desktop exit source check failed", original);
                                shutdownAttempt.TrySetResult(false);
                                return;
                            }
                            lock (shutdownGate) request.ResumeSourceCheckCurrent = sourceCurrent;
                            if (!sourceCurrent)
                            {
                                requestHeld = true;
                                HoldDesktopShutdownRequest(request, "Original desktop request source changed before exit", null);
                                shutdownAttempt.TrySetResult(false);
                                return;
                            }
                            if (Interlocked.CompareExchange(ref resumeSourceAdmission, 1, 0) != 0)
                            {
                                requestHeld = true;
                                HoldDesktopShutdownRequest(request, "Desktop source admission closed before the late callback", null);
                                shutdownAttempt.TrySetResult(false);
                                return;
                            }
                        }
                        allowDesktopShutdown = true;
                        try
                        {
                            desktopLifetime!.Shutdown(succeeded ? 0 : 1);
                            shutdownAttempt.TrySetResult(true);
                        }
                        catch (Exception exception)
                        {
                            allowDesktopShutdown = false;
                            lock (shutdownGate) RetainDesktopShutdownRequestFailureUnderGate(request, exception);
                            AppStartupTrace.WriteException("App shutdown: desktop exit could not resume", exception);
                            shutdownAttempt.TrySetResult(false);
                        }
                    });
                }
                catch (Exception exception)
                {
                    lock (shutdownGate) RetainDesktopShutdownRequestFailureUnderGate(request, exception);
                    AppStartupTrace.WriteException("App shutdown: dispatcher could not resume desktop exit", exception);
                    shutdownAttempt.TrySetResult(false);
                }

                var resumed = false;
                try
                {
                    resumed = await shutdownAttempt.Task.WaitAsync(DesktopExitTimeoutValue) &&
                        await exitAcknowledged.Task.WaitAsync(DesktopExitTimeoutValue);
                }
                catch (TimeoutException exception)
                {
                    lock (shutdownGate) RetainDesktopShutdownRequestFailureUnderGate(request, exception);
                    AppStartupTrace.WriteException("App shutdown: desktop exit was not acknowledged", exception);
                }
                if (requestHeld) return false;
                if (!resumed && request is not null &&
                    Interlocked.CompareExchange(ref resumeSourceAdmission, 2, 0) != 1)
                {
                    // No actual current source was observed. Cancel the still
                    // queued/late admission and retain its original error or
                    // unknown outcome; it cannot terminate a replacement App.
                    requestHeld = true;
                    HoldDesktopShutdownRequest(request, "Desktop exit source validation remains unconfirmed", null);
                    return false;
                }
                if (!resumed)
                {
                    // A canceled close cannot leave a live window using disposed
                    // services. The user already requested exit; terminate with an
                    // explicit failure code when the desktop lifetime cannot finish.
                    ForcedProcessExitHandler(1);
                    return false;
                }
            }
            finally
            {
                // Even a throwing diagnostic after possible queue insertion must
                // close an unconfirmed callback before this full helper returns.
                if (request is not null)
                    Interlocked.CompareExchange(ref resumeSourceAdmission, 2, 0);
            }
        }
        return succeeded;
    }

    private static Window CreateDesktopWindow(Control mainView)
    {
        var window = new Window
        {
            Title = "Tapal",
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = mainView,
        };
        InnvtWindowChrome.SetEnableUnifiedChrome(window, true);
        InnvtWindowChrome.ApplyDesktopWindowDefaults(
            window,
            defaultWidth: 1440d,
            defaultHeight: 900d,
            minWidth: InnvtWindowChrome.DefaultTilingSafeMinWidth,
            minHeight: InnvtWindowChrome.DefaultTilingSafeMinHeight,
            allowTransparency: true);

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
            AppStartupTrace.Write("MainWindow: ignored invalid smoke window size.");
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
            if (profileStartup is not null && desktop.MainWindow is { } existingWindow)
            {
                InnvtWindowChrome.ApplyForMaterial(existingWindow, isSolid: true);
                existingWindow.Title = "Tapal Startup Error"; existingWindow.Content = new ScrollViewer { Content = message };
                return;
            }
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

}
