using System.Text;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class FileSecretCreationTests
{
    [Fact]
    public async Task File_wrappers_share_one_persisted_winner_without_temporary_files()
    {
        using var fixture = new FileFixture();
        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Task.Run(() =>
            new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", $"candidate-{index}", CancellationToken.None))));

        Assert.Single(results.Distinct());
        Assert.Equal(results[0], await new FileDevelopmentSecretStore(fixture.Root).ReadAsync("key", CancellationToken.None));
        var path = Assert.Single(Directory.GetFiles(fixture.Root, "*.secret"));
        var original = await File.ReadAllBytesAsync(path);
        Assert.Equal(results[0], await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "replacement", CancellationToken.None));
        Assert.Equal(original, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Fact]
    public async Task File_existing_empty_secret_is_preserved_by_a_fresh_wrapper()
    {
        using var fixture = new FileFixture();
        await new FileDevelopmentSecretStore(fixture.Root).SaveAsync("key", "", CancellationToken.None);
        var path = Assert.Single(Directory.GetFiles(fixture.Root, "*.secret"));

        Assert.Equal("", await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.Empty(await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Fact]
    public async Task File_waiting_cancellation_does_not_publish_and_releases_for_retry()
    {
        using var fixture = new FileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var held = await DesktopSecretCreationLock.AcquireAsync(
            "file", "", "key", Path.Combine(fixture.Root, ".creation-locks"), deadline.Token);
        using var cancellation = new CancellationTokenSource();
        var pending = new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "cancelled", cancellation.Token);
        try
        {
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Empty(Directory.GetFiles(fixture.Root, "*.secret"));
            Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
        }
        finally
        {
            cancellation.Cancel();
            await held.DisposeAsync();
        }

        Assert.Equal("winner", await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "winner", deadline.Token));
        Assert.Equal("winner", await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "replacement", deadline.Token));
    }

    [Fact]
    public async Task File_cancelled_before_entry_creates_no_storage()
    {
        using var fixture = new FileFixture();
        var absentRoot = Path.Combine(fixture.Root, "not-created");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FileDevelopmentSecretStore(absentRoot).GetOrCreateAsync("key", "candidate", cancellation.Token));
        Assert.False(Directory.Exists(absentRoot));
    }

    [Fact]
    public async Task File_failed_publication_preserves_obstruction_cleans_temporary_file_and_can_retry()
    {
        using var fixture = new FileFixture();
        // A directory at the final secret path allows the temporary file to be
        // written, but makes publication fail on all supported filesystems.
        var finalPath = Path.Combine(fixture.Root, Convert.ToHexString(Encoding.UTF8.GetBytes("key")) + ".secret");
        Directory.CreateDirectory(finalPath);
        var evidence = Path.Combine(finalPath, "evidence.txt");
        await File.WriteAllTextAsync(evidence, "preserve obstruction");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var failure = await Record.ExceptionAsync(() =>
            new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "failed", deadline.Token));

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        Assert.Equal("preserve obstruction", await File.ReadAllTextAsync(evidence));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
        Directory.Delete(finalPath, recursive: true);
        Assert.Equal("winner", await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "winner", deadline.Token));
        Assert.Equal("winner", await new FileDevelopmentSecretStore(fixture.Root).GetOrCreateAsync("key", "replacement", deadline.Token));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Fact]
    public async Task Default_fallback_serializes_competing_wrappers_over_shared_persistence()
    {
        var state = new LegacyState { PauseFirstRead = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = state.Store().GetOrCreateAsync(state.Name, "winner", deadline.Token);
        Task<string>? second = null;
        try
        {
            await state.ReadEntered.Task.WaitAsync(deadline.Token);
            second = state.Store().GetOrCreateAsync(state.Name, "contender", deadline.Token);
            Assert.False(second.IsCompleted);
            Assert.Equal(1, state.Reads);
            state.ReleaseRead.TrySetResult();
            Assert.Equal("winner", await first);
            Assert.Equal("winner", await second);
            Assert.Equal(1, state.Saves);
            Assert.Equal("winner", state.Value);
        }
        finally
        {
            state.ReleaseRead.TrySetResult();
            await first;
            if (second is not null) await second;
        }
    }

    [Fact]
    public async Task Default_fallback_preserves_existing_empty_without_calling_save()
    {
        var state = new LegacyState { Value = "" };

        Assert.Equal("", await state.Store().GetOrCreateAsync(state.Name, "candidate", CancellationToken.None));
        Assert.Equal(0, state.Saves);
        Assert.Equal("", state.Value);
    }

    [Fact]
    public async Task Default_fallback_cancelled_waiter_does_not_release_the_owners_gate()
    {
        var state = new LegacyState { PauseFirstRead = true };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource();
        var first = state.Store().GetOrCreateAsync(state.Name, "winner", deadline.Token);
        Task<string>? retry = null;
        try
        {
            await state.ReadEntered.Task.WaitAsync(deadline.Token);
            var waiter = state.Store().GetOrCreateAsync(state.Name, "cancelled", cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            retry = state.Store().GetOrCreateAsync(state.Name, "contender", deadline.Token);
            Assert.False(retry.IsCompleted);
            Assert.Equal(1, state.Reads);
            Assert.Equal(0, state.Saves);
            state.ReleaseRead.TrySetResult();
            Assert.Equal("winner", await first);
            Assert.Equal("winner", await retry);
            Assert.Equal(1, state.Saves);
        }
        finally
        {
            state.ReleaseRead.TrySetResult();
            await first;
            if (retry is not null) await retry;
        }
    }

    [Fact]
    public async Task Default_fallback_cancellation_inside_owner_releases_for_a_new_wrapper()
    {
        var state = new LegacyState { PauseFirstRead = true };
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = state.Store().GetOrCreateAsync(state.Name, "cancelled", cancellation.Token);
        await state.ReadEntered.Task.WaitAsync(deadline.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Null(state.Value);
        Assert.Equal(0, state.Saves);

        Assert.Equal("winner", await state.Store().GetOrCreateAsync(state.Name, "winner", deadline.Token));
        Assert.Equal("winner", await state.Store().GetOrCreateAsync(state.Name, "replacement", deadline.Token));
        Assert.Equal(1, state.Saves);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Default_fallback_read_or_save_failure_releases_for_retry_without_overwrite(bool failSave)
    {
        var state = new LegacyState { FailRead = !failSave, FailSave = failSave };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<IOException>(() => state.Store().GetOrCreateAsync(state.Name, "failed", deadline.Token));
        Assert.Null(state.Value);
        state.FailRead = state.FailSave = false;
        Assert.Equal("winner", await state.Store().GetOrCreateAsync(state.Name, "winner", deadline.Token));
        var saveCalls = state.Saves;
        Assert.Equal("winner", await state.Store().GetOrCreateAsync(state.Name, "replacement", deadline.Token));
        Assert.Equal(saveCalls, state.Saves);
    }

    private sealed class FileFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-file-creation-").FullName;
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private sealed class LegacyState
    {
        public string Name { get; } = "test-key-" + Guid.NewGuid().ToString("N");
        public string? Value;
        public int Reads;
        public int Saves;
        public bool PauseFirstRead;
        public bool FailRead;
        public bool FailSave;
        public TaskCompletionSource ReadEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ISecretStore Store() => new LegacyWrapper(this);

        // Intentionally has no GetOrCreate implementation: callers exercise the
        // default interface method through independently constructed wrappers.
        private sealed class LegacyWrapper(LegacyState state) : ISecretStore
        {
            public async Task<string?> ReadAsync(string name, CancellationToken cancellationToken)
            {
                Assert.Equal(state.Name, name);
                cancellationToken.ThrowIfCancellationRequested();
                var read = Interlocked.Increment(ref state.Reads);
                if (state.FailRead) throw new IOException("Synthetic read failure.");
                if (state.PauseFirstRead && read == 1)
                {
                    state.ReadEntered.TrySetResult();
                    await state.ReleaseRead.Task.WaitAsync(cancellationToken);
                }
                return state.Value;
            }

            public Task SaveAsync(string name, string secret, CancellationToken cancellationToken)
            {
                Assert.Equal(state.Name, name);
                cancellationToken.ThrowIfCancellationRequested();
                Interlocked.Increment(ref state.Saves);
                if (state.FailSave) throw new IOException("Synthetic save failure.");
                state.Value = secret;
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string name, CancellationToken cancellationToken) =>
                throw new InvalidOperationException("Creation must not delete a secret.");
        }
    }
}
