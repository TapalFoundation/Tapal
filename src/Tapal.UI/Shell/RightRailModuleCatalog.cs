namespace Tapal.App.Services;

// Stable module identities and canonical display order. The current XAML rail
// still renders this order directly; Settings and native AX can consume this
// catalog when the full preference owner is installed.
internal enum RightRailModuleKind
{
    Mail,
    Cleanup,
    Calendar,
    Contacts,
    Tasks,
    Files,
    Assistant,
    MailSetup,
    Helpers,
    Activity,
    Settings,
    Commands,
    Shortcuts,
    Journal
}

internal sealed record RightRailModuleDescriptor(
    RightRailModuleKind Kind,
    string Id,
    string Label,
    string GroupId,
    string NativeActionId,
    bool IsLockedCore);

internal static class RightRailModuleCatalog
{
    // Core entries must stay reachable when optional modules become hideable.
    // Compose, privacy and recovery retain their existing non-rail entry points.
    private static readonly IReadOnlyList<RightRailModuleDescriptor> CanonicalModules =
        ShellModuleCatalog.RightRailModules;

    public static IReadOnlyList<RightRailModuleDescriptor> All => CanonicalModules;

    public static RightRailModuleDescriptor? FindByNativeAction(string actionId)
    {
        foreach (var module in CanonicalModules)
        {
            if (string.Equals(module.NativeActionId, actionId, StringComparison.OrdinalIgnoreCase))
            {
                return module;
            }
        }

        return null;
    }
}
