using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.Platform;

public sealed class DesktopPlatformServices : IPlatformServices, IPlatformPresentationPreferences, IDisposable
{
    private static readonly TimeSpan PlatformPreferencePollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ResumeDetectionThreshold = TimeSpan.FromSeconds(10);
    private readonly object preferenceLock = new();
    private readonly System.Threading.Timer? platformPreferenceTimer;
    private readonly MacOSWorkspaceLifecycleObserver? workspaceLifecycleObserver;
    private readonly OwnedPlatformPresentationPreferences? presentationPreferences;
    private readonly object notificationActivationLock = new();
    private bool prefersReducedMotion;
    private bool prefersDarkTheme;
    private bool isNetworkAvailable;
    private DateTimeOffset lastLifecycleCheckUtc;
    private long lastLifecycleTimestamp;
    private bool disposed;
    private NotificationActivationTarget? pendingNotificationActivation;

    internal const string DefaultAppName = "Tapal";

    internal static AppDataPaths GetDefaultDataPaths(string appName)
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

        return new AppDataPaths(
            ConfigDirectory: Path.Combine(root, "config"),
            DataDirectory: Path.Combine(root, "data"),
            CacheDirectory: cache,
            LogsDirectory: logs);
    }

    public DesktopPlatformServices(string appName = DefaultAppName) : this(appName, null) { }

    public DesktopPlatformServices(ISystemPresentationPreferencesSource presentationPreferencesSource,
        string appName = DefaultAppName) : this(appName,
            presentationPreferencesSource ?? throw new ArgumentNullException(nameof(presentationPreferencesSource))) { }

    private DesktopPlatformServices(string appName,
        ISystemPresentationPreferencesSource? presentationPreferencesSource)
    {
        Paths = GetDefaultDataPaths(appName);
        LocalFileHandoffStaging.PruneExistingCopies(Paths.CacheDirectory);
        if (presentationPreferencesSource is not null)
            presentationPreferences = new(presentationPreferencesSource, PublishReducedMotionPreference);
        ISecretStore? acquiredSecretStore = null;
        bool networkAttempted = false, notificationAttempted = false;
        bool suspendingAttempted = false, resumedAttempted = false;
        try
        {
            SecretStore = acquiredSecretStore = CreateProductionSecretStore(appName, Paths.ConfigDirectory);
            // No native preference query before the UI exists. Unknown motion uses the conservative compatibility value.
            prefersReducedMotion = presentationPreferencesSource?.Snapshot.ReducedMotion ?? true;
            prefersDarkTheme = MacOSAccessibilityPreferences.DetectPrefersDarkTheme();
            isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
            lastLifecycleCheckUtc = DateTimeOffset.UtcNow;
            lastLifecycleTimestamp = Stopwatch.GetTimestamp();
            networkAttempted = true;
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                notificationAttempted = true;
                MacOSUserNotificationBridge.Activated += OnNativeNotificationActivated;
                _ = MacOSUserNotificationBridge.IsAvailable;
                workspaceLifecycleObserver = MacOSWorkspaceLifecycleObserver.TryCreate();
                if (workspaceLifecycleObserver is not null)
                {
                    suspendingAttempted = true;
                    workspaceLifecycleObserver.SystemSuspending += OnSystemSuspending;
                    resumedAttempted = true;
                    workspaceLifecycleObserver.SystemResumed += OnNativeSystemResumed;
                }

                platformPreferenceTimer = new System.Threading.Timer(
                    CheckPlatformPreferences,
                    null,
                    PlatformPreferencePollInterval,
                    PlatformPreferencePollInterval);
            }
            presentationPreferences?.Start();
        }
        catch (Exception original) when (presentationPreferences is not null)
        {
            lock (preferenceLock) disposed = true;
            presentationPreferences.DisposeAfter(original,
            [
                () => { if (notificationAttempted) MacOSUserNotificationBridge.Activated -= OnNativeNotificationActivated; },
                () => { if (networkAttempted) NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged; },
                () => { if (suspendingAttempted) workspaceLifecycleObserver!.SystemSuspending -= OnSystemSuspending; },
                () => { if (resumedAttempted) workspaceLifecycleObserver!.SystemResumed -= OnNativeSystemResumed; },
                () => workspaceLifecycleObserver?.Dispose(),
                () => platformPreferenceTimer?.Dispose(),
                () => { if (acquiredSecretStore is IDisposable actual) actual.Dispose(); }
            ]);
            throw;
        }
    }

    public AppDataPaths Paths { get; }

    public ISecretStore SecretStore { get; }

    public bool UsesNativeSystemLifecycleNotifications => workspaceLifecycleObserver is not null;

    public ISystemPresentationPreferencesSource? PresentationPreferencesSource => presentationPreferences?.Source;
    public event EventHandler? PresentationPreferencesRefreshRequested;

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

    public async Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
            !MacOSUserNotificationBridge.IsSoundSelectionAvailable)
            return new NotificationSoundStatus(
                NotificationSoundControl.Unavailable,
                "Native notification delivery and sound samples are unavailable in this desktop build.");
        var authorization = await GetNotificationAuthorizationStatusAsync(cancellationToken);
        return new NotificationSoundStatus(
            NotificationSoundControl.AppSelected,
            authorization is NotificationAuthorizationStatus.Authorized or
                NotificationAuthorizationStatus.Provisional or NotificationAuthorizationStatus.Ephemeral
                ? "macOS accepts System, Tapal Soft, and Silent choices; Focus or system settings can silence them. Imported sounds need an isolated app container that this desktop package does not yet provide."
                : "Tapal can save a built-in sound choice after macOS permission. Imported sounds need an isolated app container that this desktop package does not yet provide.",
            CanPreview: authorization is NotificationAuthorizationStatus.Authorized or
                NotificationAuthorizationStatus.Provisional or NotificationAuthorizationStatus.Ephemeral,
            CanImport: false);
    }

    public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(
        Stream source,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new NotificationSoundImportResult(
            false, null,
            "Imported sounds are unavailable in this macOS desktop package until its Library/Sounds custody is isolated."));
    }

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

    public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(
        string identifier,
        string? generation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
            ? MacOSUserNotificationBridge.ProbeScheduledAsync(identifier, generation, cancellationToken)
            : Task.FromResult(new NotificationScheduleStatus(
                NotificationScheduleOutcome.Indeterminate, identifier, generation));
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
                "The operating system could not open the address."));
        }
    }

    public async Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LocalFileHandoffStage? stage = null;
        try
        {
            stage = await LocalFileHandoffStaging.StageAsync(
                path, Paths.CacheDirectory, cancellationToken);
            var validation = LocalFileHandoffPolicy.Inspect(stage.FullPath);
            if (!validation.Succeeded)
            {
                stage.Discard();
                return LocalFileLaunchResult.NotOpened(validation.Error!);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Process.Start(new ProcessStartInfo(validation.FullPath!)
            {
                UseShellExecute = true
            });
            return LocalFileLaunchResult.Opened();
        }
        catch (OperationCanceledException)
        {
            stage?.Discard();
            throw;
        }
        catch (SourceAdmissionException exception) when (exception.Reason == SourceAdmissionFailureReason.TooLarge)
        {
            stage?.Discard();
            return LocalFileLaunchResult.NotOpened(
                "This file exceeds Tapal's 64 MiB external-open limit. Save it locally instead.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or
            System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            stage?.Discard();
            return LocalFileLaunchResult.NotOpened(
                "The operating system could not open the inspected file.");
        }
    }

    public void Dispose()
    {
        // Preserve the original explicit retry of notification/network/workspace/timer cleanup.
        lock (preferenceLock) disposed = true;
        Exception? original = null;
        try
        {
            if (SecretStore is MacOSKeychainSecretStore macKeychain)
            {
                macKeychain.BeginShutdown();
            }

            if (SecretStore is IDisposable secretDisposable)
            {
                secretDisposable.Dispose();
            }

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
        catch (Exception error) { original = error; }
        if (presentationPreferences is not null) presentationPreferences.DisposeAfter(original);
        else if (original is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(original).Throw();
    }

    private void CheckPlatformPreferences(object? state)
    {
        if (disposed)
        {
            return;
        }

        try
        {
            // The UI presenter performs the native refresh on its admitted native/UI thread.
            PresentationPreferencesRefreshRequested?.Invoke(this, EventArgs.Empty);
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
            if (disposed || current == prefersReducedMotion)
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

    private static ISecretStore CreateProductionSecretStore(string appName, string? configDirectory = null)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return configDirectory is null
                ? new MacOSKeychainSecretStore(appName)
                : new MacOSKeychainSecretStore(appName, configDirectory);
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
        RequireIsolatedRootDirectory(rootDirectory);
        var configDirectory = Path.Combine(rootDirectory, "config");
        Paths = new AppDataPaths(
            ConfigDirectory: configDirectory,
            DataDirectory: Path.Combine(rootDirectory, "data"),
            CacheDirectory: Path.Combine(rootDirectory, "cache"),
            LogsDirectory: Path.Combine(rootDirectory, "logs"));
        SecretStore = new FileDevelopmentSecretStore(Path.Combine(configDirectory, "secrets"));
        // Explicit development/test state has no native observer; unset motion is deterministic.
        this.prefersReducedMotion = prefersReducedMotion ?? false;
        this.prefersDarkTheme = prefersDarkTheme ?? MacOSAccessibilityPreferences.DetectPrefersDarkTheme();
    }

    public static void RequireIsolatedRootDirectory(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var developmentPath = NormalizeAbsoluteDirectory(rootDirectory);
        var defaults = DesktopPlatformServices.GetDefaultDataPaths(DesktopPlatformServices.DefaultAppName);
        string[] protectedPaths =
        [
            Path.GetDirectoryName(defaults.ConfigDirectory) ??
                throw new InvalidOperationException("Tapal's default installed storage root is unavailable."),
            defaults.ConfigDirectory,
            defaults.DataDirectory,
            defaults.CacheDirectory,
            defaults.LogsDirectory
        ];
        // Conservative lexical refusal only; physical aliases require separate native admission.
        var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ||
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
        foreach (var protectedPath in protectedPaths)
        {
            var installedPath = NormalizeAbsoluteDirectory(protectedPath);
            if (IsSameOrParentDirectory(developmentPath, installedPath, comparison) ||
                IsSameOrParentDirectory(installedPath, developmentPath, comparison))
                throw new ArgumentException("The development directory must be outside Tapal's default installed storage.",
                    nameof(rootDirectory));
        }
    }

    public static void RequireExistingIsolatedRootDirectory(string rootDirectory)
    {
        RequireIsolatedRootDirectory(rootDirectory);
        var acceptedPath = NormalizeAbsoluteDirectory(rootDirectory);
        if (!string.Equals(rootDirectory, acceptedPath, StringComparison.Ordinal))
            throw new ArgumentException("The synthetic preview home requires its canonical absolute directory spelling.", nameof(rootDirectory));
        // Conservative managed screen for this product's synthetic home only.
        // It grants no native alias/race, physical identity or key authority.
        for (DirectoryInfo? directory = new(acceptedPath);
             directory is not null; directory = directory.Parent)
        {
            var attributes = File.GetAttributes(directory.FullName);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The synthetic preview home requires existing non-reparse directory components.", nameof(rootDirectory));
        }
    }

    private static string NormalizeAbsoluteDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("Tapal storage paths must be absolute.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool IsSameOrParentDirectory(string parent, string path, StringComparison comparison) =>
        string.Equals(parent, path, comparison) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            comparison);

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
        if (request.AttemptId is not null &&
            (!NativeNotificationContract.IsSafeScheduleAttemptId(request.AttemptId) ||
             !NativeNotificationContract.IsSafeScheduledIdentifier(request.Notification.ActionId)))
        {
            return Task.FromResult(NotificationDeliveryResult.NotDelivered(
                notificationAuthorizationStatus,
                "The scheduled notification attempt or identifier is invalid."));
        }

        lock (notificationLock)
        {
            scheduledNotifications.RemoveAll(existing => string.Equals(
                existing.Notification.ActionId,
                request.Notification.ActionId,
                StringComparison.Ordinal));
            scheduledNotifications.Add(request with { DeliverAtUtc = request.DeliverAtUtc.ToUniversalTime() });
        }

        return Task.FromResult(request.AttemptId is null
            ? NotificationDeliveryResult.Delivered(notificationAuthorizationStatus)
            : NotificationDeliveryResult.Scheduled(notificationAuthorizationStatus, request.AttemptId));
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
        var validation = LocalFileHandoffPolicy.Inspect(path);
        if (validation.Error is not null)
        {
            return Task.FromResult(LocalFileLaunchResult.NotOpened(validation.Error));
        }

        lock (notificationLock)
        {
            openedLocalFiles.Add(validation.FullPath!);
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
    private static extern ulong CFStringGetTypeID();

    [DllImport(CoreFoundationPath)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool CFStringGetCString(IntPtr theString, byte[] buffer, int bufferSize, uint encoding);

    [DllImport(CoreFoundationPath)]
    private static extern void CFRelease(IntPtr cf);
}

public sealed partial class FileDevelopmentSecretStore : ISecretStore, ISecretRegistryTransactionProvider
{
    private readonly string rootDirectory;

    public FileDevelopmentSecretStore(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        this.rootDirectory = Path.GetFullPath(rootDirectory);
    }

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        return WriteAsync(name, secret, overwrite: true, cancellationToken);
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        await using var ownership = await DesktopSecretCreationLock.AcquireAsync(
            "file", string.Empty, name, Path.Combine(rootDirectory, ".creation-locks"), cancellationToken);
        var existing = await ReadAsync(name, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // File.Move(overwrite:false) is not itself a portable atomic compare-and-set.
        // Retain the cooperating-process lock through publication of the flushed file.
        await WriteAsync(name, candidate, overwrite: false, cancellationToken);
        return candidate;
    }

    private async Task WriteAsync(string name, string secret, bool overwrite, CancellationToken cancellationToken,
        bool requireRoot = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(secret);
        cancellationToken.ThrowIfCancellationRequested();
        // Registry acquisition has already established its root and retained lock.
        // Never recreate a removed ownership domain from inside that transaction.
        if (!requireRoot) EnsurePrivateDirectory();
        var path = PathFor(name);
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var published = false;
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 4 * 1024,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(temporaryPath, options))
            await using (var writer = new StreamWriter(
                             stream,
                             new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                             bufferSize: 4 * 1024,
                             leaveOpen: true))
            {
                await writer.WriteAsync(secret.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, path, overwrite);
            // The adjacent temporary file already has private permissions. Rename
            // carries them; no fallible chmod/cancellation follows publication.
            published = true;
        }
        finally
        {
            try
            {
                if (!published) File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
        {
            await using var transaction = await AcquireRegistryAsync(cancellationToken).ConfigureAwait(false);
            return await transaction.ReadAsync(cancellationToken).ConfigureAwait(false);
        }

        return await ReadCoreAsync(name, requireRoot: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> ReadCoreAsync(string name, bool requireRoot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(name);
        try
        {
            return await File.ReadAllTextAsync(path,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) when (!requireRoot) { return null; }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathFor(name);
        // An ordinary absent namespace is also an idempotent deletion. Access and
        // other I/O failures must surface rather than being hidden by File.Exists.
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }

        return Task.CompletedTask;
    }

    private string PathFor(string name) =>
        PathForUtf8Bytes(Encoding.UTF8.GetBytes(name));

    private string PathForUtf8Bytes(ReadOnlySpan<byte> nameBytes)
    {
        if (nameBytes.Length <= 100)
        {
            return Path.Combine(rootDirectory, $"{Convert.ToHexString(nameBytes)}.secret");
        }

        Span<byte> hash = stackalloc byte[32];
        try
        {
            SHA256.HashData(nameBytes, hash);
            return Path.Combine(rootDirectory, $"sha256-{Convert.ToHexString(hash)}.secret");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    private void EnsurePrivateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(rootDirectory);
        }
        else
        {
            const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(rootDirectory, mode);
            File.SetUnixFileMode(rootDirectory, mode);
        }
    }
}

public sealed partial class MacOSKeychainSecretStore : ISecretStore, IDisposable
{
    private const int ItemNotFound = -25300;
    private const int DuplicateItem = -25299;
    private readonly string serviceName;
    private readonly MacOSEnvelopeSecretVault? envelopeVault;
    private readonly Func<string, string, DesktopSecretLookupResult> lookup;
    private readonly Func<string, string, byte[], int> add;
    private readonly IMacOSKeychainSaveNative saveNative;
    private readonly IMacOSKeychainDeleteNative deleteNative;

    public MacOSKeychainSecretStore(string serviceName)
        : this(serviceName, DesktopPlatformServices.GetDefaultDataPaths(serviceName).ConfigDirectory)
    {
    }

    public MacOSKeychainSecretStore(string serviceName, string configDirectory)
        : this(
            serviceName,
            Path.Combine(configDirectory, "vault"),
            MacOSCodeSigningModeDetector.DetectCurrentProcess(),
            MacOSDataProtectionKeychainKekClient.Instance)
    {
    }

    internal MacOSKeychainSecretStore(
        string serviceName,
        string vaultDirectory,
        MacOSCodeSigningInspection signingInspection,
        IMacOSDataProtectionKeychainClient? keychainClient = null)
    {
        this.serviceName = serviceName;
        envelopeVault = new MacOSEnvelopeSecretVault(serviceName, vaultDirectory, signingInspection, keychainClient);
        lookup = LookupSecret;
        add = AddSecret;
        saveNative = MacOSKeychainSaveNative.Instance;
        deleteNative = MacOSKeychainSaveNative.Instance;
    }

    internal MacOSKeychainSecretStore(
        string serviceName,
        Func<string, string, DesktopSecretLookupResult> lookup,
        Func<string, string, byte[], int>? add = null,
        IMacOSKeychainSaveNative? saveNative = null,
        IMacOSKeychainDeleteNative? deleteNative = null)
    {
        this.serviceName = serviceName;
        envelopeVault = null;
        this.lookup = lookup;
        this.add = add ?? AddSecret;
        this.saveNative = saveNative ?? MacOSKeychainSaveNative.Instance;
        this.deleteNative = deleteNative ?? MacOSKeychainSaveNative.Instance;
    }

    public MacOSSecretCustodyMode CustodyMode =>
        envelopeVault?.CustodyMode ?? MacOSSecretCustodyMode.InjectedTestSeam;

    public bool IsKeychainAccessDenied => envelopeVault?.IsKeychainAccessDenied ?? false;

    internal int KeychainCallCount => envelopeVault?.KeychainCallCount ?? 0;

    public void BeginShutdown() => envelopeVault?.BeginShutdown();

    internal void CancelPendingKeychainWait() => envelopeVault?.CancelPendingKeychainWait();

    public void Dispose() => envelopeVault?.Dispose();

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        if (IsFixedRegistryName(name)) RequireRegistryTextBounds(candidate);
        if (envelopeVault is not null)
        {
            var created = await envelopeVault.GetOrCreateAsync(name, candidate, cancellationToken).ConfigureAwait(false);
            if (IsFixedRegistryName(name)) RequireRegistryTextBounds(created);
            return created;
        }
        var bytes = Encoding.UTF8.GetBytes(candidate);
        int status;
        try
        {
            status = add(serviceName, name, bytes);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        }

        if (status == 0)
        {
            return candidate;
        }

        if (status == DuplicateItem)
        {
            return await ReadAsync(name, cancellationToken)
                ?? throw new InvalidOperationException("The existing macOS Keychain secret became unavailable during creation. Retry without replacing it.");
        }

        throw new InvalidOperationException($"Could not create secret in macOS Keychain. OSStatus: {status}.");
    }

    private static int AddSecret(string serviceName, string name, byte[] secretBytes)
    {
        var serviceBytes = Encoding.UTF8.GetBytes(serviceName);
        var accountBytes = Encoding.UTF8.GetBytes(name);
        var status = SecKeychainAddGenericPassword(
            IntPtr.Zero, (uint)serviceBytes.Length, serviceBytes,
            (uint)accountBytes.Length, accountBytes, (uint)secretBytes.Length, secretBytes,
            out var itemRef);
        if (itemRef != IntPtr.Zero)
        {
            CFRelease(itemRef);
        }

        return status;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        // Preserve the asynchronous fault/cancellation contract of the existing Save API.
        await Task.CompletedTask;
        if (IsFixedRegistryName(name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireRegistryTextBounds(secret);
        }
        if (envelopeVault is not null)
        {
            await envelopeVault.SaveAsync(name, secret, cancellationToken).ConfigureAwait(false);
            return;
        }
        MacOSKeychainSecretWriter.Save(saveNative, serviceName, name, secret, cancellationToken);
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (envelopeVault is not null)
        {
            var value = await envelopeVault.ReadAsync(name, cancellationToken).ConfigureAwait(false);
            if (value is not null && IsFixedRegistryName(name))
            {
                RequireRegistryTextBounds(value);
            }
            return value;
        }
        var result = lookup(serviceName, name);
        return IsFixedRegistryName(name)
            ? DecodeRegistryLookupResult(result)
            : result.Decode(ItemNotFound, Encoding.UTF8, "macOS Keychain", "OSStatus");
    }

    private static DesktopSecretLookupResult LookupSecret(string serviceName, string name)
    {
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
        byte[]? bytes = null;
        try
        {
            if (status != 0)
            {
                return new DesktopSecretLookupResult(status, null);
            }

            if (IsFixedRegistryName(name) && passwordLength > MaximumRegistryWireBytes)
                throw RegistryLimitFailure();
            bytes = new byte[passwordLength];
            if (bytes.Length > 0)
            {
                Marshal.Copy(passwordData, bytes, 0, bytes.Length);
            }
            return new DesktopSecretLookupResult(status, bytes);
        }
        catch
        {
            if (bytes is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }

            throw;
        }
        finally
        {
            if (passwordData != IntPtr.Zero)
            {
                SecKeychainItemFreeContent(IntPtr.Zero, passwordData);
            }

            if (itemRef != IntPtr.Zero)
            {
                CFRelease(itemRef);
            }
        }
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        if (envelopeVault is not null)
        {
            await envelopeVault.DeleteAsync(name, cancellationToken).ConfigureAwait(false);
            return;
        }
        MacOSKeychainSecretDeleter.Delete(deleteNative, serviceName, name, cancellationToken);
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

    [DllImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static extern void CFRelease(IntPtr cf);
}

public sealed partial class WindowsCredentialManagerSecretStore : ISecretStore
{
    private const uint CredentialTypeGeneric = 1;
    private const uint CredentialPersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;
    private const int MaximumTargetCharacters = 32767;
    private const int MaximumCredentialBlobBytes = 5 * 512;
    private readonly string serviceName;
    private readonly Func<string, DesktopSecretLookupResult> lookup;
    private readonly Action<string, string> write;
    private readonly Action<string> delete;
    private readonly string? creationLockDirectory;

    public WindowsCredentialManagerSecretStore(string serviceName)
        : this(serviceName, LookupSecret)
    {
    }

    internal WindowsCredentialManagerSecretStore(
        string serviceName,
        Func<string, DesktopSecretLookupResult> lookup,
        Action<string, string>? write = null,
        string? creationLockDirectory = null,
        Action<string>? delete = null)
    {
        ArgumentNullException.ThrowIfNull(serviceName);
        ArgumentNullException.ThrowIfNull(lookup);
        // Leave room for the separator and at least one account-name character.
        if (serviceName.Length == 0 || serviceName.Length > MaximumTargetCharacters - 2 ||
            serviceName.Contains('\0'))
            throw new ArgumentException("The credential service name is invalid.", nameof(serviceName));
        this.serviceName = serviceName;
        this.lookup = lookup;
        this.write = write ?? WriteSecret;
        this.creationLockDirectory = creationLockDirectory;
        this.delete = delete ?? DeleteSecret;
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        var targetName = TargetName(name);
        await using var creationLock = await DesktopSecretCreationLock.AcquireAsync(
            "windows-credential-manager", "", targetName.ToUpperInvariant(), creationLockDirectory, cancellationToken);
        var existing = await ReadAsync(name, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        cancellationToken.ThrowIfCancellationRequested();
        // An unused candidate need not fit when the established value exists.
        ValidatePublication(candidate);
        write(targetName, candidate);
        return candidate;
    }

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var targetName = TargetName(name);
        ValidatePublication(secret);
        write(targetName, secret);
        return Task.CompletedTask;
    }

    // Side-effect-free preflight for both ordinary writes and the future native
    // registry adapter, which must call it before recording Pending. The current
    // UTF-16 blob encoding uses two bytes per code unit, with no terminator.
    internal static void ValidatePublication(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (secret.Length > MaximumCredentialBlobBytes / 2)
            throw new ArgumentException(
                "The secret exceeds Windows Credential Manager capacity.", nameof(secret));
    }

    private static void WriteSecret(string targetName, string secret)
    {
        ValidatePublication(secret);
        var secretBytes = Encoding.Unicode.GetBytes(secret);
        var blob = IntPtr.Zero;
        try
        {
            var credential = new NativeCredential
            {
                Type = CredentialTypeGeneric,
                TargetName = targetName,
                CredentialBlobSize = (uint)secretBytes.Length,
                Persist = CredentialPersistLocalMachine,
                UserName = Environment.UserName
            };
            blob = Marshal.AllocCoTaskMem(secretBytes.Length);
            if (secretBytes.Length > 0) Marshal.Copy(secretBytes, 0, blob, secretBytes.Length);
            credential.CredentialBlob = blob;
            if (!CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException($"Could not save secret to Windows Credential Manager. Win32 error: {Marshal.GetLastWin32Error()}.");
            }
        }
        finally
        {
            // Reuse the cleared managed bytes to wipe the native allocation. No
            // uninitialized stack buffer or extra cleanup allocation is involved.
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(secretBytes);
            try
            {
                if (blob != IntPtr.Zero && secretBytes.Length > 0)
                    Marshal.Copy(secretBytes, 0, blob, secretBytes.Length);
            }
            finally { Marshal.FreeCoTaskMem(blob); }
        }

    }

    public Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = lookup(TargetName(name));
        return Task.FromResult(result.Decode(
            ErrorNotFound, Encoding.Unicode, "Windows Credential Manager", "Win32 error"));
    }

    private static DesktopSecretLookupResult LookupSecret(string targetName) =>
        LookupSecret(targetName, uint.MaxValue);

    // The established helper registry has the same 2,560-byte native capacity as
    // WriteSecret. Ordinary credential reads keep their historical behavior.
    private static DesktopSecretLookupResult LookupSecret(string targetName, uint maximumBlobBytes)
    {
        if (!CredRead(targetName, CredentialTypeGeneric, 0, out var credentialPointer))
        {
            // Capture immediately, before any other native call can replace it.
            return new DesktopSecretLookupResult(Marshal.GetLastWin32Error(), null);
        }

        byte[]? bytes = null;
        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize > maximumBlobBytes)
                throw new InvalidOperationException(
                    "Helper registry credential exceeds Windows Credential Manager capacity.");
            bytes = new byte[credential.CredentialBlobSize];
            if (bytes.Length > 0)
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            }
            return new DesktopSecretLookupResult(0, bytes);
        }
        catch
        {
            if (bytes is not null)
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
            }

            throw;
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        delete(TargetName(name));
        return Task.CompletedTask;
    }

    private string TargetName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length == 0 || name.Length > MaximumTargetCharacters - serviceName.Length - 1 ||
            name.Contains('\0'))
            throw new ArgumentException("The credential account name is invalid.", nameof(name));
        var target = $"{serviceName}/{name}";
        WindowsCredentialTargetPolicy.RequireOrdinaryTarget(target);
        return target;
    }

    private static void DeleteSecret(string targetName)
    {
        if (CredDelete(targetName, CredentialTypeGeneric, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound)
            throw new InvalidOperationException(
                $"Could not delete secret from Windows Credential Manager. Win32 error: {error}.");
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

public sealed partial class LinuxSecretServiceSecretStore : ISecretStore
{
    private readonly string serviceName;
    private readonly Func<IReadOnlyList<string>, string?, CancellationToken, Task<DesktopSecretToolResult>> run;
    private readonly bool ownsDefaultSecretToolRunner;
    private readonly string? creationLockDirectory;
    private readonly Func<string, string, CancellationToken, Task<LinuxSecretServiceMetadata>> readMetadata;

    public LinuxSecretServiceSecretStore(string serviceName)
        : this(serviceName, RunSecretToolForLookupOrCreationAsync, LinuxSecretServiceMetadataLookup.ReadAsync)
    {
        ownsDefaultSecretToolRunner = true;
    }

    internal LinuxSecretServiceSecretStore(
        string serviceName,
        Func<IReadOnlyList<string>, string?, CancellationToken, Task<DesktopSecretToolResult>> run,
        Func<string, string, CancellationToken, Task<LinuxSecretServiceMetadata>> readMetadata,
        string? creationLockDirectory = null)
    {
        this.serviceName = serviceName;
        this.run = run;
        this.readMetadata = readMetadata ?? throw new ArgumentNullException(nameof(readMetadata));
        this.creationLockDirectory = creationLockDirectory;
    }

    public async Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        if (IsFixedRegistryName(name)) RequireRegistryToolAdmission();
        await using var creationLock = await DesktopSecretCreationLock.AcquireAsync(
            "linux-secret-service", serviceName, name, creationLockDirectory, cancellationToken);
        var existing = await ReadAsync(name, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var registry = IsFixedRegistryName(name);
        if (registry)
        {
            RequireRegistryTextBounds(candidate);
            RequireRegistryToolAdmission();
        }
        // Once publication starts, retain ownership until secret-tool confirms it.
        // Cancelling its process cannot cancel a write already submitted over D-Bus.
        DesktopSecretToolResult result;
        try
        {
            result = await run(
                ["store", "--label", $"{serviceName} secret", "service", serviceName, "account", name],
                candidate, CancellationToken.None);
            if (registry) RequireRegistryToolResultBounds(result);
        }
        catch when (registry)
        {
            Volatile.Write(ref registryToolPoisoned, 1);
            throw RegistryToolUnconfirmed();
        }
        if (registry)
        {
            if (result.ExitCode != 0 || result.StandardError.Length != 0)
            {
                Volatile.Write(ref registryToolPoisoned, 1);
                throw RegistryToolUnconfirmed();
            }
        }
        else if (result.ExitCode != 0 || result.StandardError.Length != 0)
        {
            throw new InvalidOperationException($"Could not create secret in Linux Secret Service. Exit code: {result.ExitCode}.");
        }

        return candidate;
    }

    public async Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        if (IsFixedRegistryName(name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireRegistryTextBounds(secret);
            var registryResult = await RunBoundedRegistryToolAsync(
                ["store", "--label", $"{serviceName} secret", "service", serviceName, "account", name],
                secret, cancellationToken);
            if (registryResult.ExitCode != 0 || registryResult.StandardError.Length != 0)
            {
                Volatile.Write(ref registryToolPoisoned, 1);
                throw RegistryToolUnconfirmed();
            }
            return;
        }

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
        cancellationToken.ThrowIfCancellationRequested();
        if (IsFixedRegistryName(name)) RequireRegistryToolAdmission();
        var result = await run(
            ["lookup", "service", serviceName, "account", name],
            null,
            cancellationToken);
        if (IsFixedRegistryName(name)) RequireRegistryToolResultBounds(result);
        if (result.ExitCode == 0 && result.StandardError.Length == 0)
        {
            // secret-tool adds a newline only for a TTY; redirected stdout is exact.
            return result.StandardOutput;
        }

        // Missing and a dismissed unlock prompt can both yield this tuple.
        // Only a successful metadata search with no matching items proves absence.
        if (result.ExitCode == 1 && result.StandardOutput.Length == 0 && result.StandardError.Length == 0)
        {
            var metadata = await readMetadata(serviceName, name, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata.MatchingItems == 0 && metadata.LockedItems == 0)
            {
                return null;
            }
            throw new InvalidOperationException("The Linux secret exists but is unavailable or locked.");
        }

        throw new InvalidOperationException($"Could not read secret from Linux Secret Service. Exit code: {result.ExitCode}.");
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var registry = IsFixedRegistryName(name);
        if (registry) RequireRegistryToolAdmission();
        DesktopSecretToolResult result;
        try
        {
            result = await run(
                ["clear", "service", serviceName, "account", name],
                null, cancellationToken);
            if (registry) RequireRegistryToolResultBounds(result);
        }
        catch (RegistryToolNotStartedCancellation) when (registry && ownsDefaultSecretToolRunner)
        {
            // Only our owned runner can prove that no child was started. An
            // injected delegate's cancellation remains effect-unknown.
            throw;
        }
        catch when (registry)
        {
            Volatile.Write(ref registryToolPoisoned, 1);
            throw RegistryToolUnconfirmed();
        }
        if ((result.ExitCode is not (0 or 1)) ||
            result.StandardOutput.Length != 0 || result.StandardError.Length != 0)
        {
            if (IsFixedRegistryName(name))
            {
                Volatile.Write(ref registryToolPoisoned, 1);
                throw RegistryToolUnconfirmed();
            }
            throw new InvalidOperationException($"Could not delete secret from Linux Secret Service. Exit code: {result.ExitCode}.");
        }

        // clear can return 1 for no unlocked matching item. Idempotent success
        // requires verifying that no locked or unlocked matching item remains.
        try
        {
            var metadata = await readMetadata(serviceName, name, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (metadata.MatchingItems != 0 || metadata.LockedItems != 0)
            {
                throw new InvalidOperationException("The Linux secret could not be deleted because a matching item remains.");
            }
        }
        catch when (IsFixedRegistryName(name))
        {
            Volatile.Write(ref registryToolPoisoned, 1);
            throw RegistryToolUnconfirmed();
        }
    }

    private static async Task<DesktopSecretToolResult> RunSecretToolAsync(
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
            return new DesktopSecretToolResult(process.ExitCode, stdout, stderr);
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("Linux production secrets require libsecret's secret-tool to be installed and unlocked.", exception);
        }
    }

    private static async Task<DesktopSecretToolResult> RunSecretToolForLookupOrCreationAsync(
        IReadOnlyList<string> arguments,
        string? input,
        CancellationToken cancellationToken)
    {
        if (IsFixedRegistryToolCommand(arguments))
            return await RunBoundedRegistryToolAsync(arguments, input, cancellationToken);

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
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
                if (input is not null)
                {
                    await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
                    process.StandardInput.Close();
                }

                await process.WaitForExitAsync(cancellationToken);
                return new DesktopSecretToolResult(process.ExitCode, await stdout, await stderr);
            }
            catch
            {
                // Never release a creation lock while a cancelled child can still write.
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                finally
                {
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                throw;
            }
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new InvalidOperationException("Linux production secrets require libsecret's secret-tool to be installed and unlocked.", exception);
        }
    }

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

    public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(message);

    public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(message);
}

/// <summary>Explicitly shared backing identity; unrelated default stores remain isolated.</summary>
public sealed class InMemorySecretStoreState
{
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Secrets = new(StringComparer.Ordinal);
    internal readonly SemaphoreSlim RegistryGate = new(1, 1);
}

public sealed class InMemorySecretStore : ISecretStore, ISecretRegistryTransactionProvider
{
    private readonly InMemorySecretStoreState state;

    public InMemorySecretStore() : this(new InMemorySecretStoreState()) { }

    public InMemorySecretStore(InMemorySecretStoreState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        this.state = state;
    }

    public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(secret);
        cancellationToken.ThrowIfCancellationRequested();
        state.Secrets[name] = secret;
        return Task.CompletedTask;
    }

    public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
        {
            // Diagnostic reads participate in ownership. A transaction must use its
            // own ReadAsync instead; recursively acquiring this gate would deadlock.
            await state.RegistryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.Secrets.TryGetValue(name, out var registry);
                return registry;
            }
            finally { state.RegistryGate.Release(); }
        }

        state.Secrets.TryGetValue(name, out var secret);
        return secret;
    }

    public Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        ArgumentNullException.ThrowIfNull(candidate);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(state.Secrets.GetOrAdd(name, candidate));
    }

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        RejectRegistryMutation(name);
        cancellationToken.ThrowIfCancellationRequested();
        state.Secrets.TryRemove(name, out _);
        return Task.CompletedTask;
    }

    public async ValueTask<ISecretRegistryTransaction> AcquireRegistryAsync(CancellationToken cancellationToken)
    {
        await state.RegistryGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new RegistryTransaction(state);
        }
        catch
        {
            state.RegistryGate.Release();
            throw;
        }
    }

    private static void RejectRegistryMutation(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (string.Equals(name, SecretRegistryStorage.Name, StringComparison.Ordinal))
            throw new InvalidOperationException("Helper registry changes require a registry transaction.");
    }

    // All admitted work here is synchronous dictionary access, with no callbacks,
    // external writer or pending I/O. The mutex therefore covers complete settlement.
    // Native asynchronous stores need a different lifetime/settlement implementation.
    private sealed class RegistryTransaction(InMemorySecretStoreState state) : ISecretRegistryTransaction
    {
        private readonly object lifetime = new();
        private int disposalRequested;
        private bool released;

        public Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposalRequested) != 0, this);
                cancellationToken.ThrowIfCancellationRequested();
                state.Secrets.TryGetValue(SecretRegistryStorage.Name, out var value);
                return Task.FromResult(value);
            }
        }

        public Task PublishAsync(string value, CancellationToken cancellationToken)
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref disposalRequested) != 0, this);
                ArgumentNullException.ThrowIfNull(value);
                cancellationToken.ThrowIfCancellationRequested();
                state.Secrets[SecretRegistryStorage.Name] = value;
                return Task.CompletedTask;
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref disposalRequested, 1);
            lock (lifetime)
            {
                if (!released)
                {
                    released = true;
                    state.RegistryGate.Release();
                }
                return ValueTask.CompletedTask;
            }
        }
    }
}
