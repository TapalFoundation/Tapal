using System.Collections.Concurrent;
using System.Reflection;
using Tapal.Core.Domain;
using Tapal.Data.Store;

namespace Tapal.UnitTests;

public sealed class OperationReplayLeaseRunnerTests
{
    private static readonly OperationReplayLeaseOptions Options = new(
        TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(10));

    private static readonly QueuedMailOperation TestOperation = new(
        "operation",
        MessageOperationKind.MarkRead,
        "acct-1",
        "msg-1",
        DateTimeOffset.UtcNow,
        "{}",
        0);

    public interface IReplayTestStore : ILocalMailStore, IClaimedOperationReplayAdmissionStore { }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Already_cancelled_outer_token_waits_for_provider_cleanup(bool cleanupFaults)
    {
        _ = cleanupFaults;
        var store = CreateStore();
        using var outer = new CancellationTokenSource();
        outer.Cancel();
        var cleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerEntered = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OperationReplayLeaseRunner.RunAsync(store, TestOperation, "owner", Options, token =>
            {
                providerEntered = true;
                return cleanup.Task;
            }, outer.Token));

        Assert.False(providerEntered);
        Assert.Equal(outer.Token, error.CancellationToken);
        Assert.Equal(0, ((StoreProxy)store).RenewCalls);
    }

    [Fact]
    public async Task Legacy_id_only_overload_fails_closed_before_invoking_provider()
    {
        var store = CreateStore();
        var providerEntered = false;
        await Assert.ThrowsAsync<OperationReplayLeaseLostException>(() =>
            OperationReplayLeaseRunner.RunAsync(store, "operation", "owner", Options, _ =>
            {
                providerEntered = true;
                return Task.CompletedTask;
            }, CancellationToken.None));
        Assert.False(providerEntered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_renewal_waits_for_cleanup_and_keeps_cancellation(bool cleanupFaults)
    {
        var renewal = new TaskCompletionSource<bool>();
        var cleanup = new TaskCompletionSource();
        var store = CreateStore(() => renewal.Task);
        using var outer = new CancellationTokenSource();
        using var context = new ContinuationPump();
        var previous = SynchronizationContext.Current;
        Task? run = null;
        var providerCancelled = false;
        CancellationTokenRegistration registration = default;
        var renewalCancellation = new OperationCanceledException("Renewal cancelled", outer.Token);
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            run = OperationReplayLeaseRunner.RunAsync(store, TestOperation, "owner", Options, token =>
            {
                registration = token.Register(() => providerCancelled = true);
                return cleanup.Task;
            }, outer.Token);
            context.RunUntil(() => ((StoreProxy)store).RenewCalls == 1);
            outer.Cancel();
            Assert.True(providerCancelled);

            // Complete outside the captured context so its continuation is posted
            // into this pump synchronously, then run it before checking ownership.
            context.CompleteOutside(() => renewal.SetException(renewalCancellation));
            context.Drain();
            Assert.False(run.IsCompleted);
            Assert.False(cleanup.Task.IsCompleted);
        }
        finally
        {
            try
            {
                context.CompleteOutside(() =>
                {
                    if (cleanupFaults)
                        cleanup.TrySetException(new InvalidOperationException("Delayed cleanup fault"));
                    else
                        cleanup.TrySetResult();
                });
                if (run is not null)
                    context.RunUntil(() => run.IsCompleted);
            }
            finally
            {
                registration.Dispose();
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => run!);
        Assert.Same(renewalCancellation, error);
        Assert.Equal(1, ((StoreProxy)store).RenewCalls);
    }

    [Fact]
    public async Task Provider_failure_is_preserved_when_outer_token_is_live()
    {
        var cause = new InvalidOperationException("Provider rejected request");
        var run = OperationReplayLeaseRunner.RunAsync(CreateStore(), TestOperation, "owner", Options,
            _ => Task.FromException(cause), CancellationToken.None);

        Assert.Same(cause, await Assert.ThrowsAsync<InvalidOperationException>(() => run));
    }

    [Fact]
    public async Task Provider_originated_cancellation_preserves_original_exception()
    {
        using var providerCancellation = new CancellationTokenSource();
        providerCancellation.Cancel();
        var cause = new OperationCanceledException("Provider cancellation", providerCancellation.Token);
        var run = OperationReplayLeaseRunner.RunAsync(CreateStore(), TestOperation, "owner", Options,
            _ => Task.FromException(cause), CancellationToken.None);

        var error = await Assert.ThrowsAsync<OperationCanceledException>(() => run);
        Assert.Same(cause, error);
        Assert.Equal(providerCancellation.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lease_loss_waits_for_cleanup_and_remains_authoritative(bool renewalFaults)
    {
        var renewal = new TaskCompletionSource<bool>();
        var cleanup = new TaskCompletionSource();
        var store = CreateStore(() => renewal.Task);
        var cause = new IOException("Lease store unavailable");
        var providerCancelled = false;
        CancellationTokenRegistration registration = default;
        using var context = new ContinuationPump();
        var previous = SynchronizationContext.Current;
        Task? run = null;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            run = OperationReplayLeaseRunner.RunAsync(store, TestOperation, "owner", Options, token =>
            {
                registration = token.Register(() => providerCancelled = true);
                return cleanup.Task;
            }, CancellationToken.None);
            context.RunUntil(() => ((StoreProxy)store).RenewCalls == 1);
            context.CompleteOutside(() =>
            {
                if (renewalFaults) renewal.SetException(cause);
                else renewal.SetResult(false);
            });
            context.Drain();
            Assert.True(providerCancelled);
            Assert.False(run.IsCompleted);
        }
        finally
        {
            try
            {
                context.CompleteOutside(() => cleanup.TrySetException(
                    new InvalidOperationException("Provider failed while stopping")));
                if (run is not null)
                    context.RunUntil(() => run.IsCompleted);
            }
            finally
            {
                registration.Dispose();
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        var error = await Assert.ThrowsAsync<OperationReplayLeaseLostException>(() => run!);
        if (renewalFaults) Assert.Same(cause, error.InnerException);
        else Assert.Null(error.InnerException);
        Assert.Contains("operation", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, ((StoreProxy)store).RenewCalls);
    }

    [Fact]
    public async Task Completed_provider_returns_without_renewing_lease()
    {
        var store = CreateStore();
        await OperationReplayLeaseRunner.RunAsync(store, TestOperation, "owner", Options,
            _ => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(0, ((StoreProxy)store).RenewCalls);
    }

    private static ILocalMailStore CreateStore(Func<Task<bool>>? renew = null)
    {
        var store = DispatchProxy.Create<IReplayTestStore, StoreProxy>();
        ((StoreProxy)store).Renew = renew ?? (() => throw new InvalidOperationException("Unexpected renewal"));
        return store;
    }

    // DispatchProxy creates a derived runtime type, hence public and non-sealed.
    public class StoreProxy : DispatchProxy
    {
        public Func<Task<bool>> Renew { get; set; } = null!;
        public int RenewCalls { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IClaimedOperationReplayAdmissionStore.AdmitClaimedOperationReplayAsync))
            {
                Assert.NotNull(args);
                Assert.Equal(TestOperation.Id, Assert.IsType<QueuedMailOperation>(args[0]).Id);
                Assert.Equal("owner", args[1]);
                return Task.FromResult(true);
            }
            if (targetMethod?.Name != nameof(ILocalMailStore.RenewClaimedOperationLeaseAsync))
                throw new NotSupportedException(targetMethod?.Name);
            Assert.NotNull(args);
            Assert.Equal("operation", args[0]);
            Assert.Equal("owner", args[1]);
            Assert.True((DateTimeOffset)args[3]! > (DateTimeOffset)args[2]!);
            RenewCalls++;
            return Renew();
        }
    }

    private sealed class ContinuationPump : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> work = new();

        public override void Post(SendOrPostCallback callback, object? state) => work.Add((callback, state));

        public void RunUntil(Func<bool> condition)
        {
            while (!condition())
            {
                // A bounded failure guard while awaiting the actual renewal timer,
                // not a sleep used to guess whether the runner has settled.
                if (!work.TryTake(out var item, TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Expected lease runner continuation did not arrive.");
                item.Callback(item.State);
            }
        }

        public void Drain()
        {
            while (work.TryTake(out var item)) item.Callback(item.State);
        }

        public void CompleteOutside(Action complete)
        {
            var previous = Current;
            SetSynchronizationContext(null);
            try { complete(); }
            finally { SetSynchronizationContext(previous); }
        }

        public void Dispose() => work.Dispose();
    }
}
