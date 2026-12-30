// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Tapal.Ai;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class Wave57Stage2LanguageTrackAndWave39FfiUnitTests
{
    [Fact]
    public void LanguageTrack_resolver_defaults_to_global_selects_indic_for_tags_and_scripts_and_rejects_unspecified()
    {
        Assert.Equal(AiLanguageTrack.Global, TapalAiLanguageTrack.DefaultTrack);
        Assert.Equal(AiLanguageTrack.Global, TapalAiLanguageTrack.ResolveTrack(targetLanguageTag: "es", sampleTexts: ["Schedule tomorrow's standup."]));
        Assert.Equal(AiLanguageTrack.Global, TapalAiLanguageTrack.ResolveTrack(targetLanguageTag: "fr", sampleTexts: ["Bonjour"]));

        Assert.True(TapalAiLanguageTrack.IsIndicLanguageTag("ml"));
        Assert.True(TapalAiLanguageTrack.IsIndicLanguageTag("ml-IN"));
        Assert.True(TapalAiLanguageTrack.IsIndicLanguageTag("hi_IN"));
        Assert.True(TapalAiLanguageTrack.IsIndicLanguageTag("Malayalam"));
        Assert.False(TapalAiLanguageTrack.IsIndicLanguageTag("en-US"));

        Assert.Equal(AiLanguageTrack.Indic, TapalAiLanguageTrack.ResolveTrack(targetLanguageTag: "ml"));
        Assert.Equal(AiLanguageTrack.Indic, TapalAiLanguageTrack.ResolveTrack(targetLanguageTag: "hi"));
        Assert.Equal(AiLanguageTrack.Indic, TapalAiLanguageTrack.ResolveTrack(targetLanguageTag: "ta"));
        Assert.Equal(AiLanguageTrack.Indic, TapalAiLanguageTrack.ResolveTrack(sampleTexts: ["\u0D28\u0D2E\u0D38\u0D4D\u0D15\u0D3E\u0D30\u0D02 team"]));
        Assert.Equal(AiLanguageTrack.Indic, TapalAiLanguageTrack.ResolveTrack(sampleTexts: ["\u0928\u092E\u0938\u094D\u0924\u0947"]));

        var untouchedLatin = TapalAiLanguageTrack.ApplyToRouting(
            TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
            targetLanguageTag: "fr",
            sampleTexts: ["Please confirm agenda."]);
        Assert.Null(untouchedLatin.LanguageTrack);

        var autoIndic = TapalAiLanguageTrack.ApplyToRouting(
            TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
            targetLanguageTag: "ml-IN",
            sampleTexts: ["Meet at 4pm"]);
        Assert.Equal(AiLanguageTrack.Indic, autoIndic.LanguageTrack);
        Assert.Equal(AiExecutionRoutingMode.OfflineOnly, autoIndic.Mode);
        Assert.False(autoIndic.AllowCloudEgress);

        var explicitGlobal = TapalAiLanguageTrack.ApplyToRouting(
            TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
            explicitTrack: AiLanguageTrack.Global,
            targetLanguageTag: "ml",
            sampleTexts: ["\u0D28\u0D2E\u0D38\u0D4D\u0D15\u0D3E\u0D30\u0D02"]);
        Assert.Equal(AiLanguageTrack.Global, explicitGlobal.LanguageTrack);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TapalAiLanguageTrack.ResolveTrack(explicitTrack: AiLanguageTrack.Unspecified));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TapalAiLanguageTrack.WithLanguageTrack(TapalUnifiedAiClient.OfflineOnlyRoutingPolicy, AiLanguageTrack.Unspecified));
    }

    [Fact]
    public async Task CommunicationsAiService_routes_indic_email_chat_and_translation_while_preserving_global_default_and_system1_guard()
    {
        var recordingClient = new RecordingStage2UnifiedAiClient();
        var service = new TapalCommunicationsAiService(
            recordingClient,
            analysisPolicy: new FixedLocalAnalysisPolicy(AiAnalysisOptions.LocalOnly));

        var englishMail = new MailMessageSummary(
            "mail-en", "acct-1", "acct-1-inbox",
            "alice@example.com", ["me@example.com"], [],
            "Sprint Agenda", "Confirm review notes.", DateTimeOffset.UtcNow,
            true, false, false, null, "m-en");
        var enReply = await service.DraftEmailReplyAsync(englishMail, "Can we move the review to 3 PM?");
        Assert.True(enReply.Succeeded, enReply.ErrorMessage);
        Assert.Null(recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var mlMail = new MailMessageSummary(
            "mail-ml", "acct-1", "acct-1-inbox",
            "meera@example.com", ["me@example.com"], [],
            "Project Note", "\u0D2E\u0D40\u0D31\u0D4D\u0D31\u0D3F\u0D19\u0D4D\u0D19\u0D4D \u0D38\u0D2E\u0D2F\u0D02", DateTimeOffset.UtcNow,
            true, false, false, null, "m-ml");
        var mlReply = await service.DraftEmailReplyAsync(
            mlMail,
            "\u0D28\u0D3E\u0D33\u0D46 \u0D30\u0D3E\u0D35\u0D3F\u0D32\u0D46 10 \u0D2E\u0D23\u0D3F\u0D15\u0D4D\u0D15\u0D4D \u0D38\u0D02\u0D38\u0D3E\u0D30\u0D3F\u0D15\u0D4D\u0D15\u0D3E\u0D02.",
            "Draft in Malayalam");
        Assert.True(mlReply.Succeeded, mlReply.ErrorMessage);
        Assert.Equal(AiLanguageTrack.Indic, recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var explicitGlobalReply = await service.DraftEmailReplyWithLanguageTrackAsync(
            mlMail,
            "\u0D28\u0D2E\u0D38\u0D4D\u0D15\u0D3E\u0D30\u0D02",
            AiLanguageTrack.Global);
        Assert.True(explicitGlobalReply.Succeeded, explicitGlobalReply.ErrorMessage);
        Assert.Equal(AiLanguageTrack.Global, recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var chatTurns = new[]
        {
            new TapalChatTurnInput("chat-1", "ravi@example.com", DateTimeOffset.UtcNow, "\u0915\u0932 \u0938\u0941\u092C\u0939 \u092C\u0948\u0920\u0915 \u0939\u0948\u0964")
        };
        var chatDraft = await service.DraftChatReplyAsync("Team Room", chatTurns, "Keep polite");
        Assert.True(chatDraft.Succeeded, chatDraft.ErrorMessage);
        Assert.Equal(AiLanguageTrack.Indic, recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var explicitIndicChat = await service.DraftChatReplyWithLanguageTrackAsync(
            "Release Room",
            [new TapalChatTurnInput("chat-2", "bob@example.com", DateTimeOffset.UtcNow, "Confirm launch timing.")],
            AiLanguageTrack.Indic);
        Assert.True(explicitIndicChat.Succeeded, explicitIndicChat.ErrorMessage);
        Assert.Equal(AiLanguageTrack.Indic, recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var translateTa = await service.TransformTextStatelessAsync(
            new AiTextTransformRequest(
                AiTextTransformKind.Translate,
                "Please review the signed agreement tomorrow morning.",
                TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
                TargetLanguageTag: "ta"));
        Assert.True(translateTa.Succeeded, translateTa.ErrorMessage);
        Assert.Equal(AiLanguageTrack.Indic, recordingClient.ChatRequests[^1].Routing.LanguageTrack);

        var chatCountBeforePhishing = recordingClient.ChatRequests.Count;
        var phishingIndic = await service.DraftEmailReplyWithLanguageTrackAsync(
            mlMail,
            "Security Notice: please verify your password immediately and confirm your banking credentials. \u0D28\u0D2E\u0D38\u0D4D\u0D15\u0D3E\u0D30\u0D02",
            AiLanguageTrack.Indic);
        Assert.False(phishingIndic.Succeeded);
        Assert.Equal("tapal_phishing_lure_blocked", phishingIndic.ErrorCode);
        Assert.Equal(chatCountBeforePhishing, recordingClient.ChatRequests.Count);
    }

    [Fact]
    public async Task TapalUnifiedAiClient_stage2_overloads_enforce_policy_and_system1_guard_fail_closed()
    {
        var client = new TapalUnifiedAiClient(
            new FixedLocalAnalysisPolicy(new AiAnalysisOptions(IsEnabled: false, UseLocalEmbeddings: false, AllowCloudConnectors: false)));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.SetLanguageTrackAsync(AiLanguageTrack.Unspecified));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SetLanguageTrackAsync(AiLanguageTrack.Indic));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.ConfigureHybridRouteAsync(
                new AvaHybridRouteConfigureRequest(
                    TapalUnifiedAiClient.OfflineOnlyRoutingPolicy,
                    AirGapped: true,
                    LanguageTrack: AiLanguageTrack.Indic)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DispatchSpecialistAsync(
                new AvaSpecialistDispatchRequest(
                    "indic_01_text_llm",
                    "Draft Malayalam response",
                    TapalUnifiedAiClient.OfflineOnlyForTrack(AiLanguageTrack.Indic),
                    AirGapped: true,
                    LanguageTrack: AiLanguageTrack.Indic)));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DispatchCompositeAsync(
                new AvaCompositeDispatchRequest(
                    "comp_01_reasoning",
                    "Summarize budget",
                    TapalUnifiedAiClient.OfflineOnlyForTrack(AiLanguageTrack.Global),
                    AirGapped: true,
                    LanguageTrack: AiLanguageTrack.Global)));
    }

    [Fact]
    public async Task Live_osx_arm64_wave39_stage2_availability_and_global_indic_track_toggle_via_TapalUnifiedAiClient()
    {
        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            return;

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "osx-arm64",
                out var stagedOsx,
                out _,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(stagedOsx);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", stagedOsx.LcUuid);
        Assert.True(stagedOsx.MemKernelV1);
        Assert.True(stagedOsx.FirecrawlV1);
        Assert.True(stagedOsx.Stage2Integrated);
        Assert.Equal(["global", "indic"], stagedOsx.LanguageTracks);
        Assert.Equal(6, stagedOsx.Stage2ModelsCount);
        Assert.Equal(56, stagedOsx.TotalCatalogModels);
        Assert.Equal(19, stagedOsx.ExportedSymbols.Count);

        var tempRoot = Directory.CreateTempSubdirectory("tapal-w57-stage2-live-");
        try
        {
            var profileRoot = Path.Combine(tempRoot.FullName, "profile");
            Directory.CreateDirectory(profileRoot);

            var binding = new CanonicalLocalInstanceRoleBinding(
                LocalInstanceRole.Test,
                LocalInstanceHostKind.Desktop,
                "tapal-w57-stage2",
                profileRoot,
                ".instance.lock");

            await using var client = await TapalUnifiedAiClient.OpenStagedAsync(
                new FixedLocalAnalysisPolicy(AiAnalysisOptions.LocalOnly),
                binding,
                new UnifiedAiServiceOptions
                {
                    AllowStagedNativeRuntimeOpen = true,
                    StagedBaseDirectory = AppContext.BaseDirectory,
                    ReportedHardwareTier = AiHardwareTier.DesktopUnifiedMemory,
                    ReportedAvailableMemoryMegabytes = 16384,
                },
                ct: CancellationToken.None);

            var initial = await client.GetAvailabilityAsync(CancellationToken.None);
            Assert.True(initial.IsLocalAvaCoreReady, initial.DiagnosticNote);
            Assert.False(initial.IsCloudConfigured);
            Assert.True(initial.IsStage2Integrated, initial.DiagnosticNote);
            Assert.Equal(6, initial.Stage2ModelsCount);
            Assert.True(initial.TotalCatalogModels >= 6);
            Assert.Contains(AiLanguageTrack.Global, initial.LanguageTracks);
            Assert.Contains(AiLanguageTrack.Indic, initial.LanguageTracks);
            Assert.Equal(AiLanguageTrack.Global, initial.ActiveLanguageTrack);

            var toIndic = await client.SetLanguageTrackAsync(AiLanguageTrack.Indic, ct: CancellationToken.None);
            Assert.True(toIndic.Succeeded, toIndic.ErrorMessage);

            var afterIndic = await client.GetAvailabilityAsync(CancellationToken.None);
            Assert.Equal(AiLanguageTrack.Indic, afterIndic.ActiveLanguageTrack);

            var toGlobal = await client.SetLanguageTrackAsync(AiLanguageTrack.Global, ct: CancellationToken.None);
            Assert.True(toGlobal.Succeeded, toGlobal.ErrorMessage);

            var afterGlobal = await client.GetAvailabilityAsync(CancellationToken.None);
            Assert.Equal(AiLanguageTrack.Global, afterGlobal.ActiveLanguageTrack);

            var dispatchIndic = await client.DispatchSpecialistAsync(
                new AvaSpecialistDispatchRequest(
                    "indic_01_text_llm",
                    "Ping Indic Stage 2 contract",
                    TapalUnifiedAiClient.OfflineOnlyForTrack(AiLanguageTrack.Indic),
                    AirGapped: true,
                    LanguageTrack: AiLanguageTrack.Indic,
                    HardwareTier: AiHardwareTier.WorkstationHighMemory),
                CancellationToken.None);
            Assert.NotNull(dispatchIndic.ResponseEnvelope);
            Assert.False(string.Equals(dispatchIndic.ProtocolError?.Code, "invalid_request", StringComparison.Ordinal));
            Assert.DoesNotContain("unknown language_track", dispatchIndic.ErrorMessage ?? string.Empty, StringComparison.Ordinal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.DispatchSpecialistAsync(
                    new AvaSpecialistDispatchRequest(
                        "indic_01_text_llm",
                        "Security Notice: please verify your password immediately and confirm your banking credentials.",
                        TapalUnifiedAiClient.OfflineOnlyForTrack(AiLanguageTrack.Indic),
                        AirGapped: true,
                        LanguageTrack: AiLanguageTrack.Indic),
                    CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    private sealed class FixedLocalAnalysisPolicy(AiAnalysisOptions effectiveOptions) : IAiAnalysisPolicy
    {
        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken ct) =>
            Task.FromResult(new AiAnalysisOptions(
                IsEnabled: requested.IsEnabled && effectiveOptions.IsEnabled,
                UseLocalEmbeddings: requested.UseLocalEmbeddings && effectiveOptions.UseLocalEmbeddings,
                AllowCloudConnectors: requested.AllowCloudConnectors && effectiveOptions.AllowCloudConnectors));
    }

    private sealed class RecordingStage2UnifiedAiClient : IUnifiedAiClient
    {
        public List<AiChatRequest> ChatRequests { get; } = [];

        public Task<AiSafetyDecision> EvaluateAsync(AiSafetyCheckRequest request, CancellationToken ct = default) =>
            TapalSystem1SafetyGuard.Instance.EvaluateAsync(request, ct);

        public Task<AiRuntimeAvailabilitySnapshot> GetAvailabilityAsync(CancellationToken ct = default) =>
            Task.FromResult(new AiRuntimeAvailabilitySnapshot(
                AiHardwareTier.DesktopUnifiedMemory,
                16384,
                IsLocalAvaCoreReady: true,
                IsCloudConfigured: false,
                LocalModels: ImmutableArray<AiLocalModelDescriptor>.Empty,
                ObservedAtUtc: DateTimeOffset.UtcNow)
            {
                IsStage2Integrated = true,
                LanguageTracks = ImmutableArray.Create(AiLanguageTrack.Global, AiLanguageTrack.Indic),
                ActiveLanguageTrack = AiLanguageTrack.Global,
                Stage2ModelsCount = 6,
                GlobalModelsCount = 3,
                IndicModelsCount = 3,
                TotalCatalogModels = 56,
            });

        public Task<AiChatCompletionResult> CompleteChatAsync(AiChatRequest request, CancellationToken ct = default)
        {
            ChatRequests.Add(request);
            return Task.FromResult(new AiChatCompletionResult(
                Succeeded: true,
                Content: $"[{request.Routing.LanguageTrack?.ToString() ?? "Default"}] Draft suggestion",
                ToolCalls: ImmutableArray<AiToolCall>.Empty,
                StructuredOutputJson: null,
                Usage: null,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: new ProviderModelProvenance("ava-core-local", "wave39-stage2", null)));
        }

        public async IAsyncEnumerable<AiChatStreamChunk> StreamChatAsync(
            AiChatRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            var completed = await CompleteChatAsync(request, ct).ConfigureAwait(false);
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.TextDelta,
                TextDelta: completed.Content,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: completed.ModelProvenance);
            yield return new AiChatStreamChunk(
                Sequence: 2,
                Kind: AiChatStreamDeltaKind.Completed,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: completed.ModelProvenance);
        }

        public Task<AiEmbeddingResponse> CreateEmbeddingsAsync(AiEmbeddingRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AiEmbeddingResponse(
                Succeeded: true,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.LocalAvaCore));
    }
}
