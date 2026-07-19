using Avalonia;
using Avalonia.iOS;
using Foundation;
using Tapal.App;
using Tapal.App.Composition;
using Tapal.Data.Store.Sqlite;
using UIKit;

namespace Tapal.Platform.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<global::Tapal.App.App>
{
    private IosPlatformServices? platformServices;
    private DateTimeOffset? suspendedAtUtc;

    public AppDelegate()
    {
        var lifecycle = (IAvaloniaAppDelegate)this;
        lifecycle.Deactivated += (_, _) => HandleDeactivated();
        lifecycle.Activated += (_, _) => HandleActivated();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        SqliteRuntime.ConfigureProvider(SQLitePCL.Batteries_V2.Init);
        platformServices ??= new IosPlatformServices();
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory, platformServices: platformServices);
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    private void HandleDeactivated()
    {
        suspendedAtUtc = DateTimeOffset.UtcNow;
        platformServices?.NotifyApplicationSuspending();
    }

    private void HandleActivated()
    {
        var resumedAt = DateTimeOffset.UtcNow;
        var suspendedDuration = suspendedAtUtc is { } suspendedAt
            ? resumedAt - suspendedAt
            : TimeSpan.Zero;
        suspendedAtUtc = null;
        platformServices?.RefreshAccessibilityPreferences();
        platformServices?.NotifyApplicationResumed(suspendedDuration);
    }

    [Export("applicationWillTerminate:")]
    public void WillTerminate(UIApplication application)
    {
        platformServices?.Dispose();
        platformServices = null;
    }
}
