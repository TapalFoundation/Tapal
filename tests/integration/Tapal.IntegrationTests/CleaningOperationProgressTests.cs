using System.Diagnostics;
using Tapal.Core.Contracts;
using Tapal.App.Services;
using Tapal.Core.Domain;

namespace Tapal.IntegrationTests;

public sealed class CleaningOperationProgressTests
{
    [Fact]
    public void Cleaning_batch_progress_classifies_partial_conflicts_at_large_scale()
    {
        const int itemCount = 100_000;
        var now = new DateTimeOffset(2026, 7, 12, 8, 0, 0, TimeSpan.Zero);
        var items = Enumerable.Range(0, itemCount)
            .Select(index =>
            {
                var messageId = $"message-{index:D6}";
                var operationId = $"operation-{index:D6}";
                return new CleaningOperationBatchItem(
                    messageId,
                    "scale-account",
                    nameof(MessageOperationKind.Archive),
                    CleaningOperationItemState.QueuedForProviderReplay,
                    "Queued for provider replay.",
                    operationId)
                {
                    OriginalReplayWitness = ReplayWitness(operationId, "scale-account", messageId, now)
                };
            })
            .ToArray();
        var batch = new CleaningOperationBatchRecord(
            "large-partial-conflict",
            now,
            now,
            "category:newsletters",
            "Newsletters",
            "archive",
            "Archive",
            CleaningOperationBatchState.Completed,
            itemCount,
            itemCount,
            0,
            0,
            items);
        var pending = Enumerable.Range(0, itemCount)
            .Select(index => new QueuedMailOperation(
                $"operation-{index:D6}",
                MessageOperationKind.Archive,
                "scale-account",
                $"message-{index:D6}",
                now,
                "{}",
                0,
                LastError: index is >= 70_000 and < 80_000
                    ? "Provider replay needs review."
                    : index < 20_000
                        ? "Provider state needs attention."
                        : null,
                AvailableAt: index is >= 50_000 and < 70_000 ? now.AddMinutes(15) : null,
                RequiresReview: index is >= 10_000 and < 20_000,
                HasConflict: index < 10_000,
                QueueStatus: index >= 80_000 ? "completed" : "pending"))
            .ToArray();

        var timer = Stopwatch.StartNew();
        var progress = CleaningOperationProgressCalculator.Build(batch, pending, now);
        timer.Stop();

        Assert.Equal(itemCount, progress.TotalItems);
        Assert.Equal(20_000, progress.ProviderResolved);
        Assert.Equal(30_000, progress.ProviderReady);
        Assert.Equal(20_000, progress.ProviderPaused);
        Assert.Equal(20_000, progress.ProviderNeedsReview);
        Assert.Equal(10_000, progress.ProviderConflicts);
        Assert.Equal(20_000, progress.ReviewCount);
        Assert.Equal(30_000, progress.AttentionCount);
        Assert.Equal(20_000, progress.ResolvedCount);
        Assert.Equal(0.2, progress.ProgressValue, 6);
        Assert.Contains("10000 provider conflict", progress.Detail, StringComparison.Ordinal);
        Assert.Contains("review and dismiss 10000 provider conflict", progress.RecoveryLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("30000 unaffected item", progress.RecoveryLabel, StringComparison.OrdinalIgnoreCase);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"Progress calculation took {timer.Elapsed}.");
    }

    [Fact]
    public void Cleaning_batch_progress_distinguishes_user_pause_from_provider_backoff()
    {
        var now = new DateTimeOffset(2026, 7, 18, 8, 0, 0, TimeSpan.Zero);
        var batch = new CleaningOperationBatchRecord(
            "paused-cleanup",
            now,
            now,
            "category:newsletters",
            "Newsletters",
            "archive",
            "Archive",
            CleaningOperationBatchState.Completed,
            2,
            2,
            0,
            0,
            [
                new("message-user", "account", "Archive", CleaningOperationItemState.QueuedForProviderReplay, "Queued.", "operation-user")
                {
                    OriginalReplayWitness = ReplayWitness("operation-user", "account", "message-user", now)
                },
                new("message-provider", "account", "Archive", CleaningOperationItemState.QueuedForProviderReplay, "Queued.", "operation-provider")
                {
                    OriginalReplayWitness = ReplayWitness("operation-provider", "account", "message-provider", now)
                }
            ]);
        var operations = new[]
        {
            new QueuedMailOperation(
                "operation-user",
                MessageOperationKind.Archive,
                "account",
                "message-user",
                now,
                "{}",
                0,
                IsPaused: true),
            new QueuedMailOperation(
                "operation-provider",
                MessageOperationKind.Archive,
                "account",
                "message-provider",
                now,
                "{}",
                1,
                AvailableAt: now.AddMinutes(15))
        };

        var progress = CleaningOperationProgressCalculator.Build(batch, operations, now);

        Assert.Equal(1, progress.UserPaused);
        Assert.Equal(1, progress.ProviderPaused);
        Assert.Contains("paused by you", progress.RecoveryLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("1 paused by user", progress.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private static OriginalCleaningReplayWitness ReplayWitness(
        string operationId,
        string accountId,
        string messageId,
        DateTimeOffset now) =>
        new(
            1,
            operationId,
            MessageOperationKind.Archive,
            accountId,
            messageId,
            now,
            new string('0', 64),
            new QueueCreationIdentity(accountId, $"inc-{accountId}", MailProviderKind.MicrosoftGraph, $"{accountId}@example.invalid"),
            new MessageMoveExpectedRoute(
                $"{accountId}-inbox",
                WellKnownFolder.Inbox,
                "INBOX",
                $"prov-{messageId}",
                null,
                WellKnownFolder.Archive,
                "Archive"),
            $"{accountId}-archive",
            $"inc-{messageId}",
            $"gen-{accountId}",
            $"place-{messageId}");
}
