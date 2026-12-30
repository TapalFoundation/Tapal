namespace Tapal.Mcp;

public sealed record McpToolDefinition(
    string Name,
    string Category,
    bool ReadOnly,
    bool Destructive,
    bool Idempotent);

public static class McpToolCatalog
{
    public const int LegacyCompatibilityToolCount = 27;

    public static int ExtensionToolCount => Tools.Count - LegacyCompatibilityToolCount;

    public static IReadOnlyList<McpToolDefinition> Tools { get; } =
    [
        new("mail_accounts", "Discovery", true, false, true),
        new("mail_account_stats", "Discovery", true, false, true),
        new("mail_count", "Discovery", true, false, true),
        new("mail_count_all", "Discovery", true, false, true),
        new("mail_stats_all", "Discovery", true, false, true),
        new("mail_list", "Read", true, false, false),
        new("mail_read", "Read", true, false, true),
        new("mail_search", "Read", true, false, false),
        new("mail_triage", "Read", true, false, false),
        new("mail_categorize", "Read", true, false, false),
        new("mail_flag", "Manage", false, false, true),
        new("mail_mark_read", "Manage", false, false, true),
        new("mail_move", "Manage", false, true, false),
        new("mail_compose", "Compose", false, true, false),
        new("mail_reply", "Compose", false, true, false),
        new("mail_forward", "Compose", false, true, false),
        new("mail_draft_publish", "Compose", false, true, true),
        new("mail_draft_observe", "Read", true, false, true),
        new("mail_batch", "Manage", false, true, false),
        new("mail_trash", "Manage", false, true, false),
        new("mail_bulk_delete", "Manage", false, true, false),
        new("mail_calendar_invites", "Calendar", true, false, false),
        new("mail_calendar_respond", "Calendar", false, true, false),
        new("mail_calendar_respond_ui", "Calendar", false, true, false),
        new("calendar_list", "Calendar", true, false, true),
        new("calendar_events", "Calendar", true, false, false),
        new("calendar_search", "Calendar", true, false, false),
        new("calendar_create_event", "Calendar", false, true, false),
        new("calendar_delete_event", "Calendar", false, true, false),
        new("calendar_read_for_edit", "Calendar", true, false, true),
        new("calendar_update_event", "Calendar", false, true, false),
        new("calendar_write_occurrence", "Calendar", false, true, false),
        new("calendar_restore_occurrence", "Calendar", false, true, false),
        new("contact_list", "Contacts", true, false, false),
        new("contact_search", "Contacts", true, false, false),
        new("contact_card", "Contacts", true, false, true),
        new("ai_overview", "AI", true, false, false),
        new("ai_summarize_thread", "AI", true, false, false),
        new("ai_workflow", "AI", true, false, true)
    ];
}
