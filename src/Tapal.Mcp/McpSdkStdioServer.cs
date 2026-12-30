using ModelContextProtocol;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tapal.Mcp;

public sealed class McpSdkStdioServer
{
    public const string InvalidRegistrationMessage = "Tapal MCP token is missing, invalid, or revoked.";
    public const string RegistryUnavailableMessage = "Tapal helper registration could not be read. New helper requests are blocked.";

    private readonly IMcpClientRegistry clientRegistry;
    private readonly IMcpToolExecutor toolExecutor;
    private readonly IMcpAuditSink auditSink;
    private readonly IMcpRequestAdmission admission;

    public McpSdkStdioServer(
        IMcpClientRegistry clientRegistry,
        IMcpToolExecutor toolExecutor,
        IMcpAuditSink auditSink,
        IMcpRequestAdmission admission)
    {
        this.clientRegistry = clientRegistry;
        this.toolExecutor = toolExecutor;
        this.auditSink = auditSink;
        this.admission = admission;
    }

    public async Task<int> RunAsync(
        string? token,
        CancellationToken cancellationToken)
    {
        AgentClient? client;
        try
        {
            client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            await Console.Error.WriteLineAsync(RegistryUnavailableMessage);
            return 4;
        }
        if (client is null)
        {
            await Console.Error.WriteLineAsync(InvalidRegistrationMessage);
            return 2;
        }

        var permission = await admission.ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
        {
            await Console.Error.WriteLineAsync(HelperAccessAdmission.DenialMessage(permission));
            return 3;
        }

        var builder = Host.CreateApplicationBuilder([]);
        builder.Logging.ClearProviders();
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithListToolsHandler(async (_, innerCancellationToken) =>
            {
                var currentClient = await RevalidateRequestAsync(token, innerCancellationToken);
                var tools = toolExecutor.ListTools(currentClient);
                await auditSink.RecordAsync(
                    new McpAuditEvent(
                        DateTimeOffset.UtcNow,
                        currentClient.Id,
                        currentClient.DisplayName,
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
                AgentClient currentClient;
                try
                {
                    currentClient = await RevalidateRequestAsync(token, innerCancellationToken);
                }
                catch (McpException denial)
                {
                    return new CallToolResult
                    {
                        IsError = true,
                        Content = [new TextContentBlock { Text = denial.Message }]
                    };
                }

                var result = await toolExecutor.ExecuteAsync(
                    currentClient,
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

    // A request owns this fresh snapshot after admission. A whole mail_batch is
    // one outer request; already admitted work is not cancelled by revocation.
    private async Task<AgentClient> RevalidateRequestAsync(string? token, CancellationToken cancellationToken)
    {
        var permission = await admission.ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
            throw new McpException(HelperAccessAdmission.DenialMessage(permission));

        AgentClient? currentClient;
        try
        {
            currentClient = await clientRegistry.RevalidateAsync(token, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // Do not expose secret-store exceptions or malformed registry values.
            throw new McpException(RegistryUnavailableMessage);
        }
        return currentClient ?? throw new McpException(InvalidRegistrationMessage);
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
