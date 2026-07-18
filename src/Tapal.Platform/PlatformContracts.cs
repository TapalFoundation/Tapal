namespace Tapal.Platform;

public sealed record AppDataPaths(
    string ConfigDirectory,
    string DataDirectory,
    string CacheDirectory,
    string LogsDirectory);

public sealed record NotificationRequest(
    string Title,
    string Body,
    string? ActionId,
    NotificationActivationTarget ActivationTarget = NotificationActivationTarget.None);

public sealed record ScheduledNotificationRequest(
    NotificationRequest Notification,
    DateTimeOffset DeliverAtUtc);

public enum NotificationActivationTarget
{
    None,
    Mail,
    CleaningAssistant,
    Calendar,
    Tasks,
    AccountSettings,
    MailSafety,
    NotificationSettings,
    Support
}

public enum NotificationAuthorizationStatus
{
    Unavailable,
    NotDetermined,
    Denied,
    Authorized,
    Provisional,
    Ephemeral
}

public sealed record NotificationDeliveryResult(
    bool Succeeded,
    NotificationAuthorizationStatus AuthorizationStatus,
    string Detail)
{
    public static NotificationDeliveryResult Delivered(NotificationAuthorizationStatus authorizationStatus) =>
        new(true, authorizationStatus, "macOS accepted the notification request.");

    public static NotificationDeliveryResult NotDelivered(
        NotificationAuthorizationStatus authorizationStatus,
        string detail) =>
        new(false, authorizationStatus, detail);
}

public sealed record ExternalUriLaunchResult(bool Succeeded, string Detail)
{
    public static ExternalUriLaunchResult Opened() =>
        new(true, "The operating system accepted the external web address.");

    public static ExternalUriLaunchResult NotOpened(string detail) =>
        new(false, detail);
}

public sealed record LocalFileLaunchResult(bool Succeeded, string Detail)
{
    public static LocalFileLaunchResult Opened() =>
        new(true, "The operating system accepted the inspected local file.");

    public static LocalFileLaunchResult NotOpened(string detail) =>
        new(false, detail);
}

public sealed class ReducedMotionPreferenceChangedEventArgs(bool prefersReducedMotion) : EventArgs
{
    public bool PrefersReducedMotion { get; } = prefersReducedMotion;
}

public sealed class DarkThemePreferenceChangedEventArgs(bool prefersDarkTheme) : EventArgs
{
    public bool PrefersDarkTheme { get; } = prefersDarkTheme;
}

public sealed class NetworkAvailabilityChangedEventArgs(bool isAvailable) : EventArgs
{
    public bool IsAvailable { get; } = isAvailable;
}

public sealed class SystemResumedEventArgs(TimeSpan estimatedSleepDuration) : EventArgs
{
    public TimeSpan EstimatedSleepDuration { get; } = estimatedSleepDuration;
}

public sealed class NotificationActivatedEventArgs(NotificationActivationTarget target) : EventArgs
{
    public NotificationActivationTarget Target { get; } = target;
}

public interface ISecretStore
{
    Task SaveAsync(string name, string secret, CancellationToken cancellationToken);

    Task<string?> ReadAsync(string name, CancellationToken cancellationToken);

    Task DeleteAsync(string name, CancellationToken cancellationToken);
}

public interface IPlatformServices
{
    AppDataPaths Paths { get; }

    ISecretStore SecretStore { get; }

    bool PrefersReducedMotion { get; }

    bool PrefersDarkTheme { get; }

    bool IsNetworkAvailable { get; }

    event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged;

    event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged;

    event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged;

    event EventHandler? SystemSuspending;

    event EventHandler<SystemResumedEventArgs>? SystemResumed;

    event EventHandler<NotificationActivatedEventArgs>? NotificationActivated;

    NotificationActivationTarget? TakePendingNotificationActivation();

    Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken cancellationToken);

    Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken cancellationToken);

    Task<NotificationDeliveryResult> ShowNotificationAsync(
        NotificationRequest request,
        CancellationToken cancellationToken);

    Task<NotificationDeliveryResult> ScheduleNotificationAsync(
        ScheduledNotificationRequest request,
        CancellationToken cancellationToken);

    Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(
        string identifierPrefix,
        CancellationToken cancellationToken);

    Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken cancellationToken);

    Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken cancellationToken);

    Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken cancellationToken);
}
