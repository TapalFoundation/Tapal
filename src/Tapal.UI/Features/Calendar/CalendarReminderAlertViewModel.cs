using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed class CalendarReminderAlertViewModel
{
    public CalendarReminderAlertViewModel(
        CalendarReminderIdentity identity,
        CalendarEventViewModel calendarEvent,
        int minutesBefore,
        DateTimeOffset reminderAtUtc,
        DateTimeOffset nowUtc,
        bool isDelivered,
        bool isLegacyHistoryAmbiguous = false,
        bool isDeliveryUncertain = false)
    {
        Identity = identity;
        Event = calendarEvent;
        MinutesBefore = minutesBefore;
        ReminderAtUtc = reminderAtUtc.ToUniversalTime();
        NowUtc = nowUtc.ToUniversalTime();
        IsDelivered = isDelivered;
        IsLegacyHistoryAmbiguous = isLegacyHistoryAmbiguous;
        IsDeliveryUncertain = isDeliveryUncertain;
    }

    public CalendarReminderIdentity Identity { get; }

    public string Key => Identity.Key;

    public CalendarEventViewModel Event { get; }

    public int MinutesBefore { get; }

    public DateTimeOffset ReminderAtUtc { get; }

    public DateTimeOffset NowUtc { get; }

    public bool IsDelivered { get; }
    public bool IsLegacyHistoryAmbiguous { get; }
    public bool IsDeliveryUncertain { get; }
    public bool CanNotify => IsDue && !IsDelivered && !IsLegacyHistoryAmbiguous && !IsDeliveryUncertain;

    public bool IsDue => ReminderAtUtc <= NowUtc;

    public string Summary => Event.Summary;

    public string EventTimeLabel => Event.TimeLabel;

    public string ReminderLeadLabel => MinutesBefore == 0
        ? "At start"
        : $"{CalendarTemporalPresentation.ReminderOffsetLabel(MinutesBefore)} before";

    public string StatusLabel => IsDelivered
        ? "Notified"
        : IsDeliveryUncertain
            ? "Held: a previous notification may have been sent; review before retrying"
        : IsLegacyHistoryAmbiguous
            ? "Held: earlier notification history needs review"
        : IsDue
            ? "Due now"
            : $"Upcoming {ReminderAtUtc.ToLocalTime():MMM d, HH:mm}";

    public string DetailLabel => $"{ReminderLeadLabel}; {EventTimeLabel}";

    public string NotificationTitle => $"Tapal reminder: {Summary}";

    public string NotificationBody => $"{EventTimeLabel}. {ReminderLeadLabel}.";

    public string AccessibilityLabel =>
        $"Calendar reminder {Summary}. {StatusLabel}. {DetailLabel}.";
}
