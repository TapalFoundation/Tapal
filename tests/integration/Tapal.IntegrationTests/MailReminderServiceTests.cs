using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class MailReminderServiceTests
{
    [Fact]
    public async Task Schema_one_reminders_migrate_without_claiming_native_schedule_ownership()
    {
        var root = Directory.CreateTempSubdirectory("tapal-mail-reminder-schema-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            await File.WriteAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "mail-reminders.json"),
                """
                {
                  "schemaVersion": 1,
                  "reminders": [
                    {
                      "id": "followup-message-legacy",
                      "messageId": "message-legacy",
                      "accountId": "account-legacy",
                      "subject": "Legacy private subject",
                      "sender": "legacy@example.com",
                      "kind": "FollowUp",
                      "dueAtUtc": "2030-07-13T12:00:00+00:00",
                      "createdAtUtc": "2030-07-12T12:00:00+00:00",
                      "isCompleted": false,
                      "note": "Legacy private note",
                      "notifiedAtUtc": null
                    }
                  ]
                }
                """);

            var migrated = Assert.Single(await new MailReminderService(platform).ListOpenAsync(CancellationToken.None));

            Assert.Equal("followup-message-legacy", migrated.Id);
            Assert.Null(migrated.NativeScheduledAtUtc);
            Assert.Null(migrated.NativeScheduledForUtc);
            var encrypted = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "mail-reminders.json"));
            Assert.Contains("AES-256-GCM", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain("Legacy private subject", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain("legacy@example.com", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain("Legacy private note", encrypted, StringComparison.Ordinal);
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

    [Fact]
    public async Task Notification_state_persists_and_rescheduling_makes_the_reminder_eligible_again()
    {
        var root = Directory.CreateTempSubdirectory("tapal-mail-reminder-").FullName;
        try
        {
            var service = new MailReminderService(new LocalDevelopmentPlatformServices(root));
            var dueAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            var saved = await service.SaveAsync(
                "message-1",
                "account-1",
                "Private subject",
                "sender@example.com",
                MailReminderKind.FollowUp,
                dueAt,
                "Private note",
                CancellationToken.None);

            var notifiedAt = DateTimeOffset.UtcNow;
            await service.MarkNotifiedAsync([saved.Id], notifiedAt, CancellationToken.None);

            var notified = Assert.Single(await service.ListOpenAsync(CancellationToken.None));
            Assert.Equal(notifiedAt.ToUniversalTime(), notified.NotifiedAtUtc);

            var rescheduled = await service.SaveAsync(
                "message-1",
                "account-1",
                "Private subject",
                "sender@example.com",
                MailReminderKind.FollowUp,
                dueAt.AddHours(1),
                "Updated private note",
                CancellationToken.None);

            Assert.Null(rescheduled.NotifiedAtUtc);
            Assert.Null(Assert.Single(await service.ListOpenAsync(CancellationToken.None)).NotifiedAtUtc);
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

    [Fact]
    public async Task Completed_reminders_are_not_changed_by_a_stale_notification_result()
    {
        var root = Directory.CreateTempSubdirectory("tapal-mail-reminder-complete-").FullName;
        try
        {
            var service = new MailReminderService(new LocalDevelopmentPlatformServices(root));
            var saved = await service.SaveAsync(
                "message-2",
                "account-1",
                "Subject",
                "sender@example.com",
                MailReminderKind.Snooze,
                DateTimeOffset.UtcNow.AddMinutes(-5),
                "Note",
                CancellationToken.None);

            await service.CompleteAsync(saved.Id, CancellationToken.None);
            await service.MarkNotifiedAsync([saved.Id], DateTimeOffset.UtcNow, CancellationToken.None);

            Assert.Empty(await service.ListOpenAsync(CancellationToken.None));
            var encrypted = await File.ReadAllTextAsync(
                Path.Combine(root, "config", "mail-reminders.json"));
            Assert.Contains("AES-256-GCM", encrypted, StringComparison.Ordinal);
            Assert.DoesNotContain("sender@example.com", encrypted, StringComparison.Ordinal);
            Assert.Empty(await service.ListOpenAsync(CancellationToken.None));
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
