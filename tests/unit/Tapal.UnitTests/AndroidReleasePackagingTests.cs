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

    [Fact]
    public void Android_release_pins_16kb_compatible_Skia_and_verifies_every_native_library()
    {
        var repositoryRoot = FindRepositoryRoot();
        var packageVersions = File.ReadAllText(Path.Combine(repositoryRoot, "Directory.Packages.props"));
        var androidProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Platform.Android/Tapal.Platform.Android.csproj"));
        var androidSqliteProvider = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Platform.Android/AndroidSqliteProvider.cs"));
        var dataProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Data/Tapal.Data.csproj"));
        var desktopProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj"));
        var iosProject = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj"));
        var androidWorkflow = File.ReadAllText(
            Path.Combine(repositoryRoot, ".github/workflows/android-ci.yml"));
        var alignmentCheck = File.ReadAllText(
            Path.Combine(repositoryRoot, "scripts/check-android-16kb.sh"));
        var sqliteRuntime = File.ReadAllText(
            Path.Combine(repositoryRoot, "src/Tapal.Data/Store/Sqlite/SqliteRuntime.cs"));

        Assert.Contains(
            "<TapalSkiaSharpVersion>3.119.4</TapalSkiaSharpVersion>",
            packageVersions,
            StringComparison.Ordinal);
        Assert.Contains(
            "<PackageVersion Include=\"SkiaSharp.NativeAssets.Android\" Version=\"$(TapalSkiaSharpVersion)\" />",
            packageVersions,
            StringComparison.Ordinal);
        Assert.Contains(
            "<TapalAndroidXSqliteVersion>2.7.0</TapalAndroidXSqliteVersion>",
            packageVersions,
            StringComparison.Ordinal);
        Assert.Contains(
            "<TapalSqlCipherAndroidVersion>4.17.0</TapalSqlCipherAndroidVersion>",
            packageVersions,
            StringComparison.Ordinal);
        Assert.Contains(
            "<PackageReference Include=\"SkiaSharp\" />",
            androidProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "<PackageReference Include=\"SkiaSharp.NativeAssets.Android\" />",
            androidProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "ld-options=-z%20max-page-size=16384%20-z%20common-page-size=16384",
            androidProject,
            StringComparison.Ordinal);
        Assert.DoesNotContain("SQLitePCLRaw.bundle_e_sqlcipher", androidProject, StringComparison.Ordinal);
        Assert.DoesNotContain("SQLitePCLRaw.lib.e_sqlcipher.android", androidProject, StringComparison.Ordinal);
        Assert.Contains(
            "<PackageReference Include=\"SQLitePCLRaw.provider.dynamic_cdecl\" />",
            androidProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "<AndroidMavenLibrary Include=\"net.zetetic:sqlcipher-android\"",
            androidProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "Version=\"$(TapalSqlCipherAndroidVersion)\"",
            androidProject,
            StringComparison.Ordinal);
        Assert.Contains(
            "VerifyDependencies=\"false\"",
            androidProject,
            StringComparison.Ordinal);
        Assert.DoesNotContain("SQLitePCLRaw.bundle_e_sqlcipher", dataProject, StringComparison.Ordinal);
        Assert.DoesNotContain("SQLitePCLRaw.provider.dynamic_cdecl", dataProject, StringComparison.Ordinal);
        Assert.DoesNotContain("OperatingSystem.IsAndroid()", sqliteRuntime, StringComparison.Ordinal);
        Assert.Contains("ConfigureProvider(Action initializer)", sqliteRuntime, StringComparison.Ordinal);
        Assert.Contains("SQLite3Provider_dynamic_cdecl", androidSqliteProvider, StringComparison.Ordinal);
        Assert.Contains("SqlCipherLibrary = \"sqlcipher\"", androidSqliteProvider, StringComparison.Ordinal);
        Assert.Contains("SQLitePCLRaw.bundle_e_sqlcipher", desktopProject, StringComparison.Ordinal);
        Assert.Contains("SQLitePCLRaw.bundle_e_sqlcipher", iosProject, StringComparison.Ordinal);
        Assert.Contains("scripts/check-android-16kb.sh", androidWorkflow, StringComparison.Ordinal);
        Assert.Contains("zipalign_tool\" -c -P 16 4", alignmentCheck, StringComparison.Ordinal);
        Assert.Contains("alignment < 0x4000", alignmentCheck, StringComparison.Ordinal);
        Assert.Contains("relro_start % 0x4000", alignmentCheck, StringComparison.Ordinal);
        Assert.Contains("relro_end % 0x4000", alignmentCheck, StringComparison.Ordinal);
        Assert.Contains("find \"$extraction_root\" -type f -name '*.so'", alignmentCheck, StringComparison.Ordinal);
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
