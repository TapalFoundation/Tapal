using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tapal.Mcp;

public sealed class McpSdkStdioServer
{
    private readonly IMcpClientRegistry clientRegistry;
    private readonly IMcpToolExecutor toolExecutor;
    private readonly IMcpAuditSink auditSink;

    public McpSdkStdioServer(
        IMcpClientRegistry clientRegistry,
        IMcpToolExecutor toolExecutor,
        IMcpAuditSink auditSink)
    {
        this.clientRegistry = clientRegistry;
        this.toolExecutor = toolExecutor;
        this.auditSink = auditSink;
    }

    public async Task<int> RunAsync(
        string? token,
        CancellationToken cancellationToken)
    {
        var client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        if (client is null)
        {
            await Console.Error.WriteLineAsync("Tapal MCP token is missing, invalid, or revoked.");
            return 2;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Logging.ClearProviders();
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithListToolsHandler(async (_, innerCancellationToken) =>
            {
                var tools = toolExecutor.ListTools(client);
                await auditSink.RecordAsync(
                    new McpAuditEvent(
                        DateTimeOffset.UtcNow,
                        client.Id,
                        client.DisplayName,
                        "tools/list",
                        "allowed",
                        $"{tools.Count} tools listed"),
                    innerCancellationToken);
                return new ListToolsResult
                {
                    Tools = tools.Select(ToSdkTool).ToList()
                };
            })
            .WithCallToolHandler(async (request, innerCancellationToken) =>
            {
                var result = await toolExecutor.ExecuteAsync(
                    client,
                    new McpToolCall(
                        request.Params.Name,
                        request.Params.Arguments is null
                            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                            : new Dictionary<string, JsonElement>(request.Params.Arguments, StringComparer.Ordinal)),
                    innerCancellationToken);

                return new CallToolResult
                {
                    Content =
                    [
                        new TextContentBlock { Text = result.Message }
                    ],
                    IsError = result.IsError,
                    StructuredContent = result.StructuredContent is null
                        ? null
                        : JsonDocument.Parse(result.StructuredContent.ToJsonString()).RootElement.Clone()
                };
            });

        await builder.Build().RunAsync(cancellationToken);
        return 0;
    }

    private static Tool ToSdkTool(McpToolDescriptor tool) =>
        new()
        {
            Name = tool.Name,
            Title = tool.Annotations.Title,
            Description = tool.Description,
            InputSchema = tool.InputSchema,
            Annotations = new ToolAnnotations
            {
                Title = tool.Annotations.Title,
                ReadOnlyHint = tool.Annotations.ReadOnlyHint,
                DestructiveHint = tool.Annotations.DestructiveHint,
                IdempotentHint = tool.Annotations.IdempotentHint,
                OpenWorldHint = tool.Annotations.OpenWorldHint
            }
        };
}
