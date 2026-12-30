using System.Text;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class MacOSSecretSaveTests
{
    [Theory]
    [InlineData("replacement")]
    [InlineData("")]
    [InlineData("replacement\nλ")]
    public async Task Existing_item_is_updated_in_place_including_empty_and_utf8(string value)
    {
        var native = new Native { Value = "original" };
        native.Finds.Enqueue((0, 101));
        await Store(native).SaveAsync("private-name", value, CancellationToken.None);
        Assert.Equal(value, native.Value);
        Assert.Equal(new[] { "find", "update", "release:101" }, native.Calls);
        Assert.True(native.UpdateBufferLength > 0);
        Assert.Equal(Encoding.UTF8.GetByteCount(value), (int)native.UpdateLength);
        AssertCleared(native);
    }

    [Theory]
    [InlineData(-25293)] // Authorization denied.
    [InlineData(-25291)] // Service unavailable.
    [InlineData(-25300)] // Item disappeared after successful lookup: do not recreate it.
    public async Task Failed_replacement_retains_old_value_without_add_or_delete(int status)
    {
        var native = new Native { Value = "original", UpdateStatus = status };
        native.Finds.Enqueue((0, 101));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "private-replacement", CancellationToken.None));
        Assert.Equal("original", native.Value);
        Assert.Equal(new[] { "find", "update", "release:101" }, native.Calls);
        Assert.DoesNotContain("private-", failure.Message);
        AssertCleared(native);
    }

    [Fact]
    public async Task Confirmed_missing_adds_and_releases_returned_reference()
    {
        var native = new Native();
        native.Finds.Enqueue((-25300, 0));
        await Store(native).SaveAsync("private-name", "new", CancellationToken.None);
        Assert.Equal("new", native.Value);
        Assert.Equal(new[] { "find", "add", "release:202" }, native.Calls);
        AssertCleared(native);
    }

    [Fact]
    public async Task Duplicate_add_race_updates_winner_after_one_relookup()
    {
        var native = new Native { AddStatus = -25299, OnAdd = n => n.Value = "winner" };
        native.Finds.Enqueue((-25300, 0));
        native.Finds.Enqueue((0, 102));
        await Store(native).SaveAsync("private-name", "replacement", CancellationToken.None);
        Assert.Equal("replacement", native.Value);
        Assert.Equal(new[] { "find", "add", "release:202", "find", "update", "release:102" }, native.Calls);
        AssertCleared(native);
    }

    [Fact]
    public async Task Failed_update_of_duplicate_winner_preserves_winner()
    {
        var native = new Native { AddStatus = -25299, UpdateStatus = -25293, OnAdd = n => n.Value = "winner" };
        native.Finds.Enqueue((-25300, 0));
        native.Finds.Enqueue((0, 102));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal("winner", native.Value);
        Assert.Equal(new[] { "find", "add", "release:202", "find", "update", "release:102" }, native.Calls);
        AssertCleared(native);
    }

    [Theory]
    [InlineData(-25300)]
    [InlineData(-25293)]
    public async Task Duplicate_then_missing_or_unreadable_stops_without_another_add(int status)
    {
        var native = new Native { AddStatus = -25299 };
        native.Finds.Enqueue((-25300, 0));
        native.Finds.Enqueue((status, 103));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal(new[] { "find", "add", "release:202", "find", "release:103" }, native.Calls);
        AssertCleared(native);
    }

    [Theory]
    [InlineData(-25291)]
    [InlineData(-25293)]
    [InlineData(-50)]
    public async Task Lookup_failure_is_never_missing_and_releases_even_an_error_reference(int status)
    {
        var native = new Native { Value = "original" };
        native.Finds.Enqueue((status, 101));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "private-replacement", CancellationToken.None));
        Assert.Equal("original", native.Value);
        Assert.Equal(new[] { "find", "release:101" }, native.Calls);
        Assert.DoesNotContain("private-", failure.Message);
        AssertCleared(native);
    }

    [Fact]
    public async Task Success_without_reference_fails_without_publication()
    {
        var native = new Native();
        native.Finds.Enqueue((0, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal(new[] { "find" }, native.Calls);
        AssertCleared(native);
    }

    [Fact]
    public async Task Add_failure_surfaces_without_retry_and_cleans_all_buffers()
    {
        var native = new Native { AddStatus = -25293 };
        native.Finds.Enqueue((-25300, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal(new[] { "find", "add", "release:202" }, native.Calls);
        Assert.Null(native.Value);
        AssertCleared(native);
    }

    [Theory]
    [InlineData("find")]
    [InlineData("add")]
    [InlineData("update")]
    public async Task Native_exception_releases_returned_references_and_clears_buffers(string operation)
    {
        var native = new Native { ThrowAt = operation, Value = "original" };
        native.Finds.Enqueue((operation == "add" ? -25300 : 0, operation == "add" ? 0 : 101));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal("original", native.Value);
        Assert.Contains(operation == "add" ? "release:202" : "release:101", native.Calls);
        AssertCleared(native);
    }

    [Fact]
    public async Task Precancelled_call_never_enters_native_api()
    {
        var native = new Native();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Store(native).SaveAsync("private-name", "replacement", cancellation.Token));
        Assert.Empty(native.Calls);
        Assert.Empty(native.Buffers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_after_lookup_but_before_publication_does_not_mutate(bool missing)
    {
        using var cancellation = new CancellationTokenSource();
        var native = new Native { Value = "original", OnFind = () => cancellation.Cancel() };
        native.Finds.Enqueue((missing ? -25300 : 0, missing ? 0 : 101));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Store(native).SaveAsync("private-name", "replacement", cancellation.Token));
        Assert.Equal("original", native.Value);
        Assert.DoesNotContain("add", native.Calls);
        Assert.DoesNotContain("update", native.Calls);
        if (!missing) Assert.Contains("release:101", native.Calls);
        AssertCleared(native);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_inside_successful_publication_reports_committed_result(bool missing)
    {
        using var cancellation = new CancellationTokenSource();
        var native = new Native { OnAdd = _ => cancellation.Cancel(), OnUpdate = () => cancellation.Cancel() };
        native.Finds.Enqueue((missing ? -25300 : 0, missing ? 0 : 101));
        await Store(native).SaveAsync("private-name", "replacement", cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal("replacement", native.Value);
        AssertCleared(native);
    }

    [Fact]
    public async Task Cancellation_during_duplicate_add_finishes_bounded_admitted_publication()
    {
        using var cancellation = new CancellationTokenSource();
        var native = new Native { AddStatus = -25299, OnAdd = _ => cancellation.Cancel() };
        native.Finds.Enqueue((-25300, 0));
        native.Finds.Enqueue((0, 102));
        await Store(native).SaveAsync("private-name", "replacement", cancellation.Token);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal("replacement", native.Value);
        Assert.Equal(2, native.Calls.Count(call => call == "find"));
        AssertCleared(native);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ambiguous_native_exception_is_surfaced_without_stale_rollback(bool missing)
    {
        var native = new Native { Value = "original", ThrowAt = missing ? "add" : "update" };
        native.OnAdd = n => n.Value = "replacement";
        native.OnUpdate = () => native.Value = "replacement";
        native.Finds.Enqueue((missing ? -25300 : 0, missing ? 0 : 101));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(native).SaveAsync("private-name", "replacement", CancellationToken.None));
        Assert.Equal("replacement", native.Value);
        Assert.Single(native.Calls, call => call is "add" or "update");
        AssertCleared(native);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failure_and_precancellation_are_returned_tasks_not_synchronous_exceptions(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var native = new Native();
        native.Finds.Enqueue((-25293, 101));
        if (cancel) cancellation.Cancel();
        Task? operation = null;
        var synchronousFailure = Record.Exception(() =>
        {
            operation = Store(native).SaveAsync("private-name", "replacement", cancellation.Token);
        });
        Assert.Null(synchronousFailure);
        Assert.NotNull(operation);
        if (cancel)
        {
            Assert.True(operation!.IsCanceled);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation!);
            Assert.Empty(native.Calls);
        }
        else
        {
            Assert.True(operation!.IsFaulted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => operation!);
            Assert.Equal(new[] { "find", "release:101" }, native.Calls);
            AssertCleared(native);
        }
    }

    private static MacOSKeychainSecretStore Store(Native native) => new("private-service",
        (_, _) => throw new InvalidOperationException("Save must not read existing secret bytes."),
        (_, _, _) => throw new InvalidOperationException("GetOrCreate adapter must remain separate."), native);

    private static void AssertCleared(Native native)
    {
        Assert.NotEmpty(native.Buffers);
        Assert.All(native.Buffers, bytes => Assert.All(bytes, b => Assert.Equal((byte)0, b)));
    }

    private sealed class Native : IMacOSKeychainSaveNative
    {
        internal readonly Queue<(int Status, int Item)> Finds = new();
        internal readonly List<string> Calls = new();
        internal readonly List<byte[]> Buffers = new();
        internal string? Value;
        internal int AddStatus;
        internal int UpdateStatus;
        internal string? ThrowAt;
        internal Action? OnFind;
        internal Action<Native>? OnAdd;
        internal Action? OnUpdate;
        internal int UpdateBufferLength;
        internal uint UpdateLength;

        public int Find(byte[] service, byte[] account, out IntPtr item)
        {
            Calls.Add("find");
            Buffers.Add(service);
            Buffers.Add(account);
            Assert.Equal("private-service", Encoding.UTF8.GetString(service));
            Assert.Equal("private-name", Encoding.UTF8.GetString(account));
            var found = Finds.Dequeue();
            item = new IntPtr(found.Item);
            OnFind?.Invoke();
            if (ThrowAt == "find") throw new InvalidOperationException("Synthetic native failure.");
            return found.Status;
        }

        public int Add(byte[] service, byte[] account, byte[] secret, uint length, out IntPtr item)
        {
            Calls.Add("add");
            Buffers.Add(secret);
            item = new IntPtr(202);
            OnAdd?.Invoke(this);
            if (ThrowAt == "add") throw new InvalidOperationException("Synthetic native failure.");
            if (AddStatus == 0) Value = Encoding.UTF8.GetString(secret, 0, (int)length);
            return AddStatus;
        }

        public int Update(IntPtr item, byte[] secret, uint length)
        {
            Calls.Add("update");
            Buffers.Add(secret);
            Assert.NotEqual(IntPtr.Zero, item);
            UpdateBufferLength = secret.Length;
            UpdateLength = length;
            OnUpdate?.Invoke();
            if (ThrowAt == "update") throw new InvalidOperationException("Synthetic native failure.");
            if (UpdateStatus == 0) Value = Encoding.UTF8.GetString(secret, 0, (int)length);
            return UpdateStatus;
        }

        public void Release(IntPtr item) => Calls.Add($"release:{item.ToInt64()}");
    }
}
