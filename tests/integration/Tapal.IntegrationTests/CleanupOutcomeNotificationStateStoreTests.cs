using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class CleanupOutcomeNotificationStateStoreTests
{
    [Fact]
    public async Task Historical_work_is_baselined_and_terminal_transitions_deliver_once_then_rearm()
    {
        var root = Directory.CreateTempSubdirectory("tapal-cleanup-outcome-state-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new CleanupOutcomeNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;
            var inProgress = Candidate("private-cleanup-batch", CleanupOutcomeNotificationKind.InProgress);

            var baseline = await store.ObserveAsync(
                [inProgress],
                isCompleteSnapshot: true,
                suppressNotifications: false,
                now,
                CancellationToken.None);

            Assert.True(baseline.Persisted);
            Assert.True(baseline.BaselineCreated);
            Assert.Empty(baseline.Pending);

            var completed = inProgress with
            {
                Outcome = CleanupOutcomeNotificationKind.Completed,
                ResolvedCount = 12
            };
            var observed = await store.ObserveAsync(
                [completed],
                true,
                suppressNotifications: false,
                now.AddMinutes(1),
                CancellationToken.None);
            var pending = Assert.Single(observed.Pending);
            Assert.Equal(CleanupOutcomeNotificationKind.Completed, pending.Outcome);
            Assert.True(await store.MarkDeliveredAsync([pending], now.AddMinutes(2), CancellationToken.None));

            var path = Path.Combine(platform.Paths.ConfigDirectory, "cleanup-outcome-notifications.json");
            var deliveredJson = await File.ReadAllTextAsync(path);
            Assert.Empty((await store.ObserveAsync(
                [completed],
                true,
                false,
                now.AddMinutes(3),
                CancellationToken.None)).Pending);
            Assert.Equal(deliveredJson, await File.ReadAllTextAsync(path));

            await store.ObserveAsync(
                [inProgress],
                true,
                false,
                now.AddMinutes(4),
                CancellationToken.None);
            var review = inProgress with
            {
                Outcome = CleanupOutcomeNotificationKind.NeedsReview,
                AttentionCount = 1
            };
            Assert.Single((await store.ObserveAsync(
                [review],
                true,
                false,
                now.AddMinutes(5),
                CancellationToken.None)).Pending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Foreground_suppression_and_cancellation_stay_quiet_and_missing_pending_state_is_removed()
    {
        var root = Directory.CreateTempSubdirectory("tapal-cleanup-outcome-suppress-").FullName;
        try
        {
            var store = new CleanupOutcomeNotificationStateStore(
                new LocalDevelopmentPlatformServices(root));
            var now = DateTimeOffset.UtcNow;
            await store.ObserveAsync([], true, false, now, CancellationToken.None);
            var completed = Candidate("private-foreground-batch", CleanupOutcomeNotificationKind.Completed);

            var suppressed = await store.ObserveAsync(
                [completed],
                true,
                suppressNotifications: true,
                now.AddMinutes(1),
                CancellationToken.None);
            Assert.True(suppressed.BaselineCreated);
            Assert.Empty(suppressed.Pending);

            var cancelled = Candidate("private-cancelled-batch", CleanupOutcomeNotificationKind.Cancelled);
            Assert.Empty((await store.ObserveAsync(
                [completed, cancelled],
                true,
                false,
                now.AddMinutes(2),
                CancellationToken.None)).Pending);

            var review = Candidate("private-missing-review", CleanupOutcomeNotificationKind.NeedsReview);
            Assert.Single((await store.ObserveAsync(
                [completed, cancelled, review],
                true,
                false,
                now.AddMinutes(3),
                CancellationToken.None)).Pending);
            await store.ObserveAsync(
                [completed, cancelled],
                true,
                false,
                now.AddMinutes(4),
                CancellationToken.None);
            Assert.DoesNotContain(
                await store.ListAsync(CancellationToken.None),
                state => state.IsPending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Corrupt_state_recovers_as_a_private_bounded_baseline()
    {
        var root = Directory.CreateTempSubdirectory("tapal-cleanup-outcome-corrupt-").FullName;
        var boundedRoot = Directory.CreateTempSubdirectory("tapal-cleanup-outcome-bounded-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "cleanup-outcome-notifications.json");
            await File.WriteAllTextAsync(path, "{broken-json");
            var store = new CleanupOutcomeNotificationStateStore(platform);
            var now = DateTimeOffset.UtcNow;

            var observeException = await Assert.ThrowsAsync<InvalidDataException>(() => store.ObserveAsync(
                [Candidate("private-cleanup-0-0", CleanupOutcomeNotificationKind.Completed)],
                isCompleteSnapshot: false,
                suppressNotifications: true,
                now,
                CancellationToken.None));
            Assert.Contains("Private notification state is unavailable", observeException.Message, StringComparison.Ordinal);

            var listException = await Assert.ThrowsAsync<InvalidDataException>(() => store.ListAsync(CancellationToken.None));
            Assert.Contains("Private notification state is unavailable", listException.Message, StringComparison.Ordinal);
            Assert.Equal("{broken-json", await File.ReadAllTextAsync(path));

            var boundedPlatform = new LocalDevelopmentPlatformServices(boundedRoot);
            var boundedPath = Path.Combine(boundedPlatform.Paths.ConfigDirectory, "cleanup-outcome-notifications.json");
            var boundedStore = new CleanupOutcomeNotificationStateStore(boundedPlatform);
            for (var batch = 0; batch < 5; batch++)
            {
                var candidates = Enumerable.Range(0, CleanupOutcomeNotificationStateStore.MaxCandidates)
                    .Select(index => Candidate(
                        $"private-cleanup-{batch}-{index}",
                        CleanupOutcomeNotificationKind.Completed,
                        $"Private cleanup group {batch}-{index}"))
                    .ToArray();
                await boundedStore.ObserveAsync(
                    candidates,
                    isCompleteSnapshot: false,
                    suppressNotifications: true,
                    now.AddMinutes(batch),
                    CancellationToken.None);
            }

            Assert.Equal(
                CleanupOutcomeNotificationStateStore.MaxStates,
                (await boundedStore.ListAsync(CancellationToken.None)).Count);
            var json = await File.ReadAllTextAsync(boundedPath);
            Assert.DoesNotContain("private-cleanup-", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Private cleanup group", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Private cleanup action", json, StringComparison.Ordinal);
            Assert.Contains("batchFingerprint", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
            DeleteTemporaryRoot(boundedRoot);
        }
    }

    [Fact]
    public async Task Delivery_rejects_a_stale_outcome_candidate()
    {
        var root = Directory.CreateTempSubdirectory("tapal-cleanup-outcome-stale-").FullName;
        try
        {
            var store = new CleanupOutcomeNotificationStateStore(
                new LocalDevelopmentPlatformServices(root));
            var now = DateTimeOffset.UtcNow;
            await store.ObserveAsync([], true, false, now, CancellationToken.None);
            var completed = Candidate("private-stale-batch", CleanupOutcomeNotificationKind.Completed);
            var pending = Assert.Single((await store.ObserveAsync(
                [completed],
                true,
                false,
                now.AddMinutes(1),
                CancellationToken.None)).Pending);
            var stale = pending with { Outcome = CleanupOutcomeNotificationKind.NeedsReview };

            Assert.False(await store.MarkDeliveredAsync([stale], now.AddMinutes(2), CancellationToken.None));
            Assert.True(Assert.Single(await store.ListAsync(CancellationToken.None)).IsPending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    private static CleanupOutcomeNotificationCandidate Candidate(
        string batchId,
        CleanupOutcomeNotificationKind outcome,
        string groupTitle = "Private cleanup group") =>
        new(
            batchId,
            groupTitle,
            "Private cleanup action",
            outcome,
            RequestedCount: 12,
            ResolvedCount: outcome == CleanupOutcomeNotificationKind.Completed ? 12 : 0,
            AttentionCount: outcome == CleanupOutcomeNotificationKind.NeedsReview ? 1 : 0);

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
