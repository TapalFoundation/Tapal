using System.Diagnostics;
using System.Text;
using Tapal.Data.Store;

namespace Tapal.IntegrationTests;

public sealed class LocalDatabaseLeaseTests
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Unix_directory_symlink_alias_contends_for_the_same_database_lease()
    {
        // Windows symbolic-link creation may require privileges. This case covers Unix aliases only.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new Fixture();
        var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "data")).FullName;
        var alias = Path.Combine(fixture.Root, "data-alias");
        Directory.CreateSymbolicLink(alias, directory);
        try
        {
            var database = Path.Combine(directory, "tasks.db");
            var aliasDatabase = Path.Combine(alias, "tasks.db");
            await using var owner = await LocalDatabaseLease.AcquireAsync(database, CancellationToken.None)
                .WaitAsync(TestDeadline);
            using var cancellation = new CancellationTokenSource(TestDeadline);
            var waiting = LocalDatabaseLease.AcquireAsync(aliasDatabase, cancellation.Token);
            try
            {
                Assert.False(waiting.IsCompleted);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TestDeadline));
                Assert.True(File.Exists(database + ".lifecycle.lock"));
            }
            finally
            {
                cancellation.Cancel();
                if (waiting.IsCompletedSuccessfully)
                {
                    await (await waiting).DisposeAsync();
                }
            }

            await owner.DisposeAsync();
            await using var retry = await LocalDatabaseLease.AcquireAsync(aliasDatabase, CancellationToken.None)
                .WaitAsync(TestDeadline);
            Assert.True(File.Exists(database + ".lifecycle.lock"));
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    [Fact]
    public async Task Different_database_path_progresses_while_another_database_is_owned()
    {
        using var fixture = new Fixture();
        var firstPath = Path.Combine(fixture.Root, "first.db");
        var secondPath = Path.Combine(fixture.Root, "second.db");
        await using var first = await LocalDatabaseLease.AcquireAsync(firstPath, CancellationToken.None)
            .WaitAsync(TestDeadline);
        using var cancellation = new CancellationTokenSource(TestDeadline);
        await using var second = await LocalDatabaseLease.AcquireAsync(secondPath, cancellation.Token)
            .WaitAsync(TestDeadline);

        Assert.True(File.Exists(firstPath + ".lifecycle.lock"));
        Assert.True(File.Exists(secondPath + ".lifecycle.lock"));
        Assert.NotEqual(first.Name, second.Name);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("-wal", false)]
    [InlineData("-wal", true)]
    [InlineData("-shm", false)]
    [InlineData("-shm", true)]
    [InlineData(".lifecycle.lock", false)]
    [InlineData(".lifecycle.lock", true)]
    public async Task Unix_database_sidecar_and_lock_leaf_links_are_rejected_without_target_mutation(
        string suffix, bool dangling)
    {
        // No Windows symlink guarantee is inferred from these guarded Unix cases.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new Fixture();
        var database = Path.Combine(fixture.Root, "tasks.db");
        var target = Path.Combine(fixture.Root, "target");
        var marker = Encoding.UTF8.GetBytes("preserve this existing target exactly");
        if (!dangling)
        {
            await File.WriteAllBytesAsync(target, marker);
        }

        var link = database + suffix;
        File.CreateSymbolicLink(link, target);
        var originalLinkTarget = new FileInfo(link).LinkTarget;
        using var cancellation = new CancellationTokenSource(TestDeadline);
        var failure = await Assert.ThrowsAsync<IOException>(async () =>
        {
            await using var unexpected = await LocalDatabaseLease.AcquireAsync(database, cancellation.Token)
                .WaitAsync(TestDeadline);
        });

        Assert.Contains("symbolic links", failure.Message, StringComparison.Ordinal);
        Assert.Equal(originalLinkTarget, new FileInfo(link).LinkTarget);
        if (dangling)
        {
            Assert.False(File.Exists(target));
        }
        else
        {
            Assert.Equal(marker, await File.ReadAllBytesAsync(target));
        }

        foreach (var protectedSuffix in new[] { "", "-wal", "-shm", ".lifecycle.lock" })
        {
            if (protectedSuffix != suffix)
            {
                Assert.False(File.Exists(database + protectedSuffix));
            }
        }
    }

    [Fact]
    public async Task Canceled_waiter_preserves_owners_lock_file_and_can_retry_after_release()
    {
        using var fixture = new Fixture();
        var database = Path.Combine(fixture.Root, "tasks.db");
        var lockPath = database + ".lifecycle.lock";
        var marker = Encoding.UTF8.GetBytes("persistent ownership file");
        await using var owner = await LocalDatabaseLease.AcquireAsync(database, CancellationToken.None)
            .WaitAsync(TestDeadline);
        await owner.WriteAsync(marker);
        await owner.FlushAsync();
        using var cancellation = new CancellationTokenSource(TestDeadline);
        var waiting = LocalDatabaseLease.AcquireAsync(database, cancellation.Token);
        try
        {
            Assert.False(waiting.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TestDeadline));
            Assert.True(File.Exists(lockPath));
            Assert.True(owner.CanWrite);
            Assert.Equal(marker.Length, owner.Length);
        }
        finally
        {
            cancellation.Cancel();
            if (waiting.IsCompletedSuccessfully)
            {
                await (await waiting).DisposeAsync();
            }
        }

        await owner.DisposeAsync();
        Assert.Equal(marker, await File.ReadAllBytesAsync(lockPath));
        await using (var retry = await LocalDatabaseLease.AcquireAsync(database, CancellationToken.None)
                         .WaitAsync(TestDeadline))
        {
            Assert.Equal(marker.Length, retry.Length);
        }

        Assert.Equal(marker, await File.ReadAllBytesAsync(lockPath));
    }

    [Fact]
    public async Task Exhausted_default_contention_deadline_reports_busy_without_releasing_the_owner()
    {
        using var fixture = new Fixture();
        var database = Path.Combine(fixture.Root, "tasks.db");
        var lockPath = database + ".lifecycle.lock";
        await using var owner = await LocalDatabaseLease.AcquireAsync(database, CancellationToken.None)
            .WaitAsync(TestDeadline);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var elapsed = Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<LocalStoreFailureException>(async () =>
        {
            await using var unexpected = await LocalDatabaseLease.AcquireAsync(database, cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(40));
        });

        Assert.Equal(LocalStoreFailureKind.Busy, failure.Kind);
        Assert.IsType<IOException>(failure.InnerException);
        Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(30));
        Assert.True(File.Exists(lockPath));
        Assert.True(owner.CanWrite);
        Assert.Throws<IOException>(() =>
        {
            using var unexpected = new FileStream(
                lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        });

        await owner.DisposeAsync();
        await using var retry = await LocalDatabaseLease.AcquireAsync(database, CancellationToken.None)
            .WaitAsync(TestDeadline);
        Assert.True(retry.CanWrite);
        Assert.True(File.Exists(lockPath));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-database-lease-").FullName;

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
