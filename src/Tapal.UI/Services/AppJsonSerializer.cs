using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Tapal.Providers.ImapSmtp.Configuration;

namespace Tapal.App.Services;

internal static class AppJsonSerializer
{
    private static readonly ConditionalWeakTable<JsonSerializerOptions, AppJsonSerializerContext> Contexts = new();

    public static string Serialize<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(value, TypeInfo<T>(options));

    public static byte[] SerializeToUtf8Bytes<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.SerializeToUtf8Bytes(value, TypeInfo<T>(options));

    public static T? Deserialize<T>(string json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize(json, TypeInfo<T>(options));

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize(utf8Json, TypeInfo<T>(options));

    internal static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var context = Contexts.GetValue(
            options,
            static source => new AppJsonSerializerContext(new JsonSerializerOptions(source)));
        return context.GetTypeInfo(typeof(T)) as JsonTypeInfo<T> ??
            throw new InvalidOperationException($"No generated JSON contract exists for {typeof(T)}.");
    }
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(AccountHealthNotificationStateDocument))]
[JsonSerializable(typeof(AccountSettingsBackupDocument))]
[JsonSerializable(typeof(AppearancePreferences))]
[JsonSerializable(typeof(CalendarReminderNotificationDocument))]
[JsonSerializable(typeof(CleaningAssistantRunDocument))]
[JsonSerializable(typeof(CleaningOperationBatchDocument))]
[JsonSerializable(typeof(CleaningPreferenceDocument))]
[JsonSerializable(typeof(CleaningUnsubscribeHistoryDocument))]
[JsonSerializable(typeof(CleanupOutcomeNotificationStateDocument))]
[JsonSerializable(typeof(ComposerRecoverySnapshot))]
[JsonSerializable(typeof(ComposerTemplateDocument))]
[JsonSerializable(typeof(ContactMergeResolutionDocument))]
[JsonSerializable(typeof(ContactProviderPhotoCacheMetadata))]
[JsonSerializable(typeof(DailyBriefNotificationStateDocument))]
[JsonSerializable(typeof(DailyBriefPreferenceDocument))]
[JsonSerializable(typeof(DiagnosticsBundleDocument))]
[JsonSerializable(typeof(EncryptedComposerRecoveryDocument))]
[JsonSerializable(typeof(EncryptedLocalTaskDocument))]
[JsonSerializable(typeof(EncryptedPrivateJsonDocument))]
[JsonSerializable(typeof(ImportRunOutcomeDocument))]
[JsonSerializable(typeof(LocalIdentityProfile[]))]
[JsonSerializable(typeof(LocalModelRegistryDocument))]
[JsonSerializable(typeof(LocalTaskDocument))]
[JsonSerializable(typeof(MailReminderDocument))]
[JsonSerializable(typeof(MailReminderPreferences))]
[JsonSerializable(typeof(MailRuleDocument))]
[JsonSerializable(typeof(MailViewingPreferences))]
[JsonSerializable(typeof(NotificationPreferences))]
[JsonSerializable(typeof(NotificationReceiptDocument))]
[JsonSerializable(typeof(PersistedOnboardingState))]
[JsonSerializable(typeof(PriorityPersonNotificationStateDocument))]
[JsonSerializable(typeof(SavedSearchDocument))]
[JsonSerializable(typeof(SecurityAttentionNotificationStateDocument))]
[JsonSerializable(typeof(SenderPreferenceDocument))]
[JsonSerializable(typeof(SendDraftAttentionNotificationStateDocument))]
[JsonSerializable(typeof(StoredImapSmtpAccount[]))]
internal sealed partial class AppJsonSerializerContext : JsonSerializerContext;
