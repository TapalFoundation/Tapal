using System.Reflection;
using System.Text.Json.Nodes;
using Tapal.Mcp;

namespace Tapal.UnitTests;

public sealed class McpConfigInstallerTests
{
    [Fact]
    public async Task Installer_holds_automatic_publication_and_leaves_files_unchanged()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-install-").FullName;
        try
        {
            var installer = CreateInstaller(home);

            var approval = await installer.PreviewForApprovalAsync("tapal_secret", CancellationToken.None);
            Assert.Null(approval.ApprovalTicket);
            Assert.Contains("Automatic helper app setup is held", approval.Detail, StringComparison.Ordinal);

            var results = await installer.InstallApprovedAsync("tapal_secret", approval.ApprovalTicket, CancellationToken.None);
            Assert.NotEmpty(results);
            Assert.All(results, result => Assert.False(result.IsInstalled));
            Assert.All(results, result =>
                Assert.Contains("Automatic helper app setup is held", result.Detail, StringComparison.Ordinal));

            Assert.False(File.Exists(Path.Combine(home, ".codex", "config.toml")));
            Assert.False(File.Exists(Path.Combine(home, ".claude.json")));
            Assert.False(File.Exists(Path.Combine(home, ".gemini", "antigravity", "mcp_config.json")));
            Assert.False(File.Exists(Path.Combine(home, ".lmstudio", "mcp.json")));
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
    public async Task Preview_holds_approval_ticket_and_does_not_write_files()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-preview-").FullName;
        try
        {
            var installer = CreateInstaller(home);
            var codexPath = Path.Combine(home, ".codex", "config.toml");

            var approval = await installer.PreviewForApprovalAsync("tapal_secret", CancellationToken.None);
            Assert.Null(approval.ApprovalTicket);
            Assert.Contains("Automatic helper app setup is held", approval.Detail, StringComparison.Ordinal);
            var previews = approval.Previews;
            var codex = previews.Single(result => result.Target == McpConfigTarget.CodexTerminal);

            Assert.False(codex.CanInstall);
            Assert.Equal(codexPath, codex.Path);
            Assert.Empty(codex.Operations);
            var operationType = typeof(McpConfigFileOperation);
            const BindingFlags allInstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Assert.DoesNotContain(operationType.GetFields(allInstanceMembers),
                field => field.FieldType == typeof(byte[]));
            Assert.DoesNotContain(operationType.GetProperties(allInstanceMembers),
                property => property.PropertyType == typeof(byte[]));
            Assert.False(File.Exists(codexPath));
            Assert.False(Directory.Exists(Path.Combine(home, ".codex")));
            Assert.Contains(
                previews,
                result =>
                    result.Target == McpConfigTarget.OllamaCli &&
                    !result.CanInstall &&
                    result.Operations.Count == 0);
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
    public async Task Rollback_returns_false_when_automatic_install_is_held_and_preserves_existing_files()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-rollback-").FullName;
        try
        {
            var installer = CreateInstaller(home);
            var codexDirectory = Path.Combine(home, ".codex");
            var codexPath = Path.Combine(codexDirectory, "config.toml");
            Directory.CreateDirectory(codexDirectory);
            await File.WriteAllTextAsync(codexPath, "original config\n");

            var approval = await installer.PreviewForApprovalAsync("tapal_secret", CancellationToken.None);
            Assert.Null(approval.ApprovalTicket);
            var results = await installer.InstallApprovedAsync("tapal_secret", approval.ApprovalTicket, CancellationToken.None);
            Assert.All(results, result => Assert.False(result.IsInstalled));

            Assert.Equal("original config\n", await File.ReadAllTextAsync(codexPath));
            Assert.False(File.Exists(Path.Combine(home, ".claude.json")));
            Assert.False(File.Exists(Path.Combine(home, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "plugin.json")));

            var rollback = await installer.RollbackLastInstallAsync(CancellationToken.None);
            Assert.False(rollback.Succeeded);
            Assert.Equal("original config\n", await File.ReadAllTextAsync(codexPath));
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

    private static McpConfigInstaller CreateInstaller(string home)
    {
        var generator = new McpConfigGenerator(
            new McpConfigGeneratorOptions(
                "/Applications/Tapal.app/Contents/MacOS/Tapal.App",
                ["--mcp-stdio"],
                new Uri("http://127.0.0.1:17873/mcp/")));
        return new McpConfigInstaller(generator, home);
    }

    private static void AssertJsonServer(string path)
    {
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var servers = root["mcpServers"]!.AsObject();
        var tapal = servers["tapal"]!.AsObject();
        Assert.Equal("/Applications/Tapal.app/Contents/MacOS/Tapal.App", tapal["command"]!.GetValue<string>());
        Assert.Contains("TAPAL_MCP_TOKEN", tapal["env"]!.ToJsonString(), StringComparison.Ordinal);
    }
}
