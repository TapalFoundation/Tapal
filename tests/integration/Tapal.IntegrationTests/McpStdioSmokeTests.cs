using ModelContextProtocol.Client;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class McpStdioSmokeTests
{
    [Fact]
    public async Task App_stdio_server_launches_with_registered_client_token_and_lists_tools()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-smoke-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(home);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync(
                "Integration Smoke",
                McpClientPolicyPreset.ReadOnly,
                CancellationToken.None);
            var appDll = ResolveTapalAppAssembly();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var stderr = new List<string>();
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
                    StandardErrorLines = line => stderr.Add(line)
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

    private static string ResolveTapalAppAssembly()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Tapal.dll"),
            Path.Combine(RepositoryRoot(), "src", "Tapal.Platform.Desktop", "bin", BuildConfiguration(), "net10.0", "Tapal.dll")
        };

        return candidates.FirstOrDefault(File.Exists)
            ?? throw new InvalidOperationException(
                "Could not locate Tapal.dll for the MCP stdio smoke. Build Tapal.Platform.Desktop before running this test.");
    }

    private static string DotNetHostPath() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
        Environment.ProcessPath ??
        "dotnet";

    private static string BuildConfiguration()
    {
#if DEBUG
        return "Debug";
#else
        return "Release";
#endif
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate Tapal repository root.");
    }
}
