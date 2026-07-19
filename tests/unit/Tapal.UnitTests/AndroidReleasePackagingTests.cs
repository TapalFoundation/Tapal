using System.Buffers.Binary;

namespace Tapal.UnitTests;

public sealed class AndroidReleasePackagingTests
{
    [Fact]
    public void Android_bundle_defines_legacy_and_adaptive_Tapal_launcher_icons()
    {
        var repositoryRoot = FindRepositoryRoot();
        var androidRoot = Path.Combine(repositoryRoot, "src/Tapal.Platform.Android");
        var activity = File.ReadAllText(Path.Combine(androidRoot, "MainActivity.cs"));
        var manifest = File.ReadAllText(Path.Combine(androidRoot, "Properties/AndroidManifest.xml"));
        var adaptiveIcon = File.ReadAllText(
            Path.Combine(androidRoot, "Resources/mipmap-anydpi-v26/ic_launcher.xml"));
        var colors = File.ReadAllText(Path.Combine(androidRoot, "Resources/values/colors.xml"));

        Assert.Contains("Icon = \"@mipmap/ic_launcher\"", activity, StringComparison.Ordinal);
        Assert.Contains("android:icon=\"@mipmap/ic_launcher\"", manifest, StringComparison.Ordinal);
        Assert.Contains("android:roundIcon=\"@mipmap/ic_launcher\"", manifest, StringComparison.Ordinal);
        Assert.Contains("@color/ic_launcher_background", adaptiveIcon, StringComparison.Ordinal);
        Assert.Contains("@mipmap/ic_launcher_foreground", adaptiveIcon, StringComparison.Ordinal);
        Assert.Contains("<color name=\"ic_launcher_background\">#FFFFFF</color>", colors, StringComparison.Ordinal);

        AssertLauncherIcon(androidRoot, "mdpi", 48, 108);
        AssertLauncherIcon(androidRoot, "hdpi", 72, 162);
        AssertLauncherIcon(androidRoot, "xhdpi", 96, 216);
        AssertLauncherIcon(androidRoot, "xxhdpi", 144, 324);
        AssertLauncherIcon(androidRoot, "xxxhdpi", 192, 432);
    }

    private static void AssertLauncherIcon(
        string androidRoot,
        string density,
        int legacySize,
        int foregroundSize)
    {
        var resourceDirectory = Path.Combine(androidRoot, $"Resources/mipmap-{density}");
        Assert.Equal(
            (legacySize, legacySize),
            ReadPngDimensions(Path.Combine(resourceDirectory, "ic_launcher.png")));
        Assert.Equal(
            (foregroundSize, foregroundSize),
            ReadPngDimensions(Path.Combine(resourceDirectory, "ic_launcher_foreground.png")));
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
