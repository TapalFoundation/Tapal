// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Innvt.Framework.Abstractions.Persistence;
using Innvt.Framework.Abstractions.Recovery;
using Tapal.Data.Store;
using Tapal.Platform;
using Tapal.Core.Contracts;

namespace Tapal.App.Services;

internal enum SettingsNotificationActionKind { None, Apply, Reset, Load, CancelPreview }
internal enum SettingsNotificationRawField
{
    NotificationBadgeMode, NotificationPrivacyMode, NotificationFocusMode,
    NotificationQuietHoursEnabled, NotificationQuietHoursStart, NotificationQuietHoursEnd,
    NotifyPriorityPeople, NotifyFollowUps, NotifyCleanupSummaries, NotifyTransactions,
    NotifyNewslettersAndPromotions, NotifyAccountHealth, NotifySendAndDraftFailures,
    NotifySecurityAlerts, NotifyDailyBrief, DraftNotificationSound
}

// Every field is the App's exact entered value. Invalid/nullable clock text is
// preserved; the ordinary preference service alone normalizes submitted policy.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsNotificationRawFields(
    [property: JsonRequired] string? BadgeMode,
    [property: JsonRequired] string? PrivacyMode,
    [property: JsonRequired] string? FocusMode,
    [property: JsonRequired] bool QuietHoursEnabled,
    [property: JsonRequired] string? QuietHoursStart,
    [property: JsonRequired] string? QuietHoursEnd,
    [property: JsonRequired] bool NotifyPriorityPeople,
    [property: JsonRequired] bool NotifyFollowUps,
    [property: JsonRequired] bool NotifyCleanupSummaries,
    [property: JsonRequired] bool NotifyTransactions,
    [property: JsonRequired] bool NotifyNewslettersAndPromotions,
    [property: JsonRequired] bool NotifyAccountHealth,
    [property: JsonRequired] bool NotifySendAndDraftFailures,
    [property: JsonRequired] bool NotifySecurityAlerts,
    [property: JsonRequired] bool NotifyDailyBrief,
    [property: JsonRequired] int SoundMode,
    [property: JsonRequired] string? SoundAssetName);

// Latest request for each actual field. Requested text is kept even when an
// observer refuses/throws before its backing store. This is not a saved receipt.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsNotificationRawIngress(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] SettingsNotificationRawField Field,
    [property: JsonRequired] string? RequestedText,
    [property: JsonRequired] bool? RequestedFlag,
    [property: JsonRequired] int? RequestedSoundMode,
    [property: JsonRequired] string? RequestedSoundAssetName,
    [property: JsonRequired] SettingsNotificationRawFields BackingBefore,
    [property: JsonRequired] SettingsNotificationRawFields BackingAfter,
    [property: JsonRequired] bool FieldStored,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown);

// A returned policy/boolean is a historical description, never an ACK or an
// asset grant. Original Tasks, results, exceptions and cleanup stay in the VM.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsNotificationActionObservation(
    [property: JsonRequired] long HistoricalOrdinal,
    [property: JsonRequired] SettingsNotificationActionKind Kind,
    [property: JsonRequired] SettingsNotificationRawFields RequestedRaw,
    [property: JsonRequired] SettingsNotificationRawFields? BodyBackingRaw,
    [property: JsonRequired] bool BodyEntered,
    [property: JsonRequired] bool RefusedBeforeBody,
    [property: JsonRequired] SettingsNotificationRawFields? ReturnedPolicy,
    [property: JsonRequired] bool ReturnObserved,
    [property: JsonRequired] bool FailedUnknown,
    [property: JsonRequired] bool? SoundValidationReturned,
    [property: JsonRequired] bool? BadgeReturned,
    [property: JsonRequired] bool? MailReminderReturned,
    [property: JsonRequired] bool? TaskReminderReturned,
    [property: JsonRequired] bool ManagedWriterRetirementRequired,
    [property: JsonRequired] bool ManagedWriterRetirementObserved);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsNotificationUnfinishedInput(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] string? SettingsSection,
    [property: JsonRequired] SettingsIdentitySelectedAccount? SelectedAccount,
    [property: JsonRequired] SettingsNotificationRawFields Raw,
    [property: JsonRequired] IReadOnlyList<SettingsNotificationRawIngress> RawIngress,
    [property: JsonRequired] SettingsNotificationRawFields? OriginalReturnedPolicy,
    [property: JsonRequired] SettingsNotificationRawFields? LatestReturnedPolicy,
    [property: JsonRequired] bool SavedPolicyWasRecovered,
    [property: JsonRequired] bool ViewReceiptNeededReload,
    [property: JsonRequired] bool NativeObservationNeededReview,
    [property: JsonRequired] bool PermissionRequestOutcomeUncertain,
    [property: JsonRequired] SettingsNotificationActionKind SubmissionKind,
    [property: JsonRequired] IReadOnlyList<SettingsNotificationActionObservation> ActionObservations);

internal static class SettingsNotificationUnfinishedWorkContract
{
    internal const string FileName = "settings-notification-unfinished-work.json";
    internal const string CanonicalKey = FileName;
    internal const string EncryptionKeyName = "tapal.settings-notification-unfinished-work.key.v1";
    internal const string EncryptionContext = "Tapal.SettingsNotificationUnfinishedWork.v1";
    internal const int MaximumEncryptedFileBytes = 3 * 1024 * 1024;
    internal const int MaximumPayloadUtf8Bytes = 2 * 1024 * 1024;
    internal const int MaximumActionDescriptions = 32;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static FormRecoveryPayload<SettingsNotificationUnfinishedInput> Capture(
        FormRecoveryPayload<SettingsNotificationUnfinishedInput> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.HistoricalInputVersion <= 0 || source.HistoricalSubmissionVersion < 0 ||
            source.Submissions is null || source.Submissions.Count > MaximumActionDescriptions) throw Unsupported();
        var raw = CaptureInput(source.ImmutableRawInput);
        var submissions = new FormSubmittedInput<SettingsNotificationUnfinishedInput>[source.Submissions.Count];
        for (var i = 0; i < submissions.Length; i++)
        {
            var item = source.Submissions[i];
            if (item is null || item.HistoricalActionOrdinal <= 0 || item.HistoricalInputVersion <= 0 ||
                !Enum.IsDefined(item.Description)) throw Unsupported();
            submissions[i] = new(CaptureInput(item.ImmutableInput), item.HistoricalInputVersion,
                item.HistoricalActionOrdinal, item.Description);
        }
        return new(raw, source.HistoricalInputVersion, source.HistoricalSubmissionVersion, Array.AsReadOnly(submissions));
    }

    internal static SettingsNotificationUnfinishedInput CaptureInput(SettingsNotificationUnfinishedInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.SchemaVersion != 1 || !Enum.IsDefined(input.SubmissionKind) ||
            input.ActionObservations is null || input.ActionObservations.Count > MaximumActionDescriptions ||
            input.RawIngress is null || input.RawIngress.Count > 16) throw Unsupported();
        CheckText(input.SettingsSection);
        var account = input.SelectedAccount;
        if (account is not null)
        {
            CheckText(account.AccountId); CheckText(account.AccountIncarnationId); CheckText(account.Name);
            CheckText(account.Provider); CheckText(account.Address);
            account = account with { };
        }
        var observations = new SettingsNotificationActionObservation[input.ActionObservations.Count];
        long prior = 0;
        for (var i = 0; i < observations.Length; i++)
        {
            var item = input.ActionObservations[i];
            if (item is null || item.HistoricalOrdinal <= prior || !Enum.IsDefined(item.Kind) ||
                item.Kind == SettingsNotificationActionKind.None ||
                item.ManagedWriterRetirementObserved && !item.ManagedWriterRetirementRequired ||
                item.ManagedWriterRetirementRequired && (!item.BodyEntered || item.RefusedBeforeBody ||
                    item.Kind is not (SettingsNotificationActionKind.Load or SettingsNotificationActionKind.Apply or SettingsNotificationActionKind.Reset))) throw Unsupported();
            prior = item.HistoricalOrdinal;
            observations[i] = item with { RequestedRaw = CaptureRaw(item.RequestedRaw),
                BodyBackingRaw = item.BodyBackingRaw is null ? null : CaptureRaw(item.BodyBackingRaw),
                ReturnedPolicy = item.ReturnedPolicy is null ? null : CaptureRaw(item.ReturnedPolicy) };
        }
        var ingress = new SettingsNotificationRawIngress[input.RawIngress.Count];
        var fields = new HashSet<SettingsNotificationRawField>(); long priorIngress = 0;
        for (var i = 0; i < ingress.Length; i++)
        {
            var item = input.RawIngress[i];
            if (item is null || !Enum.IsDefined(item.Field) || !fields.Add(item.Field) ||
                item.HistoricalOrdinal <= priorIngress) throw Unsupported();
            priorIngress = item.HistoricalOrdinal;
            CheckText(item.RequestedText); CheckText(item.RequestedSoundAssetName);
            var text = item.Field is SettingsNotificationRawField.NotificationBadgeMode or SettingsNotificationRawField.NotificationPrivacyMode or
                SettingsNotificationRawField.NotificationFocusMode or SettingsNotificationRawField.NotificationQuietHoursStart or SettingsNotificationRawField.NotificationQuietHoursEnd;
            var sound = item.Field == SettingsNotificationRawField.DraftNotificationSound;
            if (text && (item.RequestedFlag is not null || item.RequestedSoundMode is not null || item.RequestedSoundAssetName is not null) ||
                sound && (item.RequestedFlag is not null || item.RequestedText is not null || item.RequestedSoundMode is null) ||
                !text && !sound && (item.RequestedFlag is null || item.RequestedText is not null || item.RequestedSoundMode is not null || item.RequestedSoundAssetName is not null)) throw Unsupported();
            ingress[i] = item with { BackingBefore = CaptureRaw(item.BackingBefore), BackingAfter = CaptureRaw(item.BackingAfter) };
            _ = CaptureRaw(ApplyRequestedField(ingress[i].BackingBefore, ingress[i]));
        }
        return input with { SelectedAccount = account, Raw = CaptureRaw(input.Raw),
            OriginalReturnedPolicy = input.OriginalReturnedPolicy is null ? null : CaptureRaw(input.OriginalReturnedPolicy),
            LatestReturnedPolicy = input.LatestReturnedPolicy is null ? null : CaptureRaw(input.LatestReturnedPolicy),
            ActionObservations = Array.AsReadOnly(observations), RawIngress = Array.AsReadOnly(ingress) };
    }

    internal static SettingsNotificationRawFields ApplyRequestedField(SettingsNotificationRawFields raw, SettingsNotificationRawIngress request) => request.Field switch
    {
        SettingsNotificationRawField.NotificationBadgeMode => raw with { BadgeMode = request.RequestedText },
        SettingsNotificationRawField.NotificationPrivacyMode => raw with { PrivacyMode = request.RequestedText },
        SettingsNotificationRawField.NotificationFocusMode => raw with { FocusMode = request.RequestedText },
        SettingsNotificationRawField.NotificationQuietHoursStart => raw with { QuietHoursStart = request.RequestedText },
        SettingsNotificationRawField.NotificationQuietHoursEnd => raw with { QuietHoursEnd = request.RequestedText },
        SettingsNotificationRawField.NotificationQuietHoursEnabled => raw with { QuietHoursEnabled = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyPriorityPeople => raw with { NotifyPriorityPeople = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyFollowUps => raw with { NotifyFollowUps = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyCleanupSummaries => raw with { NotifyCleanupSummaries = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyTransactions => raw with { NotifyTransactions = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyNewslettersAndPromotions => raw with { NotifyNewslettersAndPromotions = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyAccountHealth => raw with { NotifyAccountHealth = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifySendAndDraftFailures => raw with { NotifySendAndDraftFailures = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifySecurityAlerts => raw with { NotifySecurityAlerts = request.RequestedFlag!.Value },
        SettingsNotificationRawField.NotifyDailyBrief => raw with { NotifyDailyBrief = request.RequestedFlag!.Value },
        SettingsNotificationRawField.DraftNotificationSound => raw with { SoundMode = request.RequestedSoundMode!.Value, SoundAssetName = request.RequestedSoundAssetName },
        _ => throw Unsupported()
    };

    internal static SettingsNotificationRawFields CaptureRaw(SettingsNotificationRawFields raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        CheckText(raw.BadgeMode); CheckText(raw.PrivacyMode); CheckText(raw.FocusMode);
        CheckText(raw.QuietHoursStart); CheckText(raw.QuietHoursEnd); CheckText(raw.SoundAssetName);
        // Descriptors cannot deserialize a path, stream, permission, import
        // capability or native grant. Imported filenames remain opaque claims.
        if (raw.SoundMode is < 0 or > (int)NotificationSoundMode.Imported ||
            raw.SoundMode != (int)NotificationSoundMode.Imported && raw.SoundAssetName is not null ||
            raw.SoundMode == (int)NotificationSoundMode.Imported &&
                new NotificationSoundSelection(NotificationSoundMode.Imported, raw.SoundAssetName).IsValid == false)
            throw Unsupported();
        return raw with { };
    }

    internal static SettingsNotificationRawFields Describe(NotificationPreferences policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var sound = policy.Sound ?? NotificationSoundSelection.System;
        return CaptureRaw(new(policy.BadgeMode, policy.PrivacyMode, policy.FocusMode, policy.QuietHoursEnabled,
            policy.QuietHoursStart, policy.QuietHoursEnd, policy.NotifyPriorityPeople, policy.NotifyFollowUps,
            policy.NotifyCleanupSummaries, policy.NotifyTransactions, policy.NotifyNewslettersAndPromotions,
            policy.NotifyAccountHealth, policy.NotifySendAndDraftFailures, policy.NotifySecurityAlerts,
            policy.NotifyDailyBrief, (int)sound.Mode, sound.AssetName));
    }
    private static void CheckText(string? text)
    {
        if (text is null) return;
        if (text.Length > 16_384) throw Unsupported();
        try { _ = StrictUtf8.GetByteCount(text); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("Keep the original notification input; its text is unsupported.", error); }
    }
    private static InvalidDataException Unsupported() => new("Keep the original notification input and document; its recovery format or capacity is unsupported.");
}

internal static class SettingsNotificationUnfinishedWorkDocumentCodec
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true, MaxDepth = 24
    };
    internal const int SchemaVersion = ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<SettingsNotificationUnfinishedInput>>.SchemaVersion;
    internal static ConditionalPrivateJsonDocumentCodec<FormRecoveryPayload<SettingsNotificationUnfinishedInput>> Codec { get; } = new(
        SettingsNotificationUnfinishedWorkContract.Capture,
        static source => AppJsonSerializer.EncodeCapturedDocument(source, SettingsNotificationUnfinishedWorkContract.Capture,
            Options, SettingsNotificationUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        static bytes => AppJsonSerializer.DecodeCapturedDocument<FormRecoveryPayload<SettingsNotificationUnfinishedInput>>(bytes, SettingsNotificationUnfinishedWorkContract.Capture,
            Options, SettingsNotificationUnfinishedWorkContract.MaximumPayloadUtf8Bytes),
        SettingsNotificationUnfinishedWorkContract.MaximumPayloadUtf8Bytes,
        static options => AppJsonSerializer.TypeInfo<ConditionalPrivateJsonDocument>(options),
        static options => AppJsonSerializer.TypeInfo<EncryptedPrivateJsonDocument>(options));
    internal static bool EquivalentPayload(FormRecoveryPayload<SettingsNotificationUnfinishedInput> a,
        FormRecoveryPayload<SettingsNotificationUnfinishedInput> b)
    {
        var left = AppJsonSerializer.EncodeCapturedDocument(a, SettingsNotificationUnfinishedWorkContract.Capture,
            Options, SettingsNotificationUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
        try
        {
            var right = AppJsonSerializer.EncodeCapturedDocument(b, SettingsNotificationUnfinishedWorkContract.Capture,
                Options, SettingsNotificationUnfinishedWorkContract.MaximumPayloadUtf8Bytes);
            try { return left.AsSpan().SequenceEqual(right); }
            finally { Array.Clear(right); }
        }
        finally { Array.Clear(left); }
    }
}

public sealed class SettingsNotificationUnfinishedWorkService
{
    private readonly EncryptedPrivateJsonFileStore.ConditionalDocument<FormRecoveryPayload<SettingsNotificationUnfinishedInput>> conditional;
    public SettingsNotificationUnfinishedWorkService(IPlatformServices platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var file = new EncryptedPrivateJsonFileStore(platform,
            Path.Combine(platform.Paths.ConfigDirectory, SettingsNotificationUnfinishedWorkContract.FileName),
            SettingsNotificationUnfinishedWorkContract.EncryptionKeyName, SettingsNotificationUnfinishedWorkContract.EncryptionContext, this);
        conditional = file.CreateConditionalDocument(this, SettingsNotificationUnfinishedWorkDocumentCodec.Codec,
            SettingsNotificationUnfinishedWorkContract.MaximumEncryptedFileBytes);
    }
    internal IConditionalDocumentStore<FormRecoveryPayload<SettingsNotificationUnfinishedInput>> Store => conditional.Store;
    internal bool IsConfiguredForCurrentProfile => conditional.IsConfiguredForCurrentProfile;
    public void ConfigureConditionalDocument(ProfileMutationDomain actualDomain, IProfileMutationParticipant actualParticipant)
        => conditional.Configure(actualDomain, actualParticipant);
}
