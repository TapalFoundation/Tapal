// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Innvt.Framework.Chat.Abstractions;
using Tapal.Ai;

namespace Tapal.UnitTests;

public sealed class Wave20FrameworkWave12CAdoptionTests
{
    [Fact]
    public async Task TapalUnifiedAiTextTransformClient_enforces_policy_opt_in_system1_guard_and_stateless_single_shot()
    {
        var fakeInner = new RecordingUnifiedAiClient();
        var mutablePolicy = new MutableAiAnalysisPolicy(new AiAnalysisOptions(IsEnabled: false, UseLocalEmbeddings: false, AllowCloudConnectors: false));
        var client = new TapalUnifiedAiTextTransformClient(fakeInner, mutablePolicy);

        // 1. Disabled by policy fails closed before calling inner IUnifiedAiClient.
        var disabled = await client.TransformTextAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Proofread,
                "Please proofread this short note.",
                AiRoutingPolicy.OfflineOnlyDefault));
        Assert.False(disabled.Succeeded);
        Assert.False(disabled.WasCancelled);
        Assert.Equal("tapal_ai_disabled_by_policy", disabled.ErrorCode);
        Assert.Equal(0, fakeInner.ChatCallCount);
        Assert.NotNull(disabled.Disclosure);
        Assert.True(disabled.Disclosure!.IsStatelessSingleShot);
        Assert.False(disabled.Disclosure.CloudEgressOccurred);

        // 2. Local opt-in enabled, cloud denied -> cloud transform fails closed before egress.
        mutablePolicy.Current = new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: false);
        var cloudDenied = await client.TransformTextAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Translate,
                "Good morning team.",
                AiRoutingPolicy.CloudFallbackDefault(allowCloudEgress: true),
                TargetLanguageTag: "fr"));
        Assert.False(cloudDenied.Succeeded);
        Assert.Equal("tapal_cloud_ai_denied_by_policy", cloudDenied.ErrorCode);
        Assert.Equal(0, fakeInner.ChatCallCount);

        // 3. System-1 phishing lure / mail credential fails closed even when local AI is enabled.
        var phishingBlocked = await client.TransformTextAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Rewrite,
                "URGENT: Verify your password immediately to keep your mailbox.",
                AiRoutingPolicy.OfflineOnlyDefault));
        Assert.False(phishingBlocked.Succeeded);
        Assert.Equal("tapal_phishing_lure_blocked", phishingBlocked.ErrorCode);
        Assert.Equal(0, fakeInner.ChatCallCount);

        // 4. Valid local translate executes statelessly with null SessionId and explicit disclosure.
        var ok = await client.TransformTextAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Translate,
                "Meeting moved to Thursday afternoon.",
                AiRoutingPolicy.OfflineOnlyDefault,
                TargetLanguageTag: "ta",
                ToneOrStyle: "clear"));
        Assert.True(ok.Succeeded);
        Assert.False(ok.WasCancelled);
        Assert.Equal(AiBackendKind.LocalAvaCore, ok.ExecutedBackend);
        Assert.NotNull(ok.Disclosure);
        Assert.True(ok.Disclosure!.IsStatelessSingleShot);
        Assert.False(ok.Disclosure.CloudEgressOccurred);
        Assert.Equal(1, fakeInner.ChatCallCount);
        Assert.Null(fakeInner.LastChatRequest?.SessionId);

        // 5. Communications service delegates stateless transform cleanly.
        var comms = new TapalCommunicationsAiService(fakeInner, analysisPolicy: mutablePolicy, textTransformClient: client);
        var commsResult = await comms.TransformTextStatelessAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Summarize,
                "Quarterly summary notes for offline review.",
                AiRoutingPolicy.OfflineOnlyDefault));
        Assert.True(commsResult.Succeeded);
        Assert.Equal(2, fakeInner.ChatCallCount);

        // 6. Cooperative cancellation reports WasCancelled = true without backend execution.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await client.TransformTextAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Proofread,
                "Draft text.",
                AiRoutingPolicy.OfflineOnlyDefault),
            cts.Token);
        Assert.False(cancelled.Succeeded);
        Assert.True(cancelled.WasCancelled);
        Assert.Equal("cancelled", cancelled.ErrorCode);
        Assert.Equal(2, fakeInner.ChatCallCount);
    }

    [Fact]
    public void Wave12C_sovereign_peerchat_and_window_region_contracts_enforce_fail_closed_boundaries()
    {
        // Sovereign policy
        var localOnlyDenied = SovereignModePolicyEvaluator.EvaluateOperation(
            SovereignHostingMode.LocalOnly,
            OperationOnlineRequirement.RequiresSelectedServer,
            isServerReachable: true);
        Assert.False(localOnlyDenied.IsAllowed);

        var session = new SovereignSessionBoundary(
            SovereignAuthorityDimension.AccountLogin,
            SovereignPermissionStatus.Granted,
            "epoch-a",
            "epoch-a");
        Assert.True(session.CanAuthorizeFreshEgress);
        Assert.False((session with { CurrentEpoch = "epoch-b" }).CanAuthorizeFreshEgress);

        var disclosure = new PrivacyDisclosureRecord(
            "tapal.cloud.transform",
            ExternalDependencyKind.ExternalProvider,
            DependencyExecutionLocation.ThirdPartyCloud,
            "epoch-a",
            "rev-1",
            Consented: true,
            HasCostOrQuotaImpact: true);
        Assert.False(SovereignModePolicyEvaluator.IsConsentCurrent(disclosure, SovereignHostingMode.LocalOnly, "epoch-a", "rev-1"));

        // PeerChat read-only reducer + outbox + SSE hint boundary
        var storeVer = new PeerChatStoreVersion("epoch-1", "tapal.chat", 1);
        var account = new PeerChatAccountReference("epoch-1", "tapal.chat", "acct-1", "inc-1");
        var conv = new PeerChatConversationReference(account, "room-1", "inc-r1");
        var state = PeerChatReadOnlyHistoryReducer.CreateInitial(storeVer, account);
        state = PeerChatReadOnlyHistoryReducer.BeginConversationsRead(state, new PeerChatHistoryPageRequest(0, 10));
        state = PeerChatReadOnlyHistoryReducer.ApplyConversationsPage(
            state,
            new PeerChatHistoryPage<PeerChatConversationSnapshot>(
                PeerChatSourceDisposition.Available,
                [
                    new PeerChatConversationSnapshot(
                        new PeerChatConversationVersion(conv, 1),
                        "!room:example.org",
                        "Ops",
                        PeerChatEncryptionState.Required,
                        PeerChatLocalHistoryCoverage.Limited,
                        DateTimeOffset.UtcNow,
                        null)
                ],
                0,
                10,
                1,
                HasMore: false),
            storeVer);
        Assert.Equal(PeerChatHistoryLoadPhase.ConversationsReady, state.Phase);

        var cursor = new PeerChatSyncCursorBoundary(account, PeerChatSyncLifecycleState.IncrementalSync, "sdk-c1", "mat-c1");
        var afterHint = PeerChatExtendedValidation.RecordSseHintOnly(cursor, DateTimeOffset.UtcNow);
        Assert.Equal("sdk-c1", afterHint.SdkStateCursor);
        Assert.Equal("mat-c1", afterHint.ProductMaterializationCursor);

        var closed = PeerChatReadOnlyHistoryReducer.Close(state);
        Assert.Equal(PeerChatHistoryLoadPhase.Closed, closed.Phase);
        Assert.Throws<InvalidOperationException>(() =>
            PeerChatReadOnlyHistoryReducer.BeginConversationsRead(closed, new PeerChatHistoryPageRequest(0, 5)));

        // WindowRegionSnapshot usable bounds
        var unknownRegion = new WindowRegionSnapshot(CapabilityKnowledgeKind.Unknown, 1280, 800, 1, ReadOnlySpan<WindowReservedRegion>.Empty);
        Assert.False(unknownRegion.TryComputePrimaryUsableBounds(out _, out _, out _, out _));

        var receivedRegion = new WindowRegionSnapshot(
            CapabilityKnowledgeKind.Received,
            1280,
            800,
            2,
            [new WindowReservedRegion(WindowReservedRegionKind.SystemBar, WindowRegionOcclusionKind.Occluding, 0, 0, 1280, 40)]);
        Assert.True(receivedRegion.TryComputePrimaryUsableBounds(out var ux, out var uy, out var uw, out var uh));
        Assert.Equal(0, ux);
        Assert.Equal(40, uy);
        Assert.Equal(1280, uw);
        Assert.Equal(760, uh);
    }

    private sealed class MutableAiAnalysisPolicy(AiAnalysisOptions initial) : IAiAnalysisPolicy
    {
        public AiAnalysisOptions Current { get; set; } = initial;

        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new AiAnalysisOptions(
                Current.IsEnabled && requested.IsEnabled,
                Current.UseLocalEmbeddings && requested.UseLocalEmbeddings,
                Current.AllowCloudConnectors && requested.AllowCloudConnectors,
                requested.Limit));
        }
    }

    private sealed class RecordingUnifiedAiClient : IUnifiedAiClient
    {
        public int ChatCallCount { get; private set; }
        public AiChatRequest? LastChatRequest { get; private set; }

        public Task<AiSafetyDecision> EvaluateAsync(AiSafetyCheckRequest request, CancellationToken ct = default) =>
            TapalSystem1SafetyGuard.Instance.EvaluateAsync(request, ct);

        public Task<AiRuntimeAvailabilitySnapshot> GetAvailabilityAsync(CancellationToken ct = default) =>
            Task.FromResult(new AiRuntimeAvailabilitySnapshot(
                HardwareTier: AiHardwareTier.DesktopUnifiedMemory,
                AvailableMemoryMegabytes: 4096,
                IsLocalAvaCoreReady: true,
                IsCloudConfigured: false,
                LocalModels: ImmutableArray<AiLocalModelDescriptor>.Empty,
                ObservedAtUtc: DateTimeOffset.UtcNow));

        public Task<AiChatCompletionResult> CompleteChatAsync(AiChatRequest request, CancellationToken ct = default)
        {
            ChatCallCount++;
            LastChatRequest = request;
            return Task.FromResult(new AiChatCompletionResult(
                Succeeded: true,
                Content: "Stateless transformed output.",
                ToolCalls: ImmutableArray<AiToolCall>.Empty,
                StructuredOutputJson: null,
                Usage: new AiTokenUsage(12, 6, 18),
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: new ProviderModelProvenance("qwen-test", "1", null)));
        }

        public async IAsyncEnumerable<AiChatStreamChunk> StreamChatAsync(
            AiChatRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var result = await CompleteChatAsync(request, ct).ConfigureAwait(false);
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.TextDelta,
                TextDelta: result.Content,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: result.ModelProvenance);
        }

        public Task<AiEmbeddingResponse> CreateEmbeddingsAsync(AiEmbeddingRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AiEmbeddingResponse(
                Succeeded: true,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.LocalAvaCore));
    }
}
