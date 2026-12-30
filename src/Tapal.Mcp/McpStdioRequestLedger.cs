using System.Text;
using System.Text.Json;

namespace Tapal.Mcp;

internal enum McpStdioRequestIdDecision
{
    Accepted,
    Invalid,
    Duplicate,
    Exhausted,
    Closed
}

// One alternate stdio Run owns this ledger. IDs are never evicted within that
// connection, and neither request arguments nor the bearer token are retained.
internal sealed class McpStdioRequestLedger
{
    private const int MaximumRequests = 1_024;
    private const int MaximumStringIdBytes = 256;
    private const int MaximumIntegerIdCharacters = 128;
    private readonly string clientId;
    private readonly string tokenHash;
    private readonly HashSet<string> requestIds = new(StringComparer.Ordinal);
    private bool closed;

    private McpStdioRequestLedger(AgentClient client)
    {
        clientId = client.Id;
        tokenHash = client.TokenHash;
    }

    internal static bool TryCreate(AgentClient client, out McpStdioRequestLedger? ledger)
    {
        ledger = null;
        if (!HasFiniteIdentity(client)) return false;
        ledger = new McpStdioRequestLedger(client);
        return true;
    }

    internal bool MatchesIdentity(AgentClient client) =>
        !closed && HasFiniteIdentity(client) &&
        string.Equals(clientId, client.Id, StringComparison.Ordinal) &&
        string.Equals(tokenHash, client.TokenHash, StringComparison.Ordinal);

    // Invalid envelopes and notifications keep the endpoint's existing shape
    // and silent-notification handling; they cannot dispatch a tool there.
    internal static bool IsRequestEnvelope(JsonElement request) =>
        request.ValueKind == JsonValueKind.Object &&
        request.TryGetProperty("id", out _) &&
        request.TryGetProperty("jsonrpc", out var version) &&
        version.ValueKind == JsonValueKind.String && version.GetString() == "2.0" &&
        request.TryGetProperty("method", out var method) &&
        method.ValueKind == JsonValueKind.String;

    // The sole transport reader calls this only after fresh same-client and
    // helper checks, and before any endpoint dispatch or initialization effect.
    internal McpStdioRequestIdDecision Reserve(JsonElement id)
    {
        if (closed) return McpStdioRequestIdDecision.Closed;
        if (!TryReadKey(id, out var key)) return McpStdioRequestIdDecision.Invalid;
        if (requestIds.Contains(key)) return McpStdioRequestIdDecision.Duplicate;
        if (requestIds.Count == MaximumRequests) return McpStdioRequestIdDecision.Exhausted;
        requestIds.Add(key);
        return McpStdioRequestIdDecision.Accepted;
    }

    internal static bool IsBoundedId(JsonElement id) => TryReadKey(id, out _);

    internal void Close()
    {
        closed = true;
        requestIds.Clear();
    }

    private static bool TryReadKey(JsonElement id, out string key)
    {
        key = string.Empty;
        if (id.ValueKind == JsonValueKind.String)
        {
            var text = id.GetString();
            if (text is null || Encoding.UTF8.GetByteCount(text) > MaximumStringIdBytes)
                return false;
            key = "s:" + text;
            return true;
        }

        if (id.ValueKind != JsonValueKind.Number) return false;
        var raw = id.GetRawText();
        if (raw.Length == 0 || raw.Length > MaximumIntegerIdCharacters) return false;
        var start = raw[0] == '-' ? 1 : 0;
        if (start == raw.Length || (raw[start] == '0' && raw.Length - start != 1))
            return false;
        for (var index = start; index < raw.Length; index++)
            if (raw[index] is < '0' or > '9') return false;
        // Numeric -0 and 0 are one integer identity; string "0" remains distinct.
        key = "i:" + (raw == "-0" ? "0" : raw);
        return true;
    }

    private static bool HasFiniteIdentity(AgentClient? client) =>
        client is not null && client.RevokedAt is null &&
        !string.IsNullOrWhiteSpace(client.Id) && client.Id.Length <= 256 &&
        !string.IsNullOrWhiteSpace(client.TokenHash) && client.TokenHash.Length <= 256;
}
