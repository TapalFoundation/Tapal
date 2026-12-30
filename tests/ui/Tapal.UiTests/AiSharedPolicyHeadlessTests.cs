using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Tapal.Ai;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Mcp;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class AiSharedPolicyHeadlessTests
{
    private static readonly AiAnalysisOptions OptedIn = new(true, true, true, 3);
    private const string Marker = "ASSISTANT-POLICY-SYNTHETIC-SOURCE";

    [Theory]
    [InlineData("overview")]
    [InlineData("thread")]
    [InlineData("workflow")]
    [InlineData("semantic")]
    public async Task Shared_policy_denial_precedes_every_analysis_dependency(string operation)
    {
        var dependencies = new AnalysisDependencies();
        var policy = new RecordingPolicy(OptedIn with { IsEnabled = false });
        var service = dependencies.Service(policy);

        await AssertDisabledAsync(service, operation, OptedIn);

        Assert.Equal(1, policy.Calls);
        Assert.Equal(OptedIn, policy.LastRequested);
        dependencies.AssertNoAnalysis();
    }

    [Theory]
    [InlineData("overview")]
    [InlineData("thread")]
    [InlineData("workflow")]
    [InlineData("semantic")]
    public async Task A_permissive_policy_cannot_widen_an_explicit_caller_denial(string operation)
    {
        var dependencies = new AnalysisDependencies();
        // Deliberately returns true regardless of its input: this proves the
        // service intersects permissions rather than trusting a widening policy.
        var policy = new RecordingPolicy(OptedIn);
        await AssertDisabledAsync(dependencies.Service(policy), operation, OptedIn with { IsEnabled = false });
        dependencies.AssertNoAnalysis();
    }

    [Theory]
    [InlineData("overview", false, false)]
    [InlineData("overview", false, true)]
    [InlineData("overview", true, false)]
    [InlineData("overview", true, true)]
    [InlineData("semantic", false, false)]
    [InlineData("semantic", false, true)]
    [InlineData("semantic", true, false)]
    [InlineData("semantic", true, true)]
    public async Task Service_embedding_work_requires_both_request_and_policy_opt_in(
        string operation, bool requestedEmbeddings, bool permittedEmbeddings)
    {
        var dependencies = new AnalysisDependencies();
        var policy = new RecordingPolicy(OptedIn with { UseLocalEmbeddings = permittedEmbeddings });
        var service = dependencies.Service(policy);
        var request = OptedIn with { UseLocalEmbeddings = requestedEmbeddings };
        bool expected = requestedEmbeddings && permittedEmbeddings;
        if (operation == "overview")
        {
            var result = await service.GetOverviewAsync(request, default);
            Assert.True(result.Options.IsEnabled);
            Assert.Equal(expected, result.Options.UseLocalEmbeddings);
            Assert.Equal(expected, result.EmbeddingIndex.IsEnabled);
            Assert.Equal(1, result.Digest.MessageCount);
            Assert.Equal(2, dependencies.Query.Calls);
            Assert.Equal(1, dependencies.TextCalls);
            Assert.Equal(expected ? 1 : 0, dependencies.EmbeddingCalls);
        }
        else
        {
            var result = await service.SearchSemanticAsync(new(Marker), request, default);
            Assert.True(result.IsEnabled); // Assistant remains on; embeddings can be off.
            Assert.Equal(expected ? 1 : 0, dependencies.Query.Calls);
            Assert.Equal(expected ? 2 : 0, dependencies.EmbeddingCalls);
            Assert.Equal(0, dependencies.TextCalls);
            Assert.Equal(expected ? 1 : 0, result.Hits.Count);
        }
        Assert.Equal(1, policy.Calls);
        Assert.Equal(request, policy.LastRequested);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_semantic_query_still_reports_effective_shared_policy_denial(string query)
    {
        var dependencies = new AnalysisDependencies();
        var policy = new RecordingPolicy(OptedIn with { IsEnabled = false });
        var result = await dependencies.Service(policy).SearchSemanticAsync(new(query), OptedIn, default);
        Assert.False(result.IsEnabled);
        Assert.Empty(result.Hits);
        Assert.Contains("Enable local Assistant suggestions", result.IndexStatus, StringComparison.Ordinal);
        Assert.Equal(1, policy.Calls);
        dependencies.AssertNoAnalysis();
    }

    [Fact]
    public async Task Production_headless_service_reads_saved_off_without_creating_a_viewmodel_or_mail_database()
    {
        using var fixture = new HeadlessFixture();
        // Persist before composition. No VM restore/startup runs in this test.
        await fixture.ExternalPrivacy.SaveAsync(State(false, true), default);
        using var services = AppCompositionRoot.Build(rootDirectory: fixture.Root, platformServices: fixture.Platform);
        var policy = services.GetRequiredService<IAiAnalysisPolicy>();
        Assert.Same(services.GetRequiredService<OnboardingStateStore>(), policy);
        var service = services.GetRequiredService<IAiMailboxIntelligenceService>();
        Assert.IsType<AiMailboxIntelligenceService>(service);
        foreach (string operation in new[] { "overview", "thread", "workflow", "semantic" })
            await AssertDisabledAsync(service, operation, OptedIn);
        Assert.False(File.Exists(Path.Combine(fixture.Platform.Paths.DataDirectory, "tapal.db")));
        Assert.Equal(0, fixture.Sentinel.ViewModelPreferenceReads);
    }

    [Theory]
    [InlineData("ai_overview")]
    [InlineData("ai_summarize_thread")]
    [InlineData("ai_workflow")]
    public async Task Production_mcp_ai_tools_cannot_override_saved_off_and_observe_subsequent_saved_enable(string tool)
    {
        using var fixture = new HeadlessFixture();
        await fixture.ExternalPrivacy.SaveAsync(State(false, true), default);
        using var services = AppCompositionRoot.Build(rootDirectory: fixture.Root, platformServices: fixture.Platform);
        var store = services.GetRequiredService<ILocalMailStore>();
        await store.UpsertAccountAsync(new("account", "Synthetic", "reader@example.invalid", MailProviderKind.ImapSmtp, true), default);
        await store.UpsertFoldersAsync([new("inbox", "account", "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)], default);
        await store.UpsertMessageSummariesAsync([Message()], default);
        // Helpers Pause is a separate gate. Explicitly allow only this owned
        // synthetic fixture so a denied helper cannot produce a vacuous pass.
        var helperSave = await services.GetRequiredService<HelperAccessPreferenceService>().SaveAsync(true, default);
        Assert.True(helperSave.Succeeded);
        var executor = services.GetRequiredService<IMcpToolExecutor>();
        var client = new AgentClient("policy-test", "Synthetic policy test", "sha256:test",
            McpClientPolicies.Create(McpClientPolicyPreset.ReadOnly, "policy-test", "Synthetic policy test"),
            DateTimeOffset.UtcNow, null);
        var call = Call(tool, new { isEnabled = true, useLocalEmbeddings = true,
            workflow = "summarize_inbox", threadId = "thread", limit = 3 });

        var denied = await executor.ExecuteAsync(client, call, default);
        Assert.False(denied.IsError);
        var off = JsonSerializer.SerializeToElement(denied.StructuredContent);
        Assert.DoesNotContain(Marker, off.GetRawText(), StringComparison.Ordinal);
        if (tool == "ai_overview")
        {
            Assert.False(off.GetProperty("enabled").GetBoolean());
            Assert.False(off.GetProperty("connector").GetProperty("isEnabled").GetBoolean());
            Assert.Equal(0, off.GetProperty("digest").GetProperty("messageCount").GetInt32());
            Assert.Equal(0, off.GetProperty("priorityInbox").GetArrayLength());
            Assert.Equal("Assistant disabled", denied.Message);
        }
        else if (tool == "ai_workflow")
        {
            var result = off.GetProperty("result");
            Assert.False(result.GetProperty("isEnabled").GetBoolean());
            Assert.Equal(0, result.GetProperty("sourceMessageIds").GetArrayLength());
            Assert.Equal(0, result.GetProperty("suggestions").GetArrayLength());
            Assert.Equal("Assistant disabled", denied.Message);
        }
        else
        {
            Assert.Equal(JsonValueKind.Null, off.GetProperty("summary").ValueKind);
        }

        // The very same service graph must re-read the file. A new instance
        // writes enable, without touching a VM or recreating the AI singleton.
        await fixture.ExternalPrivacy.SaveAsync(State(true, true), default);
        var enabled = await executor.ExecuteAsync(client, call, default);
        Assert.False(enabled.IsError);
        var on = JsonSerializer.SerializeToElement(enabled.StructuredContent);
        Assert.Contains(Marker, on.GetRawText(), StringComparison.Ordinal);
        if (tool == "ai_overview") Assert.True(on.GetProperty("enabled").GetBoolean());
        if (tool == "ai_workflow") Assert.True(on.GetProperty("result").GetProperty("isEnabled").GetBoolean());
        Assert.Empty(await store.ListQueuedOperationsAsync(10, default));
        Assert.Equal(0, fixture.Sentinel.ViewModelPreferenceReads);
    }

    private static async Task AssertDisabledAsync(IAiMailboxIntelligenceService service, string operation, AiAnalysisOptions options)
    {
        switch (operation)
        {
            case "overview":
                var overview = await service.GetOverviewAsync(options, default);
                Assert.False(overview.Options.IsEnabled);
                Assert.False(overview.Connector.IsEnabled);
                Assert.False(overview.EmbeddingIndex.IsEnabled);
                Assert.Equal(0, overview.Digest.MessageCount);
                Assert.Null(overview.FeaturedThread);
                Assert.Empty(overview.PriorityInbox);
                break;
            case "thread":
                Assert.Null(await service.SummarizeThreadAsync("thread", options, default));
                break;
            case "workflow":
                var workflow = await service.RunWorkflowAsync(new(AiWorkflowKind.SummarizeInbox), options, default);
                Assert.False(workflow.IsEnabled);
                Assert.Equal(0, workflow.ConfidencePercent);
                Assert.Empty(workflow.Suggestions);
                Assert.Empty(workflow.SourceMessageIds);
                Assert.Empty(workflow.SourceMessages);
                break;
            case "semantic":
                var semantic = await service.SearchSemanticAsync(new(Marker), options, default);
                Assert.False(semantic.IsEnabled);
                Assert.Empty(semantic.Hits);
                break;
            default: throw new ArgumentException(operation);
        }
    }

    private static MailMessageSummary Message() => new("message", "account", "inbox", "sender@example.invalid",
        ["reader@example.invalid"], [], Marker, "Please reply to " + Marker, DateTimeOffset.UtcNow, false, true, false, "thread");
    private static PersistedOnboardingState State(bool enabled, bool embeddings) => new(2, "completed", ["privacy"], [],
        DateTimeOffset.UtcNow, new(true, true, enabled, embeddings, false));
    private static McpToolCall Call(string name, object arguments) => new(name,
        JsonSerializer.SerializeToElement(arguments).EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal));

    private sealed class RecordingPolicy(AiAnalysisOptions permitted) : IAiAnalysisPolicy
    {
        public int Calls { get; private set; }
        public AiAnalysisOptions? LastRequested { get; private set; }
        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken ct)
        {
            Calls++;
            LastRequested = requested;
            return Task.FromResult(permitted);
        }
    }

    private sealed class AnalysisDependencies : IAiTextConnector, ILocalAiEmbeddingGenerator
    {
        private readonly IMailQueryService queries = DispatchProxy.Create<IMailQueryService, QueryProxy>();
        public QueryProxy Query => (QueryProxy)(object)queries;
        public int TextCalls { get; private set; }
        public int EmbeddingCalls { get; private set; }
        public AiConnectorDescriptor Descriptor { get; } = new(AiConnectorKind.LocalRules, "Synthetic", false, true);
        public int Dimensions => 2;
        public AiMailboxIntelligenceService Service(IAiAnalysisPolicy policy) => new(queries, this, this, analysisPolicy: policy);
        public Task<AiTextGenerationResult> GenerateAsync(AiTextGenerationRequest request, CancellationToken ct)
        {
            TextCalls++;
            return Task.FromResult(new AiTextGenerationResult(Marker, [Marker]));
        }
        public Task<IReadOnlyList<float>> GenerateAsync(string text, CancellationToken ct)
        {
            EmbeddingCalls++;
            return Task.FromResult<IReadOnlyList<float>>([1, 0]);
        }
        public void AssertNoAnalysis()
        {
            Assert.Equal(0, Query.Calls);
            Assert.Equal(0, TextCalls);
            Assert.Equal(0, EmbeddingCalls);
        }
    }

    public class QueryProxy : DispatchProxy
    {
        public int Calls { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls++;
            if (method!.Name == nameof(IMailQueryService.SearchAsync))
                return Task.FromResult(new PageResult<MailMessageSummary>([Message()], 0, 3, 1, false));
            throw new InvalidOperationException("Unexpected synthetic mail dependency: " + method.Name);
        }
    }

    public class HeadlessPlatformProxy : DispatchProxy
    {
        public IPlatformServices Target { get; set; } = null!;
        public int ViewModelPreferenceReads { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            // The real MainWindowViewModel constructor reads this at line678.
            // If production AI composition starts resolving the VM, fail here.
            if (method!.Name is "get_PrefersReducedMotion" or "get_PrefersDarkTheme")
            {
                ViewModelPreferenceReads++;
                throw new InvalidOperationException("Headless AI must not construct the window viewmodel.");
            }
            try { return method.Invoke(Target, args); }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }

    private sealed class HeadlessFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("tapal-headless-ai-policy-").FullName;
        public IPlatformServices Platform { get; }
        public HeadlessPlatformProxy Sentinel => (HeadlessPlatformProxy)(object)Platform;
        public OnboardingStateStore ExternalPrivacy { get; }
        public HeadlessFixture()
        {
            Platform = DispatchProxy.Create<IPlatformServices, HeadlessPlatformProxy>();
            Sentinel.Target = new LocalDevelopmentPlatformServices(Root);
            ExternalPrivacy = new OnboardingStateStore(Platform);
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
