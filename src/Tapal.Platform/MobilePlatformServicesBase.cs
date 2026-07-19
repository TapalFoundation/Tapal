using System.Net.NetworkInformation;

namespace Tapal.Platform;

public abstract class MobilePlatformServicesBase : IPlatformServices, IDisposable
{
    private readonly object stateLock = new();
    private readonly object notificationActivationLock = new();
    private bool prefersReducedMotion;
    private bool prefersDarkTheme;
    private bool isNetworkAvailable;
    private NotificationActivationTarget? pendingNotificationActivation;
    private bool disposed;

    protected MobilePlatformServicesBase(
        AppDataPaths paths,
        ISecretStore secretStore,
        bool prefersReducedMotion,
        bool prefersDarkTheme)
    {
        Paths = paths;
        SecretStore = secretStore;
        this.prefersReducedMotion = prefersReducedMotion;
        this.prefersDarkTheme = prefersDarkTheme;
        isNetworkAvailable = NetworkInterface.GetIsNetworkAvailable();
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public AppDataPaths Paths { get; }

    public ISecretStore SecretStore { get; }

    public bool PrefersReducedMotion
    {
        get
        {
            lock (stateLock)
            {
                return prefersReducedMotion;
            }
        }
    }

    public bool PrefersDarkTheme
    {
        get
        {
            lock (stateLock)
            {
                return prefersDarkTheme;
            }
        }
    }

    public bool IsNetworkAvailable
    {
        get
        {
            lock (stateLock)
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

    public virtual Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NotificationAuthorizationStatus.Unavailable);
    }

    public virtual Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NotificationAuthorizationStatus.Unavailable);
    }

    public virtual Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken) =>
        NativeNotificationsUnavailable(cancellationToken);

    public virtual Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken) =>
        NativeNotificationsUnavailable(cancellationToken);

    public virtual Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken) =>
        NativeNotificationsUnavailable(cancellationToken);

    public virtual Task<NotificationDeliveryResult> SetBadgeCountAsync(
        int count,
        CancellationToken cancellationToken) =>
        NativeNotificationsUnavailable(cancellationToken);

    public abstract Task<ExternalUriLaunchResult> OpenExternalUriAsync(
        Uri uri,
        CancellationToken cancellationToken);

    public abstract Task<LocalFileLaunchResult> OpenLocalFileAsync(
        string path,
        CancellationToken cancellationToken);

    public void NotifyApplicationSuspending() =>
        SystemSuspending?.Invoke(this, EventArgs.Empty);

    public void NotifyApplicationResumed(TimeSpan suspendedDuration) =>
        SystemResumed?.Invoke(
            this,
            new SystemResumedEventArgs(suspendedDuration < TimeSpan.Zero ? TimeSpan.Zero : suspendedDuration));

    public void PublishReducedMotionPreference(bool current)
    {
        EventHandler<ReducedMotionPreferenceChangedEventArgs>? handler;
        lock (stateLock)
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

    public void PublishDarkThemePreference(bool current)
    {
        EventHandler<DarkThemePreferenceChangedEventArgs>? handler;
        lock (stateLock)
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

    public void PublishNotificationActivation(NotificationActivationTarget target)
    {
        if (target == NotificationActivationTarget.None)
        {
            return;
        }

        lock (notificationActivationLock)
        {
            pendingNotificationActivation = target;
        }

        NotificationActivated?.Invoke(this, new NotificationActivatedEventArgs(target));
    }

    public virtual void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        if (SecretStore is IDisposable disposableSecretStore)
        {
            disposableSecretStore.Dispose();
        }
    }

    private static Task<NotificationDeliveryResult> NativeNotificationsUnavailable(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(NotificationDeliveryResult.NotDelivered(
            NotificationAuthorizationStatus.Unavailable,
            "Native mobile notifications are not available in this build."));
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
    {
        EventHandler<NetworkAvailabilityChangedEventArgs>? handler;
        lock (stateLock)
        {
            if (args.IsAvailable == isNetworkAvailable)
            {
                return;
            }

            isNetworkAvailable = args.IsAvailable;
            handler = NetworkAvailabilityChanged;
        }

        handler?.Invoke(this, new NetworkAvailabilityChangedEventArgs(args.IsAvailable));
    }
}
