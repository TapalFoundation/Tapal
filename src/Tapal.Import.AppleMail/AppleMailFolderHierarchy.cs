using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Tapal.Core.Domain;

namespace Tapal.Import.AppleMail;

/// <summary>
/// Maps bounded discovery strings, not filesystem objects. Exact lexical paths
/// remain separate even on filesystems that can treat them as aliases.
/// </summary>
internal sealed class AppleMailFolderHierarchy
{
    private readonly Dictionary<string, MailFolder> foldersBySource;

    private AppleMailFolderHierarchy(Dictionary<string, MailFolder> foldersBySource,
        IReadOnlyList<MailFolder> folders, IReadOnlyList<AppleMailFolderSourceIdentity> sourceIdentities)
    {
        this.foldersBySource = foldersBySource;
        Folders = folders;
        SourceIdentities = sourceIdentities;
    }

    internal IReadOnlyList<MailFolder> Folders { get; }
    internal IReadOnlyList<AppleMailFolderSourceIdentity> SourceIdentities { get; }
    internal MailFolder FolderFor(string sourcePath) => foldersBySource[sourcePath];

    internal static AppleMailFolderHierarchy Create(string accountId, string selectedRoot,
        string capturedCurrentDirectory, IReadOnlyList<string> selectedFiles, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Discovery preserves its caller's root prefix in each returned string.
        // Do not normalize candidate strings or use case-insensitive relative paths.
        var prefix = Path.EndsInDirectorySeparator(selectedRoot)
            ? selectedRoot : selectedRoot + Path.DirectorySeparatorChar;
        // Normalization is only for the root's own name (e.g. a selection ending
        // in '/.'). It does not change account identity or admit a file for reading.
        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(selectedRoot, capturedCurrentDirectory)));
        var rootIsMailbox = IsMailbox(rootName);
        var bySource = new Dictionary<string, MailFolder>(StringComparer.Ordinal);
        var byIdentity = new Dictionary<(AppleMailFolderSourceKind Kind, string Path), MailFolder>();
        var identities = new List<AppleMailFolderSourceIdentity>();
        var folders = new List<MailFolder>();

        foreach (var source in selectedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("Apple Mail discovery returned a path outside its lexical root.");
            var relative = source[prefix.Length..];
            var components = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
            if (components.Length == 0 || components.Any(component =>
                    string.IsNullOrEmpty(component) || component is "." or ".."))
                throw new InvalidDataException("Apple Mail discovery returned an invalid relative source path.");

            var mailboxIndex = -1;
            for (var index = components.Length - 2; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsMailbox(components[index])) continue;
                mailboxIndex = index;
                break;
            }

            AppleMailFolderSourceKind kind;
            string[] sourceComponents;
            string label;
            string? mailboxLeaf;
            if (mailboxIndex >= 0)
            {
                kind = AppleMailFolderSourceKind.Mailbox;
                sourceComponents = components[..(mailboxIndex + 1)];
                label = string.Join(" / ", sourceComponents.Select(FriendlyComponent));
                mailboxLeaf = WithoutMailboxSuffix(components[mailboxIndex]);
            }
            else if (rootIsMailbox)
            {
                kind = AppleMailFolderSourceKind.RootMailbox;
                sourceComponents = [];
                label = FriendlyComponent(rootName);
                mailboxLeaf = WithoutMailboxSuffix(rootName);
            }
            else
            {
                kind = AppleMailFolderSourceKind.Unfiled;
                sourceComponents = components[..^1];
                label = sourceComponents.Length == 0 ? "Imported"
                    : "Imported / " + string.Join(" / ", sourceComponents.Select(FriendlyComponent));
                mailboxLeaf = null;
            }

            var folder = GetOrAdd(kind, sourceComponents, label, mailboxLeaf);
            if (!bySource.TryAdd(source, folder))
                throw new InvalidDataException("Apple Mail discovery returned a duplicate source path.");
        }

        // Preserve a usable destination for an empty selection without inventing
        // source messages or conflating it with a real mailbox named Imported.
        if (folders.Count == 0)
            GetOrAdd(rootIsMailbox ? AppleMailFolderSourceKind.RootMailbox : AppleMailFolderSourceKind.Unfiled,
                [], rootIsMailbox ? FriendlyComponent(rootName) : "Imported",
                rootIsMailbox ? WithoutMailboxSuffix(rootName) : null);

        cancellationToken.ThrowIfCancellationRequested();
        return new(bySource, Array.AsReadOnly(folders.ToArray()), Array.AsReadOnly(identities.ToArray()));

        MailFolder GetOrAdd(AppleMailFolderSourceKind kind, string[] pathComponents, string label, string? mailboxLeaf)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = string.Join("/", pathComponents);
            if (byIdentity.TryGetValue((kind, relativePath), out var existing)) return existing;
            var tag = kind switch
            {
                AppleMailFolderSourceKind.Mailbox => "mailbox",
                AppleMailFolderSourceKind.RootMailbox => "root-mailbox",
                AppleMailFolderSourceKind.Unfiled => "unfiled",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            // UTF-16 lengths delimit the exact strings unambiguously; version and
            // tag separate empty-root and unfiled identities from real path names.
            var canonical = "apple-folder-v1:" + Field(accountId) + Field(tag) + Field(relativePath);
            var folderId = "apple-folder-v1-" + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
            var providerPath = "apple-source-v1/" + tag + "/" +
                string.Join("/", pathComponents.Select(Uri.EscapeDataString));
            var folder = new MailFolder(folderId, accountId, label,
                mailboxLeaf is null ? WellKnownFolder.Custom : WellKnownFolderFor(mailboxLeaf), providerPath, 0, 0);
            byIdentity.Add((kind, relativePath), folder);
            folders.Add(folder);
            identities.Add(new(folderId, label, relativePath, kind));
            return folder;
        }
    }

    private static string Field(string value) => value.Length.ToString(CultureInfo.InvariantCulture) + ":" + value;
    private static bool IsMailbox(string value) => value.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase);
    private static string WithoutMailboxSuffix(string value) => IsMailbox(value) ? value[..^5] : value;

    private static string FriendlyComponent(string value)
    {
        var friendly = WithoutMailboxSuffix(value);
        if (string.IsNullOrWhiteSpace(friendly)) friendly = value;
        // Display escaping only; identity retains original case and characters.
        // Escaping backslashes makes literal '\u0009' distinct from a tab label.
        var builder = new StringBuilder(friendly.Length);
        foreach (var character in friendly)
        {
            if (character == '\\') builder.Append("\\\\");
            else if (char.IsControl(character))
                builder.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            else builder.Append(character);
        }
        return builder.ToString();
    }

    private static WellKnownFolder WellKnownFolderFor(string leaf)
    {
        var normalized = leaf.ToLowerInvariant();
        if (normalized.Contains("inbox", StringComparison.Ordinal)) return WellKnownFolder.Inbox;
        if (normalized.Contains("sent", StringComparison.Ordinal)) return WellKnownFolder.Sent;
        if (normalized.Contains("draft", StringComparison.Ordinal)) return WellKnownFolder.Drafts;
        if (normalized.Contains("trash", StringComparison.Ordinal) || normalized.Contains("deleted", StringComparison.Ordinal)) return WellKnownFolder.Trash;
        if (normalized.Contains("junk", StringComparison.Ordinal) || normalized.Contains("spam", StringComparison.Ordinal)) return WellKnownFolder.Junk;
        if (normalized.Contains("archive", StringComparison.Ordinal)) return WellKnownFolder.Archive;
        return WellKnownFolder.Custom;
    }
}
