namespace Tapal.Data.Store;

// A managed, fallible observation used only by the ordinary missing-key checks.
// It is not an original cold-start baseline or permission to issue a new key.
public static class OrdinaryKeyFileObservation
{
    // Shared by the original Mail and Task missing-key owners. False remains
    // a managed observation, never native NoPriorData or first-key authority.
    public static bool HasNonemptyOrdinaryFile(string path, ProfilePhysicalResourceLoan? actualLoan,
        string invalidPathMessage, int? maximumParentEntries = null)
    {
        if (!HasPossibleEntry(path, actualLoan, maximumParentEntries)) return false;
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException(invalidPathMessage);
        return new FileInfo(path).Length > 0;
    }

    internal static bool HasPossibleEntry(string path, ProfilePhysicalResourceLoan? actualLoan,
        int? maximumParentEntries = null)
    {
        if (maximumParentEntries is <= 0) throw new ArgumentOutOfRangeException(nameof(maximumParentEntries));
        // The standalone blob store accepts any number of terminal directory
        // separators. Trim only the observation key, stopping at the filesystem
        // root; the caller retains its original spelling for actual I/O.
        var observedPath = path;
        while (true)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(observedPath);
            if (trimmed.Length == observedPath.Length) break;
            observedPath = trimmed;
        }
        var parent = Path.GetDirectoryName(observedPath);
        var leaf = Path.GetFileName(observedPath);
        if (string.IsNullOrWhiteSpace(leaf))
            throw new InvalidDataException("The encryption-key payload path has no observable parent and leaf.");
        if (string.IsNullOrWhiteSpace(parent)) parent = ".";

        // Dot components are resolved by the filesystem, but are never returned
        // as entries of their lexical parent. Leave their original spelling for
        // the caller's attributes/content check instead of claiming absence.
        if (leaf is "." or "..")
            return true;

        // A positive observation also covers filesystem-resolved spellings that
        // do not compare equal to a lexical directory entry. Only a missing
        // final leaf may proceed to the retained parent census. Other failures
        // (including a missing/wrong-type ancestor) remain uncertain.
        try
        {
            _ = File.GetAttributes(observedPath);
            return true;
        }
        catch (FileNotFoundException)
        {
        }

        // Enumerating the actual parent distinguishes a listed entry from an
        // absent child. Missing/wrong-type/inaccessible parents and enumeration
        // failures propagate; Directory.Exists(false) cannot grant absence.
        using var entries = ProfilePhysicalResourceScope<IEnumerator<string>>.Create(
            () => Directory.EnumerateFileSystemEntries(parent).GetEnumerator(),
            actualLoan);
        try
        {
            var inspected = 0;
            while (entries.Value.MoveNext())
            {
                if (maximumParentEntries is { } maximum)
                {
                    if (inspected == maximum)
                        throw new InvalidDataException("The encryption-key payload parent has too many entries to inspect safely. No encryption key was created.");
                    inspected++;
                }
                if (string.Equals(Path.GetFileName(entries.Value.Current), leaf,
                        StringComparison.OrdinalIgnoreCase))
                    return true; // conservative on a case-sensitive volume
            }
            return false;
        }
        catch (Exception bodyFailure)
        {
            entries.RecordBodyFailure(bodyFailure);
            throw;
        }
    }
}
