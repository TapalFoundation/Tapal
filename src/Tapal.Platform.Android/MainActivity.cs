using Android.App;
using Android.Content.Res;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Tapal.Platform.Android;

[Activity(
    Label = "Tapal",
    Theme = "@style/TapalTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    private DateTimeOffset? suspendedAtUtc;

    private AndroidPlatformServices? PlatformServices =>
        (Application as TapalAndroidApplication)?.PlatformServices;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        PlatformServices?.AttachActivity(this);
        HandleNotificationIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleNotificationIntent(intent);
    }

    public override void OnRequestPermissionsResult(
        int requestCode,
        string[] permissions,
        Permission[] grantResults)
    {
        PlatformServices?.HandleNotificationPermissionResult(requestCode, grantResults);
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
    }

    protected override void OnPause()
    {
        suspendedAtUtc = DateTimeOffset.UtcNow;
        PlatformServices?.NotifyApplicationSuspending();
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
        PlatformServices?.RefreshAccessibilityPreferences();
        PlatformServices?.RecoverDueScheduledNotificationsAfterResume();
        PlatformServices?.NotifyApplicationResumed(suspendedDuration);
    }

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        PlatformServices?.RefreshAccessibilityPreferences();
    }

    protected override void OnDestroy()
    {
        PlatformServices?.DetachActivity(this);
        base.OnDestroy();
    }

    private void HandleNotificationIntent(Intent? intent)
    {
        if (AndroidNotificationInfrastructure.TryGetActivationTarget(intent, out var target))
        {
            PlatformServices?.PublishNotificationActivation(target);
        }
    }
}
