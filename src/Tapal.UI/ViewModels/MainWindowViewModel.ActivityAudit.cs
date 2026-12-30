using Tapal.Ai;
using Tapal.Mcp;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private static string DescribeActivityAiWorkflow(AiWorkflowKind kind) => kind switch
    {
        AiWorkflowKind.SummarizeInbox => "Inbox summary",
        AiWorkflowKind.PrepareReply => "Reply prep",
        AiWorkflowKind.DraftReply => "Reply draft",
        AiWorkflowKind.TriageInbox => "Inbox triage",
        AiWorkflowKind.CleanNewsletters => "Newsletter cleanup",
        AiWorkflowKind.ExtractTasks => "Task extraction",
        AiWorkflowKind.MeetingPrep => "Meeting prep",
        AiWorkflowKind.FollowUpReminders => "Follow-up reminders",
        AiWorkflowKind.DetectVip => "VIP detection",
        AiWorkflowKind.InboxZeroCoach => "Inbox zero coaching",
        _ => "Unsupported workflow"
    };

    private static string DescribeActivityHelperAction(string action) =>
        action == "tools/list" || McpToolCatalog.Tools.Any(tool => tool.Name == action)
            ? action
            : "Unrecognized helper action";

    private static string DescribeActivityHelperOutcome(string outcome) =>
        outcome.ToLowerInvariant() switch
        {
            "allowed" => "Allowed; private request details omitted",
            "denied" => "Denied; private request details omitted",
            "failed" => "Failed; private request details omitted",
            "error" => "Error; private request details omitted",
            "requires_confirmation" => "Confirmation required; private request details omitted",
            "rate_limited" => "Rate limited; request denied; private request details omitted",
            "blocked" => "Blocked; private request details omitted",
            _ => "Recorded; private request details omitted"
        };

    // Callers supply action summaries, counts, typed outcomes or operational metadata.
    // Never pass message content, addresses, filenames, search text or free-form errors.
    private void AddAudit(string actor, string action, string target)
    {
        AddAudit(DateTimeOffset.UtcNow, actor, action, target);
    }

    private void AddAudit(DateTimeOffset timestamp, string actor, string action, string target)
    {
        AuditLog.Insert(0, new AuditLogEntryViewModel(timestamp, actor, action, target));
        while (AuditLog.Count > 100)
        {
            AuditLog.RemoveAt(AuditLog.Count - 1);
        }
    }

    private bool AddAuditOwned(string actor, string action, string target, Func<bool> owns)
    {
        if (!MutateMailRefreshCollection(AuditLog,
                () => AuditLog.Insert(0, new AuditLogEntryViewModel(DateTimeOffset.UtcNow, actor, action, target)), owns)) return false;
        while (AuditLog.Count > 100)
        {
            if (!MutateMailRefreshCollection(AuditLog,
                    () => AuditLog.RemoveAt(AuditLog.Count - 1), owns)) return false;
        }
        return owns();
    }

    private async Task LoadPersistedAgentAuditAsync(CancellationToken cancellationToken)
    {
        var events = await agentAuditStore.ListAgentAuditEventsAsync(100, cancellationToken);
        foreach (var auditEvent in events.Reverse())
        {
            AddAudit(
                auditEvent.Timestamp,
                $"Agent: {auditEvent.ClientDisplayName}",
                DescribeActivityHelperAction(auditEvent.Action),
                DescribeActivityHelperOutcome(auditEvent.Outcome));
        }
    }

    private void OnMcpAuditRecorded(object? sender, McpAuditEvent auditEvent)
    {
        RequireHeadlessCallbackActor();
        void AddEntry() => AddAudit(
            auditEvent.Timestamp,
            $"Agent: {auditEvent.ClientDisplayName}",
            DescribeActivityHelperAction(auditEvent.ToolName),
            DescribeActivityHelperOutcome(auditEvent.Outcome));
        DispatchToUiThread(AddEntry);
    }

}
