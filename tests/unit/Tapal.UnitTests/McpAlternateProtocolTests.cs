using System.Text;
using System.Text.Json;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class McpAlternateProtocolTests
{
    [Fact]
    public async Task Stdio_initialize_enforces_lifecycle_order_protocol_version_and_initialized_notification()
    {
        var (server, token, executor) = await CreateStdioHarnessAsync();

        var inputLines = new[]
        {
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/list" }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 2, method = "ping" }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "invalid-version",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 4,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { tools = "not-an-object" },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 5, method = "tools/list" }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 6,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 7,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 8,
                method = "tools/call",
                @params = new { name = "mail_accounts", arguments = new { } }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized",
                @params = "invalid-string-params"
            }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 9, method = "tools/list" }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                method = "notifications/initialized",
                @params = new { }
            }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 10, method = "ping" }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 11, method = "tools/list" }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 12,
                method = "tools/call",
                @params = new { name = "mail_accounts", arguments = new { } }
            })
        };

        using var input = new StringReader(string.Join('\n', inputLines) + "\n");
        using var output = new StringWriter();
        var exitCode = await server.RunAsync(input, output, token, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Equal(2, executor.Calls);

        var responses = ParseResponseLines(output.ToString());
        Assert.Equal(12, responses.Count);

        AssertError(responses[0], 1, -32002);
        AssertError(responses[1], 2, -32002);
        AssertError(responses[2], 3, -32602);
        AssertError(responses[3], 4, -32602);
        AssertError(responses[4], 5, -32002);

        Assert.Equal(6, responses[5].RootElement.GetProperty("id").GetInt32());
        Assert.Equal(
            "2025-06-18",
            responses[5].RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

        AssertError(responses[6], 7, -32002);
        AssertError(responses[7], 8, -32002);
        AssertError(responses[8], 9, -32002);

        Assert.Equal(10, responses[9].RootElement.GetProperty("id").GetInt32());
        Assert.False(responses[9].RootElement.TryGetProperty("error", out _));
        Assert.Equal(11, responses[10].RootElement.GetProperty("id").GetInt32());
        Assert.True(responses[10].RootElement.GetProperty("result").TryGetProperty("tools", out _));
        Assert.Equal(12, responses[11].RootElement.GetProperty("id").GetInt32());
        Assert.False(responses[11].RootElement.TryGetProperty("error", out _));

        foreach (var document in responses)
        {
            document.Dispose();
        }
    }

    [Fact]
    public async Task Stdio_distinguishes_string_zero_from_numeric_zero_and_rejects_negative_zero_duplicate()
    {
        var (server, token, executor) = await CreateStdioHarnessAsync();

        var inputText = string.Join('\n',
            "{\"jsonrpc\":\"2.0\",\"id\":0,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{},\"clientInfo\":{\"name\":\"agent\",\"version\":\"1.0\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":\"0\",\"method\":\"ping\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":-0,\"method\":\"tools/list\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}") + "\n";

        using var input = new StringReader(inputText);
        using var output = new StringWriter();
        var exitCode = await server.RunAsync(input, output, token, CancellationToken.None);

        Assert.Equal(5, exitCode);
        Assert.Equal(0, executor.Calls);

        var responses = ParseResponseLines(output.ToString());
        Assert.Equal(3, responses.Count);
        Assert.Equal(0, responses[0].RootElement.GetProperty("id").GetInt32());
        Assert.True(responses[0].RootElement.TryGetProperty("result", out _));
        Assert.Equal("0", responses[1].RootElement.GetProperty("id").GetString());
        Assert.True(responses[1].RootElement.TryGetProperty("result", out _));
        Assert.Equal(-32600, responses[2].RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains(
            "already used",
            responses[2].RootElement.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.Ordinal);

        foreach (var document in responses)
        {
            document.Dispose();
        }
    }

    [Fact]
    public async Task Stdio_rejects_duplicate_string_request_id_without_dispatching_tool()
    {
        var (server, token, executor) = await CreateStdioHarnessAsync();

        var inputLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "dup-init",
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "notifications/initialized" }),
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id = "dup-call", method = "tools/list" }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = "dup-call",
                method = "tools/call",
                @params = new { name = "mail_accounts", arguments = new { } }
            })
        };

        using var input = new StringReader(string.Join('\n', inputLines) + "\n");
        using var output = new StringWriter();
        var exitCode = await server.RunAsync(input, output, token, CancellationToken.None);

        Assert.Equal(5, exitCode);
        Assert.Equal(1, executor.Calls);

        var responses = ParseResponseLines(output.ToString());
        Assert.Equal(3, responses.Count);
        Assert.Equal("dup-call", responses[2].RootElement.GetProperty("id").GetString());
        Assert.Equal(-32600, responses[2].RootElement.GetProperty("error").GetProperty("code").GetInt32());

        foreach (var document in responses)
        {
            document.Dispose();
        }
    }

    [Fact]
    public async Task Stdio_enforces_1024_request_id_capacity_and_rejects_1025th_request()
    {
        var (server, token, executor) = await CreateStdioHarnessAsync();

        var builder = new StringBuilder();
        builder.AppendLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 0,
            method = "initialize",
            @params = new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { roots = new { listChanged = true } },
                clientInfo = new { name = "agent", version = "1.0", title = "Protocol Agent" }
            }
        }));
        builder.AppendLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        }));
        for (var id = 1; id <= 1023; id++)
        {
            builder.AppendLine(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id,
                method = "ping"
            }));
        }
        builder.AppendLine(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1024,
            method = "tools/call",
            @params = new { name = "mail_accounts", arguments = new { } }
        }));

        using var input = new StringReader(builder.ToString());
        using var output = new StringWriter();
        var exitCode = await server.RunAsync(input, output, token, CancellationToken.None);

        Assert.Equal(6, exitCode);
        Assert.Equal(0, executor.Calls);

        var responses = ParseResponseLines(output.ToString());
        Assert.Equal(1025, responses.Count);
        for (var index = 0; index < 1024; index++)
        {
            Assert.True(
                responses[index].RootElement.TryGetProperty("result", out _),
                $"Expected result for request index {index}.");
        }

        Assert.Equal(1024, responses[1024].RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32600, responses[1024].RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains(
            "capacity is exhausted",
            responses[1024].RootElement.GetProperty("error").GetProperty("message").GetString(),
            StringComparison.Ordinal);

        foreach (var document in responses)
        {
            document.Dispose();
        }
    }

    [Fact]
    public async Task Stdio_negotiates_2025_06_18_and_rejects_whitespace_protocol_version_or_client_info()
    {
        var (server, token, _) = await CreateStdioHarnessAsync();

        var inputLines = new[]
        {
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = " 2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new { name = "   ", version = "1.0" }
                }
            }),
            JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2024-11-05",
                    capabilities = new { },
                    clientInfo = new { name = "agent", version = "1.0" }
                }
            })
        };

        using var input = new StringReader(string.Join('\n', inputLines) + "\n");
        using var output = new StringWriter();
        var exitCode = await server.RunAsync(input, output, token, CancellationToken.None);

        Assert.Equal(0, exitCode);

        var responses = ParseResponseLines(output.ToString());
        Assert.Equal(3, responses.Count);
        AssertError(responses[0], 1, -32602);
        AssertError(responses[1], 2, -32602);
        Assert.Equal(3, responses[2].RootElement.GetProperty("id").GetInt32());
        Assert.Equal(
            "2025-06-18",
            responses[2].RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

        foreach (var document in responses)
        {
            document.Dispose();
        }
    }

    private static async Task<(McpStdioServer Server, string Token, RecordingExecutor Executor)> CreateStdioHarnessAsync()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registration = await registry.RegisterAsync(
            "Alternate Protocol Harness",
            McpClientPolicyPreset.ReadOnly,
            CancellationToken.None);
        var admission = new AllowedAdmission();
        var executor = new RecordingExecutor();
        var endpoint = new McpJsonRpcEndpoint(registry, executor, new InMemoryMcpAuditSink(), admission);
        return (new McpStdioServer(registry, endpoint, admission), registration.Token, executor);
    }

    private static List<JsonDocument> ParseResponseLines(string rawOutput) =>
        rawOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => JsonDocument.Parse(line))
            .ToList();

    private static void AssertError(JsonDocument document, int expectedId, int expectedCode)
    {
        Assert.Equal(expectedId, document.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(expectedCode, document.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    private sealed class AllowedAdmission : IMcpRequestAdmission
    {
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) =>
            Task.FromResult(HelperAccessPermission.Allowed);
    }

    private sealed class RecordingExecutor : IMcpToolExecutor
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
