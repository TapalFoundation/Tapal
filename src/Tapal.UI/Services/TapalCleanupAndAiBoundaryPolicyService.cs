// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Tapal.App.Services;

public enum CleanupPathClassification
{
    RebuildableArtifact,
    ProtectedUserData,
    ProtectedEvidenceOrPackage,
    ProtectedSourceOrWorkspace,
    UnknownProtected,
}

public sealed record CleanupPathDecision(
    string RelativeOrNormalizedPath,
    CleanupPathClassification Classification,
    bool IsEligibleForCleanup,
    string Reason);

public sealed record LegacyModelReferenceDisposition(
    string ReferenceId,
    bool PreservedReadOnlyForHistory,
    bool CanTraverseOrReadWeights,
    bool CanExecuteInApp,
    bool CanDeleteUserFiles,
    string RoutingTarget);

public sealed record OsLocalEnrichmentCapabilityDisclosure(
    string ApiOrProviderName,
    string Purpose,
    string Version,
    string LanguageCoverage,
    string HardwareAvailability,
    IReadOnlyList<string> RequiredPermissions,
    string OfflineAndResourceLimits,
    bool CanDisableOrRevoke,
    string OsInstallOrUpdatePath,
    bool AppOwnsWeightsOrRuntime,
    bool NormalMailRemainsUsableWithoutAi,
    bool SilentlySwitchesToServerOrCloud);

public sealed record DomainStrictnessEvaluation(
    bool IsAdmitted,
    bool UsedExplicitMissingDateSentinel,
    bool HasOwnerBoundIdentity,
    string? NormalizedIdentity,
    string? RefusalReason);

/// <summary>
/// Enforces non-destructive cleanup exclusion boundaries (<c>L891</c>, <c>L3127</c>),
/// protecting user profiles, databases/WAL/SHM, key material, attachments, recovery drafts,
/// backups, migration originals, release evidence, and node_modules while permitting only rebuildable outputs.
/// </summary>
public sealed class TapalCleanupExclusionsPolicyService
{
    private static readonly string[] ProtectedExtensions =
    [
        ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite-wal", ".sqlite-shm",
        ".key", ".keychain", ".pfx", ".p12", ".pem", ".eml", ".mbox", ".ics", ".vcf",
    ];

    private static readonly string[] ProtectedPathMarkers =
    [
        "profiles", "recovery", "drafts", "backups", "migrations", "migration-originals",
        "attachments", "blobs", "ReleaseEvidence", "Archive", "Brand", "Logo",
        "Deployment", "artifacts/packages", "node_modules", ".git",
    ];

    private static readonly string[] RebuildableDirectoryMarkers =
    [
        "bin", "obj", "TestResults", ".artifacts",
    ];

    public CleanupPathDecision ClassifyPath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        var normalized = relativePath.Replace('\\', '/').Trim();
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var ext = Path.GetExtension(normalized);

        if (ProtectedExtensions.Any(e => string.Equals(e, ext, StringComparison.OrdinalIgnoreCase)))
        {
            return new(normalized, CleanupPathClassification.ProtectedUserData, false, "protected_user_data_extension");
        }

        if (segments.Any(s => ProtectedPathMarkers.Contains(s, StringComparer.OrdinalIgnoreCase)) ||
            ProtectedPathMarkers.Any(m => normalized.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            var isEvidence = normalized.Contains("ReleaseEvidence", StringComparison.OrdinalIgnoreCase) ||
                             normalized.Contains("artifacts/packages", StringComparison.OrdinalIgnoreCase);
            return new(
                normalized,
                isEvidence ? CleanupPathClassification.ProtectedEvidenceOrPackage : CleanupPathClassification.ProtectedUserData,
                false,
                "protected_boundary_match");
        }

        if (segments.Any(s => RebuildableDirectoryMarkers.Contains(s, StringComparer.Ordinal)))
        {
            return new(normalized, CleanupPathClassification.RebuildableArtifact, true, "rebuildable_build_output");
        }

        return new(normalized, CleanupPathClassification.ProtectedSourceOrWorkspace, false, "non_rebuildable_default_protected");
    }

    public IReadOnlyList<CleanupPathDecision> FilterEligibleCleanupPaths(IEnumerable<string> candidateRelativePaths)
    {
        ArgumentNullException.ThrowIfNull(candidateRelativePaths);
        return candidateRelativePaths
            .Select(ClassifyPath)
            .ToArray();
    }

    public bool ShouldPreserveUserDataOnUninstall(bool explicitPurgeAllTokenVerified) =>
        !explicitPurgeAllTokenVerified;
}

/// <summary>
/// Retires legacy picked local-model workflows under OS-or-Server AI policy (<c>L2124</c>),
/// preserving historical unresolved metadata read-only with zero file traversal, copy, weight reads, or deletion.
/// </summary>
public sealed class TapalLegacyModelRetirementPolicyService
{
    public LegacyModelReferenceDisposition EvaluateLegacyReference(
        string referenceId,
        bool isRetiredLocalPickerRoute)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(referenceId);
        return new(
            ReferenceId: referenceId.Trim(),
            PreservedReadOnlyForHistory: true,
            CanTraverseOrReadWeights: false,
            CanExecuteInApp: false,
            CanDeleteUserFiles: false,
            RoutingTarget: isRetiredLocalPickerRoute
                ? "OS-provided local model API or opt-in private Tapal gateway"
                : "Opt-in private Tapal gateway");
    }
}

/// <summary>
/// Provides explicit CMP-009 capability, privacy, hardware, and permission disclosures for optional
/// OS-provided local enrichment with zero App-owned weights or runtime (<c>L3664</c>, <c>L3663</c>).
/// </summary>
public sealed class TapalOsLocalEnrichmentDisclosureService
{
    public OsLocalEnrichmentCapabilityDisclosure BuildDisclosure(
        string osPlatform,
        bool isHardwareSupported,
        bool isPermissionGranted)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(osPlatform);
        var platform = osPlatform.Trim();
        var (api, installPath) = platform switch
        {
            "macOS" => ("OS-provided Foundation Models / Apple Intelligence (managed by macOS)", "System Settings > Apple Intelligence & Siri"),
            "iOS" => ("OS-provided Foundation Models / Apple Intelligence (managed by iOS)", "Settings > Apple Intelligence & Siri"),
            "Android" => ("OS-provided Gemini Nano / AICore (managed by Android System)", "Android System AICore Settings"),
            "Windows" => ("OS-provided Windows Copilot Runtime (managed by Windows)", "Windows Settings > System > AI Components"),
            _ => ("Unsupported OS local model provider", "Not available on this host"),
        };

        return new(
            ApiOrProviderName: api,
            Purpose: "Optional local triage, summarization, and draft assistance when explicitly enabled by the user.",
            Version: "os-managed",
            LanguageCoverage: "Determined by installed OS system language packs.",
            HardwareAvailability: isHardwareSupported ? "Supported on current device" : "Unavailable on current device; normal mail remains active",
            RequiredPermissions: isPermissionGranted ? ["LocalOsAiOptIn (Granted)"] : ["LocalOsAiOptIn (Not Granted)"],
            OfflineAndResourceLimits: "Bounded per-turn token budget; zero App-hosted weights or background training.",
            CanDisableOrRevoke: true,
            OsInstallOrUpdatePath: installPath,
            AppOwnsWeightsOrRuntime: false,
            NormalMailRemainsUsableWithoutAi: true,
            SilentlySwitchesToServerOrCloud: false);
    }
}

/// <summary>
/// Enforces Tapal.Domain strictness boundaries for bounded MIME parsing (no UtcNow date fabrication),
/// owner-bound MCP invite identity, DAV object strictness, and exact mailbox normalization (<c>L2247</c>).
/// </summary>
public sealed class TapalDomainStrictnessBoundaryService
{
    public const int MaximumMimeHeaderBytes = 64 * 1024;
    public const int MaximumMimePayloadBytes = 64 * 1024 * 1024;

    public DomainStrictnessEvaluation ValidateMimeMessageEnvelope(
        int headerBytes,
        long payloadBytes,
        bool hasExplicitDateHeader,
        DateTimeOffset? parsedDateUtc)
    {
        if (headerBytes <= 0 || headerBytes > MaximumMimeHeaderBytes)
        {
            return new(false, !hasExplicitDateHeader, false, null, "mime_header_bounds_exceeded");
        }

        if (payloadBytes < 0 || payloadBytes > MaximumMimePayloadBytes)
        {
            return new(false, !hasExplicitDateHeader, false, null, "mime_payload_bounds_exceeded");
        }

        var usedMissingDateSentinel = !hasExplicitDateHeader || parsedDateUtc is null;
        return new(true, usedMissingDateSentinel, true, null, null);
    }

    public DomainStrictnessEvaluation ValidateOwnerBoundMcpInvite(
        string? accountId,
        string? accountIncarnationId,
        string? mimePartKey,
        string? attendeeAddress)
    {
        if (string.IsNullOrWhiteSpace(accountId) ||
            string.IsNullOrWhiteSpace(accountIncarnationId) ||
            string.IsNullOrWhiteSpace(mimePartKey) ||
            string.IsNullOrWhiteSpace(attendeeAddress) ||
            !attendeeAddress.Contains('@', StringComparison.Ordinal))
        {
            return new(false, false, false, null, "missing_owner_bound_invite_identity");
        }

        var normalized = attendeeAddress.Trim().ToLowerInvariant();
        return new(true, false, true, normalized, null);
    }

    public DomainStrictnessEvaluation ValidateDavReportBoundary(
        bool hasComplete207Response,
        string? ownerAccountId,
        bool hasCollectionCompatibility)
    {
        if (!hasComplete207Response || string.IsNullOrWhiteSpace(ownerAccountId) || !hasCollectionCompatibility)
        {
            return new(false, false, !string.IsNullOrWhiteSpace(ownerAccountId), null, "dav_report_or_collection_unverified");
        }

        return new(true, false, true, ownerAccountId.Trim(), null);
    }
}
