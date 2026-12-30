using System.Text;
using System.Text.Json;
using Tapal.Core.Security;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave18Batch2McpUnitTests
{
    private static async Task<(McpStdioServer Server, string Token, CountingExecutor Executor, MutableAdmission Admission)>
        CreateHarnessAsync()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registration = await registry.RegisterAsync(
            "Wave 18 Protocol Harness",
            McpClientPolicyPreset.ReadOnly,
            CancellationToken.None);
        var admission = new MutableAdmission(HelperAccessPermission.Allowed);
        var executor = new CountingExecutor();
        var endpoint = new McpJsonRpcEndpoint(registry, executor, new InMemoryMcpAuditSink(), admission);
        return (new McpStdioServer(registry, endpoint, admission), registration.Token, executor, admission);
    }

    private static List<JsonDocument> ParseResponses(string rawOutput) =>
        rawOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonDocument.Parse(line))
            .ToList();

    [Fact]
    public async Task Stdio_server_refuses_invalid_token_denied_admission_and_oversized_request_line()
    {
        var (server, token, executor, admission) = await CreateHarnessAsync();

        var badTokenExit = await server.RunAsync(
            new StringReader(string.Empty),
            new StringWriter(new StringBuilder()),
            "invalid-token-value",
            CancellationToken.None);
        Assert.Equal(2, badTokenExit);

        admission.Current = HelperAccessPermission.Paused;
        var pausedExit = await server.RunAsync(
            new StringReader(string.Empty),
            new StringWriter(new StringBuilder()),
            token,
            CancellationToken.None);
        Assert.Equal(3, pausedExit);

        admission.Current = HelperAccessPermission.Allowed;
        var oversizedLine = new string('x', 1024 * 1024 + 64);
        var oversizedOutput = new StringWriter(new StringBuilder());
        var oversizedExit = await server.RunAsync(
            new StringReader(oversizedLine + "\n"),
            oversizedOutput,
            token,
            CancellationToken.None);
        Assert.Equal(4, oversizedExit);

        var parsed = ParseResponses(oversizedOutput.ToString());
        try
        {
            Assert.Single(parsed);
            Assert.Equal(-32700, parsed[0].RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Contains("1 MiB", parsed[0].RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
            Assert.Equal(0, executor.Calls);
        }
        finally
        {
            foreach (var doc in parsed) doc.Dispose();
        }
    }

    [Fact]
    public async Task Stdio_server_enforces_fresh_session_initialization_duplicate_rejects_and_clean_eof_close()
    {
        var (server, token, executor, _) = await CreateHarnessAsync();

        var initPayload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 10,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "wave18-stdio", version = "1.0" }
            }
        });
        var secondInitPayload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 11,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "wave18-stdio", version = "1.0" }
            }
        });
        var initializedNote = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized",
            @params = new { }
        });
        var readyToolsPayload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "ready-1", method = "tools/list" });

        var firstInput = string.Join('\n', [initPayload, secondInitPayload, initializedNote, readyToolsPayload]) + "\n";
        var firstOutput = new StringWriter(new StringBuilder());
        var firstExit = await server.RunAsync(new StringReader(firstInput), firstOutput, token, CancellationToken.None);
        Assert.Equal(0, firstExit);
        Assert.Equal(1, executor.Calls);

        var firstDocs = ParseResponses(firstOutput.ToString());
        try
        {
            Assert.Equal(3, firstDocs.Count);
            Assert.True(firstDocs[0].RootElement.TryGetProperty("result", out _));
            Assert.Equal(-32002, firstDocs[1].RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal("ready-1", firstDocs[2].RootElement.GetProperty("id").GetString());
            Assert.True(firstDocs[2].RootElement.TryGetProperty("result", out _));
        }
        finally
        {
            foreach (var doc in firstDocs) doc.Dispose();
        }

        // An invalid JSON-RPC request ID ("id":null) terminates the stdio ledger with exit code 5.
        var badIdPayload = """{"jsonrpc":"2.0","id":null,"method":"tools/list"}""";
        var badIdOutput = new StringWriter(new StringBuilder());
        var badIdExit = await server.RunAsync(
            new StringReader(string.Join('\n', [initPayload, initializedNote, badIdPayload, readyToolsPayload]) + "\n"),
            badIdOutput,
            token,
            CancellationToken.None);
        Assert.Equal(5, badIdExit);
        Assert.Equal(1, executor.Calls);
        var badIdDocs = ParseResponses(badIdOutput.ToString());
        try
        {
            Assert.Equal(2, badIdDocs.Count);
            Assert.True(badIdDocs[0].RootElement.TryGetProperty("result", out _));
            Assert.Equal(-32600, badIdDocs[1].RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        finally
        {
            foreach (var doc in badIdDocs) doc.Dispose();
        }

        // After EOF closes a session, a fresh session on the same client must re-initialize.
        var secondOutput = new StringWriter(new StringBuilder());
        var secondExit = await server.RunAsync(
            new StringReader(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "fresh-pre-init", method = "tools/list" }) + "\n"),
            secondOutput,
            token,
            CancellationToken.None);
        Assert.Equal(0, secondExit);
        Assert.Equal(1, executor.Calls);

        var secondDocs = ParseResponses(secondOutput.ToString());
        try
        {
            Assert.Single(secondDocs);
            Assert.Equal(-32002, secondDocs[0].RootElement.GetProperty("error").GetProperty("code").GetInt32());
        }
        finally
        {
            foreach (var doc in secondDocs) doc.Dispose();
        }
    }

    private sealed class MutableAdmission(HelperAccessPermission initial) : IMcpRequestAdmission
    {
        public HelperAccessPermission Current { get; set; } = initial;

        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Current);
    }

    private sealed class CountingExecutor : IMcpToolExecutor
    {
        public int Calls { get; private set; }

        public IReadOnlyList<McpToolDescriptor> ListTools(AgentClient client)
        {
            Calls++;
            return [];
        }

        public Task<McpToolCallResult> ExecuteAsync(AgentClient client, McpToolCall call, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(McpToolCallResult.Success("ok"));
        }
    }
}
