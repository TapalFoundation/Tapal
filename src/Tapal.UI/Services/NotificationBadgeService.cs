using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Services;

public enum NotificationBadgeMode
{
    NeedsAttention,
    PriorityUnread,
    AllUnread,
    NeedsResponse,
    Off
}

public sealed record NotificationBadgeSnapshot(
    NotificationBadgeMode Mode,
    int AppliedCount,
    long AllUnread,
    long PriorityUnread,
    long NeedsResponse,
    long DueSnoozed,
    long OperationAttention,
    long AccountAttention,
    DateTimeOffset CalculatedAtUtc,
    NotificationDeliveryResult DeliveryResult)
{
    public long NeedsAttention =>
        PriorityUnread + NeedsResponse + DueSnoozed + OperationAttention + AccountAttention;
}

public sealed class NotificationBadgeService
{
    private readonly ILocalMailStore localStore;
    private readonly INotificationBadgeStore badgeStore;
    private readonly MailReminderService reminderService;
    private readonly AccountConfigurationStore accountConfigurationStore;
    private readonly IPlatformServices platformServices;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim refreshGate = new(1, 1);

    public NotificationBadgeService(
        ILocalMailStore localStore,
        INotificationBadgeStore badgeStore,
        MailReminderService reminderService,
        AccountConfigurationStore accountConfigurationStore,
        IPlatformServices platformServices,
        TimeProvider? timeProvider = null)
    {
        this.localStore = localStore;
        this.badgeStore = badgeStore;
        this.reminderService = reminderService;
        this.accountConfigurationStore = accountConfigurationStore;
        this.platformServices = platformServices;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<NotificationBadgeSnapshot> RefreshAsync(
        string mode,
        CancellationToken cancellationToken,
        Func<int, CancellationToken, Task<NotificationDeliveryResult>>? publishBadge = null)
    {
        await refreshGate.WaitAsync(cancellationToken);
        try
        {
            var normalizedMode = ParseMode(mode);
            var now = timeProvider.GetUtcNow();
            if (normalizedMode == NotificationBadgeMode.Off)
            {
                var cleared = await (publishBadge is null
                    ? platformServices.SetBadgeCountAsync(0, cancellationToken)
                    : publishBadge(0, cancellationToken));
                return new NotificationBadgeSnapshot(
                    normalizedMode,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    now,
                    cleared);
            }

            var mailboxState = await badgeStore.GetNotificationBadgeMailboxStateAsync(cancellationToken);
            var enabledAccountIds = (await localStore.ListAccountsAsync(cancellationToken))
                .Where(account => account.IsEnabled &&
                    !LegacySampleMailboxIdentity.IsReservedAccountId(account.Id))
                .Select(account => account.Id)
                .ToHashSet(StringComparer.Ordinal);
            var dueReminders = (await reminderService.ListOpenAsync(cancellationToken))
                .Where(reminder =>
                    reminder.DueAtUtc <= now &&
                    enabledAccountIds.Contains(reminder.AccountId))
                .ToArray();
            var needsResponse = dueReminders.LongCount(reminder => reminder.Kind == MailReminderKind.FollowUp);
            var dueSnoozed = dueReminders.LongCount(reminder => reminder.Kind == MailReminderKind.Snooze);
            var accountAttention = (await accountConfigurationStore.ListAsync(cancellationToken))
                .LongCount(account =>
                    enabledAccountIds.Contains(account.AccountId) &&
                    (account.SyncPolicy?.IsEnabled ?? true) &&
                    IsAttentionHealth(account.Health));
            var needsAttention =
                mailboxState.PriorityUnread +
                needsResponse +
                dueSnoozed +
                mailboxState.OperationAttention +
                accountAttention;
            var selectedCount = normalizedMode switch
            {
                NotificationBadgeMode.AllUnread => mailboxState.AllUnread,
                NotificationBadgeMode.PriorityUnread => mailboxState.PriorityUnread,
                NotificationBadgeMode.NeedsResponse => needsResponse,
                _ => needsAttention
            };
            var appliedCount = (int)Math.Clamp(selectedCount, 0, int.MaxValue);
            var delivery = await (publishBadge is null
                ? platformServices.SetBadgeCountAsync(appliedCount, cancellationToken)
                : publishBadge(appliedCount, cancellationToken));

            return new NotificationBadgeSnapshot(
                normalizedMode,
                appliedCount,
                mailboxState.AllUnread,
                mailboxState.PriorityUnread,
                needsResponse,
                dueSnoozed,
                mailboxState.OperationAttention,
                accountAttention,
                now,
                delivery);
        }
        finally
        {
            refreshGate.Release();
        }
    }

    public static NotificationBadgeMode ParseMode(string? mode) =>
        NotificationPreferenceService.NormalizeBadgeMode(mode) switch
        {
            "Priority unread" => NotificationBadgeMode.PriorityUnread,
            "All unread" => NotificationBadgeMode.AllUnread,
            "Needs response" => NotificationBadgeMode.NeedsResponse,
            "Off" => NotificationBadgeMode.Off,
            _ => NotificationBadgeMode.NeedsAttention
        };

    private static bool IsAttentionHealth(SyncHealth? health) =>
        health?.State is SyncHealthState.AuthExpired or
            SyncHealthState.Faulted or
            SyncHealthState.ManualActionRequired or
            SyncHealthState.NeedsAppPassword or
            SyncHealthState.Offline or
            SyncHealthState.RateLimited or
            SyncHealthState.ServerRejected;
}
