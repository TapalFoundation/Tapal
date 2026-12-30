namespace Tapal.Platform;

public sealed record LocalFileHandoffInspection(string? FullPath, string? Error)
{
    public bool Succeeded => FullPath is not null && Error is null;
}

public static class LocalFileHandoffPolicy
{
    public static LocalFileHandoffInspection Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new(null, "A local file path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(null, "The local file path is invalid.");
        }

        if (!File.Exists(fullPath))
        {
            return new(null, "The inspected local file no longer exists.");
        }

        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(fullPath).LinkTarget is not null)
            {
                return new(
                    null,
                    "Tapal will not hand a symbolic link or reparse point to another application.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(
                null,
                "Tapal could not verify the inspected local file.");
        }

        return new(fullPath, null);
    }
}
