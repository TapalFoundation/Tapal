// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record ReplyWatchDeadlineReconciliation(int WaitingCount, int ScheduledCount,
    int HeldCount, bool Reconciled, string Detail);

internal sealed class ReplyWatchDeadlineReconciliationObservation
{
    // At most 48 exact generation slots. The caller roots this holder before
    // starting Full, so a later receipt or route-close fault cannot erase a
    // known device response. These managed results are not display proof.
    internal readonly List<ReplyWatchDeadlineAttemptObservation> Attempts = new(48);
    internal Task<ReplyWatchDeadlineReconciliation>? Full;
}

internal sealed class ReplyWatchDeadlineAttemptObservation(string identifier, string generation)
{
    internal string Identifier { get; } = identifier;
    internal string Generation { get; } = generation;
    internal NotificationScheduleOutcome? ProbeReturned, NativeReturned, PostCancelProbeReturned;
    internal bool ProbeAcceptedForGeneration, NativeAcceptedForGeneration;
    internal bool? CancelReturned;
    internal bool ReceiptConfirmed;
}

public sealed partial class MailReminderNotificationScheduler
{
    private const int MaximumReplyDeadlineAttempts = 48;
    private const string DeadlineTitle = "Review a possible reply";
    private const string DeadlineBody = "Open Tapal to review this conversation.";

    // This is a second consumer of the existing Mail reconciliation owner and
    // process lease. Ordinary reminder early returns cannot skip this branch.
    internal async Task<ReplyWatchDeadlineReconciliation> ReconcileReplyWatchDeadlinesAsync(
        ReplyWatchDeadlineReconciliationObservation observation, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(observation);
        await reconciliationGate.WaitAsync(token);
        try
        {
            ReminderSchedulerProcessLease acquired;
            try
            {
                acquired = await ReminderSchedulerProcessLease.AcquireAsync(
                    platformServices.Paths.ConfigDirectory, ReminderScheduleRoute.Mail, token);
            }
            catch (Exception error) when (error is TimeoutException or UnauthorizedAccessException or
                PlatformNotSupportedException or System.Security.SecurityException)
            {
                // No Doc24, receipt or native operation was entered by this
                // attempt. Raw IOException is deliberately not classified as
                // known retirement: an opened lower lease may have failed close.
                return Held(0, 0, "The device reply-review route is unavailable; no new schedule was entered.");
            }
            await using var route = acquired;
            return await ReconcileReplyWatchDeadlinesUnderRouteAsync(observation, token);
        }
        finally { reconciliationGate.Release(); }
    }

    private async Task<ReplyWatchDeadlineReconciliation> ReconcileReplyWatchDeadlinesUnderRouteAsync(
        ReplyWatchDeadlineReconciliationObservation observation, CancellationToken token)
    {
        if (replyWatchExtent is null ||
            !replyWatchExtent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !replyWatchExtent.Availability(TapalAppEffect.PersonalInformation).IsAvailable)
            return Held(0, 0, "Reply-review device reminders are unavailable for this app session.");
        if (queryService is not IMailSourceLifetimeVerificationService verifier ||
            queryService is not ILocalMailStore local)
            return Held(0, 0, "Local source verification is unavailable for reply-review reminders.");
        MailReplyWatchOverview overview;
        IReadOnlyList<NotificationReceipt> receipts;
        try
        {
            overview = await reminderService.ReadReplyWatchOverviewAsync(token);
            receipts = await receiptStore.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token);
        }
        catch (Exception error) when (error is InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            // No probe, cancel or native schedule was entered. A tampered or
            // unreadable private document holds reply-review reconciliation
            // without crashing startup or disposal, matching the ordinary path.
            return Held(0, 0, "Reply-review reminders are held because private reminder data could not be authenticated.");
        }
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var waiting = overview.Watches.Where(IsWaitingDeadline).ToArray();
        var all = overview.Watches.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var owned = receipts.Where(item =>
            string.Equals(item.Route, NotificationReceiptStore.ReplyDeadlineRoute, StringComparison.Ordinal)).ToArray();
        // A malformed or legacy deadline receipt is not absence of native
        // ownership. Hold the whole branch without cancelling any OS request.
        if (owned.Any(item => item.Category != NotificationPolicyCategory.FollowUp ||
            !NotificationReceiptStore.IsReplyDeadlineIdentifier(item.ScheduleIdentifier) ||
            item.ScheduleGeneration is not { Length: 32 } generation ||
            !MailReplyWatchInput.GuidN(generation) ||
            item.Status is not (NotificationReceiptStatus.Uncertain or
                NotificationReceiptStatus.Scheduled or NotificationReceiptStatus.DeliveryFailed)))
            return Held(waiting.Length, 0, "A device reply-review attempt needs ownership review.");
        var attempts = owned.GroupBy(item => (item.ScheduleIdentifier!, item.ScheduleGeneration!))
            .OrderBy(group => group.Key.Item1, StringComparer.Ordinal)
            .ThenBy(group => group.Key.Item2, StringComparer.Ordinal).ToArray();
        if (attempts.Length > MaximumReplyDeadlineAttempts)
            return Held(waiting.Length, 0, "The bounded device reply-review history needs review before further scheduling.");

        var scheduled = 0;
        foreach (var group in attempts)
        {
            var identifier = group.Key.Item1;
            var generation = group.Key.Item2;
            var observedAttempt = new ReplyWatchDeadlineAttemptObservation(identifier, generation);
            observation.Attempts.Add(observedAttempt);
            var pair = identifier.AsSpan(NotificationReceiptStore.ReplyDeadlineIdentifierPrefix.Length);
            var watchId = pair[..32].ToString();
            var currentPlan = all.TryGetValue(watchId, out var candidate) &&
                IsWaitingDeadline(candidate) && candidate.DeadlineAtUtc > now
                ? await AdmitDeadlineAsync(candidate, verifier, local, token) : null;
            var desired = currentPlan is { } plan &&
                NotificationReceiptStore.ReplyDeadlineIdentifier(candidate!, plan.DeliverAtUtc,
                    plan.Preferences, plan.Account, timeZone) == identifier;
            var probe = await platformServices.ProbeScheduledNotificationAsync(identifier, generation, token);
            observedAttempt.ProbeReturned = probe.Outcome;
            observedAttempt.ProbeAcceptedForGeneration = IsBoundProbe(probe, identifier, generation) &&
                probe.Outcome == NotificationScheduleOutcome.Accepted;
            if (!IsBoundProbe(probe, identifier, generation) ||
                probe.Outcome == NotificationScheduleOutcome.Indeterminate)
                return Held(waiting.Length, scheduled,
                    "A device reply-review generation is uncertain; Tapal retained it without replay.");
            if (desired && probe.Outcome == NotificationScheduleOutcome.Accepted)
            {
                // A crash or readback fault can leave only the protected
                // preflight even when the exact native generation is present.
                // Preserve the known probe and settle the private receipt
                // before reporting this generation as reconciled.
                if (!group.Any(item => item.Status == NotificationReceiptStatus.Scheduled))
                {
                    var settled = new NotificationReceiptDraft("reply-deadline:" + identifier,
                        NotificationPolicyCategory.FollowUp, NotificationReceiptStatus.Scheduled,
                        NotificationReceiptReasonCode.NativeScheduled,
                        currentPlan!.Value.Preferences.PrivacyMode,
                        NotificationReceiptStore.ReplyDeadlineRoute,
                        group.OrderByDescending(item => item.OccurredAtUtc).First().AuthorizationStatus,
                        false, timeProvider.GetUtcNow().ToUniversalTime(), identifier, generation);
                    if (!await receiptStore.RecordAsync(settled, token) ||
                        !(await receiptStore.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token)).Any(item =>
                            item.Route == NotificationReceiptStore.ReplyDeadlineRoute &&
                            item.ScheduleIdentifier == identifier && item.ScheduleGeneration == generation &&
                            item.Status == NotificationReceiptStatus.Scheduled &&
                            item.ReasonCode == NotificationReceiptReasonCode.NativeScheduled))
                        return Held(waiting.Length, scheduled,
                            "The device owns a reply-review generation, but its private receipt is still held.");
                }
                observedAttempt.ReceiptConfirmed = true;
                scheduled++;
                continue;
            }
            if (!desired && probe.Outcome == NotificationScheduleOutcome.Accepted)
            {
                // The identifier is the full watch ID and version. Prefix
                // cancellation cannot affect another watch or version.
                var cancellation = await platformServices.CancelScheduledNotificationsAsync(identifier, token);
                observedAttempt.CancelReturned = cancellation.Succeeded;
                if (!cancellation.Succeeded)
                    return Held(waiting.Length, scheduled,
                        "A changed reply-review deadline may still be on the device.");
                probe = await platformServices.ProbeScheduledNotificationAsync(identifier, generation, token);
                observedAttempt.PostCancelProbeReturned = probe.Outcome;
                if (!IsBoundProbe(probe, identifier, generation) ||
                    probe.Outcome is not (NotificationScheduleOutcome.Rejected or
                        NotificationScheduleOutcome.Completed))
                    return Held(waiting.Length, scheduled,
                        "Device cancellation of an older reply-review deadline is unconfirmed.");
            }
            // A future Completed result is anomalous, not an instruction to
            // schedule another generation that might repeat a notification.
            if (desired && probe.Outcome == NotificationScheduleOutcome.Completed)
                return Held(waiting.Length, scheduled,
                    "A future device reply-review deadline has an unconfirmed completion.");
            if (!await receiptStore.RetireReplyDeadlineAttemptAsync(identifier, generation, token))
                return Held(waiting.Length, scheduled,
                    "A device reply-review result is known, but its private receipt is still held.");
            observedAttempt.ReceiptConfirmed = true;
        }

        // The protected receipt is the generation owner; never infer that an
        // absent watch or elapsed deadline proves no reply arrived.
        var remaining = (await receiptStore.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token))
            .Where(item => item.Route == NotificationReceiptStore.ReplyDeadlineRoute &&
                NotificationReceiptStore.IsReplyDeadlineIdentifier(item.ScheduleIdentifier))
            .Select(item => item.ScheduleIdentifier!).ToHashSet(StringComparer.Ordinal);
        var protectedIds = remaining.Select(value =>
            value.AsSpan(NotificationReceiptStore.ReplyDeadlineIdentifierPrefix.Length, 32).ToString())
            .ToHashSet(StringComparer.Ordinal);
        var plans = waiting.Where(item => item.DeadlineAtUtc > now &&
                !protectedIds.Contains(item.Id))
            .OrderBy(item => item.DeadlineAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
        // A deadline which elapsed before a verified device handoff is local
        // review work, not evidence of absent replies or completed coverage.
        var held = waiting.Count(item => item.DeadlineAtUtc <= now &&
            !remaining.Any(value => value.AsSpan(NotificationReceiptStore.ReplyDeadlineIdentifierPrefix.Length, 32)
                .SequenceEqual(item.Id.AsSpan())));
        foreach (var watch in plans)
        {
            if (observation.Attempts.Count == MaximumReplyDeadlineAttempts ||
                scheduled == MaximumReplyDeadlineAttempts || protectedIds.Contains(watch.Id))
            {
                held++;
                continue;
            }
            var admission = await AdmitDeadlineAsync(watch, verifier, local, token);
            if (admission is null) { held++; continue; }
            var (saved, configured, deliverAtUtc, authorization, policyEpoch, accountEpoch, localEpoch) = admission.Value;
            var identifier = NotificationReceiptStore.ReplyDeadlineIdentifier(watch, deliverAtUtc,
                saved, configured, timeZone);
            var generation = Guid.NewGuid().ToString("N");
            var observedAttempt = new ReplyWatchDeadlineAttemptObservation(identifier, generation);
            observation.Attempts.Add(observedAttempt);
            var preflight = new NotificationReceiptDraft("reply-deadline:" + identifier,
                NotificationPolicyCategory.FollowUp, NotificationReceiptStatus.Uncertain,
                NotificationReceiptReasonCode.NativeUncertain, saved.PrivacyMode,
                NotificationReceiptStore.ReplyDeadlineRoute, authorization, false,
                timeProvider.GetUtcNow().ToUniversalTime(), identifier, generation);
            if (!await receiptStore.RecordAsync(preflight, token) ||
                !await HasRetainedPreflightAsync(identifier, generation,
                    NotificationReceiptStore.ReplyDeadlineRoute, token))
                return Held(waiting.Length, scheduled,
                    "The private reply-review receipt could not be verified before device scheduling.");
            // Route-first Doc24 mutations cannot overtake this native handoff.
            // Recheck non-route account/policy/source facts after all admission
            // awaits, immediately before entering the managed native API.
            var currentRows = await reminderService.ReadReplyWatchOverviewAsync(token);
            var currentWatch = currentRows.Watches.Where(item => item.Id == watch.Id &&
                item.Version == watch.Version).Take(2).ToArray();
            var final = currentWatch.Length == 1 &&
                MailReplyWatchInput.SequenceMatches(currentWatch, [watch])
                ? await AdmitDeadlineAsync(watch, verifier, local, token) : null;
            if (final is null || final.Value.Preferences != saved ||
                final.Value.DeliverAtUtc != deliverAtUtc ||
                final.Value.Authorization != authorization ||
                final.Value.AccountEpoch != accountEpoch ||
                final.Value.PolicyEpoch != policyEpoch ||
                final.Value.LocalEpoch != localEpoch ||
                token.IsCancellationRequested ||
                accountConfigurationStore.NotificationConfigurationWriteInFlight != 0 ||
                accountConfigurationStore.NotificationConfigurationEpoch != accountEpoch ||
                preferenceService.NotificationPolicyWriteInFlight != 0 ||
                preferenceService.NotificationPolicyEpoch != policyEpoch ||
                local.NormalAccountMutationInFlight != 0 ||
                local.NormalAccountMutationEpoch != localEpoch ||
                !replyWatchExtent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
                !replyWatchExtent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
                deliverAtUtc <= timeProvider.GetUtcNow().ToUniversalTime())
                return Held(waiting.Length, scheduled,
                    "A reply-review deadline changed before device entry; its protected attempt awaits review.");
            var result = await platformServices.ScheduleNotificationAsync(
                new ScheduledNotificationRequest(new NotificationRequest(DeadlineTitle, DeadlineBody,
                    identifier, NotificationActivationTarget.Mail,
                    NotificationPreferenceService.EffectiveSound(saved, configured)),
                    deliverAtUtc, generation), token);
            observedAttempt.NativeReturned = result.ScheduleOutcome;
            var accepted = result.ScheduleOutcome == NotificationScheduleOutcome.Accepted &&
                result.Succeeded && result.ScheduleGeneration == generation;
            observedAttempt.NativeAcceptedForGeneration = accepted;
            var rejected = result.ScheduleOutcome == NotificationScheduleOutcome.Rejected &&
                !result.Succeeded && result.ScheduleGeneration == generation;
            if (!accepted && !rejected)
            {
                var observed = await platformServices.ProbeScheduledNotificationAsync(identifier, generation, token);
                observedAttempt.ProbeReturned = observed.Outcome;
                accepted = IsBoundProbe(observed, identifier, generation) &&
                    observed.Outcome == NotificationScheduleOutcome.Accepted;
                observedAttempt.ProbeAcceptedForGeneration = accepted;
                rejected = IsBoundProbe(observed, identifier, generation) &&
                    observed.Outcome == NotificationScheduleOutcome.Rejected;
            }
            if (!accepted && !rejected)
                return Held(waiting.Length, scheduled,
                    "The device reply-review schedule is uncertain; Tapal retained its exact generation.");
            var settled = preflight with {
                Status = accepted ? NotificationReceiptStatus.Scheduled : NotificationReceiptStatus.DeliveryFailed,
                ReasonCode = accepted ? NotificationReceiptReasonCode.NativeScheduled :
                    NotificationReceiptReasonCode.NativeRejected,
                AuthorizationStatus = result.AuthorizationStatus,
                OccurredAtUtc = timeProvider.GetUtcNow().ToUniversalTime()
            };
            if (!await receiptStore.RecordAsync(settled, token) ||
                !(await receiptStore.ListRecentAsync(NotificationReceiptStore.MaxReceipts, token)).Any(item =>
                    item.Route == NotificationReceiptStore.ReplyDeadlineRoute &&
                    item.ScheduleIdentifier == identifier && item.ScheduleGeneration == generation &&
                    item.Status == settled.Status && item.ReasonCode == settled.ReasonCode))
                return Held(waiting.Length, scheduled,
                    "The device returned a reply-review schedule result, but its receipt remains held.");
            observedAttempt.ReceiptConfirmed = true;
            if (accepted) scheduled++;
            else held++;
        }
        return new(waiting.Length, scheduled, held, held == 0,
            held == 0 ? "Device review reminders are reconciled; they do not prove that no reply arrived."
                : "Some reply-review deadlines remain in Tapal for review; no absence of replies is inferred.");
    }

    private async Task<(NotificationPreferences Preferences, StoredImapSmtpAccount Account,
        DateTimeOffset DeliverAtUtc, NotificationAuthorizationStatus Authorization,
        long PolicyEpoch, long AccountEpoch, long LocalEpoch)?> AdmitDeadlineAsync(
        MailReplyWatch watch, IMailSourceLifetimeVerificationService verifier,
        ILocalMailStore local, CancellationToken token)
    {
        var policyEpoch = preferenceService.NotificationPolicyEpoch;
        var accountEpoch = accountConfigurationStore.NotificationConfigurationEpoch;
        var localEpoch = local.NormalAccountMutationEpoch;
        if (localEpoch is null || preferenceService.NotificationPolicyWriteInFlight != 0 ||
            accountConfigurationStore.NotificationConfigurationWriteInFlight != 0 ||
            local.NormalAccountMutationInFlight != 0 ||
            replyWatchExtent is null ||
            !replyWatchExtent.Availability(TapalAppEffect.NativeIntegration).IsAvailable ||
            !replyWatchExtent.Availability(TapalAppEffect.PersonalInformation).IsAvailable ||
            !IsWaitingDeadline(watch) || watch.DeadlineAtUtc <= timeProvider.GetUtcNow().ToUniversalTime())
            return null;
        var loaded = await preferenceService.LoadWithStatusAsync(token);
        if (loaded.Recovered) return null;
        var saved = loaded.Preferences;
        var configured = (await accountConfigurationStore.ListAsync(token)).Where(account =>
            account.AccountId == watch.Source.Claim.AccountId).Take(2).ToArray();
        if (configured.Length != 1) return null;
        var account = configured[0];
        if (account.PendingRemoval is not null || account.AccountIncarnationId !=
            watch.Source.Claim.AccountIncarnationId || !(account.SyncPolicy?.IsEnabled ?? true) ||
            !NotificationAccountPolicy.Allows(account.NotificationMode, saved.FocusMode,
                account.FocusNotificationMode, NotificationPolicyCategory.FollowUp) ||
            !(await queryService.ListAccountsAsync(token)).Any(item => item.IsEnabled &&
                item.Id == watch.Source.Claim.AccountId &&
                item.AccountIncarnationId == watch.Source.Claim.AccountIncarnationId)) return null;
        var verified = await verifier.VerifyMailSourceLifetimeAsync(watch.Source.Claim, token);
        if (verified.Status != MailSourceLifetimeVerificationStatus.Verified) return null;
        var authorization = await platformServices.GetNotificationAuthorizationStatusAsync(token);
        if (!IsAuthorized(authorization)) return null;
        var request = new NotificationPolicyRequest(NotificationPolicyCategory.FollowUp,
            DeadlineTitle, DeadlineBody, DeadlineTitle, DeadlineBody, null);
        var deliver = watch.DeadlineAtUtc!.Value;
        var policy = NotificationPolicyEvaluator.Evaluate(request, saved, deliver, timeZone);
        if (!policy.ShouldDeliver && policy.IsHeldByQuietHours)
        {
            var shifted = FindQuietHoursEndUtc(saved, deliver, timeZone);
            if (shifted is null) return null;
            deliver = shifted.Value;
            policy = NotificationPolicyEvaluator.Evaluate(request, saved, deliver, timeZone);
        }
        if (!policy.ShouldDeliver || deliver <= timeProvider.GetUtcNow().ToUniversalTime()) return null;
        var final = await preferenceService.LoadWithStatusAsync(token);
        if (final.Recovered || final.Preferences != saved ||
            preferenceService.NotificationPolicyWriteInFlight != 0 ||
            preferenceService.NotificationPolicyEpoch != policyEpoch ||
            accountConfigurationStore.NotificationConfigurationWriteInFlight != 0 ||
            accountConfigurationStore.NotificationConfigurationEpoch != accountEpoch ||
            local.NormalAccountMutationInFlight != 0 || local.NormalAccountMutationEpoch != localEpoch)
            return null;
        return (saved, account, deliver, authorization, policyEpoch, accountEpoch, localEpoch.Value);
    }

    private static bool IsWaitingDeadline(MailReplyWatch watch) =>
        MailReplyWatchInput.Valid(watch) && watch.State == MailReplyWatchState.Waiting &&
        watch.Mode == MailReplyWatchMode.NoReplyDeadline && watch.DeadlineAtUtc is not null;

    private static ReplyWatchDeadlineReconciliation Held(int waiting, int scheduled, string detail) =>
        new(waiting, scheduled, Math.Max(1, waiting - scheduled), false, detail);
}
