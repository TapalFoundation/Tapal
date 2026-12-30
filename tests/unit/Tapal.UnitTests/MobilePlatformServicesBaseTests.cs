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

    [Theory]
    [InlineData(NotificationActivationTarget.Mail)]
    [InlineData(NotificationActivationTarget.CleaningAssistant)]
    [InlineData(NotificationActivationTarget.Calendar)]
    [InlineData(NotificationActivationTarget.Tasks)]
    [InlineData(NotificationActivationTarget.Support)]
    public void Native_notification_route_round_trips(NotificationActivationTarget target)
    {
        var encoded = NativeNotificationContract.EncodeTarget(target);

        Assert.True(NativeNotificationContract.TryDecodeTarget(encoded, out var decoded));
        Assert.Equal(target, decoded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("tapal.route.0")]
    [InlineData("tapal.route.999")]
    [InlineData("https://example.test")]
    public void Native_notification_route_rejects_invalid_values(string? value)
    {
        Assert.False(NativeNotificationContract.TryDecodeTarget(value, out var target));
        Assert.Equal(NotificationActivationTarget.None, target);
    }

    [Fact]
    public void Native_notification_identifier_preserves_safe_action_id_and_replaces_unsafe_values()
    {
        var safe = new NotificationRequest(
            "Title",
            "Body",
            "tapal.mail-reminder.abc-123",
            NotificationActivationTarget.Mail);
        var unsafeRequest = safe with { ActionId = "unsafe/value" };

        Assert.Equal(safe.ActionId, NativeNotificationContract.CreateIdentifier(safe, "tapal.test."));
        var generated = NativeNotificationContract.CreateIdentifier(unsafeRequest, "tapal.test.");
        Assert.StartsWith("tapal.test.", generated, StringComparison.Ordinal);
        Assert.DoesNotContain('/', generated);
        Assert.True(generated.Length <= NativeNotificationContract.MaximumIdentifierLength);
    }

    [Fact]
    public void Scheduled_notification_record_round_trips_bounded_private_payload()
    {
        var deliverAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUniversalTime();
        var original = new ScheduledNotificationRequest(
            new NotificationRequest(
                "Tapal reminder",
                "A private reminder is ready.",
                "mail-reminders-due",
                NotificationActivationTarget.Mail),
            deliverAt);

        var encoded = NativeNotificationContract.EncodeScheduledRecord(original);

        Assert.True(NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var decoded));
        Assert.NotNull(decoded);
        Assert.Equal(original.Notification with { Sound = NotificationSoundSelection.System }, decoded.Notification);
        Assert.Equal(deliverAt.ToUnixTimeMilliseconds(), decoded.DeliverAtUtc.ToUnixTimeMilliseconds());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64")]
    [InlineData("AQ==")]
    public void Scheduled_notification_record_rejects_missing_or_damaged_payload(string encoded)
    {
        Assert.False(NativeNotificationContract.TryDecodeScheduledRecord(encoded, out var decoded));
        Assert.Null(decoded);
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
