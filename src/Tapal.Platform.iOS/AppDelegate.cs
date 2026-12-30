using Avalonia;
using Avalonia.iOS;
using Foundation;
using Tapal.App;
using Tapal.App.Diagnostics;
using Tapal.App.Composition;
using Tapal.Bootstrap;
using UIKit;

namespace Tapal.Platform.iOS;

[Register("AppDelegate")]
public sealed class AppDelegate : AvaloniaAppDelegate<global::Tapal.App.App>
{
    private IosPlatformServices? platformServices;
    private DateTimeOffset? suspendedAtUtc;
    private Task? nativePlatformShutdownTask;

    public AppDelegate()
    {
        var lifecycle = (IAvaloniaAppDelegate)this;
        lifecycle.Deactivated += (_, _) => HandleDeactivated();
        lifecycle.Activated += (_, _) => HandleActivated();
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        IosSqliteProvider.Configure();
        var platform = platformServices ??= new IosPlatformServices();
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory, platformServices: platform,
                liveUiPresentationActor: true);
        global::Tapal.App.App.ExplicitProfileSelectorRequested = false;
        global::Tapal.App.App.ProfileStartupFactory = rootDirectory => rootDirectory is null
            ? new ExplicitProfileStartupSession(platform, platform.Paths.DataDirectory,
                creator => new IosRuleContinuityNativeBacking(creator)) : null;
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
        nativePlatformShutdownTask ??= ReleasePlatformAfterObservedShutdownAsync();
        ObserveNativePlatformShutdown(nativePlatformShutdownTask);
    }

    private async Task ReleasePlatformAfterObservedShutdownAsync()
    {
        var captured = Volatile.Read(ref platformServices);
        if (captured is null) return;
        if (!await global::Tapal.App.App.RequestNativePlatformShutdownAsync(captured).ConfigureAwait(false))
        {
            AppStartupTrace.Write("iOS termination: shutdown unconfirmed; platform owner retained.");
            return;
        }
        // DI owns the exact platform instance and has observed its async native
        // main-thread cleanup. Only retire this managed host reference here.
        Interlocked.CompareExchange(ref platformServices, null, captured);
    }

    private static void ObserveNativePlatformShutdown(Task actual) =>
        _ = actual.ContinueWith(task =>
        {
            if (!task.IsFaulted) return;
            _ = task.Exception;
            AppStartupTrace.Write("iOS termination: observed shutdown fault; platform release unconfirmed.");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
