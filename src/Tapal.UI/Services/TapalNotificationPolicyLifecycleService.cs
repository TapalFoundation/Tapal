// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Concurrent;

namespace Tapal.App.Services;

/// <summary>
/// Typed, evidence-backed P0 event severities that carry durable in-app review obligations.
/// Unverified security-pattern mail is explicitly excluded from P0 severity and quiet-hours bypass.
/// </summary>
public enum P0EventSeverity
{
    None = 0,
    VerifiedAccountAuthOrHealth = 1,
    VerifiedSendOrDraftFailure = 2,
    VerifiedCleanupFailure = 3,
    VerifiedPrivacyOrExportHold = 4,
    VerifiedReplayFailure = 5
}

public enum NotificationPolicyCategoryV2
{
    DirectMail = 0,
    UnknownSenders = 1,
    Lists = 2,
    ProtectedMail = 3,
    Security = 4,
    Calendar = 5,
    SendFailure = 6,
    Cleanup = 7,
    FollowUp = 8,
    Import = 9,
    Ai = 10,
    AccountHealth = 11
}

public enum NotificationLifecycleState
{
    Suppressed = 0,
    Digest = 1,
    Delivered = 2,
    Opened = 3,
    Dismissed = 4,
    Snoozed = 5,
    Escalated = 6,
    Expired = 7,
    Revoked = 8,
    AuditOnly = 9
}

public enum NotificationDeliveryRouteKind
{
    None = 0,
    OsAndInApp = 1,
    InAppOnly = 2,
    DigestQueue = 3,
    AuditOnly = 4
}

public enum AwaitingRepliesEvidenceKind
{
    VerifiedOutboundWithThreadReply = 0,
    LocalReminderOnly = 1,
    UnverifiedHeuristic = 2
}

public sealed record P0EventClassification(
    P0EventSeverity Severity,
    bool IsVerifiedEvidence,
    bool RequiresInAppReview,
    bool AllowsQuietHoursBypass,
    string ReviewRoute,
    string DisclosureSummary);

public sealed record AccountNotificationPolicyRequest(
    string AccountId,
    string EntityId,
    NotificationPolicyCategoryV2 Category,
    bool HasVerifiedProviderOrLocalEvidence,
    bool IsUnverifiedSecurityPatternMail,
    string SpecificTitle,
    string SpecificBody,
    string PrivateTitle,
    string PrivateBody,
    string? SourceLabel = null,
    string? GroupKey = null,
    bool IsUserExplicitlyAllowedDuringQuiet = false);

public sealed record AccountNotificationPolicyDecision(
    bool ShouldDeliverToOs,
    bool VisibleInApp,
    bool UpdatesBadge,
    bool QueuedForDigest,
    NotificationDeliveryRouteKind DeliveryRoute,
    NotificationLifecycleState InitialState,
    NotificationPolicyReasonCode ReasonCode,
    string DisclosedReason,
    string SafeDeepLinkRoute,
    string LockScreenTitle,
    string LockScreenBody,
    bool CanMutateFromNotificationWithoutReview,
    string CoalescedGroupKey,
    P0EventClassification P0Classification);

public sealed record TrackedNotificationLifecycleRecord(
    string NotificationId,
    string AccountId,
    string EntityId,
    string GroupKey,
    NotificationPolicyCategoryV2 Category,
    NotificationLifecycleState State,
    bool CountsTowardBadge,
    DateTimeOffset UpdatedAtUtc,
    string StatusReason);

/// <summary>
/// Reconciles typed P0 review obligations, H4-251..290 focus &amp; Awaiting Replies semantics,
/// 12-category account-aware eligibility policy, grouped coalescing, and 10-state lifecycle revocation
/// so corrected provider state clears stale alerts and badges.
/// </summary>
public sealed class TapalNotificationPolicyLifecycleService
{
    private readonly object gate = new();
    private readonly Dictionary<string, TrackedNotificationLifecycleRecord> recordsById =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> activeBadgeCountsByAccount =
        new(StringComparer.Ordinal);

    public static P0EventClassification ClassifyP0Event(
        NotificationPolicyCategoryV2 category,
        bool hasVerifiedEvidence,
        bool isUnverifiedSecurityPatternMail)
    {
        if (isUnverifiedSecurityPatternMail || !hasVerifiedEvidence)
        {
            return new P0EventClassification(
                P0EventSeverity.None,
                IsVerifiedEvidence: false,
                RequiresInAppReview: false,
                AllowsQuietHoursBypass: false,
                ReviewRoute: category == NotificationPolicyCategoryV2.Security ? "mail/security-review" : "mail/inbox",
                DisclosureSummary: isUnverifiedSecurityPatternMail
                    ? "Unverified security-pattern message stays governed by quiet hours and requires explicit review."
                    : "Event lacks verified failure evidence and is not promoted to P0.");
        }

        return category switch
        {
            NotificationPolicyCategoryV2.AccountHealth => new P0EventClassification(
                P0EventSeverity.VerifiedAccountAuthOrHealth,
                IsVerifiedEvidence: true,
                RequiresInAppReview: true,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "settings/accounts/health",
                DisclosureSummary: "Verified account authentication or sync failure requires in-app review."),
            NotificationPolicyCategoryV2.SendFailure => new P0EventClassification(
                P0EventSeverity.VerifiedSendOrDraftFailure,
                IsVerifiedEvidence: true,
                RequiresInAppReview: true,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "outbox/send-failure-review",
                DisclosureSummary: "Verified send or draft failure requires in-app inspection before retry or discard."),
            NotificationPolicyCategoryV2.Cleanup => new P0EventClassification(
                P0EventSeverity.VerifiedCleanupFailure,
                IsVerifiedEvidence: true,
                RequiresInAppReview: true,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "clean/batch-review",
                DisclosureSummary: "Verified cleanup batch failure requires in-app review."),
            NotificationPolicyCategoryV2.ProtectedMail or NotificationPolicyCategoryV2.Security => new P0EventClassification(
                P0EventSeverity.VerifiedPrivacyOrExportHold,
                IsVerifiedEvidence: true,
                RequiresInAppReview: true,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "settings/privacy/holds",
                DisclosureSummary: "Verified privacy or export hold requires in-app review."),
            NotificationPolicyCategoryV2.Import or NotificationPolicyCategoryV2.Ai => new P0EventClassification(
                P0EventSeverity.VerifiedReplayFailure,
                IsVerifiedEvidence: true,
                RequiresInAppReview: true,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "diagnostics/replay-review",
                DisclosureSummary: "Verified replay or pipeline hold requires in-app review."),
            _ => new P0EventClassification(
                P0EventSeverity.None,
                IsVerifiedEvidence: true,
                RequiresInAppReview: false,
                AllowsQuietHoursBypass: false,
                ReviewRoute: "mail/inbox",
                DisclosureSummary: "Routine event does not carry a P0 obligation.")
        };
    }

    public static bool EvaluatesVerifiedReplyDetection(AwaitingRepliesEvidenceKind evidenceKind) =>
        evidenceKind == AwaitingRepliesEvidenceKind.VerifiedOutboundWithThreadReply;

    public static AccountNotificationPolicyDecision EvaluateReconciledPolicy(
        AccountNotificationPolicyRequest request,
        NotificationPreferences preferences,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone,
        string accountPolicy = NotificationAccountPolicy.UseGlobal)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(timeZone);

        var p0 = ClassifyP0Event(
            request.Category,
            request.HasVerifiedProviderOrLocalEvidence,
            request.IsUnverifiedSecurityPatternMail);

        var legacyCategory = MapToLegacyCategory(request.Category, p0.Severity);
        var privacy = RenderLockScreenContent(request, preferences.PrivacyMode);
        var deepLink = string.IsNullOrWhiteSpace(p0.ReviewRoute)
            ? $"tapal://review/{Uri.EscapeDataString(request.AccountId)}/{Uri.EscapeDataString(request.EntityId)}"
            : $"tapal://{p0.ReviewRoute}?account={Uri.EscapeDataString(request.AccountId)}&entity={Uri.EscapeDataString(request.EntityId)}";
        var groupKey = string.IsNullOrWhiteSpace(request.GroupKey)
            ? $"{request.AccountId}:{request.Category}"
            : request.GroupKey.Trim();

        var normalizedAccountPolicy = NotificationAccountPolicy.Normalize(accountPolicy);
        if (normalizedAccountPolicy == NotificationAccountPolicy.Quiet && !request.IsUserExplicitlyAllowedDuringQuiet)
        {
            return new AccountNotificationPolicyDecision(
                ShouldDeliverToOs: false,
                VisibleInApp: p0.RequiresInAppReview,
                UpdatesBadge: false,
                QueuedForDigest: false,
                DeliveryRoute: p0.RequiresInAppReview ? NotificationDeliveryRouteKind.InAppOnly : NotificationDeliveryRouteKind.AuditOnly,
                InitialState: p0.RequiresInAppReview ? NotificationLifecycleState.AuditOnly : NotificationLifecycleState.Suppressed,
                ReasonCode: NotificationPolicyReasonCode.AccountPolicy,
                DisclosedReason: p0.RequiresInAppReview
                    ? "Account is set to Quiet; OS alert suppressed while durable in-app review obligation stays visible."
                    : "Account policy is set to Quiet.",
                SafeDeepLinkRoute: deepLink,
                LockScreenTitle: privacy.Title,
                LockScreenBody: privacy.Body,
                CanMutateFromNotificationWithoutReview: false,
                CoalescedGroupKey: groupKey,
                P0Classification: p0);
        }

        if (!IsCategoryEnabled(request.Category, preferences))
        {
            return new AccountNotificationPolicyDecision(
                ShouldDeliverToOs: false,
                VisibleInApp: p0.RequiresInAppReview,
                UpdatesBadge: false,
                QueuedForDigest: false,
                DeliveryRoute: p0.RequiresInAppReview ? NotificationDeliveryRouteKind.InAppOnly : NotificationDeliveryRouteKind.None,
                InitialState: p0.RequiresInAppReview ? NotificationLifecycleState.AuditOnly : NotificationLifecycleState.Suppressed,
                ReasonCode: NotificationPolicyReasonCode.CategoryDisabled,
                DisclosedReason: p0.RequiresInAppReview
                    ? "Category OS delivery is off; durable P0 in-app review remains active."
                    : "Category notifications are disabled.",
                SafeDeepLinkRoute: deepLink,
                LockScreenTitle: privacy.Title,
                LockScreenBody: privacy.Body,
                CanMutateFromNotificationWithoutReview: false,
                CoalescedGroupKey: groupKey,
                P0Classification: p0);
        }

        if (!IsAllowedByReconciledFocus(request.Category, preferences.FocusMode, p0))
        {
            return new AccountNotificationPolicyDecision(
                ShouldDeliverToOs: false,
                VisibleInApp: p0.RequiresInAppReview || request.Category == NotificationPolicyCategoryV2.DirectMail,
                UpdatesBadge: false,
                QueuedForDigest: request.Category is NotificationPolicyCategoryV2.Lists or NotificationPolicyCategoryV2.UnknownSenders,
                DeliveryRoute: request.Category is NotificationPolicyCategoryV2.Lists or NotificationPolicyCategoryV2.UnknownSenders
                    ? NotificationDeliveryRouteKind.DigestQueue
                    : NotificationDeliveryRouteKind.InAppOnly,
                InitialState: request.Category is NotificationPolicyCategoryV2.Lists or NotificationPolicyCategoryV2.UnknownSenders
                    ? NotificationLifecycleState.Digest
                    : NotificationLifecycleState.Suppressed,
                ReasonCode: NotificationPolicyReasonCode.FocusMode,
                DisclosedReason: $"Held from OS interruption during {preferences.FocusMode} focus mode.",
                SafeDeepLinkRoute: deepLink,
                LockScreenTitle: privacy.Title,
                LockScreenBody: privacy.Body,
                CanMutateFromNotificationWithoutReview: false,
                CoalescedGroupKey: groupKey,
                P0Classification: p0);
        }

        if (preferences.QuietHoursEnabled &&
            NotificationPolicyEvaluator.IsWithinQuietHours(preferences, nowUtc, timeZone) &&
            !request.IsUserExplicitlyAllowedDuringQuiet)
        {
            // Never promote unverified security-pattern mail or even verified P0 events across user quiet hours without explicit opt-in.
            return new AccountNotificationPolicyDecision(
                ShouldDeliverToOs: false,
                VisibleInApp: p0.RequiresInAppReview,
                UpdatesBadge: false,
                QueuedForDigest: true,
                DeliveryRoute: p0.RequiresInAppReview ? NotificationDeliveryRouteKind.InAppOnly : NotificationDeliveryRouteKind.DigestQueue,
                InitialState: NotificationLifecycleState.Digest,
                ReasonCode: NotificationPolicyReasonCode.QuietHours,
                DisclosedReason: request.IsUnverifiedSecurityPatternMail
                    ? "Unverified security-pattern mail cannot bypass quiet hours; inspect in app."
                    : "Held during user-configured quiet hours; OS delivery deferred.",
                SafeDeepLinkRoute: deepLink,
                LockScreenTitle: privacy.Title,
                LockScreenBody: privacy.Body,
                CanMutateFromNotificationWithoutReview: false,
                CoalescedGroupKey: groupKey,
                P0Classification: p0);
        }

        return new AccountNotificationPolicyDecision(
            ShouldDeliverToOs: true,
            VisibleInApp: true,
            UpdatesBadge: legacyCategory != NotificationPolicyCategory.NewsletterOrPromotion,
            QueuedForDigest: false,
            DeliveryRoute: NotificationDeliveryRouteKind.OsAndInApp,
            InitialState: NotificationLifecycleState.Delivered,
            ReasonCode: NotificationPolicyReasonCode.SavedPolicy,
            DisclosedReason: "Eligible under account, category, focus, and quiet-hours policy.",
            SafeDeepLinkRoute: deepLink,
            LockScreenTitle: privacy.Title,
            LockScreenBody: privacy.Body,
            CanMutateFromNotificationWithoutReview: false,
            CoalescedGroupKey: groupKey,
            P0Classification: p0);
    }

    public TrackedNotificationLifecycleRecord RecordEvent(
        string notificationId,
        AccountNotificationPolicyRequest request,
        AccountNotificationPolicyDecision decision,
        DateTimeOffset nowUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(notificationId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(decision);

        lock (gate)
        {
            // Coalesce active grouped notification records for the same groupKey before adding the updated one.
            var countInGroup = recordsById.Values.Count(r =>
                string.Equals(r.GroupKey, decision.CoalescedGroupKey, StringComparison.Ordinal) &&
                r.State is NotificationLifecycleState.Delivered or NotificationLifecycleState.Digest);

            var record = new TrackedNotificationLifecycleRecord(
                notificationId,
                request.AccountId,
                request.EntityId,
                decision.CoalescedGroupKey,
                request.Category,
                decision.InitialState,
                decision.UpdatesBadge && decision.InitialState == NotificationLifecycleState.Delivered,
                nowUtc,
                countInGroup > 0
                    ? $"Coalesced ({countInGroup + 1} grouped event(s)): {decision.DisclosedReason}"
                    : decision.DisclosedReason);

            recordsById[notificationId] = record;
            RecomputeAccountBadgeLocked(request.AccountId);
            return record;
        }
    }

    public TrackedNotificationLifecycleRecord TransitionState(
        string notificationId,
        NotificationLifecycleState nextState,
        DateTimeOffset nowUtc,
        string? reason = null)
    {
        lock (gate)
        {
            if (!recordsById.TryGetValue(notificationId, out var existing))
            {
                throw new KeyNotFoundException($"Unknown notification lifecycle id '{notificationId}'.");
            }

            var countsBadge = nextState is NotificationLifecycleState.Delivered or NotificationLifecycleState.Escalated;
            var updated = existing with
            {
                State = nextState,
                CountsTowardBadge = countsBadge,
                UpdatedAtUtc = nowUtc,
                StatusReason = string.IsNullOrWhiteSpace(reason) ? existing.StatusReason : reason
            };

            recordsById[notificationId] = updated;
            RecomputeAccountBadgeLocked(existing.AccountId);
            return updated;
        }
    }

    public int ReconcileCorrectedProviderState(
        string accountId,
        string entityId,
        DateTimeOffset nowUtc,
        string resolutionReason = "Cleared because provider state is already resolved.")
    {
        lock (gate)
        {
            var revoked = 0;
            foreach (var key in recordsById.Keys.ToArray())
            {
                var current = recordsById[key];
                if (!string.Equals(current.AccountId, accountId, StringComparison.Ordinal) ||
                    !string.Equals(current.EntityId, entityId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (current.State is NotificationLifecycleState.Revoked or NotificationLifecycleState.Expired)
                {
                    continue;
                }

                recordsById[key] = current with
                {
                    State = NotificationLifecycleState.Revoked,
                    CountsTowardBadge = false,
                    UpdatedAtUtc = nowUtc,
                    StatusReason = resolutionReason
                };
                revoked++;
            }

            RecomputeAccountBadgeLocked(accountId);
            return revoked;
        }
    }

    public int GetAccountBadgeCount(string accountId)
    {
        lock (gate)
        {
            return activeBadgeCountsByAccount.TryGetValue(accountId, out var count) ? count : 0;
        }
    }

    public IReadOnlyList<TrackedNotificationLifecycleRecord> SnapshotForAccount(string accountId)
    {
        lock (gate)
        {
            return recordsById.Values
                .Where(r => string.Equals(r.AccountId, accountId, StringComparison.Ordinal))
                .ToArray();
        }
    }

    private void RecomputeAccountBadgeLocked(string accountId)
    {
        activeBadgeCountsByAccount[accountId] = recordsById.Values.Count(r =>
            string.Equals(r.AccountId, accountId, StringComparison.Ordinal) && r.CountsTowardBadge);
    }

    private static NotificationPolicyCategory MapToLegacyCategory(
        NotificationPolicyCategoryV2 category,
        P0EventSeverity severity) =>
        severity != P0EventSeverity.None
            ? NotificationPolicyCategory.Critical
            : category switch
            {
                NotificationPolicyCategoryV2.DirectMail => NotificationPolicyCategory.PriorityPerson,
                NotificationPolicyCategoryV2.UnknownSenders => NotificationPolicyCategory.FollowUp,
                NotificationPolicyCategoryV2.Lists => NotificationPolicyCategory.NewsletterOrPromotion,
                NotificationPolicyCategoryV2.ProtectedMail => NotificationPolicyCategory.PriorityPerson,
                NotificationPolicyCategoryV2.Security => NotificationPolicyCategory.SecurityAttention,
                NotificationPolicyCategoryV2.Calendar => NotificationPolicyCategory.CalendarReminder,
                NotificationPolicyCategoryV2.SendFailure => NotificationPolicyCategory.SendAndDraftFailure,
                NotificationPolicyCategoryV2.Cleanup => NotificationPolicyCategory.CleanupSummary,
                NotificationPolicyCategoryV2.FollowUp => NotificationPolicyCategory.FollowUp,
                NotificationPolicyCategoryV2.Import => NotificationPolicyCategory.ImportSummary,
                NotificationPolicyCategoryV2.Ai => NotificationPolicyCategory.DailyBrief,
                NotificationPolicyCategoryV2.AccountHealth => NotificationPolicyCategory.AccountHealth,
                _ => NotificationPolicyCategory.DailyBrief
            };

    private static bool IsCategoryEnabled(NotificationPolicyCategoryV2 category, NotificationPreferences preferences) =>
        category switch
        {
            NotificationPolicyCategoryV2.DirectMail or NotificationPolicyCategoryV2.ProtectedMail =>
                preferences.NotifyPriorityPeople,
            NotificationPolicyCategoryV2.UnknownSenders or NotificationPolicyCategoryV2.Lists =>
                preferences.NotifyNewslettersAndPromotions,
            NotificationPolicyCategoryV2.Security => preferences.NotifySecurityAlerts,
            NotificationPolicyCategoryV2.Calendar or NotificationPolicyCategoryV2.FollowUp =>
                preferences.NotifyFollowUps,
            NotificationPolicyCategoryV2.SendFailure => preferences.NotifySendAndDraftFailures,
            NotificationPolicyCategoryV2.Cleanup or NotificationPolicyCategoryV2.Import =>
                preferences.NotifyCleanupSummaries,
            NotificationPolicyCategoryV2.Ai => preferences.NotifyDailyBrief,
            NotificationPolicyCategoryV2.AccountHealth => preferences.NotifyAccountHealth,
            _ => false
        };

    private static bool IsAllowedByReconciledFocus(
        NotificationPolicyCategoryV2 category,
        string focusMode,
        P0EventClassification p0)
    {
        if (focusMode is not ("Deep Work" or "After Hours"))
        {
            return true;
        }

        if (p0.RequiresInAppReview)
        {
            return true;
        }

        // Reconciled H4-251..290 rule: routine follow-up reminders, lists, digests, and unverified reminders pause in Deep Work/After Hours.
        return category is NotificationPolicyCategoryV2.DirectMail
            or NotificationPolicyCategoryV2.ProtectedMail
            or NotificationPolicyCategoryV2.AccountHealth
            or NotificationPolicyCategoryV2.SendFailure
            or NotificationPolicyCategoryV2.Security;
    }

    private static (string Title, string Body) RenderLockScreenContent(
        AccountNotificationPolicyRequest request,
        string privacyMode) =>
        privacyMode switch
        {
            "Sender and subject" => (request.SpecificTitle, request.SpecificBody),
            "Sender only" when !string.IsNullOrWhiteSpace(request.SourceLabel) =>
                ($"Tapal notification from {request.SourceLabel.Trim()}", request.PrivateBody),
            _ => (request.PrivateTitle, request.PrivateBody)
        };
}
