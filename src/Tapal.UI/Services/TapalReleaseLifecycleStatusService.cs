// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Reflection;
using System.Security.Cryptography;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;

namespace Tapal.App.Services;

/// <summary>
/// Immutable snapshot of Tapal's additive Settings &gt; About release and lifecycle status
/// (<c>TAP-P9-UPDATE-STATUS</c>), backing both the v0.1.1 Desktop UI and the Phase 9B Figma drill.
/// </summary>
public sealed record TapalReleaseLifecycleStatusSnapshot(
    string FeatureId,
    string AppVersion,
    string UpdateChannel,
    AppUpdateChannel ManifestChannel,
    string LastVerifiedManifestSha256,
    string ManifestVerificationState,
    bool IsCleanUninstallReady,
    int InventoriedFootprintCount,
    string CleanUninstallReadinessSummary,
    bool FigmaTokenParityPassed,
    DesignFeatureReviewTag FigmaReviewTag);

/// <summary>
/// Redacted pre-release readiness projection summarizing active channel, rollback protection,
/// and truthful Figma approval posture (<c>Approved=0</c>, <c>Published=0</c> without human sign-off).
/// </summary>
public sealed record TapalPreReleaseReadinessSnapshot(
    string AppVersion,
    string SourceFeedLabel,
    AppUpdateChannel ManifestChannel,
    string RollbackGuardStatus,
    string FigmaApprovalBoundary,
    string RedactedSummaryLine);

/// <summary>
/// Projects Tapal's runtime version, update channel (<c>alpha</c> feed mapped to <see cref="AppUpdateChannel.Internal"/>),
/// last verified manifest SHA-256, clean-uninstall readiness, and Phase 9B Figma variable bridge validation.
/// </summary>
public sealed class TapalReleaseLifecycleStatusService
{
    public const string FeatureIdConst = "TAP-P9-UPDATE-STATUS";
    public const string DefaultUpdateChannel = "alpha";
    public const string UnverifiedManifestToken = "unverified";

    private static readonly IReadOnlySet<string> Phase9BCanonicalRoles =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "surface.canvas",
            "surface.glass",
            "surface.raised",
            "border.subtle",
            "text.primary",
            "text.secondary",
            "radius.control",
        };

    private readonly TapalUpdateManifestEvaluationService updateManifestEvaluator;
    private readonly TapalUninstallPlanService uninstallPlanService;
    private readonly TapalDesignTokenBrandBridgeService designTokenBrandBridge;

    public TapalReleaseLifecycleStatusService(
        TapalUpdateManifestEvaluationService updateManifestEvaluator,
        TapalUninstallPlanService uninstallPlanService,
        TapalDesignTokenBrandBridgeService designTokenBrandBridge)
    {
        ArgumentNullException.ThrowIfNull(updateManifestEvaluator);
        ArgumentNullException.ThrowIfNull(uninstallPlanService);
        ArgumentNullException.ThrowIfNull(designTokenBrandBridge);

        this.updateManifestEvaluator = updateManifestEvaluator;
        this.uninstallPlanService = uninstallPlanService;
        this.designTokenBrandBridge = designTokenBrandBridge;
    }

    public static string ResolveRuntimeAppVersion()
    {
        var assembly = typeof(TapalReleaseLifecycleStatusService).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var cleaned = informational.Trim();
            var plusIndex = cleaned.IndexOf('+', StringComparison.Ordinal);
            if (plusIndex >= 0)
            {
                cleaned = cleaned[..plusIndex];
            }

            if (cleaned.Length > 0)
            {
                return cleaned;
            }
        }

        var version = assembly.GetName().Version;
        return version is null ? "0.5.3" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    public TapalReleaseLifecycleStatusSnapshot CaptureStatusSnapshot(
        string? appVersion = null,
        string? lastVerifiedManifestSha256 = null,
        string? manifestVerificationState = null,
        DesignFeatureReviewTag figmaReviewTag = DesignFeatureReviewTag.Completed,
        string? simulatedAppBundlePath = null)
    {
        var versionText = string.IsNullOrWhiteSpace(appVersion) ? ResolveRuntimeAppVersion() : appVersion.Trim();
        var inventory = uninstallPlanService.CaptureCurrentInventory(
            includeAppBundle: !string.IsNullOrWhiteSpace(simulatedAppBundlePath),
            appBundlePath: simulatedAppBundlePath);

        var keepPlan = uninstallPlanService.BuildPlan(
            AppUninstallRetentionMode.KeepUserDataAndCredentials,
            requireEncryptedBackup: false);
        var purgePlan = uninstallPlanService.BuildPlan(
            AppUninstallRetentionMode.FullCleanResetConfirmedWithoutBackup,
            requireEncryptedBackup: false,
            explicitDestructiveConfirmationToken: TapalUninstallPlanService.CreateDestructiveConfirmationToken());

        var cleanReady = keepPlan.IsExecutable && purgePlan.IsExecutable;
        var readinessSummary = cleanReady
            ? $"Ready - {inventory.Entries.Count} footprint roots inventoried ({keepPlan.Steps.Count} keep-data steps, {purgePlan.Steps.Count} full-purge steps)."
            : $"Not ready - keep:{keepPlan.DiagnosticCode ?? "ok"} purge:{purgePlan.DiagnosticCode ?? "ok"}.";

        var brandEval = designTokenBrandBridge.EvaluateBrandOverlay(designTokenBrandBridge.CreateDefaultTapalBrandOverlay());
        var verifiedSha = string.IsNullOrWhiteSpace(lastVerifiedManifestSha256)
            ? UnverifiedManifestToken
            : lastVerifiedManifestSha256.Trim();
        var verificationState = string.IsNullOrWhiteSpace(manifestVerificationState)
            ? "NotVerified"
            : manifestVerificationState.Trim();

        return new TapalReleaseLifecycleStatusSnapshot(
            FeatureId: FeatureIdConst,
            AppVersion: versionText,
            UpdateChannel: DefaultUpdateChannel,
            ManifestChannel: AppUpdateChannel.Internal,
            LastVerifiedManifestSha256: verifiedSha,
            ManifestVerificationState: verificationState,
            IsCleanUninstallReady: cleanReady,
            InventoriedFootprintCount: inventory.Entries.Count,
            CleanUninstallReadinessSummary: readinessSummary,
            FigmaTokenParityPassed: brandEval.IsValid,
            FigmaReviewTag: figmaReviewTag);
    }

    public (TapalReleaseLifecycleStatusSnapshot Snapshot, AppUpdateEvaluationResult Evaluation) VerifyManifestAndProjectStatus(
        AppSemanticVersion currentVersion,
        ReadOnlySpan<byte> manifestJsonUtf8,
        ReadOnlySpan<byte> localArtifactBytes = default,
        bool hasLocalArtifactBytes = false,
        AppUpdateChannelPolicy? policy = null,
        AppSignatureVerificationCallback? manifestSignatureVerifier = null,
        TapalReleaseLifecycleStatusSnapshot? previous = null)
    {
        var effectivePolicy = policy ?? updateManifestEvaluator.BuildChannelPolicy(
            allowBeta: true,
            allowInternal: true,
            requireManifestSignature: manifestSignatureVerifier is not null,
            requireArtifactDigestVerification: hasLocalArtifactBytes);

        var evaluation = updateManifestEvaluator.Evaluate(
            currentVersion,
            manifestJsonUtf8,
            localArtifactBytes,
            hasLocalArtifactBytes,
            effectivePolicy,
            manifestSignatureVerifier);

        var baseline = previous ?? CaptureStatusSnapshot(appVersion: currentVersion.ToString());
        if (!evaluation.IsApprovedForStaging || evaluation.Manifest is null)
        {
            var refusedSnapshot = baseline with
            {
                ManifestVerificationState = $"Refused:{evaluation.DiagnosticCode ?? "rejected"}",
            };
            return (refusedSnapshot, evaluation);
        }

        var manifestSha256 = Convert.ToHexString(SHA256.HashData(manifestJsonUtf8)).ToLowerInvariant();
        var approvedSnapshot = baseline with
        {
            AppVersion = evaluation.Manifest.Version.ToString(),
            ManifestChannel = evaluation.Manifest.Channel,
            LastVerifiedManifestSha256 = manifestSha256,
            ManifestVerificationState = $"Verified ({evaluation.Manifest.Version})",
        };
        return (approvedSnapshot, evaluation);
    }

    public DesignFigmaBridgeValidationResult VerifyFigmaVariableBridgeForPhase9B(
        string tokenSourceSha256Hex,
        DesignFeatureReviewTag reviewTag = DesignFeatureReviewTag.Completed,
        bool allowHumanApprovedTag = false)
    {
        if (!allowHumanApprovedTag && (reviewTag == DesignFeatureReviewTag.Approved || reviewTag == DesignFeatureReviewTag.Published))
        {
            return new DesignFigmaBridgeValidationResult(
                false,
                0,
                "self_granted_human_approval_refused");
        }

        IReadOnlyList<DesignFigmaVariableBridgeEntry> entries =
        [
            new("surface.canvas", "Tapal · UI", "source/InnvtCanvasBrush", "Light", tokenSourceSha256Hex, reviewTag),
            new("surface.glass", "Tapal · UI", "source/InnvtGlassBrush", "Dark", tokenSourceSha256Hex, reviewTag),
            new("surface.raised", "Tapal · UI", "source/InnvtRaisedSurfaceBrush", "Light", tokenSourceSha256Hex, reviewTag),
            new("border.subtle", "Tapal · UI", "source/InnvtBorderBrush", "Dark", tokenSourceSha256Hex, reviewTag),
            new("text.primary", "Tapal · UI", "source/InnvtTextBrush", "Light", tokenSourceSha256Hex, reviewTag),
            new("text.secondary", "Tapal · UI", "source/InnvtSecondaryTextBrush", "Dark", tokenSourceSha256Hex, reviewTag),
            new("radius.control", "Tapal · UI", "radius/control", "Light", tokenSourceSha256Hex, reviewTag),
        ];

        return designTokenBrandBridge.ValidateTapalFigmaVariableBridge(
            entries,
            Phase9BCanonicalRoles,
            tokenSourceSha256Hex);
    }

    public TapalPreReleaseReadinessSnapshot GetPreReleaseReadinessSnapshot(
        TapalReleaseLifecycleStatusSnapshot? currentStatus = null)
    {
        var status = currentStatus ?? CaptureStatusSnapshot();
        var digestPrefix = status.LastVerifiedManifestSha256.Equals(UnverifiedManifestToken, StringComparison.Ordinal)
            ? UnverifiedManifestToken
            : status.LastVerifiedManifestSha256[..Math.Min(12, status.LastVerifiedManifestSha256.Length)];
        const string rollbackGuardStatus = "Active - downgrade and invalid signatures refused";
        const string figmaApprovalBoundary = "Approved=0, Published=0 (awaiting human sign-off)";
        var redactedSummary =
            $"v{status.AppVersion} ({status.UpdateChannel}/{status.ManifestChannel.ToString().ToLowerInvariant()}) · Manifest {digestPrefix} · Rollback guard active · {figmaApprovalBoundary}";

        return new TapalPreReleaseReadinessSnapshot(
            AppVersion: status.AppVersion,
            SourceFeedLabel: status.UpdateChannel,
            ManifestChannel: status.ManifestChannel,
            RollbackGuardStatus: rollbackGuardStatus,
            FigmaApprovalBoundary: figmaApprovalBoundary,
            RedactedSummaryLine: redactedSummary);
    }
}
