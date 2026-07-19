using Android.App;
using Android.Content.Res;
using Android.Content.PM;
using Avalonia;
using Avalonia.Android;
using Tapal.App.Composition;

namespace Tapal.Platform.Android;

[Activity(
    Label = "Tapal",
    Theme = "@style/TapalTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity<global::Tapal.App.App>
{
    private AndroidPlatformServices? platformServices;
    private DateTimeOffset? suspendedAtUtc;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        platformServices ??= new AndroidPlatformServices(this);
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory, platformServices: platformServices);
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    protected override void OnPause()
    {
        suspendedAtUtc = DateTimeOffset.UtcNow;
        platformServices?.NotifyApplicationSuspending();
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        var resumedAt = DateTimeOffset.UtcNow;
        var suspendedDuration = suspendedAtUtc is { } suspendedAt
            ? resumedAt - suspendedAt
            : TimeSpan.Zero;
        suspendedAtUtc = null;
        platformServices?.RefreshAccessibilityPreferences();
        platformServices?.NotifyApplicationResumed(suspendedDuration);
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        platformServices?.RefreshAccessibilityPreferences();
    }

    protected override void OnDestroy()
    {
        platformServices?.Dispose();
        platformServices = null;
        base.OnDestroy();
    }
}
