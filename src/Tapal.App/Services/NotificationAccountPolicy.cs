namespace Tapal.App.Services;

public static class NotificationAccountPolicy
{
    public const string UseGlobal = "Use Global";
    public const string PriorityOnly = "Priority Only";
    public const string Quiet = "Quiet";

    public static string Normalize(string? mode) =>
        mode?.Trim() switch
        {
            PriorityOnly => PriorityOnly,
            Quiet => Quiet,
            _ => UseGlobal
        };

    public static bool Allows(string? mode, NotificationPolicyCategory category) =>
        Normalize(mode) switch
        {
            Quiet => false,
            PriorityOnly => category is
                NotificationPolicyCategory.PriorityPerson or
                NotificationPolicyCategory.FollowUp or
                NotificationPolicyCategory.CalendarReminder or
                NotificationPolicyCategory.SecurityAttention or
                NotificationPolicyCategory.AccountHealth or
                NotificationPolicyCategory.SendAndDraftFailure or
                NotificationPolicyCategory.Critical,
            _ => true
        };

    public static bool Allows(
        string? mode,
        string? focusMode,
        string? focusNotificationMode,
        NotificationPolicyCategory category)
    {
        if (!Allows(mode, category))
        {
            return false;
        }

        return NotificationPreferenceService.NormalizeFocusMode(focusMode) ==
               NotificationPreferenceService.DefaultFocusMode ||
               Allows(focusNotificationMode, category);
    }

    public static string Description(string? mode) =>
        Normalize(mode) switch
        {
            PriorityOnly => "Priority people, due reminders, security, account health, and send or draft failures may interrupt.",
            Quiet => "This account stays in Tapal without system notifications.",
            _ => "This account follows the app-wide notification categories, Focus mode, and quiet hours."
        };

    public static string FocusDescription(string? mode) =>
        Normalize(mode) switch
        {
            PriorityOnly => "During Deep Work or After Hours, only priority people, due reminders, security, account health, and send or draft failures may interrupt.",
            Quiet => "During Deep Work or After Hours, this account stays quiet while mail, sync, and badges continue.",
            _ => "During Deep Work or After Hours, this account follows the app-wide Focus policy."
        };
}
