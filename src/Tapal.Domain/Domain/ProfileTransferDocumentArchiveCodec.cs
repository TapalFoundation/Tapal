using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Tapal.Core.Contracts;

namespace Tapal.Core.Domain;

// Closed portable data only. A real caller must retain the full projection in
// its output loan and its separate capture barrier in the genuine source loan
// BEFORE factories. Neither a DTO nor this memory owner issues source authority.
public sealed class ProfileTransferDocumentProjection : IAsyncDisposable
{
    private readonly ProfileTransferQueuedProjection memory;
    private object? known;
    internal ProfileTransferQueuedProjection Memory => memory;
    public ProfileTransferDocumentProjection(Action<Exception> sourceBody,
        Action<Exception> sourceTemporaryRetirement, Action<Exception> outputRetirement)
    {
        // Source-derived peak: normalized UTF8 <=256MiB plus strict text chars
        // <=512MiB. Transcode chars retire before parser. Only at most four
        // overlapping destinations are used; this is no global export grant.
        memory = ProfileTransferQueuedProjection.ForComposer(sourceBody,
            sourceTemporaryRetirement, outputRetirement);
    }
    public IAsyncDisposable CaptureTemporaryRetirement => memory.CaptureTemporaryRetirement;
    public T RunCapture<T>(Func<T> producer) => memory.RunCapture(() =>
    { var actual = producer(); known = actual; return actual; });
    public T RunOutput<T>(Func<T> producer) => memory.Run(producer);
    public Task ConsumeAsync(Func<Task> actualConsumer) => memory.ConsumeAsync(actualConsumer);
    internal void RetainKnown(object value) { known = value; }
    public char[] AllocateCharacters(int length) => memory.AllocateCharacters(length);
    public byte[] AllocateTemporaryBytes(int length) => memory.AllocateTemporaryBytes(length);
    public void RetireTemporary(Array exactBuffer) => memory.RetireTemporary(exactBuffer);
    public void RememberActualProducedData(object actualData) => memory.Run(() =>
    { ArgumentNullException.ThrowIfNull(actualData); known = actualData; return actualData; });
    public void RecordBodyFailure(Exception error) => memory.RecordBodyFailure(error);
    public async ValueTask DisposeAsync()
    {
        await memory.DisposeAsync().ConfigureAwait(false);
        known = null; // Only after actual consumer/producer and cached physical retirement.
    }
}

public static partial class ProfileTransferDocumentArchiveCodec
{
    // Definition counts belong to the closed capture-version negotiation.
    // Older framing never gains a new contributor by extending this roster.
    public const int LegacyFixedDocumentDefinitionCount = 38;
    public const int JournalFixedDocumentDefinitionCount = 39;
    public const int TaskCalendarFixedDocumentDefinitionCount = 41;
    public const int SettingsIdentityFixedDocumentDefinitionCount = 42;
    public const int SettingsSenderFixedDocumentDefinitionCount = 43;
    public const int UndoSendWindowFixedDocumentDefinitionCount = 44;
    public const int SettingsNotificationFixedDocumentDefinitionCount = 45;
    public const int MailReminderDefaultsFixedDocumentDefinitionCount = 46;
    public const int MailRulesEditorFixedDocumentDefinitionCount = 47;
    public const int ComposerTemplateMetadataFixedDocumentDefinitionCount = 48;
    public const int AccountSetupFixedDocumentDefinitionCount = 49;
    public const int ReplyDeadlineFixedDocumentDefinitionCount = 50;
    public const int ComposerPreservedInputFixedDocumentDefinitionCount = 51;
    public const int ComposerPreservedInputDocumentOrdinal = 50;
    public const int MaximumSourceBytes = 256 * 1024 * 1024;
    public const int MaximumTokens = 10_000_000;
    public const int MaximumDepth = 64;
    public const int MaximumFacts = 128;
    public const long MaximumWholeSourceBytes = 1024L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private enum ActionKind
    { ClosedModeledInertValue, StructuralExclusion, ScopedHistoricalRelation, DiagnosticPresence,
      UnresolvedHistoryLookup, UnresolvedAssetReference, PortableAssetLeaf,
      HistoricalRequestedPreference, HistoricalContentIdentifierDigest }
    private sealed record Field(string Name, string Type, ActionKind Action, string Category, bool Required);
    private sealed record Model(string Name, bool IsEnum, Field[] Fields);
    public sealed record Definition(int Ordinal, string Name, string RootType, int FirstSchema,
        int LastSchema, IReadOnlyList<string> RequiredMembers, bool AllowsLegacyArray, bool AuthorizationOnly);
    private static readonly Definition[] definitions =
    [
        new(0,"account-removal-archive-reservations.json","LocalArchiveRemovalReservationDocument",1,1,["reservations"],false,false),
        new(1,"mail-accounts.json","AccountConfigurationDocument",2,2,["documentRevision","accounts","terminalRemovalReceipts"],true,false),
        new(2,"account-health-notifications.json","AccountHealthNotificationStateDocument",1,1,["states"],false,false),
        new(3,"appearance-preferences.json","AppearancePreferences",1,3,["themeMode","density"],false,false),
        new(4,"calendar-reminder-notifications.json","CalendarReminderNotificationDocument",1,2,["deliveries"],false,false),
        new(5,"cleaning-assistant-runs.json","CleaningAssistantRunDocument",1,1,["runs"],false,false),
        new(6,"cleaning-operation-batch-intents.json","CleaningOperationBatchActiveIntentDocument",1,MailSubscriptionCurrentActionsFormat.IntentSchema,["intents"],false,false),
        new(7,"cleaning-operation-batches.json","CleaningOperationBatchDocument",1,MailSubscriptionCurrentActionsFormat.HistorySchema,["batches"],false,false),
        new(8,"cleaning-preferences.json","CleaningPreferenceDocument",1,2,["preferences"],false,false),
        new(9,"cleaning-unsubscribe-history.json","CleaningUnsubscribeHistoryDocument",1,1,["items"],false,false),
        new(10,"cleanup-outcome-notifications.json","CleanupOutcomeNotificationStateDocument",1,1,["isInitialized","states"],false,false),
        new(11,"composer-recovery.json","ComposerRecoverySnapshot",1,ComposerPreservedInputContract.RecipientDefaultsSnapshotSchemaVersion,["updatedAtUtc","from","to","cc","bcc","subject","body","attachments"],false,false),
        new(12,"composer-templates.json","ComposerTemplateDocument",1,1,["templates"],false,false),
        new(13,"contact-merge-resolutions.json","ContactMergeResolutionDocument",1,3,["resolutions"],false,false),
        new(14,"daily-brief-notifications.json","DailyBriefNotificationStateDocument",1,1,["isInitialized","states"],false,false),
        new(15,"daily-brief-preferences.json","DailyBriefPreferenceDocument",1,1,["senderCorrections"],false,false),
        new(16,"helper-access-preferences.json","HelperAccessPreferences",1,1,["allowHelpers"],false,true),
        new(17,"import-run-outcomes.json","ImportRunOutcomeDocument",1,1,["runs"],false,false),
        new(18,"inbox-mode-preferences.json","InboxModePreferenceDocument",1,1,["allAccounts","accountModes"],false,false),
        new(19,"tapal-label-category-drafts.json","LabelCategoryDraftDocument",1,1,["drafts"],false,false),
        new(20,"local-identities.json","LocalIdentityProfile[]",0,0,[],true,false),
        new(21,"local-models.json","LocalModelRegistryDocument",1,2,[],false,false),
        new(22,"local-tasks.json","LocalTaskDocument",1,6,["tasks"],false,false),
        new(23,"mail-reminder-preferences.json","MailReminderPreferences",1,1,["snoozeDelayDays","followUpDelayDays","followUpNote"],false,false),
        new(24,"mail-reminders.json","MailReminderDocument",1,9,["reminders"],false,false),
        new(25,"tapal-mail-rules.json","MailRuleDocument",1,7,["exportedAtUtc","rules"],false,false),
        new(26,"mail-viewing-preferences.json","MailViewingPreferences",1,7,["groupConversations"],false,false),
        new(27,"notification-preferences.json","NotificationPreferences",1,5,["badgeMode","privacyMode","focusMode","quietHoursEnabled","quietHoursStart","quietHoursEnd"],false,false),
        new(28,"notification-receipts.json","NotificationReceiptDocument",1,1,["receipts"],false,false),
        new(29,"onboarding-state.json","PersistedOnboardingState",1,2,["state","completedStepIds","skippedStepIds","updatedAt"],false,false),
        new(30,"priority-person-notifications.json","PriorityPersonNotificationStateDocument",1,1,["isInitialized","baselineCutoffUtc","states"],false,false),
        new(31,"right-rail-module-preferences.json","RightRailModulePreferenceDocument",1,1,["moduleOrder","hiddenModuleIds","startupMode"],false,false),
        new(32,"tapal-saved-searches.json","SavedSearchDocument",1,8,["exportedAtUtc","searches"],false,false),
        new(33,"security-attention-notifications.json","SecurityAttentionNotificationStateDocument",1,1,["isInitialized","baselineCutoffUtc","states"],false,false),
        new(34,"send-draft-attention-notifications.json","SendDraftAttentionNotificationStateDocument",1,1,["states"],false,false),
        new(35,"sender-preferences.json","SenderPreferenceDocument",1,3,["preferences","vacationReply"],false,false),
        new(36,"shell-layout-preferences.json","ShellLayoutPreferences",1,1,["isAccountRailVisible","isConversationListVisible","isContentWorkspaceVisible","isContextRailVisible","isStatusBarVisible","accountRailWidth","conversationListWidth","contextRailWidth"],false,false),
        new(37,"undo-send-window-preferences.json","UndoSendWindowPreferences",1,1,["seconds"],false,false),
        new(38,"journal-unfinished-work.json","JournalUnfinishedWorkDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(39,"task-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(40,"calendar-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(41,"settings-identity-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(42,"settings-sender-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(43,"undo-send-window-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(44,"settings-notification-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(45,"mail-reminder-defaults-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(46,"mail-rules-editor-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(47,"composer-template-metadata-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(48,"account-setup-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(49,"reply-deadline-unfinished-work.json","ConditionalPrivateJsonDocument",1,1,["state","recordIdentity","revision","payloadBase64"],false,false),
        new(ComposerPreservedInputDocumentOrdinal,ComposerPreservedInputContract.FileName,"ConditionalPrivateJsonDocument",
            ComposerPreservedInputContract.ArchiveDocumentSchemaVersion,ComposerPreservedInputContract.ArchiveDocumentSchemaVersion,
            ["state","recordIdentity","revision","payloadBase64"],false,false),
    ];
    private static readonly Field[] ConditionalHistoryFields =
    [
        new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        new("state","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        new("recordIdentity","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        new("revision","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        new("payloadBase64","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
    ];
    private static readonly Field[] MailReminderPendingSentHistoricalFields =
    [
        new("schemaVersion","int",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("reminders","list(MailReminder)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("replyWatches","list(MailReplyWatch)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("replyWatchProgress","list(MailReplyWatchProgress)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("replyWatchLastVisitedId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("pendingSentWatches","list(MailReplyWatchPendingSent)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("pendingSentLastVisitedOperationId","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
    ];
    private static readonly Field[] MailReminderAlertIntentHistoricalFields =
    [
        .. MailReminderPendingSentHistoricalFields.Select(field => field.Name == "replyWatchProgress"
            ? new Field("replyWatchProgress","list(MailReplyWatchProgressV8)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true)
            : field),
    ];
    private static readonly Field[] MailReminderTrackedSendHistoricalFields =
    [
        .. MailReminderAlertIntentHistoricalFields,
        new("trackedSendIntents","list(TrackedSendIntent)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
    ];
    private static readonly Field[] MailReplyWatchProgressHistoricalFields =
    [
        new("watchId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("watchVersion","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("revision","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("lastCommitOrder","long",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("hasHistoricalGap","bool",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("firstUnknownCommitOrder","nullable(long)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("orderUnavailable","bool",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        new("pendingReply","nullable(MailReplyWatchPendingReply)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
    ];
    private static readonly Field[] MailRuleDocumentFields =
    [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("exportedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("rules","list(MailRuleDefinition)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("generation","nullable(string)",ActionKind.StructuralExclusion,"RuleWriterBinding",false),

    ];
    private static readonly Field[] MailRuleDefinitionFields =
    [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("name","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("order","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isEnabled","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("matchField","MailRuleMatchField",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pattern","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKind","MailRuleActionKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetProviderPath","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetAccountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("stopProcessing","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("matchAccountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("matchFolderIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("thunderbirdImportRunFingerprint","nullable(string)",ActionKind.ScopedHistoricalRelation,"ImportRun",false),
            new("thunderbirdImportCreationToken","nullable(string)",ActionKind.StructuralExclusion,"ImportCustodyWitness",false),
            new("thunderbirdImportCustody","bool",ActionKind.StructuralExclusion,"ImportCustodyWitness",false),

    ];
    private static readonly Field[] MailRuleDocumentV7Fields = MailRuleDocumentFields
        .Select(field => field.Name == "rules" ? field with { Type = "list(MailRuleDefinitionV7)" } : field).ToArray();
    private static readonly Field[] MailRuleDefinitionV7Fields = [.. MailRuleDefinitionFields,
        new("futureListRoutingScope","nullable(MailFutureListRoutingScope)",ActionKind.ClosedModeledInertValue,"SavedFutureIntentNoActivation",false)];
    private static readonly Model[] legacyModels =
    [
        // Inert historical checkpoint facts only. Importing these values does
        // not grant a Journal entry/creation ACK, replay, key or retire action.
        new("JournalUnfinishedWorkDocument",false,ConditionalHistoryFields),
        new("ConditionalPrivateJsonDocument",false,ConditionalHistoryFields),
        new("LocalArchiveRemovalReservationDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reservations","list(LocalArchiveRemovalReservation)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("AccountConfigurationDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("documentRevision","string",ActionKind.StructuralExclusion,"WriterPublicationBinding",false),
            new("accounts","list(StoredImapSmtpAccount)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("terminalRemovalReceipts","list(AccountConfigurationTerminalReceipt)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("AccountHealthNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(AccountHealthNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("AppearancePreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("themeMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("density","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reducedMotionOverride","nullable(bool)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("highContrastEnabled","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("uiLanguageTag","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CalendarReminderNotificationDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("deliveries","list(CalendarReminderNotificationDelivery)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("attempts","nullable(list(CalendarReminderNotificationAttempt))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningAssistantRunDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("runs","list(CleaningAssistantRunSnapshot)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchActiveIntentDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("intents","list(CleaningOperationBatchActiveIntent)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchActiveIntentDocumentV2",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("intents","list(CleaningOperationBatchActiveIntentV2)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("batches","list(CleaningOperationBatchRecord)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchDocumentV2",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("batches","list(CleaningOperationBatchRecordV2)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchDocumentV3",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("batches","list(CleaningOperationBatchRecordV3)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningPreferenceDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("preferences","list(CleaningGroupPreference)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("legacyUnscopedPreferences","nullable(list(CleaningGroupPreference))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningUnsubscribeHistoryDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningUnsubscribeHistoryItem)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleanupOutcomeNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isInitialized","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(CleanupOutcomeNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ComposerTemplateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("templates","list(ComposerTemplate)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ContactMergeResolutionDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("resolutions","list(ContactMergeResolution)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("removalReceipts","nullable(list(ContactMergeRemovalReceipt))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("DailyBriefNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isInitialized","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(DailyBriefNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("DailyBriefPreferenceDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("senderCorrections","list(DailyBriefSenderCorrection)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ImportRunOutcomeDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("runs","list(ImportRunOutcomeState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("InboxModePreferenceDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("allAccounts","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountModes","map(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LabelCategoryDraftDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("drafts","list(LabelCategoryDraftValue)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalIdentityProfile",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("identities","list(MailIdentity)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalModelRegistryDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("importedPaths","nullable(list(string))",ActionKind.UnresolvedAssetReference,"LocalModelAsset",false),
            new("models","nullable(list(LocalModelRegistryEntry))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalTaskDocument",false,
        [
            new("storeIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("lastTaskIncarnation","nullable(long)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("tasks","list(LocalTaskItem)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lists","list(LocalTaskList)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailReminderPreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("snoozeDelayDays","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("followUpDelayDays","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("followUpNote","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailReminderDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reminders","list(MailReminder)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        // Existing source schemas1–3 retain the original root above. Schema4
        // has a distinct closed model; all watch facts remain inert history.
        new("MailReminderDocumentV4",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("reminders","list(MailReminder)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("replyWatches","list(MailReplyWatch)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        // Schema5 carries bounded watch progress and a precommitted uncertain write
        // as inert historical observations. An imported value cannot activate replay.
        new("MailReminderDocumentV5",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("reminders","list(MailReminder)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("replyWatches","list(MailReplyWatch)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("replyWatchProgress","list(MailReplyWatchProgress)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("replyWatchLastVisitedId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchProgress",false,MailReplyWatchProgressHistoricalFields),
        new("MailReplyWatchProgressV8",false,
        [
            .. MailReplyWatchProgressHistoricalFields,
            new("positiveAlertIntent","nullable(MailReplyWatchPositiveAlertIntent)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchPositiveAlertIntent",false,
        [new("eventKey","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true)]),
        new("MailReplyWatchPendingReply",false,
        [
            new("expectedVersion","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("proposedVersion","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("proposedUpdatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("reply","MailReplyObservation",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("commitOrder","long",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("applied","bool",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatch",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("version","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("mode","MailReplyWatchMode",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("state","MailReplyWatchState",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("deadlineAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("accountName","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("subject","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("source","MailReplyWatchSource",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("reply","nullable(MailReplyObservation)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchSource",false,
        [
            new("claim","MailReplyWatchSourceClaim",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("rawPointerWitness","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("rawSha256","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("internetMessageId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("senderAddress","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("to","list(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("cc","list(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("bcc","list(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("hasBccHeader","bool",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("headerDate","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("capturedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyObservation",false,
        [
            new("claim","MailReplyWatchSourceClaim",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("rawPointerWitness","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("rawSha256","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("internetMessageId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("kind","MailReplyObservationKind",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("observedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchSourceClaim",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("accountIncarnationId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("messageId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("messageLocalIncarnationToken","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchMode",true,[]),
        new("MailReplyWatchState",true,[]),
        new("MailReplyObservationKind",true,[]),
        new("MailRuleDocument",false,MailRuleDocumentFields),
        new("MailRuleDocumentV7",false,MailRuleDocumentV7Fields),
        new("MailRuleDefinitionV7",false,MailRuleDefinitionV7Fields),
        new("MailFutureListRoutingScope",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("accountIncarnationId","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("observedListId","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("sourceFolderId","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("sourceFolderProviderPath","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("destinationFolderId","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
            new("destinationFolderProviderPath","string",ActionKind.ClosedModeledInertValue,"FutureListScope",true),
        ]),
        new("MailViewingPreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupConversations","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("previewLineCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("markSelectedMessageRead","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("readerHeaderMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("useSmartAddresses","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("emphasizeUnreadMessages","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("showReaderSummaryPreview","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("NotificationPreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("badgeMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("privacyMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("focusMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("quietHoursEnabled","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("quietHoursStart","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("quietHoursEnd","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyPriorityPeople","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyFollowUps","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyCleanupSummaries","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyTransactions","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyNewslettersAndPromotions","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyAccountHealth","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifySendAndDraftFailures","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifySecurityAlerts","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifyDailyBrief","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sound","nullable(NotificationSoundSelection)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("NotificationReceiptDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("receipts","list(NotificationReceipt)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("PersistedOnboardingState",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedStepIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedStepIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAt","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("privacyChoices","nullable(PersistedPrivacyChoices)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("PriorityPersonNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isInitialized","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("baselineCutoffUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(PriorityPersonNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("RightRailModulePreferenceDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("moduleOrder","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("hiddenModuleIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("startupMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SavedSearchDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("exportedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("searches","list(SavedSearchDefinition)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SecurityAttentionNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isInitialized","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("baselineCutoffUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(SecurityAttentionNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SendDraftAttentionNotificationStateDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("states","list(SendDraftAttentionNotificationState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SenderPreferenceDocument",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("preferences","list(SenderPreference)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("vacationReply","VacationReplySettings",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notificationPreferences","nullable(list(SenderNotificationPreference))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("remoteContentTrustedSenders","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ShellLayoutPreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isAccountRailVisible","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isConversationListVisible","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isContentWorkspaceVisible","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isContextRailVisible","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isStatusBarVisible","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountRailWidth","double",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("conversationListWidth","double",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("contextRailWidth","double",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("UndoSendWindowPreferences",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("seconds","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalArchiveRemovalReservation",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationId","Guid",ActionKind.ScopedHistoricalRelation,"AccountRemovalEpisode",false),
            new("localGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("accountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("providerKind","MailProviderKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("primaryAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("beganAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("StoredImapSmtpAccount",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("providerProfileId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("imapHost","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("imapPort","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("imapSecurity","MailTransportSecurity",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("smtpHost","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("smtpPort","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("smtpSecurity","MailTransportSecurity",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("authenticationKind","MailAuthenticationKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("credentialUserName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("secretName","string",ActionKind.StructuralExclusion,"CredentialPrincipalWriterBinding",false),
            new("maxMessagesPerFolder","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("downloadBodies","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("syncPolicy","nullable(SyncPolicy)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("health","nullable(SyncHealth)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("identities","nullable(list(MailIdentity))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("recipientDefaults","nullable(list(MailIdentityRecipientDefaults))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("aliases","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("syncHealthTimeline","nullable(list(SyncHealthTimelineEntry))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("contactFolderSelection","nullable(ProviderContactFolderSelection)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notificationMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("focusNotificationMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("soundOverride","nullable(NotificationSoundSelection)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("writerGeneration","nullable(string)",ActionKind.StructuralExclusion,"CredentialPrincipalWriterBinding",false),
            new("accountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"CredentialPrincipalWriterBinding",false),
            new("microsoftPrincipal","nullable(MicrosoftOAuthPrincipal)",ActionKind.StructuralExclusion,"CredentialPrincipalWriterBinding",false),
            new("googlePrincipal","nullable(GoogleOAuthPrincipal)",ActionKind.StructuralExclusion,"CredentialPrincipalWriterBinding",false),
            new("requiresConnectionVerification","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pendingRemoval","nullable(PendingAccountRemoval)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("specialFolderBaseline","nullable(MailSpecialFolderViewPolicy)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("initialSpecialFolderChoice","nullable(MailSpecialFolderViewPolicy)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailSpecialFolderViewPolicy",false,
        [
            new("showSentFolder","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",true),
            new("showDraftsFolder","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",true),
            new("includeJunkInAllMail","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",true),
            new("includeTrashInAllMail","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",true),
        ]),
        new("AccountConfigurationTerminalReceipt",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationId","Guid",ActionKind.ScopedHistoricalRelation,"AccountRemovalEpisode",false),
            new("localGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("mode","AccountRemovalSqlMode",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("reviewedProviderProfileId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reviewedPrimaryAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reviewedWriterGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("removalWriterGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("credentialWitness","PendingRemovalCredentialWitness",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("completionEvidenceDigest","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("completedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("principalSnapshot","nullable(AccountConfigurationTerminalPrincipalSnapshot)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("reviewedProviderKind","nullable(MailProviderKind)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("AccountHealthNotificationState",false,
        [
            new("accountFingerprint","string",ActionKind.StructuralExclusion,"SourceAccountStorageBinding",false),
            new("lastObservedState","SyncHealthState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pendingState","nullable(SyncHealthState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("deliveredState","nullable(SyncHealthState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CalendarReminderNotificationDelivery",false,
        [
            new("key","string",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("deliveredAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CalendarReminderNotificationAttempt",false,
        [
            new("key","string",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("attemptId","string",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("startedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningAssistantRunSnapshot",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"DocumentScanEpisode",false),
            new("generatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("totalAvailable","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("totalScanned","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("rawHeadersInspected","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groups","list(CleaningAssistantPersistedGroup)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchActiveIntent",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"CleaningBatchEpisode",false),
            new("admittedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningOperationBatchIntentItem)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("senderAddresses","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchActiveIntentV2",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"CleaningBatchEpisode",false),
            new("admittedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningOperationBatchIntentItemV2)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("senderAddresses","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("approvedAccountIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchRecord",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"CleaningBatchEpisode",false),
            new("startedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningOperationBatchState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("requestedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("failedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningOperationBatchItem)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unconfirmedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchRecordV2",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"CleaningBatchEpisode",false),
            new("startedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningOperationBatchState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("requestedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("failedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningOperationBatchItem)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unconfirmedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("cleanupHeld","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchRecordV3",false,
        [
            new("id","string",ActionKind.ScopedHistoricalRelation,"CleaningBatchEpisode",false),
            new("startedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningOperationBatchState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("requestedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("failedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("items","list(CleaningOperationBatchItemV3)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unconfirmedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("cleanupHeld","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningGroupPreference",false,
        [
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("kind","CleaningGroupPreferenceKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionKey","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("actionLabel","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("note","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("source","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceDecisionCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningUnsubscribeHistoryItem",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("occurredAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("groupTitle","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("method","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningUnsubscribeState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("target","string",ActionKind.StructuralExclusion,"OpaqueUnsubscribeAuthorizationEndpoint",false),
            new("detail","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("statusCode","nullable(int)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleanupOutcomeNotificationState",false,
        [
            new("batchFingerprint","string",ActionKind.UnresolvedHistoryLookup,"CleaningBatchEpisode",false),
            new("lastOutcome","CleanupOutcomeNotificationKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isPending","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isDelivered","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ComposerTemplate",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("name","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("subject","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("body","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isBuiltIn","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ContactMergeResolution",false,
        [
            new("resolutionKey","string",ActionKind.StructuralExclusion,"ContactDecisionWitness",false),
            new("contactIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("providerLinkIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("emailAddresses","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("note","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountIds","nullable(list(string))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("provenanceVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("contactProvenance","nullable(list(ContactMergeContactProvenance))",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ContactMergeRemovalReceipt",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationId","Guid",ActionKind.ScopedHistoricalRelation,"AccountRemovalEpisode",false),
            new("localGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("removedResolutionCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("DailyBriefNotificationState",false,
        [
            new("localDate","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unreadCount","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("priorityUnreadCount","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationAttentionCount","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("dueReminderCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isPending","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isDelivered","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("DailyBriefSenderCorrection",false,
        [
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lane","DailyBriefLane",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ImportRunOutcomeState",false,
        [
            new("runFingerprint","string",ActionKind.ScopedHistoricalRelation,"ImportRun",false),
            new("kind","ImportRunKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("outcome","ImportRunOutcome",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("importedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reviewCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isPending","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isDelivered","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("startedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("rolledBackAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourcePolicy","nullable(LocalImportSourcePolicy)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messageCounts","nullable(ImportRunMessageCounts)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LabelCategoryDraftValue",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountIncarnationId","string",ActionKind.StructuralExclusion,"AccountIncarnation",false),
            new("accountName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetLabelId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("name","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("color","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("providerPath","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("revision","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("dirty","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailIdentityRecipientDefaults",false,
        [
            new("schemaVersion","int",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("accountIncarnationId","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("identityId","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("identityIncarnationId","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("revision","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("cc","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
            new("bcc","string",ActionKind.ClosedModeledInertValue,"RecipientDefaultsSettings",true),
        ]),
        new("MailIdentity",false,
        [
            new("recipientDefaultsContractVersion","nullable(int)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("signatureHtml","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalModelRegistryEntry",false,
        [
            new("registrationPath","string",ActionKind.UnresolvedAssetReference,"LocalModelAsset",false),
            new("modelPath","string",ActionKind.UnresolvedAssetReference,"LocalModelAsset",false),
            new("sha256","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sizeBytes","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lastWriteTimeUtcTicks","long",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("verifiedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isImported","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalTaskList",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("name","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("revision","long",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("storeIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
        ]),
        new("LocalTaskItem",false,
        [
            new("taskStoreIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("taskIncarnation","nullable(long)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("title","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notes","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("status","LocalTaskStatus",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("priority","LocalTaskPriority",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("listId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("dueAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reminderAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceMessageId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceMessageSubject","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceSender","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("writebackReviewState","TaskWritebackReviewState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("writebackProviderAccountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reminderNotifiedAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("nativeReminderScheduledAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("nativeReminderScheduledForUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reminderVersion","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("creationOperationId","nullable(string)",ActionKind.ScopedHistoricalRelation,"TaskCreationEpisode",false),
            new("sourceAccountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
            new("sourceMessageLocalIncarnationToken","nullable(string)",ActionKind.StructuralExclusion,"TaskNativeAndSourceBinding",false),
        ]),
        new("MailReminder",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messageId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("subject","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sender","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("kind","MailReminderKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("dueAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isCompleted","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("note","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notifiedAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("nativeScheduledAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("nativeScheduledForUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("version","nullable(string)",ActionKind.StructuralExclusion,"ReminderNativeAndSourceBinding",false),
            new("accountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"ReminderNativeAndSourceBinding",false),
            new("messageLocalIncarnationToken","nullable(string)",ActionKind.StructuralExclusion,"ReminderNativeAndSourceBinding",false),
        ]),
        new("MailRuleDefinition",false,MailRuleDefinitionFields),
        new("NotificationSoundSelection",false,
        [
            new("mode","NotificationSoundMode",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",true),
            new("assetName","nullable(string)",ActionKind.PortableAssetLeaf,"NotificationSoundAsset",false),
        ]),
        new("NotificationReceipt",false,
        [
            new("id","string",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("eventFingerprint","string",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("category","NotificationPolicyCategory",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("status","NotificationReceiptStatus",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reasonCode","NotificationReceiptReasonCode",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reason","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("privacyMode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("route","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("authorizationStatus","NotificationAuthorizationStatus",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isUserInitiated","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("occurredAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("scheduleIdentifier","nullable(string)",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
            new("scheduleGeneration","nullable(string)",ActionKind.StructuralExclusion,"NativeNotificationBinding",false),
        ]),
        new("PersistedPrivacyChoices",false,
        [
            new("blockRemoteContent","bool",ActionKind.HistoricalRequestedPreference,"FreshPrivacyConsentRequired",false),
            new("requireAttachmentConfirmation","bool",ActionKind.HistoricalRequestedPreference,"FreshPrivacyConsentRequired",false),
            new("enableLocalAiAnalysis","bool",ActionKind.HistoricalRequestedPreference,"FreshPrivacyConsentRequired",false),
            new("enableLocalEmbeddings","bool",ActionKind.HistoricalRequestedPreference,"FreshPrivacyConsentRequired",false),
            new("allowCloudAi","bool",ActionKind.HistoricalRequestedPreference,"FreshPrivacyConsentRequired",false),
        ]),
        new("PriorityPersonNotificationState",false,
        [
            new("messageFingerprint","string",ActionKind.HistoricalContentIdentifierDigest,"UserMessageIdentity",false),
            new("isPending","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isDelivered","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SavedSearchAccountScope",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountIncarnationId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailSearchImportance",true,[]),
        new("SavedSearchDefinition",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("name","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("searchText","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("subject","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountScope","nullable(SavedSearchAccountScope)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("from","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("to","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("after","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("before","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("folderId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("folderName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("labelId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("labelName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unreadOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("readOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("draftsOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("importance","nullable(MailSearchImportance)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("vipContactsOnly","nullable(bool)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("flaggedOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("hasAttachments","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("hasOpenReminder","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isCleanupCandidate","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("importedOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SecurityAttentionNotificationState",false,
        [
            new("messageFingerprint","string",ActionKind.HistoricalContentIdentifierDigest,"UserMessageIdentity",false),
            new("isPending","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isDelivered","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SendDraftAttentionNotificationState",false,
        [
            new("operationFingerprint","string",ActionKind.UnresolvedHistoryLookup,"QueuedOperationEpisode",false),
            new("kind","MessageOperationKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lastObservedState","nullable(SendDraftAttentionState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pendingState","nullable(SendDraftAttentionState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("deliveredState","nullable(SendDraftAttentionState)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("updatedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SenderPreference",false,
        [
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("kind","SenderPreferenceKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("note","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("VacationReplySettings",false,
        [
            new("isEnabled","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("subject","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("body","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("startsAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("endsAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("draftOnly","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SenderNotificationPreference",false,
        [
            new("emailAddress","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("mode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("createdAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("note","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("MailProviderKind",true,
        [
        ]),
        new("MailTransportSecurity",true,
        [
        ]),
        new("MailAuthenticationKind",true,
        [
        ]),
        new("SyncPolicy",false,
        [
            new("isEnabled","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("headerBatchSize","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("bodyDownloadLimitPerFolder","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("downloadBodies","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("downloadAttachments","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("usePushWhenAvailable","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pollInterval","TimeSpan",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SyncHealth",false,
        [
            new("state","SyncHealthState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lastSuccessfulSync","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("lastAttemptAt","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("userAction","nullable(string)",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("lastError","nullable(string)",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("nextRetryAt","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("retryStatus","nullable(string)",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("consecutiveFailureCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("providerSyncProgress","nullable(ProviderSyncSummary)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("SyncHealthTimelineEntry",false,
        [
            new("occurredAt","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","SyncHealthState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("summary","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("userAction","nullable(string)",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("nextRetryAt","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("retryStatus","nullable(string)",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
        ]),
        new("ProviderContactFolderSelection",false,
        [
            new("mode","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("folderId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("displayName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("isSpecificFolder","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("PendingAccountRemoval",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationId","Guid",ActionKind.ScopedHistoricalRelation,"AccountRemovalEpisode",false),
            new("localGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("mode","AccountRemovalSqlMode",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reviewedWriterGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("removalWriterGeneration","string",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("accountIncarnationId","nullable(string)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("microsoftPrincipal","nullable(MicrosoftOAuthPrincipal)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("beganAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("googlePrincipal","nullable(GoogleOAuthPrincipal)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("credentialWitness","nullable(PendingRemovalCredentialWitness)",ActionKind.StructuralExclusion,"RemovalWitnessBinding",false),
            new("reviewedPrimaryAddress","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("reviewedProviderKind","nullable(MailProviderKind)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("AccountRemovalSqlMode",true,
        [
        ]),
        new("SyncHealthState",true,
        [
        ]),
        new("CleaningAssistantPersistedGroup",false,
        [
            new("id","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("kind","CleaningGroupKind",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("title","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("count","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("eligibleCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("protectedCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unreadCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("folderCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("risk","CleaningRiskLevel",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("confidencePercent","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("recommendedAction","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unsubscribeStatus","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("signals","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messageIds","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unsubscribeOptions","list(CleaningUnsubscribeOption)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchIntentItem",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messageId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationKind","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetFolderId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetLabelId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetProviderPath","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetDisplayName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("exactMoveScopeVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("expectedLocalIncarnationToken","nullable(string)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
            new("expectedMoveRoute","nullable(MessageMoveExpectedRoute)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
            new("expectsProviderReplay","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("selectedQueueWriterIdentity","nullable(QueueCreationIdentity)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
        ]),
        new("CleaningOperationBatchIntentItemV2",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messageId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationKind","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetFolderId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetLabelId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetProviderPath","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("targetDisplayName","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("exactMoveScopeVersion","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("expectedLocalIncarnationToken","nullable(string)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
            new("expectedMoveRoute","nullable(MessageMoveExpectedRoute)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
            new("expectsProviderReplay","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("selectedQueueWriterIdentity","nullable(QueueCreationIdentity)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
            new("plannedSkipReason","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningOperationBatchState",true,
        [
        ]),
        new("CleaningOperationBatchItem",false,
        [
            new("messageId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationKind","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningOperationItemState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("detail","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("queueOperationId","nullable(string)",ActionKind.ScopedHistoricalRelation,"QueuedOperationEpisode",false),
        ]),
        new("CleaningOperationBatchItemV3",false,
        [
            new("messageId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("operationKind","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("state","CleaningOperationItemState",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("detail","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
            new("queueOperationId","nullable(string)",ActionKind.ScopedHistoricalRelation,"QueuedOperationEpisode",false),
            // This is physical source history, not portable replay authority.
            new("originalReplayWitness","nullable(OriginalCleaningReplayWitness)",ActionKind.StructuralExclusion,"SelectedProviderWitness",false),
        ]),
        new("CleaningGroupPreferenceKind",true,
        [
        ]),
        new("CleaningUnsubscribeState",true,
        [
        ]),
        new("CleanupOutcomeNotificationKind",true,
        [
        ]),
        new("ContactMergeContactProvenance",false,
        [
            new("contactId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("sourceAccountId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("providerLinkId","nullable(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("emailAddresses","list(string)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("DailyBriefLane",true,
        [
        ]),
        new("ImportRunKind",true,
        [
        ]),
        new("ImportRunOutcome",true,
        [
        ]),
        new("LocalImportSourcePolicy",false,
        [
            new("version","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("readerPolicy","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumRawBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumMimeDepth","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumEntities","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumDecodedAttachmentBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumAggregateDecodedBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumProjectedTextCharacters","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumEncodedRecordBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumEnvelopeBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("maximumHeaderLookaheadBytes","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("ImportRunMessageCounts",false,
        [
            new("createdMessageCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("verifiedDuplicateMessageCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("heldRecordCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("heldRemainderCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("skippedSourceFileCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("warningObservationCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("preservedLegacyCandidateCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("additionalImportedItemCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("additionalReviewObservationCount","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("LocalTaskPriority",true,
        [
        ]),
        new("LocalTaskStatus",true,
        [
        ]),
        new("TaskWritebackReviewState",true,
        [
        ]),
        new("MailReminderKind",true,
        [
        ]),
        new("MailRuleMatchField",true,
        [
        ]),
        new("MailRuleActionKind",true,
        [
        ]),
        new("NotificationSoundMode",true,
        [
        ]),
        new("NotificationPolicyCategory",true,
        [
        ]),
        new("NotificationReceiptStatus",true,
        [
        ]),
        new("NotificationReceiptReasonCode",true,
        [
        ]),
        new("NotificationAuthorizationStatus",true,
        [
        ]),
        new("MessageOperationKind",true,
        [
        ]),
        new("SendDraftAttentionState",true,
        [
        ]),
        new("SenderPreferenceKind",true,
        [
        ]),
        new("ProviderSyncSummary",false,
        [
            new("accountId","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("foldersDiscovered","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("messagesImported","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("bodiesDownloaded","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("completedAt","DateTimeOffset",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("contentOutcomes","nullable(ProviderContentSyncOutcomes)",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notAppliedMessageSummaries","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unverifiedMessageLabels","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("incompleteMailboxWindows","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("hasRetainedImapDestinationScanIntent","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        new("CleaningGroupKind",true,
        [
        ]),
        new("CleaningRiskLevel",true,
        [
        ]),
        new("CleaningUnsubscribeOption",false,
        [
            new("kind","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("target","string",ActionKind.StructuralExclusion,"OpaqueUnsubscribeAuthorizationEndpoint",false),
            new("method","string",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("detail","string",ActionKind.DiagnosticPresence,"TechnicalDiagnostic",false),
        ]),
        new("CleaningOperationItemState",true,
        [
        ]),
        new("ProviderContentSyncOutcomes",false,
        [
            new("completeCommitted","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("rawRetainedCommitted","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("alreadyCommitted","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("held","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("notAdmitted","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("pending","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("uncertain","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("unsupported","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("failedBeforePublication","int",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("recoveryReviewRequired","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
            new("requiresAttention","bool",ActionKind.ClosedModeledInertValue,"UserContentSettingsOrHistoricalObservation",false),
        ]),
        // Schema6 sent-watch preparation is historical content, never portable
        // Gmail authority or an instruction to resume a send after import.
        new("MailReminderDocumentV6",false,MailReminderPendingSentHistoricalFields),
        // V7 uses the same seven inert fields. Its additional Stopped value is
        // admitted only by the explicit schema7 historical state validator.
        new("MailReminderDocumentV7",false,MailReminderPendingSentHistoricalFields),
        // Version8 adds inert historical automatic-positive intent only to
        // its progress model. Old frames and schema5–7 shapes remain exact.
        new("MailReminderDocumentV8",false,MailReminderAlertIntentHistoricalFields),
        new("MailReminderDocumentV9",false,MailReminderTrackedSendHistoricalFields),
        new("TrackedSendIntent",false,
        [
            new("operationId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("correlationId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("markerVersion","int",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("criticalRevision","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("watchRevision","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("watchId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("creationIdentity","QueueCreationIdentity",ActionKind.StructuralExclusion,"ProviderWriterIdentity",true),
            new("requestedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("requestUtf8Length","int",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("requestSha256","string",ActionKind.StructuralExclusion,"SourceCreationFingerprint",true),
            new("watchState","TrackedSendWatchState",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("gmailResponseMessageId","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("graph","nullable(GraphTrackedSendPhase)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("sentCheckOrder","long",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("GraphTrackedSendPhase",false,
        [
            new("state","GraphTrackedSendPhaseState",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("createGeneration","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("sendGeneration","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("immutableId","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("draftObservedAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("sendAcceptedAtUtc","nullable(DateTimeOffset)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("claimAttemptCount","nullable(int)",ActionKind.StructuralExclusion,"ProviderWriterIdentity",true),
            new("claimLastAttemptAtUtc","nullable(DateTimeOffset)",ActionKind.StructuralExclusion,"ProviderWriterIdentity",true),
            new("claimLeaseOwner","nullable(string)",ActionKind.StructuralExclusion,"ProviderWriterIdentity",true),
            new("holdReason","GraphTrackedSendHoldReason",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("TrackedSendWatchState",true,[]),
        new("GraphTrackedSendPhaseState",true,[]),
        new("GraphTrackedSendHoldReason",true,[]),
        new("MailReplyWatchPendingSent",false,
        [
            new("operationId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("version","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("watchId","string",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("creationIdentity","QueueCreationIdentity",ActionKind.StructuralExclusion,"ProviderWriterIdentity",true),
            new("requestedAtUtc","DateTimeOffset",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("state","MailReplyWatchPendingSentState",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
            new("gmailResponseMessageId","nullable(string)",ActionKind.ClosedModeledInertValue,ReplyWatchHistoryCategory,true),
        ]),
        new("MailReplyWatchPendingSentState",true,[]),
    ];

    public static Definition GetDefinition(int ordinal) => ordinal >= 0 && ordinal < definitions.Length
        ? definitions[ordinal] with { RequiredMembers = Array.AsReadOnly(definitions[ordinal].RequiredMembers.ToArray()) } : throw Invalid();
    public static IReadOnlyList<Definition> FixedDocumentDefinitions => Array.AsReadOnly(definitions.Select(x => GetDefinition(x.Ordinal)).ToArray());
    // New linked file documents remain deliberately inert. The exact full
    // parent/child/leg/receipt data is carried by the same SQL121/122 roles;
    // portable file history never becomes an executable publisher binding.
    private static readonly Model[] models = BuildCleaningHistoryModels();
    private static Model[] BuildCleaningHistoryModels()
    {
        var intent = legacyModels.Single(value => value.Name == "CleaningOperationBatchActiveIntentV2");
        var receipt = legacyModels.Single(value => value.Name == "CleaningOperationBatchRecordV3");
        var link = new Field("cohortLink", "nullable(OriginalCleaningCohortBatchLink)",
            ActionKind.StructuralExclusion, "OriginalCleaningCohortExecutionLink", false);
        return [..legacyModels,
            new("CleaningOperationBatchActiveIntentDocumentV4", false,
            [
                new("schemaVersion", "int", ActionKind.ClosedModeledInertValue, "UserContentSettingsOrHistoricalObservation", false),
                new("intents", "list(CleaningOperationBatchActiveIntentV4)", ActionKind.ClosedModeledInertValue, "UserContentSettingsOrHistoricalObservation", false)
            ]),
            new("CleaningOperationBatchDocumentV5", false,
            [
                new("schemaVersion", "int", ActionKind.ClosedModeledInertValue, "UserContentSettingsOrHistoricalObservation", false),
                new("batches", "list(CleaningOperationBatchRecordV5)", ActionKind.ClosedModeledInertValue, "UserContentSettingsOrHistoricalObservation", false)
            ]),
            new("CleaningOperationBatchActiveIntentV4", false, [..intent.Fields, link]),
            new("CleaningOperationBatchRecordV5", false, [..receipt.Fields, link]),
            new("CleaningOperationBatchActiveIntentDocumentV5", false,
            [
                new("schemaVersion", "int", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("intents", "list(CleaningOperationBatchActiveIntentV5)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("CleaningOperationBatchDocumentV6", false,
            [
                new("schemaVersion", "int", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("batches", "list(CleaningOperationBatchRecordV6)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("CleaningOperationBatchActiveIntentV5", false, [..intent.Fields, link,
                new("currentActionsPlan", "nullable(MailSubscriptionCurrentActionPlan)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", false),
            ]),
            new("CleaningOperationBatchRecordV6", false, [..receipt.Fields, link,
                new("currentActionsReceipt", "nullable(MailSubscriptionCurrentActionBatchReceipt)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", false),
            ]),
            new("MailSubscriptionCurrentActionBatchLink", false,
            [
                new("cohortId", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("batchId", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("parentRevision", "long", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("reviewGeneration", "long", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("membershipFingerprint", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("reviewFingerprint", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("firstOrdinal", "long", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("memberCount", "int", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("actions", "MailSubscriptionCurrentActions", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("usesPublishedHeaders", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("destinationFolderId", "nullable(string)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("destinationProviderPath", "nullable(string)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("destinationDisplayName", "nullable(string)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionCurrentActionPlan", false,
            [
                new("link", "MailSubscriptionCurrentActionBatchLink", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("scope", "OriginalMailingListCleaningScope", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("sourceDatabaseEpoch", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("rows", "list(MailSubscriptionCurrentActionRowIntent)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionCurrentActionRowIntent", false,
            [
                new("ordinal", "long", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("accountId", "string", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("messageId", "string", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("messageLocalIncarnationToken", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("reviewFingerprint", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("read", "nullable(MailSubscriptionReadActionIntent)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("moveOperationId", "nullable(string)", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("move", "nullable(CleaningOperationBatchIntentItemV2)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionReadActionIntent", false,
            [
                new("operationId", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("request", "SubscriptionHistoricalStateRequest", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("sourcePlacementGeneration", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("selectedQueueWriterIdentity", "nullable(QueueCreationIdentity)", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
            ]),
            new("SubscriptionHistoricalStateRequest", false,
            [
                new("source", "ExplicitMessageStateSource", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("sourceFolderId", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("sourceLocation", "RemoteMessageLocation", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("kind", "MessageOperationKind", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("expectedCurrentValue", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionCurrentActionBatchReceipt", false,
            [
                new("link", "MailSubscriptionCurrentActionBatchLink", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("rows", "list(MailSubscriptionCurrentActionRowReceipt)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionCurrentActionRowReceipt", false,
            [
                new("ordinal", "long", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("accountId", "string", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("messageId", "string", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("read", "nullable(MailSubscriptionReadActionReceipt)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("move", "nullable(CleaningOperationBatchItemV3)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionReadActionReceipt", false,
            [
                new("operationId", "string", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("localOutcome", "MailSubscriptionReadLocalOutcome", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("actualBeforeIsRead", "nullable(bool)", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("queueOperationId", "nullable(string)", ActionKind.ScopedHistoricalRelation, "QueuedOperationEpisode", true),
                new("originalWitness", "nullable(MailSubscriptionReadReplayWitness)", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("physicalSettlementKnown", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("cleanupHeld", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("providerObservation", "MailSubscriptionReadProviderObservation", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("providerSourceLocation", "nullable(RemoteMessageLocation)", ActionKind.StructuralExclusion, "SelectedProviderWitness", true),
                new("providerTerminalKnown", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("providerRetirementKnown", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
                new("providerCleanupHeld", "bool", ActionKind.ClosedModeledInertValue, "CurrentActionHistory", true),
            ]),
            new("MailSubscriptionCurrentActions", true, []),
            new("MailSubscriptionReadLocalOutcome", true, []),
            new("MailSubscriptionReadProviderObservation", true, [])
        ];
    }

    private static Model GetModel(string name) => models.SingleOrDefault(x => x.Name == name) ?? throw Invalid();
    private static InvalidDataException Invalid() => new("The portable document representation is unknown, ambiguous or unsupported.");

    private const string ReplyWatchHistoryCategory = "ReplyWatchHistoricalData";
    private static readonly HashSet<string> Schema7PendingSentStates = new(StringComparer.OrdinalIgnoreCase)
    { "Prepared", "ResponseObserved", "Activated", "Cancelled", "ManualReview", "Stopped" };
    private static void ValidateSchema7PendingSentStates(ProfileTransferDocumentValue content)
    {
        var pending = content.Fields.SingleOrDefault(field => field.Name == "pendingSentWatches")?.Value;
        if (pending?.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        foreach (var item in pending.Items)
        {
            var state = item.Fields.SingleOrDefault(field => field.Name == "state")?.Value;
            if (state?.Kind != ProfileTransferDocumentValueKind.Text ||
                state.Text is null || state.Text.Length > 64) throw Invalid();
            // The product's string-enum converter also accepts quoted numeric
            // enum ordinals. The private raw reader admits bounded strings,
            // so model exactly those six defined values as inert history.
            var symbol = state.Text.Trim();
            if (!Schema7PendingSentStates.Contains(symbol) &&
                !(int.TryParse(symbol, NumberStyles.Integer, CultureInfo.InvariantCulture,
                    out var ordinal) && ordinal is >= 0 and <= 5)) throw Invalid();
        }
    }
    private static ProfileTransferDocumentValue TrackedField(ProfileTransferDocumentValue value,string name) =>
        value.Fields.SingleOrDefault(field => field.Name == name)?.Value ?? throw Invalid();
    private static string TrackedText(ProfileTransferDocumentValue value,string name,int maximum = 4096)
    {
        var field = TrackedField(value,name);
        if (field.Kind != ProfileTransferDocumentValueKind.Text || field.Text is not { } text ||
            text.Length > maximum) throw Invalid();
        return text;
    }
    private static string? TrackedOptionalText(ProfileTransferDocumentValue value,string name) =>
        TrackedField(value,name).Kind == ProfileTransferDocumentValueKind.Null ? null : TrackedText(value,name);
    private static DateTimeOffset? TrackedDate(ProfileTransferDocumentValue value,string name)
    {
        if (TrackedField(value,name).Kind == ProfileTransferDocumentValueKind.Null) return null;
        if (!DateTimeOffset.TryParse(TrackedText(value,name,64),CultureInfo.InvariantCulture,
            DateTimeStyles.None,out var parsed)) throw Invalid();
        return parsed;
    }
    private static T TrackedEnum<T>(ProfileTransferDocumentValue value,string name) where T : struct,Enum
    {
        var field = TrackedField(value,name);
        if (field.Kind is not (ProfileTransferDocumentValueKind.Text or ProfileTransferDocumentValueKind.Number) ||
            field.Text is not { Length: <= 64 } text || !Enum.TryParse<T>(text,true,out var parsed) ||
            !Enum.IsDefined(parsed)) throw Invalid();
        return parsed;
    }
    private static void ValidateTrackedSendHistory(ProfileTransferDocumentValue content)
    {
        var tracked = TrackedField(content,"trackedSendIntents");
        var legacy = TrackedField(content,"pendingSentWatches");
        if (tracked.Kind != ProfileTransferDocumentValueKind.List || legacy.Kind != ProfileTransferDocumentValueKind.List ||
            tracked.Items.Count + legacy.Items.Count > 512) throw Invalid();
        var operations = new HashSet<string>(StringComparer.Ordinal);
        var watches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in legacy.Items)
            if (!operations.Add(TrackedText(row,"operationId")) || !watches.Add(TrackedText(row,"watchId"))) throw Invalid();
        foreach (var row in tracked.Items)
        {
            var correlation = TrackedText(row,"correlationId",32);
            var operation = TrackedText(row,"operationId");
            if (!TrackedSendOperationPayloads.IsCanonicalCorrelation(correlation) || operation != "send-"+correlation ||
                !operations.Add(operation) || !watches.Add(TrackedText(row,"watchId",32))) throw Invalid();
            foreach (var name in new[] {"criticalRevision","watchRevision","watchId"})
                if (!TrackedSendOperationPayloads.IsCanonicalCorrelation(TrackedText(row,name,32))) throw Invalid();
            foreach (var name in new[] {"creationIdentity","requestSha256"})
            {
                var excluded = TrackedField(row,name);
                if (excluded.Kind != ProfileTransferDocumentValueKind.Excluded ||
                    excluded.ExcludedPresence != ProfileTransferDocumentExcludedPresence.Present) throw Invalid();
            }
            var marker = TrackedField(row,"markerVersion");
            var extent = TrackedField(row,"requestUtf8Length");
            if (marker.Kind != ProfileTransferDocumentValueKind.Number || marker.Text != "1" ||
                extent.Kind != ProfileTransferDocumentValueKind.Number ||
                !int.TryParse(extent.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out var bytes) ||
                bytes <= 0 || bytes > DraftRequestCapture.MaximumJsonBytes ||
                TrackedDate(row,"requestedAtUtc") is not { Offset.Ticks: 0 }) throw Invalid();
            var sentCheckOrder = TrackedField(row,"sentCheckOrder");
            if (sentCheckOrder.Kind != ProfileTransferDocumentValueKind.Number ||
                !long.TryParse(sentCheckOrder.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out var order) ||
                order < 0 || order > TrackedSendIntent.MaximumSentCheckOrder) throw Invalid();
            var choice = TrackedEnum<TrackedSendWatchState>(row,"watchState");
            var gmail = TrackedOptionalText(row,"gmailResponseMessageId");
            if (gmail is not null && string.IsNullOrWhiteSpace(gmail)) throw Invalid();
            var graph = TrackedField(row,"graph");
            if (graph.Kind == ProfileTransferDocumentValueKind.Null)
            {
                // Provider identity is deliberately excluded. Preserve an unknown,
                // inert provider binding instead of fabricating a current account.
                if (choice == TrackedSendWatchState.Activated && gmail is null) throw Invalid();
                continue;
            }
            if (gmail is not null) throw Invalid();
            var state = TrackedEnum<GraphTrackedSendPhaseState>(graph,"state");
            if (choice == TrackedSendWatchState.Activated && state != GraphTrackedSendPhaseState.SentObserved)
                throw Invalid();
            if (!GraphTrackedSendPhaseInput.ValidHistoricalFields(state,
                TrackedOptionalText(graph,"createGeneration"),TrackedOptionalText(graph,"sendGeneration"),
                TrackedOptionalText(graph,"immutableId"),TrackedDate(graph,"draftObservedAtUtc"),
                TrackedDate(graph,"sendAcceptedAtUtc"),TrackedEnum<GraphTrackedSendHoldReason>(graph,"holdReason"))) throw Invalid();
            foreach (var name in new[] {"claimAttemptCount","claimLastAttemptAtUtc","claimLeaseOwner"})
            {
                var excluded = TrackedField(graph,name);
                if (excluded.Kind != ProfileTransferDocumentValueKind.Excluded ||
                    excluded.ExcludedPresence != (state == GraphTrackedSendPhaseState.Prepared
                        ? ProfileTransferDocumentExcludedPresence.Null : ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
            }
        }
    }

    private static void ValidateSchema2CleaningIntentRows(ProfileTransferDocumentValue content)
    {
        var intents = content.Fields.SingleOrDefault(field => field.Name == "intents")?.Value;
        if (intents?.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        foreach (var intent in intents.Items)
        {
            var approvedAccounts = intent.Fields.SingleOrDefault(field =>
                field.Name == "approvedAccountIds")?.Value;
            var items = intent.Fields.SingleOrDefault(field => field.Name == "items")?.Value;
            if (items?.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
            foreach (var item in items.Items)
            {
                var scope = item.Fields.SingleOrDefault(field =>
                    field.Name == "exactMoveScopeVersion")?.Value;
                var reason = item.Fields.SingleOrDefault(field =>
                    field.Name == "plannedSkipReason")?.Value;
                var version = 0;
                if (scope is not null &&
                    (scope.Kind != ProfileTransferDocumentValueKind.Number ||
                     !int.TryParse(scope.Text, NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out version))) throw Invalid();
                var skip = 0;
                if (reason is not null &&
                    (reason.Kind != ProfileTransferDocumentValueKind.Number ||
                     !int.TryParse(reason.Text, NumberStyles.Integer,
                         CultureInfo.InvariantCulture, out skip))) throw Invalid();
                if (version is not (0 or 2 or 3) || skip is < 0 or > 8 ||
                    (version == 3) != (skip != 0) ||
                    version == 3 && approvedAccounts?.Kind != ProfileTransferDocumentValueKind.List)
                    throw Invalid();
            }
        }
    }
    private static string SelectDocumentModel(Definition definition, int? sourceSchema) =>
        definition.Ordinal == 6 && sourceSchema == MailSubscriptionCurrentActionsFormat.IntentSchema ? "CleaningOperationBatchActiveIntentDocumentV5" :
        definition.Ordinal == 7 && sourceSchema == MailSubscriptionCurrentActionsFormat.HistorySchema ? "CleaningOperationBatchDocumentV6" :
        definition.Ordinal == 6 && sourceSchema == MailCleaningCohortStorageFormat.LinkedIntentSchema ? "CleaningOperationBatchActiveIntentDocumentV4" :
        definition.Ordinal == 7 && sourceSchema == MailCleaningCohortStorageFormat.LinkedHistorySchema ? "CleaningOperationBatchDocumentV5" :
        definition.Ordinal == 25 && sourceSchema == 7 ? "MailRuleDocumentV7" :
        definition.Ordinal == 6 && sourceSchema is (2 or OriginalCleaningDurableFormat.IntentDocumentSchema) ? "CleaningOperationBatchActiveIntentDocumentV2" :
        definition.Ordinal == 7 && sourceSchema is (3 or OriginalCleaningDurableFormat.HistoryDocumentSchema) ? "CleaningOperationBatchDocumentV3" :
        definition.Ordinal == 7 && sourceSchema == 2 ? "CleaningOperationBatchDocumentV2" :
        definition.Ordinal == 24 && sourceSchema == 9 ? "MailReminderDocumentV9" :
        definition.Ordinal == 24 && sourceSchema == 8 ? "MailReminderDocumentV8" :
        definition.Ordinal == 24 && sourceSchema == 7 ? "MailReminderDocumentV7" :
        definition.Ordinal == 24 && sourceSchema == 6 ? "MailReminderDocumentV6" :
        definition.Ordinal == 24 && sourceSchema == 5 ? "MailReminderDocumentV5" :
        definition.Ordinal == 24 && sourceSchema == 4 ? "MailReminderDocumentV4" : definition.RootType;

    private static bool IsNonNullableCurrentActionValue(string type, Field? field) =>
        field?.Category == "CurrentActionHistory" && !type.StartsWith("nullable(", StringComparison.Ordinal);

    // Presence and null are distinct. The NEW closed watch graph requires all
    // nonnullable members/items without changing any older root's null policy.
    private static bool IsNonNullableReplyWatchValue(string type, Field? field) =>
        type is "MailReminderDocumentV4" or "MailReminderDocumentV5" or "MailReminderDocumentV6" or "MailReminderDocumentV7" or "MailReminderDocumentV8" or "MailReminderDocumentV9" or
            "TrackedSendIntent" or "GraphTrackedSendPhase" or
            "MailReplyWatchPendingSent" or "MailReplyWatchProgress" or "MailReplyWatchProgressV8" or
            "MailReplyWatchPositiveAlertIntent" or "MailReplyWatchPendingReply" or
            "MailReplyWatch" or "MailReplyWatchSource" or
            "MailReplyObservation" or "MailReplyWatchSourceClaim" ||
        field?.Category == ReplyWatchHistoryCategory &&
            !field.Type.StartsWith("nullable(", StringComparison.Ordinal);

    // The schema4 root requires a real reminders collection, but its original
    // MailReminder items keep their legacy nullable/entity policy. Only the
    // NEW watch graph propagates stricter item context into its string lists.
    private static Field? ReplyWatchListItemContext(Field? field) =>
        field?.Category == ReplyWatchHistoryCategory && field.Type != "list(MailReminder)" ? field : null;

    // This is a pure borrowed-memory consumer. The UI adapter, not this method,
    // proves the actual live capture callback and pre-retains the real barrier.
    public static ProfileTransferDocumentArchiveEntry ProjectCapturedUtf8(
        ProfileTransferDocumentProjection owner, ProfileTransferDocumentSourceSlot slot,
        string actualCapturedRelativeName, int? sourceSchema,
        ProfileTransferDocumentSourceForm form, ProfileTransferDocumentEncoding sourceEncoding,
        long? sourceFileLength, ReadOnlySpan<byte> borrowedUtf8, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var definition = GetDefinition(slot.DefinitionOrdinal);
        if (definition.Ordinal == 11 || definition.AuthorizationOnly || slot.Role == ProfileTransferDocumentRole.ResetJournal)
            throw Invalid(); // Existing Composer policy and excluded/repair metadata have distinct routes.
        ValidateSlot(slot); ValidateCapturedName(definition, actualCapturedRelativeName, slot.Role);
        var input = borrowedUtf8;
        if (input.StartsWith("\uFEFF"u8)) input = input[3..];
        if (input.Length > MaximumSourceBytes) throw Invalid();
        token.ThrowIfCancellationRequested(); ValidateFiniteJson(input,token);
        var parser = new Parser(owner,input,actualCapturedRelativeName,slot.Role,definition.Ordinal==1,token);
        var type = SelectDocumentModel(definition, sourceSchema);
        if (sourceSchema is null && definition.Name == "mail-accounts.json") type = "list(StoredImapSmtpAccount)";
        if (definition.Name == "local-identities.json") type = "list(LocalIdentityProfile)";
        var content = parser.Parse(type);
        if (sourceSchema is null)
        {
            if (!definition.AllowsLegacyArray || content.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        }
        else
        {
            if (sourceSchema < definition.FirstSchema || sourceSchema > definition.LastSchema ||
                content.Kind != ProfileTransferDocumentValueKind.Object ||
                !content.Fields.Any(f => f.Name == "schemaVersion" && f.Value.Kind == ProfileTransferDocumentValueKind.Number &&
                    int.TryParse(f.Value.Text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var version) && version == sourceSchema)) throw Invalid();
            foreach (var required in definition.RequiredMembers)
                if (!content.Fields.Any(f => f.Name.Equals(required,StringComparison.OrdinalIgnoreCase))) throw Invalid();
        }
        var categories = DeclaredCategories(type).Concat(definition.Name == "mail-accounts.json"
            ? new[] { "CredentialPrincipalWriterBinding", "RemovalWitnessBinding" } : []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var result = new ProfileTransferDocumentArchiveEntry(slot,definition.Name,
            ProfileTransferDocumentPresence.Present,sourceSchema,form,sourceEncoding,sourceFileLength,
            BindOccurrenceContexts(content,null,null),Array.AsReadOnly(categories));
        ValidateEntry(result); return result;
    }

    // Selected inert legacy metadata only. This borrowed data method never
    // reads/owns a model path, selects an OS/server adapter or grants consent.
    public static ProfileTransferDocumentArchiveEntry ProjectCapturedLegacyModelMetadataUtf8(
        ProfileTransferDocumentProjection owner, ProfileTransferDocumentSourceSlot slot,
        string actualCapturedRelativeName, int? sourceSchema,
        ProfileTransferDocumentSourceForm form, ProfileTransferDocumentEncoding sourceEncoding,
        long? sourceFileLength, ReadOnlySpan<byte> borrowedUtf8, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var definition = GetDefinition(slot.DefinitionOrdinal);
        if (definition.Ordinal != 21 || definition.RootType != "LocalModelRegistryDocument" ||
            definition.AuthorizationOnly || slot.Role == ProfileTransferDocumentRole.ResetJournal)
            throw Invalid(); // Existing Composer policy and excluded/repair metadata have distinct routes.
        ValidateSlot(slot); ValidateCapturedName(definition, actualCapturedRelativeName, slot.Role);
        var input = borrowedUtf8;
        if (input.StartsWith("\uFEFF"u8)) input = input[3..];
        if (input.Length > MaximumSourceBytes) throw Invalid();
        token.ThrowIfCancellationRequested(); ValidateFiniteJson(input,token);
        var parser = new Parser(owner,input,actualCapturedRelativeName,slot.Role,definition.Ordinal==1,token,legacyModelMetadata:true);
        var type = SelectDocumentModel(definition, sourceSchema);
        if (sourceSchema is null && definition.Name == "mail-accounts.json") type = "list(StoredImapSmtpAccount)";
        if (definition.Name == "local-identities.json") type = "list(LocalIdentityProfile)";
        var content = parser.Parse(type);
        if (sourceSchema is null)
        {
            if (!definition.AllowsLegacyArray || content.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        }
        else
        {
            if (sourceSchema < definition.FirstSchema || sourceSchema > definition.LastSchema ||
                content.Kind != ProfileTransferDocumentValueKind.Object ||
                !content.Fields.Any(f => f.Name == "schemaVersion" && f.Value.Kind == ProfileTransferDocumentValueKind.Number &&
                    int.TryParse(f.Value.Text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var version) && version == sourceSchema)) throw Invalid();
            foreach (var required in definition.RequiredMembers)
                if (!content.Fields.Any(f => f.Name.Equals(required,StringComparison.OrdinalIgnoreCase))) throw Invalid();
        }
        var categories = DeclaredCategories(type).Concat(definition.Name == "mail-accounts.json"
            ? new[] { "CredentialPrincipalWriterBinding", "RemovalWitnessBinding" } : []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var result = new ProfileTransferDocumentArchiveEntry(slot,definition.Name,
            ProfileTransferDocumentPresence.Present,sourceSchema,form,sourceEncoding,sourceFileLength,
            BindOccurrenceContexts(content,null,null),Array.AsReadOnly(categories));
        ValidateEntry(result); return result;
    }

    private static ProfileTransferDocumentValue BindOccurrenceContexts(ProfileTransferDocumentValue value,
        string? account, string? run)
    {
        if (value.Kind == ProfileTransferDocumentValueKind.Object)
        {
            var accountField = value.Fields.FirstOrDefault(f => f.Name is "accountId" or "sourceAccountId");
            if (accountField?.Value.Kind == ProfileTransferDocumentValueKind.Text) account = accountField.Value.Text;
            var runField = value.Fields.FirstOrDefault(f => f.Name == "runFingerprint");
            if (runField?.Value.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship) run = runField.Value.Relationship!.RawSourceKey;
            return ProfileTransferDocumentValue.Object(value.Fields.Select(f => new ProfileTransferDocumentField(f.Name,
                BindOccurrenceContexts(f.Value,account,run))).ToArray());
        }
        if (value.Kind == ProfileTransferDocumentValueKind.List)
            return ProfileTransferDocumentValue.List(value.Items.Select(v => BindOccurrenceContexts(v,account,run)).ToArray());
        if (value.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship)
            return ProfileTransferDocumentValue.HistoricalRelation(value.Relationship! with
            { ActualAccountContext = account, ActualRunContext = run });
        if (value.Kind == ProfileTransferDocumentValueKind.UnresolvedHistoryLookup && value.Relationship is {} lookup)
            return ProfileTransferDocumentValue.UnresolvedHistory(value.Text!,value.ExcludedPresence,lookup with
            { ActualAccountContext = account, ActualRunContext = run });
        return value;
    }

    private static IEnumerable<string> DeclaredCategories(string type)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal); var queued = new Queue<string>(); queued.Enqueue(type);
        while (queued.Count != 0)
        {
            var next = queued.Dequeue(); if (!visited.Add(next)) continue;
            if (Wrapper(next,out _,out var inner)) { queued.Enqueue(inner); continue; }
            var model = models.SingleOrDefault(m => m.Name == next); if (model is null || model.IsEnum) continue;
            foreach (var f in model.Fields)
                if (f.Action is ActionKind.StructuralExclusion or ActionKind.DiagnosticPresence or
                    ActionKind.UnresolvedHistoryLookup or ActionKind.UnresolvedAssetReference or ActionKind.HistoricalRequestedPreference)
                    yield return f.Category;
                else queued.Enqueue(f.Type);
        }
    }
    private static bool Wrapper(string type,out string kind,out string inner)
    {
        foreach (var prefix in new[] { "nullable(","list(","map(" })
            if (type.StartsWith(prefix,StringComparison.Ordinal) && type.EndsWith(')'))
            { kind = prefix[..^1]; inner = type[prefix.Length..^1]; return true; }
        kind = inner = string.Empty; return false;
    }
    private static bool AllowsNull(string type)
    {
        if (Wrapper(type,out var kind,out _)) return kind is "nullable" or "list" or "map";
        if (type is "string" or "Guid" or "DateTimeOffset" or "TimeSpan") return type == "string";
        return models.Any(m => m.Name == type && !m.IsEnum);
    }
    private static void ValidateFiniteJson(ReadOnlySpan<byte> input,CancellationToken token)
    {
        var scan = new Utf8JsonReader(input,new JsonReaderOptions
        { MaxDepth = MaximumDepth,CommentHandling = JsonCommentHandling.Disallow,AllowTrailingCommas = false });
        var count = 0;
        while (scan.Read()) { token.ThrowIfCancellationRequested(); if (++count > MaximumTokens ||
            (scan.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) && scan.ValueSpan.Length > MaximumSourceBytes) throw Invalid(); }
        if (scan.BytesConsumed != input.Length) throw Invalid();
    }
    // Fixed private-document roles retain their original closed0 through5 grammar.
    // Historical is a separate logical-SQL/pack capture role, never a file slot.
    internal static bool IsFixedDocumentRole(ProfileTransferDocumentRole role) => role is
        ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.LegacyBackup or
        ProfileTransferDocumentRole.PreparedTemporary or ProfileTransferDocumentRole.ResetHeld or
        ProfileTransferDocumentRole.ResetNew or ProfileTransferDocumentRole.ResetJournal;

    private static void ValidateSlot(ProfileTransferDocumentSourceSlot slot)
    {
        if (slot.DefinitionOrdinal < 0 || slot.DefinitionOrdinal >= definitions.Length || !Enum.IsDefined(slot.Role) || !IsFixedDocumentRole(slot.Role) ||
            slot.SourceOccurrence is <0 or >=MaximumFacts) throw Invalid();
        if ((slot.Role is ProfileTransferDocumentRole.Current or ProfileTransferDocumentRole.LegacyBackup or ProfileTransferDocumentRole.ResetJournal) &&
            slot.SourceOccurrence != 0) throw Invalid();
    }
    public static void ValidateCapturedName(Definition definition,string relativeName,ProfileTransferDocumentRole role)
    {
        if (!IsFixedDocumentRole(role)) throw Invalid();
        var prefix = definition.Name == "local-tasks.json" ? "data/" : "config/";
        if (!relativeName.StartsWith(prefix,StringComparison.Ordinal)) throw Invalid();
        var leaf = relativeName[prefix.Length..];
        var valid = role switch
        {
            ProfileTransferDocumentRole.Current => leaf == definition.Name,
            ProfileTransferDocumentRole.LegacyBackup => definition.Name == "local-tasks.json" && leaf == definition.Name+".backup" ||
                definition.Name == "cleaning-preferences.json" && leaf == definition.Name+".v1.encrypted-backup",
            ProfileTransferDocumentRole.ResetJournal => definition.Name == "undo-send-window-preferences.json" && leaf == definition.Name+".reset-pending",
            ProfileTransferDocumentRole.ResetHeld => definition.Name == "undo-send-window-preferences.json" && Suffix(leaf,definition.Name+".reset-held-",string.Empty),
            ProfileTransferDocumentRole.ResetNew => definition.Name == "undo-send-window-preferences.json" && Suffix(leaf,definition.Name+".reset-new-",string.Empty),
            ProfileTransferDocumentRole.PreparedTemporary => Suffix(leaf,definition.Name+".",".tmp") ||
                Suffix(leaf,"."+definition.Name+".",".tmp") || definition.Name == "mail-accounts.json" && Suffix(leaf,".mail-accounts.",".tmp"),
            _ => false
        };
        if (!valid) throw Invalid();
    }
    private static bool Suffix(string value,string prefix,string suffix)
    {
        if (value.Length != prefix.Length+32+suffix.Length || !value.StartsWith(prefix,StringComparison.Ordinal) ||
            !value.EndsWith(suffix,StringComparison.Ordinal)) return false;
        var middle = value.Substring(prefix.Length,32);
        return Guid.TryParseExact(middle,"N",out var id) && id.ToString("N") == middle;
    }

    // Borrowed JSON and caller-owned fixed workspace only. This cursor cannot
    // open paths or authorize a model. The original projector still validates
    // the complete closed document and produces its unchanged portable value.
    public readonly record struct CapturedAssetReference(int FieldOrdinal, int ElementOrdinal,
        bool IsNull, bool IsContainer, bool Opaque, long Utf8Length);
    public sealed class CapturedAssetReferenceCursor
    {
        private ReadOnlyMemory<byte> input, value;
        private readonly char[] propertyWorkspace;
        private readonly CancellationToken token;
        private JsonReaderState state = new(new JsonReaderOptions { MaxDepth = MaximumDepth });
        private int position, valuePosition, modelOrdinal = -1, importedOrdinal, tokens;
        private bool root, modelsArray, importedArray, finished, valueOpaque;
        internal CapturedAssetReferenceCursor(ReadOnlyMemory<byte> borrowed, char[] ownedPropertyWorkspace, CancellationToken token)
        {
            if (ownedPropertyWorkspace.Length < 512) throw Invalid();
            input = borrowed; propertyWorkspace = ownedPropertyWorkspace; this.token = token;
        }
        public CapturedAssetReference? Next()
        {
            token.ThrowIfCancellationRequested();
            if (valuePosition != value.Length) throw Invalid();
            value = default; valuePosition = 0;
            if (finished) return null;
            var reader = new Utf8JsonReader(input.Span[position..], true, state); var origin = position;
            while (Read(ref reader))
            {
                if (!root)
                { if (reader.TokenType != JsonTokenType.StartObject) throw Invalid(); root = true; continue; }
                if (importedArray)
                {
                    if (reader.TokenType == JsonTokenType.EndArray) { importedArray = false; continue; }
                    var item = Capture(ref reader, origin, 1, importedOrdinal++, false, false);
                    Commit(ref reader, origin); return item;
                }
                if (modelsArray && reader.CurrentDepth == 2 && reader.TokenType is JsonTokenType.StartObject or JsonTokenType.Null)
                { modelOrdinal = checked(modelOrdinal + 1); continue; }
                if (reader.TokenType == JsonTokenType.EndArray && modelsArray && reader.CurrentDepth == 1)
                { modelsArray = false; continue; }
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var model = reader.CurrentDepth == 1 ? GetModel("LocalModelRegistryDocument") :
                    reader.CurrentDepth == 3 && modelsArray ? GetModel("LocalModelRegistryEntry") : null;
                var field = FindField(ref reader, model);
                if (!Read(ref reader)) throw Invalid();
                if (field is null) { reader.Skip(); continue; }
                if (field.Name == "models" && reader.TokenType == JsonTokenType.StartArray)
                { modelsArray = true; continue; }
                if (field.Action != ActionKind.UnresolvedAssetReference || field.Category != "LocalModelAsset")
                { reader.Skip(); continue; }
                if (field.Name == "importedPaths" && reader.TokenType == JsonTokenType.StartArray)
                {
                    var copy = reader; var count = 0; var recognized = true;
                    while (copy.Read() && copy.TokenType != JsonTokenType.EndArray)
                    {
                        token.ThrowIfCancellationRequested();
                        if (copy.TokenType is not (JsonTokenType.String or JsonTokenType.Null)) { recognized = false; break; }
                        if (copy.TokenType == JsonTokenType.String)
                        {
                            try { _ = DecodedLength(copy.ValueSpan); }
                            catch (InvalidDataException) { recognized = false; break; }
                        }
                        count = checked(count + 1); if (count > MaximumTokens) throw Invalid();
                    }
                    if (recognized && copy.TokenType == JsonTokenType.EndArray)
                    {
                        importedOrdinal = 0;
                        if (count != 0) { importedArray = true; continue; }
                        reader = copy; Commit(ref reader, origin);
                        return new(4, 0, false, true, false, 0);
                    }
                }
                var code = field.Name switch { "importedPaths" => 4, "registrationPath" => 2, "modelPath" => 3, _ => throw Invalid() };
                var result = Capture(ref reader, origin, code, code == 4 ? 0 : modelOrdinal,
                    code == 4, field.Name == "importedPaths" && reader.TokenType is not (JsonTokenType.Null or JsonTokenType.String));
                Commit(ref reader, origin); return result;
            }
            Commit(ref reader, origin); finished = true;
            if (position != input.Length || !root || importedArray || modelsArray) throw Invalid();
            return null;
        }
        private bool Read(ref Utf8JsonReader reader)
        { token.ThrowIfCancellationRequested(); if (++tokens > MaximumTokens) throw Invalid(); return reader.Read(); }
        private Field? FindField(ref Utf8JsonReader reader, Model? model)
        {
            if (model is null || reader.ValueSpan.Length > 512) return null;
            var count = Utf8.GetChars(reader.ValueSpan, propertyWorkspace);
            count = Unescape(propertyWorkspace.AsSpan(0, count));
            foreach (var field in model.Fields)
                if (propertyWorkspace.AsSpan(0, count).Equals(field.Name.AsSpan(), StringComparison.OrdinalIgnoreCase)) return field;
            return null;
        }
        private CapturedAssetReference Capture(ref Utf8JsonReader reader, int origin, int field, int element,
            bool container, bool forceOpaque)
        {
            if (element < 0) throw Invalid();
            if (reader.TokenType == JsonTokenType.Null)
                return new(field, element, true, container, false, 0);
            var start = checked(origin + (int)reader.TokenStartIndex);
            if (!forceOpaque && reader.TokenType == JsonTokenType.String)
            {
                value = input.Slice(start + 1, reader.ValueSpan.Length); valueOpaque = false;
                return new(field, element, false, false, false, DecodedLength(value.Span));
            }
            reader.Skip(); var end = checked(origin + (int)reader.BytesConsumed);
            value = input.Slice(start, end - start); valueOpaque = true;
            return new(field, element, false, container, true, value.Length);
        }
        private void Commit(ref Utf8JsonReader reader, int origin)
        { position = checked(origin + (int)reader.BytesConsumed); state = reader.CurrentState; }
        public int ReadChunk(Span<byte> ownedDestination)
        {
            token.ThrowIfCancellationRequested();
            if (ownedDestination.Length is < 4 or > 65536) throw Invalid();
            if (valueOpaque)
            {
                var count = Math.Min(ownedDestination.Length, value.Length - valuePosition);
                value.Span.Slice(valuePosition, count).CopyTo(ownedDestination); valuePosition += count; return count;
            }
            var used = 0;
            while (valuePosition < value.Length)
            {
                token.ThrowIfCancellationRequested();
                var at = valuePosition; var rune = ReadDecodedRune(value.Span, ref at);
                if (rune.Utf8SequenceLength > ownedDestination.Length - used) break;
                used += rune.EncodeToUtf8(ownedDestination[used..]); valuePosition = at;
            }
            return used;
        }
        public void ReleaseBorrowed()
        { input = default; value = default; position = valuePosition = 0; finished = true; }
        private long DecodedLength(ReadOnlySpan<byte> bytes)
        {
            long length = 0; var at = 0;
            while (at < bytes.Length) { token.ThrowIfCancellationRequested(); length = checked(length + ReadDecodedRune(bytes, ref at).Utf8SequenceLength); }
            return length;
        }
        private static Rune ReadDecodedRune(ReadOnlySpan<byte> bytes, ref int at)
        {
            if (bytes[at] != (byte)'\\')
            {
                if (Rune.DecodeFromUtf8(bytes[at..], out var rune, out var consumed) != System.Buffers.OperationStatus.Done) throw Invalid();
                at += consumed; return rune;
            }
            if (++at >= bytes.Length) throw Invalid(); var escaped = bytes[at++];
            if (escaped != (byte)'u')
            {
                var scalar = escaped switch
                { (byte)'"' => '"', (byte)'\\' => '\\', (byte)'/' => '/', (byte)'b' => '\b', (byte)'f' => '\f',
                    (byte)'n' => '\n', (byte)'r' => '\r', (byte)'t' => '\t', _ => throw Invalid() };
                return new Rune(scalar);
            }
            var first = ReadHexCharacter(bytes, ref at);
            if (char.IsHighSurrogate(first))
            {
                if (at > bytes.Length - 6 || bytes[at++] != (byte)'\\' || bytes[at++] != (byte)'u') throw Invalid();
                var second = ReadHexCharacter(bytes, ref at);
                if (!Rune.TryCreate(first, second, out var pair)) throw Invalid(); return pair;
            }
            if (!Rune.TryCreate(first, out var single)) throw Invalid(); return single;
        }
        private static char ReadHexCharacter(ReadOnlySpan<byte> bytes, ref int at)
        {
            if (at > bytes.Length - 4) throw Invalid(); var value = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = bytes[at++]; var digit = c is >= (byte)'0' and <= (byte)'9' ? c - '0' :
                    c is >= (byte)'a' and <= (byte)'f' ? c - 'a' + 10 : c is >= (byte)'A' and <= (byte)'F' ? c - 'A' + 10 : -1;
                if (digit < 0) throw Invalid(); value = value * 16 + digit;
            }
            return (char)value;
        }
    }
    public static CapturedAssetReferenceCursor PrepareCapturedAssetReferenceCursor(ProfileTransferDocumentSourceSlot slot,
        string sourceRelativeName, ReadOnlyMemory<byte> borrowedUtf8, char[] ownedPropertyWorkspace, CancellationToken token)
    {
        var definition = GetDefinition(slot.DefinitionOrdinal); ValidateSlot(slot); ValidateCapturedName(definition, sourceRelativeName, slot.Role);
        if (definition.Ordinal != 21 || definition.RootType != "LocalModelRegistryDocument" || slot.Role == ProfileTransferDocumentRole.ResetJournal ||
            borrowedUtf8.Length > MaximumSourceBytes) throw Invalid();
        if (borrowedUtf8.Span.StartsWith("\uFEFF"u8)) borrowedUtf8 = borrowedUtf8[3..];
        ValidateFiniteJson(borrowedUtf8.Span, token);
        return new(borrowedUtf8, ownedPropertyWorkspace, token);
    }
    private ref struct Parser
    {
        private Utf8JsonReader reader;
        private readonly ProfileTransferQueuedProjection memory;
        private readonly string source;
        private readonly ProfileTransferDocumentRole role;
        private readonly bool credentialsAlreadyProjected;
        private readonly bool legacyModelMetadata = false;
        private int tokens;
        private readonly CancellationToken token;
        internal Parser(ProfileTransferDocumentProjection owner,ReadOnlySpan<byte> input,string source,ProfileTransferDocumentRole role,bool credentialsAlreadyProjected,CancellationToken token)
            : this(owner.Memory,input,source,role,credentialsAlreadyProjected,token) { }
        internal Parser(ProfileTransferQueuedProjection memory,ReadOnlySpan<byte> input,string source,ProfileTransferDocumentRole role,bool credentialsAlreadyProjected,CancellationToken token)
        { reader = new(input,new JsonReaderOptions { MaxDepth = MaximumDepth }); this.memory = memory; this.source = source; this.role = role; this.credentialsAlreadyProjected = credentialsAlreadyProjected; this.token = token; tokens = 0; }
        internal Parser(ProfileTransferDocumentProjection owner,ReadOnlySpan<byte> input,string source,ProfileTransferDocumentRole role,bool credentialsAlreadyProjected,CancellationToken token,bool legacyModelMetadata)
            : this(owner,input,source,role,credentialsAlreadyProjected,token)
        { this.legacyModelMetadata = legacyModelMetadata; }
        private bool Next() { token.ThrowIfCancellationRequested(); if (++tokens > MaximumTokens) throw Invalid(); return reader.Read(); }
        internal ProfileTransferDocumentValue Parse(string type)
        { if (!Next()) throw Invalid(); var value = Value(type,"$",null); if (Next()) throw Invalid(); return value; }
        private ProfileTransferDocumentValue Value(string type,string path,Field? field)
        {
            if (legacyModelMetadata && IsLegacyModelReferenceField(field))
                return LegacyModelReference(field!);
            if (field?.Action is ActionKind.StructuralExclusion or ActionKind.DiagnosticPresence or
                ActionKind.UnresolvedHistoryLookup or ActionKind.UnresolvedAssetReference)
            {
                var presence = Presence();
                if (field.Action == ActionKind.UnresolvedHistoryLookup)
                {
                    ProfileTransferDocumentRelationshipKey? actualLookup = null;
                    if (presence == ProfileTransferDocumentExcludedPresence.Present)
                    {
                        if (reader.TokenType != JsonTokenType.String || !Enum.TryParse<ProfileTransferDocumentRelationKind>(field.Category,out var lookupKind)) throw Invalid();
                        actualLookup = new(lookupKind,Text(),source,role,path,null,null);
                    }
                    reader.Skip(); return ProfileTransferDocumentValue.UnresolvedHistory(field.Category,presence,actualLookup);
                }
                reader.Skip();
                return field.Action == ActionKind.UnresolvedAssetReference
                    ? ProfileTransferDocumentValue.UnresolvedAsset(field.Category,presence)
                    : ProfileTransferDocumentValue.Excluded(field.Category,presence);
            }
            if (reader.TokenType == JsonTokenType.Null)
            { if (!AllowsNull(type) || IsNonNullableReplyWatchValue(type, field) ||
                    type == "MailIdentityRecipientDefaults" || IsNonNullableCurrentActionValue(type, field) || field?.Category is "RecipientDefaultsSettings" or "FutureListScope") throw Invalid(); return ProfileTransferDocumentValue.Null(); }
            if (Wrapper(type,out var wrapper,out var inner))
            {
                if (wrapper == "nullable") return Value(inner,path,field);
                if (wrapper == "list")
                {
                    if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
                    var list = new List<ProfileTransferDocumentValue>();
                    while (Next() && reader.TokenType != JsonTokenType.EndArray)
                    { if (list.Count >= MaximumTokens || inner == "MailIdentityRecipientDefaults" &&
                            list.Count >= MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems) throw Invalid(); list.Add(Value(inner,path+"/"+list.Count.ToString(CultureInfo.InvariantCulture),
                        ReplyWatchListItemContext(field))); }
                    if (reader.TokenType != JsonTokenType.EndArray) throw Invalid(); return ProfileTransferDocumentValue.List(list);
                }
                if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
                var fields = new List<ProfileTransferDocumentField>(); var keys = new HashSet<string>(StringComparer.Ordinal);
                while (Next() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid(); var key = Text();
                    if (!keys.Add(key) || !Next()) throw Invalid(); fields.Add(new(key,Value(inner,path+"/"+Pointer(key),null)));
                }
                if (reader.TokenType != JsonTokenType.EndObject) throw Invalid(); return ProfileTransferDocumentValue.Object(fields);
            }
            var model = models.SingleOrDefault(m => m.Name == type);
            if (model is { IsEnum:false })
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw Invalid();
                var fields = new List<ProfileTransferDocumentField>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (Next() && reader.TokenType != JsonTokenType.EndObject)
                {
                    if (reader.TokenType != JsonTokenType.PropertyName) throw Invalid(); var name = Text();
                    var specification = model.Fields.SingleOrDefault(f => f.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
                    if (specification is null ||
                        type == "SavedSearchDefinition" &&
                        (specification.Name is "importance" or "vipContactsOnly") && name != specification.Name ||
                        !seen.Add(name) || !Next()) throw Invalid();
                    fields.Add(new(specification.Name,Value(specification.Type,path+"/"+Pointer(specification.Name),specification)));
                }
                if (reader.TokenType != JsonTokenType.EndObject || model.Fields.Any(f => f.Required && !seen.Contains(f.Name))) throw Invalid();
                if (credentialsAlreadyProjected)
                    foreach (var excluded in model.Fields.Where(f => f.Action == ActionKind.StructuralExclusion &&
                        (f.Name is "secretName" or "microsoftPrincipal" or "googlePrincipal" or "principalSnapshot") && !seen.Contains(f.Name)))
                        fields.Add(new(excluded.Name,ProfileTransferDocumentValue.Excluded(excluded.Category,ProfileTransferDocumentExcludedPresence.Unobserved)));
                return ProfileTransferDocumentValue.Object(fields);
            }
            ProfileTransferDocumentValue value;
            if (type == "bool")
            { if (reader.TokenType is not (JsonTokenType.True or JsonTokenType.False)) throw Invalid(); value = ProfileTransferDocumentValue.BooleanValue(reader.TokenType == JsonTokenType.True); }
            else if (type is "string" or "Guid" or "DateTimeOffset" or "TimeSpan" || model is { IsEnum:true } && reader.TokenType == JsonTokenType.String)
            { if (reader.TokenType != JsonTokenType.String) throw Invalid(); value = ProfileTransferDocumentValue.String(Text(maximumDecodedCharacters:
                    field?.Category == "FutureListScope" ? FutureScopeScalarMaximum(field.Name) : null)); }
            else
            {
                if (reader.TokenType != JsonTokenType.Number || !ValidNumber(ref reader,type,model is { IsEnum:true })) throw Invalid();
                value = ProfileTransferDocumentValue.Number(Utf8.GetString(reader.ValueSpan));
            }
            if (type == "MailSearchImportance" &&
                (value.Kind != ProfileTransferDocumentValueKind.Text || value.Text is not ("Any" or "High" or "Normal" or "Low"))) throw Invalid();
            if (type == "LocalTaskPriority" && !LocalTaskPriorityPolicy.TryParse(value.Text, out _, canonical: false)) throw Invalid();
            if (field?.Action == ActionKind.ScopedHistoricalRelation && value.Kind == ProfileTransferDocumentValueKind.Text)
            {
                if (!Enum.TryParse<ProfileTransferDocumentRelationKind>(field.Category,out var kind)) throw Invalid();
                return ProfileTransferDocumentValue.HistoricalRelation(new(kind,value.Text!,source,role,path,null,null));
            }
            if (field?.Action == ActionKind.PortableAssetLeaf && value.Kind == ProfileTransferDocumentValueKind.Text) ValidateAssetLeaf(value.Text!);
            return value;
        }
        // Only this selected mode decodes the known nullable list/string shape.
        // Text(false) validates Unicode using the original owned workspace and
        // returns only empty/present; the raw path never enters the value tree.
        private ProfileTransferDocumentValue LegacyModelReference(Field field)
        {
            if (field.Name != "importedPaths") return LegacyModelStringMarker();
            if (reader.TokenType == JsonTokenType.Null)
                return ProfileTransferDocumentValue.Excluded("LocalModelAsset",ProfileTransferDocumentExcludedPresence.Null);
            if (reader.TokenType != JsonTokenType.StartArray) throw Invalid();
            var items = new List<ProfileTransferDocumentValue>();
            while (Next() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (items.Count >= MaximumTokens) throw Invalid();
                items.Add(LegacyModelStringMarker());
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw Invalid();
            return ProfileTransferDocumentValue.List(items);
        }
        private ProfileTransferDocumentValue LegacyModelStringMarker()
        {
            var presence = reader.TokenType switch
            {
                JsonTokenType.Null => ProfileTransferDocumentExcludedPresence.Null,
                JsonTokenType.String => Text(keep:false).Length == 0
                    ? ProfileTransferDocumentExcludedPresence.Empty : ProfileTransferDocumentExcludedPresence.Present,
                _ => throw Invalid()
            };
            return ProfileTransferDocumentValue.Excluded("LocalModelAsset",presence);
        }
        private ProfileTransferDocumentExcludedPresence Presence()
        {
            if (reader.TokenType == JsonTokenType.Null) return ProfileTransferDocumentExcludedPresence.Null;
            if (reader.TokenType == JsonTokenType.String)
            { var value = Text(keep:false); return value.Length == 0 ? ProfileTransferDocumentExcludedPresence.Empty : ProfileTransferDocumentExcludedPresence.Present; }
            var copy = reader;
            if ((copy.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject) && copy.Read() &&
                (copy.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject)) return ProfileTransferDocumentExcludedPresence.Empty;
            return ProfileTransferDocumentExcludedPresence.Present;
        }
        private string Text(bool keep = true, int? maximumDecodedCharacters = null)
        {
            if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName) || reader.HasValueSequence ||
                reader.ValueSpan.Length > MaximumSourceBytes || maximumDecodedCharacters is { } maximum &&
                reader.ValueSpan.Length > 6 * maximum) throw Invalid();
            var scratch = memory.AllocateCharacters(Utf8.GetCharCount(reader.ValueSpan));
            Exception? first = null; string? known = null;
            try
            {
                var length = Utf8.GetChars(reader.ValueSpan,scratch); length = Unescape(scratch.AsSpan(0,length));
                if (maximumDecodedCharacters is { } bound && length > bound) throw Invalid();
                known = keep ? new string(scratch,0,length) : length == 0 ? string.Empty : "present";
            }
            catch (Exception error) { first = error; memory.RecordBodyFailure(error); }
            finally { try { memory.RetireTemporary(scratch); } catch (Exception error) { first ??= error; } }
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw(); return known!;
        }
    }
    private static void ValidateAssetLeaf(string value)
    {
        if (value.Length != 51 || !value.StartsWith("tapal-imported-",StringComparison.Ordinal) || !value.EndsWith(".wav",StringComparison.Ordinal) ||
            value.AsSpan(15,32).IndexOfAnyExcept("0123456789abcdef") >= 0) throw Invalid();
        // Syntax/data only. Exact Wave bytes/union/source path/OS admission remain separate.
    }
    private static int FutureScopeScalarMaximum(string name) => name switch
    {
        "observedListId" => ObservedMailingListIdentity.MaximumCharacters,
        "accountIncarnationId" => 32,
        _ => MailFutureRoutingLedgerStorageFormat.MaximumScopeReferenceCharacters
    };
    private static bool ValidNumber(ref Utf8JsonReader value,string type,bool isEnum) => type switch
    {
        "int" => value.TryGetInt32(out _), "long" => value.TryGetInt64(out _), "uint" => value.TryGetUInt32(out _),
        "byte" => value.TryGetByte(out _), "decimal" => value.TryGetDecimal(out _),
        "double" => value.TryGetDouble(out var number) && double.IsFinite(number),
        "float" => value.TryGetSingle(out var single) && float.IsFinite(single), _ => isEnum && value.TryGetInt64(out _)
    };
    private static int Unescape(Span<char> characters)
    {
        var read = 0; var write = 0;
        while (read < characters.Length)
        {
            var value = characters[read++];
            if (value == '\\')
            {
                if (read == characters.Length) throw Invalid();
                var escaped = characters[read++];
                value = escaped switch
                {
                    '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f',
                    'n' => '\n', 'r' => '\r', 't' => '\t', 'u' => Unicode(characters,ref read), _ => throw Invalid()
                };
            }
            if (char.IsHighSurrogate(value))
            {
                char lower;
                if (read+1 < characters.Length && characters[read] == '\\' && characters[read+1] == 'u')
                { read += 2; lower = Unicode(characters,ref read); }
                else { if (read == characters.Length) throw Invalid(); lower = characters[read++]; }
                if (!char.IsLowSurrogate(lower)) throw Invalid();
                characters[write++] = value; characters[write++] = lower;
            }
            else
            {
                if (char.IsLowSurrogate(value)) throw Invalid();
                characters[write++] = value;
            }
        }
        return write;
    }
    private static char Unicode(ReadOnlySpan<char> characters,ref int position)
    {
        if (position > characters.Length-4) throw Invalid(); var value = 0;
        for (var index = 0; index < 4; index++)
        {
            var character = characters[position++];
            var digit = character is >= '0' and <= '9' ? character-'0' : character is >= 'a' and <= 'f' ? character-'a'+10 :
                character is >= 'A' and <= 'F' ? character-'A'+10 : -1;
            if (digit < 0) throw Invalid(); value = value*16+digit;
        }
        return (char)value;
    }

    private static string Pointer(string value) => value.Replace("~","~0",StringComparison.Ordinal).Replace("/","~1",StringComparison.Ordinal);
    public static ProfileTransferDocumentArchiveEntry ResolveHistoricalRelationships(
        ProfileTransferDocumentProjection owner,ProfileTransferDocumentArchiveEntry value,
        Func<ProfileTransferDocumentRelationshipKey,string> actualScopedResolver,
        Func<ProfileTransferDocumentRelationshipKey,string> actualCapturedEpisodeLookup,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(actualScopedResolver);ArgumentNullException.ThrowIfNull(actualCapturedEpisodeLookup);
        return owner.RunOutput(() =>
        {
            var actual = Snapshot(value); ValidateEntry(actual);
            var result = actual with { Content = Resolve(actual.Content) }; ValidateEntry(result);
            owner.RetainKnown(result); return result;
        });
        ProfileTransferDocumentValue Resolve(ProfileTransferDocumentValue node) =>
            ResolveHistoricalValue(node,actualScopedResolver,actualCapturedEpisodeLookup,token);
    }
    private static ProfileTransferDocumentValue ResolveHistoricalValue(ProfileTransferDocumentValue node,
        Func<ProfileTransferDocumentRelationshipKey,string> scopedResolver,
        Func<ProfileTransferDocumentRelationshipKey,string> capturedLookup,CancellationToken token) =>
        MapHistoricalValue(node,(value,_) =>
        {
            if (value.Kind != ProfileTransferDocumentValueKind.HistoricalRelationship &&
                !(value.Kind == ProfileTransferDocumentValueKind.UnresolvedHistoryLookup &&
                    value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Present)) return null;
            var occurrence = value.Relationship ?? throw Invalid();
            var alias = value.Kind == ProfileTransferDocumentValueKind.UnresolvedHistoryLookup
                ? capturedLookup(occurrence) : scopedResolver(occurrence);
            ValidateAlias(occurrence.Kind,alias);
            return ProfileTransferDocumentValue.ArchiveHistoricalReference(occurrence.Kind,alias);
        },token);
    private static void ValidateAlias(ProfileTransferDocumentRelationKind kind,string value)
    {
        if (!Enum.IsDefined(kind) || value is null) throw Invalid();
        var prefix = "archive-history/"+kind.ToString()+"/";
        if (!value.StartsWith(prefix,StringComparison.Ordinal) || !long.TryParse(value.AsSpan(prefix.Length),
            NumberStyles.None,CultureInfo.InvariantCulture,out var ordinal) || ordinal <= 0 ||
            value[prefix.Length..] != ordinal.ToString(CultureInfo.InvariantCulture)) throw Invalid();
    }
    public static void ValidateEntry(ProfileTransferDocumentArchiveEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry); ValidateSlot(entry.SourceSlot);
        var d = GetDefinition(entry.SourceSlot.DefinitionOrdinal);
        if (entry.FixedDocumentName != d.Name || !Enum.IsDefined(entry.Presence) ||
            entry.SourceForm.HasValue && !Enum.IsDefined(entry.SourceForm.Value) ||
            entry.SourceEncoding.HasValue && !Enum.IsDefined(entry.SourceEncoding.Value) ||
            entry.SourceFileLength is <=0 or >MaximumSourceBytes) throw Invalid();
        if (d.Name == "composer-recovery.json" && entry.Presence != ProfileTransferDocumentPresence.Absent) throw Invalid(); // Present content uses the existing TPQA0001 route.
        if (entry.Presence == ProfileTransferDocumentPresence.Absent)
        {
            if (entry.SourceSchemaVersion is not null || entry.SourceForm is not null || entry.SourceEncoding is not null ||
                entry.SourceFileLength is not null || entry.Content.Kind != ProfileTransferDocumentValueKind.Null ||
                entry.ObservedRepairHeldSlot is not null) throw Invalid();
            if (!entry.StructurallyExcludedCategories.SequenceEqual(d.AuthorizationOnly ? ["HelperAuthorization"] : [])) throw Invalid();
            return;
        }
        if (d.AuthorizationOnly)
        {
            if (entry.SourceSchemaVersion != 1 || entry.SourceForm is not (ProfileTransferDocumentSourceForm.Plaintext or ProfileTransferDocumentSourceForm.AuthenticatedEnvelope) ||
                entry.SourceEncoding is not null || entry.SourceFileLength is not null || entry.Content.Kind != ProfileTransferDocumentValueKind.Null ||
                entry.ObservedRepairHeldSlot is not null || !entry.StructurallyExcludedCategories.SequenceEqual(["HelperAuthorization"])) throw Invalid();
            return;
        }
        if (entry.SourceSlot.Role == ProfileTransferDocumentRole.ResetJournal)
        {
            if (d.Name != "undo-send-window-preferences.json" || entry.SourceSchemaVersion is not null ||
                entry.SourceForm != ProfileTransferDocumentSourceForm.RepairJournal || entry.SourceEncoding != ProfileTransferDocumentEncoding.Utf8 ||
                entry.SourceFileLength is null || entry.Content.Kind != ProfileTransferDocumentValueKind.Null ||
                entry.ObservedRepairHeldSlot is not { } held || held.DefinitionOrdinal != d.Ordinal || held.Role != ProfileTransferDocumentRole.ResetHeld ||
                !entry.StructurallyExcludedCategories.SequenceEqual(["SourceRepairStoragePath"])) throw Invalid();
            ValidateSlot(held); return;
        }
        if (entry.SourceForm is not (ProfileTransferDocumentSourceForm.Plaintext or ProfileTransferDocumentSourceForm.AuthenticatedEnvelope) ||
            entry.SourceEncoding is null || entry.SourceFileLength is null || entry.ObservedRepairHeldSlot is not null) throw Invalid();
        var type = d.Name == "local-identities.json" ? "list(LocalIdentityProfile)" : SelectDocumentModel(d, entry.SourceSchemaVersion);
        if (entry.SourceSchemaVersion is null)
        {
            if (!d.AllowsLegacyArray || entry.Content.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
            if (d.Name == "mail-accounts.json") type = "list(StoredImapSmtpAccount)";
        }
        else if (entry.SourceSchemaVersion < d.FirstSchema || entry.SourceSchemaVersion > d.LastSchema) throw Invalid();
        if (d.Ordinal == 3 && entry.SourceSchemaVersion is < 3 &&
            entry.Content.Fields.Any(f => f.Name == "uiLanguageTag")) throw Invalid();
        var nodes = 0; ValidateValue(entry.Content,type,null,0,ref nodes);
        if (d.Ordinal == 6 && entry.SourceSchemaVersion is (2 or OriginalCleaningDurableFormat.IntentDocumentSchema or MailCleaningCohortStorageFormat.LinkedIntentSchema or MailSubscriptionCurrentActionsFormat.IntentSchema))
            ValidateSchema2CleaningIntentRows(entry.Content);
        if (d.Ordinal == 6 && entry.SourceSchemaVersion == MailSubscriptionCurrentActionsFormat.IntentSchema ||
            d.Ordinal == 7 && entry.SourceSchemaVersion == MailSubscriptionCurrentActionsFormat.HistorySchema)
            ValidateCurrentActionDocument(entry.Content, d.Ordinal == 7);
        if (d.Ordinal == 24 && (entry.SourceSchemaVersion is 7 or 8 or 9))
            ValidateSchema7PendingSentStates(entry.Content);
        if (d.Ordinal == 24 && entry.SourceSchemaVersion == 9) ValidateTrackedSendHistory(entry.Content);
        if (d.Ordinal == 32) ValidateSavedSearchVersionedFilters(entry.Content, entry.SourceSchemaVersion);
        if (entry.SourceSchemaVersion is { } schema)
        {
            foreach (var required in d.RequiredMembers)
                if (!entry.Content.Fields.Any(f => f.Name.Equals(required,StringComparison.OrdinalIgnoreCase))) throw Invalid();
            var actual = entry.Content.Fields.SingleOrDefault(f => f.Name == "schemaVersion")?.Value;
            if (actual?.Kind != ProfileTransferDocumentValueKind.Number || !int.TryParse(actual.Text,
                NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var sourceVersion) || sourceVersion != schema) throw Invalid();
        }
        var expected = DeclaredCategories(type).Concat(d.Name == "mail-accounts.json"
            ? new[] { "CredentialPrincipalWriterBinding", "RemovalWitnessBinding" } : []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        if (!entry.StructurallyExcludedCategories.SequenceEqual(expected,StringComparer.Ordinal)) throw Invalid();
    }
    private static void ValidateSavedSearchVersionedFilters(ProfileTransferDocumentValue root, int? schema)
    {
        var searches = root.Fields.SingleOrDefault(field => field.Name == "searches")?.Value;
        if (searches?.Kind != ProfileTransferDocumentValueKind.List) throw Invalid();
        foreach (var search in searches.Items)
        {
            var importanceCount = 0; string? importanceName = null; ProfileTransferDocumentValue? importanceValue = null;
            var vipCount = 0; string? vipName = null; ProfileTransferDocumentValue? vipValue = null;
            foreach (var field in search.Fields)
            {
                if (field.Name.Equals("importance", StringComparison.OrdinalIgnoreCase))
                { importanceCount++; importanceName = field.Name; importanceValue = field.Value; }
                else if (field.Name.Equals("vipContactsOnly", StringComparison.OrdinalIgnoreCase))
                { vipCount++; vipName = field.Name; vipValue = field.Value; }
            }
            if (schema is not (7 or 8))
            {
                if (importanceCount != 0) throw Invalid();
            }
            else if (importanceCount != 1 || importanceName != "importance" ||
                importanceValue?.Kind != ProfileTransferDocumentValueKind.Text ||
                importanceValue.Text is not ("Any" or "High" or "Normal" or "Low")) throw Invalid();
            if (schema != 8)
            {
                if (vipCount != 0) throw Invalid();
            }
            else if (vipCount != 1 || vipName != "vipContactsOnly" ||
                vipValue?.Kind != ProfileTransferDocumentValueKind.Boolean) throw Invalid();
        }
    }

    private static bool IsLegacyModelReferenceField(Field? field)
    {
        if (field is null || field.Action != ActionKind.UnresolvedAssetReference || field.Category != "LocalModelAsset") return false;
        return ReferenceEquals(field,GetModel("LocalModelRegistryDocument").Fields.Single(f => f.Name == "importedPaths")) ||
            ReferenceEquals(field,GetModel("LocalModelRegistryEntry").Fields.Single(f => f.Name == "registrationPath")) ||
            ReferenceEquals(field,GetModel("LocalModelRegistryEntry").Fields.Single(f => f.Name == "modelPath"));
    }
    private static void ValidateLegacyModelMarker(ProfileTransferDocumentValue value)
    {
        if (value is null || value.Kind != ProfileTransferDocumentValueKind.Excluded || value.Text != "LocalModelAsset" ||
            value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Null or
                ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present) ||
            value.Relationship is not null || value.HistoricalKind is not null || value.Boolean ||
            value.Items.Count != 0 || value.Fields.Count != 0) throw Invalid();
    }
    private static void ValidateValue(ProfileTransferDocumentValue value,string type,Field? field,int depth,ref int nodes)
    {
        if (value is null) throw Invalid();
        if (Wrapper(type,out var nullableKind,out var nullableInner) && nullableKind == "nullable" && value.Kind != ProfileTransferDocumentValueKind.Null) type = nullableInner;
        if (value is null || ++nodes > MaximumTokens || depth > MaximumDepth || !Enum.IsDefined(value.Kind)) throw Invalid();
        // The same context check applies on selected projection and strict Decode.
        // ImportedPaths=null is one marker; [] is a list; its nullable string
        // elements are individual markers. Ordinary unresolved values still
        // follow the unchanged validation and NodeParts rules below.
        if (IsLegacyModelReferenceField(field) &&
            (value.Kind == ProfileTransferDocumentValueKind.Excluded ||
                field!.Name == "importedPaths" && value.Kind == ProfileTransferDocumentValueKind.List))
        {
            if (value.Kind == ProfileTransferDocumentValueKind.List)
            {
                if (value.Text is not null || value.Relationship is not null || value.HistoricalKind is not null ||
                    value.Boolean || value.Fields.Count != 0 || value.ExcludedPresence != default) throw Invalid();
                foreach (var item in value.Items)
                {
                    if (++nodes > MaximumTokens || depth + 1 > MaximumDepth) throw Invalid();
                    ValidateLegacyModelMarker(item);
                }
            }
            else
            {
                ValidateLegacyModelMarker(value);
                if (field!.Name == "importedPaths" && value.ExcludedPresence != ProfileTransferDocumentExcludedPresence.Null) throw Invalid();
            }
            return;
        }
        if (field?.Action is ActionKind.StructuralExclusion or ActionKind.DiagnosticPresence or
            ActionKind.UnresolvedHistoryLookup or ActionKind.UnresolvedAssetReference)
        {
            var kind = field.Action switch { ActionKind.UnresolvedHistoryLookup => ProfileTransferDocumentValueKind.UnresolvedHistoryLookup,
                ActionKind.UnresolvedAssetReference => ProfileTransferDocumentValueKind.UnresolvedAsset, _ => ProfileTransferDocumentValueKind.Excluded };
            if (field.Action == ActionKind.UnresolvedHistoryLookup && value.Kind == ProfileTransferDocumentValueKind.ArchiveHistoricalReference)
            { if (!Enum.TryParse<ProfileTransferDocumentRelationKind>(field.Category,out var resolvedKind) || value.HistoricalKind != resolvedKind) throw Invalid(); ValidateAlias(resolvedKind,value.Text!); return; }
            if (value.Kind != kind || value.Text != field.Category || !Enum.IsDefined(value.ExcludedPresence) ||
                value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Absent ||
                value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Unobserved &&
                    !(field.Action == ActionKind.StructuralExclusion && (field.Name is "secretName" or "microsoftPrincipal" or "googlePrincipal" or "principalSnapshot"))) throw Invalid();
            if (field.Action == ActionKind.UnresolvedHistoryLookup)
            {
                if (value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Present)
                { if (value.Relationship is not {} lookup || !Enum.TryParse<ProfileTransferDocumentRelationKind>(field.Category,out var lookupKind) || lookup.Kind != lookupKind || string.IsNullOrEmpty(lookup.RawSourceKey)) throw Invalid(); }
                else if (value.Relationship is not null) throw Invalid();
            }
            return;
        }
        if (value.Kind == ProfileTransferDocumentValueKind.Null)
        { if (!AllowsNull(type) || IsNonNullableReplyWatchValue(type, field) ||
                type == "MailIdentityRecipientDefaults" || IsNonNullableCurrentActionValue(type, field) || field?.Category is "RecipientDefaultsSettings" or "FutureListScope") throw Invalid(); return; }
        if (Wrapper(type,out var wrapper,out var inner))
        {
            if (wrapper == "nullable") { ValidateValue(value,inner,field,depth,ref nodes); return; }
            if (wrapper == "list")
            {
                if (value.Kind != ProfileTransferDocumentValueKind.List ||
                    (field?.Name is "replyWatchProgress" or "pendingSentWatches") && value.Items.Count > 512 ||
                    inner == "MailIdentityRecipientDefaults" && value.Items.Count > MailIdentityRecipientDefaults.MaximumRecipientDefaultsItems) throw Invalid();
                foreach (var item in value.Items) ValidateValue(item,inner,
                    ReplyWatchListItemContext(field),depth+1,ref nodes); return;
            }
            if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid(); var mapNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in value.Fields)
            { if (!mapNames.Add(f.Name) || Utf8.GetByteCount(f.Name)>MaximumSourceBytes) throw Invalid(); ValidateValue(f.Value,inner,null,depth+1,ref nodes); }
            return;
        }
        if (field?.Action == ActionKind.ScopedHistoricalRelation)
        {
            if (!Enum.TryParse<ProfileTransferDocumentRelationKind>(field.Category,out var kind)) throw Invalid();
            if (value.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship)
            {
                var occurrence = value.Relationship;
                if (occurrence is null || occurrence.Kind != kind || occurrence.RawSourceKey is null ||
                    occurrence.JsonPath is null || occurrence.CapturedRelativeName is null || !Enum.IsDefined(occurrence.SourceRole) || !IsFixedDocumentRole(occurrence.SourceRole)) throw Invalid();
                return;
            }
            if (value.Kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference || value.HistoricalKind != kind) throw Invalid();
            ValidateAlias(kind,value.Text!); return;
        }
        if (field?.Action == ActionKind.PortableAssetLeaf && value.Kind == ProfileTransferDocumentValueKind.Text) ValidateAssetLeaf(value.Text!);
        var model = models.SingleOrDefault(x => x.Name == type);
        if (model is { IsEnum:false })
        {
            if (value.Kind != ProfileTransferDocumentValueKind.Object) throw Invalid(); var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in value.Fields)
            {
                var specification = model.Fields.SingleOrDefault(x => x.Name == f.Name);
                if (specification is null || !names.Add(f.Name)) throw Invalid();
                ValidateValue(f.Value,specification.Type,specification,depth+1,ref nodes);
            }
            if (model.Fields.Any(f => f.Required && !names.Contains(f.Name))) throw Invalid();
            if (type == "MailFutureListRoutingScope")
            {
                string TextField(string name)
                {
                    var item = value.Fields.Single(field => field.Name == name).Value;
                    if (item.Kind != ProfileTransferDocumentValueKind.Text || item.Text is null ||
                        item.Text.Length > FutureScopeScalarMaximum(name)) throw Invalid();
                    return item.Text;
                }
                var scope = new MailFutureListRoutingScope(TextField("accountId"), TextField("accountIncarnationId"),
                    TextField("observedListId"), TextField("sourceFolderId"), TextField("sourceFolderProviderPath"),
                    TextField("destinationFolderId"), TextField("destinationFolderProviderPath"));
                if (!MailFutureRoutingLedgerStorageFormat.IsSupportedScope(scope)) throw Invalid();
            }
            if (type == "MailIdentityRecipientDefaults" &&
                (!int.TryParse(value.Fields.Single(f => f.Name == "schemaVersion").Value.Text,
                    NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var defaultsSchema) || defaultsSchema != 1)) throw Invalid();
            if (type == "MailIdentity" && value.Fields.SingleOrDefault(f => f.Name == "recipientDefaultsContractVersion")?.Value is
                    { Kind: not ProfileTransferDocumentValueKind.Null } marker &&
                (!int.TryParse(marker.Text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var contractVersion) ||
                    contractVersion != MailIdentity.CurrentRecipientDefaultsContractVersion)) throw Invalid();
            return;
        }
        if (type == "MailSearchImportance" &&
            (value.Kind != ProfileTransferDocumentValueKind.Text || value.Text is not ("Any" or "High" or "Normal" or "Low"))) throw Invalid();
        if (type == "LocalTaskPriority" && !LocalTaskPriorityPolicy.TryParse(value.Text, out _, canonical: false)) throw Invalid();
        if (type == "bool") { if (value.Kind != ProfileTransferDocumentValueKind.Boolean) throw Invalid(); return; }
        if (type is "string" or "Guid" or "DateTimeOffset" or "TimeSpan" || model is { IsEnum:true } && value.Kind == ProfileTransferDocumentValueKind.Text)
        { if (value.Kind != ProfileTransferDocumentValueKind.Text || value.Text is null || Utf8.GetByteCount(value.Text)>MaximumSourceBytes) throw Invalid(); return; }
        if (value.Kind != ProfileTransferDocumentValueKind.Number || value.Text is null || value.Text.Length>128) throw Invalid();
        // Exact finite numeric lexeme, not arbitrary JSON. No object/string/raw-value bypass.
        Span<byte> number = stackalloc byte[128]; var written = Utf8.GetBytes(value.Text,number);
        var reader = new Utf8JsonReader(number[..written]);
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !ValidNumber(ref reader,type,model is { IsEnum:true }) || reader.Read()) throw Invalid();
    }

    // A copied sink must take the borrowed codec chunk into its separately
    // preowned native-facing chunk BEFORE SDK IO. All actual sink Tasks are
    // retained/awaited before codec memory reuse. A size is data, not a stage grant.
    private static ProfileTransferDocumentArchiveEntry Snapshot(ProfileTransferDocumentArchiveEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // Nodes own their readonly copied arrays; records/strings are immutable.
        // The only externally supplied list is copied BEFORE any validation.
        return entry with { StructurallyExcludedCategories = Array.AsReadOnly(entry.StructurallyExcludedCategories.ToArray()) };
    }
    public static long Measure(ProfileTransferDocumentArchiveEntry entry,CancellationToken token)
    { var actual = Snapshot(entry); ValidateEntry(actual); return MeasureParts(DocumentParts(actual,token),token); }
    public static Task WriteStreamingAsync(ProfileTransferDocumentProjection owner,
        ProfileTransferDocumentArchiveEntry entry,Func<ReadOnlyMemory<byte>,CancellationToken,Task> copiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(copiedStageSink);
        // Captured before the first awaited callback; public lists are not reread.
        var actual = owner.RunOutput(() => Snapshot(entry));
        return owner.ConsumeAsync(async () =>
        {
            ValidateEntry(actual); var expected = MeasureParts(DocumentParts(actual,token),token);
            var writer = owner.RunOutput(() => new CopiedWriter(owner.Memory.AllocateBytes(64*1024),copiedStageSink,token));
            owner.RetainKnown(new object[] { actual,writer });
            foreach (var part in DocumentParts(actual,token)) await writer.WriteAsync(part).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
            if (writer.OfferedBytes != expected) throw Invalid();
        });
    }
    private readonly record struct WirePart(byte Tag,long Number=0,string? Text=null);
    public static int PayloadSchemaForDocument(ProfileTransferDocumentArchiveEntry entry) =>
        PayloadSchemaForDocument(entry, CancellationToken.None);

    public static int PayloadSchemaForDocument(ProfileTransferDocumentArchiveEntry entry, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (entry.SourceSlot.DefinitionOrdinal == 24 && entry.SourceSchemaVersion == 9) return 2;
        if (entry.SourceSlot.DefinitionOrdinal != ComposerPreservedInputDocumentOrdinal ||
            entry.Presence != ProfileTransferDocumentPresence.Present) return 1;
        var payload = entry.Content.Fields.SingleOrDefault(field => field.Name == "payloadBase64")?.Value;
        if (payload is null) throw Invalid();
        // A retired conditional record has no binary payload. Active format
        // discrimination is data only; the original UI codec still validates
        // the complete canonical archive and its relation to the main.
        if (payload.Kind == ProfileTransferDocumentValueKind.Null) return 1;
        if (payload.Kind != ProfileTransferDocumentValueKind.Text || payload.Text is null) throw Invalid();
        return InspectPreservedArchivePrefix(MemoryMarshal.AsBytes(payload.Text.AsSpan()), utf16: true, token) ==
            ComposerPreservedArchiveFormat.ManagedSlots ? 3 : 1;
    }

    private static ComposerPreservedArchiveFormat InspectPreservedArchivePrefix(
        ReadOnlySpan<byte> text, bool utf16, CancellationToken token)
    {
        Span<char> encoded = stackalloc char[12];
        Span<byte> decoded = stackalloc byte[9];
        var step = utf16 ? sizeof(char) : 1;
        var count = 0;
        for (var offset = 0; offset < text.Length && count < encoded.Length; offset += step)
        {
            if ((offset & 4095) == 0) token.ThrowIfCancellationRequested();
            var character = utf16 ? MemoryMarshal.Read<char>(text.Slice(offset, sizeof(char))) : (char)text[offset];
            if (character is ' ' or '\t' or '\r' or '\n') continue;
            encoded[count++] = character;
        }
        if (count != encoded.Length || !Convert.TryFromBase64Chars(encoded, decoded, out var written) || written != decoded.Length)
            throw Invalid();
        return ComposerPreservedInputArchiveWire.InspectFormatPrefix(decoded[..8]);
    }

    private static IEnumerable<WirePart> DocumentParts(ProfileTransferDocumentArchiveEntry entry,CancellationToken token)
    {
        yield return new(6,Text:PayloadSchemaForDocument(entry,token) switch
        { 3 => "TPDD0003", 2 => "TPDD0002", _ => "TPDD0001" });
        yield return new(1,entry.SourceSlot.DefinitionOrdinal); yield return new(0,(byte)entry.SourceSlot.Role);
        yield return new(1,entry.SourceSlot.SourceOccurrence); yield return new(0,(byte)entry.Presence);
        yield return new(1,entry.SourceSchemaVersion ?? -1); yield return new(0,entry.SourceForm.HasValue ? (byte)entry.SourceForm.Value : 255);
        yield return new(0,entry.SourceEncoding.HasValue ? (byte)entry.SourceEncoding.Value : 255); yield return new(2,entry.SourceFileLength ?? -1);
        yield return new(1,entry.StructurallyExcludedCategories.Count); foreach (var category in entry.StructurallyExcludedCategories) yield return new(3,Text:category);
        yield return new(0,entry.ObservedRepairHeldSlot is null ? 0 : 1);
        if (entry.ObservedRepairHeldSlot is { } held) { yield return new(1,held.DefinitionOrdinal); yield return new(0,(byte)held.Role); yield return new(1,held.SourceOccurrence); }
        foreach (var part in NodeParts(entry.Content,token)) yield return part;
    }
    private static IEnumerable<WirePart> NodeParts(ProfileTransferDocumentValue value,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (value.Kind == ProfileTransferDocumentValueKind.HistoricalRelationship ||
            (value.Kind is ProfileTransferDocumentValueKind.UnresolvedHistoryLookup or ProfileTransferDocumentValueKind.UnresolvedAsset) && value.ExcludedPresence == ProfileTransferDocumentExcludedPresence.Present)
            throw Invalid(); // Real scoped assembler remains required; no raw key/path fallback.
        yield return new(0,(byte)value.Kind);
        switch (value.Kind)
        {
            case ProfileTransferDocumentValueKind.Null: break;
            case ProfileTransferDocumentValueKind.Text: case ProfileTransferDocumentValueKind.Number: yield return new(3,Text:value.Text); break;
            case ProfileTransferDocumentValueKind.Boolean: yield return new(0,value.Boolean ? 1 : 0); break;
            case ProfileTransferDocumentValueKind.UnresolvedHistoryLookup: case ProfileTransferDocumentValueKind.UnresolvedAsset:
            case ProfileTransferDocumentValueKind.Excluded: yield return new(3,Text:value.Text); yield return new(0,(byte)value.ExcludedPresence); break;
            case ProfileTransferDocumentValueKind.ArchiveHistoricalReference:
                yield return new(0,(byte)value.HistoricalKind!.Value); yield return new(3,Text:value.Text); break;
            case ProfileTransferDocumentValueKind.List:
                yield return new(1,value.Items.Count); foreach (var item in value.Items) foreach (var part in NodeParts(item,token)) yield return part; break;
            case ProfileTransferDocumentValueKind.Object:
                yield return new(1,value.Fields.Count);
                foreach (var f in value.Fields) { yield return new(3,Text:f.Name); foreach (var part in NodeParts(f.Value,token)) yield return part; } break;
            default: throw Invalid();
        }
    }
    private static long MeasureParts(IEnumerable<WirePart> parts,CancellationToken token)
    {
        long count = 0;
        foreach (var p in parts)
        {
            token.ThrowIfCancellationRequested(); count = checked(count+(p.Tag switch
            { 0=>1L,1=>4L,2=>8L,3=>4L+(p.Text is null ? 0 : Utf8.GetByteCount(p.Text)),6=>Utf8.GetByteCount(p.Text!),_=>throw Invalid() }));
            if (count>64L*1024*1024*1024) throw Invalid();
        }
        return count;
    }
    private sealed class CopiedWriter(byte[] chunk,Func<ReadOnlyMemory<byte>,CancellationToken,Task> sink,CancellationToken token)
    {
        private int length;
        internal long OfferedBytes;
        private Task? actualSink;
        internal async Task WriteAsync(WirePart part)
        {
            token.ThrowIfCancellationRequested();
            if (part.Tag is 3 or 6)
            {
                if (part.Tag == 3) await WriteAsync(new(1,part.Text is null ? -1 : Utf8.GetByteCount(part.Text))).ConfigureAwait(false);
                if (part.Text is null) return; var offset = 0;
                while (offset < part.Text.Length)
                {
                    token.ThrowIfCancellationRequested();
                    if (length == chunk.Length) await FlushAsync().ConfigureAwait(false);
                    var take = Math.Min((chunk.Length-length)/3,part.Text.Length-offset);
                    if (take == 0) { await FlushAsync().ConfigureAwait(false); continue; }
                    if (take < part.Text.Length-offset && char.IsHighSurrogate(part.Text[offset+take-1])) take--;
                    if (take == 0) { await FlushAsync().ConfigureAwait(false); continue; }
                    length += Utf8.GetBytes(part.Text.AsSpan(offset,take),chunk.AsSpan(length)); offset+=take;
                }
                return;
            }
            var bytes = part.Tag switch { 0=>1,1=>4,2=>8,_=>throw Invalid() };
            if (chunk.Length-length < bytes) await FlushAsync().ConfigureAwait(false);
            if (part.Tag == 0) chunk[length] = checked((byte)part.Number);
            else if (part.Tag == 1) BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(length),checked((int)part.Number));
            else BinaryPrimitives.WriteInt64LittleEndian(chunk.AsSpan(length),part.Number);
            length+=bytes;
        }
        internal async Task FlushAsync()
        {
            if (length == 0) return; token.ThrowIfCancellationRequested();
            actualSink = sink(chunk.AsMemory(0,length),token) ?? throw Invalid();
            await actualSink.ConfigureAwait(false); OfferedBytes = checked(OfferedBytes+length); length = 0;
        }
    }

    // A no-model syntax pass for callers that must admit the actual whole-input
    // decode before projection, string and count-driven array factories. It
    // follows TPDD0001 framing; semantic/model policy still belongs to Decode.
    // ModeledBytes is explicit owned capacity, never a runtime heap estimate.
    public readonly record struct DocumentDecodeFootprint(long ValueNodes,
        long FieldDestinations, long ItemDestinations, long TextValues,
        long Utf16CodeUnits, long LargestTextCodeUnits,
        long OwnedReferenceDestinations, long ModeledBytes);

    public static DocumentDecodeFootprint InspectDecodeFootprint(ReadOnlySpan<byte> input,
        CancellationToken token)
    {
        var scan = new DocumentFootprintReader(input, token);
        var managedFrame = input.StartsWith("TPDD0003"u8);
        var trackedFrame = input.StartsWith("TPDD0002"u8);
        scan.Expect(managedFrame ? "TPDD0003"u8 : trackedFrame ? "TPDD0002"u8 : "TPDD0001"u8);
        var ordinal = scan.I32(); _ = scan.Byte(); _ = scan.I32();
        var presence = scan.Byte(); var version = scan.I32(); _ = scan.Byte(); _ = scan.Byte(); _ = scan.I64();
        if (trackedFrame != (ordinal == 24 && version == 9) || managedFrame &&
            (ordinal != ComposerPreservedInputDocumentOrdinal || version != ComposerPreservedInputContract.ArchiveDocumentSchemaVersion ||
             presence != (byte)ProfileTransferDocumentPresence.Present)) throw Invalid();
        var categories = scan.Count(128);
        for (var i = 0; i < categories; i++) scan.RequiredText();
        if (scan.Boolean()) { _ = scan.I32(); _ = scan.Byte(); _ = scan.I32(); }
        scan.Node(0, ordinal == ComposerPreservedInputDocumentOrdinal &&
            presence == (byte)ProfileTransferDocumentPresence.Present);
        scan.End();
        if (managedFrame != scan.ManagedArchivePayload) throw Invalid();
        // Original/provisional and copied Items, original/sort-key/sort-buffer/
        // immutable Fields, HashSet validation overlap and category backing are
        // included. The eager invocation array and retirement snapshots remain
        // separate from each decoded immutable model and live text scratch.
        return CreateDocumentDecodeFootprint(scan.Nodes,scan.Fields,scan.Items,scan.TextValues,
            scan.Utf16,scan.LargestText,categories);
    }

    private ref struct DocumentFootprintReader
    {
        private ReadOnlySpan<byte> remaining;
        private readonly CancellationToken token;
        internal long Nodes, Fields, Items, TextValues, Utf16, LargestText;
        internal bool ManagedArchivePayload;
        internal DocumentFootprintReader(ReadOnlySpan<byte> input, CancellationToken token)
        { remaining = input; this.token = token; Nodes = Fields = Items = TextValues = Utf16 = LargestText = 0; ManagedArchivePayload = false; }
        private ReadOnlySpan<byte> Raw(int length)
        {
            token.ThrowIfCancellationRequested();
            if (length < 0 || length > remaining.Length) throw Invalid();
            var result = remaining[..length]; remaining = remaining[length..]; return result;
        }
        internal void Expect(ReadOnlySpan<byte> magic) { if (!Raw(magic.Length).SequenceEqual(magic)) throw Invalid(); }
        internal byte Byte() => Raw(1)[0];
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Raw(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Raw(8));
        internal bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal int Count(int maximum)
        { var value = I32(); if (value < 0 || value > maximum || value > remaining.Length) throw Invalid(); return value; }
        private ReadOnlySpan<byte> RequiredTextBytes()
        {
            var length = I32(); if (length < 0 || length > MaximumSourceBytes) throw Invalid();
            var bytes = Raw(length);
            var characters = Utf8.GetCharCount(bytes); // strict UTF8, no string/array
            TextValues = checked(TextValues + 1); Utf16 = checked(Utf16 + characters);
            LargestText = Math.Max(LargestText, characters);
            return bytes;
        }
        internal void RequiredText() { _ = RequiredTextBytes(); }
        internal void Node(int depth, bool archiveRoot = false, bool archivePayload = false)
        {
            if (++Nodes > MaximumTokens || depth > MaximumDepth) throw Invalid();
            switch ((ProfileTransferDocumentValueKind)Byte())
            {
                case ProfileTransferDocumentValueKind.Null: break;
                case ProfileTransferDocumentValueKind.Text:
                case ProfileTransferDocumentValueKind.Number:
                {
                    var text = RequiredTextBytes();
                    if (archivePayload) ManagedArchivePayload = InspectPreservedArchivePrefix(text, utf16: false, token) ==
                        ComposerPreservedArchiveFormat.ManagedSlots;
                    break;
                }
                case ProfileTransferDocumentValueKind.Boolean: _ = Boolean(); break;
                case ProfileTransferDocumentValueKind.Excluded: RequiredText(); _ = Byte(); break;
                case ProfileTransferDocumentValueKind.UnresolvedHistoryLookup:
                case ProfileTransferDocumentValueKind.UnresolvedAsset:
                    RequiredText();
                    if ((ProfileTransferDocumentExcludedPresence)Byte() is not
                        (ProfileTransferDocumentExcludedPresence.Null or ProfileTransferDocumentExcludedPresence.Empty)) throw Invalid();
                    break;
                case ProfileTransferDocumentValueKind.ArchiveHistoricalReference:
                    _ = Byte(); RequiredText(); break;
                case ProfileTransferDocumentValueKind.List:
                {
                    var count = Count(MaximumTokens); Items = checked(Items + count);
                    for (var i = 0; i < count; i++) Node(depth + 1); break;
                }
                case ProfileTransferDocumentValueKind.Object:
                {
                    var count = Count(MaximumTokens); Fields = checked(Fields + count);
                    for (var i = 0; i < count; i++)
                    {
                        var name = RequiredTextBytes();
                        Node(depth + 1, archivePayload: archiveRoot && name.SequenceEqual("payloadBase64"u8));
                    }
                    break;
                }
                default: throw Invalid();
            }
        }
        internal void End() { if (!remaining.IsEmpty) throw Invalid(); }
    }

    public static ProfileTransferDocumentArchiveEntry Decode(ProfileTransferDocumentProjection owner,
        ReadOnlyMemory<byte> borrowedBytes,CancellationToken token) => owner.RunOutput(() =>
    {
        var managedFrame = borrowedBytes.Span.StartsWith("TPDD0003"u8);
        var trackedFrame = borrowedBytes.Span.StartsWith("TPDD0002"u8);
        var r = new PortableReader(owner,borrowedBytes.Span,token);
        r.Expect(managedFrame ? "TPDD0003"u8 : trackedFrame ? "TPDD0002"u8 : "TPDD0001"u8);
        var ordinal = r.I32(); var role = (ProfileTransferDocumentRole)r.Byte(); var occurrence = r.I32(); var presence = (ProfileTransferDocumentPresence)r.Byte();
        var version = r.I32(); var form = r.Byte(); var encoding = r.Byte(); var length = r.I64();
        if (trackedFrame != (ordinal == 24 && version == 9) || managedFrame &&
            (ordinal != ComposerPreservedInputDocumentOrdinal || version != ComposerPreservedInputContract.ArchiveDocumentSchemaVersion ||
             presence != ProfileTransferDocumentPresence.Present)) throw Invalid();
        var categories = new string[r.Count(128)]; for (var i=0;i<categories.Length;i++) categories[i] = r.RequiredText();
        var hasRepair = r.Boolean(); ProfileTransferDocumentSourceSlot? held = hasRepair ? new(r.I32(),(ProfileTransferDocumentRole)r.Byte(),r.I32()) : null;
        var value = new ProfileTransferDocumentArchiveEntry(new(ordinal,role,occurrence),GetDefinition(ordinal).Name,presence,
            version == -1 ? null : version,form == 255 ? null : (ProfileTransferDocumentSourceForm)form,
            encoding == 255 ? null : (ProfileTransferDocumentEncoding)encoding,length == -1 ? null : length,
            r.Node(0),Array.AsReadOnly(categories),held); r.End(); ValidateEntry(value);
        if (PayloadSchemaForDocument(value,token) != (managedFrame ? 3 : trackedFrame ? 2 : 1)) throw Invalid();
        owner.RetainKnown(value); return value;
    });
    private ref struct PortableReader
    {
        private ReadOnlySpan<byte> remaining;
        private readonly ProfileTransferQueuedProjection memory;
        private readonly CancellationToken token;
        private int nodes;
        internal PortableReader(ProfileTransferDocumentProjection owner,ReadOnlySpan<byte> input,CancellationToken token)
            : this(owner.Memory,input,token) { }
        internal PortableReader(ProfileTransferQueuedProjection memory,ReadOnlySpan<byte> input,CancellationToken token)
        { this.memory=memory; remaining=input; this.token=token; nodes=0; }
        internal ReadOnlySpan<byte> Raw(int length)
        { token.ThrowIfCancellationRequested(); if (length<0 || length>remaining.Length) throw Invalid(); var value=remaining[..length]; remaining=remaining[length..]; return value; }
        internal void Expect(ReadOnlySpan<byte> magic) { if (!Raw(magic.Length).SequenceEqual(magic)) throw Invalid(); }
        internal byte Byte()=>Raw(1)[0];
        internal int I32()=>BinaryPrimitives.ReadInt32LittleEndian(Raw(4));
        internal long I64()=>BinaryPrimitives.ReadInt64LittleEndian(Raw(8));
        internal bool Boolean()=>Byte() switch { 0=>false,1=>true,_=>throw Invalid() };
        internal int Count(int maximum) { var value=I32(); if(value<0 || value>maximum || value>remaining.Length) throw Invalid(); return value; }
        internal string? Text()
        {
            var length=I32(); if(length == -1) return null; if(length>MaximumSourceBytes) throw Invalid(); var raw=Raw(length);
            var scratch=memory.AllocateCharacters(Utf8.GetCharCount(raw)); Exception? first=null;string? known=null;
            try { var written=Utf8.GetChars(raw,scratch);known=new string(scratch,0,written); }
            catch(Exception error) {first=error;memory.RecordBodyFailure(error);}
            finally {try{memory.RetireTemporary(scratch);}catch(Exception error){first??=error;}}
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return known!;
        }
        internal string RequiredText()=>Text()??throw Invalid();
        internal ProfileTransferDocumentValue Node(int depth)
        {
            if(++nodes>MaximumTokens || depth>MaximumDepth)throw Invalid();var kind=(ProfileTransferDocumentValueKind)Byte();
            switch(kind)
            {
                case ProfileTransferDocumentValueKind.Null:return ProfileTransferDocumentValue.Null();
                case ProfileTransferDocumentValueKind.Text:return ProfileTransferDocumentValue.String(RequiredText());
                case ProfileTransferDocumentValueKind.Number:return ProfileTransferDocumentValue.Number(RequiredText());
                case ProfileTransferDocumentValueKind.Boolean:return ProfileTransferDocumentValue.BooleanValue(Boolean());
                case ProfileTransferDocumentValueKind.Excluded:return ProfileTransferDocumentValue.Excluded(RequiredText(),(ProfileTransferDocumentExcludedPresence)Byte());
                case ProfileTransferDocumentValueKind.UnresolvedHistoryLookup:case ProfileTransferDocumentValueKind.UnresolvedAsset:
                    var category=RequiredText();var unresolvedPresence=(ProfileTransferDocumentExcludedPresence)Byte();
                    if(unresolvedPresence is not (ProfileTransferDocumentExcludedPresence.Null or ProfileTransferDocumentExcludedPresence.Empty))throw Invalid();
                    return kind==ProfileTransferDocumentValueKind.UnresolvedHistoryLookup?ProfileTransferDocumentValue.UnresolvedHistory(category,unresolvedPresence):ProfileTransferDocumentValue.UnresolvedAsset(category,unresolvedPresence);
                case ProfileTransferDocumentValueKind.ArchiveHistoricalReference:
                    var relation=(ProfileTransferDocumentRelationKind)Byte();var alias=RequiredText();ValidateAlias(relation,alias);return ProfileTransferDocumentValue.ArchiveHistoricalReference(relation,alias);
                case ProfileTransferDocumentValueKind.List:
                    var items=new ProfileTransferDocumentValue[Count(MaximumTokens)];for(var i=0;i<items.Length;i++)items[i]=Node(depth+1);return ProfileTransferDocumentValue.List(items);
                case ProfileTransferDocumentValueKind.Object:
                    var fields=new ProfileTransferDocumentField[Count(MaximumTokens)];string? previous=null;
                    for(var i=0;i<fields.Length;i++){var name=RequiredText();if(previous is not null&&string.CompareOrdinal(previous,name)>=0)throw Invalid();fields[i]=new(name,Node(depth+1));previous=name;}
                    return ProfileTransferDocumentValue.Object(fields);
                default:throw Invalid();
            }
        }
        internal void End(){if(!remaining.IsEmpty)throw Invalid();}
    }
    // TASK SQL is observed separately from legacy JSON. Every byte reader below
    // is pure and runs only inside a pre-retained actual projection producer.
    public const int MaximumTaskPageBytes = 16 * 1024 * 1024;
    public const int MaximumTaskScalarBytes = 8 * 1024 * 1024;
    // Original TPTM0001 <=1MiB; this wire adds one derived marker per32 tables
    // and <=32 bytes of diagnostic/header observations.
    private const int MaximumTaskMetadataBytes = 1024 * 1024 + 64;
    private static readonly string[] TaskColumns =
    [ "id","title","notes","status","created_at_utc","updated_at_utc","due_at_utc","reminder_at_utc","completed_at_utc",
      "source_message_id","source_account_id","source_message_subject","source_sender","writeback_review_state","writeback_provider_account_id",
      "reminder_notified_at_utc","native_scheduled_at_utc","native_scheduled_for_utc","reminder_version","creation_operation_id",
      "source_account_incarnation_id","source_message_local_incarnation_token",LocalTaskReferenceIdentity.RowIncarnationColumn,"priority","list_id" ];
    private static readonly string[] RequiredTaskColumns = ["id","title","notes","status","created_at_utc","updated_at_utc"];
    private static readonly HashSet<string> NullableTaskColumns = new(StringComparer.Ordinal)
    { "due_at_utc","reminder_at_utc","completed_at_utc","source_message_id","source_account_id","source_message_subject","source_sender",
      "writeback_provider_account_id","reminder_notified_at_utc","native_scheduled_at_utc","native_scheduled_for_utc","reminder_version",
      "creation_operation_id","source_account_incarnation_id","source_message_local_incarnation_token",LocalTaskReferenceIdentity.RowIncarnationColumn,"list_id" };
    private static readonly string[] DerivedTaskTables =
    [ "local_tasks_fts","local_tasks_fts_data","local_tasks_fts_idx","local_tasks_fts_content","local_tasks_fts_docsize","local_tasks_fts_config" ];
    public static bool IsDerivedTaskTable(string exactName) => DerivedTaskTables.Contains(exactName,StringComparer.Ordinal);
    private static void ValidateTaskTable(ProfileLogicalSqlTable table)
    {
        if (table.Ordinal is <0 or >=32 || table.SchemaSha256.Length!=64 || table.SchemaSha256.Any(c=>!char.IsAsciiHexDigitLower(c)) ||
            table.Classification != ProfileLogicalSqlTableClass.Persisted || table.Columns.Count is <1 or >128) throw Invalid();
        var names=table.Columns.Select(c=>c.Name).ToArray();
        if (table.Name == "local_tasks")
        { if(names.Distinct(StringComparer.Ordinal).Count()!=names.Length || names.Any(n=>!TaskColumns.Contains(n,StringComparer.Ordinal)) || RequiredTaskColumns.Any(n=>!names.Contains(n,StringComparer.Ordinal)))throw UnsupportedTask(); }
        else if(table.Name == "local_task_metadata")
        { if(!names.Order(StringComparer.Ordinal).SequenceEqual(new[]{"key","value"}))throw UnsupportedTask(); }
        else if(table.Name == "local_task_lists")
        {
            if (!names.Order(StringComparer.Ordinal).SequenceEqual(LocalTaskListPolicy.StorageColumns.Order(StringComparer.Ordinal))) throw UnsupportedTask();
            foreach (var column in table.Columns)
                if (column.DeclaredType != LocalTaskListPolicy.StorageType(column.Name) || column.ReferencedTable is not null) throw Invalid();
        }
        else if(!IsDerivedTaskTable(table.Name))throw UnsupportedTask(); // Unknown physical tables never become raw transfer.
        if(table.Name is "local_tasks" or "local_task_metadata")
            foreach(var column in table.Columns)if(column.DeclaredType!="text" || column.ReferencedTable is not null)throw Invalid();
    }
    public static IReadOnlyList<ProfileTransferTaskSqlRow> ProjectTaskPage(ProfileTransferDocumentProjection owner,
        ProfileLogicalSqlTable actualObservedTable,ProfileLogicalSqlTextEncoding actualObservedEncoding,ReadOnlyMemory<byte> borrowedFrame,CancellationToken token) => owner.RunCapture(() =>
    {
        ValidateTaskTable(actualObservedTable); if(borrowedFrame.Length>MaximumTaskPageBytes)throw Invalid();
        var reader=new TaskPageReader(owner,borrowedFrame.Span,token);reader.Expect("TPLP0001"u8);
        if(reader.I32()!=actualObservedTable.Ordinal || !reader.SchemaHashEquals(actualObservedTable.SchemaSha256))throw Invalid();
        var page=reader.I64();var first=reader.I64();var count=reader.I32();
        if(page<0 || first<0 || count is <1 or >512 || first>2_000_000-count || reader.I32()!=actualObservedTable.Columns.Count ||
            reader.Boolean()!=actualObservedTable.HasSourceRowId)throw Invalid();
        var encoding=(ProfileLogicalSqlTextEncoding)reader.Byte();if(!Enum.IsDefined(encoding)||encoding!=actualObservedEncoding)throw Invalid();
        var rows=new List<ProfileTransferTaskSqlRow>(IsDerivedTaskTable(actualObservedTable.Name)?0:count);
        for(var row=0;row<count;row++)
        {
            token.ThrowIfCancellationRequested();long? rowId=actualObservedTable.HasSourceRowId?reader.I64():null;
            var fields=new List<ProfileTransferDocumentField>(actualObservedTable.Columns.Count);
            for(var column=0;column<actualObservedTable.Columns.Count;column++)
            {
                var name=actualObservedTable.Columns[column].Name;var kind=(ProfileLogicalSqlCellKind)reader.Byte();
                if(!Enum.IsDefined(kind))throw Invalid();
                if(IsDerivedTaskTable(actualObservedTable.Name))
                { reader.SkipCell(kind,encoding);continue; } // Explicit count/schema observation only, no engine blob admission.
                if(kind==ProfileLogicalSqlCellKind.Null)
                {
                    if(actualObservedTable.Name=="local_task_metadata" || !NullableTaskColumns.Contains(name))throw Invalid();
                    fields.Add(new(name,ProfileTransferDocumentValue.Null()));continue;
                }
                if (actualObservedTable.Name == "local_task_lists" && name == "revision")
                {
                    if (kind != ProfileLogicalSqlCellKind.Integer || reader.I64() <= 0) throw Invalid();
                    fields.Add(new(name, ProfileTransferDocumentValue.Excluded(LocalTaskReferenceIdentity.PortableBindingCategory,
                        ProfileTransferDocumentExcludedPresence.Present))); continue;
                }
                if(kind!=ProfileLogicalSqlCellKind.TextBytes)throw Invalid();
                var raw=reader.CellBytes();var binding=name is "reminder_version" or "source_account_incarnation_id" or "source_message_local_incarnation_token" or LocalTaskReferenceIdentity.RowIncarnationColumn;
                ProfileTransferDocumentValue value;
                if(binding)
                {
                    reader.ValidateText(raw,encoding);value=ProfileTransferDocumentValue.Excluded(TaskBindingCategory(name),
                        raw.IsEmpty?ProfileTransferDocumentExcludedPresence.Empty:ProfileTransferDocumentExcludedPresence.Present);
                }
                else value=ProfileTransferDocumentValue.String(reader.Text(raw,encoding));
                fields.Add(new(name,value));
            }
            if(IsDerivedTaskTable(actualObservedTable.Name))continue;
            var content=ProfileTransferDocumentValue.Object(fields);
            if(actualObservedTable.Name=="local_task_metadata")
            {
                var key=content.Fields.Single(f=>f.Name=="key").Value.Text;
                if(key is LocalTaskReferenceIdentity.StoreMetadataKey or LocalTaskReferenceIdentity.CounterMetadataKey)
                {
                    var value = content.Fields.Single(f => f.Name == "value").Value;
                    content = ProfileTransferDocumentValue.Object(content.Fields.Select(f => f.Name == "value"
                        ? new ProfileTransferDocumentField("value", ProfileTransferDocumentValue.Excluded(
                            LocalTaskReferenceIdentity.PortableBindingCategory, string.IsNullOrEmpty(value.Text)
                                ? ProfileTransferDocumentExcludedPresence.Empty : ProfileTransferDocumentExcludedPresence.Present)) : f).ToArray());
                }
                else if(key!="legacy-encrypted-json-v2-imported")throw UnsupportedTask(); // No arbitrary metadata/credential dictionary.
            }
            else
            {
                var account=content.Fields.SingleOrDefault(f=>f.Name=="source_account_id")?.Value.Text;
                content=ProfileTransferDocumentValue.Object(content.Fields.Select(f=>f.Name=="creation_operation_id" && f.Value.Kind==ProfileTransferDocumentValueKind.Text
                    ?new ProfileTransferDocumentField(f.Name,ProfileTransferDocumentValue.HistoricalRelation(new(ProfileTransferDocumentRelationKind.TaskCreationEpisode,
                        f.Value.Text!,"data/local-tasks.db",ProfileTransferDocumentRole.Current,"$/local_tasks/"+checked(first+row).ToString(CultureInfo.InvariantCulture)+"/creation_operation_id",account,null))) :f).ToArray());
            }
            var projected=new ProfileTransferTaskSqlRow(actualObservedTable.Name,page,checked(first+row),rowId,content);
            ValidateTaskRow(projected);rows.Add(projected);
        }
        reader.End();var result=Array.AsReadOnly(rows.ToArray());owner.RetainKnown(result);return result;
    });
    private ref struct TaskPageReader
    {
        private ReadOnlySpan<byte> remaining;private readonly ProfileTransferDocumentProjection owner;private readonly CancellationToken token;
        internal TaskPageReader(ProfileTransferDocumentProjection owner,ReadOnlySpan<byte> bytes,CancellationToken token)
        {this.owner=owner;remaining=bytes;this.token=token;}
        internal ReadOnlySpan<byte> Raw(int length)
        {token.ThrowIfCancellationRequested();if(length<0 || length>remaining.Length)throw Invalid();var result=remaining[..length];remaining=remaining[length..];return result;}
        internal void Expect(ReadOnlySpan<byte> magic){if(!Raw(magic.Length).SequenceEqual(magic))throw Invalid();}
        internal byte Byte()=>Raw(1)[0];internal int I32()=>BinaryPrimitives.ReadInt32LittleEndian(Raw(4));internal long I64()=>BinaryPrimitives.ReadInt64LittleEndian(Raw(8));
        internal bool Boolean()=>Byte() switch{0=>false,1=>true,_=>throw Invalid()};
        internal bool SchemaHashEquals(string expected)
        {var raw=Raw(64);for(var i=0;i<64;i++)if(raw[i]!=(byte)expected[i])return false;return true;}
        internal ReadOnlySpan<byte> CellBytes(){var count=I32();if(count>MaximumTaskScalarBytes)throw Invalid();return Raw(count);}
        internal void SkipCell(ProfileLogicalSqlCellKind kind,ProfileLogicalSqlTextEncoding encoding)
        {switch(kind){case ProfileLogicalSqlCellKind.Null:break;case ProfileLogicalSqlCellKind.Integer:case ProfileLogicalSqlCellKind.Real:I64();break;
          case ProfileLogicalSqlCellKind.TextBytes:ValidateText(CellBytes(),encoding);break;case ProfileLogicalSqlCellKind.Blob:CellBytes();break;default:throw Invalid();}}
        private static Encoding Encoding(ProfileLogicalSqlTextEncoding encoding)=>encoding switch
        {ProfileLogicalSqlTextEncoding.Utf8=>Utf8,ProfileLogicalSqlTextEncoding.Utf16LittleEndian=>new UnicodeEncoding(false,false,true),
         ProfileLogicalSqlTextEncoding.Utf16BigEndian=>new UnicodeEncoding(true,false,true),_=>throw Invalid()};
        internal void ValidateText(ReadOnlySpan<byte> bytes,ProfileLogicalSqlTextEncoding encoding){_ = Encoding(encoding).GetCharCount(bytes);}
        internal string Text(ReadOnlySpan<byte> bytes,ProfileLogicalSqlTextEncoding encoding)
        {
            var decoder=Encoding(encoding);var scratch=owner.Memory.AllocateCharacters(decoder.GetCharCount(bytes));string? known=null;Exception? first=null;
            try{var length=decoder.GetChars(bytes,scratch);known=new string(scratch,0,length);}
            catch(Exception error){first=error;owner.RecordBodyFailure(error);}
            finally{try{owner.Memory.RetireTemporary(scratch);}catch(Exception error){first??=error;}}
            if(first is not null)ExceptionDispatchInfo.Capture(first).Throw();return known!;
        }
        internal void End(){if(!remaining.IsEmpty)throw Invalid();}
    }
    public static ProfileTransferTaskSqlRow ResolveTaskHistoricalRelationships(ProfileTransferDocumentProjection owner,
        ProfileTransferTaskSqlRow row,Func<ProfileTransferDocumentRelationshipKey,string> actualScopedResolver) => owner.RunOutput(() =>
    {
        ValidateTaskRow(row);ArgumentNullException.ThrowIfNull(actualScopedResolver);
        var fields=row.Content.Fields.Select(f=>
        {
            if(f.Value.Kind!=ProfileTransferDocumentValueKind.HistoricalRelationship)return f;
            var actual=f.Value.Relationship!;var alias=actualScopedResolver(actual);ValidateAlias(actual.Kind,alias);
            return new ProfileTransferDocumentField(f.Name,ProfileTransferDocumentValue.ArchiveHistoricalReference(actual.Kind,alias));
        }).ToArray();
        var result=row with{Content=ProfileTransferDocumentValue.Object(fields)};ValidateTaskRow(result);owner.RetainKnown(result);return result;
    });
    private static void ValidateTaskRow(ProfileTransferTaskSqlRow row)
    {
        if(row.Table is not ("local_tasks" or "local_task_metadata" or "local_task_lists") || row.SourcePageOrdinal<0 || row.SourceRowOrdinal is <0 or >=2_000_000 ||
            row.Content.Kind!=ProfileTransferDocumentValueKind.Object)throw Invalid();
        var expected=row.Table=="local_tasks"?TaskColumns:row.Table=="local_task_lists"?LocalTaskListPolicy.StorageColumns.ToArray():new[]{"key","value"};
        var actualNames=row.Content.Fields.Select(f=>f.Name).ToArray();
        if(actualNames.Length!=actualNames.Distinct(StringComparer.Ordinal).Count() || !actualNames.SequenceEqual(actualNames.Order(StringComparer.Ordinal)) ||
            (row.Table=="local_tasks" ? actualNames.Any(n=>!TaskColumns.Contains(n,StringComparer.Ordinal)) || RequiredTaskColumns.Any(n=>!actualNames.Contains(n,StringComparer.Ordinal)) :
                !actualNames.SequenceEqual(expected.Order(StringComparer.Ordinal))))throw Invalid();
        foreach(var f in row.Content.Fields)
        {
            if(f.Value.Kind==ProfileTransferDocumentValueKind.Null)
            {if(row.Table=="local_task_metadata" || !NullableTaskColumns.Contains(f.Name))throw Invalid();continue;}
            if (row.Table == "local_task_lists" && f.Name == "revision")
            {
                if (f.Value.Kind != ProfileTransferDocumentValueKind.Excluded || f.Value.Text != LocalTaskReferenceIdentity.PortableBindingCategory ||
                    f.Value.ExcludedPresence != ProfileTransferDocumentExcludedPresence.Present) throw Invalid();
                continue;
            }
            if(f.Name is "reminder_version" or "source_account_incarnation_id" or "source_message_local_incarnation_token" or LocalTaskReferenceIdentity.RowIncarnationColumn)
            {
                if(f.Value.Kind!=ProfileTransferDocumentValueKind.Excluded || f.Value.Text!=TaskBindingCategory(f.Name) ||
                    f.Value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present))throw Invalid();continue;
            }
            if(row.Table == "local_task_metadata" && f.Name == "value" &&
                row.Content.Fields.Single(x => x.Name == "key").Value.Text is
                    LocalTaskReferenceIdentity.StoreMetadataKey or LocalTaskReferenceIdentity.CounterMetadataKey)
            {
                if(f.Value.Kind != ProfileTransferDocumentValueKind.Excluded ||
                    f.Value.Text != LocalTaskReferenceIdentity.PortableBindingCategory ||
                    f.Value.ExcludedPresence is not (ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
                continue;
            }
            if(f.Name=="creation_operation_id")
            {
                if(f.Value.Kind==ProfileTransferDocumentValueKind.HistoricalRelationship)
                {
                    var key=f.Value.Relationship!;if(key.Kind!=ProfileTransferDocumentRelationKind.TaskCreationEpisode || key.CapturedRelativeName!="data/local-tasks.db" ||
                        key.SourceRole!=ProfileTransferDocumentRole.Current || key.JsonPath!="$/local_tasks/"+row.SourceRowOrdinal.ToString(CultureInfo.InvariantCulture)+"/creation_operation_id" ||
                        key.ActualAccountContext!=row.Content.Fields.SingleOrDefault(x=>x.Name=="source_account_id")?.Value.Text || key.ActualRunContext is not null)throw Invalid();
                }
                else if(f.Value.Kind==ProfileTransferDocumentValueKind.ArchiveHistoricalReference && f.Value.HistoricalKind==ProfileTransferDocumentRelationKind.TaskCreationEpisode)
                    ValidateAlias(ProfileTransferDocumentRelationKind.TaskCreationEpisode,f.Value.Text!);
                else throw Invalid();continue;
            }
            if(f.Value.Kind!=ProfileTransferDocumentValueKind.Text || f.Value.Text is null || Utf8.GetByteCount(f.Value.Text)>3L*MaximumTaskScalarBytes/2)throw Invalid();
            if(f.Name=="priority" && !LocalTaskPriorityPolicy.TryParse(f.Value.Text,out _))throw Invalid();
            if(f.Name=="list_id" && !LocalTaskListPolicy.IsId(f.Value.Text))throw Invalid();
            if(row.Table=="local_task_lists" && (f.Name=="id" && !LocalTaskListPolicy.IsId(f.Value.Text) ||
                f.Name=="name" && !LocalTaskListPolicy.IsName(f.Value.Text)))throw Invalid();
        }
        if(row.Table=="local_task_metadata" && row.Content.Fields.Single(f=>f.Name=="key").Value.Text is not
            ("legacy-encrypted-json-v2-imported" or LocalTaskReferenceIdentity.StoreMetadataKey or LocalTaskReferenceIdentity.CounterMetadataKey))throw Invalid();
    }
    private static IEnumerable<WirePart> TaskRowParts(ProfileTransferTaskSqlRow row,CancellationToken token)
    {
        yield return new(6,Text:"TPTR0001");yield return new(3,Text:row.Table);yield return new(2,row.SourcePageOrdinal);yield return new(2,row.SourceRowOrdinal);
        yield return new(0,row.SourceRowId.HasValue?1:0);if(row.SourceRowId.HasValue)yield return new(2,row.SourceRowId.Value);
        foreach(var part in NodeParts(row.Content,token))yield return part;
    }
    public static long MeasureTaskRow(ProfileTransferTaskSqlRow row,CancellationToken token)
    {ValidateTaskRow(row);return MeasureParts(TaskRowParts(row,token),token);}
    public static Task WriteTaskRowStreamingAsync(ProfileTransferDocumentProjection owner,ProfileTransferTaskSqlRow row,
        Func<ReadOnlyMemory<byte>,CancellationToken,Task> copiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(copiedStageSink);
        return owner.ConsumeAsync(async()=>
        {
            ValidateTaskRow(row);var expected=MeasureParts(TaskRowParts(row,token),token);
            var writer=owner.RunOutput(()=>new CopiedWriter(owner.Memory.AllocateBytes(64*1024),copiedStageSink,token));owner.RetainKnown(new object[]{row,writer});
            foreach(var part in TaskRowParts(row,token))await writer.WriteAsync(part).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);if(writer.OfferedBytes!=expected)throw Invalid();
        });
    }
    // Task rows have a closed flat field grammar. Refuse provisional nested or
    // count-driven generic models before PortableReader allocates any nodes,
    // arrays, names or scalar strings; valid TPTR bytes and limits are unchanged.
    private static void PreflightTaskRowShape(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        var reader = new TaskRowShapeReader(bytes, token);
        reader.Expect("TPTR0001"u8);
        var table = reader.RequiredText();
        var tasks = TaskRowAsciiEquals(table, "local_tasks");
        var lists = TaskRowAsciiEquals(table, "local_task_lists");
        var metadata = TaskRowAsciiEquals(table, "local_task_metadata");
        if (!tasks && !lists && !metadata) throw Invalid();
        if (reader.I64() < 0 || reader.I64() is < 0 or >= 2_000_000) throw Invalid();
        if (reader.Boolean()) reader.I64(); // Signed nullable physical RowId is historical data.
        if ((ProfileTransferDocumentValueKind)reader.Byte() != ProfileTransferDocumentValueKind.Object) throw Invalid();
        var count = reader.I32();
        if (count < 0 || count > (tasks ? TaskColumns.Length : lists ? LocalTaskListPolicy.StorageColumns.Count : 2)) throw Invalid();
        uint seen = 0; ReadOnlySpan<byte> previous = default; bool lifetimeMetadata = false;
        for (var index = 0; index < count; index++)
        {
            var name = reader.RequiredText();
            if (index != 0 && previous.SequenceCompareTo(name) >= 0) throw Invalid();
            previous = name;
            var field = -1;
            if (tasks)
            {
                for (var known = 0; known < TaskColumns.Length; known++)
                    if (TaskRowAsciiEquals(name, TaskColumns[known])) { field = known; break; }
            }
            else if (lists)
            {
                for (var known = 0; known < LocalTaskListPolicy.StorageColumns.Count; known++)
                    if (TaskRowAsciiEquals(name, LocalTaskListPolicy.StorageColumns[known])) { field = known; break; }
            }
            else field = TaskRowAsciiEquals(name, "key") ? 0 : TaskRowAsciiEquals(name, "value") ? 1 : -1;
            if (field < 0 || (seen & (1u << field)) != 0) throw Invalid();
            seen |= 1u << field;
            var knownName = tasks ? TaskColumns[field] : lists ? LocalTaskListPolicy.StorageColumns[field] : field == 0 ? "key" : "value";
            var kind = (ProfileTransferDocumentValueKind)reader.Byte();
            if (kind == ProfileTransferDocumentValueKind.Null)
            {
                if (!tasks || !NullableTaskColumns.Contains(knownName)) throw Invalid();
                continue;
            }
            if (lists && knownName == "revision")
            {
                if (kind != ProfileTransferDocumentValueKind.Excluded ||
                    !TaskRowAsciiEquals(reader.RequiredText(), LocalTaskReferenceIdentity.PortableBindingCategory) ||
                    (ProfileTransferDocumentExcludedPresence)reader.Byte() != ProfileTransferDocumentExcludedPresence.Present) throw Invalid();
                continue;
            }
            if (tasks && knownName is "reminder_version" or "source_account_incarnation_id" or "source_message_local_incarnation_token" or LocalTaskReferenceIdentity.RowIncarnationColumn)
            {
                if (kind != ProfileTransferDocumentValueKind.Excluded ||
                    !TaskRowAsciiEquals(reader.RequiredText(), TaskBindingCategory(knownName)) ||
                    (ProfileTransferDocumentExcludedPresence)reader.Byte() is not
                        (ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
                continue;
            }
            if (tasks && knownName == "creation_operation_id")
            {
                // Source-facing HistoricalRelationship is never portable wire.
                // The existing writer/decoder permit only its resolved archive alias.
                if (kind != ProfileTransferDocumentValueKind.ArchiveHistoricalReference ||
                    (ProfileTransferDocumentRelationKind)reader.Byte() != ProfileTransferDocumentRelationKind.TaskCreationEpisode)
                    throw Invalid();
                TaskRowCreationAlias(reader.RequiredText());
                continue;
            }
            if (metadata && field == 1 && lifetimeMetadata)
            {
                if (kind != ProfileTransferDocumentValueKind.Excluded ||
                    !TaskRowAsciiEquals(reader.RequiredText(), LocalTaskReferenceIdentity.PortableBindingCategory) ||
                    (ProfileTransferDocumentExcludedPresence)reader.Byte() is not
                        (ProfileTransferDocumentExcludedPresence.Empty or ProfileTransferDocumentExcludedPresence.Present)) throw Invalid();
                continue;
            }
            if (kind != ProfileTransferDocumentValueKind.Text) throw Invalid();
            var text = reader.RequiredText();
            if (text.Length > 3L * MaximumTaskScalarBytes / 2) throw Invalid();
            if (metadata && field == 0)
            {
                lifetimeMetadata = TaskRowAsciiEquals(text, LocalTaskReferenceIdentity.StoreMetadataKey) ||
                    TaskRowAsciiEquals(text, LocalTaskReferenceIdentity.CounterMetadataKey);
                if (!lifetimeMetadata && !TaskRowAsciiEquals(text, "legacy-encrypted-json-v2-imported")) throw Invalid();
            }
        }
        if (tasks)
        {
            foreach (var required in RequiredTaskColumns)
            {
                var field = Array.IndexOf(TaskColumns, required);
                if (field < 0 || (seen & (1u << field)) == 0) throw Invalid();
            }
        }
        else if (seen != (lists ? 31u : 3u)) throw Invalid();
        reader.End();
    }
    private static string TaskBindingCategory(string name) => name switch
    {
        "reminder_version" => "NativeNotificationScheduleBinding",
        LocalTaskReferenceIdentity.RowIncarnationColumn => LocalTaskReferenceIdentity.PortableBindingCategory,
        _ => "SourceAccountMessageIncarnationBinding"
    };
    private static bool TaskRowAsciiEquals(ReadOnlySpan<byte> bytes, string expected)
    {
        if (bytes.Length != expected.Length) return false;
        for (var index = 0; index < expected.Length; index++)
            if (bytes[index] != expected[index]) return false;
        return true;
    }
    private static void TaskRowCreationAlias(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> prefix = "archive-history/TaskCreationEpisode/"u8;
        if (!bytes.StartsWith(prefix)) throw Invalid();
        var ordinalBytes = bytes[prefix.Length..];
        if (ordinalBytes.IsEmpty || ordinalBytes[0] == '0') throw Invalid();
        long ordinal = 0;
        foreach (var value in ordinalBytes)
        {
            var digit = value - '0';
            if (digit is < 0 or > 9 || ordinal > (long.MaxValue - digit) / 10) throw Invalid();
            ordinal = checked(10 * ordinal + digit);
        }
        if (ordinal <= 0) throw Invalid();
    }
    private ref struct TaskRowShapeReader(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        private ReadOnlySpan<byte> remaining = bytes;
        private ReadOnlySpan<byte> Take(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count < 0 || count > remaining.Length) throw Invalid();
            var value = remaining[..count]; remaining = remaining[count..]; return value;
        }
        internal void Expect(ReadOnlySpan<byte> expected) { if (!Take(expected.Length).SequenceEqual(expected)) throw Invalid(); }
        internal byte Byte() => Take(1)[0];
        internal int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal long I64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal bool Boolean() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid() };
        internal ReadOnlySpan<byte> RequiredText()
        {
            var count = I32();
            if (count < 0 || count > MaximumSourceBytes) throw Invalid();
            var value = Take(count); _ = Utf8.GetCharCount(value); return value;
        }
        internal void End() { if (!remaining.IsEmpty) throw Invalid(); }
    }

    public static ProfileTransferTaskSqlRow DecodeTaskRow(ProfileTransferDocumentProjection owner,ReadOnlyMemory<byte> borrowedBytes,CancellationToken token)=>owner.RunOutput(()=>
    {
        PreflightTaskRowShape(borrowedBytes.Span,token);
        var reader=new PortableReader(owner,borrowedBytes.Span,token);reader.Expect("TPTR0001"u8);var table=reader.RequiredText();var page=reader.I64();var ordinal=reader.I64();
        long? rowId=reader.Boolean()?reader.I64():null;var result=new ProfileTransferTaskSqlRow(table,page,ordinal,rowId,reader.Node(0));reader.End();ValidateTaskRow(result);owner.RetainKnown(result);return result;
    });
    private static ProfileTransferTaskSqlMetadata SnapshotTaskMetadata(ProfileTransferTaskSqlMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return metadata with { Schema=Array.AsReadOnly(metadata.Schema.ToArray()),
            Tables=Array.AsReadOnly(metadata.Tables.Select(t=>t with{Columns=Array.AsReadOnly(t.Columns.ToArray())}).ToArray()) };
    }
    public static ProfileTransferTaskSqlMetadata ProjectTaskMetadata(ProfileTransferDocumentProjection owner,ProfileTransferTaskSqlMetadata actualMetadata)
        =>owner.RunOutput(()=>{var result=SnapshotTaskMetadata(actualMetadata);ValidateTaskMetadata(result);owner.RetainKnown(result);return result;});
    private static void ValidateTaskMetadata(ProfileTransferTaskSqlMetadata m)
    {
        if(m.ReadState>3 || m.Fault is >7 || m.StoragePresence>3 || m.TextEncoding is >2 || m.UserVersion is <int.MinValue or >int.MaxValue ||
            m.Schema.Count>256 || m.Tables.Count>32 || m.SourceRetirementFailureCount<0 ||
            !Enum.IsDefined(m.SourceFirstFailurePresence) || m.SourceFirstFailurePresence is not (ProfileTransferDocumentExcludedPresence.Absent or ProfileTransferDocumentExcludedPresence.Present) ||
            (m.ReadState==3)!=m.SourceReadCommitWasActuallyKnown || m.ReadState==3&&(m.Fault is not null||m.StoragePresence!=2||m.TextEncoding is null||m.UserVersion is null) ||
            m.ReadState!=3&&m.ReadState!=0&&m.Fault is null || m.ReadState==0&&(m.Fault is not null||m.TextEncoding is not null||m.UserVersion is not null||m.Schema.Count!=0||m.Tables.Count!=0) ||
            m.StoragePresence==1&&m.ReadState!=0)throw Invalid();
        var knownSchemaNames=new HashSet<string>(DerivedTaskTables,StringComparer.Ordinal)
        {"local_tasks","local_task_metadata","ix_local_tasks_active_due","ix_local_tasks_pending_reminder","ix_local_tasks_native_reminder",
         "ux_local_tasks_creation_operation", LocalTaskReferenceIdentity.IncarnationIndex,
         "sqlite_autoindex_local_tasks_1","sqlite_autoindex_local_task_metadata_1",
         "local_task_lists","sqlite_autoindex_local_task_lists_1","ux_local_task_lists_name"};
        string? previous=null;
        foreach(var schema in m.Schema)
        {
            if(!knownSchemaNames.Contains(schema.Name) || schema.Kind is not ("table" or "index"))throw UnsupportedTask();
            if(!knownSchemaNames.Contains(schema.Name) || schema.Kind is not ("table" or "index") ||
                schema.Table is not ("local_tasks" or "local_task_metadata" or "local_task_lists")&&!IsDerivedTaskTable(schema.Table) || schema.SourceRootPageObservation<0 ||
                previous is not null&&string.CompareOrdinal(previous,schema.Name)>=0 || Utf8.GetByteCount(schema.HistoricalSql??"")>1024*1024)throw Invalid();
            if(schema.Kind=="table"&&schema.Name!=schema.Table)throw Invalid();previous=schema.Name;
        }
        previous=null;long rows=0,bytes=0;
        for(var ordinal=0;ordinal<m.Tables.Count;ordinal++)
        {
            var table=m.Tables[ordinal];
            if(table.Name is not ("local_tasks" or "local_task_metadata" or "local_task_lists")&&!IsDerivedTaskTable(table.Name))throw UnsupportedTask();
            if(table.SourceTableOrdinal!=ordinal || table.Name is not ("local_tasks" or "local_task_metadata" or "local_task_lists")&&!IsDerivedTaskTable(table.Name) ||
                table.PhysicalKind is not ("table" or "virtual" or "shadow") || table.SourceSchemaSha256.Length!=64||table.SourceSchemaSha256.Any(c=>!char.IsAsciiHexDigitLower(c)) ||
                previous is not null&&string.CompareOrdinal(previous,table.Name)>=0 || table.ObservationState>2 || table.Columns.Count is <1 or >128 ||
                table.DerivedSourcePayloadStructurallyExcluded!=IsDerivedTaskTable(table.Name) || table.ObservedRowCount<0 || table.ObservedRawBytes<0 ||
                table.DeliveredRowCount<0||table.DeliveredRowCount>table.ObservedRowCount||table.DeliveredPageCount<0||table.DeliveredPageCount>table.DeliveredRowCount||
                table.DeliveredEncodedBytes<0||table.DirectBlobCarrierCount!=0||table.SerializedOrInlineCarrierCount!=0 ||
                table.SourceDeliveredPageSequenceSha256 is {} digest&&(digest.Length!=64||digest.Any(c=>!char.IsAsciiHexDigitLower(c))))throw Invalid();
            if(table.ObservationState==0&&(table.ObservedRowCount!=0||table.ObservedRawBytes!=0||table.DeliveredRowCount!=0||table.DeliveredPageCount!=0||table.DeliveredEncodedBytes!=0||table.SourceDeliveredPageSequenceSha256 is not null) ||
                table.ObservationState==2&&(table.DeliveredRowCount!=table.ObservedRowCount||table.SourceDeliveredPageSequenceSha256 is null) ||
                m.ReadState==3&&(table.ObservationState!=2||(table.DeliveredRowCount==0)!=(table.DeliveredPageCount==0)))throw Invalid();
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var column in table.Columns)
                if(!names.Add(column.Name) || column.Name.Length is <1 or >128 || column.Name.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='_') ||
                    column.DeclaredType.ToLowerInvariant() is not ("" or "text" or "integer" or "real" or "blob") || column.PrimaryKeyOrder<0 || column.Hidden is <0 or >3 ||
                    Utf8.GetByteCount(column.DefaultSql??"")>1024*1024)throw Invalid();
            if(table.Name=="local_tasks"&&(!names.IsSubsetOf(TaskColumns)||RequiredTaskColumns.Any(n=>!names.Contains(n))) || table.Name=="local_task_metadata"&&!names.SetEquals(new[]{"key","value"}))throw UnsupportedTask();
            if (table.Name == "local_task_lists")
            {
                if (!names.SetEquals(LocalTaskListPolicy.StorageColumns)) throw UnsupportedTask();
                foreach (var column in table.Columns)
                    if (!column.DeclaredType.Equals(LocalTaskListPolicy.StorageType(column.Name), StringComparison.OrdinalIgnoreCase) ||
                        column.Hidden != 0 || !column.NotNull) throw Invalid();
            }
            if(table.Name is "local_tasks" or "local_task_metadata")
                foreach(var column in table.Columns)if(!column.DeclaredType.Equals("TEXT",StringComparison.OrdinalIgnoreCase)||column.Hidden!=0 ||
                    column.NotNull!=(table.Name=="local_task_metadata"||!NullableTaskColumns.Contains(column.Name)))throw Invalid();
            if(!m.Schema.Any(s=>s.Kind=="table"&&s.Name==table.Name))throw Invalid();
            rows=checked(rows+table.ObservedRowCount);bytes=checked(bytes+table.DeliveredEncodedBytes);previous=table.Name;
        }
        if(rows>2_000_000 || bytes>256L*1024*1024 || m.ReadState==3&&(!m.Tables.Any(t=>t.Name=="local_tasks")||!m.Tables.Any(t=>t.Name=="local_task_metadata")||
            m.Tables.Count!=m.Schema.Count(s=>s.Kind=="table")))throw Invalid();
    }
    private static IEnumerable<WirePart> TaskMetadataParts(ProfileTransferTaskSqlMetadata m,CancellationToken token)
    {
        yield return new(6,Text:"TPTD0001");yield return new(0,m.ReadState);yield return new(0,m.Fault??255);yield return new(0,m.StoragePresence);yield return new(0,m.TextEncoding??255);
        yield return new(0,m.SourceReadCommitWasActuallyKnown?1:0);yield return new(0,m.UserVersion.HasValue?1:0);yield return new(2,m.UserVersion??0);
        yield return new(0,(byte)m.SourceFirstFailurePresence);yield return new(1,m.SourceRetirementFailureCount);yield return new(1,m.Schema.Count);
        foreach(var s in m.Schema)
        {token.ThrowIfCancellationRequested();yield return new(3,Text:s.Name);yield return new(3,Text:s.Kind);yield return new(3,Text:s.Table);yield return new(2,s.SourceRootPageObservation);yield return new(3,Text:s.HistoricalSql);}
        yield return new(1,m.Tables.Count);
        foreach(var table in m.Tables)
        {
            token.ThrowIfCancellationRequested();yield return new(1,table.SourceTableOrdinal);yield return new(3,Text:table.Name);yield return new(3,Text:table.PhysicalKind);yield return new(3,Text:table.SourceSchemaSha256);
            yield return new(0,table.HasSourceRowId?1:0);yield return new(0,table.ObservationState);yield return new(0,table.DerivedSourcePayloadStructurallyExcluded?1:0);yield return new(1,table.Columns.Count);
            foreach(var column in table.Columns)
            {yield return new(3,Text:column.Name);yield return new(3,Text:column.DeclaredType);yield return new(1,column.PrimaryKeyOrder);yield return new(0,column.NotNull?1:0);yield return new(1,column.Hidden);yield return new(3,Text:column.DefaultSql);}
            yield return new(2,table.ObservedRowCount);yield return new(2,table.ObservedRawBytes);yield return new(2,table.DeliveredRowCount);yield return new(2,table.DeliveredPageCount);
            yield return new(2,table.DeliveredEncodedBytes);yield return new(2,table.DirectBlobCarrierCount);yield return new(2,table.SerializedOrInlineCarrierCount);yield return new(3,Text:table.SourceDeliveredPageSequenceSha256);
        }
    }
    public static long MeasureTaskMetadata(ProfileTransferTaskSqlMetadata metadata,CancellationToken token)
    {var actual=SnapshotTaskMetadata(metadata);ValidateTaskMetadata(actual);var length=MeasureParts(TaskMetadataParts(actual,token),token);if(length>MaximumTaskMetadataBytes)throw Invalid();return length;}
    public static Task WriteTaskMetadataStreamingAsync(ProfileTransferDocumentProjection owner,ProfileTransferTaskSqlMetadata metadata,
        Func<ReadOnlyMemory<byte>,CancellationToken,Task> copiedStageSink,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(copiedStageSink);var actual=owner.RunOutput(()=>SnapshotTaskMetadata(metadata));
        return owner.ConsumeAsync(async()=>
        {
            ValidateTaskMetadata(actual);var expected=MeasureParts(TaskMetadataParts(actual,token),token);if(expected>MaximumTaskMetadataBytes)throw Invalid();
            var writer=owner.RunOutput(()=>new CopiedWriter(owner.Memory.AllocateBytes(64*1024),copiedStageSink,token));owner.RetainKnown(new object[]{actual,writer});
            foreach(var part in TaskMetadataParts(actual,token))await writer.WriteAsync(part).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);if(writer.OfferedBytes!=expected)throw Invalid();
        });
    }
    public static ProfileTransferTaskSqlMetadata DecodeTaskMetadata(ProfileTransferDocumentProjection owner,ReadOnlyMemory<byte> borrowedBytes,CancellationToken token)=>owner.RunOutput(()=>
    {
        if(borrowedBytes.Length>MaximumTaskMetadataBytes)throw Invalid();var r=new PortableReader(owner,borrowedBytes.Span,token);r.Expect("TPTD0001"u8);
        var state=r.Byte();var fault=r.Byte();var presence=r.Byte();var encoding=r.Byte();var committed=r.Boolean();var hasVersion=r.Boolean();var version=r.I64();
        if(!hasVersion&&version!=0)throw Invalid();var diagnostic=(ProfileTransferDocumentExcludedPresence)r.Byte();var retirementCount=r.I32();
        var schema=new ProfileTransferTaskSqlSchemaObject[r.Count(256)];for(var i=0;i<schema.Length;i++)schema[i]=new(r.RequiredText(),r.RequiredText(),r.RequiredText(),r.I64(),r.Text());
        var tables=new ProfileTransferTaskSqlTableObservation[r.Count(32)];
        for(var i=0;i<tables.Length;i++)
        {
            var ordinal=r.I32();var name=r.RequiredText();var physical=r.RequiredText();var sha=r.RequiredText();var rowId=r.Boolean();var observed=r.Byte();var derived=r.Boolean();
            var columns=new ProfileTransferTaskSqlColumn[r.Count(128)];for(var c=0;c<columns.Length;c++)columns[c]=new(r.RequiredText(),r.RequiredText(),r.I32(),r.Boolean(),r.I32(),r.Text());
            tables[i]=new(ordinal,name,physical,sha,rowId,observed,Array.AsReadOnly(columns),r.I64(),r.I64(),r.I64(),r.I64(),r.I64(),r.I64(),r.I64(),r.Text(),derived);
        }
        var result=new ProfileTransferTaskSqlMetadata(state,fault==255?null:fault,presence,encoding==255?null:encoding,hasVersion?version:null,committed,
            Array.AsReadOnly(schema),Array.AsReadOnly(tables),diagnostic,retirementCount);r.End();ValidateTaskMetadata(result);owner.RetainKnown(result);return result;
    });
    private static ProfileTransferTaskUnsupportedSchemaException UnsupportedTask()=>new();
}
// Diagnostic classification only. No data exception proves source origin or
// physical retirement; issuance is private to this closed portable policy.
public sealed class ProfileTransferTaskUnsupportedSchemaException:InvalidOperationException
{ internal ProfileTransferTaskUnsupportedSchemaException():base("The observed task source shape has no portable policy."){} }
