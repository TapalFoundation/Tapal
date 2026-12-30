using System.Reflection;
using System.Text.Json;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class OnboardingAiAnalysisPolicyTests
{
    private static readonly AiAnalysisOptions Requested = new(true, true, true, 17);

    [Fact]
    public async Task Missing_legacy_defaults_are_explicit_and_create_no_preference_file()
    {
        using var fixture = new Fixture();
        var result = await fixture.Store.ApplyAsync(Requested, default);
        Assert.True(result.IsEnabled);
        Assert.False(result.UseLocalEmbeddings);
        Assert.False(result.AllowCloudConnectors);
        Assert.Equal(17, result.Limit);
        Assert.False(File.Exists(fixture.Path));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Structurally_valid_legacy_record_without_privacy_uses_documented_defaults(int schema)
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true) with { SchemaVersion = schema, PrivacyChoices = null }, default);
        var result = await fixture.Store.ApplyAsync(Requested, default);
        Assert.True(result.IsEnabled);
        Assert.False(result.UseLocalEmbeddings);
        Assert.False(result.AllowCloudConnectors);
    }

    [Fact]
    public async Task Fresh_and_existing_instances_observe_persisted_off_without_a_viewmodel()
    {
        using var fixture = new Fixture();
        var existing = new OnboardingStateStore(fixture.Platform);
        await fixture.Store.SaveAsync(State(true, true), default);
        Assert.True((await existing.ApplyAsync(Requested, default)).IsEnabled);
        await fixture.Store.SaveAsync(State(false, true) with { State = "active" }, default);
        foreach (var store in new[] { existing, new OnboardingStateStore(fixture.Platform) })
        {
            var result = await store.ApplyAsync(Requested, default);
            Assert.False(result.IsEnabled);
            Assert.False(result.UseLocalEmbeddings);
            Assert.False(result.AllowCloudConnectors);
        }
    }

    [Theory]
    [InlineData(false, true, true, true, false, false)]
    [InlineData(true, true, false, true, false, false)]
    [InlineData(true, false, true, true, true, false)]
    [InlineData(true, true, true, false, true, false)]
    [InlineData(true, true, true, true, true, true)]
    public async Task Request_and_persisted_choices_intersect_without_enabling_cloud(
        bool persistedEnabled, bool persistedEmbeddings, bool requestEnabled, bool requestEmbeddings,
        bool expectedEnabled, bool expectedEmbeddings)
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(persistedEnabled, persistedEmbeddings), default);
        var result = await fixture.Store.ApplyAsync(new(requestEnabled, requestEmbeddings, true), default);
        Assert.Equal(expectedEnabled, result.IsEnabled);
        Assert.Equal(expectedEmbeddings, result.UseLocalEmbeddings);
        Assert.False(result.AllowCloudConnectors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":2}")]
    [InlineData("{\"schemaVersion\":\"2\"}")]
    public async Task Malformed_state_denies_without_repairing_or_overwriting(string text)
    {
        using var fixture = new Fixture();
        await File.WriteAllTextAsync(fixture.Path, text);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
        Assert.Equal(text, await File.ReadAllTextAsync(fixture.Path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Unsupported_schema_denies(int schema)
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true) with { SchemaVersion = schema }, default);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
    }

    [Theory]
    [InlineData("duplicate-root")]
    [InlineData("duplicate-privacy")]
    [InlineData("missing-boolean")]
    [InlineData("wrong-boolean")]
    public async Task Ambiguous_or_incomplete_privacy_denies(string scenario)
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true), default);
        string text = await File.ReadAllTextAsync(fixture.Path);
        text = scenario switch
        {
            "duplicate-root" => text.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 2, \"SchemaVersion\": 2"),
            "duplicate-privacy" => text.Replace("\"enableLocalAiAnalysis\": true", "\"enableLocalAiAnalysis\": true, \"EnableLocalAiAnalysis\": false"),
            "missing-boolean" => text.Replace("\"enableLocalAiAnalysis\": true,", ""),
            _ => text.Replace("\"enableLocalAiAnalysis\": true", "\"enableLocalAiAnalysis\": \"true\"")
        };
        await File.WriteAllTextAsync(fixture.Path, text);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
        Assert.Equal(text, await File.ReadAllTextAsync(fixture.Path));
    }

    [Fact]
    public async Task Unreadable_path_is_not_missing_defaults_and_cancellation_propagates()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Path);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Store.ApplyAsync(Requested, cancelled.Token));
    }

    [Fact]
    public async Task Disable_restricts_immediately_and_reenable_waits_for_matching_successful_save()
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true), default);
        long disabled = fixture.Store.BeginAiPrivacyChange(false, true);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
        long enabled = fixture.Store.BeginAiPrivacyChange(true, true);
        Assert.False((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.SaveAsync(State(false, true), disabled, default));
        await fixture.Store.SaveAsync(State(true, true), enabled, default);
        Assert.True((await fixture.Store.ApplyAsync(Requested, default)).IsEnabled);
    }

    [Fact]
    public async Task An_old_read_cannot_overwrite_a_live_restriction()
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true), default);
        string oldText = await File.ReadAllTextAsync(fixture.Path);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource<string>();
        var store = fixture.WithIo(async (_, _) => { entered.SetResult(); return await release.Task; });
        var admission = store.ApplyAsync(Requested, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.BeginAiPrivacyChange(false, false);
        release.SetResult(oldText);
        var result = await admission.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.IsEnabled);
        Assert.False(result.UseLocalEmbeddings);
    }

    [Fact]
    public async Task Superseded_save_never_releases_newer_restriction_or_becomes_current()
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true), default);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        int writes = 0;
        var store = fixture.WithIo(write: async (path, text, ct) =>
        {
            if (Interlocked.Increment(ref writes) == 1) { entered.SetResult(); await release.Task; }
            await WriteOwnedAsync(path, text, ct);
        });
        store.BeginAiPrivacyChange(false, false);
        long oldRevision = store.BeginAiPrivacyChange(true, true);
        var oldSave = store.SaveAsync(State(true, true), oldRevision, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        long current = store.BeginAiPrivacyChange(false, false);
        // The newer write waits for the old writer gate; a stale queued write must
        // then be refused before touching the disk, even after current save settles.
        var currentSave = store.SaveAsync(State(false, false), current, default);
        var staleQueued = store.SaveAsync(State(true, true), oldRevision, default);
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => oldSave.WaitAsync(TimeSpan.FromSeconds(5)));
        await currentSave.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => staleQueued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, writes);
        Assert.False((await store.ApplyAsync(Requested, default)).IsEnabled);
        Assert.False((await new OnboardingStateStore(fixture.Platform).ApplyAsync(Requested, default)).IsEnabled);
    }

    [Fact]
    public async Task Failed_publication_after_bytes_change_does_not_release_local_restriction()
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(false, false), default);
        var store = fixture.WithIo(write: async (path, text, ct) =>
        {
            await WriteOwnedAsync(path, text, ct);
            throw new IOException("Synthetic post-publication failure.");
        });
        store.BeginAiPrivacyChange(false, false);
        long revision = store.BeginAiPrivacyChange(true, true);
        await Assert.ThrowsAsync<IOException>(() => store.SaveAsync(State(true, true), revision, default));
        Assert.False((await store.ApplyAsync(Requested, default)).IsEnabled);
        // Honest boundary: another process can see published bytes despite the
        // failed call. This does not prove global rollback or power-loss recovery.
        Assert.True((await new OnboardingStateStore(fixture.Platform).ApplyAsync(Requested, default)).IsEnabled);
    }

    [Fact]
    public async Task Unversioned_or_mismatched_save_is_refused_once_tracking_starts()
    {
        using var fixture = new Fixture();
        await fixture.Store.SaveAsync(State(true, true), default);
        long revision = fixture.Store.BeginAiPrivacyChange(false, false);
        string before = await File.ReadAllTextAsync(fixture.Path);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.SaveAsync(State(true, true), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Store.SaveAsync(State(true, true), revision, default));
        Assert.Equal(before, await File.ReadAllTextAsync(fixture.Path));
        await fixture.Store.SaveAsync(State(false, false), revision, default);
        var read = await fixture.Store.ReadAsync(default);
        Assert.False(read!.PrivacyChoices!.EnableLocalAiAnalysis);
    }

    // Invoke the existing internal owner-only writer rather than approximating
    // atomic publication in gate/failure fixtures. No private fields are modified.
    private static Task WriteOwnedAsync(string path, string text, CancellationToken ct) =>
        (Task)typeof(Tapal.Data.Store.ILocalMailStore).Assembly
            .GetType("Tapal.App.Services.OwnerOnlyFileWriter", throwOnError: true)!
            .GetMethod("WriteAllTextAtomicAsync", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [path, text, ct])!;

    private static PersistedOnboardingState State(bool analysis, bool embeddings) =>
        new(2, "completed", ["privacy"], [], DateTimeOffset.UtcNow,
            new(true, true, analysis, embeddings, true));

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("tapal-ai-policy-").FullName;
        public Fixture()
        {
            Platform = new LocalDevelopmentPlatformServices(root);
            Directory.CreateDirectory(Platform.Paths.ConfigDirectory);
            Store = new OnboardingStateStore(Platform);
        }
        public LocalDevelopmentPlatformServices Platform { get; }
        public OnboardingStateStore Store { get; }
        public string Path => System.IO.Path.Combine(Platform.Paths.ConfigDirectory, "onboarding-state.json");
        public OnboardingStateStore WithIo(
            Func<string, CancellationToken, Task<string>>? read = null,
            Func<string, string, CancellationToken, Task>? write = null) =>
            // Invoke the intended internal I/O seam only; no production state or
            // fields are changed with reflection. No friend-assembly edit needed.
            (OnboardingStateStore)Activator.CreateInstance(typeof(OnboardingStateStore),
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                [Path, read ?? ((path, ct) => File.ReadAllTextAsync(path, ct)),
                    write ?? ((path, text, ct) => WriteOwnedAsync(path, text, ct))], null)!;
        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
