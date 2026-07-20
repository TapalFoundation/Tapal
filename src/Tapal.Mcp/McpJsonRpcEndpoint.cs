using System.Text.Json;
using System.Text.Json.Nodes;
using Tapal.Core.Domain;

namespace Tapal.Mcp;

public sealed class McpJsonRpcEndpoint
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly IMcpClientRegistry clientRegistry;
    private readonly IMcpToolExecutor toolExecutor;
    private readonly IMcpAuditSink auditSink;

    public McpJsonRpcEndpoint(
        IMcpClientRegistry clientRegistry,
        IMcpToolExecutor toolExecutor,
        IMcpAuditSink auditSink)
    {
        this.clientRegistry = clientRegistry;
        this.toolExecutor = toolExecutor;
        this.auditSink = auditSink;
    }

    public async Task<JsonNode?> HandleAsync(
        JsonElement request,
        string? token,
        CancellationToken cancellationToken)
    {
        if (!request.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String)
        {
            return Error(ReadRequestId(request), -32600, "Invalid JSON-RPC request.");
        }

        var method = methodElement.GetString() ?? string.Empty;
        if (!request.TryGetProperty("id", out var idElement) &&
            method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            return null;
        }

        var id = request.TryGetProperty("id", out idElement) ? ReadId(idElement) : null;
        var client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        if (client is null)
        {
            return Error(id, -32001, "MCP client token is missing, invalid, or revoked.");
        }

        return method switch
        {
            "initialize" => Success(
                id,
                McpJson.Object(
                    ("protocolVersion", "2025-06-18"),
                    ("capabilities", McpJson.Object(
                        ("tools", McpJson.Object(("listChanged", true))))),
                    ("serverInfo", McpJson.Object(
                        ("name", "Tapal"),
                        ("version", ProductionDefaults.ProductInformationalVersion))))),
            "ping" => Success(id, new JsonObject()),
            "tools/list" => await ListToolsAsync(id, client, cancellationToken),
            "tools/call" => await CallToolAsync(id, client, Params(request), cancellationToken),
            _ => Error(id, -32601, $"Unsupported MCP method: {method}")
        };
    }

    public string Serialize(JsonNode response) =>
        response.ToJsonString(SerializerOptions);

    private async Task<JsonNode> ListToolsAsync(
        JsonNode? id,
        AgentClient client,
        CancellationToken cancellationToken)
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
            cancellationToken);
        return Success(
            id,
            McpJson.Object(
                ("tools", McpJson.Array(tools.Select(ToJson)))));
    }

    private async Task<JsonNode> CallToolAsync(
        JsonNode? id,
        AgentClient client,
        JsonElement? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is null)
        {
            return Error(id, -32602, "tools/call requires params.");
        }

        var paramsElement = parameters.Value;
        if (!paramsElement.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String)
        {
            return Error(id, -32602, "tools/call requires params.name.");
        }

        var arguments = paramsElement.TryGetProperty("arguments", out var argumentsElement) &&
                        argumentsElement.ValueKind == JsonValueKind.Object
            ? ToDictionary(argumentsElement)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var result = await toolExecutor.ExecuteAsync(
            client,
            new McpToolCall(nameElement.GetString() ?? string.Empty, arguments),
            cancellationToken);

        return Success(
            id,
            McpJson.Object(
                ("content", McpJson.Array(
                    new[] { McpJson.Object(("type", "text"), ("text", result.Message)) })),
                ("isError", result.IsError),
                ("structuredContent", result.StructuredContent)));
    }

    private static JsonElement? Params(JsonElement request)
    {
        if (!request.TryGetProperty("params", out var parameters))
        {
            return null;
        }

        return parameters.Clone();
    }

    private static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonElement element)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            dictionary[property.Name] = property.Value.Clone();
        }

        return dictionary;
    }

    private static JsonObject Success(JsonNode? id, JsonNode result) =>
        McpJson.Object(
            ("jsonrpc", "2.0"),
            ("id", id),
            ("result", result));

    private static JsonObject Error(JsonNode? id, int code, string message) =>
        McpJson.Object(
            ("jsonrpc", "2.0"),
            ("id", id),
            ("error", McpJson.Object(("code", code), ("message", message))));

    private static JsonNode? ReadRequestId(JsonElement request)
    {
        if (!request.TryGetProperty("id", out var idElement))
        {
            return null;
        }

        return ReadId(idElement);
    }

    private static JsonNode? ReadId(JsonElement idElement) =>
        idElement.ValueKind switch
        {
            JsonValueKind.String => JsonValue.Create(idElement.GetString()),
            JsonValueKind.Number when idElement.TryGetInt64(out var number) => JsonValue.Create(number),
            JsonValueKind.Null => null,
            _ => JsonValue.Create(idElement.GetRawText())
        };

    private static JsonObject ToJson(McpToolDescriptor tool) =>
        McpJson.Object(
            ("name", tool.Name),
            ("description", tool.Description),
            ("inputSchema", tool.InputSchema),
            ("annotations", McpJson.Object(
                ("title", tool.Annotations.Title),
                ("readOnlyHint", tool.Annotations.ReadOnlyHint),
                ("destructiveHint", tool.Annotations.DestructiveHint),
                ("idempotentHint", tool.Annotations.IdempotentHint),
                ("openWorldHint", tool.Annotations.OpenWorldHint))));
}
