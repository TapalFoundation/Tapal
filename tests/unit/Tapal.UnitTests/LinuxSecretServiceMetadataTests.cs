using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class LinuxSecretServiceMetadataTests
{
    [Fact]
    public async Task Ambiguous_lookup_is_missing_only_after_successful_empty_metadata_search()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var store = fixture.Store((_, _, _) => Task.FromResult(new DesktopSecretToolResult(1, "", "")),
            (service, name, token) =>
            {
                Assert.Equal("private-service", service);
                Assert.Equal("private-name", name);
                Assert.Equal(cancellation.Token, token);
                calls++;
                return Task.FromResult(new LinuxSecretServiceMetadata(0, 0));
            });

        Assert.Null(await store.ReadAsync("private-name", cancellation.Token));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(false, 1, 1)]
    [InlineData(false, 2, 1)]
    [InlineData(true, 1, 0)]
    [InlineData(true, 1, 1)]
    [InlineData(true, 2, 1)]
    public async Task Existing_metadata_after_ambiguous_lookup_is_not_absence_or_permission_to_publish(
        bool create, int matches, int locked)
    {
        using var fixture = new Fixture();
        var commands = new List<string>();
        var metadataCalls = 0;
        var store = fixture.Store((arguments, _, _) =>
        {
            commands.Add(arguments[0]);
            return Task.FromResult(new DesktopSecretToolResult(1, "", ""));
        }, (_, _, _) =>
        {
            metadataCalls++;
            return Task.FromResult(new LinuxSecretServiceMetadata(matches, locked));
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            if (create) await store.GetOrCreateAsync("private-name", "private-candidate", default);
            else await store.ReadAsync("private-name", default);
        });

        Assert.Equal(new[] { "lookup" }, commands);
        Assert.Equal(1, metadataCalls);
        Assert.DoesNotContain("private-", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("line one\nline two\n")]
    [InlineData("  padded  ")]
    [InlineData("தமிழ்-🔑")]
    public async Task Successful_lookup_preserves_exact_value_without_metadata_or_an_extra_unlock(string value)
    {
        using var fixture = new Fixture();
        var store = fixture.Store((_, _, _) => Task.FromResult(new DesktopSecretToolResult(0, value, "")),
            (_, _, _) => throw new InvalidOperationException("Successful lookup must not query metadata."));

        Assert.Equal(value, await store.ReadAsync("private-name", default));
        Assert.Equal(value, await store.GetOrCreateAsync("private-name", "loser", default));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("create")]
    [InlineData("delete")]
    public async Task Metadata_failure_is_never_success_or_absence(string operation)
    {
        using var fixture = new Fixture();
        var expected = new InvalidOperationException("Synthetic metadata backend unavailable.");
        var commands = new List<string>();
        var store = fixture.Store((args, _, _) =>
        {
            commands.Add(args[0]);
            return Task.FromResult(new DesktopSecretToolResult(args[0] == "lookup" ? 1 : 0, "", ""));
        }, (_, _, _) => throw expected);

        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(store, operation, default));
        Assert.Same(expected, observed);
        Assert.Equal(new[] { operation == "delete" ? "clear" : "lookup" }, commands);
    }

    [Theory]
    [InlineData("read")]
    [InlineData("create")]
    [InlineData("delete")]
    public async Task Precancellation_invokes_neither_command_nor_metadata(string operation)
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var calls = 0;
        var store = fixture.Store((_, _, _) => { calls++; throw new InvalidOperationException("Must not run."); },
            (_, _, _) => { calls++; throw new InvalidOperationException("Must not query."); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Invoke(store, operation, cancellation.Token));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Delete_requires_benign_native_result_and_verified_no_remaining_items(int exitCode)
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var sequence = new List<string>();
        var store = fixture.Store((arguments, input, token) =>
        {
            Assert.Equal(new[] { "clear", "service", "private-service", "account", "private-name" }, arguments);
            Assert.Null(input);
            Assert.Equal(cancellation.Token, token);
            sequence.Add("clear");
            return Task.FromResult(new DesktopSecretToolResult(exitCode, "", ""));
        }, (service, name, token) =>
        {
            Assert.Equal("private-service", service);
            Assert.Equal("private-name", name);
            Assert.Equal(cancellation.Token, token);
            sequence.Add("metadata");
            return Task.FromResult(new LinuxSecretServiceMetadata(0, 0));
        });

        await store.DeleteAsync("private-name", cancellation.Token);
        Assert.Equal(new[] { "clear", "metadata" }, sequence);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    public async Task Delete_does_not_report_success_when_any_matching_item_remains(int exitCode, int locked)
    {
        using var fixture = new Fixture();
        var calls = 0;
        var store = fixture.Store((_, _, _) => Task.FromResult(new DesktopSecretToolResult(exitCode, "", "")),
            (_, _, _) => { calls++; return Task.FromResult(new LinuxSecretServiceMetadata(1, locked)); });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync("private-name", default));
        Assert.Equal(1, calls);
        Assert.DoesNotContain("private-", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, "", "private-error")]
    [InlineData(2, "", "")]
    [InlineData(137, "", "")]
    [InlineData(0, "", "private-warning")]
    [InlineData(1, "private-output", "")]
    [InlineData(0, "private-output", "")]
    public async Task Delete_native_failure_is_redacted_and_does_not_turn_into_a_metadata_success(
        int exitCode, string stdout, string stderr)
    {
        using var fixture = new Fixture();
        var calls = 0;
        var store = fixture.Store((_, _, _) =>
        {
            calls++;
            return Task.FromResult(new DesktopSecretToolResult(exitCode, stdout, stderr));
        }, (_, _, _) => throw new InvalidOperationException("Failed delete must not query metadata."));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync("private-name", default));
        Assert.Contains($"Exit code: {exitCode}.", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Creation_cancellation_keeps_ownership_until_metadata_operation_finishes_then_retry_succeeds()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var writes = 0;
        string? value = null;
        LinuxSecretServiceSecretStore Store() => fixture.Store((args, input, _) =>
        {
            if (args[0] == "lookup")
            {
                Interlocked.Increment(ref reads);
                return Task.FromResult(value is null ? new DesktopSecretToolResult(1, "", "") : new DesktopSecretToolResult(0, value, ""));
            }
            Assert.Equal("store", args[0]);
            Interlocked.Increment(ref writes);
            value = input;
            return Task.FromResult(new DesktopSecretToolResult(0, "", ""));
        }, async (_, _, token) =>
        {
            if (token == cancellation.Token)
            {
                using var registration = token.Register(() => canceled.TrySetResult());
                entered.TrySetResult();
                await release.Task;
                token.ThrowIfCancellationRequested();
            }
            return new LinuxSecretServiceMetadata(value is null ? 0 : 1, 0);
        });
        var first = Store().GetOrCreateAsync("private-name", "canceled-candidate", cancellation.Token);
        Task<string>? retry = null;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            cancellation.Cancel();
            await canceled.Task.WaitAsync(deadline.Token);
            retry = Store().GetOrCreateAsync("private-name", "retry-winner", deadline.Token);
            Assert.False(first.IsCompleted);
            Assert.False(retry.IsCompleted);
            Assert.Equal(1, reads);
            Assert.Equal(0, writes);
            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            Assert.Equal("retry-winner", await retry.WaitAsync(deadline.Token));
            Assert.Equal("retry-winner", await Store().ReadAsync("private-name", deadline.Token));
            Assert.Equal(1, writes);
        }
        finally
        {
            release.TrySetResult();
            try { await first.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
            if (retry is not null) await retry.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Native_metadata_precancellation_does_not_load_platform_libraries()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxSecretServiceMetadataLookup.ReadAsync("private-service", "private-name", cancellation.Token));
    }

    private static async Task Invoke(LinuxSecretServiceSecretStore store, string operation, CancellationToken token)
    {
        if (operation == "read") await store.ReadAsync("private-name", token);
        else if (operation == "create") await store.GetOrCreateAsync("private-name", "private-candidate", token);
        else await store.DeleteAsync("private-name", token);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-linux-metadata-").FullName;
        internal LinuxSecretServiceSecretStore Store(
            Func<IReadOnlyList<string>, string?, CancellationToken, Task<DesktopSecretToolResult>> run,
            Func<string, string, CancellationToken, Task<LinuxSecretServiceMetadata>> metadata) =>
            new("private-service", run, metadata, root);
        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
