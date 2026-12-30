using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Tapal.Core.Security;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class McpClientRevalidationTests
{
    private const string SecretName = "tapal.mcp.clients.v1";

    [Fact]
    public async Task Revalidation_is_read_only_and_preserves_Authenticate_LastSeen_telemetry()
    {
        var store = new CountingStore();
        var registry = new SecretStoreMcpClientRegistry(store);
        var registration = await registry.RegisterAsync("Read-only admission", McpClientPolicyPreset.ReadOnly, default);
        Assert.Null((await registry.RevalidateAsync(registration.Token, default))!.LastSeenAt);
        Assert.Equal(1, store.Saves);
        var authenticated = await registry.AuthenticateAsync(registration.Token, default);
        Assert.NotNull(authenticated!.LastSeenAt);
        Assert.Equal(2, store.Saves);
        var hash = Hash(store.Value!);
        var current = await registry.RevalidateAsync(registration.Token, default);
        Assert.Equal(authenticated.LastSeenAt, current!.LastSeenAt);
        Assert.Equal(hash, Hash(store.Value!));
        Assert.Equal(2, store.Saves);
    }

    [Fact]
    public async Task Revalidation_observes_independent_revoke_without_an_additional_save()
    {
        var store = new CountingStore();
        var first = new SecretStoreMcpClientRegistry(store);
        var registration = await first.RegisterAsync("Revoke", McpClientPolicyPreset.ReadOnly, default);
        Assert.NotNull(await first.RevalidateAsync(registration.Token, default));
        await new SecretStoreMcpClientRegistry(store).RevokeAsync(registration.Client.Id, default);
        var saves = store.Saves;
        Assert.Null(await first.RevalidateAsync(registration.Token, default));
        Assert.Equal(saves, store.Saves);
    }

    [Fact]
    public async Task Revalidation_returns_current_policy_including_confirmation_and_rate_values()
    {
        var store = new CountingStore();
        var registry = new SecretStoreMcpClientRegistry(store);
        var registration = await registry.RegisterAsync("Policy", McpClientPolicyPreset.SendAllowed, default);
        var original = await registry.AuthenticateAsync(registration.Token, default);
        var array = JsonNode.Parse(store.Value!)!.AsArray();
        var row = array.Single()!;
        row["permissions"] = new JsonArray("ReadMail");
        row["sendActions"] = "ConfirmInApp";
        row["destructiveActions"] = "Deny";
        row["requestsPerMinute"] = 7;
        store.Value = array.ToJsonString(); // Fixture models a separately published supported policy snapshot.
        var current = await registry.RevalidateAsync(registration.Token, default);
        Assert.NotSame(original, current);
        Assert.Equal(original!.Id, current!.Id);
        Assert.True(current.Policy.Can(AgentPermission.ReadMail));
        Assert.False(current.Policy.Can(AgentPermission.SendMail));
        Assert.Equal(SendActionMode.ConfirmInApp, current.Policy.SendActions);
        Assert.Equal(DestructiveActionMode.Deny, current.Policy.DestructiveActions);
        Assert.Equal(7, current.Policy.RequestsPerMinute);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("not-a-registered-token")]
    public async Task Missing_or_unknown_tokens_are_not_revalidated(string? token)
    {
        var store = new CountingStore();
        var registry = new SecretStoreMcpClientRegistry(store);
        await registry.RegisterAsync("Other", McpClientPolicyPreset.ReadOnly, default);
        Assert.Null(await registry.RevalidateAsync(token, default));
        Assert.Equal(1, store.Saves);
    }

    [Fact]
    public async Task Read_failure_and_cancellation_never_publish_or_use_an_earlier_client()
    {
        var store = new CountingStore();
        var registry = new SecretStoreMcpClientRegistry(store);
        var registration = await registry.RegisterAsync("Failure", McpClientPolicyPreset.ReadOnly, default);
        Assert.NotNull(await registry.RevalidateAsync(registration.Token, default));
        store.FailRead = true;
        await Assert.ThrowsAsync<IOException>(() => registry.RevalidateAsync(registration.Token, default));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.RevalidateAsync(registration.Token, cancelled.Token));
        Assert.Equal(1, store.Saves);
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class CountingStore : ISecretStore
    {
        public string? Value { get; set; }
        public int Saves { get; private set; }
        public bool FailRead { get; set; }
        public Task<string?> ReadAsync(string name, CancellationToken ct) =>
            FailRead ? throw new IOException("Synthetic unreadable registry") : Task.FromResult(Value);
        public Task SaveAsync(string name, string value, CancellationToken ct) { Value = value; Saves++; return Task.CompletedTask; }
        public Task DeleteAsync(string name, CancellationToken ct) { Value = null; return Task.CompletedTask; }
    }
}
