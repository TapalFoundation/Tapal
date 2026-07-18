using Tapal.Core.Security;

namespace Tapal.Mcp;

public enum McpClientPolicyPreset
{
    ReadOnly,
    DraftOnly,
    SendWithConfirmation,
    SendAllowed,
    DestructiveWithConfirmation
}

public sealed record McpClientPolicyTemplate(
    McpClientPolicyPreset Preset,
    string DisplayName,
    string Description);

public static class McpClientPolicies
{
    public static IReadOnlyList<McpClientPolicyTemplate> Presets { get; } =
    [
        new(
            McpClientPolicyPreset.ReadOnly,
            "Read-only",
            "Read mail, calendar, and contacts only."),
        new(
            McpClientPolicyPreset.DraftOnly,
            "Draft-only",
            "Read mail and prepare local drafts."),
        new(
            McpClientPolicyPreset.SendWithConfirmation,
            "Send with confirmation",
            "Read mail and request in-app approval before sending."),
        new(
            McpClientPolicyPreset.SendAllowed,
            "Send allowed",
            "Read mail, draft, and queue sends without approval."),
        new(
            McpClientPolicyPreset.DestructiveWithConfirmation,
            "Destructive with confirmation",
            "Read, draft, modify, and request approval for destructive actions.")
    ];

    public static AgentAccessPolicy Create(
        McpClientPolicyPreset preset,
        string clientId,
        string displayName) =>
        preset switch
        {
            McpClientPolicyPreset.ReadOnly => AgentAccessPolicy.ReadOnly(clientId, displayName),
            McpClientPolicyPreset.DraftOnly => new AgentAccessPolicy(
                clientId,
                displayName,
                MailReadPermissions([AgentPermission.DraftMail]),
                SendActionMode.DraftOnly,
                DestructiveActionMode.Deny,
                RequestsPerMinute: 60),
            McpClientPolicyPreset.SendWithConfirmation => new AgentAccessPolicy(
                clientId,
                displayName,
                MailReadPermissions([AgentPermission.DraftMail, AgentPermission.SendMail]),
                SendActionMode.ConfirmInApp,
                DestructiveActionMode.Deny,
                RequestsPerMinute: 60),
            McpClientPolicyPreset.SendAllowed => new AgentAccessPolicy(
                clientId,
                displayName,
                MailReadPermissions([AgentPermission.DraftMail, AgentPermission.SendMail]),
                SendActionMode.Allow,
                DestructiveActionMode.Deny,
                RequestsPerMinute: 60),
            McpClientPolicyPreset.DestructiveWithConfirmation => new AgentAccessPolicy(
                clientId,
                displayName,
                MailReadPermissions(
                    [
                        AgentPermission.DraftMail,
                        AgentPermission.SendMail,
                        AgentPermission.ModifyMail,
                        AgentPermission.DeleteMail,
                        AgentPermission.ModifyCalendar
                    ]),
                SendActionMode.ConfirmInApp,
                DestructiveActionMode.ConfirmInApp,
                RequestsPerMinute: 120),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null)
        };

    public static string Describe(AgentAccessPolicy policy)
    {
        if (policy.DestructiveActions == DestructiveActionMode.ConfirmInApp)
        {
            return "Destructive actions require confirmation";
        }

        return policy.SendActions switch
        {
            SendActionMode.Allow => "Send allowed",
            SendActionMode.ConfirmInApp => "Send requires confirmation",
            SendActionMode.DraftOnly => "Draft-only",
            _ => "Read-only"
        };
    }

    private static IReadOnlySet<AgentPermission> MailReadPermissions(
        IReadOnlyList<AgentPermission> additionalPermissions)
    {
        var permissions = new HashSet<AgentPermission>
        {
            AgentPermission.ReadMail,
            AgentPermission.ReadCalendar,
            AgentPermission.ReadContacts,
            AgentPermission.UseAi
        };

        foreach (var permission in additionalPermissions)
        {
            permissions.Add(permission);
        }

        return permissions;
    }
}
