namespace Tapal.App.Services;

public enum ShellSection
{
    Inbox,
    Clean,
    Providers,
    Audit,
    Settings,
    Calendar,
    Journal,
    Chat,
    Tasks
}

public sealed record ShellNavigationItem(
    ShellSection Section,
    string Title,
    string Description);

public interface IShellNavigationService
{
    IReadOnlyList<ShellNavigationItem> Items { get; }

    ShellNavigationItem DefaultItem { get; }
}

// Host module identity and copy belong to Tapal. The shared navigation renderer
// receives only a projection; an ID never grants route or feature authority.
internal sealed record ShellModuleDescriptor(
    string Id,
    ShellSection? Section,
    string Title,
    string Description,
    string? CommunicationLabelKey,
    RightRailModuleDescriptor? RailModule = null,
    int RailOrder = -1);

internal static class ShellModuleCatalog
{
    private static readonly IReadOnlyList<ShellModuleDescriptor> Modules =
        Array.AsReadOnly(new ShellModuleDescriptor[]
        {
            new("mail", ShellSection.Inbox, "Inbox", "Unified mail surface", "mail.shell.mode.mail.label", new(RightRailModuleKind.Mail, "mail", "Mail", "mail-cleanup", "rail-open-mail", true), 0),
            new("calendar", ShellSection.Calendar, "Calendar", "Local agenda, month, events, and reminders", "calendar.workspace.title", new(RightRailModuleKind.Calendar, "calendar", "Calendar", "people", "rail-open-calendar", false), 2),
            new("chat", ShellSection.Chat, "Chat", "Original local peer history and explicit provider sessions", "peer-chat.title"),
            new("tasks", ShellSection.Tasks, "To-do", "Local tasks, due dates, reminders, and source links.", "tasks.workspace.title", new(RightRailModuleKind.Tasks, "tasks", "Tasks", "follow-through", "rail-open-tasks", false), 5),
            new("journal", ShellSection.Journal, "Journal", "Private local notes and original source links", "journal.title", new(RightRailModuleKind.Journal, "journal", "Journal", "people", "rail-open-journal", false), 3),
            new("clean", ShellSection.Clean, "Clean", "Cleaning Assistant workspace", null, new(RightRailModuleKind.Cleanup, "cleanup", "Cleanup", "mail-cleanup", "rail-open-cleaning", true), 1),
            new("providers", ShellSection.Providers, "Providers", "IMAP, Gmail, Graph", null, new(RightRailModuleKind.MailSetup, "mail-setup", "Mail Setup", "setup-support", "rail-open-providers", true), 8),
            new("audit", ShellSection.Audit, "Activity", "User and helper activity", null, new(RightRailModuleKind.Activity, "activity", "Activity", "setup-support", "rail-open-audit", false), 10),
            new("settings", ShellSection.Settings, "Settings", "Accounts, mail behavior, privacy", null, new(RightRailModuleKind.Settings, "settings", "Settings", "setup-support", "rail-open-settings", true), 11),
            new("calls", null, "Calls", "Unavailable communication route", "mail.shell.mode.calls.unavailable.name"),
            new("meetings", null, "Meetings", "Unavailable communication route", "mail.shell.mode.meetings.unavailable.name"),
            new("files", null, "Files", "Unavailable communication route", "mail.shell.mode.files.unavailable.name", new(RightRailModuleKind.Files, "files", "Files", "assist", "rail-open-files", false), 6),
            new("contacts", null, "Contacts", "", null, new(RightRailModuleKind.Contacts, "contacts", "Contacts", "people", "rail-open-contacts", false), 4),
            new("assistant", null, "Assistant", "", null, new(RightRailModuleKind.Assistant, "assistant", "Assistant", "assist", "rail-open-ai", false), 7),
            new("helpers", null, "Helpers", "", null, new(RightRailModuleKind.Helpers, "helpers", "Helpers", "setup-support", "rail-open-agents", false), 9),
            new("commands", null, "Commands", "", null, new(RightRailModuleKind.Commands, "commands", "Commands", "setup-support", "rail-open-command", true), 12),
            new("shortcuts", null, "Shortcuts", "", null, new(RightRailModuleKind.Shortcuts, "shortcuts", "Shortcuts", "setup-support", "rail-open-shortcuts", false), 13)
        });

    internal static IReadOnlyList<ShellModuleDescriptor> CommunicationModules { get; } =
        Array.AsReadOnly(Modules.Where(module => module.CommunicationLabelKey is not null).ToArray());

    internal static IReadOnlyList<RightRailModuleDescriptor> RightRailModules { get; } =
        Array.AsReadOnly(Modules.Where(module => module.RailModule is not null)
            .OrderBy(module => module.RailOrder).Select(module => module.RailModule!).ToArray());

    internal static IReadOnlyList<ShellNavigationItem> CreateNavigationItems() =>
        Array.AsReadOnly(Modules.Where(module => module.Section is not null)
            .Select(module => new ShellNavigationItem(module.Section!.Value, module.Title, module.Description)).ToArray());

    internal static ShellModuleDescriptor? FindCommunicationModule(string id) =>
        CommunicationModules.FirstOrDefault(module => string.Equals(module.Id, id, StringComparison.Ordinal));

    internal static string? CommunicationIdForSection(ShellSection section) =>
        CommunicationModules.FirstOrDefault(module => module.Section == section)?.Id;
}

public sealed class ShellNavigationService : IShellNavigationService
{
    public IReadOnlyList<ShellNavigationItem> Items { get; } = ShellModuleCatalog.CreateNavigationItems();

    public ShellNavigationItem DefaultItem => Items[0];
}
