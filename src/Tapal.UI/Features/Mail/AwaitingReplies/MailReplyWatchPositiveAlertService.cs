// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

internal enum MailReplyWatchNativeOutcome { NotEntered, Accepted, Rejected, Unknown }
internal sealed record MailReplyWatchPositiveAlertResult(MailReplyWatchNativeOutcome NativeOutcome,
    bool ReceiptConfirmed, Exception? ReceiptFailure = null);

/// <summary>
/// Live automatic positive handoff only. Historical Doc24 intents are not
/// scanned: a crash between the positive write and this method can miss an
/// alert, and a returned native result is not proof of display to the user.
/// </summary>
public sealed class MailReplyWatchPositiveAlertService
{
    private const string AlertTitle = "Tapal noticed a reply";
    private const string AlertBody = "Open Tapal to review the saved reply relationship.";
    private readonly IPlatformServices platform;
    private readonly MailReminderService reminders;
    private readonly NotificationPreferenceService preferences;
    private readonly AccountConfigurationStore accounts;
    private readonly IMailQueryService query;
    private readonly ILocalMailStore store;
    private readonly IProviderCommittedOriginalVerificationStore? originals;
    private readonly NotificationReceiptStore receipts;
    private readonly TapalApplicationExtent extent;

    public MailReplyWatchPositiveAlertService(IPlatformServices platform,
        MailReminderService reminders, NotificationPreferenceService preferences,
        AccountConfigurationStore accounts, IMailQueryService query, ILocalMailStore store,
        NotificationReceiptStore receipts, TapalApplicationExtent extent)
    {
        if (!ReferenceEquals(query, store))
            throw new ArgumentException("Reply alerts require the actual shared query/store owner.");
        this.platform = platform;
        this.reminders = reminders;
        this.preferences = preferences;
        this.accounts = accounts;
        this.query = query;
        this.store = store;
        originals = store as IProviderCommittedOriginalVerificationStore;
        this.receipts = receipts;
        this.extent = extent;
    }

    internal async Task<MailReplyWatchPositiveAlertResult> TryShowReturnedPositiveAsync(
        ProviderCommittedInboxOriginal original, MailReplyWatch returned,
        Action<MailReplyWatchNativeOutcome> onNativeResult, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(returned);
        ArgumentNullException.ThrowIfNull(onNativeResult);
        if (originals is null || !extent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
            !MatchesOriginal(returned, original)) return new(MailReplyWatchNativeOutcome.NotEntered, false);

        // Same route as the existing mail scheduler. No Doc24 profile writer is
        // reserved before this wait. It remains held through native result and
        // receipt settlement; terminal-history deletion takes this route first.
        ReminderSchedulerProcessLease acquired;
        try
        {
            acquired = await ReminderSchedulerProcessLease.AcquireAsync(
                platform.Paths.ConfigDirectory, ReminderScheduleRoute.Mail, token);
        }
        catch (Exception error) when (error is TimeoutException or UnauthorizedAccessException or
            PlatformNotSupportedException or System.Security.SecurityException)
        {
            // The optional alert never entered Doc24, receipt storage, or the
            // device. A known route refusal must not fault the provider's
            // already committed positive or pin the bounded receive slot.
            return new(MailReplyWatchNativeOutcome.NotEntered, false);
        }
        await using var route = acquired;
        var observed = await ReadExactIntentAsync(returned, token);
        if (observed is null) return new(MailReplyWatchNativeOutcome.NotEntered, false);
        var (watch, eventKey) = observed.Value;
        var identifier = NotificationReceiptStore.ReplyWatchIdentifier(eventKey);
        var version = watch.Version;
        bool SameEvent(NotificationReceipt receipt) =>
            receipt.Category == NotificationPolicyCategory.FollowUp &&
            string.Equals(receipt.Route, NotificationReceiptStore.ReplyWatchRoute, StringComparison.Ordinal) &&
            string.Equals(receipt.ScheduleIdentifier, identifier, StringComparison.Ordinal) &&
            string.Equals(receipt.ScheduleGeneration, version, StringComparison.Ordinal);
        // A full event identifier, not the receipt's shorter diagnostic hash,
        // rules out a second Show after a prior preflight or unknown native call.
        if ((await receipts.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token)).Any(SameEvent))
            return new(MailReplyWatchNativeOutcome.NotEntered, false);
        var admission = await CurrentNativeAdmissionAsync(original, watch, token);
        if (admission is null) return new(MailReplyWatchNativeOutcome.NotEntered, false);
        var (saved, authorization, _, _, _) = admission.Value;
        var preflight = new NotificationReceiptDraft(eventKey,
            NotificationPolicyCategory.FollowUp, NotificationReceiptStatus.Uncertain,
            NotificationReceiptReasonCode.NativeDisplayUncertain, saved.PrivacyMode,
            NotificationReceiptStore.ReplyWatchRoute, authorization, false,
            DateTimeOffset.UtcNow, identifier, version);
        if (!await receipts.RecordAsync(preflight, token))
            return new(MailReplyWatchNativeOutcome.NotEntered, false);
        if (!(await receipts.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token)).Any(receipt =>
                SameEvent(receipt) && receipt.Status == NotificationReceiptStatus.Uncertain &&
                receipt.ReasonCode == NotificationReceiptReasonCode.NativeDisplayUncertain))
            return new(MailReplyWatchNativeOutcome.NotEntered, false);

        // The receipt now permanently prevents automatic replay. A policy,
        // account, source or watch change before managed native entry only
        // leaves a held preflight; it cannot authorize a stale Show.
        var beforeNative = await ReadExactIntentAsync(watch, token);
        if (beforeNative is null || beforeNative.Value.EventKey != eventKey ||
            await CurrentNativeAdmissionAsync(original, watch, token) is not { } finalAdmission ||
            finalAdmission.Preferences != saved || finalAdmission.Authorization != authorization)
            return new(MailReplyWatchNativeOutcome.NotEntered, false);
        if (token.IsCancellationRequested || accounts.NotificationConfigurationWriteInFlight != 0 ||
            accounts.NotificationConfigurationEpoch != finalAdmission.AccountEpoch ||
            preferences.NotificationPolicyWriteInFlight != 0 ||
            preferences.NotificationPolicyEpoch != finalAdmission.PolicyEpoch ||
            store.NormalAccountMutationInFlight != 0 ||
            store.NormalAccountMutationEpoch != finalAdmission.LocalAccountEpoch ||
            !extent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
            !PolicyAllowsNow(saved))
            return new(MailReplyWatchNativeOutcome.NotEntered, false);
        var request = new NotificationRequest(
            AlertTitle, AlertBody,
            identifier, NotificationActivationTarget.Mail, saved.Sound);
        NotificationDeliveryResult? delivered = null;
        try
        {
            // The managed call is the admission point. Native platforms may
            // await their own authorization before OS dispatch; this is not
            // a claim that a later policy change can revoke an entered call.
            var actual = platform.ShowNotificationAsync(request, token) ??
                throw new InvalidOperationException("The native notification owner returned no task.");
            delivered = await actual;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // The exact preflight is already protected. An entered native call
            // may still complete outside this exception; never replay it.
            onNativeResult(MailReplyWatchNativeOutcome.Unknown);
            return new(MailReplyWatchNativeOutcome.Unknown, false);
        }
        if (delivered is null)
        {
            onNativeResult(MailReplyWatchNativeOutcome.Unknown);
            return new(MailReplyWatchNativeOutcome.Unknown, false);
        }
        var accepted = delivered.Succeeded && delivered.ScheduleOutcome == NotificationScheduleOutcome.Accepted;
        var rejected = !delivered.Succeeded && delivered.ScheduleOutcome == NotificationScheduleOutcome.Rejected;
        var result = preflight with
        {
            Status = accepted ? NotificationReceiptStatus.Delivered :
                rejected ? NotificationReceiptStatus.DeliveryFailed : NotificationReceiptStatus.Uncertain,
            ReasonCode = accepted ? NotificationReceiptReasonCode.SavedPolicy :
                rejected ? NotificationReceiptReasonCode.NativeRejected :
                    NotificationReceiptReasonCode.NativeDisplayUncertain,
            AuthorizationStatus = delivered.AuthorizationStatus,
            OccurredAtUtc = DateTimeOffset.UtcNow
        };
        var nativeOutcome = accepted ? MailReplyWatchNativeOutcome.Accepted :
            rejected ? MailReplyWatchNativeOutcome.Rejected : MailReplyWatchNativeOutcome.Unknown;
        // Retain the actual platform return on the original ReceiveAttempt
        // before receipt settlement or route disposal can fault its Full task.
        onNativeResult(nativeOutcome);
        try
        {
            if (!await receipts.RecordAsync(result, token))
                return new(nativeOutcome, false);
            var confirmed = (await receipts.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token))
                .Any(receipt => SameEvent(receipt) && receipt.Status == result.Status &&
                    receipt.ReasonCode == result.ReasonCode &&
                    receipt.AuthorizationStatus == result.AuthorizationStatus);
            return new(nativeOutcome, confirmed);
        }
        catch (Exception settlementFailure) when (settlementFailure is not OutOfMemoryException)
        {
            // The already returned native result is immutable. The protected
            // preflight remains the no-replay owner when settlement is held.
            return new(nativeOutcome, false, settlementFailure);
        }
    }

    private async Task<(MailReplyWatch Watch, string EventKey)?> ReadExactIntentAsync(
        MailReplyWatch returned, CancellationToken token)
    {
        var overview = await reminders.ReadReplyWatchOverviewAsync(token);
        var watches = overview.Watches.Where(value => value.Id == returned.Id &&
            value.Version == returned.Version).Take(2).ToArray();
        if (watches.Length != 1 || !MailReplyWatchInput.SequenceMatches(watches, [returned]) ||
            watches[0].State != MailReplyWatchState.ReplyObserved)
            return null;
        var progress = overview.Progress.Where(value => value.WatchId == returned.Id).Take(2).ToArray();
        if (progress.Length != 1 || progress[0].PendingReply is not { Applied: true } applied ||
            progress[0].PositiveAlertIntent is not { } intent ||
            !MailReplyWatchProgressInput.Valid(progress[0], watches[0]) ||
            !MailReplyWatchPositiveAlertIntentInput.Valid(intent, watches[0], applied))
            return null;
        return (watches[0], intent.EventKey);
    }

    private async Task<(NotificationPreferences Preferences, NotificationAuthorizationStatus Authorization,
        long AccountEpoch, long PolicyEpoch, long LocalAccountEpoch)?>
        CurrentNativeAdmissionAsync(ProviderCommittedInboxOriginal original, MailReplyWatch watch,
            CancellationToken token)
    {
        var accountEpoch = accounts.NotificationConfigurationEpoch;
        var policyEpoch = preferences.NotificationPolicyEpoch;
        var localAccountEpoch = store.NormalAccountMutationEpoch;
        if (token.IsCancellationRequested || originals is null ||
            accounts.NotificationConfigurationWriteInFlight != 0 ||
            preferences.NotificationPolicyWriteInFlight != 0 ||
            store.NormalAccountMutationInFlight != 0 || localAccountEpoch is null ||
            !extent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
            !MatchesOriginal(watch, original)) return null;
        var authorization = await platform.GetNotificationAuthorizationStatusAsync(token);
        if (authorization is not (NotificationAuthorizationStatus.Authorized or
            NotificationAuthorizationStatus.Provisional or NotificationAuthorizationStatus.Ephemeral))
            return null;
        var loaded = await preferences.LoadWithStatusAsync(token);
        if (loaded.Recovered) return null;
        var saved = loaded.Preferences;
        var configured = (await accounts.ListAsync(token)).Where(account =>
            account.AccountId == watch.Source.Claim.AccountId).Take(2).ToArray();
        if (configured.Length != 1) return null;
        var account = configured[0];
        if (account.PendingRemoval is not null || account.AccountIncarnationId !=
            watch.Source.Claim.AccountIncarnationId || !(account.SyncPolicy?.IsEnabled ?? true) ||
            !NotificationAccountPolicy.Allows(account.NotificationMode, saved.FocusMode,
                account.FocusNotificationMode, NotificationPolicyCategory.FollowUp)) return null;
        if (!(await query.ListAccountsAsync(token)).Any(account => account.IsEnabled &&
            account.Id == watch.Source.Claim.AccountId &&
            account.AccountIncarnationId == watch.Source.Claim.AccountIncarnationId)) return null;
        if (!PolicyAllowsNow(saved)) return null;
        var finalPreferences = await preferences.LoadWithStatusAsync(token);
        if (finalPreferences.Recovered || finalPreferences.Preferences != saved ||
            !await originals.VerifyReceivedReplyOriginalsAsync(original, watch.Source.Claim,
                watch.Source.RawPointerWitness, token) ||
            accounts.NotificationConfigurationWriteInFlight != 0 ||
            accounts.NotificationConfigurationEpoch != accountEpoch ||
            preferences.NotificationPolicyWriteInFlight != 0 ||
            preferences.NotificationPolicyEpoch != policyEpoch ||
            store.NormalAccountMutationInFlight != 0 ||
            store.NormalAccountMutationEpoch != localAccountEpoch ||
            !extent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !extent.Availability(TapalAppEffect.PersonalInformation).IsAvailable)
            return null;
        return (saved, authorization, accountEpoch, policyEpoch, localAccountEpoch.Value);
    }

    private static bool MatchesOriginal(MailReplyWatch watch, ProviderCommittedInboxOriginal original) =>
        MailReplyWatchInput.Valid(watch) && watch.State == MailReplyWatchState.ReplyObserved &&
        watch.Reply is { } reply && reply.Claim == original.Source &&
        reply.RawPointerWitness == original.RawPointerWitness &&
        reply.RawSha256 == original.RawSha256 &&
        watch.Source.Claim.AccountId == original.Source.AccountId &&
        watch.Source.Claim.AccountIncarnationId == original.Source.AccountIncarnationId;

    private static bool PolicyAllowsNow(NotificationPreferences saved) =>
        NotificationPolicyEvaluator.Evaluate(new NotificationPolicyRequest(
                NotificationPolicyCategory.FollowUp,
                AlertTitle, AlertBody, AlertTitle, AlertBody),
            saved, DateTimeOffset.UtcNow, TimeZoneInfo.Local).ShouldDeliver;
}
