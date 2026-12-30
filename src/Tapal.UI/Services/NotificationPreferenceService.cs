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
    bool NotifyDailyBrief = false,
    NotificationSoundSelection? Sound = null);

public sealed class NotificationPreferenceService
{
    public const int CurrentSchemaVersion = 5;
    public const string DefaultBadgeMode = "Needs Attention";
    public const string DefaultPrivacyMode = "Private";
    public const string DefaultFocusMode = "Normal";
    public const string DefaultQuietHoursStart = "18:00";
    public const string DefaultQuietHoursEnd = "08:00";

    public static PreferenceContract<NotificationPreferences> Contract { get; } =
        new(
            "notifications",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.PreviewThenApply,
            PreferencePersistenceKind.OwnerOnlyLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Preview |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Cancel |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Notification settings reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    private static readonly PreferenceStateFileReader.RequiredField[] RequiredFields =
    [
        new("badgeMode", JsonValueKind.String, 1),
        new("privacyMode", JsonValueKind.String, 1),
        new("focusMode", JsonValueKind.String, 1),
        new("quietHoursEnabled", JsonValueKind.True, 1),
        new("quietHoursStart", JsonValueKind.String, 1),
        new("quietHoursEnd", JsonValueKind.String, 1),
        new("notifyPriorityPeople", JsonValueKind.True, 1),
        new("notifyFollowUps", JsonValueKind.True, 1),
        new("notifyCleanupSummaries", JsonValueKind.True, 1),
        new("notifyTransactions", JsonValueKind.True, 1),
        new("notifyNewslettersAndPromotions", JsonValueKind.True, 1),
        new("notifyAccountHealth", JsonValueKind.True, 2),
        new("notifySendAndDraftFailures", JsonValueKind.True, 3),
        new("notifySecurityAlerts", JsonValueKind.True, 4),
        new("notifyDailyBrief", JsonValueKind.True, 4),
        new("sound", JsonValueKind.Object, 5)
    ];

    private readonly string path;
    private readonly SemaphoreSlim mutationGate = new(1, 1);
    private long notificationPolicyEpoch;
    private int notificationPolicyWriteInFlight;
    // Same-owner managed admission observations only. Native OS delivery may
    // complete after the managed request has entered the platform service.
    internal long NotificationPolicyEpoch => Interlocked.Read(ref notificationPolicyEpoch);
    internal int NotificationPolicyWriteInFlight => Volatile.Read(ref notificationPolicyWriteInFlight);

    public NotificationPreferenceService(IPlatformServices platformServices)
    {
        path = Path.Combine(platformServices.Paths.ConfigDirectory, "notification-preferences.json");
    }

    public Task<NotificationPreferences> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    private async Task<NotificationPreferences> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken) =>
        (await LoadWithStatusAsync(cancellationToken)).Preferences;

    internal Task<(NotificationPreferences Preferences, bool Recovered)> LoadWithStatusAsync(
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadWithStatusAsyncProfileDocumentCore2(cancellationToken), cancellationToken);

    internal Task<(NotificationPreferences Preferences, bool Recovered)> LoadWithStatusAsync(
        CancellationToken cancellationToken, ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => settlement is null ? LoadWithStatusAsync(cancellationToken)
            : ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
                () => LoadWithStatusAsyncProfileDocumentCore2(cancellationToken), cancellationToken, settlement);

    private async Task<(NotificationPreferences Preferences, bool Recovered)> LoadWithStatusAsyncProfileDocumentCore2(
        CancellationToken cancellationToken)
    {
        string? text;
        try
        {
            text = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
        }
        catch (InvalidDataException)
        {
            return (UnavailableDefaults(), true);
        }

        if (text is null) return (Defaults(), false);

        try
        {
            PreferenceStateFileReader.ValidateDocument(text, CurrentSchemaVersion, RequiredFields);
            var preferences = AppJsonSerializer.Deserialize<NotificationPreferences>(text, JsonOptions);
            var loaded = preferences?.SchemaVersion switch
            {
                CurrentSchemaVersion => Normalize(preferences),
                4 => Normalize(preferences with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    Sound = NotificationSoundSelection.System
                }),
                3 => Normalize(preferences with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    NotifySecurityAlerts = true,
                    NotifyDailyBrief = false,
                    Sound = NotificationSoundSelection.System
                }),
                2 => Normalize(preferences with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    NotifySendAndDraftFailures = true,
                    NotifySecurityAlerts = true,
                    NotifyDailyBrief = false,
                    Sound = NotificationSoundSelection.System
                }),
                1 => Normalize(preferences with
                {
                    SchemaVersion = CurrentSchemaVersion,
                    NotifyAccountHealth = true,
                    NotifySendAndDraftFailures = true,
                    NotifySecurityAlerts = true,
                    NotifyDailyBrief = false,
                    Sound = NotificationSoundSelection.System
                }),
                _ => throw new JsonException("Notification preferences are incomplete.")
            };
            return (loaded, false);
        }
        catch (JsonException)
        {
            // Do not turn a damaged notification policy into enabled alerts.
            // Recovery is in memory; the original bytes remain for review.
            return (UnavailableDefaults(), true);
        }
    }

    private static NotificationPreferences UnavailableDefaults() => Defaults() with
    {
        NotifyPriorityPeople = false,
        NotifyFollowUps = false,
        NotifyCleanupSummaries = false,
        NotifyTransactions = false,
        NotifyNewslettersAndPromotions = false,
        NotifyAccountHealth = false,
        NotifySendAndDraftFailures = false,
        NotifySecurityAlerts = false,
        NotifyDailyBrief = false
    };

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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore3(badgeMode, privacyMode, focusMode, quietHoursEnabled, quietHoursStart, quietHoursEnd, notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries, notifyTransactions, notifyNewslettersAndPromotions, cancellationToken), cancellationToken);

    private Task<NotificationPreferences> SaveAsyncProfileDocumentCore3(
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore4(badgeMode, privacyMode, focusMode, quietHoursEnabled, quietHoursStart, quietHoursEnd, notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries, notifyTransactions, notifyNewslettersAndPromotions, notifyAccountHealth, cancellationToken), cancellationToken);

    private Task<NotificationPreferences> SaveAsyncProfileDocumentCore4(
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
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore5(badgeMode, privacyMode, focusMode, quietHoursEnabled, quietHoursStart, quietHoursEnd, notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries, notifyTransactions, notifyNewslettersAndPromotions, notifyAccountHealth, notifySendAndDraftFailures, cancellationToken), cancellationToken);

    private Task<NotificationPreferences> SaveAsyncProfileDocumentCore5(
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
        bool notifySecurityAlerts,
        bool notifyDailyBrief,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore6(badgeMode, privacyMode, focusMode, quietHoursEnabled, quietHoursStart, quietHoursEnd, notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries, notifyTransactions, notifyNewslettersAndPromotions, notifyAccountHealth, notifySendAndDraftFailures, notifySecurityAlerts, notifyDailyBrief, cancellationToken), cancellationToken);

    private async Task<NotificationPreferences> SaveAsyncProfileDocumentCore6(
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
        // Older callers did not carry a sound parameter. Read and write under
        // one mutation admission so a concurrent explicit save cannot be
        // overwritten with a sound value observed before that newer save.
        Interlocked.Increment(ref notificationPolicyWriteInFlight);
        try
        {
            await mutationGate.WaitAsync(cancellationToken);
            try
            {
                await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                    path, cancellationToken);
                var (existing, _) = await LoadWithStatusAsync(cancellationToken);
                var preferences = CreatePreferences(
                    badgeMode, privacyMode, focusMode, quietHoursEnabled,
                    quietHoursStart, quietHoursEnd, notifyPriorityPeople,
                    notifyFollowUps, notifyCleanupSummaries, notifyTransactions,
                    notifyNewslettersAndPromotions, notifyAccountHealth,
                    notifySendAndDraftFailures, notifySecurityAlerts, notifyDailyBrief,
                    existing.Sound ?? Defaults().Sound!);
                await WriteWithinMutationGateAsync(preferences, allowExplicitReset: false,
                    cancellationToken);
                return preferences;
            }
            finally
            {
                mutationGate.Release();
            }
        }
        finally
        {
            Interlocked.Increment(ref notificationPolicyEpoch);
            Interlocked.Decrement(ref notificationPolicyWriteInFlight);
        }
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
        bool notifyAccountHealth,
        bool notifySendAndDraftFailures,
        bool notifySecurityAlerts,
        bool notifyDailyBrief,
        NotificationSoundSelection sound,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore7(badgeMode, privacyMode, focusMode, quietHoursEnabled, quietHoursStart, quietHoursEnd, notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries, notifyTransactions, notifyNewslettersAndPromotions, notifyAccountHealth, notifySendAndDraftFailures, notifySecurityAlerts, notifyDailyBrief, sound, cancellationToken), cancellationToken);

    private async Task<NotificationPreferences> SaveAsyncProfileDocumentCore7(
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
        NotificationSoundSelection sound,
        CancellationToken cancellationToken)
    {
        var preferences = CreatePreferences(
            badgeMode, privacyMode, focusMode, quietHoursEnabled,
            quietHoursStart, quietHoursEnd, notifyPriorityPeople,
            notifyFollowUps, notifyCleanupSummaries, notifyTransactions,
            notifyNewslettersAndPromotions, notifyAccountHealth,
            notifySendAndDraftFailures, notifySecurityAlerts, notifyDailyBrief,
            sound);

        await WriteAsync(preferences, allowExplicitReset: false, cancellationToken);
        return preferences;
    }

    // The editor captures one immutable policy before its first await. Only the
    // normalized, durably written value is returned as the applied receipt.
    public Task<NotificationPreferences> SaveAsync(
        NotificationPreferences draft, CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore8(draft, cancellationToken), cancellationToken);

    internal Task<NotificationPreferences> SaveAsync(NotificationPreferences draft, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => settlement is null ? SaveAsync(draft, cancellationToken)
            : ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
                () => SaveAsyncProfileDocumentCore8(draft, cancellationToken), cancellationToken, settlement);

    private async Task<NotificationPreferences> SaveAsyncProfileDocumentCore8(
        NotificationPreferences draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var preferences = CreatePreferences(
            draft.BadgeMode, draft.PrivacyMode, draft.FocusMode,
            draft.QuietHoursEnabled, draft.QuietHoursStart, draft.QuietHoursEnd,
            draft.NotifyPriorityPeople, draft.NotifyFollowUps,
            draft.NotifyCleanupSummaries, draft.NotifyTransactions,
            draft.NotifyNewslettersAndPromotions, draft.NotifyAccountHealth,
            draft.NotifySendAndDraftFailures, draft.NotifySecurityAlerts,
            draft.NotifyDailyBrief, NormalizeSound(draft.Sound));
        await WriteAsync(preferences, allowExplicitReset: false, cancellationToken);
        return preferences;
    }

    public Task<NotificationPreferences> ResetAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore9(cancellationToken), cancellationToken);

    internal Task<NotificationPreferences> ResetAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement? settlement)
        => settlement is null ? ResetAsync(cancellationToken)
            : ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
                () => ResetAsyncProfileDocumentCore9(cancellationToken), cancellationToken, settlement);

    private async Task<NotificationPreferences> ResetAsyncProfileDocumentCore9(CancellationToken cancellationToken)
    {
        var defaults = Defaults();
        await WriteAsync(defaults, allowExplicitReset: true, cancellationToken);
        return defaults;
    }

    private static NotificationPreferences CreatePreferences(
        string badgeMode, string privacyMode, string focusMode,
        bool quietHoursEnabled, string quietHoursStart, string quietHoursEnd,
        bool notifyPriorityPeople, bool notifyFollowUps, bool notifyCleanupSummaries,
        bool notifyTransactions, bool notifyNewslettersAndPromotions,
        bool notifyAccountHealth, bool notifySendAndDraftFailures,
        bool notifySecurityAlerts, bool notifyDailyBrief, NotificationSoundSelection sound) =>
        Normalize(new NotificationPreferences(
            CurrentSchemaVersion, badgeMode, privacyMode, focusMode,
            quietHoursEnabled, quietHoursStart, quietHoursEnd,
            notifyPriorityPeople, notifyFollowUps, notifyCleanupSummaries,
            notifyTransactions, notifyNewslettersAndPromotions,
            notifyAccountHealth, notifySendAndDraftFailures,
            notifySecurityAlerts, notifyDailyBrief, sound));

    private async Task WriteAsync(
        NotificationPreferences preferences,
        bool allowExplicitReset,
        CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref notificationPolicyWriteInFlight);
        try
        {
            await mutationGate.WaitAsync(cancellationToken);
            try
            {
                await using var processLock = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                    path, cancellationToken);
                await WriteWithinMutationGateAsync(preferences, allowExplicitReset,
                    cancellationToken);
            }
            finally
            {
                mutationGate.Release();
            }
        }
        finally
        {
            Interlocked.Increment(ref notificationPolicyEpoch);
            Interlocked.Decrement(ref notificationPolicyWriteInFlight);
        }
    }

    private async Task WriteWithinMutationGateAsync(
        NotificationPreferences preferences,
        bool allowExplicitReset,
        CancellationToken cancellationToken)
    {
        if (!allowExplicitReset)
        {
            var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
            if (existing is not null)
            {
                try
                {
                    PreferenceStateFileReader.ValidateDocument(existing, CurrentSchemaVersion, RequiredFields);
                    var existingPreferences = AppJsonSerializer.Deserialize<NotificationPreferences>(
                        existing, JsonOptions) ??
                        throw new JsonException("Notification preferences are incomplete.");
                    if (existingPreferences.SchemaVersion == CurrentSchemaVersion)
                        _ = Normalize(existingPreferences);
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("The existing notification preferences were left unchanged; use Reset to replace them.", exception);
                }
            }
        }
        else if (await NeedsDamagedStateBackupAsync(cancellationToken))
        {
            await OwnerOnlyFileWriter.BackupDamagedFileBeforeResetAsync(path, cancellationToken);
        }

        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(
            path,
            AppJsonSerializer.Serialize(preferences, JsonOptions) + Environment.NewLine,
            cancellationToken);
    }

    private async Task<bool> NeedsDamagedStateBackupAsync(CancellationToken cancellationToken)
    {
        try
        {
            var existing = await PreferenceStateFileReader.ReadExistingTextAsync(path, cancellationToken);
            if (existing is null)
            {
                return false;
            }

            PreferenceStateFileReader.ValidateDocument(existing, CurrentSchemaVersion, RequiredFields);
            var existingPreferences = AppJsonSerializer.Deserialize<NotificationPreferences>(existing, JsonOptions)
                ?? throw new JsonException("Notification preferences are incomplete.");
            if (existingPreferences.SchemaVersion == CurrentSchemaVersion)
            {
                _ = Normalize(existingPreferences);
            }

            return false;
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException)
        {
            return true;
        }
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
            NotifyDailyBrief: false,
            // Apple can use the bundled original quiet tone for a new local
            // profile. Android's existing channel remains user/OS-owned, and
            // unsupported desktop hosts cannot promise a native sound.
            Sound: OperatingSystem.IsIOS() || OperatingSystem.IsMacOS()
                ? NotificationSoundSelection.TapalSoft
                : NotificationSoundSelection.System);

    private static NotificationPreferences Normalize(NotificationPreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            BadgeMode = NormalizeBadgeMode(preferences.BadgeMode),
            PrivacyMode = NormalizePrivacyMode(preferences.PrivacyMode),
            FocusMode = NormalizeFocusMode(preferences.FocusMode),
            Sound = NormalizeSound(preferences.Sound),
            QuietHoursStart = NormalizeClockTime(preferences.QuietHoursStart, DefaultQuietHoursStart),
            QuietHoursEnd = NormalizeClockTime(preferences.QuietHoursEnd, DefaultQuietHoursEnd)
        };

    public static NotificationSoundSelection EffectiveSound(
        NotificationPreferences preferences,
        StoredImapSmtpAccount? account = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        // Native adapters reject selections they cannot honor. Never turn a
        // restored Silent or imported choice into an audible system alert.
        var sound = account?.SoundOverride ?? preferences.Sound ?? NotificationSoundSelection.System;
        return sound.IsValid ? sound : NotificationSoundSelection.Silent;
    }

    public static NotificationSoundSelection NormalizeSound(NotificationSoundSelection? sound)
    {
        if (sound is null || !sound.IsValid)
            throw new JsonException("Notification sound selection is incomplete.");
        return sound;
    }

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
