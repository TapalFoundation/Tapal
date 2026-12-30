using System.Buffers.Binary;

namespace Tapal.UnitTests;

public sealed class IosReleasePackagingTests
{
    [Fact]
    public void Shipping_project_sources_do_not_reference_Avalonia_diagnostics()
    {
        var repositoryRoot = FindRepositoryRoot();
        var uiProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.UI/Tapal.UI.csproj"));
        var centralPackages = File.ReadAllText(
            Path.Combine(repositoryRoot, "Directory.Packages.props"));
        Assert.DoesNotContain(
            "Avalonia.Diagnostics",
            uiProject,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Avalonia.Diagnostics",
            centralPackages,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Ios_bundle_defines_the_universal_Tapal_app_icon()
    {
        var repositoryRoot = FindRepositoryRoot();
        var iosProjectRoot = Path.Combine(repositoryRoot, "src/Tapal.Platform.iOS");
        var iosProject = File.ReadAllText(Path.Combine(iosProjectRoot, "Tapal.Platform.iOS.csproj"));
        var infoPlist = File.ReadAllText(Path.Combine(iosProjectRoot, "Info.plist"));
        var appIconSet = Path.Combine(iosProjectRoot, "Assets.xcassets/AppIcon.appiconset");
        var contents = File.ReadAllText(Path.Combine(appIconSet, "Contents.json"));

        Assert.Contains("<AppIcon>AppIcon</AppIcon>", iosProject, StringComparison.Ordinal);
        Assert.Contains("<key>CFBundleIconName</key>", infoPlist, StringComparison.Ordinal);
        Assert.Contains("<string>AppIcon</string>", infoPlist, StringComparison.Ordinal);
        Assert.DoesNotContain("<key>XSAppIconAssets</key>", infoPlist, StringComparison.Ordinal);
        Assert.Contains("\"filename\": \"AppIcon-1024.png\"", contents, StringComparison.Ordinal);
        Assert.Contains("\"idiom\": \"universal\"", contents, StringComparison.Ordinal);
        Assert.Contains("\"size\": \"1024x1024\"", contents, StringComparison.Ordinal);
        Assert.Equal(
            (1024, 1024),
            ReadPngDimensions(Path.Combine(appIconSet, "AppIcon-1024.png")));
    }

    private static (int Width, int Height) ReadPngDimensions(string path)
    {
        Span<byte> header = stackalloc byte[24];
        using var stream = File.OpenRead(path);
        stream.ReadExactly(header);

        ReadOnlySpan<byte> pngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
        Assert.True(header[..8].SequenceEqual(pngSignature), $"{path} is not a PNG file.");

        return (
            BinaryPrimitives.ReadInt32BigEndian(header[16..20]),
            BinaryPrimitives.ReadInt32BigEndian(header[20..24]));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Tapal repository root was not found.");
    }
}
