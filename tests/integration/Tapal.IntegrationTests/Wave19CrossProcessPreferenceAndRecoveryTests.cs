using System.Diagnostics;
using System.Text;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave19CrossProcessPreferenceAndRecoveryTests
{
    [Fact]
    public async Task Owner_only_cross_process_lock_blocks_competing_instance_and_uses_owner_only_permissions()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w19-lock-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var targetPath = Path.Combine(platform.Paths.ConfigDirectory, "shell-layout-preferences.json");
            var lockPath = targetPath + ".lock";

            await using (var first = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                             targetPath,
                             CancellationToken.None,
                             timeout: TimeSpan.FromSeconds(2)))
            {
                if (!OperatingSystem.IsWindows())
                {
                    var mode = File.GetUnixFileMode(lockPath);
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
                }

                await Assert.ThrowsAsync<TimeoutException>(() =>
                    OwnerOnlyCrossProcessFileLock.AcquireAsync(
                        targetPath,
                        CancellationToken.None,
                        timeout: TimeSpan.FromMilliseconds(120)));
            }

            await using var second = await OwnerOnlyCrossProcessFileLock.AcquireAsync(
                targetPath,
                CancellationToken.None,
                timeout: TimeSpan.FromSeconds(2));
            Assert.NotNull(second);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Shell_layout_external_lock_and_pre_reset_damaged_backup_preserve_recovery_and_capture()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w19-shell-layout-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var configPath = Path.Combine(platform.Paths.ConfigDirectory, "shell-layout-preferences.json");
            var serviceA = new ShellLayoutPreferenceService(platform);
            var serviceB = new ShellLayoutPreferenceService(platform);

            var custom = ShellLayoutPreferenceService.Defaults() with
            {
                AccountRailWidth = 280,
                ConversationListWidth = 360
            };

            // Holding the cross-process lock blocks a second ShellLayoutPreferenceService instance.
            await using (await OwnerOnlyCrossProcessFileLock.AcquireAsync(configPath, CancellationToken.None))
            {
                using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    serviceB.SaveAsync(custom, shortTimeout.Token));
            }

            await serviceA.SaveAsync(custom, CancellationToken.None);
            Assert.Equal(280, (await serviceB.LoadAsync(CancellationToken.None)).AccountRailWidth);

            // Corrupt the layout document and confirm ordinary save fails closed while explicit Reset
            // backs up the exact damaged bytes atomically before writing defaults.
            const string damagedContent = "{damaged-shell-layout-state\n";
            await File.WriteAllTextAsync(configPath, damagedContent);

            await Assert.ThrowsAsync<IOException>(() =>
                serviceA.SaveAsync(custom with { AccountRailWidth = 310 }, CancellationToken.None));
            Assert.Equal(damagedContent, await File.ReadAllTextAsync(configPath));

            var (recoveredLoad, recoveredFlag) = await serviceA.LoadWithStatusAsync(CancellationToken.None);
            Assert.True(recoveredFlag);
            Assert.Equal(ShellLayoutPreferenceService.Defaults(), recoveredLoad);

            var resetResult = await serviceA.ResetAsync(CancellationToken.None);
            Assert.Equal(ShellLayoutPreferenceService.Defaults(), resetResult);

            var (afterReset, recoveredAfterReset) = await serviceB.LoadWithStatusAsync(CancellationToken.None);
            Assert.False(recoveredAfterReset);
            Assert.Equal(ShellLayoutPreferenceService.Defaults(), afterReset);

            var backups = Directory.GetFiles(
                platform.Paths.ConfigDirectory,
                "shell-layout-preferences-damaged-*.bak");
            var backupPath = Assert.Single(backups);
            Assert.Equal(damagedContent, await File.ReadAllTextAsync(backupPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(
                    UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(backupPath));
            }

            // Ensure damaged backup filename never matches ProfileDocumentCapture's
            // unregistered sidecar rejection prefixes (`<name>.` or `.<name>.`).
            var backupName = Path.GetFileName(backupPath);
            Assert.False(backupName.StartsWith("shell-layout-preferences.json.", StringComparison.OrdinalIgnoreCase));
            Assert.False(backupName.StartsWith(".shell-layout-preferences.json.", StringComparison.OrdinalIgnoreCase));

            var savedAgain = custom with { ContextRailWidth = 300 };
            await serviceA.SaveAsync(savedAgain, CancellationToken.None);
            Assert.Equal(300, (await serviceB.LoadAsync(CancellationToken.None)).ContextRailWidth);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Notification_and_viewing_preferences_serialize_across_instances_and_backup_damaged_state_on_reset()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w19-pref-backup-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);

            var notificationPath = Path.Combine(platform.Paths.ConfigDirectory, "notification-preferences.json");
            var notificationA = new NotificationPreferenceService(platform);
            var notificationB = new NotificationPreferenceService(platform);

            await using (await OwnerOnlyCrossProcessFileLock.AcquireAsync(notificationPath, CancellationToken.None))
            {
                using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    notificationB.SaveAsync(NotificationPreferenceService.Defaults(), shortTimeout.Token));
            }

            const string damagedNotification = "{not-valid-notification-json";
            await File.WriteAllTextAsync(notificationPath, damagedNotification);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                notificationA.SaveAsync(NotificationPreferenceService.Defaults(), CancellationToken.None));
            Assert.Equal(damagedNotification, await File.ReadAllTextAsync(notificationPath));

            var resetNotifications = await notificationA.ResetAsync(CancellationToken.None);
            Assert.Equal(NotificationPreferenceService.Defaults(), resetNotifications);
            var notificationBackup = Assert.Single(Directory.GetFiles(
                platform.Paths.ConfigDirectory,
                "notification-preferences-damaged-*.bak"));
            Assert.Equal(damagedNotification, await File.ReadAllTextAsync(notificationBackup));

            var viewingPath = Path.Combine(platform.Paths.ConfigDirectory, "mail-viewing-preferences.json");
            var viewingA = new MailViewingPreferenceService(platform);
            const string damagedViewing = "{not-valid-viewing-json";
            await File.WriteAllTextAsync(viewingPath, damagedViewing);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                viewingA.SaveAsync(groupConversations: true, CancellationToken.None));

            var resetViewing = await viewingA.ResetAsync(CancellationToken.None);
            Assert.Equal(MailViewingPreferenceService.Defaults(), resetViewing);
            var viewingBackup = Assert.Single(Directory.GetFiles(
                platform.Paths.ConfigDirectory,
                "mail-viewing-preferences-damaged-*.bak"));
            Assert.Equal(damagedViewing, await File.ReadAllTextAsync(viewingBackup));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Notification_and_run_history_stores_fence_cross_instance_writes_and_send_draft_fails_closed()
    {
        var root = Directory.CreateTempSubdirectory("tapal-w19-stores-lock-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var now = DateTimeOffset.UtcNow;

            var sendDraftPath = Path.Combine(platform.Paths.ConfigDirectory, "send-draft-attention-notifications.json");
            var sendDraft = new SendDraftAttentionNotificationStateStore(platform);
            await using (await OwnerOnlyCrossProcessFileLock.AcquireAsync(sendDraftPath, CancellationToken.None))
            {
                using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    sendDraft.ObserveAsync([], isCompleteSnapshot: true, now, shortTimeout.Token));
            }

            await File.WriteAllTextAsync(sendDraftPath, "{corrupt-send-draft");
            var damagedOp = new QueuedMailOperation(
                "op-damaged-test",
                MessageOperationKind.Send,
                "acct-1",
                MessageId: null,
                CreatedAt: now,
                SerializedPayload: "{}",
                AttemptCount: 0,
                RequiresReview: true);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                sendDraft.ObserveAsync([damagedOp], isCompleteSnapshot: true, now, CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                sendDraft.ListAsync(CancellationToken.None));
            Assert.Equal("{corrupt-send-draft", await File.ReadAllTextAsync(sendDraftPath));

            var lockedTargets = new[]
            {
                Path.Combine(platform.Paths.ConfigDirectory, "priority-person-notifications.json"),
                Path.Combine(platform.Paths.ConfigDirectory, "security-attention-notifications.json"),
                Path.Combine(platform.Paths.ConfigDirectory, "cleanup-outcome-notifications.json"),
                Path.Combine(platform.Paths.ConfigDirectory, "account-health-notifications.json"),
                Path.Combine(platform.Paths.ConfigDirectory, "daily-brief-notifications.json"),
                Path.Combine(platform.Paths.ConfigDirectory, "import-run-outcomes.json")
            };

            var priority = new PriorityPersonNotificationStateStore(platform);
            var security = new SecurityAttentionNotificationStateStore(platform);
            var cleanup = new CleanupOutcomeNotificationStateStore(platform);
            var health = new AccountHealthNotificationStateStore(platform);
            var brief = new DailyBriefNotificationStateStore(platform);
            var importRuns = new ImportRunOutcomeStore(platform);

            var lockActions = new Func<CancellationToken, Task>[]
            {
                ct => priority.ObserveAsync([], true, false, now, ct),
                ct => security.ObserveAsync([], true, false, now, ct),
                ct => cleanup.ObserveAsync([], true, false, now, ct),
                ct => health.ObserveAsync(new Dictionary<string, SyncHealth>(), now, ct),
                ct => brief.ObserveAsync(new DailyBriefNotificationCandidate(now.ToString("yyyy-MM-dd"), 0, 0, 0, 0), true, now, ct),
                ct => importRuns.ListAsync(ct)
            };

            for (var index = 0; index < lockedTargets.Length; index++)
            {
                await using (await OwnerOnlyCrossProcessFileLock.AcquireAsync(lockedTargets[index], CancellationToken.None))
                {
                    using var shortTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lockActions[index](shortTimeout.Token));
                }

                await lockActions[index](CancellationToken.None);
            }
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static void DeleteTemporaryRoot(string root)
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
