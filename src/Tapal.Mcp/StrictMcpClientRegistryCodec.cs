using System.Text.Json;
using System.Text.Json.Serialization;
using Tapal.Core.Security;

namespace Tapal.Mcp;

// Validate persisted authorization data before any registry decision or publication.
// This codec does not provide transaction ownership across registry instances.
internal static partial class StrictMcpClientRegistryCodec
{
    private static readonly RegistryJsonContext Context = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        IndentSize = 2,
        MaxDepth = McpClientRegistryLimits.MaximumDepth
    });

    internal static IReadOnlyList<AgentClient> Read(string? json)
    {
        if (json is null) return [];
        try
        {
            McpClientRegistryLimits.Preflight(json);
            var records = JsonSerializer.Deserialize(json, Context.StoredClientArray);
            if (records is null || records.Length > McpClientRegistryLimits.MaximumClients) throw Unavailable();
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var clients = new List<AgentClient>(records.Length);
            foreach (var stored in records)
            {
                if (stored is null || string.IsNullOrWhiteSpace(stored.Id) ||
                    string.IsNullOrWhiteSpace(stored.DisplayName) ||
                    stored.TokenHash is null || !stored.TokenHash.StartsWith("sha256:", StringComparison.Ordinal) ||
                    stored.TokenHash.Length != 71 || !identities.Add(stored.Id) || !hashes.Add(stored.TokenHash) ||
                    stored.Permissions is null || stored.RequestsPerMinute <= 0)
                    throw Unavailable();
                if (Convert.FromHexString(stored.TokenHash[7..]).Length != 32) throw Unavailable();
                var permissions = new HashSet<AgentPermission>();
                foreach (var permission in stored.Permissions)
                    if (!permissions.Add(ParseName<AgentPermission>(permission))) throw Unavailable();
                var policy = new AgentAccessPolicy(stored.Id, stored.DisplayName, permissions,
                    ParseName<SendActionMode>(stored.SendActions),
                    ParseName<DestructiveActionMode>(stored.DestructiveActions), stored.RequestsPerMinute);
                clients.Add(new AgentClient(stored.Id, stored.DisplayName, stored.TokenHash, policy,
                    stored.CreatedAt, stored.RevokedAt, stored.LastSeenAt));
            }
            return clients;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            // Do not attach the exception: JSON paths/property values can contain secrets.
            throw Unavailable();
        }
    }

    internal static string Write(IReadOnlyList<AgentClient> clients)
    {
        var records = SnapshotClients(clients);
        // This private fixed graph is finite before Serialize: at most 256 rows,
        // ten fixed properties, bounded strings and nine closed permission names.
        // Default escaping uses at most six bytes per UTF-16 unit. With two-space
        // indentation and a one/two-byte newline, the conservative completed
        // output bound is 8 KiB per row plus 64 root bytes (2 MiB + 64 overall).
        // This bounds the string payload, not framework/native/process overhead.
        var json = JsonSerializer.Serialize(records, Context.StoredClientArray);
        McpClientRegistryLimits.RequireDocumentBounds(json);
        _ = Read(json); // Never publish a shape this reader would reject.
        return json;
    }

    private static StoredClient[] SnapshotClients(IReadOnlyList<AgentClient> clients)
    {
        try
        {
            if (clients is null) throw Unavailable();
            var count = clients.Count;
            if (count < 0 || count > McpClientRegistryLimits.MaximumClients) throw Unavailable();
            var records = new StoredClient[count];
            var identities = new HashSet<string>(StringComparer.Ordinal);
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < count; index++)
            {
                var client = clients[index];
                if (client is null || client.Policy is null) throw Unavailable();
                McpClientRegistryLimits.RequireStoredId(client.Id);
                McpClientRegistryLimits.RequireStoredDisplayName(client.DisplayName);
                McpClientRegistryLimits.RequireStoredHash(client.TokenHash);
                if (!identities.Add(client.Id) || !hashes.Add(client.TokenHash) ||
                    client.Policy.RequestsPerMinute <= 0) throw Unavailable();
                var permissions = SnapshotPermissions(client.Policy.Permissions);
                records[index] = new StoredClient(client.Id, client.DisplayName, client.TokenHash,
                    permissions, McpClientRegistryLimits.SendModeName(client.Policy.SendActions),
                    McpClientRegistryLimits.DestructiveModeName(client.Policy.DestructiveActions),
                    client.Policy.RequestsPerMinute, client.CreatedAt, client.RevokedAt, client.LastSeenAt);
            }

            if (clients.Count != count) throw Unavailable();
            return records;
        }
        catch (Exception exception) when (exception is ArgumentException or IndexOutOfRangeException or
            InvalidOperationException or NullReferenceException)
        {
            // Refuse a malformed or concurrently changed caller snapshot before
            // serialization/publication; never attach its exception contents.
            throw Unavailable();
        }
    }

    private static string[] SnapshotPermissions(IReadOnlySet<AgentPermission> permissions)
    {
        if (permissions is null) throw Unavailable();
        var count = permissions.Count;
        if (count < 0 || count > McpClientRegistryLimits.MaximumPermissions) throw Unavailable();
        var names = new string[count];
        var seen = new HashSet<AgentPermission>();
        using (var enumerator = permissions.GetEnumerator())
        {
            for (var index = 0; index < count; index++)
            {
                if (!enumerator.MoveNext()) throw Unavailable();
                var permission = enumerator.Current;
                if (!seen.Add(permission)) throw Unavailable();
                names[index] = McpClientRegistryLimits.PermissionName(permission);
            }

            // Even a lying Count cannot make Tapal enumerate more than ten
            // elements. Foreign getter/iterator code itself is not resource-bound.
            if (enumerator.MoveNext() || permissions.Count != count) throw Unavailable();
        }

        Array.Sort(names, StringComparer.Ordinal);
        return names;
    }

    private static T ParseName<T>(string? name) where T : struct, Enum =>
        name is not null && Enum.TryParse<T>(name, out var value) && Enum.GetName(value) == name
            ? value : throw Unavailable();

    private static InvalidDataException Unavailable() =>
        McpClientRegistryLimits.Unavailable();

    private sealed record StoredClient(
        [property: JsonRequired] string Id,
        [property: JsonRequired] string DisplayName,
        [property: JsonRequired] string TokenHash,
        [property: JsonRequired] string[] Permissions,
        [property: JsonRequired] string SendActions,
        [property: JsonRequired] string DestructiveActions,
        [property: JsonRequired] int RequestsPerMinute,
        [property: JsonRequired] DateTimeOffset CreatedAt,
        [property: JsonRequired] DateTimeOffset? RevokedAt,
        DateTimeOffset? LastSeenAt);

    [JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
    [JsonSerializable(typeof(StoredClient[]))]
    private sealed partial class RegistryJsonContext : JsonSerializerContext;
}
