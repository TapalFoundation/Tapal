using Foundation;
using Tapal.Platform;
using UIKit;

namespace Tapal.Platform.iOS;

public sealed class IosPlatformServices : MobilePlatformServicesBase
{
    public IosPlatformServices()
        : base(
            CreatePaths(),
            new IosKeychainSecretStore(),
            UIAccessibility.IsReduceMotionEnabled,
            UIScreen.MainScreen.TraitCollection.UserInterfaceStyle == UIUserInterfaceStyle.Dark)
    {
    }

    public void RefreshAccessibilityPreferences()
    {
        PublishReducedMotionPreference(UIAccessibility.IsReduceMotionEnabled);
        PublishDarkThemePreference(
            UIScreen.MainScreen.TraitCollection.UserInterfaceStyle == UIUserInterfaceStyle.Dark);
    }

    public override async Task<ExternalUriLaunchResult> OpenExternalUriAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!uri.IsAbsoluteUri ||
            (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            return ExternalUriLaunchResult.NotOpened(
                "Only absolute HTTP and HTTPS addresses can open externally.");
        }

        using var nativeUri = NSUrl.FromString(uri.AbsoluteUri);
        if (nativeUri is null)
        {
            return ExternalUriLaunchResult.NotOpened("iOS rejected the external web address.");
        }

        var opened = await UIApplication.SharedApplication.OpenUrlAsync(
            nativeUri,
            new UIApplicationOpenUrlOptions());
        return opened
            ? ExternalUriLaunchResult.Opened()
            : ExternalUriLaunchResult.NotOpened("iOS did not accept the external web address.");
    }

    public override Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(LocalFileLaunchResult.NotOpened(
            "Safe iOS document handoff is not available in this build."));
    }

    private static AppDataPaths CreatePaths()
    {
        var applicationSupport = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cache = Environment.GetFolderPath(Environment.SpecialFolder.InternetCache);
        if (string.IsNullOrWhiteSpace(applicationSupport) || string.IsNullOrWhiteSpace(cache))
        {
            throw new InvalidOperationException("iOS did not provide Tapal's sandbox storage directories.");
        }

        var root = Path.Combine(applicationSupport, "Tapal");
        var paths = new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: Path.Combine(cache, "Tapal"),
            LogsDirectory: Path.Combine(root, "logs"));
        Directory.CreateDirectory(paths.ConfigDirectory);
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.LogsDirectory);
        return paths;
    }
}
