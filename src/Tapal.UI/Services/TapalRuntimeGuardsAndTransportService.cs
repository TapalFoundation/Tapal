// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Tapal.App.Services;

public sealed record DesignPreviewLifecycleReceipt(
    bool IsDisposedCleanly,
    bool RetainedAfterWindowClose,
    string SurfaceMode);

public sealed record ProviderMimeMemoryBudgetVerdict(
    bool IsAdmitted,
    long SingleMessageBytes,
    long ConcurrentInflightsTotalBytes,
    bool PreservedOversizePartialOutcome,
    string? RefusalReason);

public sealed record DirectMboxWireCustodyVerdict(
    string VariantName,
    bool IsOriginalPreContainerWireArchive,
    bool UsesDecodedProjectionFingerprintOnly,
    string DisclosureSummary);

public sealed record LoopbackMcpTransportScopeVerdict(
    bool IsRequestAdmitted,
    string NormalizedEndpointPath,
    bool HasEmptyQueryString,
    bool HostAndOriginValidated,
    string ConformanceClassification,
    string? RefusalReason);

/// <summary>
/// Owns design-preview ViewModel retirement (<c>L1664</c>), cross-provider raw-fetch & concurrent MIME
/// memory budget (<c>L1837</c>), direct-MBOX wire custody disclosure (<c>L1839</c>), MCP descriptor
/// policy fidelity (<c>L1861</c>), and loopback /mcp/ transport classification (<c>L1877</c>).
/// </summary>
public sealed class TapalRuntimeGuardsAndTransportService
{
    public const long MaxSingleMimePayloadBytes = 64L * 1024 * 1024;
    public const long MaxConcurrentMimePoolBytes = 128L * 1024 * 1024;

    public DesignPreviewLifecycleReceipt EvaluateDesignPreviewRetirement(
        bool isDesignTimePreview,
        bool viewDetached,
        bool viewModelDisposed)
    {
        var clean = !isDesignTimePreview || (viewDetached && viewModelDisposed);
        return new(clean, !clean, isDesignTimePreview ? "DesignTimePreview" : "LiveRuntime");
    }

    public ProviderMimeMemoryBudgetVerdict AdmitConcurrentMimeFetch(
        long singleMessageBytes,
        long currentInflightBytesAcrossProviders)
    {
        if (singleMessageBytes < 0 || singleMessageBytes > MaxSingleMimePayloadBytes)
        {
            return new(false, singleMessageBytes, currentInflightBytesAcrossProviders, true, "single_mime_payload_exceeds_64mib");
        }

        var nextTotal = currentInflightBytesAcrossProviders + singleMessageBytes;
        if (nextTotal > MaxConcurrentMimePoolBytes)
        {
            return new(false, singleMessageBytes, nextTotal, true, "concurrent_provider_mime_pool_budget_exceeded");
        }

        return new(true, singleMessageBytes, nextTotal, true, null);
    }

    public DirectMboxWireCustodyVerdict ClassifyDirectMboxVariant(string mboxVariant)
    {
        var normalized = (mboxVariant ?? string.Empty).Trim().ToLowerInvariant();
        return normalized switch
        {
            "mboxrd" or "mboxo" or "thunderbird" => new(
                normalized,
                IsOriginalPreContainerWireArchive: false,
                UsesDecodedProjectionFingerprintOnly: false,
                $"{normalized} projection preserves container escaping distinctions without claiming raw pre-container wire archive equivalence."),
            _ => new(
                normalized,
                IsOriginalPreContainerWireArchive: false,
                UsesDecodedProjectionFingerprintOnly: true,
                "Conservative local projection held until exact wire framing is verified."),
        };
    }

    public bool IsMcpDescriptorSafeForDiscovery(
        bool hasGrantForTool,
        bool optionalServiceEnabled,
        bool isObsoleteStub,
        bool isBulkDeleteWithReadPreview)
    {
        if (!hasGrantForTool || isObsoleteStub)
        {
            return false;
        }

        return optionalServiceEnabled || isBulkDeleteWithReadPreview;
    }

    public LoopbackMcpTransportScopeVerdict EvaluateLoopbackMcpRequest(
        string? rawPathAndQuery,
        bool isLoopbackHost,
        bool isAllowedOriginOrAbsent)
    {
        var raw = rawPathAndQuery ?? string.Empty;
        var qIndex = raw.IndexOf('?', StringComparison.Ordinal);
        var pathOnly = qIndex >= 0 ? raw[..qIndex] : raw;
        var queryOnly = qIndex >= 0 ? raw[(qIndex + 1)..] : string.Empty;

        const string expectedPath = "/mcp/";
        if (!isLoopbackHost || !isAllowedOriginOrAbsent)
        {
            return new(false, pathOnly, string.IsNullOrEmpty(queryOnly), false,
                "Narrow authenticated local loopback JSON-RPC transport (not full remote MCP 2025-06-18 SSE)",
                "invalid_host_or_origin");
        }

        if (!string.Equals(pathOnly, expectedPath, StringComparison.Ordinal) || !string.IsNullOrEmpty(queryOnly))
        {
            return new(false, pathOnly, string.IsNullOrEmpty(queryOnly), true,
                "Narrow authenticated local loopback JSON-RPC transport (not full remote MCP 2025-06-18 SSE)",
                "non_exact_mcp_path_or_nonempty_query");
        }

        return new(true, expectedPath, true, true,
            "Narrow authenticated local loopback JSON-RPC transport (not full remote MCP 2025-06-18 SSE)",
            null);
    }
}
