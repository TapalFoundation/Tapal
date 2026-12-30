using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Tapal.App.Composition;
using Tapal.Bootstrap;
using Tapal.App.Diagnostics;

namespace Tapal.Platform.Android;

[Application]
public class TapalAndroidApplication : AvaloniaAndroidApplication<global::Tapal.App.App>
{
    protected TapalAndroidApplication(nint javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    private AndroidPlatformServices? platformServices;
    internal AndroidPlatformServices? PlatformServices => Volatile.Read(ref platformServices);
    private Task? nativePlatformShutdownTask;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        AppStartupTrace.DiagnosticSink = null;
        if (AppStartupTrace.IsExplicitlyEnabled)
            AppStartupTrace.DiagnosticSink = static stage => global::Android.Util.Log.Info("TapalStartup", stage);
        AndroidSqliteProvider.Configure();
        var platform = platformServices ??= new AndroidPlatformServices(this);
        AppStartupTrace.Write("Android.Application.CustomizeAppBuilder: platform services ready.");
        global::Tapal.App.App.ServiceProviderFactory = rootDirectory =>
            AppCompositionRoot.Build(rootDirectory, platformServices: platform,
                liveUiPresentationActor: true);
        // No fallback to backup-capable FilesDir for Rules profile allocation.
        // If NoBackup is unavailable the selector still opens the old workspace,
        // while explicit creation/selection remains truthfully unavailable.
        global::Tapal.App.App.ExplicitProfileSelectorRequested = false;
        global::Tapal.App.App.ProfileStartupFactory = rootDirectory => rootDirectory is null
            ? new ExplicitProfileStartupSession(platform, NoBackupFilesDir is { } noBackup
                ? Path.Combine(noBackup.AbsolutePath!, "Tapal", "data") : null,
                creator => new AndroidRuleContinuityNativeBacking(this, creator)) : null;
        AppStartupTrace.Write("Android.Application.CustomizeAppBuilder: service factory assigned.");
        return base.CustomizeAppBuilder(builder).WithInterFont();
    }

    public override void OnTerminate()
    {
        try
        {
            nativePlatformShutdownTask ??= ReleasePlatformAfterObservedShutdownAsync();
            ObserveNativePlatformShutdown(nativePlatformShutdownTask);
        }
        finally { base.OnTerminate(); }
    }

    private async Task ReleasePlatformAfterObservedShutdownAsync()
    {
        var captured = Volatile.Read(ref platformServices);
        if (captured is null) return;
        if (!await global::Tapal.App.App.RequestNativePlatformShutdownAsync(captured).ConfigureAwait(false))
        {
            AppStartupTrace.Write("Android termination: shutdown unconfirmed; platform owner retained.");
            return;
        }
        // The observed provider shutdown is the sole release owner. Retiring a
        // managed host reference performs no duplicate physical platform cleanup.
        Interlocked.CompareExchange(ref platformServices, null, captured);
        AppStartupTrace.DiagnosticSink = null;
    }

    private static void ObserveNativePlatformShutdown(Task actual) =>
        _ = actual.ContinueWith(task =>
        {
            if (!task.IsFaulted) return;
            _ = task.Exception;
            AppStartupTrace.Write("Android termination: observed shutdown fault; platform release unconfirmed.");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
