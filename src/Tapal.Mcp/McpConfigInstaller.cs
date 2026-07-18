using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tapal.Mcp;

public sealed record McpConfigInstallResult(
    McpConfigTarget Target,
    string DisplayName,
    bool IsInstalled,
    string Detail,
    string? Path,
    IReadOnlyList<McpConfigFileOperation>? Operations = null);

public sealed record McpConfigFileOperation(
    string Path,
    bool ExistedBefore,
    string? OriginalContent,
    string UpdatedContent,
    string SanitizedPreview);

public sealed record McpConfigDryRunResult(
    McpConfigTarget Target,
    string DisplayName,
    bool CanInstall,
    string Detail,
    string? Path,
    IReadOnlyList<McpConfigFileOperation> Operations);

public sealed record McpConfigRollbackResult(
    bool Succeeded,
    string Detail,
    IReadOnlyList<string> Paths);

public sealed class McpConfigInstaller
{
    private const string ServerName = "tapal";
    private const string TapalBlockPattern = @"(?s)# Tapal MCP begin.*?# Tapal MCP end\s*";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly McpConfigGenerator generator;
    private readonly string homeDirectory;
    private IReadOnlyList<McpConfigFileOperation> lastAppliedOperations = [];

    public McpConfigInstaller(McpConfigGenerator generator, string? homeDirectory = null)
    {
        this.generator = generator;
        this.homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
    }

    public IReadOnlyList<McpConfigTargetProfile> Profiles => generator.GetProfiles(homeDirectory);

    public async Task<IReadOnlyList<McpConfigDryRunResult>> PreviewAllAsync(
        string token,
        CancellationToken cancellationToken)
    {
        var results = new List<McpConfigDryRunResult>();
        foreach (var profile in Profiles)
        {
            results.Add(await PreviewAsync(profile.Target, token, cancellationToken));
        }

        return results;
    }

    public async Task<McpConfigDryRunResult> PreviewAsync(
        McpConfigTarget target,
        string token,
        CancellationToken cancellationToken)
    {
        var profile = Profiles.First(item => item.Target == target);
        if (!profile.IsAutomatic || profile.InstallMode == McpConfigInstallMode.BridgeRequired)
        {
            return new McpConfigDryRunResult(
                target,
                profile.DisplayName,
                false,
                profile.Description,
                null,
                []);
        }

        try
        {
            var operations = profile.InstallMode switch
            {
                McpConfigInstallMode.TomlFile =>
                    [await CreateTomlOperationAsync(profile.ConfigPath, token, cancellationToken)],
                McpConfigInstallMode.AntigravityCliPlugin =>
                    await CreateAntigravityCliPluginOperationsAsync(profile.ConfigPath, token, cancellationToken),
                _ =>
                    [await CreateJsonOperationAsync(profile.ConfigPath, token, cancellationToken)]
            };

            return new McpConfigDryRunResult(
                target,
                profile.DisplayName,
                true,
                $"{operations.Count} file change(s) ready. {profile.RestartHint}",
                profile.ConfigPath,
                operations);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return new McpConfigDryRunResult(
                target,
                profile.DisplayName,
                false,
                exception.Message,
                profile.ConfigPath,
                []);
        }
    }

    public async Task<IReadOnlyList<McpConfigInstallResult>> InstallAllAsync(
        string token,
        CancellationToken cancellationToken)
    {
        var previews = await PreviewAllAsync(token, cancellationToken);
        var operations = previews.SelectMany(preview => preview.Operations).ToArray();
        try
        {
            await ApplyOperationsAsync(operations, cancellationToken);
            lastAppliedOperations = operations;

            return previews
                .Select(preview => new McpConfigInstallResult(
                    preview.Target,
                    preview.DisplayName,
                    preview.CanInstall,
                    preview.Detail,
                    preview.Path,
                    preview.Operations))
                .ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await RollbackOperationsAsync(operations, CancellationToken.None);
            lastAppliedOperations = [];
            return previews
                .Select(preview => new McpConfigInstallResult(
                    preview.Target,
                    preview.DisplayName,
                    false,
                    $"Install failed and rollback was attempted: {exception.Message}",
                    preview.Path,
                    preview.Operations))
                .ToArray();
        }
    }

    public async Task<McpConfigInstallResult> InstallAsync(
        McpConfigTarget target,
        string token,
        CancellationToken cancellationToken)
    {
        var preview = await PreviewAsync(target, token, cancellationToken);

        try
        {
            if (!preview.CanInstall)
            {
                return new McpConfigInstallResult(
                    target,
                    preview.DisplayName,
                    false,
                    preview.Detail,
                    preview.Path,
                    preview.Operations);
            }

            await ApplyOperationsAsync(preview.Operations, cancellationToken);
            lastAppliedOperations = preview.Operations;
            return new McpConfigInstallResult(
                target,
                preview.DisplayName,
                true,
                preview.Detail,
                preview.Path,
                preview.Operations);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            await RollbackOperationsAsync(preview.Operations, CancellationToken.None);
            lastAppliedOperations = [];
            return new McpConfigInstallResult(
                target,
                preview.DisplayName,
                false,
                $"Install failed and rollback was attempted: {exception.Message}",
                preview.Path,
                preview.Operations);
        }
    }

    public async Task<McpConfigRollbackResult> RollbackLastInstallAsync(
        CancellationToken cancellationToken)
    {
        if (lastAppliedOperations.Count == 0)
        {
            return new McpConfigRollbackResult(false, "No applied MCP config install is available to roll back.", []);
        }

        await RollbackOperationsAsync(lastAppliedOperations, cancellationToken);
        var paths = lastAppliedOperations.Select(operation => operation.Path).Distinct(StringComparer.Ordinal).ToArray();
        lastAppliedOperations = [];
        return new McpConfigRollbackResult(true, $"Rolled back {paths.Length} MCP config file(s).", paths);
    }

    private async Task<McpConfigFileOperation> CreateTomlOperationAsync(
        string path,
        string token,
        CancellationToken cancellationToken)
    {
        var existedBefore = File.Exists(path);
        var existing = existedBefore
            ? await File.ReadAllTextAsync(path, cancellationToken)
            : string.Empty;
        var block = generator.Generate(McpConfigTarget.CodexTerminal, token, ServerName).TrimEnd();
        var updated = Regex.IsMatch(existing, TapalBlockPattern, RegexOptions.CultureInvariant)
            ? Regex.Replace(existing, TapalBlockPattern, block + Environment.NewLine, RegexOptions.CultureInvariant)
            : string.IsNullOrWhiteSpace(existing)
                ? block + Environment.NewLine
                : existing.TrimEnd() + Environment.NewLine + Environment.NewLine + block + Environment.NewLine;
        return CreateOperation(path, existedBefore, existing, updated, token);
    }

    private async Task<McpConfigFileOperation> CreateJsonOperationAsync(
        string path,
        string token,
        CancellationToken cancellationToken)
    {
        var existedBefore = File.Exists(path);
        var root = await ReadJsonObjectAsync(path, cancellationToken);
        UpsertMcpServer(root, token);
        return CreateOperation(
            path,
            existedBefore,
            existedBefore ? await File.ReadAllTextAsync(path, cancellationToken) : string.Empty,
            root.ToJsonString(JsonOptions) + Environment.NewLine,
            token);
    }

    private async Task<IReadOnlyList<McpConfigFileOperation>> CreateAntigravityCliPluginOperationsAsync(
        string mcpConfigPath,
        string token,
        CancellationToken cancellationToken)
    {
        var pluginDirectory = Path.GetDirectoryName(mcpConfigPath) ?? homeDirectory;
        var pluginJsonPath = Path.Combine(pluginDirectory, "plugin.json");
        var pluginJson = new JsonObject
        {
            ["name"] = "tapal-mcp",
            ["displayName"] = "Tapal Mail MCP",
            ["version"] = "0.1.0",
            ["description"] = "Connects Antigravity CLI agents to the local Tapal mail client."
        };
        return
        [
            CreateOperation(
                pluginJsonPath,
                File.Exists(pluginJsonPath),
                File.Exists(pluginJsonPath) ? await File.ReadAllTextAsync(pluginJsonPath, cancellationToken) : string.Empty,
                pluginJson.ToJsonString(JsonOptions) + Environment.NewLine,
                token),
            await CreateJsonOperationAsync(mcpConfigPath, token, cancellationToken)
        ];
    }

    private static McpConfigFileOperation CreateOperation(
        string path,
        bool existedBefore,
        string existing,
        string updated,
        string token) =>
        new(
            path,
            existedBefore,
            existedBefore ? existing : null,
            updated,
            RedactSecret(updated, token));

    private static string RedactSecret(string value, string token) =>
        string.IsNullOrEmpty(token)
            ? value
            : value.Replace(token, "<redacted-token>", StringComparison.Ordinal);

    private async Task ApplyOperationsAsync(
        IReadOnlyList<McpConfigFileOperation> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(operation.Path) ?? homeDirectory);
            await File.WriteAllTextAsync(operation.Path, operation.UpdatedContent, cancellationToken);
        }
    }

    private static async Task RollbackOperationsAsync(
        IReadOnlyList<McpConfigFileOperation> operations,
        CancellationToken cancellationToken)
    {
        foreach (var operation in operations.Reverse())
        {
            if (operation.ExistedBefore)
            {
                await File.WriteAllTextAsync(operation.Path, operation.OriginalContent ?? string.Empty, cancellationToken);
            }
            else if (File.Exists(operation.Path))
            {
                File.Delete(operation.Path);
            }
        }
    }

    private async Task<JsonObject> ReadJsonObjectAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return JsonNode.Parse(text) as JsonObject
            ?? throw new JsonException("MCP config root must be a JSON object.");
    }

    private void UpsertMcpServer(JsonObject root, string token)
    {
        if (root["mcpServers"] is not JsonObject mcpServers)
        {
            mcpServers = [];
            root["mcpServers"] = mcpServers;
        }

        mcpServers[ServerName] = JsonSerializer.SerializeToNode(
            generator.CreateStdioServerEntry(token),
            JsonOptions);
    }
}
