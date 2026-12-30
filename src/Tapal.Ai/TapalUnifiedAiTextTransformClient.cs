// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;

namespace Tapal.Ai;

/// <summary>
/// Stateless, single-shot text transform client (<see cref="IUnifiedAiTextTransformClient"/>, C807)
/// layered over Framework's <see cref="AvaStatelessTextTransformClient"/> while enforcing Tapal's
/// fail-closed <see cref="IAiAnalysisPolicy"/> opt-in and cloud-egress restrictions before execution.
/// </summary>
public sealed class TapalUnifiedAiTextTransformClient : IUnifiedAiTextTransformClient
{
    private readonly IUnifiedAiClient _unifiedClient;
    private readonly IAiAnalysisPolicy _analysisPolicy;
    private readonly AvaStatelessTextTransformClient _innerClient;
    private readonly ITapalLocalExecutionEvidenceSource? _localExecutionEvidenceSource;
    private readonly TimeProvider _timeProvider;

    public TapalUnifiedAiTextTransformClient(
        IUnifiedAiClient unifiedClient,
        IAiAnalysisPolicy analysisPolicy,
        ITapalLocalExecutionEvidenceSource? localExecutionEvidenceSource = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(unifiedClient);
        ArgumentNullException.ThrowIfNull(analysisPolicy);

        _unifiedClient = unifiedClient;
        _analysisPolicy = analysisPolicy;
        _innerClient = new AvaStatelessTextTransformClient(unifiedClient);
        _localExecutionEvidenceSource = localExecutionEvidenceSource;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<AiTextTransformResult> TransformTextAsync(
        AiTextTransformRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();

        if (ct.IsCancellationRequested)
            return Cancelled("cancelled", "Transform operation was cancelled.");

        try
        {
            var wantsCloud = RequestsCloudCapability(request.Routing);
            var policy = await _analysisPolicy.ApplyAsync(
                new AiAnalysisOptions(
                    IsEnabled: true,
                    UseLocalEmbeddings: false,
                    AllowCloudConnectors: wantsCloud),
                ct).ConfigureAwait(false);

            if (!policy.IsEnabled)
            {
                return Refused(
                    "tapal_ai_disabled_by_policy",
                    "AI text transforms are disabled by Tapal privacy policy.");
            }

            if (wantsCloud && !policy.AllowCloudConnectors)
            {
                return Refused(
                    "tapal_cloud_ai_denied_by_policy",
                    "Cloud AI text transforms are denied by Tapal privacy policy.");
            }

            if (request.Routing.Mode == AiExecutionRoutingMode.OfflineOnly)
            {
                if (request.Routing.AllowCloudEgress ||
                    (request.Routing.ExplicitProviderId is { } explicitProvider &&
                     explicitProvider.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase)))
                {
                    return Refused(
                        "tapal_local_only_route_conflict",
                        "Offline-only AI text transform routing cannot specify a cloud provider.");
                }

                if (_localExecutionEvidenceSource is not null)
                {
                    var evidence = await _localExecutionEvidenceSource.CaptureAsync(ct).ConfigureAwait(false);
                    var validation = evidence.EvaluateLocalOnlyEntry(
                        _timeProvider.GetUtcNow(),
                        _localExecutionEvidenceSource.CurrentPolicyGeneration,
                        _localExecutionEvidenceSource.ExpectedProviderInstanceId);
                    if (!validation.IsAllowed)
                    {
                        return Refused(
                            validation.ErrorCode ?? "tapal_local_execution_refused",
                            validation.ErrorMessage ?? "Local-only AI text transform execution was refused.");
                    }
                }
            }

            var effectiveRequest = wantsCloud && !request.Routing.RequireSystem1PiiGuard
                ? request with { Routing = request.Routing with { RequireSystem1PiiGuard = true } }
                : request;

            var result = await _innerClient.TransformTextAsync(effectiveRequest, ct).ConfigureAwait(false);
            if (request.Routing.Mode == AiExecutionRoutingMode.OfflineOnly &&
                result.Succeeded &&
                result.ExecutedBackend != AiBackendKind.LocalAvaCore)
            {
                return Refused(
                    "tapal_local_only_backend_violation",
                    "Offline-only text transform refused a non-local backend execution result.");
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled("cancelled", "Transform operation was cancelled.");
        }
    }

    private static bool RequestsCloudCapability(AiRoutingPolicy routing) =>
        routing.AllowCloudEgress ||
        routing.Mode is AiExecutionRoutingMode.CloudFallback or AiExecutionRoutingMode.HybridWithPiiGuard ||
        (routing.Mode == AiExecutionRoutingMode.ExplicitModel &&
         routing.ExplicitProviderId is { } providerId &&
         providerId.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase));

    private static AiTextTransformResult Refused(string errorCode, string message) =>
        new(
            Succeeded: false,
            WasCancelled: false,
            TransformedText: string.Empty,
            ExecutedBackend: AiBackendKind.Unknown,
            ModelProvenance: null,
            Usage: null,
            SafetyDecision: null,
            Disclosure: new AiTextTransformDisclosure(
                AiBackendKind.Unknown,
                IsStatelessSingleShot: true,
                UsedRedactedInput: false,
                CloudEgressOccurred: false,
                Summary: message),
            ErrorCode: errorCode,
            ErrorMessage: message);

    private static AiTextTransformResult Cancelled(string errorCode, string message) =>
        new(
            Succeeded: false,
            WasCancelled: true,
            TransformedText: string.Empty,
            ExecutedBackend: AiBackendKind.Unknown,
            ModelProvenance: null,
            Usage: null,
            SafetyDecision: null,
            Disclosure: new AiTextTransformDisclosure(
                AiBackendKind.Unknown,
                IsStatelessSingleShot: true,
                UsedRedactedInput: false,
                CloudEgressOccurred: false,
                Summary: message),
            ErrorCode: errorCode,
            ErrorMessage: message);
}
