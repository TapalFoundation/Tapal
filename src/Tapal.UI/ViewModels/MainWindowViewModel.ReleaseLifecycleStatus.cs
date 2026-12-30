// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalReleaseLifecycleStatusService? releaseLifecycleStatusService;
    private TapalReleaseLifecycleStatusSnapshot? releaseLifecycleStatusSnapshot;

    internal TapalReleaseLifecycleStatusService ReleaseLifecycleStatus =>
        releaseLifecycleStatusService ??= new TapalReleaseLifecycleStatusService(
            new TapalUpdateManifestEvaluationService(),
            new TapalUninstallPlanService(platformServices),
            DesignTokenBrandBridge);

    public TapalReleaseLifecycleStatusSnapshot CurrentReleaseLifecycleStatus =>
        releaseLifecycleStatusSnapshot ??= ReleaseLifecycleStatus.CaptureStatusSnapshot();

    public string ReleaseLifecycleFeatureId => TapalReleaseLifecycleStatusService.FeatureIdConst;

    public string ReleaseLifecycleAppVersion => CurrentReleaseLifecycleStatus.AppVersion;

    public string ReleaseLifecycleUpdateChannel =>
        $"{CurrentReleaseLifecycleStatus.UpdateChannel} (manifest feed: {CurrentReleaseLifecycleStatus.ManifestChannel.ToString().ToLowerInvariant()})";

    public string ReleaseLifecycleLastVerifiedManifestSha256 =>
        $"{CurrentReleaseLifecycleStatus.ManifestVerificationState} · {CurrentReleaseLifecycleStatus.LastVerifiedManifestSha256}";

    public string ReleaseLifecycleUninstallReadiness => CurrentReleaseLifecycleStatus.CleanUninstallReadinessSummary;

    public string ReleaseLifecycleStatusSummary =>
        $"Version {ReleaseLifecycleAppVersion} · {ReleaseLifecycleUpdateChannel} · Clean uninstall: {(CurrentReleaseLifecycleStatus.IsCleanUninstallReady ? "Ready" : "Blocked")}";

    public TapalPreReleaseReadinessSnapshot PreReleaseReadinessSnapshot =>
        ReleaseLifecycleStatus.GetPreReleaseReadinessSnapshot(CurrentReleaseLifecycleStatus);

    public string PreReleaseReadinessCaption => PreReleaseReadinessSnapshot.RedactedSummaryLine;

    public AppUpdateEvaluationResult ApplyVerifiedReleaseManifest(
        AppSemanticVersion currentVersion,
        ReadOnlySpan<byte> manifestJsonUtf8,
        ReadOnlySpan<byte> localArtifactBytes = default,
        bool hasLocalArtifactBytes = false,
        AppUpdateChannelPolicy? policy = null,
        AppSignatureVerificationCallback? manifestSignatureVerifier = null)
    {
        var previous = CurrentReleaseLifecycleStatus;
        var (updated, evaluation) = ReleaseLifecycleStatus.VerifyManifestAndProjectStatus(
            currentVersion,
            manifestJsonUtf8,
            localArtifactBytes,
            hasLocalArtifactBytes,
            policy,
            manifestSignatureVerifier,
            previous);

        releaseLifecycleStatusSnapshot = updated;
        NotifyReleaseLifecycleStatusChanged();
        return evaluation;
    }

    private void NotifyReleaseLifecycleStatusChanged()
    {
        OnPropertyChanged(nameof(CurrentReleaseLifecycleStatus));
        OnPropertyChanged(nameof(ReleaseLifecycleAppVersion));
        OnPropertyChanged(nameof(ReleaseLifecycleUpdateChannel));
        OnPropertyChanged(nameof(ReleaseLifecycleLastVerifiedManifestSha256));
        OnPropertyChanged(nameof(ReleaseLifecycleUninstallReadiness));
        OnPropertyChanged(nameof(ReleaseLifecycleStatusSummary));
        OnPropertyChanged(nameof(PreReleaseReadinessSnapshot));
        OnPropertyChanged(nameof(PreReleaseReadinessCaption));
    }
}
