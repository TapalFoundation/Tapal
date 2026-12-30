// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Tapal.Ai;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Xunit;

namespace Tapal.UnitTests;

public sealed class Wave47FreshLocalAiAndEmlGateTests
{
    // Requirement L3930: fail-closed fresh local-execution evidence & route-conflict gating
    // before every TapalUnifiedAiClient, TapalUnifiedAiTextTransformClient, and TapalCommunicationsAiService call.
    [Fact]
    public async Task Fresh_local_ai_entry_refuses_unknown_expired_conflicted_remote_hybrid_and_route_conflicts_with_zero_provider_calls_L3930()
    {
        var now = new DateTimeOffset(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
        var timeProvider = new MutableTimeProvider(now);
        var evidenceSource = new ControllableLocalExecutionEvidenceSource(
            currentPolicyGeneration: 10,
            expectedProviderInstanceId: "ava-core-inst-1",
            evidence: new TapalLocalExecutionEvidence(
                Location: TapalExecutionLocationKind.LocalOnly,
                ObservedAtUtc: now,
                ExpiresAtUtc: now.AddMinutes(5),
                PolicyGeneration: 10,
                ProviderInstanceId: "ava-core-inst-1"));

        var countingClient = new CountingUnifiedAiClient();
        var registration = new UnifiedAiGovernanceRegistration(
            client: countingClient,
            credentialProvider: NullFailClosedCloudCredentialProvider.Instance,
            cachePathResolver: AvaLocalModelCachePathResolver.Instance,
            options: new UnifiedAiServiceOptions());

        var policy = new FixedAnalysisPolicy(new AiAnalysisOptions(
            IsEnabled: true,
            UseLocalEmbeddings: true,
            AllowCloudConnectors: false));

        using var tapalClient = new TapalUnifiedAiClient(
            policy,
            registration,
            localExecutionEvidenceSource: evidenceSource,
            timeProvider: timeProvider);
        var transformClient = new TapalUnifiedAiTextTransformClient(
            tapalClient,
            policy,
            localExecutionEvidenceSource: evidenceSource,
            timeProvider: timeProvider);
        var commsService = new TapalCommunicationsAiService(
            tapalClient,
            gatewayClient: null,
            analysisPolicy: policy,
            textTransformClient: null,
            localExecutionEvidenceSource: evidenceSource,
            timeProvider: timeProvider);

        var chatRequest = new AiChatRequest(
            Messages: [new AiChatMessage(AiChatRole.User, "Summarize thread cleanly.")],
            Routing: AiRoutingPolicy.OfflineOnlyDefault);
        var embedRequest = new AiEmbeddingRequest(
            Inputs: ["Local inbox semantic vector."],
            Routing: AiRoutingPolicy.OfflineOnlyDefault);
        var transformRequest = new AiTextTransformRequest(
            Kind: AiTextTransformKind.Summarize,
            InputText: "Project schedule update from operations.",
            Routing: AiRoutingPolicy.OfflineOnlyDefault);
        var sampleMessages = new[]
        {
            new MailMessageSummary(
                Id: "msg-w47-1",
                AccountId: "acct-w47",
                FolderId: "acct-w47-inbox",
                From: "ops@example.test",
                To: ["reader@example.test"],
                Cc: [],
                Subject: "Release gate status",
                BodyPreview: "All targeted checks queued.",
                Date: now,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: "thread-w47-1",
                ProviderMessageId: "pid-w47-1")
        };

        // 1. Fresh valid local-only evidence permits execution and reports LocalAvaCore.
        Assert.True((await tapalClient.CompleteChatAsync(chatRequest)).Succeeded);
        Assert.True((await tapalClient.CreateEmbeddingsAsync(embedRequest)).Succeeded);
        Assert.True((await transformClient.TransformTextAsync(transformRequest)).Succeeded);
        Assert.True((await commsService.SummarizeEmailThreadAsync(sampleMessages, AiRoutingPolicy.OfflineOnlyDefault)).Succeeded);
        Assert.True((await commsService.TransformTextStatelessAsync(transformRequest)).Succeeded);
        Assert.Equal(4, countingClient.ChatCalls);
        Assert.Equal(1, countingClient.EmbeddingCalls);

        // 2. Non-local, unknown, conflicted, stale-generation, mismatched-instance, and expired evidence
        //    must fail closed before touching any provider execution method.
        var refusalCases = new (string ExpectedErrorCode, Action Configure)[]
        {
            ("tapal_local_execution_unknown", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.Unknown
            }),
            ("tapal_local_execution_remote_refused", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.Remote
            }),
            ("tapal_local_execution_hybrid_refused", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.Hybrid
            }),
            ("tapal_local_execution_conflicted", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.LocalOnly,
                IsConflicted = true
            }),
            ("tapal_local_policy_generation_stale", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.LocalOnly,
                IsConflicted = false,
                PolicyGeneration = 9
            }),
            ("tapal_local_provider_instance_mismatch", () => evidenceSource.Evidence = evidenceSource.Evidence with
            {
                Location = TapalExecutionLocationKind.LocalOnly,
                IsConflicted = false,
                PolicyGeneration = 10,
                ProviderInstanceId = "wrong-instance"
            }),
            ("tapal_local_execution_expired", () =>
            {
                evidenceSource.Evidence = evidenceSource.Evidence with
                {
                    Location = TapalExecutionLocationKind.LocalOnly,
                    IsConflicted = false,
                    PolicyGeneration = 10,
                    ProviderInstanceId = "ava-core-inst-1"
                };
                timeProvider.Advance(TimeSpan.FromMinutes(10));
            })
        };

        foreach (var (expectedErrorCode, configure) in refusalCases)
        {
            configure();
            var chatBefore = countingClient.ChatCalls;
            var embedBefore = countingClient.EmbeddingCalls;
            var safetyBefore = countingClient.SafetyCalls;

            var completeResult = await tapalClient.CompleteChatAsync(chatRequest);
            Assert.False(completeResult.Succeeded);
            Assert.Equal(expectedErrorCode, completeResult.ErrorCode);

            var streamChunks = new List<AiChatStreamChunk>();
            await foreach (var chunk in tapalClient.StreamChatAsync(chatRequest))
            {
                streamChunks.Add(chunk);
            }
            var errorChunk = Assert.Single(streamChunks);
            Assert.Equal(AiChatStreamDeltaKind.Error, errorChunk.Kind);
            Assert.Equal(expectedErrorCode, errorChunk.ErrorCode);

            var embedResult = await tapalClient.CreateEmbeddingsAsync(embedRequest);
            Assert.False(embedResult.Succeeded);
            Assert.Equal(expectedErrorCode, embedResult.ErrorCode);

            var transformResult = await transformClient.TransformTextAsync(transformRequest);
            Assert.False(transformResult.Succeeded);
            Assert.Equal(expectedErrorCode, transformResult.ErrorCode);

            var summaryResult = await commsService.SummarizeEmailThreadAsync(sampleMessages, AiRoutingPolicy.OfflineOnlyDefault);
            Assert.False(summaryResult.Succeeded);
            Assert.Equal(expectedErrorCode, summaryResult.ErrorCode);

            var commsTransformResult = await commsService.TransformTextStatelessAsync(transformRequest);
            Assert.False(commsTransformResult.Succeeded);
            Assert.Equal(expectedErrorCode, commsTransformResult.ErrorCode);

            Assert.Equal(chatBefore, countingClient.ChatCalls);
            Assert.Equal(embedBefore, countingClient.EmbeddingCalls);
            Assert.Equal(safetyBefore, countingClient.SafetyCalls);
        }

        // Restore fresh clock & valid evidence for route-conflict and non-local backend tests.
        timeProvider.SetUtcNow(now);
        evidenceSource.Evidence = new TapalLocalExecutionEvidence(
            Location: TapalExecutionLocationKind.LocalOnly,
            ObservedAtUtc: now,
            ExpiresAtUtc: now.AddMinutes(5),
            PolicyGeneration: 10,
            ProviderInstanceId: "ava-core-inst-1");

        // 3. OfflineOnly + ExplicitProviderId("cloud:openai") conflicts fail closed across all entrypoints with 0 provider calls.
        var conflictingRoute = new AiRoutingPolicy(
            AiExecutionRoutingMode.OfflineOnly,
            ExplicitProviderId: "cloud:openai",
            AllowCloudEgress: false);
        var chatBeforeConflict = countingClient.ChatCalls;
        var embedBeforeConflict = countingClient.EmbeddingCalls;
        var safetyBeforeConflict = countingClient.SafetyCalls;

        Assert.Equal("tapal_local_only_route_conflict",
            (await tapalClient.CompleteChatAsync(chatRequest with { Routing = conflictingRoute })).ErrorCode);
        Assert.Equal("tapal_local_only_route_conflict",
            (await tapalClient.CreateEmbeddingsAsync(embedRequest with { Routing = conflictingRoute })).ErrorCode);
        Assert.Equal("tapal_local_only_route_conflict",
            (await transformClient.TransformTextAsync(transformRequest with { Routing = conflictingRoute })).ErrorCode);
        Assert.Equal("tapal_local_only_route_conflict",
            (await commsService.SummarizeEmailThreadAsync(sampleMessages, conflictingRoute)).ErrorCode);
        Assert.Equal("tapal_local_only_route_conflict",
            (await commsService.TransformTextStatelessAsync(transformRequest with { Routing = conflictingRoute })).ErrorCode);

        // OfflineOnly + AllowCloudEgress: true fails validation immediately with zero provider calls.
        Assert.Throws<ArgumentException>(() =>
            new AiRoutingPolicy(AiExecutionRoutingMode.OfflineOnly, AllowCloudEgress: true).Validate());

        Assert.Equal(chatBeforeConflict, countingClient.ChatCalls);
        Assert.Equal(embedBeforeConflict, countingClient.EmbeddingCalls);
        Assert.Equal(safetyBeforeConflict, countingClient.SafetyCalls);

        // 4. Even if an underlying client attempts to return CloudProvider under OfflineOnly, the boundary refuses it.
        countingClient.NextBackend = AiBackendKind.CloudProvider;
        Assert.Equal("tapal_local_only_backend_violation",
            (await tapalClient.CompleteChatAsync(chatRequest)).ErrorCode);
        Assert.Equal("tapal_local_only_backend_violation",
            (await tapalClient.CreateEmbeddingsAsync(embedRequest)).ErrorCode);
        Assert.Equal("tapal_local_only_backend_violation",
            (await transformClient.TransformTextAsync(transformRequest)).ErrorCode);
    }

    // Requirement L2051: OwnerOnlyFileWriter.WriteAtomicGuardedAsync serializes canPublish -> File.Move
    // under the caller's publication gate and leaves zero destination or temporary files on hold/conflict.
    [Fact]
    public async Task OwnerOnlyFileWriter_serializes_canPublish_and_FileMove_under_shared_gate_without_partial_files_L2051()
    {
        var scratchDir = Path.Combine(
            AppContext.BaseDirectory,
            ".w47-scratch",
            $"tapal-w47-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                scratchDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        try
        {
            var gate = new object();
            var expectedBytes = "Subject: Guarded atomic write\r\n\r\nExact payload.\r\n"u8.ToArray();
            var validPath = Path.Combine(scratchDir, "published.eml");
            var beforeEnteredGate = false;
            var afterEnteredGate = false;
            var destinationExistedInBeforeMove = true;
            var destinationExistedInAfterMove = false;

            var published = await OwnerOnlyFileWriter.WriteAtomicGuardedAsync(
                validPath,
                async (stream, token) => await stream.WriteAsync(expectedBytes, token),
                CancellationToken.None,
                gate,
                canPublish: () => Monitor.IsEntered(gate),
                beforeMove: () =>
                {
                    beforeEnteredGate = Monitor.IsEntered(gate);
                    destinationExistedInBeforeMove = File.Exists(validPath);
                },
                afterMove: () =>
                {
                    afterEnteredGate = Monitor.IsEntered(gate);
                    destinationExistedInAfterMove = File.Exists(validPath);
                },
                overwrite: false);

            Assert.True(published);
            Assert.True(beforeEnteredGate);
            Assert.True(afterEnteredGate);
            Assert.False(destinationExistedInBeforeMove);
            Assert.True(destinationExistedInAfterMove);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(validPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(validPath));
            }
            Assert.Empty(Directory.GetFiles(scratchDir, "*.tmp", SearchOption.AllDirectories));

            // Toggling canPublish to false mid-stream prevents commit and leaves zero partial or temp files.
            var heldPath = Path.Combine(scratchDir, "held-mid-stream.eml");
            var allowPublish = true;
            var beforeCalledOnHold = false;
            var afterCalledOnHold = false;

            var heldResult = await OwnerOnlyFileWriter.WriteAtomicGuardedAsync(
                heldPath,
                async (stream, token) =>
                {
                    await stream.WriteAsync(expectedBytes, token);
                    allowPublish = false;
                },
                CancellationToken.None,
                gate,
                canPublish: () => allowPublish,
                beforeMove: () => beforeCalledOnHold = true,
                afterMove: () => afterCalledOnHold = true,
                overwrite: false);

            Assert.False(heldResult);
            Assert.False(beforeCalledOnHold);
            Assert.False(afterCalledOnHold);
            Assert.False(File.Exists(heldPath));
            Assert.Empty(Directory.GetFiles(scratchDir, "*.tmp", SearchOption.AllDirectories));

            // No-overwrite refusal preserves the existing file cleanly with zero leftover temporary files.
            var replacementBytes = "replacement-should-never-land"u8.ToArray();
            await Assert.ThrowsAsync<IOException>(() => OwnerOnlyFileWriter.WriteAtomicGuardedAsync(
                validPath,
                async (stream, token) => await stream.WriteAsync(replacementBytes, token),
                CancellationToken.None,
                gate,
                canPublish: () => true,
                overwrite: false));

            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(validPath));
            Assert.Empty(Directory.GetFiles(scratchDir, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            TryDelete(scratchDir);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class FixedAnalysisPolicy(AiAnalysisOptions effective) : IAiAnalysisPolicy
    {
        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new AiAnalysisOptions(
                IsEnabled: requested.IsEnabled && effective.IsEnabled,
                UseLocalEmbeddings: requested.IsEnabled && effective.IsEnabled && requested.UseLocalEmbeddings && effective.UseLocalEmbeddings,
                AllowCloudConnectors: requested.IsEnabled && effective.IsEnabled && requested.AllowCloudConnectors && effective.AllowCloudConnectors,
                Limit: requested.Limit));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

        public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
    }

    private sealed class ControllableLocalExecutionEvidenceSource(
        long currentPolicyGeneration,
        string? expectedProviderInstanceId,
        TapalLocalExecutionEvidence evidence) : ITapalLocalExecutionEvidenceSource
    {
        public long CurrentPolicyGeneration { get; set; } = currentPolicyGeneration;

        public string? ExpectedProviderInstanceId { get; set; } = expectedProviderInstanceId;

        public TapalLocalExecutionEvidence Evidence { get; set; } = evidence;

        public ValueTask<TapalLocalExecutionEvidence> CaptureAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Evidence);
        }
    }

    private sealed class CountingUnifiedAiClient : IUnifiedAiClient
    {
        public int ChatCalls { get; private set; }
        public int EmbeddingCalls { get; private set; }
        public int SafetyCalls { get; private set; }
        public AiBackendKind NextBackend { get; set; } = AiBackendKind.LocalAvaCore;

        public Task<AiSafetyDecision> EvaluateAsync(AiSafetyCheckRequest request, CancellationToken ct = default)
        {
            SafetyCalls++;
            return TapalSystem1SafetyGuard.Instance.EvaluateAsync(request, ct);
        }

        public Task<AiRuntimeAvailabilitySnapshot> GetAvailabilityAsync(CancellationToken ct = default) =>
            Task.FromResult(new AiRuntimeAvailabilitySnapshot(
                HardwareTier: AiHardwareTier.DesktopUnifiedMemory,
                AvailableMemoryMegabytes: 4096,
                IsLocalAvaCoreReady: true,
                IsCloudConfigured: false,
                LocalModels: ImmutableArray<AiLocalModelDescriptor>.Empty,
                ObservedAtUtc: DateTimeOffset.UtcNow));

        public async IAsyncEnumerable<AiChatStreamChunk> StreamChatAsync(
            AiChatRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ChatCalls++;
            await Task.Yield();
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.TextDelta,
                TextDelta: "Verified local output.",
                ExecutedBackend: NextBackend,
                ModelProvenance: new ProviderModelProvenance("ava-local-test", "1", null));
            yield return new AiChatStreamChunk(
                Sequence: 2,
                Kind: AiChatStreamDeltaKind.Completed,
                ExecutedBackend: NextBackend,
                ModelProvenance: new ProviderModelProvenance("ava-local-test", "1", null));
        }

        public Task<AiChatCompletionResult> CompleteChatAsync(AiChatRequest request, CancellationToken ct = default)
        {
            ChatCalls++;
            return Task.FromResult(new AiChatCompletionResult(
                Succeeded: true,
                Content: "Verified local output.",
                ToolCalls: ImmutableArray<AiToolCall>.Empty,
                StructuredOutputJson: null,
                Usage: new AiTokenUsage(8, 4, 12),
                ExecutedBackend: NextBackend,
                ModelProvenance: new ProviderModelProvenance("ava-local-test", "1", null)));
        }

        public Task<AiEmbeddingResponse> CreateEmbeddingsAsync(AiEmbeddingRequest request, CancellationToken ct = default)
        {
            EmbeddingCalls++;
            return Task.FromResult(new AiEmbeddingResponse(
                Succeeded: true,
                Vectors: [new AiEmbeddingVector(0, [0.25f, 0.75f])],
                Dimensions: 2,
                ExecutedBackend: NextBackend,
                ModelProvenance: new ProviderModelProvenance("ava-embed-test", "1", null)));
        }
    }
}
