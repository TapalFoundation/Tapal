using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed class ThunderbirdProfileDetector
{
    /// <summary>Bounded compatibility API; refuses to hide incomplete discovery.</summary>
    public IReadOnlyList<ThunderbirdProfile> Detect(string? homeDirectory = null)
    {
        // Keep the blocking compatibility API independent of a UI synchronization context.
        var result = Task.Run(() => DetectAsync(homeDirectory, ThunderbirdProfileDetectionLimits.Default,
            CancellationToken.None)).GetAwaiter().GetResult();
        if (!result.IsComplete)
            throw new IOException("Thunderbird profile discovery is incomplete; use DetectAsync to review its diagnostics.");
        return result.Profiles;
    }

    public Task<ThunderbirdProfileDetectionResult> DetectAsync(string? homeDirectory = null,
        CancellationToken cancellationToken = default) =>
        DetectAsync(homeDirectory, ThunderbirdProfileDetectionLimits.Default, cancellationToken);

    public Task<ThunderbirdProfileDetectionResult> DetectAsync(string? homeDirectory,
        ThunderbirdProfileDetectionLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ValidatePath(home, limits);
        var roots = new List<string> { Path.Combine(home, "Library", "Thunderbird"), Path.Combine(home, ".thunderbird") };
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData)) roots.Add(Path.Combine(appData, "Thunderbird"));
        var capturedRoots = roots.ToArray();
        var capturedLimits = limits with { Input = limits.Input with { } };
        return Task.Run(() => RunAsync(capturedRoots, capturedLimits, cancellationToken), cancellationToken);
    }

    public Task<ThunderbirdProfileDetectionResult> DetectRootAsync(string rootDirectory,
        ThunderbirdProfileDetectionLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        ValidatePath(rootDirectory, limits);
        var capturedLimits = limits with { Input = limits.Input with { } };
        return Task.Run(() => RunAsync([rootDirectory], capturedLimits, cancellationToken), cancellationToken);
    }

    private static async Task<ThunderbirdProfileDetectionResult> RunAsync(string[] roots,
        ThunderbirdProfileDetectionLimits limits, CancellationToken cancellationToken)
    {
        var state = new Discovery(limits, cancellationToken);
        var rootKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Exhausted) break;
            try
            {
                ValidatePath(root, limits);
                if (!state.DirectoryAvailable(root, missingIsReview: false)) continue;
                if (!rootKeys.Add(Path.GetFullPath(root))) continue;
                var ini = Path.Combine(root, "profiles.ini");
                var iniAttributes = state.AttributesIfPresent(ini);
                if (iniAttributes is not null)
                {
                    // The retained native file admission checks parent and final components.
                    var text = await BoundedLocalTextReader.ReadAsync(ini, limits.Input,
                        SourceDirectoryLinkPolicy.Reject, cancellationToken).ConfigureAwait(false);
                    var descriptors = ParseProfilesIni(root, text, limits, cancellationToken);
                    foreach (var descriptor in descriptors)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        state.AddProfile(descriptor);
                        if (state.Exhausted) break;
                    }
                }
            }
            catch (Exception error) when (IsSourceError(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.Review($"{root}: profile configuration could not be fully discovered; review source permissions and format.");
            }

            if (state.Exhausted) break;
            // A failed INI cannot authorize automatic selection: review state is retained.
            try
            {
                var directory = Path.Combine(root, "Profiles");
                if (!state.DirectoryAvailable(directory, missingIsReview: false)) continue;
                foreach (var entry in state.Entries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (state.Exhausted) break;
                    var attributes = state.AttributesIfPresent(entry);
                    if (attributes is null) { state.Review($"{entry}: profile entry disappeared during discovery."); continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    { state.Review($"{entry}: linked profile entry was not followed."); continue; }
                    if ((attributes & FileAttributes.Directory) != 0)
                        state.AddProfile(new Descriptor(Path.GetFileName(entry), entry, false, IsFallback: true));
                }
            }
            catch (Exception error) when (IsSourceError(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.Review($"{root}: fallback profile discovery is incomplete; review source permissions.");
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return state.Result();
    }

    private static IReadOnlyList<Descriptor> ParseProfilesIni(string root, string text,
        ThunderbirdProfileDetectionLimits limits, CancellationToken cancellationToken)
    {
        var result = new List<Descriptor>();
        var sectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? section = null;
        var sectionCount = 0;
        void Finish()
        {
            if (section is null) return;
            var isProfile = section.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) &&
                section.Length > 7 && section.AsSpan(7).IndexOfAnyExceptInRange('0', '9') < 0;
            if (!isProfile)
            {
                if (fields.ContainsKey("Path")) throw new FormatException("An unrecognized INI section contains a profile path.");
                return;
            }
            if (!fields.TryGetValue("Path", out var path) || string.IsNullOrWhiteSpace(path))
                throw new FormatException("A profile section has no path.");
            if (!fields.TryGetValue("IsRelative", out var relative) || relative is not "0" and not "1")
                throw new FormatException("Profile IsRelative must explicitly be 0 or 1.");
            if (relative == "1" ? Path.IsPathRooted(path) : !Path.IsPathFullyQualified(path))
                throw new FormatException("Profile path does not agree with IsRelative.");
            var resolved = relative == "1" ? Path.Combine(root, path) : path;
            ValidatePath(resolved, limits);
            var isDefault = fields.GetValueOrDefault("Default") ?? "0";
            if (isDefault is not "0" and not "1") throw new FormatException("Profile Default must be 0 or 1.");
            if (result.Count == limits.MaximumProfiles) throw new InvalidDataException("Profile count limit exceeded.");
            result.Add(new Descriptor(fields.GetValueOrDefault("Name") ?? Path.GetFileName(resolved), resolved, isDefault == "1"));
        }

        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] is ';' or '#') continue;
            if (trimmed[0] == '[')
            {
                if (trimmed[^1] != ']' || trimmed.Length <= 2) throw new FormatException("Malformed profile INI section.");
                Finish();
                if (++sectionCount > limits.MaximumSections) throw new InvalidDataException("Profile INI section limit exceeded.");
                section = trimmed[1..^1];
                if (section.Length > limits.MaximumFieldCharacters) throw new InvalidDataException("Profile INI section name is too long.");
                if (!sectionNames.Add(section)) throw new FormatException("Profile INI contains duplicate sections.");
                fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                continue;
            }
            var equals = trimmed.IndexOf('=');
            if (section is null || equals <= 0) throw new FormatException("Malformed profile INI entry.");
            var key = trimmed[..equals];
            var value = trimmed[(equals + 1)..];
            if (key.Length > limits.MaximumFieldCharacters || value.Length > limits.MaximumFieldCharacters)
                throw new InvalidDataException("Profile INI field limit exceeded.");
            if (fields.Count == limits.MaximumKeysPerSection) throw new InvalidDataException("Profile INI key limit exceeded.");
            if (!fields.TryAdd(key, value)) throw new FormatException("Profile INI contains duplicate keys.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        Finish();
        return result;
    }

    private static bool IsSourceError(Exception error) =>
        error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform } &&
        (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException or NotSupportedException);

    private static void ValidatePath(string path, ThunderbirdProfileDetectionLimits limits)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > limits.MaximumPathCharacters || path.Contains('\0'))
            throw new ArgumentException("A profile source path is missing or exceeds its path limit.");
        for (var index = 0; index < path.Length; index++)
        {
            if (char.IsLowSurrogate(path[index]) || (char.IsHighSurrogate(path[index]) &&
                (++index == path.Length || !char.IsLowSurrogate(path[index]))))
                throw new ArgumentException("A profile source path contains malformed text.");
        }
    }

    private sealed record Descriptor(string Name, string Path, bool IsDefault, bool IsFallback = false);

    private sealed class Discovery(ThunderbirdProfileDetectionLimits limits, CancellationToken cancellationToken)
    {
        private readonly List<ThunderbirdProfile> profiles = [];
        private readonly List<string> diagnostics = [];
        private readonly Dictionary<string, Descriptor> seen = new(StringComparer.Ordinal);
        private int reviews;
        private int examinedEntries;
        public bool Exhausted { get; private set; }

        public void Review(string detail)
        {
            reviews = checked(reviews + 1);
            if (diagnostics.Count < limits.MaximumDiagnostics)
                diagnostics.Add(detail.Length <= 2048 ? detail : detail[..2047] + "…");
            else diagnostics[^1] = "Further profile diagnostics omitted; ReviewCount includes every observed issue.";
        }

        public FileAttributes? AttributesIfPresent(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePath(path, limits);
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public bool DirectoryAvailable(string path, bool missingIsReview)
        {
            // Bounded lexical-component inspection is a traversal precaution,
            // not retained-directory authority or a race-proof filesystem claim.
            ValidatePath(path, limits);
            var absolute = Path.IsPathFullyQualified(path) ? path : Path.Combine(Environment.CurrentDirectory, path);
            ValidatePath(absolute, limits);
            var root = Path.GetPathRoot(absolute) ?? throw new FormatException("Profile path has no root.");
            var current = root;
            foreach (var part in absolute[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                current = Path.Combine(current, part);
                var attributes = AttributesIfPresent(current);
                if (attributes is null)
                {
                    if (missingIsReview) Review($"{path}: profile directory is missing.");
                    return false;
                }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                { Review($"{path}: linked directory component was not followed."); return false; }
                if ((attributes & FileAttributes.Directory) == 0)
                { Review($"{path}: expected a profile directory."); return false; }
            }
            return true;
        }

        public IReadOnlyList<string> Entries(string directory)
        {
            var entries = new List<string>();
            using var enumerator = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!enumerator.MoveNext()) break;
                // This single unretained entry detects an over-budget directory.
                if (examinedEntries == limits.MaximumExaminedEntries)
                {
                    Exhausted = true;
                    Review("Profile directory-entry work limit reached; remaining discovery was held.");
                    return [];
                }
                examinedEntries++;
                ValidatePath(enumerator.Current, limits);
                entries.Add(enumerator.Current);
            }
            entries.Sort(StringComparer.Ordinal);
            return entries;
        }

        public void AddProfile(Descriptor descriptor)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Exhausted) return;
            try
            {
                ValidatePath(descriptor.Path, limits);
                if (!DirectoryAvailable(descriptor.Path, missingIsReview: true)) return;
                var key = Path.GetFullPath(descriptor.Path);
                if (seen.TryGetValue(key, out var prior))
                {
                    // A fallback directory descriptor contributes no contradictory INI metadata.
                    if (!descriptor.IsFallback && (descriptor.IsDefault != prior.IsDefault ||
                        !string.Equals(descriptor.Name, prior.Name, StringComparison.Ordinal)))
                        Review($"{descriptor.Path}: repeated profile path has conflicting name or default metadata.");
                    return;
                }
                if (profiles.Count == limits.MaximumProfiles)
                { Exhausted = true; Review("Profile result limit reached; remaining discovery was held."); return; }
                var books = new List<string>();
                foreach (var file in Entries(descriptor.Path))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attributes = AttributesIfPresent(file);
                    if (attributes is null) { Review($"{file}: profile entry disappeared during discovery."); continue; }
                    var name = Path.GetFileName(file);
                    var candidate = (name.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".mab", StringComparison.OrdinalIgnoreCase)) &&
                        (name.Contains("abook", StringComparison.OrdinalIgnoreCase) || name.Contains("history", StringComparison.OrdinalIgnoreCase));
                    if (!candidate) continue;
                    if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                    { Review($"{file}: unsupported address-book entry was not selected."); continue; }
                    if (books.Count == limits.MaximumAddressBookFilesPerProfile)
                    { Review($"{descriptor.Path}: address-book candidate limit exceeded; this profile was held."); return; }
                    books.Add(file);
                }
                if (Exhausted) return;
                seen.Add(key, descriptor);
                profiles.Add(new ThunderbirdProfile(descriptor.Name, descriptor.Path, descriptor.IsDefault, Array.AsReadOnly(books.ToArray())));
            }
            catch (Exception error) when (IsSourceError(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Review($"{descriptor.Path}: profile discovery is incomplete; review source permissions and format.");
            }
        }

        public ThunderbirdProfileDetectionResult Result() => new(
            Array.AsReadOnly(profiles.ToArray()), Array.AsReadOnly(diagnostics.ToArray()), reviews == 0, reviews);
    }
}
