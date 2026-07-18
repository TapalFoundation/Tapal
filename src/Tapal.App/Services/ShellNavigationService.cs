namespace Tapal.App.Services;

public enum ShellSection
{
    Inbox,
    Clean,
    Providers,
    Audit,
    Settings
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

public sealed class ShellNavigationService : IShellNavigationService
{
    public IReadOnlyList<ShellNavigationItem> Items { get; } =
    [
        new(ShellSection.Inbox, "Inbox", "Unified mail surface"),
        new(ShellSection.Clean, "Clean", "Cleaning Assistant workspace"),
        new(ShellSection.Providers, "Providers", "IMAP, Gmail, Graph"),
        new(ShellSection.Audit, "Activity", "User and helper activity"),
        new(ShellSection.Settings, "Settings", "Accounts, mail behavior, privacy")
    ];

    public ShellNavigationItem DefaultItem => Items[0];
}
