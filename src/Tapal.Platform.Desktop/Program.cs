using Avalonia;
using System;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Threading;
using Tapal.App.Composition;
using Tapal.App.Diagnostics;
using Tapal.Bootstrap;
using Tapal.Core.Domain;
using Innvt.Framework.Avalonia.Desktop;
using Innvt.Framework.Platform.Desktop.Presentation;
using TapalApplication = global::Tapal.App.App;

namespace Tapal.Platform.Desktop;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static int Main(string[] args)
    {
        var mcpStdioRequested = false;
        try
        {
            mcpStdioRequested = args.Any(arg => string.Equals(arg, "--mcp-stdio", StringComparison.Ordinal));
            var applicationExtent = CaptureDesktopApplicationExtent(args);
            if (mcpStdioRequested && applicationExtent.IsMailReceivePreview)
                throw new InvalidOperationException("Helpers are unavailable in the receive and local-work preview.");
            if (!TryCaptureDesktopLaunchRoot(out var launchRootDirectory)) return 1;
            if (applicationExtent.IsTaskJournalPreview)
            {
                if (launchRootDirectory is null)
                {
                    Console.Error.WriteLine("The synthetic Task/Journal preview requires an explicit existing isolated TAPAL_HOME.");
                    return 1;
                }
                global::Tapal.Platform.LocalDevelopmentPlatformServices.RequireExistingIsolatedRootDirectory(launchRootDirectory);
            }
            var explicitProfileSelectionRequested = args.Any(arg =>
                string.Equals(arg, "--select-profile", StringComparison.Ordinal));
            TapalApplication.ExplicitProfileSelectorRequested = explicitProfileSelectionRequested;
            var profileRequest = RuleProfileStartupRequest.Parse(args);
            if (launchRootDirectory is not null && profileRequest is not null)
            {
                Console.Error.WriteLine("Explicit production profiles cannot use TAPAL_HOME. Use a Release desktop launch without TAPAL_HOME to create or select an installed profile.");
                return 1;
            }
            DesktopSqliteProvider.Configure();
            if (mcpStdioRequested && profileRequest?.CreateNew == true)
                throw new ArgumentException("Create a new profile from an explicit desktop launch before selecting it for MCP.");
            var selectedProfile = profileRequest is null ? null :
                RuleProfileStartup.PrepareAsync(profileRequest, CancellationToken.None).GetAwaiter().GetResult();
            // Pre-composition creation/native/SQL/file producers and all cleanup
            // are joined before Main/services start. No live-provider swap.
            ConfigureDesktopLaunchFactories(launchRootDirectory, applicationExtent, selectedProfile, mcpStdioRequested);
            if (profileRequest?.CreateNew == true)
                Console.Error.WriteLine("Created and selected a distinct Tapal profile. To select it on a later launch, use --profile " + selectedProfile!.Binding.ProfileFingerprint + ". Existing mailbox data was preserved.");

            if (mcpStdioRequested)
            {
                return RunMcpStdioAsync(launchRootDirectory, selectedProfile).GetAwaiter().GetResult();
            }

            AppStartupTrace.Initialize(launchRootDirectory);
            AppStartupTrace.Write("Program.Main: starting desktop lifetime.");
            if (string.Equals(Environment.GetEnvironmentVariable("TAPAL_ENABLE_MANAGED_RENDER_TIMER"), "1", StringComparison.Ordinal))
            {
                ConfigureMacOSManagedRenderTimerFallback();
            }
            else
            {
                AppStartupTrace.Write("Render timer fallback: disabled.");
            }

            return BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            var surface = mcpStdioRequested ? "MCP stdio" : "desktop";
            AppStartupTrace.WriteException($"Program.Main: {surface} lifetime failed", exception);
            Console.Error.WriteLine($"Tapal {surface} startup failed ({exception.GetType().Name}). Check the local app setup and retry.");
            return 1;
        }
    }

    private static TapalApplicationExtent CaptureDesktopApplicationExtent(string[] args)
    {
        var requestedPreview = args.Any(arg => string.Equals(arg, "--mail-receive-preview", StringComparison.Ordinal));
        var requestedTaskJournal = args.Any(arg => string.Equals(arg, "--task-journal-preview", StringComparison.Ordinal));
        if (requestedPreview && requestedTaskJournal || args.Any(arg =>
            arg.StartsWith("--task-journal-preview", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(arg, "--task-journal-preview", StringComparison.Ordinal)))
            throw new ArgumentException("Conflicting or unsupported Task/Journal preview selection.");
        var path = Path.Combine(AppContext.BaseDirectory, "tapal-application-extent.txt");
        byte[] actual;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The packaged application selection must be a regular file.");
            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (reader.Length is < 1 or > 32) throw new InvalidDataException("Unsupported packaged application selection.");
            actual = new byte[(int)reader.Length];
            reader.ReadExactly(actual);
            if (reader.ReadByte() != -1) throw new InvalidDataException("The packaged application selection changed.");
        }
        catch (FileNotFoundException)
        {
            // Existing unstamped development/Full installations keep their
            // ordinary behavior. A verified preview package requires its stamp.
            if (requestedTaskJournal)
                throw new InvalidDataException("The Task/Journal preview requires its matching package selection.");
            return requestedPreview ? TapalApplicationExtent.MailReceivePreview : TapalApplicationExtent.Full;
        }
        if (actual.AsSpan().SequenceEqual("task-journal-preview\n"u8))
        {
            if (requestedPreview) throw new InvalidDataException("The package and preview selection conflict.");
            return TapalApplicationExtent.TaskJournalPreview;
        }
        if (requestedTaskJournal)
            throw new InvalidDataException("The Task/Journal preview requires its matching package selection.");
        if (actual.AsSpan().SequenceEqual("mail-receive-preview\n"u8))
            return TapalApplicationExtent.MailReceivePreview;
        if (actual.AsSpan().SequenceEqual("full\n"u8))
            return requestedPreview ? TapalApplicationExtent.MailReceivePreview : TapalApplicationExtent.Full;
        throw new InvalidDataException("Unsupported packaged application selection.");
    }

    internal static void ConfigureDesktopLaunchFactories(
        string? launchRootDirectory,
        TapalApplicationExtent applicationExtent,
        Tapal.Data.Store.RuleDesktopProfileSelection? selectedProfile,
        bool mcpStdioRequested)
    {
        TapalApplication.ServiceProviderFactory = rootDirectory =>
        {
            rootDirectory = RequireCapturedDesktopLaunchRoot(rootDirectory, launchRootDirectory);
            return selectedProfile is null
                ? BuildUiServices(rootDirectory, applicationExtent)
                : throw new InvalidOperationException(rootDirectory is null
                    ? "Selected profiles require the owned asynchronous startup route."
                    : "Selected production profiles cannot use a development home.");
        };
        TapalApplication.ProfileStartupFactory = !mcpStdioRequested &&
            (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
            ? rootDirectory =>
            {
                rootDirectory = RequireCapturedDesktopLaunchRoot(rootDirectory, launchRootDirectory);
                if (rootDirectory is not null)
                {
                    if (selectedProfile is not null)
                        throw new InvalidOperationException("Selected production profiles cannot use a development home.");
                    return null;
                }
                var actualPlatform = CreateUiPlatform();
                try { return new ExplicitProfileStartupSession(actualPlatform, actualPlatform.Paths.DataDirectory,
                    creator => new global::Tapal.Platform.DesktopRuleContinuityNativeBacking(creator), selectedProfile, applicationExtent); }
                catch (Exception original)
                {
                    try { actualPlatform.Dispose(); } catch { /* Retain the original constructor failure. */ }
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw(); throw;
                }
            } : null;
    }

    internal static bool TryCaptureDesktopLaunchRoot(out string? rootDirectory)
    {
        rootDirectory = Environment.GetEnvironmentVariable("TAPAL_HOME");
#if DEBUG
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            Console.Error.WriteLine("Tapal Debug startup requires TAPAL_HOME. Set an explicit isolated absolute development directory; the default installed profile will not be opened.");
            return false;
        }
#endif
        if (rootDirectory is not null &&
            (string.IsNullOrWhiteSpace(rootDirectory) || !System.IO.Path.IsPathFullyQualified(rootDirectory)))
        {
            Console.Error.WriteLine("TAPAL_HOME must be a nonblank absolute development directory. Tapal will not substitute the installed profile.");
            return false;
        }
        if (rootDirectory is not null)
        {
            try { global::Tapal.Platform.LocalDevelopmentPlatformServices.RequireIsolatedRootDirectory(rootDirectory); }
            catch (ArgumentException)
            {
                Console.Error.WriteLine("TAPAL_HOME must be a separate absolute development directory outside Tapal's default installed storage.");
                return false;
            }
        }
        return true;
    }

    private static string? RequireCapturedDesktopLaunchRoot(string? observedRootDirectory, string? capturedRootDirectory)
    {
        if (!string.Equals(observedRootDirectory, capturedRootDirectory, StringComparison.Ordinal))
            throw new InvalidOperationException("The Tapal data directory changed during startup. Restart with one explicit launch configuration.");
        return capturedRootDirectory;
    }

    private static global::Tapal.Platform.DesktopPlatformServices CreateUiPlatform()
    {
        // Pure canonical source construction; native Refresh is admitted by the later UI presenter.
        var source = new DesktopSystemPresentationPreferencesSource();
        try { return new global::Tapal.Platform.DesktopPlatformServices(presentationPreferencesSource: source); }
        catch (Exception original)
        {
            try { source.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw(); throw;
        }
    }

    private static Microsoft.Extensions.DependencyInjection.ServiceProvider BuildUiServices(string? rootDirectory, TapalApplicationExtent applicationExtent)
    {
        var diagnosticRootFactory = new Innvt.Framework.Platform.Desktop.Storage.ExistingOnlyPrivateDiagnosticRootFactory();
        if (rootDirectory is not null)
            return AppCompositionRoot.Build(rootDirectory, liveUiPresentationActor: true, applicationExtent: applicationExtent, existingDiagnosticRootFactory: diagnosticRootFactory);
        var platform = CreateUiPlatform();
        try { return AppCompositionRoot.Build(platformServices: platform, liveUiPresentationActor: true, applicationExtent: applicationExtent, existingDiagnosticRootFactory: diagnosticRootFactory); }
        catch (Exception original)
        {
            try { platform.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(original, cleanup); }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw(); throw;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => InnvtDesktopBootstrap.Build<TapalApplication>(
            TapalDesktopIdentity.AppIdentity,
            options: TapalDesktopIdentity.BootstrapOptions);

    private static void ConfigureMacOSManagedRenderTimerFallback()
    {
        if (!OperatingSystem.IsMacOS())
        {
            AppStartupTrace.Write("Render timer fallback: skipped, platform is not macOS.");
            return;
        }

        try
        {
            var avaloniaAssembly = typeof(AvaloniaObject).Assembly;
            var locatorType = avaloniaAssembly.GetType("Avalonia.AvaloniaLocator");
            var renderTimerInterface = avaloniaAssembly.GetType("Avalonia.Rendering.IRenderTimer");
            var renderLoopInterface = avaloniaAssembly.GetType("Avalonia.Rendering.IRenderLoop");
            var renderLoopType = avaloniaAssembly.GetType("Avalonia.Rendering.RenderLoop");
            var timerType = avaloniaAssembly.GetType("Avalonia.Rendering.SleepLoopRenderTimer");
            if (locatorType is null || renderTimerInterface is null || renderLoopInterface is null ||
                renderLoopType is null || timerType is null)
            {
                AppStartupTrace.Write("Render timer fallback: skipped, required Avalonia types were unavailable.");
                return;
            }

            var locator = locatorType
                .GetProperty("CurrentMutable", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?.GetValue(null);
            if (locator is null)
            {
                AppStartupTrace.Write("Render timer fallback: skipped, Avalonia service locator was unavailable.");
                return;
            }

            var timer = Activator.CreateInstance(timerType, 60);
            if (timer is null)
            {
                AppStartupTrace.Write("Render timer fallback: skipped, managed timer could not be created.");
                return;
            }

            BindAvaloniaService(locator, renderTimerInterface, timerType, timer);
            AppStartupTrace.Write("Render timer fallback: bound managed render timer.");

            var renderLoop = Activator.CreateInstance(renderLoopType, timer);
            if (renderLoop is not null)
            {
                BindAvaloniaService(locator, renderLoopInterface, renderLoopType, renderLoop);
                AppStartupTrace.Write("Render timer fallback: bound managed render loop.");
            }
        }
        catch (Exception exception)
        {
            // The packaged app must still try the stock Avalonia startup path if
            // this defensive macOS render-timer fallback is unavailable.
            AppStartupTrace.WriteException("Render timer fallback failed", exception);
        }
    }

    private static void BindAvaloniaService(
        object locator,
        Type serviceType,
        Type implementationType,
        object implementation)
    {
        var bindMethod = locator.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "Bind" && method.IsGenericMethodDefinition &&
                                       method.GetParameters().Length == 0);
        var registration = bindMethod?.MakeGenericMethod(serviceType).Invoke(locator, null);
        var toConstantMethod = registration?.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .SingleOrDefault(method => method.Name == "ToConstant" && method.IsGenericMethodDefinition &&
                                       method.GetParameters().Length == 1);

        toConstantMethod?.MakeGenericMethod(implementationType).Invoke(registration, [implementation]);
    }

    private static async Task<int> RunMcpStdioAsync(string? rootDirectory, Tapal.Data.Store.RuleDesktopProfileSelection? selectedProfile)
    {
        return await TapalRuntime.RunMcpStdioAsync(
            rootDirectory,
            Environment.GetEnvironmentVariable("TAPAL_MCP_TOKEN"),
            CancellationToken.None, selectedProfile);
    }

}
