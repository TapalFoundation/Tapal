using System.Text.Json;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record MailReminderPreferences(
    int SchemaVersion,
    int SnoozeDelayDays,
    int FollowUpDelayDays,
    string FollowUpNote);

public sealed class MailReminderPreferenceService
{
    public const int CurrentSchemaVersion = 1;
    public const int DefaultSnoozeDelayDays = 1;
    public const int DefaultFollowUpDelayDays = 2;
    public const string DefaultFollowUpNote = "Follow up if there is no reply.";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly EncryptedPrivateJsonFileStore privateStore;
    private readonly SemaphoreSlim mutationGate = new(1, 1);

    public MailReminderPreferenceService(IPlatformServices platformServices)
    {
        var path = Path.Combine(platformServices.Paths.ConfigDirectory, "mail-reminder-preferences.json");
        privateStore = new EncryptedPrivateJsonFileStore(
            platformServices,
            path,
            "tapal.mail-reminder-preferences.key.v1",
            "tapal.mail-reminder-preferences.v1");
    }

    public async Task<MailReminderPreferences> LoadAsync(CancellationToken cancellationToken)
    {
        var preferences = await privateStore.LoadAsync<MailReminderPreferences>(
            AppJsonSerializer.TypeInfo<MailReminderPreferences>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion,
            cancellationToken);
        return preferences is null ? Defaults() : Normalize(preferences);
    }

    public async Task<MailReminderPreferences> SaveAsync(
        int snoozeDelayDays,
        int followUpDelayDays,
        string followUpNote,
        CancellationToken cancellationToken)
    {
        await mutationGate.WaitAsync(cancellationToken);
        try
        {
            var preferences = Normalize(new MailReminderPreferences(
                CurrentSchemaVersion,
                snoozeDelayDays,
                followUpDelayDays,
                followUpNote));
            _ = await privateStore.LoadAsync<MailReminderPreferences>(
                AppJsonSerializer.TypeInfo<MailReminderPreferences>(JsonOptions),
                candidate => candidate.SchemaVersion == CurrentSchemaVersion,
                cancellationToken);
            await privateStore.SaveAsync(
                preferences,
                AppJsonSerializer.TypeInfo<MailReminderPreferences>(JsonOptions),
                cancellationToken);
            return preferences;
        }
        finally
        {
            mutationGate.Release();
        }
    }

    public Task<MailReminderPreferences> ResetAsync(CancellationToken cancellationToken) =>
        SaveAsync(DefaultSnoozeDelayDays, DefaultFollowUpDelayDays, DefaultFollowUpNote, cancellationToken);

    public static MailReminderPreferences Defaults() =>
        new(CurrentSchemaVersion, DefaultSnoozeDelayDays, DefaultFollowUpDelayDays, DefaultFollowUpNote);

    private static MailReminderPreferences Normalize(MailReminderPreferences preferences) =>
        preferences with
        {
            SchemaVersion = CurrentSchemaVersion,
            SnoozeDelayDays = Math.Clamp(preferences.SnoozeDelayDays, 1, 365),
            FollowUpDelayDays = Math.Clamp(preferences.FollowUpDelayDays, 1, 365),
            FollowUpNote = string.IsNullOrWhiteSpace(preferences.FollowUpNote)
                ? DefaultFollowUpNote
                : preferences.FollowUpNote.Trim()
        };
}
