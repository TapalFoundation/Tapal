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
    private readonly IMcpRequestAdmission admission;

    public McpJsonRpcEndpoint(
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

    /// <summary>
    /// The caller keeps the request's JsonDocument alive until this task completes.
    /// Arguments are borrowed through dispatch. Drafts are captured by their
    /// bounded codec before the executor's first await; input parsing is external.
    /// </summary>
    public Task<JsonNode?> HandleAsync(
        JsonElement request,
        string? token,
        CancellationToken cancellationToken) =>
        HandleCoreAsync(request, token, null, cancellationToken);

    // Only the alternate stdio and loopback HTTP sessions supply a
    // transport-owned session. Direct HandleAsync retains non-session callers.
    internal Task<JsonNode?> HandleStdioSessionAsync(
        JsonElement request,
        string? token,
        McpAlternateProtocolSession session,
        CancellationToken cancellationToken) =>
        HandleCoreAsync(request, token, session, cancellationToken);

    internal Task<JsonNode?> HandleSessionAsync(
        JsonElement request,
        string? token,
        McpAlternateProtocolSession session,
        CancellationToken cancellationToken) =>
        HandleCoreAsync(request, token, session, cancellationToken);

    internal Task<AgentClient?> AuthenticateClientAsync(
        string? token,
        CancellationToken cancellationToken) =>
        clientRegistry.AuthenticateAsync(token, cancellationToken);

    internal Task<HelperAccessPermission> CheckAdmissionAsync(
        CancellationToken cancellationToken) =>
        admission.ReadAsync(cancellationToken);

    internal static JsonNode? TryParseRequestId(JsonElement request, out bool hasId, out JsonElement idElement, out string method)
    {
        hasId = false;
        idElement = default;
        method = string.Empty;
        if (request.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        hasId = request.TryGetProperty("id", out idElement);
        if (hasId && !TryReadId(idElement, out var parsedId))
        {
            return null;
        }

        if (!request.TryGetProperty("jsonrpc", out var versionElement) ||
            versionElement.ValueKind != JsonValueKind.String ||
            versionElement.GetString() != "2.0" ||
            !request.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        method = methodElement.GetString() ?? string.Empty;
        return hasId && TryReadId(idElement, out var idNode) ? idNode : null;
    }

    internal static JsonObject CreateRpcError(JsonNode? id, int code, string message) =>
        Error(id, code, message);

    private async Task<JsonNode?> HandleCoreAsync(
        JsonElement request,
        string? token,
        McpAlternateProtocolSession? session,
        CancellationToken cancellationToken)
    {
        if (request.ValueKind != JsonValueKind.Object)
        {
            return Error(null, -32600, "Invalid JSON-RPC request.");
        }

        JsonNode? id = null;
        var hasId = request.TryGetProperty("id", out var idElement);
        if (hasId && !TryReadId(idElement, out id))
        {
            return Error(null, -32600, "Invalid JSON-RPC request.");
        }

        if (!request.TryGetProperty("jsonrpc", out var versionElement) ||
            versionElement.ValueKind != JsonValueKind.String ||
            versionElement.GetString() != "2.0")
        {
            return Error(id, -32600, "Invalid JSON-RPC request.");
        }

        if (!request.TryGetProperty("method", out var methodElement) ||
            methodElement.ValueKind != JsonValueKind.String)
        {
            return Error(id, -32600, "Invalid JSON-RPC request.");
        }

        var method = methodElement.GetString() ?? string.Empty;
        // A request without an ID is a one-way notification. Only the stdio
        // initialized notification can advance its session, after the same
        // fresh client and helper checks used by handled requests. All other
        // notifications remain silent and cannot dispatch a tool.
        if (!hasId)
        {
            if (session is not null && method == "notifications/initialized")
            {
                var notificationClient = await clientRegistry.AuthenticateAsync(
                    token, cancellationToken);
                if (notificationClient is not null &&
                    await admission.ReadAsync(cancellationToken) == HelperAccessPermission.Allowed)
                {
                    session.AcceptInitialized(Params(request), notificationClient);
                }
            }

            return null;
        }

        var client = await clientRegistry.AuthenticateAsync(token, cancellationToken);
        if (client is null)
        {
            return Error(id, -32001, "MCP client token is missing, invalid, or revoked.");
        }

        var permission = await admission.ReadAsync(cancellationToken);
        if (permission != HelperAccessPermission.Allowed)
        {
            return Error(id, -32003, HelperAccessAdmission.DenialMessage(permission));
        }

        if (session is not null)
        {
            if (method == "initialize")
            {
                if (!McpAlternateInitializeParameters.TryRead(Params(request),
                    out var initializeParameters))
                    return Error(id, -32602, "Invalid initialize params.");
                if (session.RecordInitializeResponse(initializeParameters, client) !=
                    McpAlternateSessionDecision.Accepted)
                    return Error(id, -32002, "MCP session is not ready for initialize.");
            }
            else if (session.CheckReady(client) != McpAlternateSessionDecision.Accepted)
            {
                return Error(id, -32002, "MCP session is not ready.");
            }
        }

        return method switch
        {
            "initialize" => Success(
                id,
                McpJson.Object(
                    ("protocolVersion", session?.NegotiatedProtocolVersion ?? "2025-06-18"),
                    ("capabilities", McpJson.Object(
                        ("tools", new JsonObject()))),
                    ("serverInfo", McpJson.Object(
                        ("name", "Tapal"),
                        ("version", ProductionDefaults.CurrentProductInformationalVersion))))),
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
        if (paramsElement.ValueKind != JsonValueKind.Object)
        {
            return Error(id, -32602, "tools/call requires an object in params.");
        }

        if (!paramsElement.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String)
        {
            return Error(id, -32602, "tools/call requires params.name.");
        }

        var hasArguments = paramsElement.TryGetProperty("arguments", out var argumentsElement);
        if (hasArguments && argumentsElement.ValueKind != JsonValueKind.Object)
        {
            return Error(id, -32602, "tools/call requires an object in params.arguments.");
        }

        var isDraftTool = McpDraftCodec.IsTool(nameElement.GetString() ?? string.Empty);
        if (isDraftTool && hasArguments)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in argumentsElement.EnumerateObject())
                if (names.Count >= 24 || property.Name.Length > 64 || !names.Add(property.Name))
                    return Error(id, -32602, "Draft argument names exceed the bound or are duplicated.");
        }

        var arguments = hasArguments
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

        // The request owner remains alive through awaited dispatch. Borrow all
        // arguments so ordinary lists can be bounded before any array is copied.
        return parameters;
    }

    private static IReadOnlyDictionary<string, JsonElement> ToDictionary(JsonElement element)
    {
        var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            dictionary[property.Name] = property.Value;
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

    private static bool TryReadId(JsonElement idElement, out JsonNode? id)
    {
        id = null;
        if (idElement.ValueKind == JsonValueKind.String)
        {
            id = JsonValue.Create(idElement.GetString());
            return true;
        }

        if (idElement.ValueKind != JsonValueKind.Number)
            return false;

        // MCP request IDs are integers. Keep the exact JSON integer token, even
        // when it is outside Int64, instead of rounding or quoting it.
        var raw = idElement.GetRawText();
        if (raw.Contains('.') || raw.Contains('e') || raw.Contains('E'))
            return false;
        id = JsonNode.Parse(raw);
        return true;
    }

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
