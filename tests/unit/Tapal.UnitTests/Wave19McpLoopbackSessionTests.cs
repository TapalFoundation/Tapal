// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Wave19McpLoopbackSessionTests
{
    [Fact]
    public async Task Loopback_http_enforces_initialize_and_notifications_initialized_before_tool_dispatch()
    {
        var services = new McpAgentAccessTests.FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var readOnly = await registry.RegisterAsync("Reader", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
        var server = CreateServer(registry, services, audit, new McpAgentAccessTests.AllowedAdmission());
        var status = await server.StartAsync("127.0.0.1", FreePort(), CancellationToken.None);

        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = status.Endpoint };

            // Pre-initialize tools/list is refused before dispatch.
            using var preInit = await PostRawAsync(http, readOnly.Token, null, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            Assert.Equal(-32002, ErrorCode(preInit));
            Assert.Equal(0, services.AccountQueries);

            // Invalid initialize params (non-object / missing clientInfo) fail -32602 without allocating session.
            using var badParams = await PostRawAsync(http, readOnly.Token, null, """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"not-a-date"}}""");
            Assert.Equal(-32602, ErrorCode(badParams));
            Assert.False(badParams.Headers.Contains("Mcp-Session-Id"));

            // Valid initialize creates session and emits Mcp-Session-Id header.
            using var initOk = await PostRawAsync(http, readOnly.Token, null,
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"agent","version":"1.0"}}}""");
            Assert.Equal(HttpStatusCode.OK, initOk.StatusCode);
            var sessionId = Assert.Single(initOk.Headers.GetValues("Mcp-Session-Id"));

            // Calling tools/list or tools/call before notifications/initialized is refused (-32002).
            using var beforeNotify = await PostRawAsync(http, readOnly.Token, sessionId, """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            Assert.Equal(-32002, ErrorCode(beforeNotify));
            Assert.Equal(0, services.AccountQueries);

            // Send notifications/initialized -> 202 Accepted and advances to Ready.
            using var notify = await PostRawAsync(http, readOnly.Token, sessionId, """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
            Assert.Equal(HttpStatusCode.Accepted, notify.StatusCode);

            // Now tools/call succeeds.
            using var accounts = await PostRawAsync(http, readOnly.Token, sessionId, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            var body = await accounts.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
            Assert.Equal(1, services.AccountQueries);

            // Second initialize on the same ready session is refused (-32002).
            using var secondInit = await PostRawAsync(http, readOnly.Token, sessionId,
                """{"jsonrpc":"2.0","id":4,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"agent","version":"1.0"}}}""");
            Assert.Equal(-32002, ErrorCode(secondInit));
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Loopback_http_enforces_request_id_non_reuse_identity_isolation_and_exhaustion()
    {
        var services = new McpAgentAccessTests.FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var clientA = await registry.RegisterAsync("Client A", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
        var clientB = await registry.RegisterAsync("Client B", McpClientPolicyPreset.ReadOnly, CancellationToken.None);
        var admission = new ToggleAdmission { Permission = HelperAccessPermission.Allowed };
        var server = CreateServer(registry, services, audit, admission);
        var status = await server.StartAsync("127.0.0.1", FreePort(), CancellationToken.None);

        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = status.Endpoint };

            var sessionId = await InitializeAsync(http, clientA.Token);

            // First call with id=0 succeeds.
            using var zeroCall = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":0,"method":"ping"}""");
            Assert.DoesNotContain("\"error\"", await zeroCall.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            // Reusing id=-0 maps to integer 0 -> refused as Duplicate (-32600) before execution.
            using var negZeroCall = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":-0,"method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            Assert.Equal(-32600, ErrorCode(negZeroCall));
            Assert.Equal(0, services.AccountQueries);

            // String "0" is distinct from integer 0 -> accepted!
            using var stringZeroCall = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"0","method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            Assert.DoesNotContain("\"error\"", await stringZeroCall.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(1, services.AccountQueries);

            // Duplicate string "0" -> refused (-32600).
            using var dupStringZero = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"0","method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            Assert.Equal(-32600, ErrorCode(dupStringZero));
            Assert.Equal(1, services.AccountQueries);

            // Wrong client B attempting to use A's session is refused (-32001) and does NOT consume A's ledger slots.
            using var wrongClient = await PostRawAsync(http, clientB.Token, sessionId, """{"jsonrpc":"2.0","id":"attacker-1","method":"tools/call","params":{"name":"mail_accounts","arguments":{}}}""");
            Assert.Equal(-32001, ErrorCode(wrongClient));
            Assert.Equal(1, services.AccountQueries);

            // Revoking helper admission refuses dispatch (-32003), and re-enabling allows continuing with a new ID.
            admission.Permission = HelperAccessPermission.Paused;
            using var pausedResp = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"paused-1","method":"ping"}""");
            Assert.Equal(-32003, ErrorCode(pausedResp));
            admission.Permission = HelperAccessPermission.Allowed;

            // Client A can still use "attacker-1" because B's rejected call did NOT spend it.
            // Also we consumed 3 slots so far (init=1, 0, "0"). Fill remaining 1021 slots up to 1024.
            using var reusedAttackerIdByA = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"attacker-1","method":"ping"}""");
            Assert.DoesNotContain("\"error\"", await reusedAttackerIdByA.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            for (var n = 2; n <= 1021; n++)
            {
                using var fill = await PostRawAsync(http, clientA.Token, sessionId,
                    $$"""{"jsonrpc":"2.0","id":"fill-{{n}}","method":"ping"}""");
                Assert.DoesNotContain("\"error\"", await fill.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            // 1025th distinct request ID hits Exhausted (-32600) and existing ID=1 remains non-evicted.
            using var exhausted = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"overflow-1025","method":"ping"}""");
            Assert.Equal(-32600, ErrorCode(exhausted));
            Assert.Contains("exhausted", await exhausted.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

            // DELETE terminates an owned session cleanly (204) and subsequent requests fail (-32002).
            using var deleteReq = new HttpRequestMessage(HttpMethod.Delete, string.Empty);
            deleteReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", clientA.Token);
            deleteReq.Headers.Add("Mcp-Session-Id", sessionId);
            using var deleteResp = await http.SendAsync(deleteReq);
            Assert.Equal(HttpStatusCode.NoContent, deleteResp.StatusCode);

            using var afterDelete = await PostRawAsync(http, clientA.Token, sessionId, """{"jsonrpc":"2.0","id":"after-delete","method":"ping"}""");
            Assert.Equal(-32002, ErrorCode(afterDelete));
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    private static McpLoopbackHttpServer CreateServer(
        IMcpClientRegistry registry,
        McpAgentAccessTests.FakeMailServices services,
        IMcpAuditSink audit,
        IMcpRequestAdmission admission)
    {
        var executor = new McpToolExecutor(
            services,
            services,
            audit,
            new InMemoryMcpRateLimiter(),
            admission,
            services,
            McpAgentAccessTests.BuildAiService(services));
        return new McpLoopbackHttpServer(new McpJsonRpcEndpoint(registry, executor, audit, admission));
    }

    private static async Task<string> InitializeAsync(HttpClient http, string token)
    {
        using var initResp = await PostRawAsync(http, token, null,
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"agent","version":"1.0"}}}""");
        initResp.EnsureSuccessStatusCode();
        var sessionId = Assert.Single(initResp.Headers.GetValues("Mcp-Session-Id"));
        using var notifyResp = await PostRawAsync(http, token, sessionId, """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
        Assert.Equal(HttpStatusCode.Accepted, notifyResp.StatusCode);
        return sessionId;
    }

    private static Task<HttpResponseMessage> PostRawAsync(HttpClient http, string? token, string? sessionId, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, string.Empty)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (sessionId is not null) request.Headers.Add("Mcp-Session-Id", sessionId);
        return http.SendAsync(request, CancellationToken.None);
    }

    private static int ErrorCode(HttpResponseMessage response)
    {
        var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("error").GetProperty("code").GetInt32();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class ToggleAdmission : IMcpRequestAdmission
    {
        public HelperAccessPermission Permission { get; set; } = HelperAccessPermission.Allowed;
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Permission);
    }
}
