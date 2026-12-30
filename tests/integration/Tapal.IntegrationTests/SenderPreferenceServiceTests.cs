using System.Text.Json;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class SenderPreferenceServiceTests
{
    [Fact]
    public async Task Schema_one_migrates_without_creating_sender_interruptions()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sender-preference-migration-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "sender-preferences.json");
            await File.WriteAllTextAsync(
                path,
                """
                {
                  "schemaVersion": 1,
                  "preferences": [
                    {
                      "emailAddress": "Trusted@Example.com",
                      "displayName": "Trusted Sender",
                      "kind": "Safe",
                      "createdAtUtc": "2026-07-13T00:00:00Z",
                      "note": "Known sender"
                    }
                  ],
                  "vacationReply": {
                    "isEnabled": false,
                    "subject": "Out of office",
                    "body": "Away",
                    "startsAtUtc": null,
                    "endsAtUtc": null,
                    "draftOnly": true
                  }
                }
                """);

            var document = await new SenderPreferenceService(platform).LoadAsync(CancellationToken.None);

            Assert.Equal(SenderPreferenceService.CurrentSchemaVersion, document.SchemaVersion);
            Assert.Single(document.Preferences);
            Assert.Empty(document.NotificationPreferences ?? []);
            Assert.Equal("trusted@example.com", document.Preferences[0].EmailAddress);
            var migrated = await File.ReadAllTextAsync(path);
            Assert.Contains("AES-256-GCM", migrated, StringComparison.Ordinal);
            Assert.DoesNotContain("trusted@example.com", migrated, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Known sender", migrated, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Sender_interruptions_are_normalized_deduplicated_and_independent_from_sender_trust()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sender-interruptions-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new SenderPreferenceService(platform);
            await service.SavePreferenceAsync(
                "Person@Example.com",
                "Person",
                SenderPreferenceKind.Safe,
                "Trusted",
                CancellationToken.None);
            await service.SaveNotificationPreferenceAsync(
                " Person@Example.com ",
                "Person",
                NotificationSenderPolicy.AlwaysAlert,
                "Priority customer",
                CancellationToken.None);
            await service.SaveNotificationPreferenceAsync(
                "person@example.com",
                "Person",
                NotificationSenderPolicy.Quiet,
                "Batch later",
                CancellationToken.None);

            var saved = await service.LoadAsync(CancellationToken.None);
            var interruption = Assert.Single(saved.NotificationPreferences ?? []);
            Assert.Equal("person@example.com", interruption.EmailAddress);
            Assert.Equal(NotificationSenderPolicy.Quiet, interruption.Mode);
            Assert.Single(saved.Preferences);
            Assert.Equal(SenderPreferenceKind.Safe, saved.Preferences[0].Kind);

            await service.RemoveNotificationPreferenceAsync("PERSON@example.com", CancellationToken.None);
            var removed = await service.LoadAsync(CancellationToken.None);
            Assert.Empty(removed.NotificationPreferences ?? []);
            Assert.Single(removed.Preferences);

            var json = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "sender-preferences.json"));
            using var parsed = JsonDocument.Parse(json);
            Assert.Equal("AES-256-GCM", parsed.RootElement.GetProperty("algorithm").GetString());
            Assert.DoesNotContain("person@example.com", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Trusted", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Reset_vacation_reply_preserves_sender_trust_interruptions_and_remote_content_choices()
    {
        var root = Directory.CreateTempSubdirectory("tapal-vacation-reset-").FullName;
        try
        {
            var service = new SenderPreferenceService(new LocalDevelopmentPlatformServices(root));
            await service.SavePreferenceAsync(
                "safe@example.com",
                "Safe Sender",
                SenderPreferenceKind.Safe,
                "Trusted",
                CancellationToken.None);
            await service.SaveNotificationPreferenceAsync(
                "alert@example.com",
                "Alert Sender",
                NotificationSenderPolicy.AlwaysAlert,
                "Priority",
                CancellationToken.None);
            await service.TrustRemoteContentSenderAsync("images@example.com", CancellationToken.None);
            await service.SaveVacationReplyAsync(
                new VacationReplySettings(
                    true,
                    "Away",
                    "Back soon",
                    DateTimeOffset.Parse("2026-08-03T00:00:00Z"),
                    DateTimeOffset.Parse("2026-08-07T00:00:00Z"),
                    DraftOnly: true),
                CancellationToken.None);

            var reset = await service.ResetVacationReplyAsync(CancellationToken.None);
            var document = await service.LoadAsync(CancellationToken.None);

            Assert.False(reset.IsEnabled);
            Assert.Equal("Out of office", reset.Subject);
            Assert.True(reset.DraftOnly);
            Assert.Null(reset.StartsAtUtc);
            Assert.Null(reset.EndsAtUtc);
            Assert.Equal(reset, document.VacationReply);
            Assert.Single(document.Preferences);
            Assert.Single(document.NotificationPreferences ?? []);
            Assert.Equal(["images@example.com"], document.RemoteContentTrustedSenders ?? []);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Each_sender_reset_preserves_the_other_sender_preference_domains()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sender-domain-resets-").FullName;
        try
        {
            var service = new SenderPreferenceService(new LocalDevelopmentPlatformServices(root));
            var vacation = new VacationReplySettings(
                true,
                "Away",
                "Back soon",
                null,
                null,
                DraftOnly: true);
            await service.SavePreferenceAsync(
                "safe@example.com",
                "Safe",
                SenderPreferenceKind.Safe,
                string.Empty,
                CancellationToken.None);
            await service.SaveNotificationPreferenceAsync(
                "alert@example.com",
                "Alert",
                NotificationSenderPolicy.AlwaysAlert,
                string.Empty,
                CancellationToken.None);
            await service.TrustRemoteContentSenderAsync("images@example.com", CancellationToken.None);
            await service.SaveVacationReplyAsync(vacation, CancellationToken.None);

            await service.ClearPreferencesAsync(CancellationToken.None);
            var afterTrustReset = await service.LoadAsync(CancellationToken.None);
            Assert.Empty(afterTrustReset.Preferences);
            Assert.Single(afterTrustReset.NotificationPreferences ?? []);
            Assert.Equal(["images@example.com"], afterTrustReset.RemoteContentTrustedSenders ?? []);
            Assert.Equal(vacation, afterTrustReset.VacationReply);

            await service.SavePreferenceAsync(
                "safe@example.com",
                "Safe",
                SenderPreferenceKind.Safe,
                string.Empty,
                CancellationToken.None);
            await service.ClearNotificationPreferencesAsync(CancellationToken.None);
            var afterNotificationReset = await service.LoadAsync(CancellationToken.None);
            Assert.Single(afterNotificationReset.Preferences);
            Assert.Empty(afterNotificationReset.NotificationPreferences ?? []);
            Assert.Equal(["images@example.com"], afterNotificationReset.RemoteContentTrustedSenders ?? []);
            Assert.Equal(vacation, afterNotificationReset.VacationReply);

            await service.SaveNotificationPreferenceAsync(
                "alert@example.com",
                "Alert",
                NotificationSenderPolicy.AlwaysAlert,
                string.Empty,
                CancellationToken.None);
            await service.ClearRemoteContentSenderTrustAsync(CancellationToken.None);
            var afterRemoteTrustReset = await service.LoadAsync(CancellationToken.None);
            Assert.Single(afterRemoteTrustReset.Preferences);
            Assert.Single(afterRemoteTrustReset.NotificationPreferences ?? []);
            Assert.Empty(afterRemoteTrustReset.RemoteContentTrustedSenders ?? []);
            Assert.Equal(vacation, afterRemoteTrustReset.VacationReply);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Theory]
    [InlineData(NotificationSenderPolicy.UseGlobal)]
    [InlineData("unknown")]
    public async Task Saving_global_or_unknown_sender_interruption_requires_removal_instead(string mode)
    {
        var root = Directory.CreateTempSubdirectory("tapal-sender-interruption-validation-").FullName;
        try
        {
            var service = new SenderPreferenceService(new LocalDevelopmentPlatformServices(root));
            var exception = await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                service.SaveNotificationPreferenceAsync(
                    "person@example.com",
                    "Person",
                    mode,
                    string.Empty,
                    CancellationToken.None));

            Assert.Contains("Always Alert or Quiet", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Concurrent_sender_mutations_do_not_lose_trust_or_interruption_entries()
    {
        var root = Directory.CreateTempSubdirectory("tapal-sender-preference-concurrency-").FullName;
        try
        {
            var service = new SenderPreferenceService(new LocalDevelopmentPlatformServices(root));
            var trustTasks = Enumerable.Range(0, 12)
                .Select(index => service.SavePreferenceAsync(
                    $"safe-{index}@example.com",
                    $"Safe {index}",
                    SenderPreferenceKind.Safe,
                    string.Empty,
                    CancellationToken.None));
            var interruptionTasks = Enumerable.Range(0, 12)
                .Select(index => service.SaveNotificationPreferenceAsync(
                    $"alert-{index}@example.com",
                    $"Alert {index}",
                    index % 2 == 0
                        ? NotificationSenderPolicy.AlwaysAlert
                        : NotificationSenderPolicy.Quiet,
                    string.Empty,
                    CancellationToken.None));

            await Task.WhenAll(trustTasks.Cast<Task>().Concat(interruptionTasks));

            var document = await service.LoadAsync(CancellationToken.None);
            Assert.Equal(12, document.Preferences.Count);
            Assert.Equal(12, (document.NotificationPreferences ?? []).Count);
            Assert.Empty(Directory.EnumerateFiles(
                Path.Combine(root, "config"),
                "sender-preferences.json.*.tmp",
                SearchOption.TopDirectoryOnly));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static void DeleteTemporaryRoot(string root)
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
