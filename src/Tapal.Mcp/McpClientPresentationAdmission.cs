using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Security;

namespace Tapal.Mcp;

// Bounds what a UI may copy from an injected registry result. The registry
// implementation has already materialized that result before this boundary.
public static class McpClientPresentationAdmission
{
    private const int MinimumRedactableTokenUnits = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static int MaximumClients => McpClientRegistryLimits.MaximumClients;

    public static AgentClient[] AdmitList(IReadOnlyList<AgentClient>? source)
    {
        if (source is null) throw Unavailable();
        var count = ReadForeign(() => source.Count);
        if (count < 0 || count > MaximumClients) throw Unavailable();

        var snapshot = new AgentClient[count];
        var identities = new HashSet<string>(StringComparer.Ordinal);
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < count; index++)
        {
            var client = AdmitClient(ReadForeign(() => source[index]));
            if (!identities.Add(client.Id) || !hashes.Add(client.TokenHash))
                throw Unavailable();
            snapshot[index] = client;
        }

        if (ReadForeign(() => source.Count) != count) throw Unavailable();
        return snapshot;
    }

    public static McpClientRegistrationResult AdmitRegistration(McpClientRegistrationResult? source)
    {
        if (source is null) throw Unavailable();
        var client = AdmitClient(source.Client);
        if (client.RevokedAt is not null) throw Unavailable();
        var token = source.Token;
        if (token is null || token.Length > McpClientRegistryLimits.MaximumTokenUnits ||
            string.IsNullOrWhiteSpace(token)) throw Unavailable();

        byte[] tokenBytes;
        try
        {
            tokenBytes = new byte[StrictUtf8.GetByteCount(token)];
            _ = StrictUtf8.GetBytes(token.AsSpan(), tokenBytes.AsSpan());
        }
        catch (EncoderFallbackException)
        {
            throw Unavailable();
        }

        try
        {
            var expected = Convert.FromHexString(client.TokenHash.AsSpan(7));
            var actual = SHA256.HashData(tokenBytes);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(expected, actual)) throw Unavailable();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(actual);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
        }

        // The caller-supplied preview is never displayed or retained. The
        // preview is derived from the bounded, hash-matched issued token.
        // Short alternate-registry tokens cannot expose their entire value
        // through a preview retained after the one-time pass is hidden.
        var preview = token.Length < MinimumRedactableTokenUnits
            ? "hidden"
            : $"{token[..8]}...{token[^6..]}";
        return new McpClientRegistrationResult(client, token, preview);
    }

    private static AgentClient AdmitClient(AgentClient? source)
    {
        if (source is null || source.Policy is null) throw Unavailable();
        var id = source.Id;
        var displayName = source.DisplayName;
        var tokenHash = source.TokenHash;
        McpClientRegistryLimits.RequireStoredId(id);
        McpClientRegistryLimits.RequireStoredDisplayName(displayName);
        McpClientRegistryLimits.RequireStoredHash(tokenHash);

        var policy = source.Policy;
        if (!string.Equals(policy.ClientId, id, StringComparison.Ordinal) ||
            !string.Equals(policy.DisplayName, displayName, StringComparison.Ordinal) ||
            policy.RequestsPerMinute <= 0) throw Unavailable();
        _ = McpClientRegistryLimits.SendModeName(policy.SendActions);
        _ = McpClientRegistryLimits.DestructiveModeName(policy.DestructiveActions);

        var sourcePermissions = policy.Permissions;
        if (sourcePermissions is null) throw Unavailable();
        var count = ReadForeign(() => sourcePermissions.Count);
        if (count < 0 || count > McpClientRegistryLimits.MaximumPermissions) throw Unavailable();
        var permissions = new HashSet<AgentPermission>();
        var iterator = ReadForeign(() => sourcePermissions.GetEnumerator());
        if (iterator is null) throw Unavailable();
        var bodyCompleted = false;
        try
        {
            for (var index = 0; index < count; index++)
            {
                if (!ReadForeign(() => iterator.MoveNext())) throw Unavailable();
                var permission = ReadForeign(() => iterator.Current);
                _ = McpClientRegistryLimits.PermissionName(permission);
                if (!permissions.Add(permission)) throw Unavailable();
            }

            if (ReadForeign(() => iterator.MoveNext()) ||
                ReadForeign(() => sourcePermissions.Count) != count)
                throw Unavailable();
            bodyCompleted = true;
        }
        finally
        {
            try
            {
                _ = ReadForeign(() => { iterator.Dispose(); return true; });
            }
            catch (InvalidDataException) when (!bodyCompleted)
            {
                // Preserve the earlier cancellation, actor, or shape failure
                // over a second malformed-data fault from foreign Dispose.
            }
        }

        var admittedPolicy = new AgentAccessPolicy(id, displayName, permissions,
            policy.SendActions, policy.DestructiveActions, policy.RequestsPerMinute);
        return new AgentClient(id, displayName, tokenHash, admittedPolicy,
            source.CreatedAt, source.RevokedAt, source.LastSeenAt);
    }

    private static T ReadForeign<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception error) when (error is not OutOfMemoryException and not
            OperationCanceledException and not AccessViolationException)
        {
            // Only an injected collection callback is inside this catch. Do
            // not trust its exception type as proof of actor loss: the UI
            // rechecks its own actor after receiving this fixed refusal.
            throw Unavailable();
        }
    }

    private static InvalidDataException Unavailable() => McpClientRegistryLimits.Unavailable();
}
