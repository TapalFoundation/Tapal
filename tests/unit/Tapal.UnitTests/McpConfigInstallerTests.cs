using System.Text.Json.Nodes;
using Tapal.Mcp;

namespace Tapal.UnitTests;

public sealed class McpConfigInstallerTests
{
    [Fact]
    public async Task Installer_writes_supported_agent_configs_and_skips_ollama_bridge_targets()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-install-").FullName;
        try
        {
            var installer = CreateInstaller(home);

            var results = await installer.InstallAllAsync("tapal_secret", CancellationToken.None);

            Assert.Contains(results, result => result.Target == McpConfigTarget.CodexDesktop && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.CodexTerminal && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.ClaudeCodeDesktop && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.ClaudeCodeTerminal && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.ClaudeDesktop && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.AntigravityDesktop && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.AntigravityCli && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.LmStudio && result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.OllamaDesktop && !result.IsInstalled);
            Assert.Contains(results, result => result.Target == McpConfigTarget.OllamaCli && !result.IsInstalled);

            var codexToml = await File.ReadAllTextAsync(Path.Combine(home, ".codex", "config.toml"));
            Assert.Contains("[mcp_servers.tapal]", codexToml, StringComparison.Ordinal);
            Assert.Contains("TAPAL_MCP_TOKEN", codexToml, StringComparison.Ordinal);

            AssertJsonServer(Path.Combine(home, ".claude.json"));
            AssertJsonServer(Path.Combine(home, "Library", "Application Support", "Claude", "claude_desktop_config.json"));
            AssertJsonServer(Path.Combine(home, ".gemini", "antigravity", "mcp_config.json"));
            AssertJsonServer(Path.Combine(home, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "mcp_config.json"));
            AssertJsonServer(Path.Combine(home, ".lmstudio", "mcp.json"));
            Assert.True(File.Exists(Path.Combine(home, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "plugin.json")));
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
    public async Task Preview_lists_exact_paths_redacts_token_and_does_not_write_files()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-preview-").FullName;
        try
        {
            var installer = CreateInstaller(home);
            var codexPath = Path.Combine(home, ".codex", "config.toml");

            var previews = await installer.PreviewAllAsync("tapal_secret", CancellationToken.None);
            var codex = previews.Single(result => result.Target == McpConfigTarget.CodexTerminal);
            var operation = Assert.Single(codex.Operations);

            Assert.True(codex.CanInstall);
            Assert.Equal(codexPath, codex.Path);
            Assert.Equal(codexPath, operation.Path);
            Assert.False(operation.ExistedBefore);
            Assert.Null(operation.OriginalContent);
            Assert.Contains("[mcp_servers.tapal]", operation.SanitizedPreview, StringComparison.Ordinal);
            Assert.Contains("<redacted-token>", operation.SanitizedPreview, StringComparison.Ordinal);
            Assert.DoesNotContain("tapal_secret", operation.SanitizedPreview, StringComparison.Ordinal);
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
    public async Task Rollback_restores_previous_config_and_removes_created_files()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-rollback-").FullName;
        try
        {
            var installer = CreateInstaller(home);
            var codexDirectory = Path.Combine(home, ".codex");
            var codexPath = Path.Combine(codexDirectory, "config.toml");
            Directory.CreateDirectory(codexDirectory);
            await File.WriteAllTextAsync(codexPath, "original config\n");

            var results = await installer.InstallAllAsync("tapal_secret", CancellationToken.None);
            var installedCodex = results.Single(result => result.Target == McpConfigTarget.CodexTerminal);

            Assert.True(installedCodex.IsInstalled);
            Assert.NotEqual("original config\n", await File.ReadAllTextAsync(codexPath));
            Assert.True(File.Exists(Path.Combine(home, ".claude.json")));
            Assert.True(File.Exists(Path.Combine(home, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "plugin.json")));

            var rollback = await installer.RollbackLastInstallAsync(CancellationToken.None);

            Assert.True(rollback.Succeeded);
            Assert.Contains(codexPath, rollback.Paths);
            Assert.Equal("original config\n", await File.ReadAllTextAsync(codexPath));
            Assert.False(File.Exists(Path.Combine(home, ".claude.json")));
            Assert.False(File.Exists(Path.Combine(home, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "plugin.json")));

            var secondRollback = await installer.RollbackLastInstallAsync(CancellationToken.None);
            Assert.False(secondRollback.Succeeded);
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
