using System.Security.Cryptography;
using System.Text;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

/// <summary>
/// Reads configured roots only. An external selection must match the exact
/// profile, configured root key and path; it grants no sibling authority.
/// Path/attribute checks are best effort and do not provide native race-proof identity.
/// </summary>
public static class ThunderbirdConfiguredMailboxDiscovery
{
    public static Task<ThunderbirdMailboxDiscoveryResult> DiscoverAsync(string profileDirectory,
        ThunderbirdDiscoveryLimits limits, CancellationToken cancellationToken) =>
        DiscoverAsync(profileDirectory, limits, Array.Empty<ThunderbirdExternalRootSelection>(), cancellationToken);

    public static Task<ThunderbirdMailboxDiscoveryResult> DiscoverAsync(string profileDirectory,
        ThunderbirdDiscoveryLimits limits, IReadOnlyCollection<ThunderbirdExternalRootSelection> selectedExternalRoots,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ArgumentNullException.ThrowIfNull(limits); limits.Validate();
        ArgumentNullException.ThrowIfNull(selectedExternalRoots);
        cancellationToken.ThrowIfCancellationRequested();
        if (selectedExternalRoots.Count > limits.MaximumServers)
            throw new ArgumentException("Too many selected roots.", nameof(selectedExternalRoots));
        var profile = NormalizeAbsolute(profileDirectory);
        var selected = new Dictionary<string, ThunderbirdExternalRootSelection>(PathComparer);
        foreach (var root in selectedExternalRoots)
        {
            if (root is null ||
                !PathComparer.Equals(NormalizeAbsolute(root.ProfileDirectory), profile) ||
                !PathComparer.Equals(NormalizeAbsolute(root.PhysicalPath), root.PhysicalPath) ||
                root.PhysicalPath == profile ||
                root.PhysicalPath.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                !selected.TryAdd(root.PhysicalPath, root))
                throw new ArgumentException("Selected roots must be unique held external roots from this exact profile.", nameof(selectedExternalRoots));
        }
        return new Scan(profile, limits, selected, cancellationToken).RunAsync();
    }

    // Case-sensitive directories can exist on every supported platform. Only
    // exact lexical equality is established without native identity evidence.
    private static StringComparer PathComparer => StringComparer.Ordinal;
    private static string NormalizeAbsolute(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new ArgumentException("A fully qualified path without control characters is required.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    private static string Key(string kind, params string[] parts)
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join('\u001f', parts));
        try { return kind + Convert.ToHexStringLower(SHA256.HashData(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class Scan(string profile, ThunderbirdDiscoveryLimits limits,
        Dictionary<string, ThunderbirdExternalRootSelection> selected, CancellationToken ct)
    {
        private readonly List<ThunderbirdDiscoveryDiagnostic> diagnostics = [];
        private readonly List<ThunderbirdRootDiscovery> roots = [];
        private readonly List<ThunderbirdMailboxDiscovery> mailboxes = [];
        private bool incomplete;
        private bool budgetExhausted;
        private int examined;
        private string? preferencesFingerprint;

        internal async Task<ThunderbirdMailboxDiscoveryResult> RunAsync()
        {
            Dictionary<string, ThunderbirdPreference> prefs;
            var prefsPath = Path.Combine(profile, "prefs.js");
            try
            {
                RejectSymlinkAncestors(prefsPath);
                prefs = await ReadPreferencesAsync(prefsPath);
            }
            catch (Exception error) when (
                (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or DecoderFallbackException) &&
                error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform })
            {
                ct.ThrowIfCancellationRequested();
                Add(error is InvalidDataException or SourceAdmissionException { Reason: SourceAdmissionFailureReason.TooLarge }
                    ? ThunderbirdDiscoveryCode.LimitReached :
                    error is FormatException or DecoderFallbackException ? ThunderbirdDiscoveryCode.InvalidPreferences : ThunderbirdDiscoveryCode.PreferencesUnavailable,
                    prefsPath, null, "Profile preferences could not be read or interpreted completely.");
                return Finish([]);
            }
            var servers = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                var accounts = StringPref(prefs, "mail.accountmanager.accounts");
                if (accounts is not null)
                    foreach (var account in accounts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!ValidIdentifier(account)) { Add(ThunderbirdDiscoveryCode.MissingConfiguration, prefsPath, null, "Invalid active account key."); continue; }
                        var server = StringPref(prefs, $"mail.account.{account}.server");
                        if (!ValidIdentifier(server)) { Add(ThunderbirdDiscoveryCode.MissingConfiguration, prefsPath, null, $"Active account {account} has no valid server reference."); continue; }
                        servers.Add(server!);
                    }
                var local = StringPref(prefs, "mail.accountmanager.localfoldersserver");
                if (local is not null)
                {
                    if (ValidIdentifier(local)) servers.Add(local);
                    else Add(ThunderbirdDiscoveryCode.MissingConfiguration, prefsPath, null, "Invalid local-folders server reference.");
                }
            }
            catch (FormatException)
            {
                Add(ThunderbirdDiscoveryCode.InvalidPreferences, prefsPath, null, "Profile preferences could not be interpreted.");
                return Finish(prefs.Values);
            }
            if (servers.Count == 0) Add(ThunderbirdDiscoveryCode.MissingConfiguration, prefsPath, null, "No active configured mail server roots were found; no whole-profile fallback was used.");
            if (servers.Count > limits.MaximumServers)
            {
                Add(ThunderbirdDiscoveryCode.LimitReached, prefsPath, null, "Configured server count exceeds the discovery limit; no roots were scanned.");
                return Finish(prefs.Values);
            }
            var proposals = new List<ThunderbirdRootDiscovery>();
            foreach (var server in servers)
            {
                ct.ThrowIfCancellationRequested();
                var kind = ThunderbirdStoreKind.Unsupported;
                string? path = null;
                try
                {
                    var prefix = $"mail.server.{server}.";
                    var contract = StringPref(prefs, prefix + "storeContractID");
                    kind = contract switch
                    {
                        null or "" or "@mozilla.org/msgstore/berkeleystore;1" => ThunderbirdStoreKind.Berkeley,
                        "@mozilla.org/msgstore/maildirstore;1" => ThunderbirdStoreKind.ThunderbirdMaildir,
                        _ => ThunderbirdStoreKind.Unsupported
                    };
                    if (kind == ThunderbirdStoreKind.Unsupported)
                    {
                        Add(ThunderbirdDiscoveryCode.UnsupportedStore, prefsPath, server, "Configured store contract is unsupported.");
                        proposals.Add(Root(server, null, kind, ThunderbirdRootState.Unsupported)); continue;
                    }
                    var relative = StringPref(prefs, prefix + "directory-rel");
                    string? relativePath = null;
                    if (relative is not null)
                    {
                        if (!relative.StartsWith("[ProfD]", StringComparison.Ordinal) || relative.Any(char.IsControl))
                            throw new ArgumentException("Unsupported profile-relative directory descriptor.");
                        var descriptor = relative[7..];
                        if (descriptor.Contains('\\') || Path.IsPathRooted(descriptor))
                            throw new ArgumentException("Unsupported profile-relative path separators.");
                        var namedComponent = false;
                        var components = descriptor.Length == 0 ? Array.Empty<string>() : descriptor.Split('/');
                        for (var componentIndex = 0; componentIndex < components.Length; componentIndex++)
                        {
                            var component = components[componentIndex];
                            if (component == ".." && !namedComponent) continue;
                            if (component.Length == 0 && !namedComponent && componentIndex == components.Length - 1 && componentIndex > 0) continue;
                            if (component is "" or "." or "..")
                                throw new ArgumentException("Only leading ../ components are supported in a relative descriptor.");
                            namedComponent = true;
                        }
                        relativePath = descriptor.Length == 0 ? profile : NormalizeAbsolute(Path.GetFullPath(descriptor, profile));
                    }
                    // Mozilla prefers a resolved relative descriptor. Copied
                    // profiles commonly retain a stale absolute path; do not
                    // normalize or require agreement with that unused fallback.
                    var absolute = relativePath is null ? StringPref(prefs, prefix + "directory") : null;
                    path = relativePath ?? (absolute is null ? null : NormalizeAbsolute(absolute));
                    if (path is null) throw new ArgumentException("No configured directory root; inferred protocol defaults are not scanned.");
                    var external = !WithinProfile(path);
                    var configuredKey = Key("thunderbird-root-v1-", profile, path, kind.ToString());
                    var state = external && (!selected.TryGetValue(path, out var selection) ||
                        !PathComparer.Equals(selection.RootKey, configuredKey) ||
                        !string.Equals(selection.PreferencesFingerprint, preferencesFingerprint, StringComparison.Ordinal))
                        ? ThunderbirdRootState.RequiresExternalApproval : ThunderbirdRootState.Ready;
                    if (state == ThunderbirdRootState.RequiresExternalApproval)
                        Add(ThunderbirdDiscoveryCode.ExternalRootApprovalRequired, path, server, "Configured external root requires explicit selection before enumeration.");
                    proposals.Add(Root(server, path, kind, state));
                }
                catch (Exception error) when (error is ArgumentException or IOException or FormatException)
                {
                    Add(ThunderbirdDiscoveryCode.UnsupportedPath, prefsPath, server, "Configured mailbox path could not be admitted.");
                    proposals.Add(Root(server, path, kind, ThunderbirdRootState.Unsupported));
                }
            }
            // Stable root keys omit server lists: aliases/reordering cannot change
            // a root's identity. Distinct native/case aliases are not proven equal.
            var possibleAliases = new HashSet<string>(StringComparer.Ordinal);
            foreach (var variants in proposals.Where(root => root.PhysicalPath is not null)
                         .GroupBy(root => root.PhysicalPath!, StringComparer.OrdinalIgnoreCase))
            {
                var paths = variants.Select(root => root.PhysicalPath!).Distinct(StringComparer.Ordinal).ToArray();
                if (paths.Length <= 1) continue;
                foreach (var path in paths) possibleAliases.Add(path);
                Add(ThunderbirdDiscoveryCode.PossibleRootAlias, paths[0], null,
                    "Case-variant configured roots were retained separately; native alias equivalence is unknown.");
            }
            var ready = proposals.Where(root => root.PhysicalPath is not null && root.State is ThunderbirdRootState.Ready or ThunderbirdRootState.RequiresExternalApproval)
                .GroupBy(root => root.PhysicalPath!, PathComparer).OrderBy(group => group.Key, StringComparer.Ordinal);
            roots.AddRange(proposals.Where(root => root.PhysicalPath is null || root.State is not (ThunderbirdRootState.Ready or ThunderbirdRootState.RequiresExternalApproval)));
            foreach (var group in ready)
            {
                ct.ThrowIfCancellationRequested();
                var members = group.ToArray();
                var serverKeys = Array.AsReadOnly(members.SelectMany(root => root.ServerKeys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
                var root = members[0] with { ServerKeys = serverKeys };
                if (root.IsExternal && root.State == ThunderbirdRootState.Ready &&
                    selected.TryGetValue(group.Key, out var selection) &&
                    !selection.ServerKeys.SequenceEqual(serverKeys, StringComparer.Ordinal))
                {
                    Add(ThunderbirdDiscoveryCode.ExternalRootApprovalRequired, group.Key, null,
                        "Configured external root server references changed since selection; rediscovery is required.");
                    root = root with { State = ThunderbirdRootState.RequiresExternalApproval };
                }
                if (members.Select(item => item.StoreKind).Distinct().Count() != 1)
                {
                    Add(ThunderbirdDiscoveryCode.ConflictingRootStores, group.Key, null, "Multiple configured stores disagree about one root; it was not scanned.");
                    roots.Add(root with
                    {
                        State = ThunderbirdRootState.ConflictingConfiguration,
                        StableKey = Key("thunderbird-root-v1-", profile, group.Key, "ConflictingConfiguration")
                    }); continue;
                }
                if (members.Length > 1)
                    Add(ThunderbirdDiscoveryCode.DuplicateRoot, group.Key, null, "Configured server aliases share one root; enumerate it once.", false);
                if (possibleAliases.Contains(group.Key))
                {
                    // A case-variant path can name the same native directory.
                    // Do not enumerate either spelling under an unproved selection.
                    roots.Add(root with { State = ThunderbirdRootState.Incomplete });
                    continue;
                }
                if (root.State == ThunderbirdRootState.Ready)
                {
                    var before = reviewCount;
                    try
                    {
                        RejectSymlinkAncestors(group.Key);
                        if ((File.GetAttributes(group.Key) & FileAttributes.Directory) == 0)
                            throw new IOException("Configured mailbox root is not a directory.");
                        DiscoverLevel(root, group.Key, "", 0);
                        if (budgetExhausted || reviewCount != before || possibleAliases.Contains(group.Key)) root = root with { State = ThunderbirdRootState.Incomplete };
                    }
                    catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                    {
                        ct.ThrowIfCancellationRequested();
                        Add(ThunderbirdDiscoveryCode.MissingRoot, group.Key, null, "Configured mailbox root is missing.");
                        root = root with { State = ThunderbirdRootState.Missing };
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        ct.ThrowIfCancellationRequested();
                        Add(ThunderbirdDiscoveryCode.SourceUnavailable, group.Key, null, "Configured mailbox root could not be read completely.");
                        root = root with { State = ThunderbirdRootState.Unavailable };
                    }
                }
                roots.Add(root);
            }
            return Finish(prefs.Values);
        }

        private ThunderbirdRootDiscovery Root(string server, string? path, ThunderbirdStoreKind kind, ThunderbirdRootState state) =>
            new(Key("thunderbird-root-v1-", profile, path is null ? "unresolved:" + server : path, kind.ToString()),
                Array.AsReadOnly(new[] { server }), path, kind, state, path is not null && !WithinProfile(path));
        private bool WithinProfile(string path) => PathComparer.Equals(path, profile) ||
            path.StartsWith(Path.EndsInDirectorySeparator(profile) ? profile : profile + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        private static bool ValidIdentifier(string? value) => !string.IsNullOrEmpty(value) && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');
        private static string? StringPref(Dictionary<string, ThunderbirdPreference> prefs, string name)
        {
            if (!prefs.TryGetValue(name, out var preference)) return null;
            if (preference.IsAmbiguous)
                throw new FormatException($"Preference {name} has conflicting values.");
            return preference.Kind == ThunderbirdPreferenceKind.String
                ? preference.Value : throw new FormatException($"Preference {name} is not a string.");
        }

        private async Task<Dictionary<string, ThunderbirdPreference>> ReadPreferencesAsync(string path)
        {
            ct.ThrowIfCancellationRequested();
            await using var source = RegularFileSource.OpenRead(path, limits.MaximumPreferencesBytes, ct,
                SourceDirectoryLinkPolicy.Reject);
            var length = source.Length;
            if (length > limits.MaximumPreferencesBytes) throw new InvalidDataException("Preference byte limit exceeded.");
            var stamp = File.GetLastWriteTimeUtc(path);
            var bytes = new byte[checked((int)length + 1)];
            try
            {
                var read = 0;
                while (read < bytes.Length)
                {
                    var count = await source.ReadAsync(bytes.AsMemory(read, Math.Min(32 * 1024, bytes.Length - read)), ct);
                    ct.ThrowIfCancellationRequested();
                    if (count == 0) break;
                    read += count;
                }
                if (read != length || source.Length != length || File.GetLastWriteTimeUtc(path) != stamp)
                    throw new IOException("Preferences changed while being read; retry discovery.");
                var parsed = new ThunderbirdPreferenceReader(bytes, read, limits.MaximumPreferences, ct).Read();
                preferencesFingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, read)));
                return parsed;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        private void DiscoverLevel(ThunderbirdRootDiscovery root, string directory, string parent, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (budgetExhausted) return;
            if (depth > limits.MaximumDepth)
            { Add(ThunderbirdDiscoveryCode.LimitReached, directory, null, "Mailbox hierarchy depth limit reached."); return; }
            var entries = Entries(directory);
            var accepted = new HashSet<string>(PathComparer);
            var byName = new Dictionary<string, Entry>(PathComparer);
            foreach (var entry in entries)
                if (!byName.TryAdd(Path.GetFileName(entry.Path), entry))
                {
                    Add(ThunderbirdDiscoveryCode.SourceUnavailable, directory, null, "Folder names collide under the selected platform path comparison; this directory requires review.");
                    return;
                }
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (budgetExhausted) break;
                var name = Path.GetFileName(entry.Path);
                if (IgnoreFolder(name, entry.Attributes)) continue;
                var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
                if (isDirectory != (root.StoreKind == ThunderbirdStoreKind.ThunderbirdMaildir)) continue;
                if (mailboxes.Count >= limits.MaximumMailboxes)
                { Exhaust(entry.Path, "Mailbox count limit reached."); break; }
                var relative = parent.Length == 0 ? name : parent + "/" + name;
                if (name.Any(char.IsControl) || name.Contains('\\'))
                { Add(ThunderbirdDiscoveryCode.UnsupportedDisplayName, entry.Path, null, "Mailbox filename cannot be represented safely in a qualified path."); continue; }
                try
                {
                    RejectSymlinkAncestors(entry.Path);
                    var startReview = reviewCount;
                    IReadOnlyList<ThunderbirdMaildirFile> completed = Array.Empty<ThunderbirdMaildirFile>();
                    long? length = null;
                    DateTimeOffset stamp;
                    if (isDirectory)
                    {
                        stamp = new DirectoryInfo(entry.Path).LastWriteTimeUtc;
                        var cur = Path.Combine(entry.Path, "cur");
                        if (!Directory.Exists(cur)) Add(ThunderbirdDiscoveryCode.InvalidMaildir, cur, null, "Configured Thunderbird mailbox has no cur directory.");
                        else completed = DiscoverCur(cur);
                    }
                    else
                    {
                        var file = new FileInfo(entry.Path);
                        length = file.Length; stamp = file.LastWriteTimeUtc;
                    }
                    var displayName = DecodeDisplayName(name, entry.Path);
                    mailboxes.Add(new(Key("thunderbird-mailbox-v1-", root.StableKey, relative), root.StableKey,
                        root.ServerKeys, relative, displayName,
                        root.StableKey + "/" + string.Join('/', relative.Split('/').Select(Uri.EscapeDataString)),
                        entry.Path, root.StoreKind, length, stamp, completed, startReview == reviewCount));
                    accepted.Add(name);
                    if (byName.TryGetValue(name + ".sbd", out var hierarchy) && (hierarchy.Attributes & FileAttributes.Directory) != 0)
                        DiscoverLevel(root, hierarchy.Path, relative, depth + 1);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { ct.ThrowIfCancellationRequested(); Add(ThunderbirdDiscoveryCode.SourceUnavailable, entry.Path, null, "Configured source entry could not be read completely."); }
            }
            if (!budgetExhausted)
                foreach (var entry in entries.Where(item => (item.Attributes & FileAttributes.Directory) != 0 && item.Path.EndsWith(".sbd", StringComparison.Ordinal)))
                    if (!accepted.Contains(Path.GetFileName(entry.Path)[..^4]))
                        Add(ThunderbirdDiscoveryCode.OrphanHierarchy, entry.Path, null, "Unmatched .sbd hierarchy was not recursively scanned.");
        }

        private IReadOnlyList<ThunderbirdMaildirFile> DiscoverCur(string directory)
        {
            var messages = new List<ThunderbirdMaildirFile>();
            foreach (var entry in Entries(directory))
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.Directory) != 0)
                { Add(ThunderbirdDiscoveryCode.InvalidMaildir, entry.Path, null, "A directory inside cur was not treated as a message."); continue; }
                try
                {
                    RejectSymlinkAncestors(entry.Path);
                    var file = new FileInfo(entry.Path);
                    messages.Add(new(entry.Path, file.Length, file.LastWriteTimeUtc));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { ct.ThrowIfCancellationRequested(); Add(ThunderbirdDiscoveryCode.SourceUnavailable, entry.Path, null, "Configured source entry could not be read completely."); }
            }
            return Array.AsReadOnly(messages.ToArray());
        }

        private string DecodeDisplayName(string name, string path)
        {
            // Decode display only; hierarchy paths and keys retain physical names.
            var bytes = Encoding.UTF8.GetBytes(name);
            try
            {
                var written = 0;
                for (var index = 0; index < bytes.Length; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (bytes[index] == '%' && index + 2 < bytes.Length &&
                        char.IsAsciiHexDigit((char)bytes[index + 1]) && char.IsAsciiHexDigit((char)bytes[index + 2]))
                    {
                        static int Hex(byte value) => value <= '9' ? value - '0' : (value | 32) - 'a' + 10;
                        bytes[written++] = (byte)(Hex(bytes[index + 1]) * 16 + Hex(bytes[index + 2]));
                        index += 2;
                    }
                    else bytes[written++] = bytes[index];
                }
                var display = new UTF8Encoding(false, true).GetString(bytes, 0, written);
                if (string.IsNullOrWhiteSpace(display) || display.Any(char.IsControl)) throw new FormatException();
                return display;
            }
            catch (Exception error) when (error is DecoderFallbackException or FormatException)
            {
                Add(ThunderbirdDiscoveryCode.UnsupportedDisplayName, path, null, "Encoded display name is not safe Unicode; the physical leaf name is retained.");
                return name;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        private sealed record Entry(string Path, FileAttributes Attributes);
        private IReadOnlyList<Entry> Entries(string directory)
        {
            if (budgetExhausted) return Array.Empty<Entry>();
            try
            {
                RejectSymlinkAncestors(directory);
                var stamp = Directory.GetLastWriteTimeUtc(directory);
                var paths = new List<string>();
                // Complete a bounded directory before sorting. If it exceeds the
                // remaining budget, discard this directory's arbitrary OS prefix.
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    if (examined >= limits.MaximumEntries)
                    { Exhaust(directory, "Filesystem entry limit reached; this directory was not partially selected."); return Array.Empty<Entry>(); }
                    examined++; paths.Add(path);
                }
                var result = new List<Entry>(paths.Count);
                foreach (var path in paths.Order(StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        { Add(ThunderbirdDiscoveryCode.SymlinkSkipped, path, null, "Symlink/reparse entry was not followed."); continue; }
                        if ((attributes & FileAttributes.Device) != 0)
                        { Add(ThunderbirdDiscoveryCode.SourceUnavailable, path, null, "Device entry was not scanned."); continue; }
                        result.Add(new(path, attributes));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { ct.ThrowIfCancellationRequested(); Add(ThunderbirdDiscoveryCode.SourceUnavailable, path, null, "Configured source entry could not be read completely."); }
                }
                if (Directory.GetLastWriteTimeUtc(directory) != stamp)
                { Add(ThunderbirdDiscoveryCode.SourceChanged, directory, null, "Directory changed during enumeration; rediscovery is required."); return Array.Empty<Entry>(); }
                return result;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { ct.ThrowIfCancellationRequested(); Add(ThunderbirdDiscoveryCode.SourceUnavailable, directory, null, "Configured source directory could not be read completely."); return Array.Empty<Entry>(); }
        }

        // Mozilla nsMsgLocalStoreUtils name exclusions. Suffix/prefix rules are
        // case-sensitive; the listed metadata names are case-insensitive.
        private static bool IgnoreFolder(string name, FileAttributes attributes)
        {
            if (name.Length == 0 || name[0] is '.' or '#' || name[^1] == '~' || (attributes & FileAttributes.Hidden) != 0) return true;
            if (name.EndsWith(".snm", StringComparison.Ordinal) || name.EndsWith(".toc", StringComparison.Ordinal) ||
                name.EndsWith(".mozmsgs", StringComparison.Ordinal) || name.EndsWith(".sbd", StringComparison.Ordinal) ||
                name.EndsWith(".msf", StringComparison.Ordinal) || name.StartsWith("feeditems_error", StringComparison.Ordinal)) return true;
            return name.ToLowerInvariant() is "msgfilterrules.dat" or "rules.dat" or "filterlog.html" or "junklog.html" or
                "rulesbackup.dat" or "popstate.dat" or "sort.dat" or "mailfilt.log" or "filters.js" or
                "feeds.json" or "feeds.json.tmp" or "feeds.json.backup" or "feeds.json.corrupt" or
                "feeditems.json" or "feeditems.json.tmp" or "feeditems.json.backup" or "feeditems.json.corrupt" or
                "feeds.rdf" or "feeditems.rdf";
        }
        private void RejectSymlinkAncestors(string path)
        {
            for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                ct.ThrowIfCancellationRequested();
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    Add(ThunderbirdDiscoveryCode.SymlinkSkipped, current, null, "Symlink/reparse path component was not followed.");
                    throw new IOException("Symlink/reparse path component is not supported for discovery.");
                }
            }
        }
        private long reviewCount;
        private void Add(ThunderbirdDiscoveryCode code, string path, string? server, string detail, bool review = true)
        {
            if (review) { incomplete = true; reviewCount++; }
            if (diagnostics.Count < limits.MaximumDiagnostics - 1) diagnostics.Add(new(code, path, server, detail, review));
            else if (diagnostics.Count == limits.MaximumDiagnostics - 1)
            { incomplete = true; diagnostics.Add(new(ThunderbirdDiscoveryCode.LimitReached, profile, null, "Diagnostic limit reached; additional findings were omitted.")); }
        }
        private void Exhaust(string path, string detail) { budgetExhausted = true; Add(ThunderbirdDiscoveryCode.LimitReached, path, null, detail); }
        private ThunderbirdMailboxDiscoveryResult Finish(IEnumerable<ThunderbirdPreference> prefs)
        {
            ct.ThrowIfCancellationRequested();
            var orderedPreferences = prefs.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
            return new(profile, Array.AsReadOnly(orderedPreferences),
                Array.AsReadOnly(roots.OrderBy(root => root.PhysicalPath, StringComparer.Ordinal).ThenBy(root => root.StableKey, StringComparer.Ordinal).ToArray()),
                Array.AsReadOnly(mailboxes.ToArray()), Array.AsReadOnly(diagnostics.ToArray()), !incomplete, examined)
            {
                ServerUriIdentities = CaptureServerUriIdentities(orderedPreferences),
                PreferencesFingerprint = preferencesFingerprint
            };
        }

        private IReadOnlyList<ThunderbirdServerUriIdentity> CaptureServerUriIdentities(
            IReadOnlyList<ThunderbirdPreference> preferences)
        {
            // This is configuration evidence only. Thunderbird URI construction
            // and destination mapping require separate, format-specific proof.
            var byName = preferences.ToDictionary(item => item.Name, StringComparer.Ordinal);
            var serverRoots = roots.SelectMany(root => root.ServerKeys.Select(server => (server, root.StableKey)))
                .GroupBy(item => item.server, StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal);
            var identities = new List<ThunderbirdServerUriIdentity>();
            foreach (var group in serverRoots)
            {
                ct.ThrowIfCancellationRequested();
                var prefix = $"mail.server.{group.Key}.";
                var type = Component(prefix + "type", 32, ch => char.IsAsciiLetter(ch));
                // Thunderbird's Local Folders server uses this exact non-DNS
                // preference hostname. This exception proves no URI destination.
                var isLocalFoldersHost = type.Value == "none" &&
                    byName.TryGetValue(prefix + "hostname", out var hostPreference) &&
                    !hostPreference.IsAmbiguous && hostPreference.Kind == ThunderbirdPreferenceKind.String &&
                    hostPreference.Value == "Local Folders";
                var host = isLocalFoldersHost
                    ? (Value: (string?)"Local Folders", Invalid: false)
                    : Component(prefix + "hostname", 253,
                        ch => !char.IsControl(ch) && !char.IsWhiteSpace(ch) && ch is not ('/' or '?' or '#' or '@' or '%'));
                if (!isLocalFoldersHost && host.Value is not null && Uri.CheckHostName(host.Value) == UriHostNameType.Unknown)
                    host = (null, true);
                var user = Component(prefix + "userName", 1024, ch => !char.IsControl(ch));
                var port = Port(prefix + "port");
                var keys = group.Select(item => item.StableKey).Distinct(StringComparer.Ordinal).ToArray();
                var invalidComponents = type.Invalid || host.Invalid || user.Invalid || port.Invalid;
                var state = keys.Length != 1 ? ThunderbirdServerUriIdentityState.NoUniqueRoot :
                    invalidComponents ? ThunderbirdServerUriIdentityState.InvalidComponents :
                    type.Value is not ("imap" or "pop3" or "none" or "movemail") ?
                        type.Value is null ? ThunderbirdServerUriIdentityState.MissingComponents : ThunderbirdServerUriIdentityState.UnsupportedType :
                    host.Value is null || user.Value is null ? ThunderbirdServerUriIdentityState.MissingComponents :
                    ThunderbirdServerUriIdentityState.ValidatedComponents;
                identities.Add(new(group.Key, keys.Length == 1 ? keys[0] : null,
                    type.Value, host.Value, user.Value, port.Value, state)
                {
                    CandidateRootKeys = Array.AsReadOnly(keys),
                    HasInvalidComponents = invalidComponents
                });
            }
            return Array.AsReadOnly(identities.ToArray());

            (string? Value, bool Invalid) Component(string name, int maximumLength, Func<char, bool> valid)
            {
                if (!byName.TryGetValue(name, out var preference)) return (null, false);
                if (preference.IsAmbiguous || preference.Kind != ThunderbirdPreferenceKind.String ||
                    preference.Value.Length == 0 || preference.Value.Length > maximumLength ||
                    !preference.Value.All(valid)) return (null, true);
                return (preference.Value, false);
            }

            (int? Value, bool Invalid) Port(string name)
            {
                if (!byName.TryGetValue(name, out var preference)) return (null, false);
                if (preference.IsAmbiguous || preference.Kind != ThunderbirdPreferenceKind.Integer ||
                    !int.TryParse(preference.Value, System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var value) ||
                    value is < 1 or > 65535) return (null, true);
                return (value, false);
            }
        }
    }
}
