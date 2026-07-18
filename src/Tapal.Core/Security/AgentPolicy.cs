namespace Tapal.Core.Security;

public enum AgentPermission
{
    ReadMail,
    DraftMail,
    SendMail,
    ModifyMail,
    DeleteMail,
    ReadCalendar,
    ModifyCalendar,
    ReadContacts,
    UseAi
}

public enum DestructiveActionMode
{
    Deny,
    ConfirmInApp,
    Allow
}

public enum SendActionMode
{
    Deny,
    DraftOnly,
    ConfirmInApp,
    Allow
}

public sealed record AgentAccessPolicy(
    string ClientId,
    string DisplayName,
    IReadOnlySet<AgentPermission> Permissions,
    SendActionMode SendActions,
    DestructiveActionMode DestructiveActions,
    int RequestsPerMinute)
{
    public bool Can(AgentPermission permission) => Permissions.Contains(permission);

    public static AgentAccessPolicy ReadOnly(string clientId, string displayName) =>
        new(
            clientId,
            displayName,
            new HashSet<AgentPermission>
            {
                AgentPermission.ReadMail,
                AgentPermission.ReadCalendar,
                AgentPermission.ReadContacts,
                AgentPermission.UseAi
            },
            SendActionMode.Deny,
            DestructiveActionMode.Deny,
            RequestsPerMinute: 60);
}
