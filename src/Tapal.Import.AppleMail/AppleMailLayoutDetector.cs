using System.Globalization;
using Tapal.Platform;

namespace Tapal.Import.AppleMail;

public sealed record AppleMailLayoutDetectionResult(
    AppleMailLayout? Layout, bool IsComplete, bool IsAbsent, int ReviewCount,
    int LimitObservationCount, IReadOnlyList<LocalSourceDiscoveryDiagnostic> Diagnostics);

public sealed class AppleMailLayoutDetector
{
    public AppleMailLayout? Detect(string? homeDirectory = null)
    {
        var result = DetectDetailedAsync(homeDirectory, LocalSourceTraversalLimits.Default, CancellationToken.None)
            .GetAwaiter().GetResult();
        if (!result.IsComplete) throw new IOException("Apple Mail layout detection is incomplete; use detailed discovery to review it.");
        return result.Layout;
    }

    public Task<AppleMailLayoutDetectionResult> DetectDetailedAsync(string? homeDirectory,
        LocalSourceTraversalLimits limits, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        ArgumentException.ThrowIfNullOrWhiteSpace(home);
        if (home.Length > limits.MaximumPathCharacters)
            return Task.FromResult(new AppleMailLayoutDetectionResult(null, false, false, 1, 1,
                Array.AsReadOnly(new[] { new LocalSourceDiscoveryDiagnostic(LocalSourceDiscoveryCode.PathLimit, null) })));
        var root = Path.Combine(home, "Library", "Mail");
        var currentDirectory = Environment.CurrentDirectory;
        var captured = limits with { };
        return Task.Run(() => new Scan(captured, cancellationToken).Run(root, currentDirectory), cancellationToken);
    }

    private sealed class Scan(LocalSourceTraversalLimits limits, CancellationToken cancellationToken)
    {
        private readonly List<LocalSourceDiscoveryDiagnostic> diagnostics = [];
        private int reviews;
        private int limitObservations;

        public AppleMailLayoutDetectionResult Run(string lexicalRoot, string currentDirectory)
        {
            string? best = null;
            string? bestAccess = null;
            var bestVersion = -1;
            try
            {
                if (!ValidPath(lexicalRoot)) return Result(null);
                if (Path.IsPathRooted(lexicalRoot) && !Path.IsPathFullyQualified(lexicalRoot))
                { Observe(LocalSourceDiscoveryCode.UnsupportedPath, lexicalRoot); return Result(null); }
                var accessRoot = Path.IsPathFullyQualified(lexicalRoot) ? lexicalRoot : Path.Combine(currentDirectory, lexicalRoot);
                if (!ValidPath(accessRoot)) return Result(null);
                if (!DirectoryAvailable(accessRoot)) return Result(null);
                var rootCharacters = (long)lexicalRoot.Length + accessRoot.Length;
                if (rootCharacters > limits.MaximumRetainedPathCharacters)
                { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, null); return Result(null); }
                var options = new EnumerationOptions
                { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false };
                using (var enumerator = Directory.EnumerateFileSystemEntries(accessRoot, "*", options).GetEnumerator())
                {
                    var entries = 0;
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var next = enumerator.MoveNext();
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!next) break;
                        if (++entries > limits.MaximumEntries)
                        { Observe(LocalSourceDiscoveryCode.EntryLimit, lexicalRoot); return Result(null); }
                        var access = enumerator.Current;
                        var name = Path.GetFileName(access);
                        var lexical = Path.Combine(lexicalRoot, name);
                        if (!ValidPath(access) || !ValidPath(lexical)) return Result(null);
                        if (rootCharacters + (best?.Length ?? 0) + (bestAccess?.Length ?? 0) + access.Length + lexical.Length > limits.MaximumRetainedPathCharacters)
                        { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, lexical); return Result(null); }
                        var attributes = File.GetAttributes(access);
                        cancellationToken.ThrowIfCancellationRequested();
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        { Observe(LocalSourceDiscoveryCode.LinkOrReparse, lexical); return Result(null); }
                        if ((attributes & FileAttributes.Device) != 0)
                        { Observe(LocalSourceDiscoveryCode.UnsupportedEntry, lexical); return Result(null); }
                        if ((attributes & FileAttributes.Directory) == 0 || name.Length < 2 || name[0] != 'V' ||
                            !int.TryParse(name.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var version)) continue;
                        if (version > bestVersion || (version == bestVersion && StringComparer.Ordinal.Compare(lexical, best) < 0))
                        { best = lexical; bestAccess = access; bestVersion = version; }
                    }
                }
                if (best is null || bestAccess is null) return Result(null);
                cancellationToken.ThrowIfCancellationRequested();
                if (!DirectoryAvailable(bestAccess))
                { if (reviews == 0) Observe(LocalSourceDiscoveryCode.SourceChanged, best); return Result(null); }
                string? envelope = null;
                var mailData = Path.Combine(bestAccess, "MailData");
                if (!ValidPath(mailData)) return Result(null);
                if (rootCharacters + best.Length + bestAccess.Length + mailData.Length > limits.MaximumRetainedPathCharacters)
                { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, null); return Result(null); }
                if (DirectoryAvailable(mailData))
                {
                    var indexPath = Path.Combine(mailData, "Envelope Index");
                    var lexicalIndex = Path.Combine(best, "MailData", "Envelope Index");
                    if (!ValidPath(indexPath) || !ValidPath(lexicalIndex)) return Result(null);
                    if (rootCharacters + best.Length + bestAccess.Length + mailData.Length + indexPath.Length + lexicalIndex.Length > limits.MaximumRetainedPathCharacters)
                    { Observe(LocalSourceDiscoveryCode.RetainedPathLimit, null); return Result(null); }
                    var attributes = AttributesIfPresent(indexPath);
                    if (attributes is not null)
                    {
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        { Observe(LocalSourceDiscoveryCode.LinkOrReparse, lexicalIndex); return Result(null); }
                        if ((attributes & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                        { Observe(LocalSourceDiscoveryCode.UnsupportedEntry, lexicalIndex); return Result(null); }
                        envelope = lexicalIndex; // Optional metadata hint; contents are not opened.
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                return Result(new AppleMailLayout(best, bestVersion, envelope));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.Security.SecurityException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Observe(error is FileNotFoundException or DirectoryNotFoundException ? LocalSourceDiscoveryCode.SourceChanged :
                    error is PathTooLongException ? LocalSourceDiscoveryCode.PathLimit : LocalSourceDiscoveryCode.Unavailable, null);
                return Result(null);
            }
        }

        private bool DirectoryAvailable(string path)
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) { Observe(LocalSourceDiscoveryCode.UnsupportedPath, path); return false; }
            var current = root;
            if (!CheckDirectory(current)) return false;
            foreach (var component in path[root.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                cancellationToken.ThrowIfCancellationRequested();
                current = Path.Combine(current, component);
                if (!CheckDirectory(current)) return false;
            }
            return true;
        }

        private bool CheckDirectory(string path)
        {
            var attributes = AttributesIfPresent(path);
            if (attributes is null) return false;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            { Observe(LocalSourceDiscoveryCode.LinkOrReparse, path); return false; }
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.Device) != 0)
            { Observe(LocalSourceDiscoveryCode.UnsupportedEntry, path); return false; }
            return true;
        }

        private FileAttributes? AttributesIfPresent(string path)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var value = File.GetAttributes(path);
                cancellationToken.ThrowIfCancellationRequested();
                return value;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private bool ValidPath(string path)
        {
            if (path.Length > limits.MaximumPathCharacters)
            { Observe(LocalSourceDiscoveryCode.PathLimit, null); return false; }
            for (var index = 0; index < path.Length; index++)
            {
                if ((index & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (path[index] == '\0' || char.IsLowSurrogate(path[index]) ||
                    (char.IsHighSurrogate(path[index]) && (++index == path.Length || !char.IsLowSurrogate(path[index]))))
                { Observe(LocalSourceDiscoveryCode.UnsupportedPath, null); return false; }
            }
            return true;
        }

        private void Observe(LocalSourceDiscoveryCode code, string? path)
        {
            reviews++;
            if (code is LocalSourceDiscoveryCode.EntryLimit or LocalSourceDiscoveryCode.PathLimit or LocalSourceDiscoveryCode.RetainedPathLimit)
                limitObservations++;
            if (diagnostics.Count < limits.MaximumDiagnostics)
                diagnostics.Add(new(code, path is { Length: > 2048 } ? path[..2047] + "…" : path));
        }

        private AppleMailLayoutDetectionResult Result(AppleMailLayout? layout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(reviews == 0 ? layout : null, reviews == 0, reviews == 0 && layout is null,
                reviews, limitObservations, Array.AsReadOnly(diagnostics.ToArray()));
        }
    }
}
