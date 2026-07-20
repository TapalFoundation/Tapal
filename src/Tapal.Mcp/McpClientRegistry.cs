using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Security;
using Tapal.Platform;

namespace Tapal.Mcp;

public sealed record McpClientRegistrationResult(
    AgentClient Client,
    string Token,
    string TokenPreview);

public interface IMcpClientRegistry
{
    Task<McpClientRegistrationResult> RegisterAsync(
        string displayName,
        McpClientPolicyPreset preset,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AgentClient>> ListAsync(CancellationToken cancellationToken);

    Task<AgentClient?> AuthenticateAsync(
        string? token,
        CancellationToken cancellationToken);

    Task RevokeAsync(
        string clientId,
        CancellationToken cancellationToken);
}

public sealed partial class SecretStoreMcpClientRegistry : IMcpClientRegistry
{
    private const string SecretName = "tapal.mcp.clients.v1";

    private readonly ISecretStore secretStore;
    private readonly SemaphoreSlim gate = new(1, 1);

    public SecretStoreMcpClientRegistry(ISecretStore secretStore)
    {
        this.secretStore = secretStore;
    }

    public async Task<McpClientRegistrationResult> RegisterAsync(
        string displayName,
        McpClientPolicyPreset preset,
        CancellationToken cancellationToken)
    {
        var safeDisplayName = string.IsNullOrWhiteSpace(displayName)
            ? "Agent"
            : displayName.Trim();
        var clientId = $"agent-{Guid.NewGuid():N}";
        var token = GenerateToken();
        var client = new AgentClient(
            Id: clientId,
            DisplayName: safeDisplayName,
            TokenHash: HashToken(token),
            Policy: McpClientPolicies.Create(preset, clientId, safeDisplayName),
            CreatedAt: DateTimeOffset.UtcNow,
            RevokedAt: null);

        await gate.WaitAsync(cancellationToken);
        try
        {
            var clients = (await LoadAsync(cancellationToken)).ToList();
            clients.Add(client);
            await SaveAsync(clients, cancellationToken);
        }
        finally
        {
            gate.Release();
        }

        return new McpClientRegistrationResult(client, token, PreviewToken(token));
    }

    public async Task<IReadOnlyList<AgentClient>> ListAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await LoadAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AgentClient?> AuthenticateAsync(
        string? token,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var clients = (await LoadAsync(cancellationToken)).ToList();
            var index = clients.FindIndex(client =>
                client.RevokedAt is null && TokenMatches(client.TokenHash, token));
            if (index < 0)
            {
                return null;
            }

            var updated = clients[index] with { LastSeenAt = DateTimeOffset.UtcNow };
            clients[index] = updated;
            await SaveAsync(clients, cancellationToken);
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RevokeAsync(
        string clientId,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var clients = (await LoadAsync(cancellationToken)).ToList();
            var index = clients.FindIndex(client => client.Id == clientId);
            if (index >= 0 && clients[index].RevokedAt is null)
            {
                clients[index] = clients[index] with { RevokedAt = DateTimeOffset.UtcNow };
                await SaveAsync(clients, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<AgentClient>> LoadAsync(CancellationToken cancellationToken)
    {
        var json = await secretStore.ReadAsync(SecretName, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        var storedClients = JsonSerializer.Deserialize(
            json,
            McpClientRegistryJsonSerializerContext.Default.StoredAgentClientArray) ?? [];
        return storedClients.Select(ToAgentClient).ToArray();
    }

    private Task SaveAsync(
        IReadOnlyList<AgentClient> clients,
        CancellationToken cancellationToken)
    {
        var storedClients = clients.Select(ToStoredClient).ToArray();
        return secretStore.SaveAsync(
            SecretName,
            JsonSerializer.Serialize(
                storedClients,
                McpClientRegistryJsonSerializerContext.Default.StoredAgentClientArray),
            cancellationToken);
    }

    private static AgentClient ToAgentClient(StoredAgentClient client)
    {
        var permissions = client.Permissions
            .Select(value => Enum.Parse<AgentPermission>(value))
            .ToHashSet();
        var policy = new AgentAccessPolicy(
            client.Id,
            client.DisplayName,
            permissions,
            Enum.Parse<SendActionMode>(client.SendActions),
            Enum.Parse<DestructiveActionMode>(client.DestructiveActions),
            client.RequestsPerMinute);
        return new AgentClient(
            client.Id,
            client.DisplayName,
            client.TokenHash,
            policy,
            client.CreatedAt,
            client.RevokedAt,
            client.LastSeenAt);
    }

    private static StoredAgentClient ToStoredClient(AgentClient client) =>
        new(
            client.Id,
            client.DisplayName,
            client.TokenHash,
            client.Policy.Permissions.Select(permission => permission.ToString()).Order(StringComparer.Ordinal).ToArray(),
            client.Policy.SendActions.ToString(),
            client.Policy.DestructiveActions.ToString(),
            client.Policy.RequestsPerMinute,
            client.CreatedAt,
            client.RevokedAt,
            client.LastSeenAt);

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace("+", "-", StringComparison.Ordinal)
            .Replace("/", "_", StringComparison.Ordinal);
        return $"tapal_{token}";
    }

    private static string PreviewToken(string token) =>
        token.Length <= 12 ? token : $"{token[..8]}...{token[^6..]}";

    private static string HashToken(string token)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return $"sha256:{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static bool TokenMatches(string hash, string token)
    {
        if (!hash.StartsWith("sha256:", StringComparison.Ordinal))
        {
            return false;
        }

        var expected = Convert.FromHexString(hash["sha256:".Length..]);
        var actual = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private sealed record StoredAgentClient(
        string Id,
        string DisplayName,
        string TokenHash,
        string[] Permissions,
        string SendActions,
        string DestructiveActions,
        int RequestsPerMinute,
        DateTimeOffset CreatedAt,
        DateTimeOffset? RevokedAt,
        DateTimeOffset? LastSeenAt);

    [JsonSourceGenerationOptions(
        GenerationMode = JsonSourceGenerationMode.Metadata,
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        WriteIndented = true)]
    [JsonSerializable(typeof(StoredAgentClient[]))]
    private sealed partial class McpClientRegistryJsonSerializerContext : JsonSerializerContext;
}
