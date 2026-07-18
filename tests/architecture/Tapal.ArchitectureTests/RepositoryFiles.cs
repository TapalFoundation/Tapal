using System.Xml.Linq;

namespace Tapal.ArchitectureTests;

internal static class RepositoryFiles
{
    public static string Root { get; } = FindRoot();

    public static string FullPath(string relativePath) => Path.Combine(Root, relativePath);

    public static string Read(string relativePath) => File.ReadAllText(FullPath(relativePath));

    public static XDocument LoadXml(string relativePath) => XDocument.Load(FullPath(relativePath));

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }
}
