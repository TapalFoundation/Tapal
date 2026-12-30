using Tapal.App.Services;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class HelperAccessPreferenceTests
{
    [Fact]
    public async Task Missing_is_paused_and_independent_instances_observe_allow_pause_and_owner_only_publication()
    {
        using var fixture = new Fixture();
        var first = new HelperAccessPreferenceService(fixture.Platform);
        var second = new HelperAccessPreferenceService(fixture.Platform);
        Assert.Equal(HelperAccessPermission.Paused, await first.ReadAsync(default));
        Assert.False(File.Exists(fixture.Path));
        Assert.True((await first.SaveAsync(true, default)).Succeeded);
        Assert.Equal(HelperAccessPermission.Allowed, await second.ReadAsync(default));
        Assert.True((await second.SaveAsync(false, default)).Succeeded);
        Assert.Equal(HelperAccessPermission.Paused, await first.ReadAsync(default));
        Assert.Equal(HelperAccessPermission.Paused, await new HelperAccessPreferenceService(fixture.Platform).ReadAsync(default));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(fixture.Path));
        }
        Assert.Empty(Directory.GetFiles(fixture.Platform.Paths.ConfigDirectory, "*.tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"allowHelpers\":true}")]
    [InlineData("{\"schemaVersion\":2,\"allowHelpers\":true}")]
    [InlineData("{\"schemaVersion\":1,\"allowHelpers\":false,\"allowHelpers\":true}")]
    [InlineData("{\"schemaVersion\":1,\"allowHelpers\":false,\"AllowHelpers\":true}")]
    public async Task Ambiguous_or_unsupported_preference_fails_closed_without_overwriting_bytes(string json)
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Platform.Paths.ConfigDirectory);
        await File.WriteAllTextAsync(fixture.Path, json);
        var preferences = new HelperAccessPreferenceService(fixture.Platform);
        Assert.Equal(HelperAccessPermission.Unavailable, await preferences.ReadAsync(default));
        Assert.Equal(json, await File.ReadAllTextAsync(fixture.Path));
    }

    [Fact]
    public async Task Unreadable_path_does_not_silently_enable_or_report_a_successful_write()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Path);
        var preferences = new HelperAccessPreferenceService(fixture.Platform);
        Assert.Equal(HelperAccessPermission.Unavailable, await preferences.ReadAsync(default));
        var saved = await preferences.SaveAsync(true, default);
        Assert.False(saved.Succeeded);
        Assert.Equal(HelperAccessPermission.Unavailable, saved.Permission);
        Assert.True(Directory.Exists(fixture.Path));
    }

    [Fact]
    public async Task Cancellation_while_another_owner_holds_the_lock_preserves_permission_and_allows_retry()
    {
        using var fixture = new Fixture();
        var preferences = new HelperAccessPreferenceService(fixture.Platform);
        Assert.True((await preferences.SaveAsync(true, default)).Succeeded);
        var before = await File.ReadAllBytesAsync(fixture.Path);
        await using (var owner = new FileStream(fixture.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var cancellation = new CancellationTokenSource();
            var pending = preferences.SaveAsync(false, cancellation.Token);
            Assert.False(pending.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(before, await File.ReadAllBytesAsync(fixture.Path));
        }
        Assert.Equal(HelperAccessPermission.Allowed, await preferences.ReadAsync(default));
        Assert.True((await preferences.SaveAsync(false, default)).Succeeded);
        Assert.Equal(HelperAccessPermission.Paused, await preferences.ReadAsync(default));
    }

    [Fact]
    public async Task Pre_canceled_allow_creates_no_setting_or_lock_and_other_profiles_remain_independent()
    {
        using var first = new Fixture();
        using var second = new Fixture();
        var preferences = new HelperAccessPreferenceService(first.Platform);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preferences.SaveAsync(true, canceled.Token));
        Assert.False(File.Exists(first.Path));
        Assert.False(File.Exists(first.Path + ".lock"));
        Assert.True((await preferences.SaveAsync(true, default)).Succeeded);
        await using var owner = new FileStream(first.Path + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var separate = new HelperAccessPreferenceService(second.Platform);
        Assert.True((await separate.SaveAsync(false, default).WaitAsync(TimeSpan.FromSeconds(5))).Succeeded);
        Assert.Equal(HelperAccessPermission.Paused, await separate.ReadAsync(default));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-helper-preference-").FullName;
        public Fixture() => Platform = new LocalDevelopmentPlatformServices(root);
        public LocalDevelopmentPlatformServices Platform { get; }
        public string Path => System.IO.Path.Combine(Platform.Paths.ConfigDirectory, HelperAccessPreferenceService.FileName);
        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
