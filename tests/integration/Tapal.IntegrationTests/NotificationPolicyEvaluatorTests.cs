using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class NotificationPolicyEvaluatorTests
{
    private static readonly TimeZoneInfo UtcZone = TimeZoneInfo.CreateCustomTimeZone(
        "Tapal notification policy UTC",
        TimeSpan.Zero,
        "Tapal notification policy UTC",
        "Tapal notification policy UTC");

    private static readonly NotificationPolicyRequest CalendarRequest = new(
        NotificationPolicyCategory.CalendarReminder,
        "Tapal reminder: Board review",
        "Jul 12, 14:00. 15 minutes before.",
        "Tapal has a calendar reminder",
        "Open Tapal to review the event.",
        "Calendar");

    [Theory]
    [InlineData(NotificationAccountPolicy.UseGlobal, NotificationPolicyCategory.CleanupSummary, true)]
    [InlineData(NotificationAccountPolicy.UseGlobal, NotificationPolicyCategory.DailyBrief, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.PriorityPerson, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.FollowUp, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.SecurityAttention, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.AccountHealth, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.SendAndDraftFailure, true)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.CleanupSummary, false)]
    [InlineData(NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.DailyBrief, false)]
    [InlineData(NotificationAccountPolicy.Quiet, NotificationPolicyCategory.SecurityAttention, false)]
    [InlineData(NotificationAccountPolicy.Quiet, NotificationPolicyCategory.Critical, false)]
    public void Account_notification_modes_have_conservative_deterministic_category_boundaries(
        string mode,
        NotificationPolicyCategory category,
        bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, NotificationAccountPolicy.Allows(mode, category));
    }

    [Fact]
    public void Unknown_account_notification_mode_migrates_to_global_without_hiding_mail()
    {
        Assert.Equal(NotificationAccountPolicy.UseGlobal, NotificationAccountPolicy.Normalize(null));
        Assert.Equal(NotificationAccountPolicy.UseGlobal, NotificationAccountPolicy.Normalize("old-value"));
        Assert.Contains("app-wide", NotificationAccountPolicy.Description("old-value"), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(NotificationAccountPolicy.UseGlobal, "Normal", NotificationAccountPolicy.Quiet, NotificationPolicyCategory.DailyBrief, true)]
    [InlineData(NotificationAccountPolicy.UseGlobal, "Deep Work", NotificationAccountPolicy.Quiet, NotificationPolicyCategory.PriorityPerson, false)]
    [InlineData(NotificationAccountPolicy.UseGlobal, "After Hours", NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.PriorityPerson, true)]
    [InlineData(NotificationAccountPolicy.UseGlobal, "After Hours", NotificationAccountPolicy.PriorityOnly, NotificationPolicyCategory.DailyBrief, false)]
    [InlineData(NotificationAccountPolicy.Quiet, "Deep Work", NotificationAccountPolicy.UseGlobal, NotificationPolicyCategory.Critical, false)]
    public void Account_focus_mode_only_tightens_non_normal_focus_policy(
        string accountMode,
        string focusMode,
        string focusAccountMode,
        NotificationPolicyCategory category,
        bool expectedAllowed)
    {
        Assert.Equal(
            expectedAllowed,
            NotificationAccountPolicy.Allows(accountMode, focusMode, focusAccountMode, category));
    }

    [Fact]
    public void Private_policy_hides_calendar_event_details()
    {
        var decision = NotificationPolicyEvaluator.Evaluate(
            CalendarRequest,
            NotificationPreferenceService.Defaults(),
            new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero),
            UtcZone);

        Assert.True(decision.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.SavedPolicy, decision.ReasonCode);
        Assert.Equal("Tapal has a calendar reminder", decision.Title);
        Assert.Equal("Open Tapal to review the event.", decision.Body);
        Assert.DoesNotContain("Board review", decision.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void Sender_only_and_subject_policies_reveal_only_the_selected_detail_level()
    {
        var senderOnly = NotificationPolicyEvaluator.Evaluate(
            CalendarRequest,
            NotificationPreferenceService.Defaults() with { PrivacyMode = "Sender only" },
            new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero),
            UtcZone);
        var subject = NotificationPolicyEvaluator.Evaluate(
            CalendarRequest,
            NotificationPreferenceService.Defaults() with { PrivacyMode = "Sender and subject" },
            new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero),
            UtcZone);

        Assert.Equal("Tapal notification from Calendar", senderOnly.Title);
        Assert.DoesNotContain("Board review", senderOnly.Title, StringComparison.Ordinal);
        Assert.Equal(CalendarRequest.SpecificTitle, subject.Title);
        Assert.Equal(CalendarRequest.SpecificBody, subject.Body);
    }

    [Theory]
    [InlineData("22:00", true)]
    [InlineData("06:59", true)]
    [InlineData("07:00", false)]
    [InlineData("12:00", false)]
    public void Overnight_quiet_hours_have_deterministic_boundaries(string utcTime, bool expectedHeld)
    {
        var preferences = NotificationPreferenceService.Defaults() with
        {
            QuietHoursEnabled = true,
            QuietHoursStart = "22:00",
            QuietHoursEnd = "07:00"
        };
        var time = TimeOnly.Parse(utcTime);
        var now = new DateTimeOffset(2026, 7, 12, time.Hour, time.Minute, 0, TimeSpan.Zero);

        var decision = NotificationPolicyEvaluator.Evaluate(CalendarRequest, preferences, now, UtcZone);

        Assert.Equal(!expectedHeld, decision.ShouldDeliver);
        Assert.Equal(expectedHeld, decision.IsHeldByQuietHours);
    }

    [Fact]
    public void Category_policy_holds_automatic_followups_but_explicit_request_still_respects_privacy()
    {
        var preferences = NotificationPreferenceService.Defaults() with
        {
            NotifyFollowUps = false,
            PrivacyMode = "Private"
        };
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

        var automatic = NotificationPolicyEvaluator.Evaluate(CalendarRequest, preferences, now, UtcZone);
        var explicitRequest = NotificationPolicyEvaluator.Evaluate(
            CalendarRequest,
            preferences,
            now,
            UtcZone,
            userInitiated: true);

        Assert.False(automatic.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, automatic.ReasonCode);
        Assert.Contains("category is disabled", automatic.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.True(explicitRequest.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.ExplicitRequest, explicitRequest.ReasonCode);
        Assert.Equal(CalendarRequest.PrivateTitle, explicitRequest.Title);
        Assert.Equal(CalendarRequest.PrivateBody, explicitRequest.Body);
    }

    [Fact]
    public void Account_health_is_focus_eligible_user_controlled_and_uses_account_specific_sender_only_copy()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.AccountHealth,
            "Work needs sign-in",
            "Open Tapal to review account health and recovery steps.",
            "Tapal needs attention for one account",
            "Open Tapal to review account health and recovery steps.",
            "Work");
        var preferences = NotificationPreferenceService.Defaults() with
        {
            PrivacyMode = "Sender only",
            FocusMode = "Deep Work"
        };
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

        var allowed = NotificationPolicyEvaluator.Evaluate(request, preferences, now, UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifyAccountHealth = false },
            now,
            UtcZone);

        Assert.True(allowed.ShouldDeliver);
        Assert.Equal("Tapal account alert for Work", allowed.Title);
        Assert.DoesNotContain("sign-in", allowed.Title, StringComparison.OrdinalIgnoreCase);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
    }

    [Fact]
    public void Send_and_draft_failures_are_focus_eligible_user_controlled_and_sender_only_stays_private()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.SendAndDraftFailure,
            "Tapal could not confirm whether a private subject was sent",
            "Open Tapal Diagnostics to inspect Sent or Drafts.",
            "Tapal needs review for one outgoing item",
            "Open Tapal Diagnostics and inspect Sent or Drafts before retrying or discarding local work.");
        var preferences = NotificationPreferenceService.Defaults() with
        {
            PrivacyMode = "Sender only",
            FocusMode = "Deep Work"
        };
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

        var allowed = NotificationPolicyEvaluator.Evaluate(request, preferences, now, UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifySendAndDraftFailures = false },
            now,
            UtcZone);

        Assert.True(allowed.ShouldDeliver);
        Assert.Equal(request.PrivateTitle, allowed.Title);
        Assert.Equal(request.PrivateBody, allowed.Body);
        Assert.DoesNotContain("private subject", allowed.Title, StringComparison.OrdinalIgnoreCase);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
    }

    [Fact]
    public void Priority_person_mail_is_focus_eligible_user_controlled_and_respects_preview_level()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.PriorityPerson,
            "Maya Chen: Private board subject",
            "Open Tapal to review new mail from people you marked VIP.",
            "Tapal has one new priority message",
            "Open Tapal to review new mail from people you marked VIP.",
            "Maya Chen");
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);
        var senderOnlyPreferences = NotificationPreferenceService.Defaults() with
        {
            PrivacyMode = "Sender only",
            FocusMode = "After Hours"
        };

        var senderOnly = NotificationPolicyEvaluator.Evaluate(request, senderOnlyPreferences, now, UtcZone);
        var subject = NotificationPolicyEvaluator.Evaluate(
            request,
            senderOnlyPreferences with { PrivacyMode = "Sender and subject" },
            now,
            UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            senderOnlyPreferences with { NotifyPriorityPeople = false },
            now,
            UtcZone);

        Assert.True(senderOnly.ShouldDeliver);
        Assert.Equal("Tapal notification from Maya Chen", senderOnly.Title);
        Assert.DoesNotContain("Private board subject", senderOnly.Title, StringComparison.Ordinal);
        Assert.Equal(request.SpecificTitle, subject.Title);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
    }

    [Fact]
    public void Cleanup_outcomes_are_user_controlled_digest_level_and_respect_preview_level()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.CleanupSummary,
            "Archive for Private board mail finished",
            "12 of 12 tracked items resolved. Open Cleaning Assistant to review the completed batch history.",
            "Cleaning Assistant finished one cleanup batch",
            "Open Cleaning Assistant to review the completed batch history.");
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);
        var senderOnlyPreferences = NotificationPreferenceService.Defaults() with
        {
            PrivacyMode = "Sender only"
        };

        var senderOnly = NotificationPolicyEvaluator.Evaluate(request, senderOnlyPreferences, now, UtcZone);
        var subject = NotificationPolicyEvaluator.Evaluate(
            request,
            senderOnlyPreferences with { PrivacyMode = "Sender and subject" },
            now,
            UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            senderOnlyPreferences with { NotifyCleanupSummaries = false },
            now,
            UtcZone);
        var focused = NotificationPolicyEvaluator.Evaluate(
            request,
            senderOnlyPreferences with { FocusMode = "Deep Work" },
            now,
            UtcZone);

        Assert.True(senderOnly.ShouldDeliver);
        Assert.Equal(request.PrivateTitle, senderOnly.Title);
        Assert.DoesNotContain("Private board mail", senderOnly.Title, StringComparison.Ordinal);
        Assert.Equal(request.SpecificTitle, subject.Title);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
        Assert.False(focused.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.FocusMode, focused.ReasonCode);
    }

    [Fact]
    public void Import_outcomes_share_the_explicit_bulk_summary_preference_and_stay_private_by_default()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.ImportSummary,
            "Apple Mail import completed",
            "Imported 42 items; skipped 3; 2 need review.",
            "One local import needs your review",
            "Open Import & Migration in Settings to review the result. Source paths and imported content are hidden.");
        var preferences = NotificationPreferenceService.Defaults();
        var now = new DateTimeOffset(2026, 7, 12, 12, 0, 0, TimeSpan.Zero);

        var allowed = NotificationPolicyEvaluator.Evaluate(request, preferences, now, UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifyCleanupSummaries = false },
            now,
            UtcZone);
        var focused = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { FocusMode = "Deep Work" },
            now,
            UtcZone);

        Assert.True(allowed.ShouldDeliver);
        Assert.Equal(request.PrivateTitle, allowed.Title);
        Assert.DoesNotContain("Apple Mail", allowed.Title, StringComparison.Ordinal);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
        Assert.False(focused.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.FocusMode, focused.ReasonCode);
    }

    [Fact]
    public void Security_attention_is_user_controlled_private_and_allowed_during_focus()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.SecurityAttention,
            "Security Desk: New sign-in detected",
            "Open Tapal to review. Tapal has not verified the sender or claimed the message is genuine.",
            "Tapal found one new account-security message",
            "Open Tapal to review. Tapal has not verified the sender or claimed the message is genuine.",
            "Security Desk");
        var preferences = NotificationPreferenceService.Defaults();
        var now = new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero);

        var privateDecision = NotificationPolicyEvaluator.Evaluate(request, preferences, now, UtcZone);
        var disabled = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifySecurityAlerts = false },
            now,
            UtcZone);
        var focused = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { FocusMode = "Deep Work" },
            now,
            UtcZone);

        Assert.True(privateDecision.ShouldDeliver);
        Assert.Equal(request.PrivateTitle, privateDecision.Title);
        Assert.DoesNotContain("Security Desk", privateDecision.Title, StringComparison.Ordinal);
        Assert.False(disabled.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, disabled.ReasonCode);
        Assert.True(focused.ShouldDeliver);
    }

    [Fact]
    public void Daily_brief_defaults_off_is_count_only_and_focus_held_when_enabled()
    {
        var request = new NotificationPolicyRequest(
            NotificationPolicyCategory.DailyBrief,
            "Your Tapal Daily Brief is ready",
            "120 unread, 3 flagged, 1 due reminder, and 2 mail actions need review.",
            "Your Tapal Daily Brief is ready",
            "120 unread, 3 flagged, 1 due reminder, and 2 mail actions need review.");
        var preferences = NotificationPreferenceService.Defaults();
        var now = new DateTimeOffset(2026, 7, 13, 12, 0, 0, TimeSpan.Zero);

        var defaultDecision = NotificationPolicyEvaluator.Evaluate(request, preferences, now, UtcZone);
        var enabled = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifyDailyBrief = true },
            now,
            UtcZone);
        var focused = NotificationPolicyEvaluator.Evaluate(
            request,
            preferences with { NotifyDailyBrief = true, FocusMode = "Deep Work" },
            now,
            UtcZone);

        Assert.False(defaultDecision.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.CategoryDisabled, defaultDecision.ReasonCode);
        Assert.True(enabled.ShouldDeliver);
        Assert.Equal(request.PrivateBody, enabled.Body);
        Assert.False(focused.ShouldDeliver);
        Assert.Equal(NotificationPolicyReasonCode.FocusMode, focused.ReasonCode);
    }

    [Fact]
    public async Task Platform_delivery_contract_requires_authorization_and_records_only_accepted_requests()
    {
        var root = Directory.CreateTempSubdirectory("tapal-notification-platform-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            platform.SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus.NotDetermined);
            var request = new NotificationRequest(
                "Tapal reminder",
                "Open Tapal.",
                "fixture-reminder",
                NotificationActivationTarget.Mail);

            var blocked = await platform.ShowNotificationAsync(request, CancellationToken.None);

            Assert.False(blocked.Succeeded);
            Assert.Equal(NotificationAuthorizationStatus.NotDetermined, blocked.AuthorizationStatus);
            Assert.Empty(platform.Notifications);
            Assert.Equal(
                NotificationAuthorizationStatus.Authorized,
                await platform.RequestNotificationAuthorizationAsync(CancellationToken.None));

            var delivered = await platform.ShowNotificationAsync(request, CancellationToken.None);
            var badge = await platform.SetBadgeCountAsync(3, CancellationToken.None);

            Assert.True(delivered.Succeeded);
            Assert.True(badge.Succeeded);
            Assert.Single(platform.Notifications);
            Assert.Equal(NotificationActivationTarget.Mail, platform.Notifications[0].ActivationTarget);
            Assert.Equal(3, platform.LastBadgeCount);

            var scheduled = await platform.ScheduleNotificationAsync(
                new ScheduledNotificationRequest(
                    request with { ActionId = "tapal.mail-reminder.fixture" },
                    DateTimeOffset.UtcNow.AddHours(1)),
                CancellationToken.None);
            var replaced = await platform.ScheduleNotificationAsync(
                new ScheduledNotificationRequest(
                    request with { ActionId = "tapal.mail-reminder.fixture" },
                    DateTimeOffset.UtcNow.AddHours(2)),
                CancellationToken.None);

            Assert.True(scheduled.Succeeded);
            Assert.True(replaced.Succeeded);
            var pending = Assert.Single(platform.ScheduledNotifications);
            Assert.Equal("tapal.mail-reminder.fixture", pending.Notification.ActionId);
            Assert.True(pending.DeliverAtUtc > DateTimeOffset.UtcNow.AddHours(1));
            var cancelled = await platform.CancelScheduledNotificationsAsync(
                "tapal.mail-reminder.",
                CancellationToken.None);
            Assert.True(cancelled.Succeeded);
            Assert.Empty(platform.ScheduledNotifications);

            var activatedTargets = new List<NotificationActivationTarget>();
            platform.NotificationActivated += (_, args) => activatedTargets.Add(args.Target);
            platform.RaiseNotificationActivatedForTesting(NotificationActivationTarget.Support);

            Assert.Equal([NotificationActivationTarget.Support], activatedTargets);
            Assert.Equal(NotificationActivationTarget.Support, platform.TakePendingNotificationActivation());
            Assert.Null(platform.TakePendingNotificationActivation());

            platform.SetNotificationAuthorizationStatusForTesting(NotificationAuthorizationStatus.Denied);
            var denied = await platform.ShowNotificationAsync(request with { ActionId = "fixture-denied" }, CancellationToken.None);

            Assert.False(denied.Succeeded);
            Assert.Equal(NotificationAuthorizationStatus.Denied, denied.AuthorizationStatus);
            Assert.Single(platform.Notifications);
            var deniedBadge = await platform.SetBadgeCountAsync(9, CancellationToken.None);
            Assert.False(deniedBadge.Succeeded);
            Assert.Equal(3, platform.LastBadgeCount);
            var deniedSchedule = await platform.ScheduleNotificationAsync(
                new ScheduledNotificationRequest(
                    request with { ActionId = "tapal.mail-reminder.denied" },
                    DateTimeOffset.UtcNow.AddHours(1)),
                CancellationToken.None);
            Assert.False(deniedSchedule.Succeeded);
            Assert.Empty(platform.ScheduledNotifications);
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
