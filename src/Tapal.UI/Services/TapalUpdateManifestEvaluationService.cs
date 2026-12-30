// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Lifecycle;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer service for Innvt Framework's fail-closed <see cref="IAppUpdateManifestEvaluator"/> (Wave 12E).
/// Enforces Tapal application identity, signed manifest verification, rollback prevention, and channel policies.
/// </summary>
public sealed class TapalUpdateManifestEvaluationService
{
    public const string DefaultAppId = "tapal";
    public const string DefaultTargetRuntimeIdentifier = "osx-arm64";

    private readonly IAppUpdateManifestEvaluator evaluator;

    public TapalUpdateManifestEvaluationService(IAppUpdateManifestEvaluator? evaluator = null)
    {
        this.evaluator = evaluator ?? new AppUpdateManifestEvaluator();
    }

    public AppUpdateChannelPolicy BuildChannelPolicy(
        string? targetRuntimeIdentifier = null,
        bool allowBeta = false,
        bool allowInternal = false,
        bool requireManifestSignature = true,
        bool requireArtifactSignature = false,
        bool requireArtifactDigestVerification = true,
        bool allowDowngrade = false,
        IReadOnlyList<string>? trustedKeyIds = null)
    {
        var channels = new List<AppUpdateChannel>(3) { AppUpdateChannel.Stable };
        if (allowBeta)
        {
            channels.Add(AppUpdateChannel.Beta);
        }

        if (allowInternal)
        {
            channels.Add(AppUpdateChannel.Internal);
        }

        var rid = string.IsNullOrWhiteSpace(targetRuntimeIdentifier)
            ? DefaultTargetRuntimeIdentifier
            : targetRuntimeIdentifier.Trim();

        return new AppUpdateChannelPolicy(
            ExpectedAppId: DefaultAppId,
            TargetRuntimeIdentifier: rid,
            AllowedChannels: channels.AsReadOnly(),
            AllowPreRelease: allowBeta || allowInternal,
            RequireManifestSignature: requireManifestSignature,
            RequireArtifactSignature: requireArtifactSignature,
            RequireArtifactDigestVerification: requireArtifactDigestVerification,
            AllowDowngrade: allowDowngrade,
            TrustedKeyIds: trustedKeyIds);
    }

    public bool TryParseManifest(
        ReadOnlySpan<byte> manifestJsonUtf8,
        out AppReleaseManifest? manifest,
        out string? errorCode) =>
        evaluator.TryParseManifest(manifestJsonUtf8, out manifest, out errorCode);

    public AppUpdateEvaluationResult Evaluate(
        AppSemanticVersion currentVersion,
        ReadOnlySpan<byte> manifestJsonUtf8,
        ReadOnlySpan<byte> localArtifactBytes = default,
        bool hasLocalArtifactBytes = false,
        AppUpdateChannelPolicy? policy = null,
        AppSignatureVerificationCallback? manifestSignatureVerifier = null,
        AppSignatureVerificationCallback? artifactSignatureVerifier = null)
    {
        var effectivePolicy = policy ?? BuildChannelPolicy();
        return evaluator.Evaluate(
            currentVersion,
            effectivePolicy,
            manifestJsonUtf8,
            localArtifactBytes,
            hasLocalArtifactBytes,
            manifestSignatureVerifier,
            artifactSignatureVerifier);
    }

    public AppUpdateEvaluationResult EvaluateStream(
        AppSemanticVersion currentVersion,
        ReadOnlySpan<byte> manifestJsonUtf8,
        Stream? localArtifactStream,
        AppUpdateChannelPolicy? policy = null,
        AppSignatureVerificationCallback? manifestSignatureVerifier = null,
        AppSignatureVerificationCallback? artifactSignatureVerifier = null)
    {
        var effectivePolicy = policy ?? BuildChannelPolicy();
        return evaluator.EvaluateStream(
            currentVersion,
            effectivePolicy,
            manifestJsonUtf8,
            localArtifactStream,
            manifestSignatureVerifier,
            artifactSignatureVerifier);
    }

    public AppPreTransitionGateRequest BuildTapalPreTransitionGateRequest(
        AppLifecycleTransitionKind transitionKind,
        AppSemanticVersion currentVersion,
        AppSemanticVersion targetVersion,
        AppWorkDrainStatus workDrainStatus,
        int unresolvedFormRecoveryCount,
        bool hasUnknownHeldOutcomes,
        AppPreTransitionSnapshotProof? snapshotProof,
        bool preservePostUpgradeCredentialRotations = true,
        bool explicitAuthenticatedHistoricalPinRestore = false) =>
        new(
            AppId: DefaultAppId,
            TransitionKind: transitionKind,
            CurrentVersion: currentVersion,
            TargetVersion: targetVersion,
            WorkDrainStatus: workDrainStatus,
            UnresolvedFormRecoveryCount: unresolvedFormRecoveryCount,
            HasUnknownHeldOutcomes: hasUnknownHeldOutcomes,
            SnapshotProof: snapshotProof,
            PreservePostUpgradeCredentialRotations: preservePostUpgradeCredentialRotations,
            ExplicitAuthenticatedHistoricalPinRestore: explicitAuthenticatedHistoricalPinRestore);

    public AppPreTransitionGateVerdict EvaluatePreTransitionGate(AppPreTransitionGateRequest? request) =>
        AppLifecycleTransitionCoordinator.EvaluatePreTransitionGate(request);

    public AppReleaseRollbackVerdict EvaluateReleaseRollback(AppReleaseRollbackRequest? request) =>
        AppLifecycleTransitionCoordinator.EvaluateRollback(request);
}
