using Avalonia;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using Tapal.App.Composition;
using Tapal.App.Diagnostics;
using Tapal.Bootstrap;
using Tapal.Data.Store.Sqlite;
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
        SqliteRuntime.ConfigureProvider(SQLitePCL.Batteries_V2.Init);
        TapalApplication.ServiceProviderFactory = rootDirectory => AppCompositionRoot.Build(rootDirectory);

        if (args.Any(arg => string.Equals(arg, "--mcp-stdio", StringComparison.Ordinal)))
        {
            return RunMcpStdioAsync().GetAwaiter().GetResult();
        }

        AppStartupTrace.Initialize(Environment.GetEnvironmentVariable("TAPAL_HOME"));
        AppStartupTrace.Write("Program.Main: starting desktop lifetime.");
        if (string.Equals(Environment.GetEnvironmentVariable("TAPAL_ENABLE_MANAGED_RENDER_TIMER"), "1", StringComparison.Ordinal))
        {
            ConfigureMacOSManagedRenderTimerFallback();
        }
        else
        {
            AppStartupTrace.Write("Render timer fallback: disabled.");
        }

        try
        {
            return BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
        }
        catch (Exception exception)
        {
            AppStartupTrace.WriteException("Program.Main: desktop lifetime failed", exception);
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<TapalApplication>()
            .UsePlatformDetect()
            .With(new MacOSPlatformOptions
            {
                ShowInDock = true
            })
            .WithInterFont()
            .LogToTrace();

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

    private static async Task<int> RunMcpStdioAsync()
    {
        return await TapalRuntime.RunMcpStdioAsync(
            Environment.GetEnvironmentVariable("TAPAL_HOME"),
            Environment.GetEnvironmentVariable("TAPAL_MCP_TOKEN"),
            CancellationToken.None);
    }

}
