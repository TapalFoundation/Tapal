using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls.Platform;
using Avalonia.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Mcp;
using Tapal.Platform;
using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

/// <summary>
/// End-to-end CLI, MCP host, and composition tests for TAPAL-DESKTOP-DEBUG-HOME-END-01..04.
/// Subprocesses pass --mcp-stdio or early-rejected profile flags so the Desktop host exits without launching a GUI window,
/// while in-process factory-capture and injected-platform composition checks exercise Tapal.Platform.Desktop internals.
/// </summary>
[Collection("TapalIntegrationHeavySequential")]
public sealed class DesktopDebugHomeCliEndTests
{
    [Fact]
    public async Task Debug_and_blank_TAPAL_HOME_refusals_exit_early_without_gui_or_installed_profile_writes()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var defaultRoot = ResolveDefaultInstalledRoot();
        var defaultExistsBefore = Directory.Exists(defaultRoot);
        var defaultWriteTimeBefore = defaultExistsBefore ? Directory.GetLastWriteTimeUtc(defaultRoot) : (DateTime?)null;

        var isDebugConfiguration = string.Equals(
            typeof(DesktopPlatformServices).Assembly
                .GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration,
            "Debug",
            StringComparison.OrdinalIgnoreCase);

        if (isDebugConfiguration)
        {
            foreach (var surfaceArgs in new string[][] { [], ["--mcp-stdio"] })
            {
                var missingHomeResult = await RunDesktopHostCliAsync(
                    desktopDll,
                    surfaceArgs,
                    tapalHomeOverride: null,
                    removeTapalHome: true);

                Assert.Equal(1, missingHomeResult.ExitCode);
                Assert.Contains("Tapal Debug startup requires TAPAL_HOME", missingHomeResult.StandardError, StringComparison.Ordinal);
            }
        }

        foreach (var blankHome in new[] { string.Empty, "   " })
        {
            foreach (var surfaceArgs in new string[][] { [], ["--mcp-stdio"] })
            {
                var blankResult = await RunDesktopHostCliAsync(
                    desktopDll,
                    surfaceArgs,
                    tapalHomeOverride: blankHome,
                    removeTapalHome: false);

                Assert.Equal(1, blankResult.ExitCode);
                if (isDebugConfiguration)
                {
                    Assert.Contains("Tapal Debug startup requires TAPAL_HOME", blankResult.StandardError, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Contains("TAPAL_HOME must be a nonblank absolute development directory", blankResult.StandardError, StringComparison.Ordinal);
                }
            }
        }

        if (defaultExistsBefore)
        {
            Assert.Equal(defaultWriteTimeBefore, Directory.GetLastWriteTimeUtc(defaultRoot));
        }
        else
        {
            Assert.False(Directory.Exists(defaultRoot));
        }
    }

    [Fact]
    public async Task Desktop_host_refuses_relative_or_installed_storage_TAPAL_HOME_and_runs_mcp_under_isolated_home()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var defaultRoot = ResolveDefaultInstalledRoot();

        var relativeResult = await RunDesktopHostCliAsync(
            desktopDll,
            ["--mcp-stdio"],
            tapalHomeOverride: "relative/tapal-dev-home",
            removeTapalHome: false);
        Assert.Equal(1, relativeResult.ExitCode);
        Assert.Contains("TAPAL_HOME must be a nonblank absolute development directory", relativeResult.StandardError, StringComparison.Ordinal);

        var installedOverlapResult = await RunDesktopHostCliAsync(
            desktopDll,
            ["--mcp-stdio"],
            tapalHomeOverride: defaultRoot,
            removeTapalHome: false);
        Assert.Equal(1, installedOverlapResult.ExitCode);
        Assert.Contains("outside Tapal's default installed storage", installedOverlapResult.StandardError, StringComparison.Ordinal);

        var rawTemp = Directory.CreateTempSubdirectory("tapal-desktop-home-mcp-");
        try
        {
            var isolatedHome = ResolveCanonicalDirectory(rawTemp.FullName);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;

            var platform = new LocalDevelopmentPlatformServices(isolatedHome);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            await new HelperAccessPreferenceService(platform).SaveAsync(true, ct);
            var registration = await registry.RegisterAsync("Isolated CLI MCP", McpClientPolicyPreset.ReadOnly, ct);

            await using var client = await McpClient.CreateAsync(
                new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = "Tapal desktop isolated home integration",
                    Command = ResolveDotNetHostPath(),
                    Arguments = [desktopDll, "--mcp-stdio"],
                    WorkingDirectory = Path.GetDirectoryName(desktopDll)!,
                    ShutdownTimeout = TimeSpan.FromSeconds(5),
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        ["TAPAL_HOME"] = isolatedHome,
                        ["TAPAL_MCP_TOKEN"] = registration.Token
                    }
                }, loggerFactory: null),
                new McpClientOptions { InitializationTimeout = TimeSpan.FromSeconds(20) },
                cancellationToken: ct);

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.NotEmpty(tools);
            Assert.Contains(tools, t => t.Name == "mail_accounts");

            Assert.True(Directory.Exists(Path.Combine(isolatedHome, "config", "secrets")));
        }
        finally
        {
            try { rawTemp.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Production_profile_flags_reject_TAPAL_HOME_and_mutually_exclusive_or_malformed_arguments()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var rawTemp = Directory.CreateTempSubdirectory("tapal-desktop-home-prod-refusal-");
        try
        {
            var isolatedHome = ResolveCanonicalDirectory(rawTemp.FullName);
            var validProfileId = new string('a', 64);

            var profileWithHome = await RunDesktopHostCliAsync(
                desktopDll,
                ["--profile", validProfileId],
                tapalHomeOverride: isolatedHome,
                removeTapalHome: false);
            Assert.Equal(1, profileWithHome.ExitCode);
            Assert.Contains("Explicit production profiles cannot use TAPAL_HOME", profileWithHome.StandardError, StringComparison.Ordinal);

            var createWithHome = await RunDesktopHostCliAsync(
                desktopDll,
                ["--create-new-profile"],
                tapalHomeOverride: isolatedHome,
                removeTapalHome: false);
            Assert.Equal(1, createWithHome.ExitCode);
            Assert.Contains("Explicit production profiles cannot use TAPAL_HOME", createWithHome.StandardError, StringComparison.Ordinal);

            var mutuallyExclusiveResult = await RunDesktopHostCliAsync(
                desktopDll,
                ["--create-new-profile", "--profile", validProfileId],
                tapalHomeOverride: isolatedHome,
                removeTapalHome: false);
            Assert.Equal(1, mutuallyExclusiveResult.ExitCode);
            Assert.Contains("Tapal desktop startup failed (ArgumentException)", mutuallyExclusiveResult.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain(validProfileId, mutuallyExclusiveResult.StandardError, StringComparison.Ordinal);

            var malformedProfileResult = await RunDesktopHostCliAsync(
                desktopDll,
                ["--profile", "not-a-64-hex-profile-id"],
                tapalHomeOverride: isolatedHome,
                removeTapalHome: false);
            Assert.Equal(1, malformedProfileResult.ExitCode);
            Assert.Contains("Tapal desktop startup failed (ArgumentException)", malformedProfileResult.StandardError, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-64-hex-profile-id", malformedProfileResult.StandardError, StringComparison.Ordinal);
        }
        finally
        {
            try { rawTemp.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task In_process_factory_capture_refuses_mutated_TAPAL_HOME_and_preserves_release_default_session()
    {
        var desktopDll = TestHostArtifacts.Require(TestHostArtifact.DesktopApp);
        var desktopAssembly = Assembly.LoadFrom(desktopDll);
        var programType = desktopAssembly.GetType("Tapal.Platform.Desktop.Program", throwOnError: true)!;
        var tryCapture = programType.GetMethod("TryCaptureDesktopLaunchRoot", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var configureFactories = programType.GetMethod("ConfigureDesktopLaunchFactories", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;

        var rawTemp = Directory.CreateTempSubdirectory("tapal-desktop-home-capture-");
        var prevService = Tapal.App.App.ServiceProviderFactory;
        var prevStartup = Tapal.App.App.ProfileStartupFactory;
        var prevHome = Environment.GetEnvironmentVariable("TAPAL_HOME");

        try
        {
            var capturedHome = ResolveCanonicalDirectory(rawTemp.FullName);
            var mutatedHome = capturedHome + "-mutated";
            Directory.CreateDirectory(mutatedHome);

            Environment.SetEnvironmentVariable("TAPAL_HOME", capturedHome);
            var captureArgs = new object?[] { null };
            Assert.True((bool)tryCapture.Invoke(null, captureArgs)!);
            Assert.Equal(capturedHome, captureArgs[0]);

            // Bind desktop factories using the captured TAPAL_HOME.
            configureFactories.Invoke(null, [capturedHome, Tapal.Core.Domain.TapalApplicationExtent.Full, null, false]);
            Assert.NotNull(Tapal.App.App.ServiceProviderFactory);
            Assert.NotNull(Tapal.App.App.ProfileStartupFactory);

            // TAPAL-DESKTOP-DEBUG-HOME-END-03: Passing a mutated root after Main capture must refuse
            // before constructing platform/data stores or leaking the path.
            var serviceErr = Assert.Throws<InvalidOperationException>(() => { _ = Tapal.App.App.ServiceProviderFactory!(mutatedHome); });
            Assert.Contains("changed during startup", serviceErr.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(mutatedHome, serviceErr.Message, StringComparison.Ordinal);

            var startupErr = Assert.Throws<InvalidOperationException>(() => { _ = Tapal.App.App.ProfileStartupFactory!(mutatedHome); });
            Assert.Contains("changed during startup", startupErr.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(mutatedHome, startupErr.Message, StringComparison.Ordinal);

            // Valid captured root succeeds on ServiceProviderFactory and returns null on ProfileStartupFactory.
            Assert.Null(Tapal.App.App.ProfileStartupFactory!(capturedHome));
            await IntegrationLiveUiDispatcher.RunAsync(async () =>
            {
                await using var provider = Tapal.App.App.ServiceProviderFactory!(capturedHome);
                Assert.NotNull(provider);
            });

            var isDebugConfiguration = string.Equals(
                desktopAssembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration,
                "Debug",
                StringComparison.OrdinalIgnoreCase);
            if (!isDebugConfiguration)
            {
                // Release absent-HOME default permits ProfileStartupFactory(null) to build default ExplicitProfileStartupSession.
                configureFactories.Invoke(null, [null, Tapal.Core.Domain.TapalApplicationExtent.Full, null, false]);
                await using var defaultSession = Tapal.App.App.ProfileStartupFactory!(null);
                Assert.NotNull(defaultSession);
            }
        }
        finally
        {
            Tapal.App.App.ServiceProviderFactory = prevService;
            Tapal.App.App.ProfileStartupFactory = prevStartup;
            Environment.SetEnvironmentVariable("TAPAL_HOME", prevHome);
            try { rawTemp.Delete(recursive: true); } catch { }
        }
    }

    private sealed record CliRunResult(int ExitCode, string StandardOutput, string StandardError);

    private static async Task<CliRunResult> RunDesktopHostCliAsync(
        string desktopDll,
        IReadOnlyList<string> args,
        string? tapalHomeOverride,
        bool removeTapalHome)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolveDotNetHostPath(),
            WorkingDirectory = Path.GetDirectoryName(desktopDll)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(desktopDll);
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        if (removeTapalHome)
        {
            psi.Environment.Remove("TAPAL_HOME");
        }
        else if (tapalHomeOverride is not null)
        {
            psi.Environment["TAPAL_HOME"] = tapalHomeOverride;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch Tapal desktop host CLI process.");
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return new CliRunResult(process.ExitCode, stdout, stderr);
    }

    private static string ResolveDotNetHostPath()
    {
        var envHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(envHost) && File.Exists(envHost))
            return envHost;

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return "dotnet";
    }

    private static string ResolveDefaultInstalledRoot()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return Path.Combine(userProfile, "Library", "Application Support", "Tapal");
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Tapal");
    }

    private static string ResolveCanonicalDirectory(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return full;

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            current = target is not null
                ? (Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName)))
                : candidate;
        }

        return current;
    }

    private static class IntegrationLiveUiDispatcher
    {
        private static readonly object InitGate = new();
        private static bool initialized;

        public static async Task RunAsync(Func<Task> action)
        {
            ArgumentNullException.ThrowIfNull(action);
            EnsureInitialized();
            if (Dispatcher.UIThread.CheckAccess())
            {
                await action();
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(action);
        }

        private static void EnsureInitialized()
        {
            lock (InitGate)
            {
                if (initialized)
                {
                    return;
                }

                using var ready = new ManualResetEventSlim(false);
                Exception? startupError = null;
                var thread = new Thread(() =>
                {
                    try
                    {
                        var reset = typeof(Dispatcher).GetMethod(
                            "ResetBeforeUnitTests",
                            BindingFlags.NonPublic | BindingFlags.Static);
                        reset?.Invoke(null, null);

                        var impl = new ManagedDispatcherImpl(new NoopInputProvider());
                        var dispatcherImplType = typeof(Dispatcher).Assembly.GetType(
                            "Avalonia.Threading.IDispatcherImpl",
                            throwOnError: true)!;
                        var initMethod = typeof(Dispatcher).GetMethod(
                            "InitializeUIThreadDispatcher",
                            BindingFlags.Public | BindingFlags.Static,
                            binder: null,
                            types: [dispatcherImplType],
                            modifiers: null)
                            ?? throw new MissingMethodException(typeof(Dispatcher).FullName, "InitializeUIThreadDispatcher");
                        try
                        {
                            initMethod.Invoke(null, [impl]);
                        }
                        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException)
                        {
                            ready.Set();
                            return;
                        }

                        SynchronizationContext.SetSynchronizationContext(
                            new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
                        ready.Set();
                        impl.RunLoop(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        startupError = ex;
                        ready.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "TapalIntegrationLiveUiDispatcher"
                };

                thread.Start();
                ready.Wait();
                if (startupError is not null)
                {
                    throw new InvalidOperationException("Failed to initialize integration UI dispatcher.", startupError);
                }

                initialized = true;
            }
        }

        private sealed class NoopInputProvider : ManagedDispatcherImpl.IManagedDispatcherInputProvider
        {
            public bool HasInput => false;

            public void DispatchNextInputEvent()
            {
            }
        }
    }
}
