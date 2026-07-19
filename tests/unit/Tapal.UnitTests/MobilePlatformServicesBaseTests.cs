using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class MobilePlatformServicesBaseTests
{
    [Fact]
    public void Publishes_mobile_lifecycle_preferences_and_activation_once()
    {
        using var services = new TestMobilePlatformServices();
        var suspendingCount = 0;
        var resumedDuration = TimeSpan.Zero;
        var reducedMotionChanges = 0;
        var darkThemeChanges = 0;
        var activationCount = 0;

        services.SystemSuspending += (_, _) => suspendingCount++;
        services.SystemResumed += (_, args) => resumedDuration = args.EstimatedSleepDuration;
        services.ReducedMotionPreferenceChanged += (_, _) => reducedMotionChanges++;
        services.DarkThemePreferenceChanged += (_, _) => darkThemeChanges++;
        services.NotificationActivated += (_, _) => activationCount++;

        services.PublishReducedMotionPreference(true);
        services.PublishReducedMotionPreference(true);
        services.PublishDarkThemePreference(true);
        services.PublishDarkThemePreference(true);
        services.NotifyApplicationSuspending();
        services.NotifyApplicationResumed(TimeSpan.FromMinutes(3));
        services.PublishNotificationActivation(NotificationActivationTarget.Mail);

        Assert.True(services.PrefersReducedMotion);
        Assert.True(services.PrefersDarkTheme);
        Assert.Equal(1, reducedMotionChanges);
        Assert.Equal(1, darkThemeChanges);
        Assert.Equal(1, suspendingCount);
        Assert.Equal(TimeSpan.FromMinutes(3), resumedDuration);
        Assert.Equal(1, activationCount);
        Assert.Equal(NotificationActivationTarget.Mail, services.TakePendingNotificationActivation());
        Assert.Null(services.TakePendingNotificationActivation());
    }

    [Fact]
    public async Task Explicitly_reports_unimplemented_native_notifications()
    {
        using var services = new TestMobilePlatformServices();

        var result = await services.ShowNotificationAsync(
            new NotificationRequest("Title", "Body", null),
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(NotificationAuthorizationStatus.Unavailable, result.AuthorizationStatus);
        Assert.Contains("not available", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TestMobilePlatformServices()
        : MobilePlatformServicesBase(
            new AppDataPaths("config", "data", "cache", "logs"),
            new InMemorySecretStore(),
            false,
            false)
    {
        public override Task<ExternalUriLaunchResult> OpenExternalUriAsync(
            Uri uri,
            CancellationToken cancellationToken) =>
            Task.FromResult(ExternalUriLaunchResult.Opened());

        public override Task<LocalFileLaunchResult> OpenLocalFileAsync(
            string path,
            CancellationToken cancellationToken) =>
            Task.FromResult(LocalFileLaunchResult.Opened());
    }
}
