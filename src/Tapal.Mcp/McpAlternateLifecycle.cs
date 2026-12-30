using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tapal.Mcp;

// Bounded parameter parsing for the alternate stdio session. Parsing never
// authenticates a client, and constructing this value does not advance a session.
internal sealed class McpAlternateInitializeParameters
{
    internal const string SupportedProtocolVersion = "2025-06-18";
    private const int MaximumParameterBytes = 64 * 1024;
    private const int MaximumTokens = 4_096;
    private const int MaximumDepth = 16;
    private const int MaximumObjectMembers = 64;
    private const int MaximumArrayItems = 256;
    private const int MaximumNameBytes = 128;
    private const int MaximumStringBytes = 4_096;

    private McpAlternateInitializeParameters(
        string requestedProtocolVersion,
        string clientName,
        string clientVersion)
    {
        RequestedProtocolVersion = requestedProtocolVersion;
        ClientName = clientName;
        ClientVersion = clientVersion;
    }

    internal string RequestedProtocolVersion { get; }
    internal string NegotiatedProtocolVersion => SupportedProtocolVersion;
    internal string ClientName { get; }
    internal string ClientVersion { get; }

    internal static bool TryRead(JsonElement? parameters,
        out McpAlternateInitializeParameters? parsed)
    {
        parsed = null;
        if (parameters is null ||
            parameters.Value.ValueKind != JsonValueKind.Object ||
            !IsFinite(parameters.Value))
            return false;
        var value = parameters.Value;

        if (!value.TryGetProperty("protocolVersion", out var versionValue) ||
            !TryReadString(versionValue, 32, out var version) ||
            !DateOnly.TryParseExact(version, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            return false;
        if (!value.TryGetProperty("capabilities", out var capabilities) ||
            capabilities.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var capability in capabilities.EnumerateObject())
            if (capability.Value.ValueKind != JsonValueKind.Object)
                return false;

        if (!value.TryGetProperty("clientInfo", out var clientInfo) ||
            clientInfo.ValueKind != JsonValueKind.Object ||
            !clientInfo.TryGetProperty("name", out var nameValue) ||
            !TryReadString(nameValue, 256, out var name) ||
            !clientInfo.TryGetProperty("version", out var clientVersionValue) ||
            !TryReadString(clientVersionValue, 128, out var clientVersion))
            return false;
        if (clientInfo.TryGetProperty("title", out var titleValue) &&
            !TryReadString(titleValue, 512, out _))
            return false;

        parsed = new McpAlternateInitializeParameters(version, name, clientVersion);
        return true;
    }

    // The initialized notification has no required parameters. Present params
    // must be a finite object; envelope method/absence of ID remain host duties.
    internal static bool AcceptsInitializedParameters(JsonElement? parameters) =>
        parameters is null ||
        (parameters.Value.ValueKind == JsonValueKind.Object &&
         IsFinite(parameters.Value));

    private static bool TryReadString(JsonElement element, int maximumBytes,
        out string result)
    {
        result = string.Empty;
        if (element.ValueKind != JsonValueKind.String)
            return false;
        var text = element.GetString();
        if (text is null || string.IsNullOrWhiteSpace(text) || text.Trim() != text ||
            text.Any(char.IsControl) || Encoding.UTF8.GetByteCount(text) > maximumBytes)
            return false;
        result = text;
        return true;
    }

    private static bool IsFinite(JsonElement root)
    {
        var raw = root.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > MaximumParameterBytes)
            return false;
        var tokens = 0;
        return Visit(root, 0, ref tokens);
    }

    private static bool Visit(JsonElement value, int depth, ref int tokens)
    {
        if (depth > MaximumDepth || ++tokens > MaximumTokens)
            return false;
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var members = 0;
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in value.EnumerateObject())
                {
                    if (++members > MaximumObjectMembers ||
                        Encoding.UTF8.GetByteCount(member.Name) > MaximumNameBytes ||
                        !names.Add(member.Name) ||
                        !Visit(member.Value, depth + 1, ref tokens))
                        return false;
                }
                return true;
            case JsonValueKind.Array:
                var items = 0;
                foreach (var item in value.EnumerateArray())
                    if (++items > MaximumArrayItems ||
                        !Visit(item, depth + 1, ref tokens))
                        return false;
                return true;
            case JsonValueKind.String:
                return Encoding.UTF8.GetByteCount(value.GetString() ?? string.Empty) <=
                    MaximumStringBytes;
            case JsonValueKind.Number:
                return value.GetRawText().Length <= 128;
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            default:
                return false;
        }
    }
}

internal enum McpAlternateSessionPhase
{
    New,
    AwaitInitialized,
    Ready,
    Closed
}

internal enum McpAlternateSessionDecision
{
    Accepted,
    WrongPhase,
    WrongIdentity,
    InvalidIdentity,
    InvalidParameters,
    Closed
}

// The transport supplies an AgentClient returned by fresh authentication.
// Only its stable ID and stored token hash are retained, never the bearer token.
internal sealed class McpAlternateProtocolSession
{
    private readonly object gate = new();
    private McpAlternateSessionPhase phase;
    private string? clientId;
    private string? tokenHash;
    private string? negotiatedProtocolVersion;

    internal McpAlternateSessionPhase Phase
    {
        get { lock (gate) return phase; }
    }

    internal string? NegotiatedProtocolVersion
    {
        get { lock (gate) return negotiatedProtocolVersion; }
    }

    // Called only after the host has authenticated and accepted an
    // initialize request. It records the version returned to that client.
    internal McpAlternateSessionDecision RecordInitializeResponse(
        McpAlternateInitializeParameters? parameters, AgentClient authenticatedClient)
    {
        if (parameters is null) return McpAlternateSessionDecision.InvalidParameters;
        if (!HasFiniteIdentity(authenticatedClient))
            return McpAlternateSessionDecision.InvalidIdentity;
        lock (gate)
        {
            if (phase == McpAlternateSessionPhase.Closed)
                return McpAlternateSessionDecision.Closed;
            if (phase != McpAlternateSessionPhase.New)
                return McpAlternateSessionDecision.WrongPhase;
            clientId = authenticatedClient.Id;
            tokenHash = authenticatedClient.TokenHash;
            negotiatedProtocolVersion = parameters.NegotiatedProtocolVersion;
            phase = McpAlternateSessionPhase.AwaitInitialized;
            return McpAlternateSessionDecision.Accepted;
        }
    }

    // The host must first prove this is the no-ID initialized method and
    // freshly authenticate the same client. Invalid input never advances state.
    internal McpAlternateSessionDecision AcceptInitialized(
        JsonElement? parameters, AgentClient authenticatedClient)
    {
        if (!HasFiniteIdentity(authenticatedClient))
            return McpAlternateSessionDecision.InvalidIdentity;
        lock (gate)
        {
            if (phase == McpAlternateSessionPhase.Closed)
                return McpAlternateSessionDecision.Closed;
            if (phase != McpAlternateSessionPhase.AwaitInitialized)
                return McpAlternateSessionDecision.WrongPhase;
            if (!SameIdentity(authenticatedClient))
                return McpAlternateSessionDecision.WrongIdentity;
            if (!McpAlternateInitializeParameters.AcceptsInitializedParameters(parameters))
                return McpAlternateSessionDecision.InvalidParameters;
            phase = McpAlternateSessionPhase.Ready;
            return McpAlternateSessionDecision.Accepted;
        }
    }

    internal McpAlternateSessionDecision CheckReady(AgentClient authenticatedClient)
    {
        if (!HasFiniteIdentity(authenticatedClient))
            return McpAlternateSessionDecision.InvalidIdentity;
        lock (gate)
        {
            if (phase == McpAlternateSessionPhase.Closed)
                return McpAlternateSessionDecision.Closed;
            if (phase != McpAlternateSessionPhase.Ready)
                return McpAlternateSessionDecision.WrongPhase;
            return SameIdentity(authenticatedClient)
                ? McpAlternateSessionDecision.Accepted
                : McpAlternateSessionDecision.WrongIdentity;
        }
    }

    internal void Close()
    {
        lock (gate)
        {
            phase = McpAlternateSessionPhase.Closed;
            clientId = null;
            tokenHash = null;
            negotiatedProtocolVersion = null;
        }
    }

    private bool SameIdentity(AgentClient client) =>
        string.Equals(clientId, client.Id, StringComparison.Ordinal) &&
        string.Equals(tokenHash, client.TokenHash, StringComparison.Ordinal);

    private static bool HasFiniteIdentity(AgentClient? client) =>
        client is not null && client.RevokedAt is null &&
        !string.IsNullOrWhiteSpace(client.Id) && client.Id.Length <= 256 &&
        !string.IsNullOrWhiteSpace(client.TokenHash) && client.TokenHash.Length <= 256;
}
