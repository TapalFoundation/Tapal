using System.Buffers.Binary;

namespace Tapal.UnitTests;

public sealed class IosReleasePackagingTests
{
    [Fact]
    public void Release_restores_exclude_Avalonia_diagnostics_from_shipping_graphs()
    {
        var repositoryRoot = FindRepositoryRoot();
        var uiProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.UI/Tapal.UI.csproj"));
        var appleWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/apple-ci.yml"));
        var androidWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/android-ci.yml"));
        var desktopWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/ci.yml"));
        var securityWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/security-analysis.yml"));

        Assert.Contains(
            "<PackageReference Include=\"Avalonia.Diagnostics\" Condition=\"'$(Configuration)' == 'Debug'\" />",
            uiProject,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "<PackageReference Include=\"Avalonia.Diagnostics\">",
            uiProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "dotnet restore src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj --runtime iossimulator-arm64 -p:Configuration=Release",
            appleWorkflow,
            StringComparison.Ordinal);
        Assert.Contains(
            "dotnet restore src/Tapal.Platform.Android/Tapal.Platform.Android.csproj -p:Configuration=Release",
            androidWorkflow,
            StringComparison.Ordinal);
        Assert.Contains(
            "dotnet restore src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj -p:Configuration=Release",
            desktopWorkflow,
            StringComparison.Ordinal);
        Assert.Contains(
            "dotnet restore Tapal.Desktop.slnx --disable-parallel -p:Configuration=Release",
            securityWorkflow,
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
