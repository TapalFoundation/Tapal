using Tapal.Core.Contracts;
using Tapal.Core.Security;

namespace Tapal.Mcp;

public sealed record McpAuditEvent(
    DateTimeOffset Timestamp,
    string ClientId,
    string ClientDisplayName,
    string ToolName,
    string Outcome,
    string Detail);

public interface IMcpAuditSink
{
    event EventHandler<McpAuditEvent>? Recorded;

    Task RecordAsync(McpAuditEvent auditEvent, CancellationToken cancellationToken);

    IReadOnlyList<McpAuditEvent> Snapshot();
}

public sealed class InMemoryMcpAuditSink : IMcpAuditSink
{
    private readonly object gate = new();
    private readonly List<McpAuditEvent> events = [];

    public event EventHandler<McpAuditEvent>? Recorded;

    public Task RecordAsync(McpAuditEvent auditEvent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            events.Insert(0, auditEvent);
            if (events.Count > 500)
            {
                events.RemoveAt(events.Count - 1);
            }
        }

        Recorded?.Invoke(this, auditEvent);
        return Task.CompletedTask;
    }

    public IReadOnlyList<McpAuditEvent> Snapshot()
    {
        lock (gate)
        {
            return events.ToArray();
        }
    }
}

public sealed class PersistentMcpAuditSink : IMcpAuditSink
{
    private readonly IAgentAuditStore auditStore;
    private readonly InMemoryMcpAuditSink recent = new();

    public PersistentMcpAuditSink(IAgentAuditStore auditStore)
    {
        this.auditStore = auditStore;
        recent.Recorded += (_, auditEvent) => Recorded?.Invoke(this, auditEvent);
    }

    public event EventHandler<McpAuditEvent>? Recorded;

    public async Task RecordAsync(McpAuditEvent auditEvent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await auditStore.AppendAgentAuditEventAsync(
            new AgentAuditEvent(
                Id: $"mcp-{Guid.NewGuid():N}",
                Timestamp: auditEvent.Timestamp,
                ClientId: auditEvent.ClientId,
                ClientDisplayName: auditEvent.ClientDisplayName,
                Surface: "mcp",
                Action: auditEvent.ToolName,
                Outcome: auditEvent.Outcome,
                Detail: auditEvent.Detail),
            cancellationToken);
        await recent.RecordAsync(auditEvent, cancellationToken);
    }

    public IReadOnlyList<McpAuditEvent> Snapshot() => recent.Snapshot();
}
