using System.Text.Json.Serialization;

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
    NotificationActivationTarget ActivationTarget = NotificationActivationTarget.None,
    NotificationSoundSelection? Sound = null);

public sealed record ScheduledNotificationRequest(
    NotificationRequest Notification,
    DateTimeOffset DeliverAtUtc,
    string? AttemptId = null);

public enum NotificationSoundMode : byte
{
    System = 0,
    TapalSoft = 1,
    Silent = 2,
    Imported = 3
}

// A filename is an opaque Tapal-owned asset, never a path or user-supplied title.
// Null request sound means the migrated System default. Account null means inherit.
public sealed record NotificationSoundSelection(
    [property: JsonRequired] NotificationSoundMode Mode,
    string? AssetName = null)
{
    public static NotificationSoundSelection System { get; } = new(NotificationSoundMode.System);
    public static NotificationSoundSelection TapalSoft { get; } = new(NotificationSoundMode.TapalSoft);
    public static NotificationSoundSelection Silent { get; } = new(NotificationSoundMode.Silent);

    [JsonIgnore]
    public bool IsValid => Mode switch
    {
        NotificationSoundMode.System or NotificationSoundMode.TapalSoft or NotificationSoundMode.Silent =>
            AssetName is null,
        NotificationSoundMode.Imported =>
            AssetName is { Length: 51 } name &&
            name.StartsWith("tapal-imported-", StringComparison.Ordinal) &&
            name.EndsWith(".wav", StringComparison.Ordinal) &&
            name.AsSpan(15, 32).IndexOfAnyExcept("0123456789abcdef") < 0,
        _ => false
    };
}

public enum NotificationSoundControl
{
    Unavailable,
    AppSelected,
    SystemManaged
}

public sealed record NotificationSoundStatus(
    NotificationSoundControl Control,
    string Detail,
    bool CanPreview = false,
    bool CanImport = false,
    bool CanOpenSystemSettings = false);

public sealed record NotificationSoundImportResult(
    bool Succeeded,
    NotificationSoundSelection? Selection,
    string Detail);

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

public enum NotificationScheduleOutcome
{
    Accepted,
    Rejected,
    Indeterminate,
    Completed
}

public sealed record NotificationScheduleStatus(
    NotificationScheduleOutcome Outcome,
    string Identifier,
    string? Generation);

public sealed record NotificationDeliveryResult(
    bool Succeeded,
    NotificationAuthorizationStatus AuthorizationStatus,
    string Detail,
    NotificationScheduleOutcome ScheduleOutcome = NotificationScheduleOutcome.Rejected,
    string? ScheduleGeneration = null)
{
    public static NotificationDeliveryResult Delivered(NotificationAuthorizationStatus authorizationStatus) =>
        new(true, authorizationStatus, "The operating system accepted the notification request.",
            NotificationScheduleOutcome.Accepted);

    public static NotificationDeliveryResult Scheduled(
        NotificationAuthorizationStatus authorizationStatus,
        string generation) =>
        new(true, authorizationStatus, "The operating system accepted the notification request.",
            NotificationScheduleOutcome.Accepted, generation);

    public static NotificationDeliveryResult Indeterminate(
        NotificationAuthorizationStatus authorizationStatus,
        string detail,
        string? generation = null) =>
        new(false, authorizationStatus, detail, NotificationScheduleOutcome.Indeterminate, generation);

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

    // Return the existing value, including an empty value, or publish the candidate
    // without replacing a winner among cooperating GetOrCreateAsync callers.
    // File, Windows and Linux stores require the same shared lock directory;
    // raw SaveAsync/DeleteAsync and external writers bypass that protocol.
    // Mobile stores document their process scope. The compatibility implementation
    // coordinates this process only. Rotation/deletion requires separate ownership.
    Task<string> GetOrCreateAsync(string name, string candidate, CancellationToken cancellationToken) =>
        SecretStoreCreation.GetOrCreateInProcessAsync(this, name, candidate, cancellationToken);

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

    Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(
        string identifier,
        string? generation,
        CancellationToken cancellationToken) =>
        Task.FromResult(new NotificationScheduleStatus(
            NotificationScheduleOutcome.Indeterminate, identifier, generation));

    Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new NotificationSoundStatus(
            NotificationSoundControl.Unavailable,
            "Native notification sounds are unavailable on this platform."));

    Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken cancellationToken) =>
        Task.FromResult(false);

    Task<NotificationSoundImportResult> ImportNotificationSoundAsync(
        Stream source,
        CancellationToken cancellationToken) =>
        Task.FromResult(new NotificationSoundImportResult(
            false, null, "Imported notification sounds are unavailable on this platform."));

    Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken cancellationToken);

    Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken cancellationToken);

    Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken cancellationToken);

    Task<LocalFileShareResult> ShareExportedFileAsync(
        string stagedFilePath,
        string suggestedFileName,
        string mimeType,
        CancellationToken cancellationToken) =>
        Task.FromResult(new LocalFileShareResult(
            LocalFileShareOutcome.Unavailable,
            "Native file sharing is unavailable on this platform."));
}

public enum LocalFileShareOutcome
{
    Shared,
    Cancelled,
    Unavailable,
    Failed
}

public sealed record LocalFileShareResult(LocalFileShareOutcome Outcome, string Detail);
