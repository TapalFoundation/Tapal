using System.Runtime.ExceptionServices;
using Tapal.Platform;
using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.Bootstrap;

/// <summary>One shared actual async release, including failed DI handoff.</summary>
internal sealed class ExplicitProfilePlatformOwner
{
    private readonly object gate = new();
    private Task? close;
    private Task? actualClose;
    internal ExplicitProfilePlatformOwner(IPlatformServices actual) => Actual = actual;
    internal IPlatformServices Actual { get; }
    internal Task CloseAsync()
    {
        TaskCompletionSource<bool>? starter = null; Task result;
        lock (gate)
        {
            if (close is null)
            {
                starter = new(TaskCreationOptions.RunContinuationsAsynchronously); close = starter.Task;
                actualClose = ReleaseAsync(starter);
            }
            result = close;
        }
        return result;
    }
    private async Task ReleaseAsync(TaskCompletionSource<bool> completion)
    {
        await Task.Yield(); // Actual task is stored under the close gate before native callbacks.
        Exception? first = null;
        try
        {
            if (Actual is IAsyncDisposable asynchronous) await asynchronous.DisposeAsync().ConfigureAwait(false);
            else if (Actual is IDisposable synchronous) synchronous.Dispose();
        }
        catch (Exception error) { first = error; }
        finally
        {
            if (first is null) completion.TrySetResult(true);
            else { completion.TrySetException(first); _ = completion.Task.Exception; }
        }
    }
    internal async Task JoinReleaseAsync()
    {
        Exception? first = null;
        try { await CloseAsync().ConfigureAwait(false); } catch (Exception error) { first = error; }
        Task? actual; lock (gate) actual = actualClose;
        if (actual is not null) try { await actual.ConfigureAwait(false); } catch (Exception error) { first ??= error; }
        if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
    }
}

/// <summary>All native capabilities retain the exact original host identity.</summary>
internal sealed class ExplicitProfilePlatformServices : IPlatformServices, IPlatformPhysicalOwnership, IPlatformPresentationPreferences, IAsyncDisposable
{
    private readonly ExplicitProfilePlatformOwner owner;
    private IPlatformServices Actual => owner.Actual;
    internal ExplicitProfilePlatformServices(ExplicitProfilePlatformOwner actualOwner, AppDataPaths paths)
    { owner = actualOwner; Paths = paths; }
    public IPlatformServices PhysicalPlatformOwner => Actual;
    public AppDataPaths Paths { get; }
    public ISecretStore SecretStore => Actual.SecretStore;
    public bool PrefersReducedMotion => Actual.PrefersReducedMotion;
    public bool PrefersDarkTheme => Actual.PrefersDarkTheme;
    public bool IsNetworkAvailable => Actual.IsNetworkAvailable;
    // Borrow only the capability of the exact retained physical host. The facade
    // does not query, clone, activate or close its source; the existing owner does.
    public ISystemPresentationPreferencesSource? PresentationPreferencesSource =>
        (Actual as IPlatformPresentationPreferences)?.PresentationPreferencesSource;
    public event EventHandler? PresentationPreferencesRefreshRequested
    {
        add
        {
            if (Actual is IPlatformPresentationPreferences preferences)
                preferences.PresentationPreferencesRefreshRequested += value;
        }
        remove
        {
            if (Actual is IPlatformPresentationPreferences preferences)
                preferences.PresentationPreferencesRefreshRequested -= value;
        }
    }
    public event EventHandler<ReducedMotionPreferenceChangedEventArgs>? ReducedMotionPreferenceChanged
    { add => Actual.ReducedMotionPreferenceChanged += value; remove => Actual.ReducedMotionPreferenceChanged -= value; }
    public event EventHandler<DarkThemePreferenceChangedEventArgs>? DarkThemePreferenceChanged
    { add => Actual.DarkThemePreferenceChanged += value; remove => Actual.DarkThemePreferenceChanged -= value; }
    public event EventHandler<NetworkAvailabilityChangedEventArgs>? NetworkAvailabilityChanged
    { add => Actual.NetworkAvailabilityChanged += value; remove => Actual.NetworkAvailabilityChanged -= value; }
    public event EventHandler? SystemSuspending
    { add => Actual.SystemSuspending += value; remove => Actual.SystemSuspending -= value; }
    public event EventHandler<SystemResumedEventArgs>? SystemResumed
    { add => Actual.SystemResumed += value; remove => Actual.SystemResumed -= value; }
    public event EventHandler<NotificationActivatedEventArgs>? NotificationActivated
    { add => Actual.NotificationActivated += value; remove => Actual.NotificationActivated -= value; }
    public NotificationActivationTarget? TakePendingNotificationActivation() => Actual.TakePendingNotificationActivation();
    public Task<NotificationAuthorizationStatus> GetNotificationAuthorizationStatusAsync(CancellationToken ct) => Actual.GetNotificationAuthorizationStatusAsync(ct);
    public Task<NotificationAuthorizationStatus> RequestNotificationAuthorizationAsync(CancellationToken ct) => Actual.RequestNotificationAuthorizationAsync(ct);
    public Task<NotificationDeliveryResult> ShowNotificationAsync(NotificationRequest request, CancellationToken ct) => Actual.ShowNotificationAsync(request, ct);
    public Task<NotificationDeliveryResult> ScheduleNotificationAsync(ScheduledNotificationRequest request, CancellationToken ct) => Actual.ScheduleNotificationAsync(request, ct);
    public Task<NotificationDeliveryResult> CancelScheduledNotificationsAsync(string prefix, CancellationToken ct) => Actual.CancelScheduledNotificationsAsync(prefix, ct);
    public Task<NotificationScheduleStatus> ProbeScheduledNotificationAsync(string identifier, string? generation, CancellationToken ct) => Actual.ProbeScheduledNotificationAsync(identifier, generation, ct);
    public Task<NotificationSoundStatus> GetNotificationSoundStatusAsync(CancellationToken ct) => Actual.GetNotificationSoundStatusAsync(ct);
    public Task<bool> OpenNotificationSoundSettingsAsync(CancellationToken ct) => Actual.OpenNotificationSoundSettingsAsync(ct);
    public Task<NotificationSoundImportResult> ImportNotificationSoundAsync(Stream source, CancellationToken ct) => Actual.ImportNotificationSoundAsync(source, ct);
    public Task<NotificationDeliveryResult> SetBadgeCountAsync(int count, CancellationToken ct) => Actual.SetBadgeCountAsync(count, ct);
    public Task<ExternalUriLaunchResult> OpenExternalUriAsync(Uri uri, CancellationToken ct) => Actual.OpenExternalUriAsync(uri, ct);
    public Task<LocalFileLaunchResult> OpenLocalFileAsync(string path, CancellationToken ct) => Actual.OpenLocalFileAsync(path, ct);
    public ValueTask DisposeAsync() => new(owner.JoinReleaseAsync());
}
