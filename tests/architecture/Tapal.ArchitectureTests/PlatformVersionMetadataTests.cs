namespace Tapal.ArchitectureTests;

public sealed class PlatformVersionMetadataTests
{
    [Fact]
    public void Shared_versions_are_valid_for_android_and_apple()
    {
        var properties = RepositoryFiles.LoadXml("Directory.Build.props");
        var displayVersion = PropertyValue(properties, "AppDisplayVersion");
        var versionCode = PropertyValue(properties, "AppVersionCode");

        Assert.Matches(@"^[0-9]+\.[0-9]+\.[0-9]+$", displayVersion);
        Assert.True(long.TryParse(versionCode, out var parsedVersionCode));
        Assert.InRange(parsedVersionCode, 1, 2_100_000_000);
    }

    [Theory]
    [InlineData("src/Tapal.Platform.Android/Tapal.Platform.Android.csproj")]
    [InlineData("src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj")]
    public void Mobile_hosts_use_shared_versions(string projectPath)
    {
        var project = RepositoryFiles.LoadXml(projectPath);

        Assert.Equal("$(AppDisplayVersion)", PropertyValue(project, "ApplicationDisplayVersion"));
        Assert.Equal("$(AppVersionCode)", PropertyValue(project, "ApplicationVersion"));
    }

    [Fact]
    public void Ios_manifest_supports_iphone_and_ipad_without_overriding_versions()
    {
        var manifest = RepositoryFiles.LoadXml("src/Tapal.Platform.iOS/Info.plist");
        var keys = manifest.Descendants("key").Select(key => key.Value).ToHashSet(StringComparer.Ordinal);
        var families = manifest.Descendants("key")
            .Single(key => key.Value == "UIDeviceFamily")
            .ElementsAfterSelf()
            .First()
            .Elements("integer")
            .Select(element => element.Value)
            .ToArray();

        Assert.Equal(["1", "2"], families);
        Assert.DoesNotContain("CFBundleShortVersionString", keys);
        Assert.DoesNotContain("CFBundleVersion", keys);
    }

    private static string PropertyValue(System.Xml.Linq.XDocument document, string propertyName)
    {
        var value = document.Descendants(propertyName).SingleOrDefault()?.Value;
        return Assert.IsType<string>(value);
    }
}
