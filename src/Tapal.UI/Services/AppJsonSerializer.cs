using System.Runtime.CompilerServices;
using System.Text;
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

    private static readonly UTF8Encoding ConditionalDocumentUtf8 = new(false, true);

    // One generated canonical inner-wire algorithm. Product capture, original
    // JSON options and bounds remain the product's declared contract. This
    // performs no authentication, file, key or profile operation.
    internal static byte[] EncodeCapturedDocument<T>(T source, Func<T, T> capture,
        JsonSerializerOptions options, int maximumUtf8Bytes) where T : class
    {
        var captured = capture(source);
        var bytes = SerializeToUtf8Bytes(captured, options);
        if (bytes.Length > maximumUtf8Bytes)
        {
            Array.Clear(bytes);
            throw new InvalidDataException("The unfinished-work checkpoint exceeds its encoded bound. Keep the original input.");
        }
        return bytes; // The actual caller owns and clears returned plaintext.
    }

    internal static T DecodeCapturedDocument<T>(ReadOnlySpan<byte> authenticatedPlaintext,
        Func<T, T> capture, JsonSerializerOptions options, int maximumUtf8Bytes) where T : class
    {
        if (authenticatedPlaintext.IsEmpty || authenticatedPlaintext.Length > maximumUtf8Bytes)
            throw new InvalidDataException("The unfinished-work checkpoint has no supported bounded payload.");
        try { _ = ConditionalDocumentUtf8.GetCharCount(authenticatedPlaintext); }
        catch (DecoderFallbackException error)
        { throw new InvalidDataException("The unfinished-work checkpoint contains malformed UTF8. Preserve it unchanged.", error); }
        var value = Deserialize<T>(authenticatedPlaintext, options) ??
            throw new InvalidDataException("The unfinished-work checkpoint payload is missing. Preserve it unchanged.");
        var captured = capture(value);
        var canonical = EncodeCapturedDocument(captured, capture, options, maximumUtf8Bytes);
        try
        {
            if (!authenticatedPlaintext.SequenceEqual(canonical))
                throw new InvalidDataException("The unfinished-work checkpoint is not the exact supported format. Preserve it unchanged.");
        }
        finally { Array.Clear(canonical); }
        return captured;
    }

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
[JsonSerializable(typeof(HelperAccessPreferences))]
[JsonSerializable(typeof(CalendarReminderNotificationDocument))]
[JsonSerializable(typeof(CleaningAssistantRunDocument))]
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
[JsonSerializable(typeof(ConditionalPrivateJsonDocument))]
[JsonSerializable(typeof(ImportRunOutcomeDocument))]
[JsonSerializable(typeof(InboxModePreferenceDocument))]
[JsonSerializable(typeof(ImportRunMessageCounts))]
[JsonSerializable(typeof(JournalUnfinishedWorkPayload))]
[JsonSerializable(typeof(JournalUnfinishedWorkPayloadV2))]
[JsonSerializable(typeof(CalendarUnfinishedWorkPayload))]
[JsonSerializable(typeof(SettingsIdentityUnfinishedWorkPayload))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<SettingsSenderUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<UndoSendWindowUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<SettingsNotificationUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<MailReminderDefaultsUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<ReplyDeadlineUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<MailRulesEditorUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<ComposerTemplateMetadataUnfinishedInput>))]
[JsonSerializable(typeof(Innvt.Framework.Abstractions.Recovery.FormRecoveryPayload<AccountSetupUnfinishedInput>))]
[JsonSerializable(typeof(Tapal.Core.Domain.LocalImportSourcePolicy))]
[JsonSerializable(typeof(LocalIdentityProfile[]))]
[JsonSerializable(typeof(LabelCategoryDraftDocument))]
[JsonSerializable(typeof(LocalModelRegistryDocument))]
[JsonSerializable(typeof(LocalTaskDocument))]
[JsonSerializable(typeof(TaskUnfinishedWorkPayload))]
[JsonSerializable(typeof(MailReminderDocument))]
[JsonSerializable(typeof(MailReplyWatchPendingSent))]
[JsonSerializable(typeof(Tapal.Core.Domain.QueueCreationIdentity))]
[JsonSerializable(typeof(MailReminderPreferences))]
[JsonSerializable(typeof(UndoSendWindowPreferences))]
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
[JsonSerializable(typeof(ShellLayoutPreferences))]
[JsonSerializable(typeof(RightRailModulePreferenceDocument))]
[JsonSerializable(typeof(ExternalLinkPreferenceDocument))]
[JsonSerializable(typeof(LocalArchiveRemovalReservationDocument))]
[JsonSerializable(typeof(AccountConfigurationPayload))]
[JsonSerializable(typeof(AccountConfigurationDocument))]
[JsonSerializable(typeof(AccountConfigurationTerminalReceipt))]
[JsonSerializable(typeof(AccountConfigurationTerminalPrincipalSnapshot))]
[JsonSerializable(typeof(StoredImapSmtpAccount[]))]
[JsonSerializable(typeof(Tapal.Core.Domain.MailIdentityRecipientDefaults))]
[JsonSerializable(typeof(Tapal.Core.Contracts.MailSpecialFolderViewPolicy))]
internal sealed partial class AppJsonSerializerContext : JsonSerializerContext;
