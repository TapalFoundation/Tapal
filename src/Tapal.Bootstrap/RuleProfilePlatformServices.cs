using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.Bootstrap;

/// <summary>
/// Selected desktop profile paths for local configuration/data/cache/logs.
/// Native notifications, system lifecycle and credential backing retain the
/// production Tapal application identity. This owns that exact platform object
/// and preserves all ordinary API/event routes; it issues no Rules authority.
/// </summary>
internal sealed class RuleProfilePlatformServices : IPlatformServices, IDisposable
{
    private readonly DesktopPlatformServices actual;
    private int disposed;
    internal RuleProfilePlatformServices(RuleDesktopProfileSelection selection)
    {
        selection.RequireExistingRouting();
        Paths = new(Path.Combine(selection.ProfileDirectory, "config"),
            Path.GetDirectoryName(selection.Options.DatabasePath)!,
            Path.Combine(selection.ProfileDirectory, "cache"), Path.Combine(selection.ProfileDirectory, "logs"));
        actual = new DesktopPlatformServices();
    }
    public AppDataPaths Paths { get; }
    public ISecretStore SecretStore => actual.SecretStore;
    public bool PrefersReducedMotion => actual.PrefersReducedMotion;
    public bool PrefersDarkTheme => actual.PrefersDarkTheme;
    public bool IsNetworkAvailable => actual.IsNetworkAvailable;
    public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
    { add => actual.ReducedMotionPreferenceChanged += value; remove => actual.ReducedMotionPreferenceChanged -= value; }
    public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
    { add => actual.DarkThemePreferenceChanged += value; remove => actual.DarkThemePreferenceChanged -= value; }
    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
    { add => actual.NetworkAvailabilityChanged += value; remove => actual.NetworkAvailabilityChanged -= value; }
    public event EventHandler? SystemSuspending
    { add => actual.SystemSuspending += value; remove => actual.SystemSuspending -= value; }
    public event EventHandler<SystemResumedEventArgs>? SystemResumed
    { add => actual.SystemResumed += value; remove => actual.SystemResumed -= value; }
    public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
    { add => actual.NotificationActivated += value; remove => actual.NotificationActivated -= value; }
    public NotificationActivationTarget? TakePendingNotificationActivation() => actual.TakePendingNotificationActivation();
    public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) => actual.GetNotificationAuthorizationStatusAsync(ct);
    public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) => actual.RequestNotificationAuthorizationAsync(ct);
    public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest request, CancellationToken ct) => actual.ShowNotificationAsync(request, ct);
    public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest request, CancellationToken ct) => actual.ScheduleNotificationAsync(request, ct);
    public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) => actual.CancelScheduledNotificationsAsync(prefix, ct);
    public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(string identifier, string? generation, CancellationToken ct) => actual.ProbeScheduledNotificationAsync(identifier, generation, ct);
    public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken ct) => actual.GetNotificationSoundStatusAsync(ct);
    public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken ct) => ((IPlatformServices)actual).OpenNotificationSoundSettingsAsync(ct);
    public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken ct) => actual.ImportNotificationSoundAsync(source, ct);
    public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) => actual.SetBadgeCountAsync(count, ct);
    public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) => actual.OpenExternalUriAsync(uri, ct);
    public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) => actual.OpenLocalFileAsync(path, ct);
    public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) actual.Dispose(); }
}
