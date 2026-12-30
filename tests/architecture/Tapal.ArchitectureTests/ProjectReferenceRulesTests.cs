using System.Xml.Linq;

namespace Tapal.ArchitectureTests;

public sealed class ProjectReferenceRulesTests
{
    [Fact]
    public void Domain_references_only_the_selected_framework_modules()
    {
        var expected = new[]
        {
            "Innvt.Framework.Calendar.Core",
            "Innvt.Framework.Chat.Abstractions",
            "Innvt.Framework.Core",
        };

        Assert.Equal(expected, ProjectReferences("src/Tapal.Domain/Tapal.Domain.csproj")
            .OrderBy(reference => reference, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Application_depends_only_on_domain()
    {
        var expected = new[]
        {
            "Innvt.Framework.Core",
            "Tapal.Domain",
        };

        Assert.Equal(
            expected,
            ProjectReferences("src/Tapal.Application/Tapal.Application.csproj")
                .OrderBy(reference => reference, StringComparer.Ordinal)
                .ToArray());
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
            "Innvt.Framework.Core",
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
    [InlineData("src/Tapal.Platform.Android/Tapal.Platform.Android.csproj", new[] { "Tapal.UI", "Tapal.Bootstrap", "Innvt.Framework.Platform.Android", "Innvt.Framework.Core" })]
    [InlineData("src/Tapal.Platform.Desktop/Tapal.Platform.Desktop.csproj", new[] { "Tapal.UI", "Tapal.Bootstrap", "Innvt.Framework.Platform.Desktop", "Innvt.Framework.Avalonia.Desktop" })]
    [InlineData("src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj", new[] { "Tapal.UI", "Tapal.Bootstrap", "Innvt.Framework.Platform.iOS" })]
    public void Platform_hosts_reference_shared_app_layers_only(string projectPath, string[] expectedReferences)
    {
        var expected = expectedReferences.ToHashSet(StringComparer.Ordinal);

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
        var androidActivity = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/MainActivity.cs"));
        var androidApplication = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/TapalAndroidApplication.cs"));
        var androidPlatformServices = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/AndroidPlatformServices.cs"));
        var ios = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Platform.iOS/AppDelegate.cs"));
        var iosProject = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.iOS/Tapal.Platform.iOS.csproj"));
        var iosPlatformServices = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.iOS/IosPlatformServices.cs"));

        Assert.Contains("IPlatformServices? platformServices = null", bootstrap, StringComparison.Ordinal);
        Assert.Contains("AvaloniaAndroidApplication<global::Tapal.App.App>", androidApplication, StringComparison.Ordinal);
        Assert.Contains("new AndroidPlatformServices(this)", androidApplication, StringComparison.Ordinal);
        Assert.Contains("PlatformServices?.AttachActivity(this)", androidActivity, StringComparison.Ordinal);
        Assert.Contains("PlatformServices?.DetachActivity(this)", androidActivity, StringComparison.Ordinal);
        Assert.Contains("private readonly Context applicationContext", androidPlatformServices, StringComparison.Ordinal);
        Assert.Contains("private Activity? currentActivity", androidPlatformServices, StringComparison.Ordinal);
        Assert.Contains("new IosPlatformServices()", ios, StringComparison.Ordinal);
        Assert.Contains("platformServices: platform", androidApplication, StringComparison.Ordinal);
        Assert.Contains("platformServices: platform", ios, StringComparison.Ordinal);
        Assert.Contains("<AotCompileMaxDegreeOfParallelism", iosProject, StringComparison.Ordinal);
        Assert.Contains(">1</AotCompileMaxDegreeOfParallelism>", iosProject, StringComparison.Ordinal);
        Assert.Contains("UNUserNotificationCenter.Current", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("RequestAuthorizationAsync", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("AddNotificationRequestAsync", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("DidReceiveNotificationResponse", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("LocalFileHandoffPolicy.Inspect", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("UIDocumentInteractionController.FromUrl", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("PresentPreview", iosPlatformServices, StringComparison.Ordinal);
        Assert.Contains("PresentOptionsMenu", iosPlatformServices, StringComparison.Ordinal);
    }

    [Fact]
    public void Android_host_declares_compatible_theme_and_excludes_secrets_from_backup()
    {
        var activity = File.ReadAllText(RepositoryFiles.FullPath("src/Tapal.Platform.Android/MainActivity.cs"));
        var theme = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/Resources/values/styles.xml"));
        var manifest = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/Properties/AndroidManifest.xml"));
        var project = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/Tapal.Platform.Android.csproj"));
        var application = File.ReadAllText(
            RepositoryFiles.FullPath("src/Tapal.Platform.Android/TapalAndroidApplication.cs"));

        Assert.Contains("Theme = \"@style/TapalTheme.NoActionBar\"", activity, StringComparison.Ordinal);
        Assert.Contains("Theme.AppCompat.DayNight.NoActionBar", theme, StringComparison.Ordinal);
        Assert.Contains("android:allowBackup=\"false\"", manifest, StringComparison.Ordinal);
        Assert.Contains("android:fullBackupContent=\"false\"", manifest, StringComparison.Ordinal);
        Assert.Contains("android:label=\"Tapal\"", manifest, StringComparison.Ordinal);
        Assert.Contains("android.permission.POST_NOTIFICATIONS", manifest, StringComparison.Ordinal);
        Assert.Contains("android.permission.RECEIVE_BOOT_COMPLETED", manifest, StringComparison.Ordinal);
        Assert.Contains("<AndroidEnableMarshalMethods>false</AndroidEnableMarshalMethods>", project, StringComparison.Ordinal);
        Assert.Contains("[Application]", application, StringComparison.Ordinal);
        Assert.Contains("AvaloniaAndroidApplication<global::Tapal.App.App>", application, StringComparison.Ordinal);

        var notificationHost = File.ReadAllText(
            RepositoryFiles.FullPath(
                "src/Tapal.Platform.Android/AndroidNotificationInfrastructure.cs"));
        Assert.Contains("NotificationChannel", notificationHost, StringComparison.Ordinal);
        Assert.Contains("AndroidNotificationRestoreReceiver", notificationHost, StringComparison.Ordinal);
        Assert.Contains(
            "[BroadcastReceiver(Enabled = true, Exported = false, DirectBootAware = false)]",
            notificationHost,
            StringComparison.Ordinal);
        Assert.Contains("Intent.ActionBootCompleted", notificationHost, StringComparison.Ordinal);
        Assert.Contains("Intent.ActionMyPackageReplaced", notificationHost, StringComparison.Ordinal);
        Assert.Contains("RestoreScheduledNotificationsAsync", notificationHost, StringComparison.Ordinal);

        var notificationPlatformServices = File.ReadAllText(
            RepositoryFiles.FullPath(
                "src/Tapal.Platform.Android/AndroidPlatformServices.cs"));
        Assert.Contains("AndroidKeyStoreSecretStore", notificationPlatformServices, StringComparison.Ordinal);
        var keyStore = File.ReadAllText(
            RepositoryFiles.FullPath(
                "src/Tapal.Platform.Android/AndroidKeyStoreSecretStore.cs"));
        var fileProvider = File.ReadAllText(
            RepositoryFiles.FullPath(
                "src/Tapal.Platform.Android/TapalFileProvider.cs"));
        var fileProviderPaths = File.ReadAllText(
            RepositoryFiles.FullPath(
                "src/Tapal.Platform.Android/Resources/xml/tapal_file_paths.xml"));
        Assert.Contains("activity?.ShouldShowRequestPermissionRationale", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("permissionPreviouslyRequested", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("NotificationAuthorizationStatus.NotDetermined", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("if (userMadeDecision)", notificationPlatformServices, StringComparison.Ordinal);
        Assert.DoesNotContain("preferences.Dispose()", keyStore, StringComparison.Ordinal);
        Assert.Contains("Exported = false", notificationHost, StringComparison.Ordinal);
        Assert.Contains("PendingIntentFlags.Immutable", notificationHost, StringComparison.Ordinal);
        Assert.Contains("Xamarin.AndroidX.Core", project, StringComparison.Ordinal);
        Assert.Contains("LocalFileHandoffPolicy.Inspect", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("FileProvider.GetUriForFile", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("ActivityFlags.GrantReadUriPermission", notificationPlatformServices, StringComparison.Ordinal);
        Assert.DoesNotContain("GrantWriteUriPermission", notificationPlatformServices, StringComparison.Ordinal);
        Assert.Contains("Exported = false", fileProvider, StringComparison.Ordinal);
        Assert.Contains("GrantUriPermissions = true", fileProvider, StringComparison.Ordinal);
        Assert.Contains("<cache-path", fileProviderPaths, StringComparison.Ordinal);
        Assert.Contains("path=\"Tapal/handoff/\"", fileProviderPaths, StringComparison.Ordinal);
        Assert.DoesNotContain("<root-path", fileProviderPaths, StringComparison.Ordinal);
        Assert.DoesNotContain("<external-path", fileProviderPaths, StringComparison.Ordinal);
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
