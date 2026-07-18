namespace Tapal.Core.Product;

public sealed record TapalMilestone(string Phase, string Name, string Outcome);

public static class TapalProductPlan
{
    public const string ProductName = "Tapal";
    public const string Runtime = ".NET + C#";
    public const string DesktopTechnology = "Avalonia";
    public const string PrivacyPrinciple = "No Tapal-operated cloud between the user and any provider.";

    public static IReadOnlyList<TapalMilestone> FoundationMilestones { get; } =
    [
        new("Phase 0", "Strategic reset", "Desktop-client-first architecture with MCP as a built-in local server."),
        new("Phase 1", "Avalonia foundation", "Cross-platform shell, MVVM, platform abstractions, and CI-ready project layout."),
        new("Phase 2", "Local store", "SQLite/FTS-backed source of truth for UI and agents."),
        new("Phase 3", "Provider engine", "Generic IMAP/SMTP/POP sync and queued write operations."),
        new("Phase 4", "Desktop client", "Store-backed mailbox UI with compose, search, audit, and safe HTML reading."),
        new("Phase 5", "MCP access", "Local stdio and loopback HTTP agent access with per-client policy."),
        new("Phase 6", "Parity foundations", "Triage rules, bulk previews, iMIP invite handling, and local Apple Mail/Thunderbird migration foundations."),
        new("Phase 7", "Native provider backends", "Gmail API and Microsoft Graph sync/replay foundations plus hardened provider setup matrix."),
        new("Phase 8", "Personal information layer", "Unified calendar/contact store, DAV and native provider sync, desktop PIM views, and MCP calendar/contact tools."),
        new("Phase 9", "AI-native layer", "Local-first mailbox intelligence, opt-in embeddings, suggestion-only workflows, and MCP AI tools."),
        new("Phase 10", "Release hardening", "Packaging manifests, signing gates, crash sanitization, performance budgets, security review, and migration guides.")
    ];
}
