using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using Tapal.App.Services;
using Tapal.Mcp;
using Tapal.Platform;

using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed partial class McpStdioSmokeTests
{
    [Fact]
    public async Task App_stdio_server_launches_with_registered_client_token_and_lists_tools()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-smoke-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(platform, allowed: true, CancellationToken.None);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync(
                "Integration Smoke",
                McpClientPolicyPreset.ReadOnly,
                CancellationToken.None);
            var appDll = ResolveTapalAppAssembly();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var stderr = new ConcurrentQueue<string>();
            var transport = new StdioClientTransport(
                new StdioClientTransportOptions
                {
                    Name = "Tapal stdio integration smoke",
                    Command = DotNetHostPath(),
                    Arguments = [appDll, "--mcp-stdio"],
                    WorkingDirectory = RepositoryRoot(),
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        ["TAPAL_HOME"] = home,
                        ["TAPAL_MCP_TOKEN"] = registration.Token
                    },
                    ShutdownTimeout = TimeSpan.FromSeconds(5),
                    StandardErrorLines = line => stderr.Enqueue(line)
                },
                loggerFactory: null);

            await using var client = await McpClient.CreateAsync(
                transport,
                new McpClientOptions
                {
                    InitializationTimeout = TimeSpan.FromSeconds(20)
                },
                cancellationToken: timeout.Token);

            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);

            Assert.Contains(tools, tool => tool.Name == "mail_accounts");
            Assert.Contains(tools, tool => tool.Name == "ai_workflow");
            Assert.DoesNotContain(stderr, line => line.Contains("token is missing", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try
            {
                Directory.Delete(home, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Existing_sdk_stdio_client_observes_independent_pause_then_allow()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-admission-").FullName;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var platform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(platform, allowed: true, timeout.Token);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync(
                "Admission Integration", McpClientPolicyPreset.ReadOnly, timeout.Token);
            var stderr = new ConcurrentQueue<string>();
            var transport = new StdioClientTransport(
                new StdioClientTransportOptions
                {
                    Name = "Tapal admission integration",
                    Command = DotNetHostPath(),
                    Arguments = [ResolveTapalAppAssembly(), "--mcp-stdio"],
                    WorkingDirectory = RepositoryRoot(),
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        ["TAPAL_HOME"] = home,
                        ["TAPAL_MCP_TOKEN"] = registration.Token
                    },
                    ShutdownTimeout = TimeSpan.FromSeconds(5),
                    StandardErrorLines = stderr.Enqueue
                }, loggerFactory: null);
            await using var client = await McpClient.CreateAsync(
                transport, new McpClientOptions { InitializationTimeout = TimeSpan.FromSeconds(20) },
                cancellationToken: timeout.Token);

            await AssertAllowedAccountsAsync(client, timeout.Token);
            // A second wrapper writes the preference while the SAME SDK client and
            // child process remain connected. No registry token is changed.
            var independentPlatform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(independentPlatform, allowed: false, timeout.Token);
            var deniedList = await Assert.ThrowsAnyAsync<McpException>(async () =>
                await client.ListToolsAsync(cancellationToken: timeout.Token));
            Assert.Contains(HelperAccessAdmission.PausedMessage, deniedList.Message, StringComparison.Ordinal);
            var deniedCall = await client.CallToolAsync("mail_accounts", cancellationToken: timeout.Token);
            Assert.True(deniedCall.IsError);
            Assert.Contains(deniedCall.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>(),
                block => block.Text == HelperAccessAdmission.PausedMessage);
            Assert.Null(deniedCall.StructuredContent);

            await SavePermissionAsync(independentPlatform, allowed: true, timeout.Token);
            await AssertAllowedAccountsAsync(client, timeout.Token);
            Assert.DoesNotContain(stderr, line => line.Contains("token is missing", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            DeleteSyntheticProfile(home);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_token_paused_stdio_startup_exits_before_database_initialization(bool persistPause)
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-paused-").FullName;
        Process? child = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var platform = new LocalDevelopmentPlatformServices(home);
            if (persistPause) await SavePermissionAsync(platform, allowed: false, timeout.Token);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync(
                "Paused Startup Integration", McpClientPolicyPreset.ReadOnly, timeout.Token);
            Assert.NotNull(await registry.AuthenticateAsync(registration.Token, timeout.Token));
            AssertNoDataFiles(platform);
            var start = new ProcessStartInfo(DotNetHostPath())
            {
                WorkingDirectory = RepositoryRoot(),
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(ResolveTapalAppAssembly());
            start.ArgumentList.Add("--mcp-stdio");
            start.Environment["TAPAL_HOME"] = home;
            start.Environment["TAPAL_MCP_TOKEN"] = registration.Token;
            child = Process.Start(start) ?? throw new InvalidOperationException("Could not start owned stdio child.");
            stdout = child.StandardOutput.ReadToEndAsync();
            stderr = child.StandardError.ReadToEndAsync();
            // Keep stdin open: successful exit must be admission denial, not EOF.
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(3, child.ExitCode);
            Assert.Equal(string.Empty, await stdout.WaitAsync(timeout.Token));
            Assert.Equal(HelperAccessAdmission.PausedMessage, (await stderr.WaitAsync(timeout.Token)).Trim());
            AssertNoDataFiles(platform);
            Assert.NotNull(await registry.AuthenticateAsync(registration.Token, timeout.Token));
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
                if (stdout is not null) await stdout.WaitAsync(TimeSpan.FromSeconds(5));
                if (stderr is not null) await stderr.WaitAsync(TimeSpan.FromSeconds(5));
                child.Dispose();
            }
            DeleteSyntheticProfile(home);
        }
    }

    private static async Task SavePermissionAsync(IPlatformServices platform, bool allowed, CancellationToken token)
    {
        var preferences = new HelperAccessPreferenceService(platform);
        var saved = await preferences.SaveAsync(allowed, token);
        Assert.True(saved.Succeeded);
        Assert.Equal(allowed ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused, saved.Permission);
        Assert.Equal(saved.Permission, await new HelperAccessPreferenceService(platform).ReadAsync(token));
    }

    private static async Task AssertAllowedAccountsAsync(McpClient client, CancellationToken token)
    {
        var tools = await client.ListToolsAsync(cancellationToken: token);
        Assert.Contains(tools, tool => tool.Name == "mail_accounts");
        var accounts = await client.CallToolAsync("mail_accounts", cancellationToken: token);
        Assert.False(accounts.IsError);
        Assert.True(accounts.StructuredContent.HasValue);
        var values = accounts.StructuredContent.Value.GetProperty("accounts");
        Assert.Equal(JsonValueKind.Array, values.ValueKind);
        Assert.Equal(0, values.GetArrayLength());
    }

    private static void AssertNoDataFiles(IPlatformServices platform)
    {
        var data = platform.Paths.DataDirectory;
        Assert.False(File.Exists(Path.Combine(data, "tapal.db")));
        Assert.Empty(Directory.Exists(data)
            ? Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories)
            : []);
    }

    private static void DeleteSyntheticProfile(string home)
    {
        try { Directory.Delete(home, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string ResolveTapalAppAssembly() =>
        TestHostArtifacts.Require(TestHostArtifact.DesktopApp);

    private static string DotNetHostPath() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
        Environment.ProcessPath ??
        "dotnet";

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null)
    {
        var sourceDir = string.IsNullOrWhiteSpace(sourceFilePath) ? null : Path.GetDirectoryName(sourceFilePath);
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory, sourceDir }.Where(path => !string.IsNullOrWhiteSpace(path)))
        {
            var directory = new DirectoryInfo(start!);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
                {
                    return directory.FullName;
                }

                var nested = Path.Combine(directory.FullName, "Repositories", "App");
                if (File.Exists(Path.Combine(nested, "Tapal.slnx")))
                {
                    return nested;
                }

                directory = directory.Parent;
            }
        }

        throw new InvalidOperationException("Could not locate Tapal repository root.");
    }
}
