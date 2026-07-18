namespace Tapal.Core.Security;

public sealed record AgentAuditEvent(
    string Id,
    DateTimeOffset Timestamp,
    string ClientId,
    string ClientDisplayName,
    string Surface,
    string Action,
    string Outcome,
    string Detail);
