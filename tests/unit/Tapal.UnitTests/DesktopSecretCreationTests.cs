using System.Collections.Concurrent;
using System.Text;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class DesktopSecretCreationTests
{
    [Fact]
    public async Task Linux_publication_keeps_ownership_until_completion_even_if_caller_cancels()
    {
        using var fixture = new Fixture(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? value = null;
        var writes = 0;
        LinuxSecretServiceSecretStore Store() => new("service", async (arguments, input, token) =>
        {
            if (arguments[0] == "lookup")
            {
                return value is null ? new DesktopSecretToolResult(1, "", "")
                    : new DesktopSecretToolResult(0, value, "");
            }

            Assert.False(token.CanBeCanceled);
            Interlocked.Increment(ref writes);
            entered.TrySetResult();
            await release.Task;
            value = input;
            return new DesktopSecretToolResult(0, "", "");
        }, (_, _, _) => Task.FromResult(new LinuxSecretServiceMetadata(value is null ? 0 : 1, 0)), fixture.Root);
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = Store().GetOrCreateAsync("key", "winner", cancellation.Token);
        Task<string>? second = null;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            cancellation.Cancel();
            second = Store().GetOrCreateAsync("key", "contender", deadline.Token);
            Assert.False(second.IsCompleted);
            Assert.Equal(1, writes);
            release.TrySetResult();
            Assert.Equal("winner", await first.WaitAsync(deadline.Token));
            Assert.Equal("winner", await second);
            Assert.Equal(1, writes);
        }
        finally
        {
            release.TrySetResult();
            await first;
            if (second is not null) await second;
        }
    }

    [Fact]
    public async Task Mac_throwing_native_add_still_clears_candidate_buffer()
    {
        byte[]? observed = null;
        var store = new MacOSKeychainSecretStore("service",
            (_, _) => throw new InvalidOperationException("Must not read."),
            (_, _, bytes) => { observed = bytes; throw new InvalidOperationException("Synthetic native failure."); });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.NotNull(observed);
        Assert.All(observed!, item => Assert.Equal((byte)0, item));
    }

    [Fact]
    public async Task Mac_wrappers_use_add_without_replace_and_return_the_same_winner()
    {
        var values = new ConcurrentDictionary<string, string>();
        var buffers = new ConcurrentBag<byte[]>();
        var adds = 0;
        MacOSKeychainSecretStore Store() => new("test-service",
            (_, name) => values.TryGetValue(name, out var value)
                ? new DesktopSecretLookupResult(0, Encoding.UTF8.GetBytes(value))
                : new DesktopSecretLookupResult(-25300, null),
            (_, name, bytes) =>
            {
                buffers.Add(bytes);
                if (!values.TryAdd(name, Encoding.UTF8.GetString(bytes))) return -25299;
                Interlocked.Increment(ref adds);
                return 0;
            });

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(index => Task.Run(() => Store().GetOrCreateAsync("key", $"candidate-{index}", CancellationToken.None))));

        Assert.Single(results.Distinct());
        Assert.Equal(values["key"], results[0]);
        Assert.Equal(1, adds);
        Assert.All(buffers, bytes => Assert.All(bytes, value => Assert.Equal((byte)0, value)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("original\n")]
    public async Task Mac_duplicate_returns_existing_even_when_empty(string existing)
    {
        var store = new MacOSKeychainSecretStore("test-service",
            (_, _) => new DesktopSecretLookupResult(0, Encoding.UTF8.GetBytes(existing)),
            (_, _, _) => -25299);

        Assert.Equal(existing, await store.GetOrCreateAsync("key", "candidate", CancellationToken.None));
    }

    [Theory]
    [InlineData(-25291)]
    [InlineData(-25293)]
    public async Task Mac_add_failure_does_not_read_or_replace_and_clears_candidate(int status)
    {
        byte[]? observed = null;
        var store = new MacOSKeychainSecretStore("private-service",
            (_, _) => throw new InvalidOperationException("Must not read on add failure."),
            (_, _, bytes) => { observed = bytes; return status; });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetOrCreateAsync("private-key", "private-candidate", CancellationToken.None));

        Assert.DoesNotContain("private-", failure.Message);
        Assert.NotNull(observed);
        Assert.All(observed!, value => Assert.Equal((byte)0, value));
    }

    [Fact]
    public async Task Mac_duplicate_followed_by_missing_fails_without_second_add()
    {
        var adds = 0;
        var store = new MacOSKeychainSecretStore("test-service",
            (_, _) => new DesktopSecretLookupResult(-25300, null),
            (_, _, _) => { adds++; return -25299; });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.Equal(1, adds);
    }

    [Fact]
    public async Task Mac_cancelled_creation_does_not_invoke_native_lookup_or_add()
    {
        var calls = 0;
        var store = new MacOSKeychainSecretStore("test-service",
            (_, _) => { calls++; return new DesktopSecretLookupResult(-25300, null); },
            (_, _, _) => { calls++; return 0; });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.GetOrCreateAsync("key", "candidate", cancellation.Token));
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cooperating_wrappers_publish_one_candidate_and_preserve_existing_values(bool linux)
    {
        using var fixture = new Fixture(linux);
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(index => Task.Run(() => fixture.Store().GetOrCreateAsync("key", $"candidate-{index}", CancellationToken.None))));

        Assert.Single(results.Distinct());
        Assert.Equal(1, fixture.Writes);
        Assert.Equal(results[0], await fixture.Store().GetOrCreateAsync("key", "replacement", CancellationToken.None));
        Assert.Equal(1, fixture.Writes);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "original\n")]
    [InlineData(true, "original\n")]
    public async Task Existing_empty_or_newline_value_is_not_replaced(bool linux, string existing)
    {
        using var fixture = new Fixture(linux);
        fixture.Value = existing;

        Assert.Equal(existing, await fixture.Store().GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.Equal(0, fixture.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Waiting_for_same_identity_can_cancel_without_lookup_or_write_and_retry(bool linux)
    {
        using var fixture = new Fixture(linux);
        var held = await DesktopSecretCreationLock.AcquireAsync(
            fixture.Backend, linux ? "service" : "", linux ? "key" : "SERVICE/KEY", fixture.Root, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var waiting = fixture.Store().GetOrCreateAsync("key", "candidate", cancellation.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(0, fixture.Reads);
        Assert.Equal(0, fixture.Writes);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        await held.DisposeAsync();

        Assert.Equal("retry", await fixture.Store().GetOrCreateAsync("key", "retry", CancellationToken.None));
        Assert.Equal(1, fixture.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lookup_failure_releases_creation_ownership_without_writing(bool linux)
    {
        using var fixture = new Fixture(linux) { FailRead = true };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Store().GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.DoesNotContain("private-error", failure.Message);
        Assert.Equal(0, fixture.Writes);
        fixture.FailRead = false;
        Assert.Equal("retry", await fixture.Store().GetOrCreateAsync("key", "retry", CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_failure_releases_ownership_and_can_retry(bool linux)
    {
        using var fixture = new Fixture(linux) { FailWrite = true };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Store().GetOrCreateAsync("key", "candidate", CancellationToken.None));
        Assert.DoesNotContain("private-error", failure.Message);
        Assert.Null(fixture.Value);
        fixture.FailWrite = false;
        Assert.Equal("retry", await fixture.Store().GetOrCreateAsync("key", "retry", CancellationToken.None));
    }

    [Theory]
    [InlineData(1, "", "private-error")]
    [InlineData(1, "partial-secret", "")]
    [InlineData(2, "", "")]
    [InlineData(0, "secret", "warning")]
    [InlineData(137, "", "")]
    public async Task Linux_ambiguous_or_failed_lookup_is_redacted_and_never_missing(int exit, string stdout, string stderr)
    {
        var store = new LinuxSecretServiceSecretStore("private-service",
            (_, _, _) => Task.FromResult(new DesktopSecretToolResult(exit, stdout, stderr)),
            (_, _, _) => throw new InvalidOperationException("Failed lookup must not query metadata."));

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadAsync("private-key", CancellationToken.None));
        Assert.DoesNotContain("private-", failure.Message);
        Assert.DoesNotContain("partial-secret", failure.Message);
    }

    [Fact]
    public async Task Linux_exact_missing_result_is_null()
    {
        var store = new LinuxSecretServiceSecretStore("service",
            (_, _, _) => Task.FromResult(new DesktopSecretToolResult(1, "", "")),
            (_, _, _) => Task.FromResult(new LinuxSecretServiceMetadata(0, 0)));
        Assert.Null(await store.ReadAsync("key", CancellationToken.None));
    }

    [Fact]
    public async Task Different_secret_identity_does_not_wait_for_an_unrelated_lock()
    {
        using var fixture = new Fixture(true);
        await using var held = await DesktopSecretCreationLock.AcquireAsync(
            fixture.Backend, "service", "different-key", fixture.Root, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.Equal("candidate", await fixture.Store().GetOrCreateAsync("key", "candidate", deadline.Token));
    }

    [Fact]
    public async Task Windows_target_aliases_share_creation_lock()
    {
        using var fixture = new Fixture(false);
        await using var held = await DesktopSecretCreationLock.AcquireAsync(
            fixture.Backend, "", "SERVICE/KEY", fixture.Root, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var aliased = new WindowsCredentialManagerSecretStore("SERVICE", _ =>
            throw new InvalidOperationException("Alias must wait before reading."), (_, _) => { }, fixture.Root);
        var pending = aliased.GetOrCreateAsync("KEY", "candidate", cancellation.Token);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    private sealed class Fixture(bool linux) : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-secret-lock-test-").FullName;
        public string Backend => linux ? "linux-secret-service" : "windows-credential-manager";
        public string? Value;
        public int Reads;
        public int Writes;
        public bool FailRead;
        public bool FailWrite;

        public ISecretStore Store()
        {
            if (!linux)
            {
                return new WindowsCredentialManagerSecretStore("service", target =>
                {
                    Assert.Equal("service/key", target);
                    Interlocked.Increment(ref Reads);
                    return FailRead ? new DesktopSecretLookupResult(5, null)
                        : Value is null ? new DesktopSecretLookupResult(1168, null)
                        : new DesktopSecretLookupResult(0, Encoding.Unicode.GetBytes(Value));
                }, (target, candidate) =>
                {
                    Assert.Equal("service/key", target);
                    if (FailWrite) throw new InvalidOperationException("Synthetic native write failed.");
                    Interlocked.Increment(ref Writes);
                    Value = candidate;
                }, Root);
            }

            return new LinuxSecretServiceSecretStore("service", async (arguments, input, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                if (arguments[0] == "lookup")
                {
                    Interlocked.Increment(ref Reads);
                    if (FailRead) return new DesktopSecretToolResult(1, "", "private-error");
                    return Value is null ? new DesktopSecretToolResult(1, "", "")
                        : new DesktopSecretToolResult(0, Value, "");
                }

                Assert.Equal("store", arguments[0]);
                if (FailWrite) return new DesktopSecretToolResult(1, "", "private-error");
                Interlocked.Increment(ref Writes);
                Value = input;
                return new DesktopSecretToolResult(0, "", "");
            }, (_, _, _) => Task.FromResult(new LinuxSecretServiceMetadata(Value is null ? 0 : 1, 0)), Root);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
