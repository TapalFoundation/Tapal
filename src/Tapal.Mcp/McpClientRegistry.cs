using System.Security.Cryptography;
using System.Text;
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

    // Read current registration/policy without publishing LastSeen telemetry.
    Task<AgentClient?> RevalidateAsync(string? token, CancellationToken cancellationToken);

    Task RevokeAsync(
        string clientId,
        CancellationToken cancellationToken);
}

public sealed partial class SecretStoreMcpClientRegistry : IMcpClientRegistry
{
    private const string SecretName = SecretRegistryStorage.Name;

    private readonly ISecretStore secretStore;
    private readonly SemaphoreSlim gate = new(1, 1);

    public SecretStoreMcpClientRegistry(ISecretStore secretStore)
    {
        ArgumentNullException.ThrowIfNull(secretStore);
        this.secretStore = secretStore;
    }

    public async Task<McpClientRegistrationResult> RegisterAsync(
        string displayName,
        McpClientPolicyPreset preset,
        CancellationToken cancellationToken)
    {
        McpClientRegistryLimits.RequireRegistrationName(displayName);
        McpClientRegistryLimits.RequireRegistrationPreset(preset);
        var safeDisplayName = string.IsNullOrWhiteSpace(displayName)
            ? "Agent"
            : displayName.Trim();
        AgentClient client;
        string token;

        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var transaction = await AcquireSupportedBackendTransactionAsync(cancellationToken);
            var clients = (await LoadAsync(transaction, cancellationToken)).ToList();
            // Revoked records are retained. Refuse a full/unsupported registry
            // before issuing a new pass or requesting any registry publication.
            McpClientRegistryLimits.RequireRegistrationCapacity(clients.Count);
            var clientId = $"agent-{Guid.NewGuid():N}";
            token = GenerateToken();
            client = new AgentClient(
                Id: clientId,
                DisplayName: safeDisplayName,
                TokenHash: HashToken(token),
                Policy: McpClientPolicies.Create(preset, clientId, safeDisplayName),
                CreatedAt: DateTimeOffset.UtcNow,
                RevokedAt: null);
            clients.Add(client);
            await SaveAsync(transaction, clients, cancellationToken);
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
            await using var transaction = await AcquireSupportedBackendTransactionAsync(cancellationToken);
            return await LoadAsync(transaction, cancellationToken);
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
        if (token is null || token.Length > McpClientRegistryLimits.MaximumTokenUnits ||
            string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var transaction = await AcquireSupportedBackendTransactionAsync(cancellationToken);
            var clients = (await LoadAsync(transaction, cancellationToken)).ToList();
            var index = clients.FindIndex(client =>
                client.RevokedAt is null && TokenMatches(client.TokenHash, token));
            if (index < 0)
            {
                return null;
            }

            var updated = clients[index] with { LastSeenAt = DateTimeOffset.UtcNow };
            clients[index] = updated;
            await SaveAsync(transaction, clients, cancellationToken);
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<AgentClient?> RevalidateAsync(
        string? token,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (token is null || token.Length > McpClientRegistryLimits.MaximumTokenUnits ||
            string.IsNullOrWhiteSpace(token)) return null;

        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var transaction = await AcquireSupportedBackendTransactionAsync(cancellationToken);
            var clients = await LoadAsync(transaction, cancellationToken);
            return clients.FirstOrDefault(client =>
                client.RevokedAt is null && TokenMatches(client.TokenHash, token));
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
            await using var transaction = await AcquireSupportedBackendTransactionAsync(cancellationToken);
            var clients = (await LoadAsync(transaction, cancellationToken)).ToList();
            var index = clients.FindIndex(client => client.Id == clientId);
            if (index >= 0 && clients[index].RevokedAt is null)
            {
                clients[index] = clients[index] with { RevokedAt = DateTimeOffset.UtcNow };
                await SaveAsync(transaction, clients, cancellationToken);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // Staged backend migration: only an explicit provider capability grants shared
    // ownership. Non-capable native backends still use the historical instance gate;
    // that legacy path does NOT protect against other wrappers/processes (A10 open).
    // Never fall back after a capable backend rejects admission or publication.
    private async ValueTask<ISecretRegistryTransaction?> AcquireSupportedBackendTransactionAsync(
        CancellationToken cancellationToken) =>
        secretStore is ISecretRegistryTransactionProvider provider
            ? (await provider.AcquireRegistryAsync(cancellationToken)) ??
                throw new InvalidOperationException("The secret provider did not establish registry ownership.")
            : null;

    private async Task<IReadOnlyList<AgentClient>> LoadAsync(
        ISecretRegistryTransaction? transaction,
        CancellationToken cancellationToken) =>
        StrictMcpClientRegistryCodec.Read(transaction is not null
            ? await transaction.ReadAsync(cancellationToken)
            : await secretStore.ReadAsync(SecretName, cancellationToken));

    private Task SaveAsync(
        ISecretRegistryTransaction? transaction,
        IReadOnlyList<AgentClient> clients,
        CancellationToken cancellationToken)
    {
        var value = StrictMcpClientRegistryCodec.Write(clients);
        return transaction is not null
            ? transaction.PublishAsync(value, cancellationToken)
            : secretStore.SaveAsync(SecretName, value, cancellationToken);
    }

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

}
