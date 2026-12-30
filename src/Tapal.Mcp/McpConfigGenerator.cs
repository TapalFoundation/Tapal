using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
    Uri LoopbackEndpoint)
{
    public string? DevelopmentRootDirectory { get; init; }
}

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
    private const int MaxTokenCharacters = 4096;
    private const int MaxCommandCharacters = 32 * 1024;
    private const int MaxArgumentCount = 128;
    private const int MaxArgumentCharacters = 16 * 1024;
    private const int MaxTotalArgumentCharacters = 128 * 1024;
    private const int MaxServerNameCharacters = 128;
    private const int MaxLoopbackEndpointCharacters = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly McpConfigGeneratorOptions options;
    private readonly string loopbackEndpointText;

    public McpConfigGenerator(McpConfigGeneratorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var developmentRootDirectory = options.DevelopmentRootDirectory;
        if (developmentRootDirectory is not null)
        {
            if (developmentRootDirectory.Length > MaxCommandCharacters)
                throw new ArgumentException("MCP development directory exceeds the 32,768-character limit.", nameof(options));
            ArgumentException.ThrowIfNullOrWhiteSpace(developmentRootDirectory);
            RequireWellFormedUnicode(developmentRootDirectory, nameof(options));
            if (developmentRootDirectory.Contains('\0') || !Path.IsPathFullyQualified(developmentRootDirectory))
                throw new ArgumentException("MCP development directory must be an absolute path without null characters.", nameof(options));
        }
        ArgumentNullException.ThrowIfNull(options.Command);
        if (options.Command.Length > MaxCommandCharacters)
            throw new ArgumentException("MCP command exceeds the 32,768-character limit.", nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        ArgumentNullException.ThrowIfNull(options.Arguments);
        ArgumentNullException.ThrowIfNull(options.LoopbackEndpoint);
        var argumentCount = options.Arguments.Count;
        if (argumentCount < 0 || argumentCount > MaxArgumentCount)
            throw new ArgumentException("MCP command arguments exceed the 128-item limit.", nameof(options));
        if (options.LoopbackEndpoint.OriginalString.Length > MaxLoopbackEndpointCharacters)
            throw new ArgumentException("MCP loopback endpoint exceeds the 4,096-character limit.", nameof(options));

        RequireWellFormedUnicode(options.Command, nameof(options));
        var arguments = new string[argumentCount];
        var totalArgumentCharacters = 0;
        for (var index = 0; index < arguments.Length; index++)
        {
            var argument = options.Arguments[index] ??
                throw new ArgumentException("MCP command arguments cannot contain null.", nameof(options));
            if (argument.Length > MaxArgumentCharacters ||
                totalArgumentCharacters > MaxTotalArgumentCharacters - argument.Length)
                throw new ArgumentException(
                    "MCP command arguments exceed 16,384 characters per item or 131,072 characters total.",
                    nameof(options));
            RequireWellFormedUnicode(argument, nameof(options));
            arguments[index] = argument;
            totalArgumentCharacters += argument.Length;
        }

        var endpointText = options.LoopbackEndpoint.ToString();
        if (endpointText.Length > MaxLoopbackEndpointCharacters)
            throw new ArgumentException("MCP loopback endpoint exceeds the 4,096-character limit.", nameof(options));

        this.options = options with { Arguments = arguments, DevelopmentRootDirectory = developmentRootDirectory };
        loopbackEndpointText = endpointText;
    }

    public IReadOnlyList<McpConfigTargetProfile> GetProfiles(string homeDirectory)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            return [];
        ArgumentException.ThrowIfNullOrWhiteSpace(homeDirectory);

        McpConfigTargetProfile[] profiles =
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

        // This is the macOS Claude Desktop location, not a portable home-relative path.
        return profiles
            .Where(profile => profile.Target != McpConfigTarget.ClaudeDesktop || OperatingSystem.IsMacOS())
            .ToArray();
    }

    public string Generate(
        McpConfigTarget target,
        string token,
        string serverName = "tapal")
    {
        if (target is McpConfigTarget.OllamaDesktop or McpConfigTarget.OllamaCli)
            return GenerateBridgeNotice(target);

        RequireFiniteToken(token);
        if (string.IsNullOrEmpty(serverName) ||
            serverName.Length > MaxServerNameCharacters ||
            serverName.Any(character => !IsBareTomlKeyCharacter(character)))
            throw new ArgumentException("The MCP server name must be a TOML bare key of at most 128 characters.", nameof(serverName));

        return target switch
        {
            McpConfigTarget.CodexDesktop or McpConfigTarget.CodexTerminal =>
                GenerateCodexToml(token, serverName),
            McpConfigTarget.ClaudeCodeDesktop or McpConfigTarget.ClaudeCodeTerminal or
                McpConfigTarget.ClaudeDesktop or McpConfigTarget.AntigravityDesktop or
                McpConfigTarget.AntigravityCli or McpConfigTarget.LmStudio =>
                GenerateMcpServersJson(token, serverName),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target,
                "This MCP configuration target is unknown.")
        };
    }

    public string GenerateLoopbackHttp(string token)
    {
        RequireFiniteToken(token);
        return new JsonObject
        {
            ["url"] = loopbackEndpointText,
            ["headers"] = new JsonObject
            {
                ["Authorization"] = $"Bearer {token}"
            }
        }.ToJsonString(JsonOptions);
    }

    public JsonObject CreateStdioServerEntry(string token)
    {
        RequireFiniteToken(token);
        return new JsonObject
        {
            ["command"] = options.Command,
            ["args"] = new JsonArray(
                options.Arguments.Select(argument => (JsonNode?)JsonValue.Create(argument)).ToArray()),
            ["env"] = CreateStdioEnvironment(token)
        };
    }

    private JsonObject CreateStdioEnvironment(string token)
    {
        var environment = new JsonObject { ["TAPAL_MCP_TOKEN"] = token };
        if (options.DevelopmentRootDirectory is { } rootDirectory)
            environment["TAPAL_HOME"] = rootDirectory;
        return environment;
    }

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
        foreach (var entry in CreateStdioEnvironment(token))
            builder.AppendLine($"{entry.Key} = \"{EscapeToml(entry.Value!.GetValue<string>())}\"");
        builder.AppendLine("# Tapal MCP end");
        return builder.ToString();
    }

    private string GenerateMcpServersJson(string token, string serverName) =>
        new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [serverName] = CreateStdioServerEntry(token)
            }
        }.ToJsonString(JsonOptions);

    private static string GenerateBridgeNotice(McpConfigTarget target) =>
        target == McpConfigTarget.OllamaDesktop
            ? "Ollama Desktop does not currently provide a native MCP host config file. Connect Tapal through LM Studio or another Ollama MCP bridge/client."
            : "The ollama CLI does not currently read MCP server config directly. Connect Tapal through an Ollama MCP bridge/client.";

    private static bool IsBareTomlKeyCharacter(char value) =>
        value is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_';

    internal static void RequireFiniteToken(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (token.Length > MaxTokenCharacters)
            throw new ArgumentException("MCP configuration token exceeds the 4,096-character limit.", nameof(token));
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        RequireWellFormedUnicode(token, nameof(token));
    }

    private static void RequireWellFormedUnicode(string value, string parameterName)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (char.IsHighSurrogate(value[index]))
            {
                if (index + 1 >= value.Length || !char.IsLowSurrogate(value[index + 1]))
                    throw new ArgumentException("MCP configuration text contains invalid Unicode.", parameterName);
                index++;
            }
            else if (char.IsLowSurrogate(value[index]))
            {
                throw new ArgumentException("MCP configuration text contains invalid Unicode.", parameterName);
            }
        }
    }

    private static string EscapeToml(string value)
    {
        var escaped = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            switch (character)
            {
                case '\\': escaped.Append("\\\\"); break;
                case '"': escaped.Append("\\\""); break;
                case '\b': escaped.Append("\\b"); break;
                case '\t': escaped.Append("\\t"); break;
                case '\n': escaped.Append("\\n"); break;
                case '\f': escaped.Append("\\f"); break;
                case '\r': escaped.Append("\\r"); break;
                default:
                    if (character < ' ' || character == '\u007f')
                    {
                        escaped.Append("\\u").Append(((int)character).ToString("X4"));
                    }
                    else
                    {
                        escaped.Append(character);
                    }
                    break;
            }
        }
        return escaped.ToString();
    }
}
