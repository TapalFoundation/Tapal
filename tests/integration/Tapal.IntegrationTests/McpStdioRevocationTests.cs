using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json.Nodes;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed partial class McpStdioSmokeTests
{
    private const string RegistrySecretName = "tapal.mcp.clients.v1";

    [Fact]
    public async Task Same_sdk_session_denies_after_revoke_and_reallow_while_other_clients_stay_usable()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-revoke-").FullName;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = timeout.Token;
            var platform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(platform, true, ct);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync("Revoked SDK", McpClientPolicyPreset.ReadOnly, ct);
            var other = await registry.RegisterAsync("Other SDK", McpClientPolicyPreset.ReadOnly, ct);
            await using var client = await ConnectRevocationClientAsync(home, registration.Token, ct);
            await AssertAllowedAccountsAsync(client, ct);
            var independent = new SecretStoreMcpClientRegistry(new LocalDevelopmentPlatformServices(home).SecretStore);
            await independent.RevokeAsync(registration.Client.Id, ct);
            Assert.Null(await new SecretStoreMcpClientRegistry(new LocalDevelopmentPlatformServices(home).SecretStore)
                .AuthenticateAsync(registration.Token, ct));
            await AssertRegistrationDeniedAsync(client, McpSdkStdioServer.InvalidRegistrationMessage, ct);
            await SavePermissionAsync(platform, false, ct);
            await AssertRegistrationDeniedAsync(client, HelperAccessAdmission.PausedMessage, ct);
            await SavePermissionAsync(platform, true, ct);
            await AssertRegistrationDeniedAsync(client, McpSdkStdioServer.InvalidRegistrationMessage, ct);
            await using var otherClient = await ConnectRevocationClientAsync(home, other.Token, ct);
            await AssertAllowedAccountsAsync(otherClient, ct);
            var added = await independent.RegisterAsync("New SDK", McpClientPolicyPreset.ReadOnly, ct);
            await using var addedClient = await ConnectRevocationClientAsync(home, added.Token, ct);
            await AssertAllowedAccountsAsync(addedClient, ct);
        }
        finally { DeleteSyntheticProfile(home); }
    }

    [Fact]
    public async Task Same_sdk_session_passes_refreshed_scopes_to_the_real_executor()
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-policy-").FullName;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var platform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(platform, true, ct);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync("Scope refresh", McpClientPolicyPreset.ReadOnly, ct);
            await using var client = await ConnectRevocationClientAsync(home, registration.Token, ct);
            await AssertAllowedAccountsAsync(client, ct);
            var store = (ISecretRegistryTransactionProvider)new LocalDevelopmentPlatformServices(home).SecretStore;
            await using (var tx = await store.AcquireRegistryAsync(ct))
            {
                var array = JsonNode.Parse((await tx.ReadAsync(ct))!)!.AsArray();
                array.Single()!["permissions"] = new JsonArray("ReadCalendar");
                await tx.PublishAsync(array.ToJsonString(), ct);
            }
            var listedTools = await client.ListToolsAsync(cancellationToken: ct);
            Assert.DoesNotContain(listedTools, t => t.Name == "mail_accounts");
            Assert.Contains(listedTools, t => t.Name == "calendar_list");
            var denied = await client.CallToolAsync("mail_accounts", cancellationToken: ct);
            Assert.True(denied.IsError);
            Assert.Contains(denied.Content.OfType<TextContentBlock>(), block => block.Text == "Client cannot read mail.");
            Assert.False(denied.StructuredContent!.Value.TryGetProperty("accounts", out _));
        }
        finally { DeleteSyntheticProfile(home); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_sdk_session_fails_closed_when_registry_is_removed_or_unreadable(bool malformed)
    {
        var home = Directory.CreateTempSubdirectory("tapal-mcp-stdio-registry-failure-").FullName;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var platform = new LocalDevelopmentPlatformServices(home);
            await SavePermissionAsync(platform, true, ct);
            var registry = new SecretStoreMcpClientRegistry(platform.SecretStore);
            var registration = await registry.RegisterAsync("Storage failure", McpClientPolicyPreset.ReadOnly, ct);
            await using var client = await ConnectRevocationClientAsync(home, registration.Token, ct);
            await AssertAllowedAccountsAsync(client, ct);
            if (malformed)
            {
                await using var tx = await ((ISecretRegistryTransactionProvider)platform.SecretStore).AcquireRegistryAsync(ct);
                await tx.PublishAsync("synthetic-private-registry-marker-invalid-json", ct);
            }
            else
            {
                var registryPath = Path.Combine(
                    platform.Paths.ConfigDirectory,
                    "secrets",
                    $"{Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(RegistrySecretName))}.secret");
                Assert.True(File.Exists(registryPath));
                File.Delete(registryPath);
            }
            await AssertRegistrationDeniedAsync(client, malformed ? McpSdkStdioServer.RegistryUnavailableMessage : McpSdkStdioServer.InvalidRegistrationMessage, ct);
        }
        finally { DeleteSyntheticProfile(home); }
    }

    private static async Task<McpClient> ConnectRevocationClientAsync(string home, string token, CancellationToken ct) =>
        await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "Tapal revocation integration",
            Command = DotNetHostPath(), Arguments = [ResolveTapalAppAssembly(), "--mcp-stdio"],
            WorkingDirectory = RepositoryRoot(), ShutdownTimeout = TimeSpan.FromSeconds(5),
            EnvironmentVariables = new Dictionary<string, string?> { ["TAPAL_HOME"] = home, ["TAPAL_MCP_TOKEN"] = token }
        }, loggerFactory: null), new McpClientOptions { InitializationTimeout = TimeSpan.FromSeconds(20) }, cancellationToken: ct);

    private static async Task AssertRegistrationDeniedAsync(McpClient client, string message, CancellationToken ct)
    {
        var list = await Assert.ThrowsAnyAsync<McpException>(async () => await client.ListToolsAsync(cancellationToken: ct));
        Assert.Contains(message, list.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-private-registry-marker", list.Message, StringComparison.Ordinal);
        var call = await client.CallToolAsync("mail_accounts", cancellationToken: ct);
        Assert.True(call.IsError);
        Assert.Null(call.StructuredContent);
        Assert.Contains(call.Content.OfType<TextContentBlock>(), block => block.Text == message);
        Assert.DoesNotContain(call.Content.OfType<TextContentBlock>(), block => block.Text.Contains("synthetic-private-registry-marker", StringComparison.Ordinal));
    }
}
