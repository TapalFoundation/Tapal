using Tapal.Core.Security;

namespace Tapal.Mcp;

public sealed record AgentClient(
    string Id,
    string DisplayName,
    string TokenHash,
    AgentAccessPolicy Policy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastSeenAt = null);
