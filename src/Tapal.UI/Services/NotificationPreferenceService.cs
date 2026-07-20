using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record NotificationPreferences(
    int SchemaVersion,
    string BadgeMode,
    string PrivacyMode,
    string FocusMode,
    bool QuietHoursEnabled,
    string QuietHoursStart,
    string QuietHoursEnd,
    bool NotifyPriorityPeople,
    bool NotifyFollowUps,
    bool NotifyCleanupSummaries,
    bool NotifyTransactions,
    bool NotifyNewslettersAndPromotions,
    bool NotifyAccountHealth = true,
    bool NotifySendAndDraftFailures = true,
    bool NotifySecurityAlerts = true,
    bool NotifyDailyBrief = false);

public sealed class NotificationPreferenceService
{
    public const int CurrentSchemaVersion = 4;
    public const string DefaultBadgeMode = "Needs Attention";
    public const string DefaultPrivacyMode = "Private";
    public const string DefaultFocusMode = "Normal";
    public const string DefaultQuietHoursStart = "18:00";
    public const string DefaultQuietHoursEnd = "08:00";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string path;

    public NotificationPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "notification-preferences.json");
    }

    public async Task<NotificationPreferences> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return Defaults();
        }

        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return Defaults();
        }

        var preferences = AppJsonSerializer.Deserialize<NotificationPreferences>(text, JsonOptions);
        return preferences?.SchemaVersion switch
        {
            CurrentSchemaVersion => Normalize(preferences),
            3 => Normalize(preferences with
            {
                SchemaVersion = CurrentSchemaVersion,
                NotifySecurityAlerts = true,
                NotifyDailyBrief = false
            }),
            2 => Normalize(preferences with
            {
                SchemaVersion = CurrentSchemaVersion,
                NotifySendAndDraftFailures = true,
                NotifySecurityAlerts = true,
                NotifyDailyBrief = false
            }),
            1 => Normalize(preferences with
            {
                SchemaVersion = CurrentSchemaVersion,
                NotifyAccountHealth = true,
                NotifySendAndDraftFailures = true,
                NotifySecurityAlerts = true,
                NotifyDailyBrief = false
            }),
            _ => Defaults()
        };
    }

    public Task<NotificationPreferences> SaveAsync(
        string badgeMode,
        string privacyMode,
        string focusMode,
        bool quietHoursEnabled,
        string quietHoursStart,
        string quietHoursEnd,
        bool notifyPriorityPeople,
        bool notifyFollowUps,
        bool notifyCleanupSummaries,
        bool notifyTransactions,
        bool notifyNewslettersAndPromotions,
        CancellationToken cancellationToken) =>
        SaveAsync(
            badgeMode,
            privacyMode,
            focusMode,
            quietHoursEnabled,
            quietHoursStart,
            quietHoursEnd,
            notifyPriorityPeople,
            notifyFollowUps,
            notifyCleanupSummaries,
            notifyTransactions,
            notifyNewslettersAndPromotions,
            notifyAccountHealth: true,
            notifySendAndDraftFailures: true,
            cancellationToken);

    public Task<NotificationPreferences> SaveAsync(
        string badgeMode,
        string privacyMode,
        string focusMode,
        bool quietHoursEnabled,
        string quietHoursStart,
        string quietHoursEnd,
        bool notifyPriorityPeople,
        bool notifyFollowUps,
        bool notifyCleanupSummaries,
        bool notifyTransactions,
        bool notifyNewslettersAndPromotions,
        bool notifyAccountHealth,
        CancellationToken cancellationToken) =>
        SaveAsync(
            badgeMode,
            privacyMode,
            focusMode,
            quietHoursEnabled,
            quietHoursStart,
            quietHoursEnd,
            notifyPriorityPeople,
            notifyFollowUps,
            notifyCleanupSummaries,
            notifyTransactions,
            notifyNewslettersAndPromotions,
            notifyAccountHealth,
            notifySendAndDraftFailures: true,
            cancellationToken);

    public Task<NotificationPreferences> SaveAsync(
        string badgeMode,
        string privacyMode,
        string focusMode,
        bool quietHoursEnabled,
        string quietHoursStart,
        string quietHoursEnd,
        bool notifyPriorityPeople,
        bool notifyFollowUps,
        bool notifyCleanupSummaries,
        bool notifyTransactions,
        bool notifyNewslettersAndPromotions,
        bool notifyAccountHealth,
        bool notifySendAndDraftFailures,
        CancellationToken cancellationToken) =>
        SaveAsync(
            badgeMode,
            privacyMode,
            focusMode,
            quietHoursEnabled,
            quietHoursStart,
            quietHoursEnd,
            notifyPriorityPeople,
            notifyFollowUps,
            notifyCleanupSummaries,
            notifyTransactions,
            notifyNewslettersAndPromotions,
            notifyAccountHealth,
            notifySendAndDraftFailures,
            notifySecurityAlerts: true,
            notifyDailyBrief: false,
            cancellationToken);

    public async Task<NotificationPreferences> SaveAsync(
        string badgeMode,
        string privacyMode,
        string focusMode,
        bool quietHoursEnabled,
        string quietHoursStart,
        string quietHoursEnd,
        bool notifyPriorityPeople,
        bool notifyFollowUps,
        bool notifyCleanupSummaries,
        bool notifyTransactions,
        bool notifyNewslettersAndPromotions,
        bool notifyAccountHealth,
        bool notifySendAndDraftFailures,
        bool notifySecurityAlerts,
        bool notifyDailyBrief,
        CancellationToken cancellationToken)
    {
        var preferences = Normalize(new NotificationPreferences(
            CurrentSchemaVersion,
            badgeMode,
            privacyMode,
            focusMode,
            quietHoursEnabled,
            quietHoursStart,
            quietHoursEnd,
            notifyPriorityPeople,
            notifyFollowUps,
            notifyCleanupSummaries,
            notifyTransactions,
            notifyNewslettersAndPromotions,
            notifyAccountHealth,
            notifySendAndDraftFailures,
            notifySecurityAlerts,
            notifyDailyBrief));

        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine,
            cancellationToken);
        return preferences;
    }

    public Task<NotificationPreferences> ResetAsync(CancellationToken cancellationToken)
    {
        var defaults = Defaults();
        return SaveAsync(
            defaults.BadgeMode,
            defaults.PrivacyMode,
            defaults.FocusMode,
            defaults.QuietHoursEnabled,
            defaults.QuietHoursStart,
            defaults.QuietHoursEnd,
            defaults.NotifyPriorityPeople,
            defaults.NotifyFollowUps,
            defaults.NotifyCleanupSummaries,
            defaults.NotifyTransactions,
            defaults.NotifyNewslettersAndPromotions,
            defaults.NotifyAccountHealth,
            defaults.NotifySendAndDraftFailures,
            defaults.NotifySecurityAlerts,
            defaults.NotifyDailyBrief,
            cancellationToken);
    }

    public static NotificationPreferences Defaults() =>
        new(
            CurrentSchemaVersion,
            DefaultBadgeMode,
            DefaultPrivacyMode,
            DefaultFocusMode,
            QuietHoursEnabled: false,
            DefaultQuietHoursStart,
            DefaultQuietHoursEnd,
            NotifyPriorityPeople: true,
            NotifyFollowUps: true,
            NotifyCleanupSummaries: true,
            NotifyTransactions: false,
            NotifyNewslettersAndPromotions: false,
            NotifyAccountHealth: true,
            NotifySendAndDraftFailures: true,
            NotifySecurityAlerts: true,
            NotifyDailyBrief: false);

    private static NotificationPreferences Normalize(NotificationPreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            BadgeMode = NormalizeBadgeMode(preferences.BadgeMode),
            PrivacyMode = NormalizePrivacyMode(preferences.PrivacyMode),
            FocusMode = NormalizeFocusMode(preferences.FocusMode),
            QuietHoursStart = NormalizeClockTime(preferences.QuietHoursStart, DefaultQuietHoursStart),
            QuietHoursEnd = NormalizeClockTime(preferences.QuietHoursEnd, DefaultQuietHoursEnd)
        };

    public static string NormalizeBadgeMode(string? mode) =>
        mode?.Trim() switch
        {
            "Priority unread" => "Priority unread",
            "All unread" => "All unread",
            "Needs response" => "Needs response",
            "Off" => "Off",
            _ => DefaultBadgeMode
        };

    public static string NormalizePrivacyMode(string? mode) =>
        mode?.Trim() switch
        {
            "Sender only" => "Sender only",
            "Sender and subject" => "Sender and subject",
            _ => DefaultPrivacyMode
        };

    public static string NormalizeFocusMode(string? mode) =>
        mode?.Trim() switch
        {
            "Deep Work" => "Deep Work",
            "After Hours" => "After Hours",
            _ => DefaultFocusMode
        };

    private static string NormalizeClockTime(string? value, string fallback)
    {
        if (TimeOnly.TryParse(value?.Trim(), out var time))
        {
            return time.ToString("HH:mm");
        }

        return fallback;
    }
}
