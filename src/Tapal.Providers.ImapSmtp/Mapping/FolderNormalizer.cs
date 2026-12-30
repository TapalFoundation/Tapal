using Tapal.Core.Domain;

namespace Tapal.Providers.ImapSmtp.Mapping;

public static class FolderNormalizer
{
    private static readonly Dictionary<string, WellKnownFolder> ExactNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["inbox"] = WellKnownFolder.Inbox,
        ["sent"] = WellKnownFolder.Sent,
        ["sent items"] = WellKnownFolder.Sent,
        ["sent mail"] = WellKnownFolder.Sent,
        ["draft"] = WellKnownFolder.Drafts,
        ["drafts"] = WellKnownFolder.Drafts,
        ["trash"] = WellKnownFolder.Trash,
        ["deleted items"] = WellKnownFolder.Trash,
        ["bin"] = WellKnownFolder.Trash,
        ["junk"] = WellKnownFolder.Junk,
        ["spam"] = WellKnownFolder.Junk,
        ["archive"] = WellKnownFolder.Archive,
        ["archives"] = WellKnownFolder.Archive,
        ["all mail"] = WellKnownFolder.AllMail
    };

    public static WellKnownFolder Normalize(string name, string? providerPath = null)
    {
        var candidate = LastSegment(providerPath) ?? name;
        if (ExactNames.TryGetValue(candidate, out var exact))
        {
            return exact;
        }

        return WellKnownFolder.Custom;
    }

    private static string? LastSegment(string? providerPath)
    {
        if (string.IsNullOrWhiteSpace(providerPath))
        {
            return null;
        }

        var separators = new[] { '/', '\\', '.' };
        return providerPath.Split(separators, StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
    }
}
