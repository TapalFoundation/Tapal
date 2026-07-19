using System.Xml.Linq;

namespace Tapal.ArchitectureTests;

public sealed class ProjectReferenceRulesTests
{
    [Fact]
    public void Domain_has_no_project_references()
    {
        Assert.Empty(ProjectReferences("src/Tapal.Domain/Tapal.Domain.csproj"));
    }

    [Fact]
    public void Application_depends_only_on_domain()
    {
        Assert.All(
            ProjectReferences("src/Tapal.Application/Tapal.Application.csproj"),
            reference => Assert.Equal("Tapal.Domain", reference));
    }

    [Fact]
    public void Infrastructure_never_references_ui_or_platform_hosts()
    {
        var references = ProjectReferences("src/Tapal.Infrastructure/Tapal.Infrastructure.csproj");

        Assert.DoesNotContain("Tapal.UI", references);
        Assert.DoesNotContain(
            references,
            reference => reference is "Tapal.Platform.Android" or "Tapal.Platform.Desktop" or "Tapal.Platform.iOS");
    }

    [Fact]
    public void Ui_never_references_platform_hosts()
    {
        var references = ProjectReferences("src/Tapal.UI/Tapal.UI.csproj");

        Assert.DoesNotContain(
            references,
            reference => reference is "Tapal.Platform.Android" or "Tapal.Platform.Desktop" or "Tapal.Platform.iOS");
    }

    [Fact]
    public void Bootstrap_is_the_only_shared_composition_convergence_point()
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "Tapal.Ai",
            "Tapal.Application",
            "Tapal.Data",
            "Tapal.Domain",
            "Tapal.Infrastructure",
            "Tapal.Mcp",
            "Tapal.Platform",
            "Tapal.Providers.Gmail",
            "Tapal.Providers.Graph",
            "Tapal.Providers.ImapSmtp",
            "Tapal.Providers.OAuth",
            "Tapal.Release",
            "Tapal.UI",
        };

        var references = ProjectReferences("src/Tapal.Bootstrap/Tapal.Bootstrap.csproj").ToHashSet(StringComparer.Ordinal);

        Assert.Equal(expected, references);
        Assert.DoesNotContain(
            references,
            reference => reference is "Tapal.Platform.Android" or "Tapal.Platform.Desktop" or "Tapal.Platform.iOS");
    }

    [Theory]
    [InlineData("src/Tapal.Platform.Android/Tapal.Platform.Android.csproj")]
    [InlineData("src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj")]
    [InlineData("src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj")]
    public void Platform_hosts_reference_shared_app_layers_only(string projectPath)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal)
        {
            "Tapal.UI",
            "Tapal.Bootstrap",
        };

        Assert.Equal(expected, ProjectReferences(projectPath).ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public void Shared_ui_root_supports_desktop_and_single_view_lifetimes()
    {
        var rootView = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.UI/Views/MainWindow.axaml"));
        var app = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.UI/App.axaml.cs"));

        Assert.StartsWith("<UserControl", rootView, StringComparison.Ordinal);
        Assert.Contains("ISingleViewApplicationLifetime", app, StringComparison.Ordinal);
        Assert.Contains("IClassicDesktopStyleApplicationLifetime", app, StringComparison.Ordinal);
        Assert.Contains("singleView.MainView = mainView", app, StringComparison.Ordinal);
        Assert.Contains("Content = mainView", app, StringComparison.Ordinal);
    }

    [Fact]
    public void Mobile_hosts_supply_native_platform_services_to_bootstrap()
    {
        var bootstrap = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Bootstrap/AppCompositionRoot.cs"));
        var android = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Platform.Android/MainActivity.cs"));
        var ios = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Platform.iOS/AppDelegate.cs"));
        var iosProject = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj"));

        Assert.Contains("IPlatformServices? platformServices = null", bootstrap, StringComparison.Ordinal);
        Assert.Contains("new AndroidPlatformServices(this)", android, StringComparison.Ordinal);
        Assert.Contains("new IosPlatformServices()", ios, StringComparison.Ordinal);
        Assert.Contains("platformServices: platformServices", android, StringComparison.Ordinal);
        Assert.Contains("platformServices: platformServices", ios, StringComparison.Ordinal);
        Assert.Contains("<AotCompileMaxDegreeOfParallelism", iosProject, StringComparison.Ordinal);
        Assert.Contains(">1</AotCompileMaxDegreeOfParallelism>", iosProject, StringComparison.Ordinal);
    }

    [Fact]
    public void Android_host_declares_compatible_theme_and_excludes_secrets_from_backup()
    {
        var activity = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Platform.Android/MainActivity.cs"));
        var theme = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/Resources/values/styles.xml"));
        var manifest = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/Properties/AndroidManifest.xml"));

        Assert.Contains("Theme = \"@style/TapalTheme.NoActionBar\"", activity, StringComparison.Ordinal);
        Assert.Contains("Theme.AppCompat.DayNight.NoActionBar", theme, StringComparison.Ordinal);
        Assert.Contains("android:allowBackup=\"false\"", manifest, StringComparison.Ordinal);
        Assert.Contains("android:fullBackupContent=\"false\"", manifest, StringComparison.Ordinal);
    }

    private static IReadOnlyCollection<string> ProjectReferences(string relativeProjectPath)
    {
        var document = XDocument.Load(RepositoryFiles.FullPath(relativeProjectPath));
        return document
            .Descendants("ProjectReference")
            .Select(element => element.Attribute("Include")?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => Path.GetFileNameWithoutExtension(value!.Replace('\\', '/')))
            .ToArray();
    }
}
