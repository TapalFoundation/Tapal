// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Tapal.Core.Domain;

namespace Tapal.Ai;

/// <summary>
/// Unified local (<c>Ava Core</c>) and explicitly governed opt-in cloud AI seam for Tapal,
/// delegating host governance, cache-path confinement, credential gating, and System-1 guardrails
/// to Framework's <see cref="UnifiedAiHostFactory"/> and <see cref="AvaUnifiedAiClient"/> while
/// enforcing Tapal's fail-closed <see cref="IAiAnalysisPolicy"/> before any backend executes.
/// </summary>
public sealed class TapalUnifiedAiClient : IUnifiedAiClient, IAsyncDisposable, IDisposable
{
    private const string CloudProviderPrefix = "cloud:";

    private readonly IAiAnalysisPolicy _analysisPolicy;
    private readonly UnifiedAiGovernanceRegistration _registration;
    private readonly AvaUnifiedAiClient? _avaInnerClient;
    private readonly IUnifiedAiEmbeddingClient? _fallbackLocalEmbeddingBridge;
    private readonly ITapalLocalExecutionEvidenceSource? _localExecutionEvidenceSource;
    private readonly TimeProvider _timeProvider;

    public TapalUnifiedAiClient(
        IAiAnalysisPolicy analysisPolicy,
        AvaManagedSessionHost? sessionHost = null,
        AvaUnifiedAiClientOptions? options = null,
        IAiSystem1SafetyGuard? safetyGuard = null,
        IUnifiedAiChatClient? cloudFallbackChatClient = null,
        IUnifiedAiEmbeddingClient? localEmbeddingClient = null,
        ILocalAiEmbeddingGenerator? localEmbeddingGenerator = null,
        IUnifiedAiEmbeddingClient? cloudEmbeddingClient = null,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null,
        IAiWorkspaceOwnerConsentGate? consentGate = null,
        IMemKernelStore? memKernelStore = null,
        IFirecrawlEngine? firecrawlEngine = null)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);

        _analysisPolicy = analysisPolicy;
        _localExecutionEvidenceSource = localExecutionEvidenceSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
        var hasExplicitCloudClients = cloudFallbackChatClient is not null || cloudEmbeddingClient is not null;
        var effectiveSafetyGuard = safetyGuard ?? TapalSystem1SafetyGuard.Instance;
        _fallbackLocalEmbeddingBridge = localEmbeddingClient ??
            (localEmbeddingGenerator is null ? null : new TapalLocalUnifiedEmbeddingBridge(localEmbeddingGenerator));

        var effectiveOptions = options ?? new AvaUnifiedAiClientOptions();
        effectiveOptions.Validate();

        var serviceOptions = new UnifiedAiServiceOptions
        {
            DefaultRoutingPolicy = AiRoutingPolicy.OfflineOnlyDefault,
            AllowCloudEgress = hasExplicitCloudClients,
            RequireSystem1PiiGuard = true,
            AllowStagedNativeRuntimeOpen = false,
            PreferNativeSystem1Guard = effectiveOptions.PreferNativeSystem1Guard,
            DefaultSessionId = effectiveOptions.DefaultSessionId,
            DefaultLocalProvider = effectiveOptions.DefaultLocalProvider,
            ReportedHardwareTier = effectiveOptions.ReportedHardwareTier,
            ReportedAvailableMemoryMegabytes = effectiveOptions.ReportedAvailableMemoryMegabytes,
        };

        IAiCloudCredentialProvider credentialProvider = hasExplicitCloudClients
            ? new PolicyGatedDirectCloudCredentialProvider(analysisPolicy)
            : new TapalCloudAiCredentialProvider(analysisPolicy);

        _registration = UnifiedAiHostFactory.Create(
            sessionHost: sessionHost,
            options: serviceOptions,
            cloudCredentialProvider: credentialProvider,
            safetyGuard: effectiveSafetyGuard,
            rawCloudChatClient: cloudFallbackChatClient,
            localEmbeddingClient: localEmbeddingClient ?? (sessionHost is null ? _fallbackLocalEmbeddingBridge : null),
            rawCloudEmbeddingClient: cloudEmbeddingClient,
            consentGate: consentGate,
            memKernelStore: memKernelStore,
            firecrawlEngine: firecrawlEngine);

        _avaInnerClient = _registration.Client as AvaUnifiedAiClient;
    }

    public TapalUnifiedAiClient(
        IAiAnalysisPolicy analysisPolicy,
        UnifiedAiGovernanceRegistration registration,
        ILocalAiEmbeddingGenerator? fallbackLocalEmbeddingGenerator = null,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);
        ArgumentNullException.ThrowIfNull(registration);

        _analysisPolicy = analysisPolicy;
        _registration = registration;
        _avaInnerClient = registration.Client as AvaUnifiedAiClient;
        _fallbackLocalEmbeddingBridge = fallbackLocalEmbeddingGenerator is null
            ? null
            : new TapalLocalUnifiedEmbeddingBridge(fallbackLocalEmbeddingGenerator);
        _localExecutionEvidenceSource = localExecutionEvidenceSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static AiRoutingPolicy DefaultRoutingPolicy => AiRoutingPolicy.LocalFirstDefault;

    public static AiRoutingPolicy OfflineOnlyRoutingPolicy => AiRoutingPolicy.OfflineOnlyDefault;

    public static AiRoutingPolicy OfflineOnlyForTrack(AiLanguageTrack languageTrack) =>
        TapalAiLanguageTrack.WithLanguageTrack(OfflineOnlyRoutingPolicy, languageTrack);

    public static AiRoutingPolicy LocalFirstForTrack(AiLanguageTrack languageTrack) =>
        TapalAiLanguageTrack.WithLanguageTrack(DefaultRoutingPolicy, languageTrack);

    public UnifiedAiGovernanceRegistration Registration => _registration;

    public UnifiedAiServiceOptions ServiceOptions => _registration.Options;

    public AiLocalModelCacheLocation? CacheLocation => _registration.CacheLocation;

    public IAiCloudCredentialProvider CredentialProvider => _registration.CredentialProvider;

    public IAiLocalModelCachePathResolver CachePathResolver => _registration.CachePathResolver;

    public IAiWorkspaceOwnerConsentGate? ConsentGate => _registration.ConsentGate;

    public IMemKernelStore? MemKernelStore => _registration.MemKernelStore;

    public IFirecrawlEngine? FirecrawlEngine => _registration.FirecrawlEngine;

    public static TapalUnifiedAiClient CreateGoverned(
        IAiAnalysisPolicy analysisPolicy,
        AvaManagedSessionHost? sessionHost = null,
        UnifiedAiServiceOptions? options = null,
        CanonicalLocalInstanceRoleBinding? roleBinding = null,
        IAiCloudCredentialProvider? cloudCredentialProvider = null,
        IAiSystem1SafetyGuard? safetyGuard = null,
        IUnifiedAiChatClient? rawCloudChatClient = null,
        IUnifiedAiEmbeddingClient? localEmbeddingClient = null,
        ILocalAiEmbeddingGenerator? fallbackLocalEmbeddingGenerator = null,
        IUnifiedAiEmbeddingClient? rawCloudEmbeddingClient = null,
        IAiLocalModelCachePathResolver? cachePathResolver = null,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null,
        IAiWorkspaceOwnerConsentGate? consentGate = null,
        IMemKernelStore? memKernelStore = null,
        IFirecrawlEngine? firecrawlEngine = null)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);

        var registration = UnifiedAiHostFactory.Create(
            sessionHost: sessionHost,
            options: options,
            roleBinding: roleBinding,
            cloudCredentialProvider: cloudCredentialProvider ?? new TapalCloudAiCredentialProvider(analysisPolicy),
            safetyGuard: safetyGuard ?? TapalSystem1SafetyGuard.Instance,
            rawCloudChatClient: rawCloudChatClient,
            localEmbeddingClient: localEmbeddingClient,
            rawCloudEmbeddingClient: rawCloudEmbeddingClient,
            cachePathResolver: cachePathResolver,
            consentGate: consentGate,
            memKernelStore: memKernelStore,
            firecrawlEngine: firecrawlEngine);

        return new TapalUnifiedAiClient(
            analysisPolicy,
            registration,
            fallbackLocalEmbeddingGenerator,
            localExecutionEvidenceSource,
            timeProvider);
    }

    public static async Task<TapalUnifiedAiClient> OpenStagedAsync(
        IAiAnalysisPolicy analysisPolicy,
        CanonicalLocalInstanceRoleBinding roleBinding,
        UnifiedAiServiceOptions? options = null,
        IAiCloudCredentialProvider? cloudCredentialProvider = null,
        IAiSystem1SafetyGuard? safetyGuard = null,
        IUnifiedAiChatClient? rawCloudChatClient = null,
        IUnifiedAiEmbeddingClient? localEmbeddingClient = null,
        ILocalAiEmbeddingGenerator? fallbackLocalEmbeddingGenerator = null,
        IUnifiedAiEmbeddingClient? rawCloudEmbeddingClient = null,
        IAiLocalModelCachePathResolver? cachePathResolver = null,
        CancellationToken ct = default,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null,
        IAiWorkspaceOwnerConsentGate? consentGate = null,
        IMemKernelStore? memKernelStore = null,
        IFirecrawlEngine? firecrawlEngine = null)
    {
        ArgumentNullException.ThrowIfNull(analysisPolicy);
        ArgumentNullException.ThrowIfNull(roleBinding);
        ct.ThrowIfCancellationRequested();

        var registration = await UnifiedAiHostFactory.OpenStagedAsync(
            roleBinding: roleBinding,
            options: options,
            cloudCredentialProvider: cloudCredentialProvider ?? new TapalCloudAiCredentialProvider(analysisPolicy),
            safetyGuard: safetyGuard ?? TapalSystem1SafetyGuard.Instance,
            rawCloudChatClient: rawCloudChatClient,
            localEmbeddingClient: localEmbeddingClient,
            rawCloudEmbeddingClient: rawCloudEmbeddingClient,
            cachePathResolver: cachePathResolver,
            ct: ct,
            consentGate: consentGate,
            memKernelStore: memKernelStore,
            firecrawlEngine: firecrawlEngine).ConfigureAwait(false);

        return new TapalUnifiedAiClient(
            analysisPolicy,
            registration,
            fallbackLocalEmbeddingGenerator,
            localExecutionEvidenceSource,
            timeProvider);
    }

    public Task<AiSafetyDecision> EvaluateAsync(AiSafetyCheckRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();
        return _registration.Client.EvaluateAsync(request, ct);
    }

    public async Task<AiRuntimeAvailabilitySnapshot> GetAvailabilityAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var policy = await _analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: true),
            ct).ConfigureAwait(false);

        var snapshot = await _registration.Client.GetAvailabilityAsync(ct).ConfigureAwait(false);
        return snapshot with
        {
            IsLocalAvaCoreReady = snapshot.IsLocalAvaCoreReady && policy.IsEnabled,
            IsCloudConfigured = snapshot.IsCloudConfigured && policy.IsEnabled && policy.AllowCloudConnectors,
        };
    }

    public async Task<bool> UnloadLocalBrainAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_avaInnerClient is null)
            return false;

        return await _avaInnerClient.UnloadLocalBrainAsync(ct).ConfigureAwait(false);
    }

    public Task<AvaManagedUnaryResult> ConfigureHybridRouteAsync(
        AiRoutingPolicy routing,
        bool airGapped = false,
        AvaHardwareBudgetHint? hardwareBudget = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(routing);
        routing.Validate();
        return ConfigureHybridRouteAsync(
            new AvaHybridRouteConfigureRequest(
                Routing: routing,
                AirGapped: airGapped,
                HardwareBudget: hardwareBudget),
            ct);
    }

    public async Task<AvaManagedUnaryResult> ConfigureHybridRouteAsync(
        AvaHybridRouteConfigureRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var (inner, policy) = await PrepareUnaryOperationAsync("configure_hybrid_route", request.Routing, ct).ConfigureAwait(false);
        var effectiveRequest = request with
        {
            Routing = EnforceSystem1PiiGuardIfCloud(request.Routing),
            AirGapped = request.AirGapped || !policy.AllowCloudConnectors,
        };

        return await inner.ConfigureHybridRouteAsync(effectiveRequest, ct).ConfigureAwait(false);
    }

    public Task<AvaManagedUnaryResult> SetLanguageTrackAsync(
        AiLanguageTrack languageTrack,
        AiRoutingPolicy? routing = null,
        bool airGapped = true,
        AvaHardwareBudgetHint? hardwareBudget = null,
        CancellationToken ct = default)
    {
        AiRoutingPolicy.ValidateOptionalLanguageTrack(languageTrack, nameof(languageTrack));
        var effectiveRouting = TapalAiLanguageTrack.WithLanguageTrack(routing ?? OfflineOnlyRoutingPolicy, languageTrack);
        return ConfigureHybridRouteAsync(
            new AvaHybridRouteConfigureRequest(
                Routing: effectiveRouting,
                AirGapped: airGapped,
                HardwareBudget: hardwareBudget,
                LanguageTrack: languageTrack),
            ct);
    }

    public Task<AvaManagedUnaryResult> DispatchSpecialistAsync(
        string category,
        string prompt,
        AiRoutingPolicy routing,
        bool airGapped = false,
        AvaHardwareBudgetHint? hardwareBudget = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(routing);
        routing.Validate();

        return DispatchSpecialistAsync(
            new AvaSpecialistDispatchRequest(
                Category: category,
                Prompt: prompt,
                Routing: routing,
                AirGapped: airGapped,
                HardwareBudget: hardwareBudget),
            ct);
    }

    public async Task<AvaManagedUnaryResult> DispatchSpecialistAsync(
        AvaSpecialistDispatchRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var wantsCloud = RequestsCloudCapability(request.Routing);
        var (inner, policy) = await PrepareUnaryOperationAsync($"dispatch_specialist:{request.Category}", request.Routing, ct).ConfigureAwait(false);
        await EnsureInboundSafetyAllowedAsync(
            request.Prompt,
            wantsCloud,
            "Specialist dispatch blocked by Tapal System-1 safety guard.",
            ct).ConfigureAwait(false);

        var effectiveRequest = request with
        {
            Routing = EnforceSystem1PiiGuardIfCloud(request.Routing),
            AirGapped = request.AirGapped || !policy.AllowCloudConnectors,
        };

        return await inner.DispatchSpecialistAsync(effectiveRequest, ct).ConfigureAwait(false);
    }

    public Task<AvaManagedUnaryResult> DispatchCompositeAsync(
        string compositeId,
        string input,
        AiRoutingPolicy routing,
        bool airGapped = false,
        AvaHardwareBudgetHint? hardwareBudget = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(compositeId);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(routing);
        routing.Validate();

        return DispatchCompositeAsync(
            new AvaCompositeDispatchRequest(
                CompositeId: compositeId,
                Input: input,
                Routing: routing,
                AirGapped: airGapped,
                HardwareBudget: hardwareBudget),
            ct);
    }

    public async Task<AvaManagedUnaryResult> DispatchCompositeAsync(
        AvaCompositeDispatchRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var wantsCloud = RequestsCloudCapability(request.Routing);
        var (inner, policy) = await PrepareUnaryOperationAsync($"dispatch_composite:{request.CompositeId}", request.Routing, ct).ConfigureAwait(false);
        await EnsureInboundSafetyAllowedAsync(
            request.Input,
            wantsCloud,
            "Composite dispatch blocked by Tapal System-1 safety guard.",
            ct).ConfigureAwait(false);

        var effectiveRequest = request with
        {
            Routing = EnforceSystem1PiiGuardIfCloud(request.Routing),
            AirGapped = request.AirGapped || !policy.AllowCloudConnectors,
        };

        return await inner.DispatchCompositeAsync(effectiveRequest, ct).ConfigureAwait(false);
    }

    private async Task<(AvaUnifiedAiClient Inner, AiAnalysisOptions Policy)> PrepareUnaryOperationAsync(
        string consentOperation,
        AiRoutingPolicy routing,
        CancellationToken ct)
    {
        if (_avaInnerClient is null)
            throw new InvalidOperationException("Live Ava unified AI client is unavailable.");

        var wantsCloud = RequestsCloudCapability(routing);
        RequireWorkspaceConsentOrThrow(consentOperation, wantsCloud);
        var policy = await _analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: wantsCloud),
            ct).ConfigureAwait(false);

        if (!policy.IsEnabled)
            throw new InvalidOperationException("AI analysis is disabled by Tapal privacy policy.");
        if (wantsCloud && !policy.AllowCloudConnectors)
            throw new InvalidOperationException("Cloud AI routing is denied by Tapal privacy policy.");

        var localValidation = await ValidateLocalEntryAsync(routing, ct).ConfigureAwait(false);
        if (!localValidation.IsAllowed)
            throw new InvalidOperationException(localValidation.ErrorMessage ?? "Local-only AI execution validation failed.");

        return (_avaInnerClient, policy);
    }

    private async Task EnsureInboundSafetyAllowedAsync(
        string content,
        bool wantsCloud,
        string defaultBlockMessage,
        CancellationToken ct)
    {
        var safetyDecision = await EvaluateAsync(
            new AiSafetyCheckRequest(
                content,
                AiSafetyDirection.InboundPrompt,
                wantsCloud ? AiBackendKind.CloudProvider : AiBackendKind.LocalAvaCore,
                AllowRedaction: false),
            ct).ConfigureAwait(false);

        if (safetyDecision.Action == AiSafetyAction.Block)
            throw new InvalidOperationException(safetyDecision.Reason ?? defaultBlockMessage);
    }

    public async IAsyncEnumerable<AiChatStreamChunk> StreamChatAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var wantsCloud = RequestsCloudCapability(request.Routing);
        if (!TryAuthorizeWorkspaceConsent("chat_stream", wantsCloud, out var consentDenialCode, out var consentDenialMessage))
        {
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.Error,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: consentDenialCode,
                ErrorMessage: consentDenialMessage);
            yield break;
        }

        var policy = await _analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: wantsCloud),
            ct).ConfigureAwait(false);

        if (!policy.IsEnabled)
        {
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.Error,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_ai_disabled_by_policy",
                ErrorMessage: "AI analysis is disabled by Tapal privacy policy.");
            yield break;
        }

        if (wantsCloud && !policy.AllowCloudConnectors)
        {
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.Error,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_cloud_ai_denied_by_policy",
                ErrorMessage: "Cloud AI escalation is denied by Tapal privacy policy.");
            yield break;
        }

        var localValidation = await ValidateLocalEntryAsync(request.Routing, ct).ConfigureAwait(false);
        if (!localValidation.IsAllowed)
        {
            yield return new AiChatStreamChunk(
                Sequence: 1,
                Kind: AiChatStreamDeltaKind.Error,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: localValidation.ErrorCode ?? "tapal_local_execution_refused",
                ErrorMessage: localValidation.ErrorMessage ?? "Local-only AI execution was refused.");
            yield break;
        }

        var effectiveRequest = EnforceSystem1PiiGuardIfCloud(request);
        await foreach (var chunk in _registration.Client.StreamChatAsync(effectiveRequest, ct).ConfigureAwait(false))
        {
            if (request.Routing.Mode == AiExecutionRoutingMode.OfflineOnly &&
                chunk.Kind != AiChatStreamDeltaKind.Error &&
                chunk.ExecutedBackend != AiBackendKind.Unknown &&
                chunk.ExecutedBackend != AiBackendKind.LocalAvaCore)
            {
                yield return new AiChatStreamChunk(
                    Sequence: chunk.Sequence,
                    Kind: AiChatStreamDeltaKind.Error,
                    ExecutedBackend: AiBackendKind.Unknown,
                    ErrorCode: "tapal_local_only_backend_violation",
                    ErrorMessage: "Offline-only chat routing refused a non-local backend execution result.");
                yield break;
            }

            yield return chunk;
        }
    }

    public async Task<AiChatCompletionResult> CompleteChatAsync(
        AiChatRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var textBuilder = new StringBuilder();
        var toolCalls = ImmutableArray.CreateBuilder<AiToolCall>();
        string? structuredOutputJson = null;
        AiTokenUsage? usage = null;
        AiSafetyDecision? latestSafety = null;
        var executedBackend = AiBackendKind.Unknown;
        ProviderModelProvenance? modelProvenance = null;
        AiChatStreamChunk? errorChunk = null;

        await foreach (var chunk in StreamChatAsync(request, ct).ConfigureAwait(false))
        {
            if (chunk.ExecutedBackend != AiBackendKind.Unknown)
                executedBackend = chunk.ExecutedBackend;
            if (chunk.ModelProvenance is not null)
                modelProvenance = chunk.ModelProvenance;
            if (chunk.SafetyDecision is not null)
                latestSafety = chunk.SafetyDecision;
            if (chunk.Usage is not null)
                usage = chunk.Usage;
            if (chunk.StructuredOutputJson is not null)
                structuredOutputJson = chunk.StructuredOutputJson;

            switch (chunk.Kind)
            {
                case AiChatStreamDeltaKind.TextDelta when chunk.TextDelta is not null:
                    textBuilder.Append(chunk.TextDelta);
                    break;
                case AiChatStreamDeltaKind.ToolCallDelta when chunk.ToolCall is not null:
                    toolCalls.Add(chunk.ToolCall);
                    break;
                case AiChatStreamDeltaKind.Error:
                    errorChunk = chunk;
                    break;
            }
        }

        if (errorChunk is not null)
        {
            return new AiChatCompletionResult(
                Succeeded: false,
                Content: textBuilder.ToString(),
                ToolCalls: toolCalls.ToImmutable(),
                StructuredOutputJson: structuredOutputJson,
                Usage: usage,
                ExecutedBackend: executedBackend,
                ModelProvenance: modelProvenance,
                SafetyDecision: errorChunk.SafetyDecision ?? latestSafety,
                ErrorCode: errorChunk.ErrorCode ?? "chat_failed",
                ErrorMessage: errorChunk.ErrorMessage ?? "AI chat completion failed.");
        }

        if (request.Routing.Mode == AiExecutionRoutingMode.OfflineOnly &&
            executedBackend != AiBackendKind.LocalAvaCore)
        {
            return new AiChatCompletionResult(
                Succeeded: false,
                Content: string.Empty,
                ToolCalls: ImmutableArray<AiToolCall>.Empty,
                StructuredOutputJson: null,
                Usage: usage,
                ExecutedBackend: AiBackendKind.Unknown,
                ModelProvenance: modelProvenance,
                SafetyDecision: latestSafety,
                ErrorCode: "tapal_local_only_backend_violation",
                ErrorMessage: "Offline-only chat routing requires a verified local backend execution.");
        }

        return new AiChatCompletionResult(
            Succeeded: true,
            Content: textBuilder.ToString(),
            ToolCalls: toolCalls.ToImmutable(),
            StructuredOutputJson: structuredOutputJson,
            Usage: usage,
            ExecutedBackend: executedBackend,
            ModelProvenance: modelProvenance,
            SafetyDecision: latestSafety);
    }

    public async Task<AiEmbeddingResponse> CreateEmbeddingsAsync(
        AiEmbeddingRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        var wantsCloud = RequestsCloudCapability(request.Routing);
        if (!TryAuthorizeWorkspaceConsent("embeddings", wantsCloud, out var consentDenialCode, out var consentDenialMessage))
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: consentDenialCode,
                ErrorMessage: consentDenialMessage);
        }

        var requestsLocalEmbeddings = request.Routing.Mode != AiExecutionRoutingMode.ExplicitModel ||
            !IsExplicitCloudProvider(request.Routing.ExplicitProviderId);

        var policy = await _analysisPolicy.ApplyAsync(
            new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: wantsCloud),
            ct).ConfigureAwait(false);

        if (!policy.IsEnabled)
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_ai_disabled_by_policy",
                ErrorMessage: "AI analysis is disabled by Tapal privacy policy.");
        }

        if (wantsCloud && !policy.AllowCloudConnectors)
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_cloud_ai_denied_by_policy",
                ErrorMessage: "Cloud AI embedding egress is denied by Tapal privacy policy.");
        }

        if (!policy.UseLocalEmbeddings && (requestsLocalEmbeddings || !CanUseExplicitCloudEmbedding(policy)))
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_local_embeddings_disabled_by_policy",
                ErrorMessage: "Local AI embeddings are disabled by Tapal privacy policy.");
        }

        var localValidation = await ValidateLocalEntryAsync(request.Routing, ct).ConfigureAwait(false);
        if (!localValidation.IsAllowed)
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: localValidation.ErrorCode ?? "tapal_local_execution_refused",
                ErrorMessage: localValidation.ErrorMessage ?? "Local-only AI embedding execution was refused.");
        }

        var effectiveRequest = wantsCloud && !request.Routing.RequireSystem1PiiGuard
            ? request with { Routing = request.Routing with { RequireSystem1PiiGuard = true } }
            : request;

        var primaryResult = await _registration.Client.CreateEmbeddingsAsync(effectiveRequest, ct).ConfigureAwait(false);
        if (!primaryResult.Succeeded &&
            !wantsCloud &&
            request.Routing.Mode != AiExecutionRoutingMode.ExplicitModel &&
            _fallbackLocalEmbeddingBridge is not null &&
            IsLocalNativeEmbeddingsMissingOrUnwired(primaryResult))
        {
            primaryResult = await _fallbackLocalEmbeddingBridge.CreateEmbeddingsAsync(effectiveRequest, ct).ConfigureAwait(false);
        }

        if (request.Routing.Mode == AiExecutionRoutingMode.OfflineOnly &&
            primaryResult.Succeeded &&
            primaryResult.ExecutedBackend != AiBackendKind.LocalAvaCore)
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: 0,
                ExecutedBackend: AiBackendKind.Unknown,
                ErrorCode: "tapal_local_only_backend_violation",
                ErrorMessage: "Offline-only embedding routing refused a non-local backend execution result.");
        }

        return primaryResult;
    }

    private static bool IsLocalNativeEmbeddingsMissingOrUnwired(AiEmbeddingResponse response) =>
        response.ErrorCode is "local_embeddings_not_yet_wired"
            or "local_embeddings_unavailable"
            or "local_backend_unavailable"
            or "invalid_provider"
            or "invalid_configuration"
            or "model_not_found" ||
        (response.ErrorMessage is not null &&
         (response.ErrorMessage.Contains("model not found", StringComparison.OrdinalIgnoreCase) ||
          response.ErrorMessage.Contains("invalid provider", StringComparison.OrdinalIgnoreCase)));

    public ValueTask DisposeAsync() => _registration.DisposeAsync();

    public void Dispose() => _registration.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private void RequireWorkspaceConsentOrThrow(string operationName, bool requiresCloudEgress)
    {
        if (!TryAuthorizeWorkspaceConsent(operationName, requiresCloudEgress, out _, out var denialMessage))
        {
            throw new InvalidOperationException(denialMessage);
        }
    }

    private bool TryAuthorizeWorkspaceConsent(
        string operationName,
        bool requiresCloudEgress,
        out string errorCode,
        out string errorMessage)
    {
        if (_registration.ConsentGate is not { } gate)
        {
            errorCode = string.Empty;
            errorMessage = string.Empty;
            return true;
        }

        var decision = gate.TryAuthorize(operationName, requiresCloudEgress);
        if (decision.IsEffectiveFor(requiresCloudEgress))
        {
            errorCode = string.Empty;
            errorMessage = string.Empty;
            return true;
        }

        errorCode = "workspace_owner_consent_denied";
        errorMessage = decision.DenialReason ?? $"Workspace owner consent denied {operationName} ({decision.Status}).";
        return false;
    }

    private static bool HasOfflineOnlyRouteConflict(AiRoutingPolicy routing) =>
        routing.Mode == AiExecutionRoutingMode.OfflineOnly &&
        (routing.AllowCloudEgress || IsExplicitCloudProvider(routing.ExplicitProviderId));

    private async Task<TapalLocalEntryValidationResult> ValidateLocalEntryAsync(
        AiRoutingPolicy routing,
        CancellationToken ct)
    {
        if (HasOfflineOnlyRouteConflict(routing))
        {
            return new TapalLocalEntryValidationResult(
                IsAllowed: false,
                ErrorCode: "tapal_local_only_route_conflict",
                ErrorMessage: "Offline-only AI routing cannot specify a cloud provider or cloud egress.");
        }

        if (routing.Mode != AiExecutionRoutingMode.OfflineOnly || _localExecutionEvidenceSource is null)
            return new TapalLocalEntryValidationResult(IsAllowed: true);

        var evidence = await _localExecutionEvidenceSource.CaptureAsync(ct).ConfigureAwait(false);
        return evidence.EvaluateLocalOnlyEntry(
            _timeProvider.GetUtcNow(),
            _localExecutionEvidenceSource.CurrentPolicyGeneration,
            _localExecutionEvidenceSource.ExpectedProviderInstanceId);
    }

    private static bool CanUseExplicitCloudEmbedding(AiAnalysisOptions policy) =>
        policy.AllowCloudConnectors;

    private static AiChatRequest EnforceSystem1PiiGuardIfCloud(AiChatRequest request) =>
        request with { Routing = EnforceSystem1PiiGuardIfCloud(request.Routing) };

    private static AiRoutingPolicy EnforceSystem1PiiGuardIfCloud(AiRoutingPolicy routing) =>
        RequestsCloudCapability(routing) && !routing.RequireSystem1PiiGuard
            ? routing with { RequireSystem1PiiGuard = true }
            : routing;

    private static bool RequestsCloudCapability(AiRoutingPolicy routing) =>
        routing.AllowCloudEgress ||
        routing.Mode is AiExecutionRoutingMode.HybridWithPiiGuard or AiExecutionRoutingMode.CloudFallback ||
        (routing.Mode == AiExecutionRoutingMode.ExplicitModel && IsExplicitCloudProvider(routing.ExplicitProviderId));

    private static bool IsExplicitCloudProvider(string? explicitProviderId) =>
        explicitProviderId is not null &&
        explicitProviderId.StartsWith(CloudProviderPrefix, StringComparison.OrdinalIgnoreCase);

    private sealed class PolicyGatedDirectCloudCredentialProvider(IAiAnalysisPolicy analysisPolicy) : IAiCloudCredentialProvider
    {
        public async Task<AiCloudCredentialLease> TryAcquireAsync(string providerId, CancellationToken ct = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
            ct.ThrowIfCancellationRequested();

            var policy = await analysisPolicy.ApplyAsync(
                new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: false, AllowCloudConnectors: true),
                ct).ConfigureAwait(false);

            if (!policy.IsEnabled || !policy.AllowCloudConnectors)
            {
                return new AiCloudCredentialLease(
                    ProviderId: providerId,
                    Status: AiCloudCredentialStatus.RevokedOrDenied,
                    SecretMaterial: null,
                    ExpiresAtUtc: null,
                    DiagnosticCode: "tapal_cloud_ai_denied_by_policy");
            }

            return new AiCloudCredentialLease(
                ProviderId: providerId,
                Status: AiCloudCredentialStatus.Available,
                SecretMaterial: "explicit-injected-cloud-client",
                ExpiresAtUtc: null,
                DiagnosticCode: "explicit_cloud_client_lease");
        }
    }
}

/// <summary>
/// Adapts Tapal's existing <see cref="ILocalAiEmbeddingGenerator"/> to Framework's
/// <see cref="IUnifiedAiEmbeddingClient"/> contract without duplicating embedding math.
/// </summary>
public sealed class TapalLocalUnifiedEmbeddingBridge : IUnifiedAiEmbeddingClient
{
    private readonly ILocalAiEmbeddingGenerator _generator;

    public TapalLocalUnifiedEmbeddingBridge(ILocalAiEmbeddingGenerator generator)
    {
        ArgumentNullException.ThrowIfNull(generator);
        _generator = generator;
    }

    public async Task<AiEmbeddingResponse> CreateEmbeddingsAsync(
        AiEmbeddingRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        ct.ThrowIfCancellationRequested();

        if (request.ExpectedDimensions is { } expected && expected != _generator.Dimensions)
        {
            return new AiEmbeddingResponse(
                Succeeded: false,
                Vectors: ImmutableArray<AiEmbeddingVector>.Empty,
                Dimensions: _generator.Dimensions,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: new ProviderModelProvenance("tapal.local.hashing", "v1", null),
                ErrorCode: "embedding_dimension_mismatch",
                ErrorMessage: $"Expected {expected} dimensions, but local generator produces {_generator.Dimensions}.");
        }

        var builder = ImmutableArray.CreateBuilder<AiEmbeddingVector>(request.Inputs.Length);
        for (var i = 0; i < request.Inputs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var raw = await _generator.GenerateAsync(request.Inputs[i], ct).ConfigureAwait(false);
            var arr = raw.ToArray();
            if (request.Normalize && arr.Length > 0)
            {
                var norm = 0.0;
                for (var j = 0; j < arr.Length; j++)
                    norm += (double)arr[j] * arr[j];
                norm = Math.Sqrt(norm);
                if (norm > 0.0)
                {
                    var scale = (float)(1.0 / norm);
                    for (var j = 0; j < arr.Length; j++)
                        arr[j] *= scale;
                }
            }

            builder.Add(new AiEmbeddingVector(i, ImmutableArray.Create(arr)));
        }

        return new AiEmbeddingResponse(
            Succeeded: true,
            Vectors: builder.ToImmutable(),
            Dimensions: _generator.Dimensions,
            ExecutedBackend: AiBackendKind.LocalAvaCore,
            ModelProvenance: new ProviderModelProvenance("tapal.local.hashing", "v1", null));
    }
}

/// <summary>
/// Non-breaking local-only <see cref="ILocalLanguageModelConnector"/> bridge over <see cref="IUnifiedAiClient"/>.
/// Disabled by default and strictly refuses cloud egress.
/// </summary>
public sealed class TapalUnifiedAiTextConnector : ILocalLanguageModelConnector
{
    private readonly IUnifiedAiClient _unifiedClient;
    private readonly AiRoutingPolicy _routingPolicy;

    public TapalUnifiedAiTextConnector(
        IUnifiedAiClient unifiedClient,
        bool isEnabled = false,
        AiRoutingPolicy? routingPolicy = null)
    {
        ArgumentNullException.ThrowIfNull(unifiedClient);

        var selectedPolicy = routingPolicy ?? AiRoutingPolicy.OfflineOnlyDefault;
        selectedPolicy.Validate();
        if (selectedPolicy.AllowCloudEgress ||
            selectedPolicy.Mode is AiExecutionRoutingMode.HybridWithPiiGuard or AiExecutionRoutingMode.CloudFallback ||
            (selectedPolicy.Mode == AiExecutionRoutingMode.ExplicitModel &&
             selectedPolicy.ExplicitProviderId is not null &&
             selectedPolicy.ExplicitProviderId.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("TapalUnifiedAiTextConnector strictly refuses cloud AI routing.", nameof(routingPolicy));
        }

        _unifiedClient = unifiedClient;
        _routingPolicy = selectedPolicy;
        Descriptor = new AiConnectorDescriptor(
            AiConnectorKind.LocalLlm,
            "Tapal unified local AI",
            SendsMailContentOffDevice: false,
            IsEnabled: isEnabled);
    }

    public AiConnectorDescriptor Descriptor { get; }

    public async Task<AiTextGenerationResult> GenerateAsync(
        AiTextGenerationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!Descriptor.IsEnabled)
            throw new InvalidOperationException("Tapal unified AI text connector is disabled.");

        var promptBuilder = new StringBuilder();
        promptBuilder.Append("Purpose: ").AppendLine(request.Purpose ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(request.ExtraInstruction))
            promptBuilder.Append("Instruction: ").AppendLine(request.ExtraInstruction.Trim());

        foreach (var message in request.Messages.Take(8))
        {
            promptBuilder.Append("From: ").AppendLine(message.From);
            promptBuilder.Append("Subject: ").AppendLine(message.Subject);
            if (!string.IsNullOrWhiteSpace(message.BodyPreview))
                promptBuilder.AppendLine(message.BodyPreview.Trim());
        }

        var chatRequest = new AiChatRequest(
            Messages: [new AiChatMessage(AiChatRole.User, promptBuilder.ToString().Trim())],
            Routing: _routingPolicy);

        var completion = await _unifiedClient.CompleteChatAsync(chatRequest, cancellationToken).ConfigureAwait(false);
        if (!completion.Succeeded)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(completion.ErrorMessage)
                    ? $"Unified AI execution failed ({completion.ErrorCode ?? "unknown_error"})."
                    : completion.ErrorMessage);
        }

        var keyPoints = completion.Content
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToArray();

        return new AiTextGenerationResult(completion.Content, keyPoints);
    }
}
