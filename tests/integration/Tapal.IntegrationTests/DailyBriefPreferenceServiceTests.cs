using System.Text.Json;
using Tapal.App.Services;
using Tapal.Core.Intelligence;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class DailyBriefPreferenceServiceTests
{
    [Fact]
    public async Task Sender_correction_is_encrypted_restart_safe_replaceable_and_undoable()
    {
        var root = Directory.CreateTempSubdirectory("tapal-daily-brief-preferences-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new DailyBriefPreferenceService(platform);
            await service.SaveSenderCorrectionAsync(
                " Leader@Example.com ",
                "Leader",
                DailyBriefLane.Action,
                CancellationToken.None);
            await service.SaveSenderCorrectionAsync(
                "leader@example.com",
                "Leader",
                DailyBriefLane.Later,
                CancellationToken.None);

            var restarted = new DailyBriefPreferenceService(platform);
            var document = await restarted.LoadAsync(CancellationToken.None);
            var correction = Assert.Single(document.SenderCorrections);
            Assert.Equal("leader@example.com", correction.EmailAddress);
            Assert.Equal(DailyBriefLane.Later, correction.Lane);

            var path = Path.Combine(platform.Paths.ConfigDirectory, "daily-brief-preferences.json");
            var encrypted = await File.ReadAllTextAsync(path);
            using var envelope = JsonDocument.Parse(encrypted);
            Assert.Equal("AES-256-GCM", envelope.RootElement.GetProperty("algorithm").GetString());
            Assert.DoesNotContain("leader@example.com", encrypted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Leader", encrypted, StringComparison.Ordinal);

            Assert.True(await restarted.RemoveSenderCorrectionAsync(
                "LEADER@example.com",
                CancellationToken.None));
            Assert.Empty((await new DailyBriefPreferenceService(platform).LoadAsync(CancellationToken.None)).SenderCorrections);
            Assert.False(await restarted.RemoveSenderCorrectionAsync(
                "leader@example.com",
                CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Clear_removes_every_local_sender_correction_and_survives_restart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-daily-brief-reset-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new DailyBriefPreferenceService(platform);
            await service.SaveSenderCorrectionAsync(
                "leader@example.com",
                "Leader",
                DailyBriefLane.Now,
                CancellationToken.None);
            await service.SaveSenderCorrectionAsync(
                "newsletter@example.com",
                "Newsletter",
                DailyBriefLane.Later,
                CancellationToken.None);

            await service.ClearAsync(CancellationToken.None);

            Assert.Empty((await service.LoadAsync(CancellationToken.None)).SenderCorrections);
            Assert.Empty((await new DailyBriefPreferenceService(platform).LoadAsync(CancellationToken.None)).SenderCorrections);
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
