using System.Text.Json;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class HelperAccessTests
{
    [Theory]
    [InlineData(HelperAccessPermission.Paused, 0)]
    [InlineData(HelperAccessPermission.Allowed, 1)]
    [InlineData(HelperAccessPermission.Unavailable, 0)]
    public async Task Startup_obeys_saved_permission(HelperAccessPermission permission, int expectedStarts)
    {
        var preferences = new Preferences { Permission = permission };
        var listener = new Listener();
        await using var coordinator = new HelperAccessCoordinator(preferences, listener);
        var status = await coordinator.InitializeAsync(default);
        Assert.Equal(expectedStarts, listener.Starts);
        Assert.Equal(permission, status.Permission);
        Assert.Equal(permission == HelperAccessPermission.Allowed, status.ListenerRunning);
        Assert.Equal(0, preferences.Saves);
    }

    [Fact]
    public async Task Pause_publishes_before_stopping_and_restart_stays_paused()
    {
        var preferences = new Preferences();
        var listener = new Listener();
        await using var coordinator = new HelperAccessCoordinator(preferences, listener);
        await coordinator.SetAllowedAsync(true, default);
        listener.Stopping = () => Assert.Equal(HelperAccessPermission.Paused, preferences.Permission);
        var paused = await coordinator.SetAllowedAsync(false, default);
        Assert.Equal(HelperAccessFailure.None, paused.Failure);
        Assert.False(paused.ListenerRunning);
        var next = new Listener();
        await using var restarted = new HelperAccessCoordinator(preferences, next);
        await restarted.InitializeAsync(default);
        Assert.Equal(0, next.Starts);
    }

    [Theory]
    [InlineData(true, HelperAccessPermission.Paused)]
    [InlineData(false, HelperAccessPermission.Allowed)]
    [InlineData(true, HelperAccessPermission.Allowed)]
    [InlineData(false, HelperAccessPermission.Paused)]
    [InlineData(false, HelperAccessPermission.Unavailable)]
    public async Task Failed_publication_reports_observed_state_without_claiming_success(bool desired, HelperAccessPermission actual)
    {
        var preferences = new Preferences { FailSave = true, Permission = actual };
        var listener = new Listener();
        await using var coordinator = new HelperAccessCoordinator(preferences, listener);
        var status = await coordinator.SetAllowedAsync(desired, default);
        Assert.Equal(actual, status.Permission);
        Assert.Equal(HelperAccessFailure.Save, status.Failure);
        Assert.Equal(0, listener.Starts);
        Assert.False(status.ListenerRunning);
    }

    [Fact]
    public async Task Failed_pause_does_not_claim_existing_listener_is_stopped()
    {
        var preferences = new Preferences();
        var listener = new Listener();
        await using var coordinator = new HelperAccessCoordinator(preferences, listener);
        await coordinator.SetAllowedAsync(true, default);
        preferences.FailSave = true;
        var status = await coordinator.SetAllowedAsync(false, default);
        Assert.Equal(HelperAccessPermission.Allowed, status.Permission);
        Assert.True(status.ListenerRunning);
        Assert.Equal(HelperAccessFailure.Save, status.Failure);
    }

    [Fact]
    public async Task Bind_failure_retains_saved_allow_and_stop_failure_retains_saved_pause()
    {
        var preferences = new Preferences();
        var listener = new Listener { FailStart = true };
        var coordinator = new HelperAccessCoordinator(preferences, listener);
        var allowed = await coordinator.SetAllowedAsync(true, default);
        Assert.Equal(HelperAccessPermission.Allowed, preferences.Permission);
        Assert.Equal(HelperAccessFailure.Start, allowed.Failure);
        Assert.False(allowed.ListenerRunning);
        listener.FailStart = false;
        await coordinator.SetAllowedAsync(true, default);
        listener.FailStop = true;
        var paused = await coordinator.SetAllowedAsync(false, default);
        Assert.Equal(HelperAccessPermission.Paused, preferences.Permission);
        Assert.Equal(HelperAccessFailure.Stop, paused.Failure);
        Assert.True(paused.ListenerRunning);
        listener.FailStop = false;
        await coordinator.DisposeAsync();
    }

    [Fact]
    public async Task Pause_waits_for_startup_and_cannot_be_overwritten_by_late_start()
    {
        var preferences = new Preferences { Permission = HelperAccessPermission.Allowed };
        var listener = new Listener { ReleaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var coordinator = new HelperAccessCoordinator(preferences, listener);
        var startup = coordinator.InitializeAsync(default);
        Task<HelperAccessStatus>? pause = null;
        try
        {
            await listener.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            pause = coordinator.SetAllowedAsync(false, default);
            Assert.False(pause.IsCompleted);
            Assert.Equal(0, preferences.Saves);
            listener.ReleaseStart.SetResult();
            await Task.WhenAll(startup, pause).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HelperAccessPermission.Paused, coordinator.Current.Permission);
            Assert.False(listener.IsRunning);
            Assert.Equal(1, listener.Starts);
        }
        finally
        {
            listener.ReleaseStart.TrySetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            if (pause is not null) await pause.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Shutdown_waits_for_owned_start_then_stops_and_rejects_queued_allow_without_changing_preference()
    {
        var preferences = new Preferences { Permission = HelperAccessPermission.Allowed };
        var listener = new Listener { ReleaseStart = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var coordinator = new HelperAccessCoordinator(preferences, listener);
        var startup = coordinator.InitializeAsync(default);
        Task<HelperAccessStatus>? queued = null;
        try
        {
            await listener.StartEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            queued = coordinator.SetAllowedAsync(true, default);
            var dispose = coordinator.DisposeAsync().AsTask();
            listener.ReleaseStart.SetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => queued);
            await dispose.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(listener.IsRunning);
            Assert.Equal(0, preferences.Saves);
            Assert.Equal(HelperAccessPermission.Allowed, preferences.Permission);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.SetAllowedAsync(true, default));
            await coordinator.DisposeAsync();
        }
        finally
        {
            listener.ReleaseStart.TrySetResult();
            await startup.WaitAsync(TimeSpan.FromSeconds(5));
            if (queued is not null)
            {
                try { await queued.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (ObjectDisposedException) { }
            }
            await coordinator.DisposeAsync();
        }
    }

    [Fact]
    public async Task Synchronous_shutdown_is_registered_before_stop_notifications_reenter_dispose()
    {
        var preferences = new Preferences { Permission = HelperAccessPermission.Allowed };
        var listener = new Listener();
        var coordinator = new HelperAccessCoordinator(preferences, listener);
        await coordinator.InitializeAsync(default);
        var callbacks = 0;
        listener.Stopping = () =>
        {
            callbacks++;
            Assert.False(coordinator.ShutdownTask.IsCompleted);
            coordinator.Dispose();
        };
        coordinator.Dispose();
        await coordinator.ShutdownTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, callbacks);
        Assert.False(listener.IsRunning);
        Assert.Equal(HelperAccessPermission.Allowed, preferences.Permission);
        coordinator.Dispose();
        Assert.Equal(2, callbacks);
    }

    [Theory]
    [InlineData("tools/list")]
    [InlineData("tools/call")]
    public async Task Endpoint_checks_each_request_without_replacing_authentication(string method)
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registered = await registry.RegisterAsync("Synthetic helper", McpClientPolicyPreset.ReadOnly, default);
        var preferences = new Preferences { Permission = HelperAccessPermission.Allowed };
        var executor = new RecordingExecutor();
        var endpoint = new McpJsonRpcEndpoint(registry, executor, new InMemoryMcpAuditSink(), preferences);
        using var request = JsonDocument.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":{\"name\":\"mail_accounts\"}}");
        var first = await endpoint.HandleAsync(request.RootElement, registered.Token, default);
        Assert.NotNull(first!["result"]);
        var count = executor.Calls;
        preferences.Permission = HelperAccessPermission.Paused;
        var denied = await endpoint.HandleAsync(request.RootElement, registered.Token, default);
        Assert.Equal(-32003, denied!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(HelperAccessAdmission.PausedMessage, denied["error"]!["message"]!.GetValue<string>());
        Assert.Equal(count, executor.Calls);
        var unauthenticated = await endpoint.HandleAsync(request.RootElement, "invalid-synthetic", default);
        Assert.Equal(-32001, unauthenticated!["error"]!["code"]!.GetValue<int>());
        preferences.Permission = HelperAccessPermission.Unavailable;
        var unavailable = await endpoint.HandleAsync(request.RootElement, registered.Token, default);
        Assert.Equal(HelperAccessAdmission.UnavailableMessage, unavailable!["error"]!["message"]!.GetValue<string>());
        Assert.Equal(count, executor.Calls);
        preferences.Permission = HelperAccessPermission.Allowed;
        Assert.NotNull((await endpoint.HandleAsync(request.RootElement, registered.Token, default))!["result"]);
        Assert.Equal(count + 1, executor.Calls);
    }

    [Fact]
    public async Task An_admitted_request_may_finish_after_pause_but_the_next_request_is_denied()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registered = await registry.RegisterAsync("Synthetic barrier helper", McpClientPolicyPreset.ReadOnly, default);
        var preferences = new Preferences { Permission = HelperAccessPermission.Allowed };
        var executor = new RecordingExecutor { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var endpoint = new McpJsonRpcEndpoint(registry, executor, new InMemoryMcpAuditSink(), preferences);
        using var request = JsonDocument.Parse("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"mail_accounts\"}}");
        var admitted = endpoint.HandleAsync(request.RootElement, registered.Token, default);
        try
        {
            await executor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await preferences.SaveAsync(false, default);
            var denied = await endpoint.HandleAsync(request.RootElement, registered.Token, default);
            Assert.Equal(-32003, denied!["error"]!["code"]!.GetValue<int>());
            Assert.False(admitted.IsCompleted);
            Assert.Equal(1, executor.Calls);
            executor.Release.SetResult();
            var result = await admitted.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(result!["result"]!["isError"]!.GetValue<bool>());
        }
        finally
        {
            executor.Release.TrySetResult();
            await admitted.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Legacy_stdio_rejects_paused_startup_before_consuming_input()
    {
        var registry = new SecretStoreMcpClientRegistry(new InMemorySecretStore());
        var registered = await registry.RegisterAsync("Synthetic legacy helper", McpClientPolicyPreset.ReadOnly, default);
        var preferences = new Preferences();
        var executor = new RecordingExecutor();
        var endpoint = new McpJsonRpcEndpoint(registry, executor, new InMemoryMcpAuditSink(), preferences);
        var server = new McpStdioServer(registry, endpoint, preferences);
        using var input = new StringReader("synthetic unread input");
        using var output = new StringWriter();
        Assert.Equal(3, await server.RunAsync(input, output, registered.Token, default));
        Assert.Equal("synthetic unread input", await input.ReadToEndAsync());
        Assert.Empty(output.ToString());
        Assert.Equal(0, executor.Calls);
    }

    private sealed class Preferences : IHelperAccessPreferences
    {
        public HelperAccessPermission Permission { get; set; }
        public bool FailSave { get; set; }
        public int Saves { get; private set; }
        public Task<HelperAccessPermission> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Permission);
        public Task<HelperAccessSaveResult> SaveAsync(bool allowHelpers, CancellationToken cancellationToken)
        {
            Saves++;
            if (!FailSave) Permission = allowHelpers ? HelperAccessPermission.Allowed : HelperAccessPermission.Paused;
            return Task.FromResult(new HelperAccessSaveResult(Permission, !FailSave));
        }
    }

    private sealed class Listener : IMcpLoopbackServer
    {
        public bool IsRunning { get; private set; }
        public Uri? Endpoint => IsRunning ? new("http://127.0.0.1:17873/mcp/") : null;
        public int Starts { get; private set; }
        public bool FailStart { get; set; }
        public bool FailStop { get; set; }
        public Action? Stopping { get; set; }
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? ReleaseStart { get; set; }
        public async Task<McpLoopbackServerStatus> StartAsync(string host, int port, CancellationToken cancellationToken)
        {
            Starts++;
            StartEntered.TrySetResult();
            if (ReleaseStart is not null) await ReleaseStart.Task;
            if (FailStart) throw new IOException("synthetic bind failure");
            IsRunning = true;
            return new(true, Endpoint, "Started");
        }
        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopping?.Invoke();
            if (FailStop) throw new IOException("synthetic stop failure");
            IsRunning = false;
            return Task.CompletedTask;
        }
        public Task JoinStoppedAsync(CancellationToken cancellationToken) =>
            IsRunning ? Task.FromException(new InvalidOperationException("Synthetic listener is still running."))
                : Task.CompletedTask;
    }

    private sealed class RecordingExecutor : IMcpToolExecutor
    {
        public int Calls { get; private set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release { get; set; }
        public IReadOnlyList<McpToolDescriptor> ListTools(AgentClient client)
        {
            Calls++;
            return [];
        }
        public async Task<McpToolCallResult> ExecuteAsync(AgentClient client, McpToolCall call, CancellationToken cancellationToken)
        {
            Calls++;
            Entered.TrySetResult();
            if (Release is not null) await Release.Task;
            return McpToolCallResult.Success("synthetic allowed");
        }
    }
}
