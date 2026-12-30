// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public sealed partial class MailReminderService
{
    // Production's single Mail route precedes every new Doc24 writer which can
    // create, change, or positively finish a deadline watch. Direct instances
    // without the receipt owner preserve their original document-only path.
    private Task<T> UnderReplyWatchMailRouteAsync<T>(Func<Task<T>> original,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(original);
        return notificationReceipts is null ? original() : RunOwnedAsync();

        async Task<T> RunOwnedAsync()
        {
            await using var route = await ReminderSchedulerProcessLease.AcquireAsync(
                configDirectory, ReminderScheduleRoute.Mail, token);
            return await original();
        }
    }
}
