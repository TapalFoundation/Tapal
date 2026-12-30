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

    public static PreferenceContract<MailReminderPreferences> Contract { get; } =
        new(
            "mail-reminder-defaults",
            Defaults(),
            PreferenceScope.Device,
            PreferenceCommitMode.ExplicitApply,
            PreferencePersistenceKind.EncryptedLocal,
            PreferenceSynchronization.LocalOnly,
            PreferenceTransferPolicy.NotAvailable,
            PreferenceAuditPolicy.ContentFree,
            PreferencePlatformAvailability.AllDeclaredHosts,
            PreferenceLifecycleCapability.CurrentValue |
            PreferenceLifecycleCapability.Apply |
            PreferenceLifecycleCapability.Reset |
            PreferenceLifecycleCapability.Restart |
            PreferenceLifecycleCapability.Audit |
            PreferenceLifecycleCapability.RedactedSupport,
            "Reminder defaults reset");

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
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
            "tapal.mail-reminder-preferences.v1",
            actualProfileOwner: this);
    }

    public Task<MailReminderPreferences> LoadAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken);

    internal Task<MailReminderPreferences> LoadAsync(CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => LoadAsyncProfileDocumentCore1(cancellationToken), cancellationToken, originalSettlement);

    private async Task<MailReminderPreferences> LoadAsyncProfileDocumentCore1(CancellationToken cancellationToken)
    {
        var preferences = await privateStore.LoadAsync<MailReminderPreferences>(
            AppJsonSerializer.TypeInfo<MailReminderPreferences>(JsonOptions),
            candidate => candidate.SchemaVersion == CurrentSchemaVersion,
            cancellationToken);
        return preferences is null ? Defaults() : Normalize(preferences);
    }

    public Task<MailReminderPreferences> SaveAsync(
        int snoozeDelayDays,
        int followUpDelayDays,
        string followUpNote,
        CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => SaveAsyncProfileDocumentCore2(snoozeDelayDays, followUpDelayDays, followUpNote, cancellationToken), cancellationToken);

    internal Task<MailReminderPreferences> SaveAsync(int snoozeDelayDays, int followUpDelayDays,
        string followUpNote, CancellationToken cancellationToken,
        ProfileDocumentMutationOwnership.MutationSettlement originalSettlement) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => SaveAsyncProfileDocumentCore2(snoozeDelayDays, followUpDelayDays, followUpNote, cancellationToken),
            cancellationToken, originalSettlement);

    private async Task<MailReminderPreferences> SaveAsyncProfileDocumentCore2(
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

    public Task<MailReminderPreferences> ResetAsync(CancellationToken cancellationToken)
        => ProfileDocumentMutationOwnership.RunAsync(this, () => ResetAsyncProfileDocumentCore3(cancellationToken), cancellationToken);

    internal sealed class OriginalResetObservation
    {
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement Outer = new();
        internal readonly ProfileDocumentMutationOwnership.MutationSettlement NestedSave = new();
        internal bool NestedSaveInvocationEntered, NestedReturnObserved;
        internal Task<MailReminderPreferences>? ActualNestedSaveTask;
        internal MailReminderPreferences? ActualNestedReturn;
        internal Exception? NestedBodyFailure;
        internal bool ManagedWriterRetirementConfirmed => Outer.ManagedWriterRetirementConfirmed &&
            NestedSave.ManagedWriterRetirementConfirmed && ActualNestedSaveTask is { IsCompleted: true };
    }

    internal Task<MailReminderPreferences> ResetAsync(CancellationToken cancellationToken,
        OriginalResetObservation originalObservation) =>
        ProfileDocumentMutationOwnership.RunOptionalObservedAsync(this,
            () => ResetAsyncProfileDocumentCore3(cancellationToken, originalObservation),
            cancellationToken, originalObservation.Outer);

    private Task<MailReminderPreferences> ResetAsyncProfileDocumentCore3(CancellationToken cancellationToken,
        OriginalResetObservation? originalObservation = null) => originalObservation is null
            ? SaveAsync(DefaultSnoozeDelayDays, DefaultFollowUpDelayDays, DefaultFollowUpNote, cancellationToken)
            : RunObservedNestedSaveAsync(originalObservation, cancellationToken);

    private async Task<MailReminderPreferences> RunObservedNestedSaveAsync(
        OriginalResetObservation originalObservation, CancellationToken cancellationToken)
    {
        originalObservation.NestedSaveInvocationEntered = true;
        try
        {
            var actual = SaveAsync(DefaultSnoozeDelayDays, DefaultFollowUpDelayDays,
                DefaultFollowUpNote, cancellationToken, originalObservation.NestedSave);
            originalObservation.ActualNestedSaveTask = actual;
            var returned = await actual;
            originalObservation.ActualNestedReturn = returned;
            originalObservation.NestedReturnObserved = true;
            return returned;
        }
        catch (Exception error)
        {
            originalObservation.NestedBodyFailure ??= error;
            throw;
        }
    }

    public static MailReminderPreferences Defaults() =>
        new(CurrentSchemaVersion, DefaultSnoozeDelayDays, DefaultFollowUpDelayDays, DefaultFollowUpNote);

    internal static MailReminderPreferences CaptureReturnedPreferences(MailReminderPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (preferences.SchemaVersion != CurrentSchemaVersion || Normalize(preferences) != preferences)
            throw new InvalidDataException("The original returned reminder preferences have an unsupported normalized shape.");
        return preferences with { };
    }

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
