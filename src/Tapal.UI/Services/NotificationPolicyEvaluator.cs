namespace Tapal.App.Services;

public enum NotificationPolicyCategory
{
    PriorityPerson,
    FollowUp,
    CalendarReminder,
    TaskReminder,
    CleanupSummary,
    ImportSummary,
    SecurityAttention,
    DailyBrief,
    Transaction,
    NewsletterOrPromotion,
    AccountHealth,
    SendAndDraftFailure,
    Critical
}

public sealed record NotificationPolicyRequest(
    NotificationPolicyCategory Category,
    string SpecificTitle,
    string SpecificBody,
    string PrivateTitle,
    string PrivateBody,
    string? SourceLabel = null);

public sealed record NotificationPolicyDecision(
    bool ShouldDeliver,
    string Title,
    string Body,
    string Reason,
    NotificationPolicyReasonCode ReasonCode,
    bool IsHeldByQuietHours = false);

public enum NotificationPolicyReasonCode
{
    ExplicitRequest,
    Critical,
    AccountPolicy,
    CategoryDisabled,
    FocusMode,
    QuietHours,
    SavedPolicy
}

public static class NotificationPolicyEvaluator
{
    public static NotificationPolicyDecision Evaluate(
        NotificationPolicyRequest request,
        NotificationPreferences preferences,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone,
        bool userInitiated = false)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(timeZone);

        var content = RenderContent(request, preferences.PrivacyMode);
        if (userInitiated)
        {
            return new NotificationPolicyDecision(
                true,
                content.Title,
                content.Body,
                "Explicit notification request.",
                NotificationPolicyReasonCode.ExplicitRequest);
        }

        if (request.Category == NotificationPolicyCategory.Critical)
        {
            return new NotificationPolicyDecision(
                true,
                content.Title,
                content.Body,
                "Critical notifications remain eligible.",
                NotificationPolicyReasonCode.Critical);
        }

        if (!IsCategoryEnabled(request.Category, preferences))
        {
            return new NotificationPolicyDecision(
                false,
                content.Title,
                content.Body,
                "This notification category is disabled.",
                NotificationPolicyReasonCode.CategoryDisabled);
        }

        if (!IsAllowedByFocus(request.Category, preferences.FocusMode))
        {
            return new NotificationPolicyDecision(
                false,
                content.Title,
                content.Body,
                $"Held by {preferences.FocusMode} focus mode.",
                NotificationPolicyReasonCode.FocusMode);
        }

        if (preferences.QuietHoursEnabled && IsWithinQuietHours(preferences, nowUtc, timeZone))
        {
            return new NotificationPolicyDecision(
                false,
                content.Title,
                content.Body,
                "Held by quiet hours.",
                NotificationPolicyReasonCode.QuietHours,
                IsHeldByQuietHours: true);
        }

        return new NotificationPolicyDecision(
            true,
            content.Title,
            content.Body,
            "Allowed by saved notification policy.",
            NotificationPolicyReasonCode.SavedPolicy);
    }

    public static AccountNotificationPolicyDecision EvaluateWithFocusReconciliation(
        AccountNotificationPolicyRequest request,
        NotificationPreferences preferences,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone,
        string accountPolicy = NotificationAccountPolicy.UseGlobal) =>
        TapalNotificationPolicyLifecycleService.EvaluateReconciledPolicy(
            request,
            preferences,
            nowUtc,
            timeZone,
            accountPolicy);

    public static bool IsWithinQuietHours(
        NotificationPreferences preferences,
        DateTimeOffset nowUtc,
        TimeZoneInfo timeZone)
    {
        if (!preferences.QuietHoursEnabled ||
            !TimeOnly.TryParse(preferences.QuietHoursStart, out var start) ||
            !TimeOnly.TryParse(preferences.QuietHoursEnd, out var end))
        {
            return false;
        }

        var localTime = TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(nowUtc, timeZone).DateTime);
        if (start == end)
        {
            return true;
        }

        return start < end
            ? localTime >= start && localTime < end
            : localTime >= start || localTime < end;
    }

    private static bool IsCategoryEnabled(
        NotificationPolicyCategory category,
        NotificationPreferences preferences) =>
        category switch
        {
            NotificationPolicyCategory.PriorityPerson => preferences.NotifyPriorityPeople,
            NotificationPolicyCategory.FollowUp or
                NotificationPolicyCategory.CalendarReminder or
                NotificationPolicyCategory.TaskReminder => preferences.NotifyFollowUps,
            NotificationPolicyCategory.CleanupSummary => preferences.NotifyCleanupSummaries,
            NotificationPolicyCategory.ImportSummary => preferences.NotifyCleanupSummaries,
            NotificationPolicyCategory.SecurityAttention => preferences.NotifySecurityAlerts,
            NotificationPolicyCategory.DailyBrief => preferences.NotifyDailyBrief,
            NotificationPolicyCategory.Transaction => preferences.NotifyTransactions,
            NotificationPolicyCategory.NewsletterOrPromotion => preferences.NotifyNewslettersAndPromotions,
            NotificationPolicyCategory.AccountHealth => preferences.NotifyAccountHealth,
            NotificationPolicyCategory.SendAndDraftFailure => preferences.NotifySendAndDraftFailures,
            NotificationPolicyCategory.Critical => true,
            _ => false
        };

    private static bool IsAllowedByFocus(NotificationPolicyCategory category, string focusMode) =>
        focusMode switch
        {
            "Deep Work" => category is
                NotificationPolicyCategory.PriorityPerson or
                NotificationPolicyCategory.FollowUp or
                NotificationPolicyCategory.CalendarReminder or
                NotificationPolicyCategory.TaskReminder or
                NotificationPolicyCategory.AccountHealth or
                NotificationPolicyCategory.SendAndDraftFailure or
                NotificationPolicyCategory.SecurityAttention or
                NotificationPolicyCategory.Critical,
            "After Hours" => category is
                NotificationPolicyCategory.PriorityPerson or
                NotificationPolicyCategory.FollowUp or
                NotificationPolicyCategory.CalendarReminder or
                NotificationPolicyCategory.TaskReminder or
                NotificationPolicyCategory.AccountHealth or
                NotificationPolicyCategory.SendAndDraftFailure or
                NotificationPolicyCategory.SecurityAttention or
                NotificationPolicyCategory.Critical,
            _ => true
        };

    private static (string Title, string Body) RenderContent(
        NotificationPolicyRequest request,
        string privacyMode) =>
        privacyMode switch
        {
            "Sender and subject" => (request.SpecificTitle, request.SpecificBody),
            "Sender only" when !string.IsNullOrWhiteSpace(request.SourceLabel) =>
                request.Category == NotificationPolicyCategory.AccountHealth
                    ? ($"Tapal account alert for {request.SourceLabel.Trim()}", request.PrivateBody)
                    : ($"Tapal notification from {request.SourceLabel.Trim()}", request.PrivateBody),
            _ => (request.PrivateTitle, request.PrivateBody)
        };
}
