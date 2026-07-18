using System.Text;
using System.Text.Json;

namespace Tapal.Mcp;

public enum McpConfigTarget
{
    CodexDesktop,
    CodexTerminal,
    ClaudeCodeDesktop,
    ClaudeCodeTerminal,
    ClaudeDesktop,
    AntigravityDesktop,
    AntigravityCli,
    OllamaDesktop,
    OllamaCli,
    LmStudio
}

public enum McpConfigInstallMode
{
    TomlFile,
    JsonFile,
    AntigravityCliPlugin,
    BridgeRequired
}

public sealed record McpConfigGeneratorOptions(
    string Command,
    IReadOnlyList<string> Arguments,
    Uri LoopbackEndpoint);

public sealed record McpConfigTargetProfile(
    McpConfigTarget Target,
    string DisplayName,
    McpConfigInstallMode InstallMode,
    string ConfigPath,
    string Description,
    bool IsAutomatic,
    string RestartHint);

public sealed class McpConfigGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly McpConfigGeneratorOptions options;

    public McpConfigGenerator(McpConfigGeneratorOptions options)
    {
        this.options = options;
    }

    public IReadOnlyList<McpConfigTargetProfile> GetProfiles(string homeDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);

        return
        [
            new(
                McpConfigTarget.CodexDesktop,
                "Codex Desktop",
                McpConfigInstallMode.TomlFile,
                Path.Combine(homeDirectory, ".codex", "config.toml"),
                "Uses the shared Codex MCP config. Codex starts Tapal over stdio when needed.",
                true,
                "Restart Codex Desktop or refresh MCP tools."),
            new(
                McpConfigTarget.CodexTerminal,
                "Codex Terminal",
                McpConfigInstallMode.TomlFile,
                Path.Combine(homeDirectory, ".codex", "config.toml"),
                "Uses the shared Codex CLI MCP config. New terminal sessions start Tapal over stdio.",
                true,
                "Restart the Codex terminal session and run /mcp."),
            new(
                McpConfigTarget.ClaudeCodeDesktop,
                "Claude Code Desktop",
                McpConfigInstallMode.JsonFile,
                Path.Combine(homeDirectory, ".claude.json"),
                "Uses Claude Code user-scope MCP config, separate from Claude Desktop chat config.",
                true,
                "Restart Claude Code Desktop or open /mcp."),
            new(
                McpConfigTarget.ClaudeCodeTerminal,
                "Claude Code Terminal",
                McpConfigInstallMode.JsonFile,
                Path.Combine(homeDirectory, ".claude.json"),
                "Uses Claude Code user-scope MCP config for terminal sessions.",
                true,
                "Restart Claude Code and run /mcp."),
            new(
                McpConfigTarget.ClaudeDesktop,
                "Claude Desktop",
                McpConfigInstallMode.JsonFile,
                Path.Combine(homeDirectory, "Library", "Application Support", "Claude", "claude_desktop_config.json"),
                "Uses Claude Desktop's local MCP config. Claude Desktop launches Tapal as a child process.",
                true,
                "Quit and reopen Claude Desktop."),
            new(
                McpConfigTarget.AntigravityDesktop,
                "Antigravity 2.0",
                McpConfigInstallMode.JsonFile,
                Path.Combine(homeDirectory, ".gemini", "antigravity", "mcp_config.json"),
                "Uses Antigravity editor raw MCP config.",
                true,
                "Restart Antigravity or refresh Manage MCP Servers."),
            new(
                McpConfigTarget.AntigravityCli,
                "Antigravity CLI",
                McpConfigInstallMode.AntigravityCliPlugin,
                Path.Combine(homeDirectory, ".gemini", "antigravity-cli", "plugins", "tapal-mcp", "mcp_config.json"),
                "Installs a small Antigravity CLI plugin that declares Tapal as an MCP server.",
                true,
                "Restart Antigravity CLI and open /mcp."),
            new(
                McpConfigTarget.OllamaDesktop,
                "Ollama Desktop",
                McpConfigInstallMode.BridgeRequired,
                string.Empty,
                "Ollama is a local model runtime, not a native MCP host. Use LM Studio or an Ollama MCP bridge/client.",
                false,
                "Bridge required."),
            new(
                McpConfigTarget.OllamaCli,
                "Ollama",
                McpConfigInstallMode.BridgeRequired,
                string.Empty,
                "The ollama CLI serves models but does not read MCP server config directly.",
                false,
                "Bridge required."),
            new(
                McpConfigTarget.LmStudio,
                "LM Studio",
                McpConfigInstallMode.JsonFile,
                Path.Combine(homeDirectory, ".lmstudio", "mcp.json"),
                "Uses LM Studio's mcp.json so local models can call Tapal tools.",
                true,
                "Restart LM Studio or reload the Program MCP list.")
        ];
    }

    public string Generate(
        McpConfigTarget target,
        string token,
        string serverName = "tapal") =>
        target is McpConfigTarget.CodexDesktop or McpConfigTarget.CodexTerminal
            ? GenerateCodexToml(token, serverName)
            : target is McpConfigTarget.OllamaDesktop or McpConfigTarget.OllamaCli
                ? GenerateBridgeNotice(target)
            : GenerateMcpServersJson(token, serverName);

    public string GenerateLoopbackHttp(string token) =>
        JsonSerializer.Serialize(
            new
            {
                url = options.LoopbackEndpoint.ToString(),
                headers = new { Authorization = $"Bearer {token}" }
            },
            JsonOptions);

    public object CreateStdioServerEntry(string token) =>
        new
        {
            command = options.Command,
            args = options.Arguments,
            env = new Dictionary<string, string>
            {
                ["TAPAL_MCP_TOKEN"] = token
            }
        };

    private string GenerateCodexToml(string token, string serverName)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Tapal MCP begin");
        builder.AppendLine($"[mcp_servers.{serverName}]");
        builder.AppendLine($"command = \"{EscapeToml(options.Command)}\"");
        builder.Append("args = [");
        builder.Append(string.Join(", ", options.Arguments.Select(argument => $"\"{EscapeToml(argument)}\"")));
        builder.AppendLine("]");
        builder.AppendLine("enabled = true");
        builder.AppendLine($"[mcp_servers.{serverName}.env]");
        builder.AppendLine($"TAPAL_MCP_TOKEN = \"{EscapeToml(token)}\"");
        builder.AppendLine("# Tapal MCP end");
        return builder.ToString();
    }

    private string GenerateMcpServersJson(string token, string serverName) =>
        JsonSerializer.Serialize(
            new
            {
                mcpServers = new Dictionary<string, object>
                {
                    [serverName] = new
                    {
                        command = options.Command,
                        args = options.Arguments,
                        env = new Dictionary<string, string>
                        {
                            ["TAPAL_MCP_TOKEN"] = token
                        }
                    }
                }
            },
            JsonOptions);

    private static string GenerateBridgeNotice(McpConfigTarget target) =>
        target == McpConfigTarget.OllamaDesktop
            ? "Ollama Desktop does not currently provide a native MCP host config file. Connect Tapal through LM Studio or another Ollama MCP bridge/client."
            : "The ollama CLI does not currently read MCP server config directly. Connect Tapal through an Ollama MCP bridge/client.";

    private static string EscapeToml(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
