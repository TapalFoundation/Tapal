namespace Tapal.Import.Thunderbird;

public sealed class ThunderbirdProfileDetector
{
    public IReadOnlyList<ThunderbirdProfile> Detect(string? homeDirectory = null)
    {
        var roots = CandidateRoots(homeDirectory).Where(Directory.Exists).ToArray();
        var profiles = new List<ThunderbirdProfile>();
        foreach (var root in roots)
        {
            var profilesIni = Path.Combine(root, "profiles.ini");
            if (File.Exists(profilesIni))
            {
                profiles.AddRange(ParseProfilesIni(root, File.ReadAllLines(profilesIni)));
            }

            profiles.AddRange(Directory.EnumerateDirectories(Path.Combine(root, "Profiles"))
                .Where(directory => profiles.All(profile => !Path.GetFullPath(profile.Path).Equals(Path.GetFullPath(directory), StringComparison.OrdinalIgnoreCase)))
                .Select(directory => ToProfile(Path.GetFileName(directory), directory, isDefault: false)));
        }

        return profiles;
    }

    private static IEnumerable<string> CandidateRoots(string? homeDirectory)
    {
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, "Library", "Thunderbird");
        yield return Path.Combine(home, ".thunderbird");

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            yield return Path.Combine(appData, "Thunderbird");
        }
    }

    private static IEnumerable<ThunderbirdProfile> ParseProfilesIni(string root, IReadOnlyList<string> lines)
    {
        var section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Concat(["[end]"]))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (section.TryGetValue("Path", out var path))
                {
                    var isRelative = section.TryGetValue("IsRelative", out var relative) && relative == "1";
                    var resolved = isRelative ? Path.Combine(root, path) : path;
                    yield return ToProfile(
                        section.GetValueOrDefault("Name") ?? Path.GetFileName(resolved),
                        resolved,
                        section.TryGetValue("Default", out var isDefault) && isDefault == "1");
                }

                section = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }

            var equals = trimmed.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                section[trimmed[..equals]] = trimmed[(equals + 1)..];
            }
        }
    }

    private static ThunderbirdProfile ToProfile(string name, string path, bool isDefault) =>
        new(
            name,
            path,
            isDefault,
            Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly)
                    .Where(file =>
                        file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                        file.EndsWith(".mab", StringComparison.OrdinalIgnoreCase))
                    .Where(file => Path.GetFileName(file).Contains("abook", StringComparison.OrdinalIgnoreCase) ||
                                   Path.GetFileName(file).Contains("history", StringComparison.OrdinalIgnoreCase))
                    .ToArray()
                : []);
}
