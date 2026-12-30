// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class Phase20McpLoopbackAndAntigravityPolicyTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("[::1]", true)]
    [InlineData("localhost", true)]
    [InlineData("LocalHost", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("192.168.1.25", false)]
    [InlineData("example.com", false)]
    public void LoopbackBindingPolicy_accepts_only_loopback_hosts(string host, bool expected)
    {
        Assert.Equal(expected, LoopbackBindingPolicy.IsAllowedHost(host));
    }

    [Fact]
    public async Task Loopback_http_server_enforces_exact_endpoint_path_empty_query_origin_and_method()
    {
        var services = new McpAgentAccessTests.FakeMailServices();
        var audit = new InMemoryMcpAuditSink();
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var server = CreateServer(registry, services, audit);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.StartAsync("example.com", 0, CancellationToken.None));

        var status = await server.StartAsync("127.0.0.1", FreePort(), CancellationToken.None);
        try
        {
            Assert.True(status.IsRunning);
            var rootUri = new Uri($"http://127.0.0.1:{status.Endpoint!.Port}/");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = rootUri };

            using var wrongPath = await http.PostAsync("/mcp/other", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);

            using var nonEmptyQuery = await http.PostAsync("/mcp/?probe=1", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.NotFound, nonEmptyQuery.StatusCode);

            using var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/mcp/")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
            badOriginReq.Headers.Add("Origin", "https://external.example");
            using var badOriginResp = await http.SendAsync(badOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, badOriginResp.StatusCode);

            using var getMethodResp = await http.GetAsync("/mcp/");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, getMethodResp.StatusCode);
        }
        finally
        {
            await server.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void McpConfigGenerator_and_AntigravityCliLifecyclePolicy_keep_custody_held_even_when_cli_verified()
    {
        var generator = new McpConfigGenerator(
            new McpConfigGeneratorOptions(
                "/Applications/Tapal.app/Contents/MacOS/Tapal",
                ["--mcp-stdio"],
                new Uri("http://127.0.0.1:17873/mcp/")));

        var loopbackJson = JsonNode.Parse(generator.GenerateLoopbackHttp("tok-loopback"))!.AsObject();
        Assert.Equal("http://127.0.0.1:17873/mcp/", loopbackJson["url"]!.GetValue<string>());
        Assert.Equal("Bearer tok-loopback", loopbackJson["headers"]!["Authorization"]!.GetValue<string>());

        var cliJsonText = generator.Generate(McpConfigTarget.AntigravityCli, "tok-cli");
        var cliJson = JsonNode.Parse(cliJsonText)!.AsObject();
        Assert.Equal("tok-cli", cliJson["mcpServers"]!["tapal"]!["env"]!["TAPAL_MCP_TOKEN"]!.GetValue<string>());

        const string pluginManifest = """{"name":"tapal-mcp","description":"Tapal local mail MCP plugin."}""";
        var assessedEvenAfterCliVerify = AntigravityCliLifecyclePolicy.Evaluate(
            "/var/tmp/tapal-plugins/tapal-mcp",
            pluginManifest,
            cliJsonText,
            AntigravityCliInstallRoute.OfficialAgyPluginInstallCli,
            hostExecutionVerified: true);

        Assert.Equal(AntigravityCliLifecycleStatus.HeldAwaitingHostExecutionAcceptance, assessedEvenAfterCliVerify.Status);
        Assert.True(assessedEvenAfterCliVerify.TwoFilePairStructurallyValid);
        Assert.False(assessedEvenAfterCliVerify.ClaimsActiveOrManagedInstallation);
        Assert.Contains("external-file custody", assessedEvenAfterCliVerify.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private static McpLoopbackHttpServer CreateServer(
        IMcpClientRegistry registry,
        McpAgentAccessTests.FakeMailServices services,
        IMcpAuditSink audit)
    {
        var admission = new McpAgentAccessTests.AllowedAdmission();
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

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
