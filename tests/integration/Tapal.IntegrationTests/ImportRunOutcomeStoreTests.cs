using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class ImportRunOutcomeStoreTests
{
    [Fact]
    public async Task Run_transitions_from_running_to_pending_and_is_delivered_once()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-run-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new ImportRunOutcomeStore(platform);
            var now = DateTimeOffset.UtcNow;

            var handle = Assert.IsType<ImportRunHandle>(
                await store.StartAsync(ImportRunKind.AppleMail, now, CancellationToken.None));
            var running = Assert.Single(await store.ListAsync(CancellationToken.None));
            Assert.Equal(ImportRunOutcome.Running, running.Outcome);
            Assert.False(running.IsPending);

            Assert.True(await store.CompleteAsync(
                handle,
                ImportRunOutcome.NeedsReview,
                importedCount: 42,
                skippedCount: 3,
                reviewCount: 2,
                now.AddMinutes(1),
                CancellationToken.None));
            var pending = Assert.Single(await store.ListPendingAsync(CancellationToken.None));
            Assert.Equal(42, pending.ImportedCount);
            Assert.Equal(2, pending.ReviewCount);
            Assert.True(await store.MarkDeliveredAsync([pending], now.AddMinutes(2), CancellationToken.None));
            Assert.Empty(await store.ListPendingAsync(CancellationToken.None));

            var delivered = Assert.Single(await store.ListAsync(CancellationToken.None));
            Assert.True(delivered.IsDelivered);
            Assert.False(delivered.IsPending);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Running_checkpoint_recovers_as_private_interrupted_review_after_restart()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-interrupted-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var firstProcessStore = new ImportRunOutcomeStore(platform);
            var now = DateTimeOffset.UtcNow;
            var handle = Assert.IsType<ImportRunHandle>(await firstProcessStore.StartAsync(
                ImportRunKind.Mbox,
                now,
                CancellationToken.None));
            Assert.True(await firstProcessStore.CheckpointAsync(
                handle,
                importedCount: 17,
                skippedCount: 2,
                reviewCount: 1,
                now.AddMinutes(1),
                CancellationToken.None));

            var restartedStore = new ImportRunOutcomeStore(platform);
            Assert.Equal(1, await restartedStore.RecoverInterruptedAsync(
                now.AddMinutes(2),
                CancellationToken.None));
            Assert.Equal(0, await restartedStore.RecoverInterruptedAsync(
                now.AddMinutes(3),
                CancellationToken.None));

            var recovered = Assert.Single(await restartedStore.ListPendingAsync(CancellationToken.None));
            Assert.Equal(ImportRunOutcome.Interrupted, recovered.Outcome);
            Assert.Equal(17, recovered.ImportedCount);
            Assert.Equal(2, recovered.SkippedCount);
            Assert.Equal(1, recovered.ReviewCount);
            Assert.DoesNotContain(root, recovered.RunFingerprint, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task User_interruption_preserves_latest_checkpoint_and_is_terminal_once()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-user-stop-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new ImportRunOutcomeStore(platform);
            var now = DateTimeOffset.UtcNow;
            var handle = Assert.IsType<ImportRunHandle>(await store.StartAsync(
                ImportRunKind.Eml,
                now,
                CancellationToken.None));
            Assert.True(await store.CheckpointAsync(
                handle,
                importedCount: 9,
                skippedCount: 1,
                reviewCount: 0,
                now.AddSeconds(10),
                CancellationToken.None));

            Assert.True(await store.InterruptAsync(handle, now.AddSeconds(20), CancellationToken.None));
            Assert.False(await store.InterruptAsync(handle, now.AddSeconds(30), CancellationToken.None));
            var interrupted = Assert.Single(await store.ListPendingAsync(CancellationToken.None));
            Assert.Equal(ImportRunOutcome.Interrupted, interrupted.Outcome);
            Assert.Equal(9, interrupted.ImportedCount);
            Assert.Equal(1, interrupted.SkippedCount);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Persisted_state_is_bounded_and_contains_no_source_or_message_content()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-private-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var store = new ImportRunOutcomeStore(platform);
            var now = DateTimeOffset.UtcNow;

            for (var index = 0; index < ImportRunOutcomeStore.MaxStates + 20; index++)
            {
                var handle = Assert.IsType<ImportRunHandle>(await store.StartAsync(
                    ImportRunKind.Thunderbird,
                    now.AddSeconds(index * 2),
                    CancellationToken.None));
                Assert.True(await store.CompleteAsync(
                    handle,
                    ImportRunOutcome.Completed,
                    importedCount: index,
                    skippedCount: 0,
                    reviewCount: 0,
                    now.AddSeconds((index * 2) + 1),
                    CancellationToken.None));
            }

            Assert.Equal(ImportRunOutcomeStore.MaxStates, (await store.ListAsync(CancellationToken.None)).Count);
            var json = await File.ReadAllTextAsync(
                Path.Combine(platform.Paths.ConfigDirectory, "import-run-outcomes.json"));
            Assert.Contains("runFingerprint", json, StringComparison.Ordinal);
            Assert.DoesNotContain("/Users/private/Library/Mail", json, StringComparison.Ordinal);
            Assert.DoesNotContain("private@example.com", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Private subject", json, StringComparison.Ordinal);
        }
        finally
        {
            DeleteTemporaryRoot(root);
        }
    }

    [Fact]
    public async Task Corrupt_state_recovers_and_stale_delivery_is_rejected()
    {
        var root = Directory.CreateTempSubdirectory("tapal-import-corrupt-").FullName;
        var cleanRoot = Directory.CreateTempSubdirectory("tapal-import-stale-").FullName;
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(platform.Paths.ConfigDirectory);
            var path = Path.Combine(platform.Paths.ConfigDirectory, "import-run-outcomes.json");
            await File.WriteAllTextAsync(path, "{broken-json");
            var store = new ImportRunOutcomeStore(platform);
            var now = DateTimeOffset.UtcNow;

            Assert.Null(await store.StartAsync(ImportRunKind.Eml, now, CancellationToken.None));
            Assert.Equal("{broken-json", await File.ReadAllTextAsync(path));

            var cleanStore = new ImportRunOutcomeStore(new LocalDevelopmentPlatformServices(cleanRoot));
            var handle = Assert.IsType<ImportRunHandle>(
                await cleanStore.StartAsync(ImportRunKind.Eml, now, CancellationToken.None));
            Assert.True(await cleanStore.CompleteAsync(
                handle,
                ImportRunOutcome.Failed,
                0,
                0,
                1,
                now.AddMinutes(1),
                CancellationToken.None));
            var pending = Assert.Single(await cleanStore.ListPendingAsync(CancellationToken.None));
            var stale = pending with { Outcome = ImportRunOutcome.Completed };

            Assert.False(await cleanStore.MarkDeliveredAsync([stale], now.AddMinutes(2), CancellationToken.None));
            Assert.Single(await cleanStore.ListPendingAsync(CancellationToken.None));
        }
        finally
        {
            DeleteTemporaryRoot(root);
            DeleteTemporaryRoot(cleanRoot);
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
