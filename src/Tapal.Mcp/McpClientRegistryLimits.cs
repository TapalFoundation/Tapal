using System.Text;
using System.Text.Json;
using Tapal.Core.Security;

namespace Tapal.Mcp;

// Local codec/API admission only. A backend has already materialized the input;
// native storage, arbitrary caller collections and total process memory need
// their own bounds. These maxima are not a platform storage-capacity promise.
internal static class McpClientRegistryLimits
{
    internal const int MaximumClients = 256;
    internal const int MaximumDocumentUtf16Units = 1_048_576;
    internal const int MaximumDocumentUtf8Bytes = 1_048_576;
    internal const int MaximumDepth = 4;
    internal const int MaximumIdUnits = 128;
    internal const int MaximumDisplayNameUnits = 256;
    internal const int MaximumTokenUnits = 256;
    internal const int TokenHashUnits = 71;
    internal const int MaximumPermissions = 9;

    private const int MaximumPropertyNameUnits = 18;
    private const int MaximumPermissionNameUnits = 14;
    private const int MaximumModeNameUnits = 12;
    private const int MaximumTimestampUnits = 128;
    private const int MaximumEncodedBytesPerUnit = 6;
    private const int RequiredProperties = (1 << 9) - 1;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static InvalidDataException Unavailable() =>
        new("The helper authorization registry is malformed or unsupported.");

    internal static void RequireDocumentBounds(string json) =>
        _ = GetBoundedDocumentByteCount(json);

    // Scan counts/kinds/raw escaped strings before typed deserialization can
    // allocate rows or permissions. The single contiguous byte buffer is capped.
    internal static void Preflight(string json)
    {
        var byteCount = GetBoundedDocumentByteCount(json);
        var bytes = new byte[byteCount];
        _ = StrictUtf8.GetBytes(json.AsSpan(), bytes.AsSpan());
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
        {
            MaxDepth = MaximumDepth,
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow
        });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw Unavailable();
            var count = 0;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    if (reader.Read()) throw Unavailable();
                    return;
                }

                if (++count > MaximumClients || reader.TokenType != JsonTokenType.StartObject)
                    throw Unavailable();
                ReadRecord(ref reader);
            }

            throw Unavailable();
        }
        catch (InvalidOperationException)
        {
            // GetString can reject invalid escaped Unicode; never retain its
            // exception text, path or value in the public refusal.
            throw Unavailable();
        }
    }

    internal static void RequireStoredId(string? value) =>
        RequireBoundedNonblankText(value, MaximumIdUnits);

    internal static void RequireStoredDisplayName(string? value) =>
        RequireBoundedNonblankText(value, MaximumDisplayNameUnits);

    internal static void RequireStoredHash(string? value)
    {
        if (value is null || value.Length != TokenHashUnits ||
            !value.StartsWith("sha256:", StringComparison.Ordinal)) throw Unavailable();
        foreach (var character in value.AsSpan(7))
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f') and
                not (>= 'A' and <= 'F')) throw Unavailable();
    }

    internal static string PermissionName(AgentPermission permission) => permission switch
    {
        AgentPermission.ReadMail => nameof(AgentPermission.ReadMail),
        AgentPermission.DraftMail => nameof(AgentPermission.DraftMail),
        AgentPermission.SendMail => nameof(AgentPermission.SendMail),
        AgentPermission.ModifyMail => nameof(AgentPermission.ModifyMail),
        AgentPermission.DeleteMail => nameof(AgentPermission.DeleteMail),
        AgentPermission.ReadCalendar => nameof(AgentPermission.ReadCalendar),
        AgentPermission.ModifyCalendar => nameof(AgentPermission.ModifyCalendar),
        AgentPermission.ReadContacts => nameof(AgentPermission.ReadContacts),
        AgentPermission.UseAi => nameof(AgentPermission.UseAi),
        _ => throw Unavailable()
    };

    internal static string SendModeName(SendActionMode mode) => mode switch
    {
        SendActionMode.Deny => nameof(SendActionMode.Deny),
        SendActionMode.DraftOnly => nameof(SendActionMode.DraftOnly),
        SendActionMode.ConfirmInApp => nameof(SendActionMode.ConfirmInApp),
        SendActionMode.Allow => nameof(SendActionMode.Allow),
        _ => throw Unavailable()
    };

    internal static string DestructiveModeName(DestructiveActionMode mode) => mode switch
    {
        DestructiveActionMode.Deny => nameof(DestructiveActionMode.Deny),
        DestructiveActionMode.ConfirmInApp => nameof(DestructiveActionMode.ConfirmInApp),
        DestructiveActionMode.Allow => nameof(DestructiveActionMode.Allow),
        _ => throw Unavailable()
    };

    internal static void RequireRegistrationName(string? displayName)
    {
        if (displayName is not null && displayName.Length > MaximumDisplayNameUnits)
            throw new ArgumentException("Helper names exceed the supported length.", nameof(displayName));
        if (displayName is null) return;
        try
        {
            _ = StrictUtf8.GetByteCount(displayName);
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("Helper names contain unsupported text.", nameof(displayName));
        }
    }

    internal static void RequireRegistrationPreset(McpClientPolicyPreset preset)
    {
        if (preset is not (McpClientPolicyPreset.ReadOnly or McpClientPolicyPreset.DraftOnly or
            McpClientPolicyPreset.SendWithConfirmation or McpClientPolicyPreset.SendAllowed or
            McpClientPolicyPreset.DestructiveWithConfirmation))
            throw new ArgumentOutOfRangeException(nameof(preset), preset, null);
    }

    internal static void RequireRegistrationCapacity(int count)
    {
        if (count < 0 || count >= MaximumClients)
            throw new InvalidOperationException("The helper registry has reached its supported capacity.");
    }

    private static int GetBoundedDocumentByteCount(string json)
    {
        if (json.Length > MaximumDocumentUtf16Units) throw Unavailable();
        try
        {
            var count = StrictUtf8.GetByteCount(json);
            if (count > MaximumDocumentUtf8Bytes) throw Unavailable();
            return count;
        }
        catch (EncoderFallbackException)
        {
            throw Unavailable();
        }
    }

    private static void RequireBoundedNonblankText(string? value, int maximumUnits)
    {
        if (value is null || value.Length > maximumUnits || string.IsNullOrWhiteSpace(value))
            throw Unavailable();
        try
        {
            _ = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            throw Unavailable();
        }
    }

    private static string ReadBoundedString(ref Utf8JsonReader reader, int maximumUnits)
    {
        if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName) ||
            reader.ValueSpan.Length > maximumUnits * MaximumEncodedBytesPerUnit) throw Unavailable();
        var value = reader.GetString();
        return value is not null && value.Length <= maximumUnits ? value : throw Unavailable();
    }

    private static void ReadRecord(ref Utf8JsonReader reader)
    {
        var seen = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if ((seen & RequiredProperties) != RequiredProperties) throw Unavailable();
                return;
            }

            if (reader.TokenType != JsonTokenType.PropertyName) throw Unavailable();
            var property = PropertyIndex(ReadBoundedString(ref reader, MaximumPropertyNameUnits));
            if (property < 0 || (seen & (1 << property)) != 0) throw Unavailable();
            seen |= 1 << property;
            if (!reader.Read()) throw Unavailable();
            switch (property)
            {
                case 0:
                    RequireStoredId(ReadBoundedString(ref reader, MaximumIdUnits));
                    break;
                case 1:
                    RequireStoredDisplayName(ReadBoundedString(ref reader, MaximumDisplayNameUnits));
                    break;
                case 2:
                    RequireStoredHash(ReadBoundedString(ref reader, TokenHashUnits));
                    break;
                case 3:
                    ReadPermissions(ref reader);
                    break;
                case 4:
                    if (ReadBoundedString(ref reader, MaximumModeNameUnits) is not
                        (nameof(SendActionMode.Deny) or nameof(SendActionMode.DraftOnly) or
                        nameof(SendActionMode.ConfirmInApp) or nameof(SendActionMode.Allow)))
                        throw Unavailable();
                    break;
                case 5:
                    if (ReadBoundedString(ref reader, MaximumModeNameUnits) is not
                        (nameof(DestructiveActionMode.Deny) or nameof(DestructiveActionMode.ConfirmInApp) or
                        nameof(DestructiveActionMode.Allow))) throw Unavailable();
                    break;
                case 6:
                    if (reader.TokenType != JsonTokenType.Number ||
                        !reader.TryGetInt32(out var rate) || rate <= 0) throw Unavailable();
                    break;
                case 7:
                    _ = ReadBoundedString(ref reader, MaximumTimestampUnits);
                    break;
                case 8:
                case 9:
                    if (reader.TokenType != JsonTokenType.Null)
                        _ = ReadBoundedString(ref reader, MaximumTimestampUnits);
                    break;
                default:
                    throw Unavailable();
            }
        }

        throw Unavailable();
    }

    private static void ReadPermissions(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw Unavailable();
        var count = 0;
        var seen = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) return;
            if (++count > MaximumPermissions) throw Unavailable();
            var permission = PermissionIndex(ReadBoundedString(ref reader, MaximumPermissionNameUnits));
            if (permission < 0 || (seen & (1 << permission)) != 0) throw Unavailable();
            seen |= 1 << permission;
        }

        throw Unavailable();
    }

    private static int PropertyIndex(string name) => name switch
    {
        "id" => 0,
        "displayName" => 1,
        "tokenHash" => 2,
        "permissions" => 3,
        "sendActions" => 4,
        "destructiveActions" => 5,
        "requestsPerMinute" => 6,
        "createdAt" => 7,
        "revokedAt" => 8,
        "lastSeenAt" => 9,
        _ => -1
    };

    private static int PermissionIndex(string name) => name switch
    {
        nameof(AgentPermission.ReadMail) => 0,
        nameof(AgentPermission.DraftMail) => 1,
        nameof(AgentPermission.SendMail) => 2,
        nameof(AgentPermission.ModifyMail) => 3,
        nameof(AgentPermission.DeleteMail) => 4,
        nameof(AgentPermission.ReadCalendar) => 5,
        nameof(AgentPermission.ModifyCalendar) => 6,
        nameof(AgentPermission.ReadContacts) => 7,
        nameof(AgentPermission.UseAi) => 8,
        _ => -1
    };
}
