using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Provider;
using Tapal.Platform;

namespace Tapal.Platform.Android;

public sealed class AndroidPlatformServices : MobilePlatformServicesBase
{
    private readonly Activity activity;

    public AndroidPlatformServices(Activity activity)
        : base(
            CreatePaths(activity),
            new AndroidKeyStoreSecretStore(activity.ApplicationContext ?? activity),
            DetectReducedMotion(activity),
            DetectDarkTheme(activity))
    {
        this.activity = activity;
    }

    public void RefreshAccessibilityPreferences()
    {
        PublishReducedMotionPreference(DetectReducedMotion(activity));
        PublishDarkThemePreference(DetectDarkTheme(activity));
    }

    public override Task<ExternalUriLaunchResult> OpenExternalUriAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uri.IsAbsoluteUri ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                "Only absolute HTTP and HTTPS addresses can open externally."));
        }

        try
        {
            using var nativeUri = global::Android.Net.Uri.Parse(uri.AbsoluteUri);
            using var intent = new Intent(Intent.ActionView, nativeUri);
            activity.StartActivity(intent);
            return Task.FromResult(ExternalUriLaunchResult.Opened());
        }
        catch (ActivityNotFoundException)
        {
            return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                "Android could not find an application for the external web address."));
        }
    }

    public override Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(LocalFileLaunchResult.NotOpened(
            "Safe Android content-provider file handoff is not available in this build."));
    }

    private static AppDataPaths CreatePaths(Activity activity)
    {
        var privateRoot = activity.NoBackupFilesDir?.AbsolutePath ?? activity.FilesDir?.AbsolutePath;
        var cacheRoot = activity.CacheDir?.AbsolutePath;
        if (string.IsNullOrWhiteSpace(privateRoot) || string.IsNullOrWhiteSpace(cacheRoot))
        {
            throw new InvalidOperationException("Android did not provide Tapal's sandbox storage directories.");
        }

        var root = Path.Combine(privateRoot, "Tapal");
        var paths = new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: Path.Combine(cacheRoot, "Tapal"),
            LogsDirectory: Path.Combine(root, "logs"));
        Directory.CreateDirectory(paths.ConfigDirectory);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.LogsDirectory);
        return paths;
    }

    private static bool DetectDarkTheme(Activity activity)
    {
        var mode = activity.Resources?.Configuration?.UiMode & UiMode.NightMask;
        return mode == UiMode.NightYes;
    }

    private static bool DetectReducedMotion(Activity activity)
    {
        try
        {
            return Settings.Global.GetFloat(
                activity.ContentResolver,
                Settings.Global.AnimatorDurationScale,
                1f) == 0f;
        }
        catch (Settings.SettingNotFoundException)
        {
            return false;
        }
    }
}
