using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace Tapal.Platform;

public sealed class DesktopPlatformServices : IPlatformServices, IDisposable
{
    private static readonly TimeSpan PlatformPreferencePollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ResumeDetectionThreshold = TimeSpan.FromSeconds(10);
    private readonly object preferenceLock = new();
    private readonly System.Threading.Timer? platformPreferenceTimer;
    private readonly MacOSWorkspaceLifecycleObserver? workspaceLifecycleObserver;
    private readonly object notificationActivationLock = new();
    private bool prefersReducedMotion;
    private bool prefersDarkTheme;
    private bool isNetworkAvailable;
    private DateTimeOffset lastLifecycleCheckUtc;
    private long lastLifecycleTimestamp;
    private bool disposed;
    private NotificationActivationTarget? pendingNotificationActivation;

    public DesktopPlatformServices(string appName = "Tapal")
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? Path.Combine(home, "Library", "Application Support", appName)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), appName);
        var cache = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? Path.Combine(home, "Library", "Caches", appName)
            : Path.Combine(root, "cache");
        var logs = RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? Path.Combine(home, "Library", "Logs", appName)
            : Path.Combine(root, "logs");

        Paths = new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: cache,
            LogsDirectory: logs);
        SecretStore = CreateProductionSecretStore(appName);
        prefersReducedMotion = MacOSAccessibilityPreferences.DetectPrefersReducedMotion();
        prefersDarkTheme = MacOSAccessibilityPreferences.DetectPrefersDarkTheme();
        isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
        lastLifecycleCheckUtc = DateTimeOffset.UtcNow;
        lastLifecycleTimestamp = Stopwatch.GetTimestamp();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            MacOSUserNotificationBridge.Activated += OnNativeNotificationActivated;
            _ = MacOSUserNotificationBridge.IsAvailable;
            workspaceLifecycleObserver = MacOSWorkspaceLifecycleObserver.TryCreate();
            if (workspaceLifecycleObserver is not null)
            {
                workspaceLifecycleObserver.SystemSuspending += OnSystemSuspending;
                workspaceLifecycleObserver.SystemResumed += OnNativeSystemResumed;
            }

            platformPreferenceTimer = new System.Threading.Timer(
                CheckPlatformPreferences,
                null,
                PlatformPreferencePollInterval,
                PlatformPreferencePollInterval);
        }
    }

    public AppDataPaths Paths { get; }

    public ISecretStore SecretStore { get; }

    public bool UsesNativeSystemLifecycleNotifications => workspaceLifecycleObserver is not null;

    public bool PrefersReducedMotion
    {
        get
        {
            lock (preferenceLock)
            {
                return prefersReducedMotion;
            }
        }
    }

    public bool PrefersDarkTheme
    {
        get
        {
            lock (preferenceLock)
            {
                return prefersDarkTheme;
            }
        }
    }

    public bool IsNetworkAvailable
    {
        get
        {
            lock (preferenceLock)
            {
                return isNetworkAvailable;
            }
        }
    }

    public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged;

    public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged;

    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged;

    public event EventHandler? SystemSuspending;

    public event EventHandler<SystemResumedEventArgs>? SystemResumed;

    public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated;

    public NotificationActivationTarget? TakePendingNotificationActivation()
    {
        lock (notificationActivationLock)
        {
            var pending = pendingNotificationActivation;
            pendingNotificationActivation = null;
            return pending;
        }
    }

    public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(
        CancellationToken cancellationToken) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? MacOSUserNotificationBridge.GetAuthorizationStatusAsync(cancellationToken)
            : Task.FromResult(NotificationAuthorizationStatus.Unavailable);

    public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(
        CancellationToken cancellationToken) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? MacOSUserNotificationBridge.RequestAuthorizationAsync(cancellationToken)
            : Task.FromResult(NotificationAuthorizationStatus.Unavailable);

    public Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Title) && string.IsNullOrWhiteSpace(request.Body))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "Notification title and body are empty."));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return MacOSUserNotificationBridge.DeliverAsync(request, cancellationToken);
        }

        Debug.WriteLine($"Tapal notification: {request.Title} - {request.Body}");
        return Task.FromResult(NotificationDeliveryResult.NotDelivered(
            NotificationAuthorizationStatus.Unavailable,
            "Native notifications are unavailable on this platform."));
    }

    public Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Notification.ActionId))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "Scheduled notifications require a stable identifier."));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return MacOSUserNotificationBridge.ScheduleAsync(request, cancellationToken);
        }

        return Task.FromResult(NotificationDeliveryResult.NotDelivered(
            NotificationAuthorizationStatus.Unavailable,
            "Scheduled native notifications are unavailable on this platform."));
    }

    public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identifierPrefix))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "A scheduled-notification identifier prefix is required."));
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return MacOSUserNotificationBridge.CancelScheduledAsync(identifierPrefix, cancellationToken);
        }

        return Task.FromResult(NotificationDeliveryResult.NotDelivered(
            NotificationAuthorizationStatus.Unavailable,
            "Scheduled native notifications are unavailable on this platform."));
    }

    public Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? MacOSUserNotificationBridge.SetBadgeCountAsync(count, cancellationToken)
            : Task.FromResult(NotificationDeliveryResult.NotDelivered(
                NotificationAuthorizationStatus.Unavailable,
                "Native badges are unavailable on this platform."));

    public Task<ExternalUriLaunchResult> OpenExternalUriAsync(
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
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true
            });
            return Task.FromResult(ExternalUriLaunchResult.Opened());
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Task.FromResult(ExternalUriLaunchResult.NotOpened(
                $"The operating system could not open the address: {exception.Message}"));
        }
    }

    public Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var validation = ValidateLocalFileForHandoff(path);
        if (validation.Error is not null)
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(validation.Error));
        }

        try
        {
            Process.Start(new ProcessStartInfo(validation.FullPath!)
            {
                UseShellExecute = true
            });
            return Task.FromResult(LocalFileLaunchResult.Opened());
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(
                $"The operating system could not open the inspected file: {exception.Message}"));
        }
    }

    public void Dispose()
    {
        disposed = true;
        MacOSUserNotificationBridge.Activated -= OnNativeNotificationActivated;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        if (workspaceLifecycleObserver is not null)
        {
            workspaceLifecycleObserver.SystemSuspending -= OnSystemSuspending;
            workspaceLifecycleObserver.SystemResumed -= OnNativeSystemResumed;
            workspaceLifecycleObserver.Dispose();
        }

        platformPreferenceTimer?.Dispose();
    }

    private void CheckPlatformPreferences(object? state)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            var current = MacOSAccessibilityPreferences.DetectPrefersReducedMotion();
            PublishReducedMotionPreference(current);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Reduced motion preference check failed: {exception.Message}");
        }

        try
        {
            var current = MacOSAccessibilityPreferences.DetectPrefersDarkTheme();
            PublishDarkThemePreference(current);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Dark theme preference check failed: {exception.Message}");
        }

        if (workspaceLifecycleObserver is null)
        {
            DetectSystemResume();
        }
    }

    private static (string? FullPath, string? Error) ValidateLocalFileForHandoff(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return (null, "A local file path is required.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, $"The local file path is invalid: {exception.Message}");
        }

        if (!File.Exists(fullPath))
        {
            return (null, "The inspected local file no longer exists.");
        }

        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(fullPath).LinkTarget is not null)
            {
                return (null, "Tapal will not hand a symbolic link or reparse point to another application.");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, $"Tapal could not verify the inspected local file: {exception.Message}");
        }

        return (fullPath, null);
    }

    private void OnSystemSuspending(object? sender, EventArgs args) =>
        SystemSuspending?.Invoke(this, EventArgs.Empty);

    private void OnNativeNotificationActivated(NotificationActivationTarget target)
    {
        lock (notificationActivationLock)
        {
            pendingNotificationActivation = target;
        }

        NotificationActivated?.Invoke(this, new NotificationActivatedEventArgs(target));
    }

    private void OnNativeSystemResumed(object? sender, SystemResumedEventArgs args) =>
        SystemResumed?.Invoke(this, args);

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) =>
        PublishNetworkAvailability(args.IsAvailable);

    private void PublishNetworkAvailability(bool current)
    {
        EventHandler<NetworkAvailabilityChangedEventArgs>? handler;
        lock (preferenceLock)
        {
            if (current == isNetworkAvailable)
            {
                return;
            }

            isNetworkAvailable = current;
            handler = NetworkAvailabilityChanged;
        }

        handler?.Invoke(this, new NetworkAvailabilityChangedEventArgs(current));
    }

    private void DetectSystemResume()
    {
        var checkedAt = DateTimeOffset.UtcNow;
        var timestamp = Stopwatch.GetTimestamp();
        DateTimeOffset previousUtc;
        long previousTimestamp;
        lock (preferenceLock)
        {
            previousUtc = lastLifecycleCheckUtc;
            previousTimestamp = lastLifecycleTimestamp;
            lastLifecycleCheckUtc = checkedAt;
            lastLifecycleTimestamp = timestamp;
        }

        var wallClockElapsed = checkedAt - previousUtc;
        var monotonicElapsed = Stopwatch.GetElapsedTime(previousTimestamp, timestamp);
        var estimatedSleep = wallClockElapsed - monotonicElapsed;
        if (estimatedSleep >= ResumeDetectionThreshold)
        {
            SystemResumed?.Invoke(this, new SystemResumedEventArgs(estimatedSleep));
        }
    }

    private void PublishReducedMotionPreference(bool current)
    {
        EventHandler<ReducedMotionPreferenceChangedEventArgs>? handler;
        lock (preferenceLock)
        {
            if (current == prefersReducedMotion)
            {
                return;
            }

            prefersReducedMotion = current;
            handler = ReducedMotionPreferenceChanged;
        }

        handler?.Invoke(this, new ReducedMotionPreferenceChangedEventArgs(current));
    }

    private void PublishDarkThemePreference(bool current)
    {
        EventHandler<DarkThemePreferenceChangedEventArgs>? handler;
        lock (preferenceLock)
        {
            if (current == prefersDarkTheme)
            {
                return;
            }

            prefersDarkTheme = current;
            handler = DarkThemePreferenceChanged;
        }

        handler?.Invoke(this, new DarkThemePreferenceChangedEventArgs(current));
    }

    private static ISecretStore CreateProductionSecretStore(string appName)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return new MacOSKeychainSecretStore(appName);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new WindowsCredentialManagerSecretStore(appName);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return new LinuxSecretServiceSecretStore(appName);
        }

        return new UnavailableSecretStore("Tapal requires an OS-backed secure store for production use.");
    }

}

public sealed class LocalDevelopmentPlatformServices : IPlatformServices
{
    private readonly List<NotificationRequest> notifications = [];
    private readonly List<ScheduledNotificationRequest> scheduledNotifications = [];
    private readonly object notificationLock = new();
    private readonly List<Uri> openedExternalUris = [];
    private readonly List<string> openedLocalFiles = [];
    private bool prefersReducedMotion;
    private bool prefersDarkTheme;
    private bool isNetworkAvailable = true;
    private NotificationAuthorizationStatus notificationAuthorizationStatus = NotificationAuthorizationStatus.Authorized;
    private int? lastBadgeCount;
    private NotificationActivationTarget? pendingNotificationActivation;

    public LocalDevelopmentPlatformServices(
        string rootDirectory,
        bool? prefersReducedMotion = null,
        bool? prefersDarkTheme = null)
    {
        var configDirectory = Path.Combine(rootDirectory, "config");
        Paths = new AppDataPaths(
            ConfigDirectory: configDirectory,
            DataDirectory: Path.Combine(rootDirectory, "data"),
            CacheDirectory: Path.Combine(rootDirectory, "cache"),
            LogsDirectory: Path.Combine(rootDirectory, "logs"));
        SecretStore = new FileDevelopmentSecretStore(Path.Combine(configDirectory, "secrets"));
        this.prefersReducedMotion = prefersReducedMotion ?? MacOSAccessibilityPreferences.DetectPrefersReducedMotion();
        this.prefersDarkTheme = prefersDarkTheme ?? MacOSAccessibilityPreferences.DetectPrefersDarkTheme();
    }

    public AppDataPaths Paths { get; }

    public ISecretStore SecretStore { get; }

    public bool PrefersReducedMotion => prefersReducedMotion;

    public bool PrefersDarkTheme => prefersDarkTheme;

    public bool IsNetworkAvailable => isNetworkAvailable;

    public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged;

    public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged;

    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged;

    public event EventHandler? SystemSuspending;

    public event EventHandler<SystemResumedEventArgs>? SystemResumed;

    public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated;

    public NotificationActivationTarget? TakePendingNotificationActivation()
    {
        lock (notificationLock)
        {
            var pending = pendingNotificationActivation;
            pendingNotificationActivation = null;
            return pending;
        }
    }

    public IReadOnlyList<NotificationRequest> Notifications
    {
        get
        {
            lock (notificationLock)
            {
                return notifications.ToArray();
            }
        }
    }

    public int? LastBadgeCount
    {
        get
        {
            lock (notificationLock)
            {
                return lastBadgeCount;
            }
        }
    }

    public IReadOnlyList<ScheduledNotificationRequest> ScheduledNotifications
    {
        get
        {
            lock (notificationLock)
            {
                return scheduledNotifications.ToArray();
            }
        }
    }

    public IReadOnlyList<Uri> OpenedExternalUris
    {
        get
        {
            lock (notificationLock)
            {
                return openedExternalUris.ToArray();
            }
        }
    }

    public IReadOnlyList<string> OpenedLocalFiles
    {
        get
        {
            lock (notificationLock)
            {
                return openedLocalFiles.ToArray();
            }
        }
    }

    public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult(notificationAuthorizationStatus);

    public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(
        CancellationToken cancellationToken)
    {
        if (notificationAuthorizationStatus == NotificationAuthorizationStatus.NotDetermined)
        {
            notificationAuthorizationStatus = NotificationAuthorizationStatus.Authorized;
        }

        return Task.FromResult(notificationAuthorizationStatus);
    }

    public Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken)
    {
        if (notificationAuthorizationStatus is not (
            NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "Fixture notification permission is unavailable."));
        }

        lock (notificationLock)
        {
            notifications.Add(request);
        }

        return Task.FromResult(NotificationDeliveryResult.Delivered(notificationAuthorizationStatus));
    }

    public Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken)
    {
        if (notificationAuthorizationStatus is not (
            NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "Fixture notification permission is unavailable."));
        }

        if (string.IsNullOrWhiteSpace(request.Notification.ActionId) ||
            request.DeliverAtUtc <= DateTimeOffset.UtcNow)
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "A future scheduled notification with a stable identifier is required."));
        }

        lock (notificationLock)
        {
            scheduledNotifications.RemoveAll(existing => string.Equals(
                existing.Notification.ActionId,
                request.Notification.ActionId,
                StringComparison.Ordinal));
            scheduledNotifications.Add(request with { DeliverAtUtc = request.DeliverAtUtc.ToUniversalTime() });
        }

        return Task.FromResult(NotificationDeliveryResult.Delivered(notificationAuthorizationStatus));
    }

    public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identifierPrefix))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "A scheduled-notification identifier prefix is required."));
        }

        lock (notificationLock)
        {
            scheduledNotifications.RemoveAll(existing =>
                existing.Notification.ActionId?.StartsWith(identifierPrefix, StringComparison.Ordinal) == true);
        }

        return Task.FromResult(NotificationDeliveryResult.Delivered(notificationAuthorizationStatus));
    }

    public Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken)
    {
        if (notificationAuthorizationStatus is not (
            NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or
            NotificationAuthorizationStatus.Ephemeral))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "Fixture badge permission is unavailable."));
        }

        lock (notificationLock)
        {
            lastBadgeCount = Math.Max(0, count);
        }

        return Task.FromResult(NotificationDeliveryResult.Delivered(notificationAuthorizationStatus));
    }

    public Task<ExternalUriLaunchResult> OpenExternalUriAsync(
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

        lock (notificationLock)
        {
            openedExternalUris.Add(uri);
        }

        return Task.FromResult(ExternalUriLaunchResult.Opened());
    }

    public Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(
                "A local file path is required."));
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(
                $"The local file path is invalid: {exception.Message}"));
        }

        if (!File.Exists(fullPath))
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(
                "The inspected local file no longer exists."));
        }

        try
        {
            var attributes = File.GetAttributes(fullPath);
            if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(fullPath).LinkTarget is not null)
            {
                return Task.FromResult(LocalFileLaunchResult.NotOpened(
                    "Tapal will not hand a symbolic link or reparse point to another application."));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(
                $"Tapal could not verify the inspected local file: {exception.Message}"));
        }

        lock (notificationLock)
        {
            openedLocalFiles.Add(fullPath);
        }

        return Task.FromResult(LocalFileLaunchResult.Opened());
    }

    public void SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus value) =>
        notificationAuthorizationStatus = value;

    public void RaiseNotificationActivatedForTesting(NotificationActivationTarget target)
    {
        if (target == NotificationActivationTarget.None)
        {
            return;
        }

        lock (notificationLock)
        {
            pendingNotificationActivation = target;
        }

        NotificationActivated?.Invoke(this, new NotificationActivatedEventArgs(target));
    }

    public void SetPrefersReducedMotionForTesting(bool value)
    {
        if (value == prefersReducedMotion)
        {
            return;
        }

        prefersReducedMotion = value;
        ReducedMotionPreferenceChanged?.Invoke(this, new ReducedMotionPreferenceChangedEventArgs(value));
    }

    public void SetPrefersDarkThemeForTesting(bool value)
    {
        if (value == prefersDarkTheme)
        {
            return;
        }

        prefersDarkTheme = value;
        DarkThemePreferenceChanged?.Invoke(this, new DarkThemePreferenceChangedEventArgs(value));
    }

    public void SetNetworkAvailableForTesting(bool value)
    {
        if (value == isNetworkAvailable)
        {
            return;
        }

        isNetworkAvailable = value;
        NetworkAvailabilityChanged?.Invoke(this, new NetworkAvailabilityChangedEventArgs(value));
    }

    public void SignalSystemResumedForTesting(TimeSpan? estimatedSleepDuration = null) =>
        SystemResumed?.Invoke(
            this,
            new SystemResumedEventArgs(estimatedSleepDuration ?? TimeSpan.FromMinutes(5)));

    public void SignalSystemSuspendingForTesting() =>
        SystemSuspending?.Invoke(this, EventArgs.Empty);
}

internal static class MacOSAccessibilityPreferences
{
    private const string CoreFoundationPath = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint CfStringEncodingUtf8 = 0x08000100;
    private const int CfNumberIntType = 9;

    public static bool DetectPrefersReducedMotion()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return false;
        }

        try
        {
            return ReadBooleanPreference("reduceMotion", "com.apple.universalaccess");
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static bool DetectPrefersDarkTheme()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return false;
        }

        try
        {
            var style = ReadStringPreference("AppleInterfaceStyle", "NSGlobalDomain");
            return string.Equals(style, "Dark", StringComparison.OrdinalIgnoreCase);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool ReadBooleanPreference(string key, string domain)
    {
        var keyRef = CreateString(key);
        var domainRef = CreateString(domain);
        if (keyRef == IntPtr.Zero || domainRef == IntPtr.Zero)
        {
            ReleaseIfNeeded(keyRef);
            ReleaseIfNeeded(domainRef);
            return false;
        }

        try
        {
            var valueRef = CFPreferencesCopyAppValue(keyRef, domainRef);
            if (valueRef == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var typeId = CFGetTypeID(valueRef);
                if (typeId == CFBooleanGetTypeID())
                {
                    return CFBooleanGetValue(valueRef);
                }

                if (typeId == CFNumberGetTypeID() &&
                    CFNumberGetValue(valueRef, CfNumberIntType, out var intValue))
                {
                    return intValue != 0;
                }

                return false;
            }
            finally
            {
                CFRelease(valueRef);
            }
        }
        finally
        {
            CFRelease(keyRef);
            CFRelease(domainRef);
        }
    }

    private static string? ReadStringPreference(string key, string domain)
    {
        var keyRef = CreateString(key);
        var domainRef = CreateString(domain);
        if (keyRef == IntPtr.Zero || domainRef == IntPtr.Zero)
        {
            ReleaseIfNeeded(keyRef);
            ReleaseIfNeeded(domainRef);
            return null;
        }

        try
        {
            var valueRef = CFPreferencesCopyAppValue(keyRef, domainRef);
            if (valueRef == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                if (CFGetTypeID(valueRef) != CFStringGetTypeID())
                {
                    return null;
                }

                var buffer = new byte[256];
                if (!CFStringGetCString(valueRef, buffer, buffer.Length, CfStringEncodingUtf8))
                {
                    return null;
                }

                var length = Array.IndexOf(buffer, (byte)0);
                if (length < 0)
                {
                    length = buffer.Length;
                }

                return Encoding.UTF8.GetString(buffer, 0, length);
            }
            finally
            {
                CFRelease(valueRef);
            }
        }
        finally
        {
            CFRelease(keyRef);
            CFRelease(domainRef);
        }
    }

    private static IntPtr CreateString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value + '\0');
        return CFStringCreateWithCString(IntPtr.Zero, bytes, CfStringEncodingUtf8);
    }

    private static void ReleaseIfNeeded(IntPtr value)
    {
        if (value != IntPtr.Zero)
        {
            CFRelease(value);
        }
    }

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFPreferencesCopyAppValue(IntPtr key, IntPtr applicationId);

    [DllImport(CoreFoundationPath)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, byte[] cString, uint encoding);

    [DllImport(CoreFoundationPath)]
    private static extern ulong CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationPath)]
    private static extern ulong CFBooleanGetTypeID();

    [DllImport(CoreFoundationPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFBooleanGetValue(IntPtr boolean);

    [DllImport(CoreFoundationPath)]
    private static extern ulong CFNumberGetTypeID();

    [DllImport(CoreFoundationPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFNumberGetValue(IntPtr number, int type, out int value);

    [DllImport(CoreFoundationPath)]
    private static extern ulong CFStringGetTypeID();

    [DllImport(CoreFoundationPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr theString, byte[] buffer, int bufferSize, uint encoding);

    [DllImport(CoreFoundationPath)]
    private static extern void CFRelease(IntPtr cf);
}

public sealed class FileDevelopmentSecretStore : ISecretStore
{
    private readonly string rootDirectory;

    public FileDevelopmentSecretStore(string rootDirectory)
    {
        this.rootDirectory = rootDirectory;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(rootDirectory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                rootDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = PathFor(name);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4 * 1024,
                             FileOptions.Asynchronous | FileOptions.WriteThrough))
            await using (var writer = new StreamWriter(
                             stream,
                             new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                             bufferSize: 4 * 1024,
                             leaveOpen: true))
            {
                RestrictSecretPermissions(temporaryPath);
                await writer.WriteAsync(secret.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite: true);
            RestrictSecretPermissions(path);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        var path = PathFor(name);
        return File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken)
            : null;
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        var path = PathFor(name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }

    private string PathFor(string name)
    {
        var safeName = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(name));
        return Path.Combine(rootDirectory, $"{safeName}.secret");
    }

    private static void RestrictSecretPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}

public sealed class MacOSKeychainSecretStore : ISecretStore
{
    private readonly string serviceName;

    public MacOSKeychainSecretStore(string serviceName)
    {
        this.serviceName = serviceName;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await DeleteAsync(name, cancellationToken);
        var serviceBytes = Encoding.UTF8.GetBytes(serviceName);
        var accountBytes = Encoding.UTF8.GetBytes(name);
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        var status = SecKeychainAddGenericPassword(
            IntPtr.Zero,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            (uint)secretBytes.Length,
            secretBytes,
            out var itemRef);
        if (itemRef != IntPtr.Zero)
        {
            CFRelease(itemRef);
        }

        if (status != 0)
        {
            throw new InvalidOperationException($"Could not save secret to macOS Keychain. OSStatus: {status}.");
        }
    }

    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var serviceBytes = Encoding.UTF8.GetBytes(serviceName);
        var accountBytes = Encoding.UTF8.GetBytes(name);
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            out var passwordLength,
            out var passwordData,
            out var itemRef);
        if (itemRef != IntPtr.Zero)
        {
            CFRelease(itemRef);
        }

        if (status != 0)
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            var bytes = new byte[passwordLength];
            Marshal.Copy(passwordData, bytes, 0, bytes.Length);
            return Task.FromResult<string?>(Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, passwordData);
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var serviceBytes = Encoding.UTF8.GetBytes(serviceName);
        var accountBytes = Encoding.UTF8.GetBytes(name);
        var status = SecKeychainFindGenericPassword(
            IntPtr.Zero,
            (uint)serviceBytes.Length,
            serviceBytes,
            (uint)accountBytes.Length,
            accountBytes,
            out _,
            out var passwordData,
            out var itemRef);
        if (passwordData != IntPtr.Zero)
        {
            SecKeychainItemFreeContent(IntPtr.Zero, passwordData);
        }

        if (status == 0 && itemRef != IntPtr.Zero)
        {
            SecKeychainItemDelete(itemRef);
            CFRelease(itemRef);
        }

        return Task.CompletedTask;
    }

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainAddGenericPassword(
        IntPtr keychain,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        uint passwordLength,
        byte[] passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainFindGenericPassword(
        IntPtr keychain,
        uint serviceNameLength,
        byte[] serviceName,
        uint accountNameLength,
        byte[] accountName,
        out uint passwordLength,
        out IntPtr passwordData,
        out IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);

    [DllImport("/System/Library/Frameworks/Security.framework/Security")]
    private static extern int SecKeychainItemDelete(IntPtr itemRef);

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);
}

public sealed class WindowsCredentialManagerSecretStore : ISecretStore
{
    private const uint CredentialTypeGeneric = 1;
    private const uint CredentialPersistLocalMachine = 2;
    private readonly string serviceName;

    public WindowsCredentialManagerSecretStore(string serviceName)
    {
        this.serviceName = serviceName;
    }

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = TargetName(name);
        var secretBytes = Encoding.Unicode.GetBytes(secret);
        var credential = new NativeCredential
        {
            Type = CredentialTypeGeneric,
            TargetName = targetName,
            CredentialBlobSize = (uint)secretBytes.Length,
            Persist = CredentialPersistLocalMachine,
            UserName = Environment.UserName
        };

        var blob = Marshal.AllocCoTaskMem(secretBytes.Length);
        try
        {
            Marshal.Copy(secretBytes, 0, blob, secretBytes.Length);
            credential.CredentialBlob = blob;
            if (!CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException($"Could not save secret to Windows Credential Manager. Win32 error: {Marshal.GetLastWin32Error()}.");
            }
        }
        finally
        {
            CryptographicZeroMemory(blob, secretBytes.Length);
            Marshal.FreeCoTaskMem(blob);
            Array.Clear(secretBytes);
        }

        return Task.CompletedTask;
    }

    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!CredRead(TargetName(name), CredentialTypeGeneric, 0, out var credentialPointer))
        {
            return Task.FromResult<string?>(null);
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            return Task.FromResult<string?>(Encoding.Unicode.GetString(bytes));
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CredDelete(TargetName(name), CredentialTypeGeneric, 0);
        return Task.CompletedTask;
    }

    private string TargetName(string name) => $"{serviceName}/{name}";

    private static void CryptographicZeroMemory(IntPtr pointer, int length)
    {
        if (pointer == IntPtr.Zero || length <= 0)
        {
            return;
        }

        Span<byte> zeros = stackalloc byte[Math.Min(length, 1024)];
        var remaining = length;
        var offset = 0;
        while (remaining > 0)
        {
            var chunk = Math.Min(zeros.Length, remaining);
            Marshal.Copy(zeros[..chunk].ToArray(), 0, pointer + offset, chunk);
            offset += chunk;
            remaining -= chunk;
        }
    }

    [DllImport("Advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("Advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, uint type, uint reservedFlag, out IntPtr credential);

    [DllImport("Advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("Advapi32.dll", SetLastError = true)]
    private static extern void CredFree(IntPtr credential);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }
}

public sealed class LinuxSecretServiceSecretStore : ISecretStore
{
    private readonly string serviceName;

    public LinuxSecretServiceSecretStore(string serviceName)
    {
        this.serviceName = serviceName;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        var result = await RunSecretToolAsync(
            ["store", "--label", $"{serviceName} secret", "service", serviceName, "account", name],
            secret,
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Could not save secret to Linux Secret Service. {result.StandardError.Trim()}");
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        var result = await RunSecretToolAsync(
            ["lookup", "service", serviceName, "account", name],
            input: null,
            cancellationToken);
        return result.ExitCode == 0 ? result.StandardOutput.TrimEnd('\r', '\n') : null;
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        await RunSecretToolAsync(
            ["clear", "service", serviceName, "account", name],
            input: null,
            cancellationToken);
    }

    private static async Task<SecretToolResult> RunSecretToolAsync(
        IReadOnlyList<string> arguments,
        string? input,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("secret-tool")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start secret-tool.");
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
                process.StandardInput.Close();
            }

            var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new SecretToolResult(process.ExitCode, stdout, stderr);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("Linux production secrets require libsecret's secret-tool to be installed and unlocked.", exception);
        }
    }

    private sealed record SecretToolResult(int ExitCode, string StandardOutput, string StandardError);
}

public sealed class UnavailableSecretStore : ISecretStore
{
    private readonly string message;

    public UnavailableSecretStore(string message)
    {
        this.message = message;
    }

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(message);

    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(message);

    public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(message);
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> secrets = new(StringComparer.Ordinal);

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        secrets[name] = secret;
        return Task.CompletedTask;
    }

    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        secrets.TryGetValue(name, out var secret);
        return Task.FromResult(secret);
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        secrets.Remove(name);
        return Task.CompletedTask;
    }
}
