// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Core.Storage;

namespace Tapal.App.Services;

public enum TapalAttachmentHandoffActionKind
{
    Preview = 0,
    SaveCopy = 1,
    ExternalOpen = 2
}

public enum TapalAttachmentScanDisposition
{
    NotRequested = 0,
    UnavailableFailClosed = 1,
    ScanFailedHold = 2,
    HostileReceiverRefused = 3,
    PassedPolicyGate = 4
}

public sealed record TapalRetainedFileDispatchAudit(
    TapalAttachmentHandoffActionKind ActionKind,
    RetainedFilePlatformKind Platform,
    TapalAttachmentScanDisposition ScanDisposition,
    RetainedFilePlatformDispatchVerdict PlatformVerdict,
    bool PreservesPreviewSaveOpenDistinction,
    string DisclosureSummary);

/// <summary>
/// Tapal consumer adapter for Innvt Framework's <see cref="IRetainedFileHandoffCoordinator"/> (Wave 12D)
/// and <see cref="RetainedFilePlatformAdapterPolicy"/> (Wave 12G).
/// Enforces explicit time-bounded user consent, safe single-segment names, bounded byte limits,
/// active lease slots (<c>1..32</c>), hostile receiving-app / scan / quarantine fail-closed checks,
/// distinct Preview vs Save vs ExternalOpen boundaries, and honest <see cref="RetainedFileHandoffPhase.EnteredUnknown"/>
/// preservation whenever open, launch, or lease disposal throws or a Desktop launch return is ambiguous.
/// </summary>
public sealed class TapalRetainedAttachmentHandoffAdapter
{
    private readonly IRetainedFileHandoffCoordinator _coordinator;

    public TapalRetainedAttachmentHandoffAdapter(IRetainedFileHandoffCoordinator? coordinator = null)
    {
        _coordinator = coordinator ?? new RetainedFileHandoffCoordinator(
            new RetainedFilePlatformCapabilities(
                SupportsReadOnlyOpen: true,
                SupportsStagingCopy: true,
                SupportsExternalLaunch: true,
                SupportsUriGrant: false,
                SupportsQuarantineMetadata: false));
    }

    public RetainedFilePlatformCapabilities Capabilities => _coordinator.Capabilities;
    public int ActiveLeaseCount => _coordinator.ActiveLeaseCount;
    public int MaxActiveLeases => _coordinator.MaxActiveLeases;

    public RetainedFilePlatformDispatchVerdict EvaluatePlatformDispatch(
        RetainedFilePlatformKind platform,
        bool isUiThreadOrControllerBound,
        bool requiresSameUserOwnership,
        bool requestsContentScanOrQuarantine,
        bool requestsAndroidUriGrant,
        bool launchesNullableOrAmbiguousDesktopProcess) =>
        RetainedFilePlatformAdapterPolicy.Evaluate(
            new RetainedFilePlatformDispatchPlan(
                Platform: platform,
                Capabilities: _coordinator.Capabilities,
                IsUiThreadOrControllerBound: isUiThreadOrControllerBound,
                RequiresSameUserOwnership: requiresSameUserOwnership,
                RequestsContentScanOrQuarantine: requestsContentScanOrQuarantine,
                RequestsAndroidUriGrant: requestsAndroidUriGrant,
                LaunchesNullableOrAmbiguousDesktopProcess: launchesNullableOrAmbiguousDesktopProcess));

    public RetainedFileHandoffOutcome PrepareAndEvaluateReviewedFile(
        string fileName,
        long sizeBytes,
        string contentType,
        RetainedFileHandoffConsent consent,
        RetainedFilePlatformDispatchPlan dispatchPlan,
        DateTimeOffset nowUtc,
        Func<string, IDisposable?> openAndStageCallback,
        bool requestExternalLaunch = false)
    {
        ArgumentNullException.ThrowIfNull(consent);
        ArgumentNullException.ThrowIfNull(dispatchPlan);
        ArgumentNullException.ThrowIfNull(openAndStageCallback);

        var verdict = RetainedFilePlatformAdapterPolicy.Evaluate(dispatchPlan);
        if (!verdict.IsAllowed)
        {
            return new RetainedFileHandoffOutcome(
                Disposition: RetainedFileHandoffDisposition.UnsupportedPlatform,
                Phase: RetainedFileHandoffPhase.BeforeEntry,
                LeaseId: null,
                FirstFailure: null,
                WasHandleReturned: false,
                DiagnosticCode: verdict.RefusalReason);
        }

        return _coordinator.Prepare(
            new RetainedFileHandoffRequest(
                FileName: fileName,
                SizeBytes: sizeBytes,
                ContentType: contentType,
                Consent: consent,
                RequestExternalLaunch: requestExternalLaunch),
            nowUtc,
            openAndStageCallback);
    }

    public TapalRetainedFileDispatchAudit EvaluateHostileReceivingAppAndScanPolicy(
        TapalAttachmentHandoffActionKind actionKind,
        RetainedFilePlatformKind platform,
        bool isUiThreadOrControllerBound,
        bool requiresSameUserOwnership,
        bool requestsContentScanOrQuarantine,
        bool scanProviderAvailable,
        bool scanSucceeded,
        bool receiverAppTrusted,
        bool requestsAndroidUriGrant = false,
        bool launchesNullableOrAmbiguousDesktopProcess = false)
    {
        var platformVerdict = EvaluatePlatformDispatch(
            platform,
            isUiThreadOrControllerBound,
            requiresSameUserOwnership,
            requestsContentScanOrQuarantine,
            requestsAndroidUriGrant,
            launchesNullableOrAmbiguousDesktopProcess);

        TapalAttachmentScanDisposition scanDisposition;
        string summary;

        if (!platformVerdict.IsAllowed)
        {
            scanDisposition = requestsContentScanOrQuarantine && !_coordinator.Capabilities.SupportsQuarantineMetadata
                ? TapalAttachmentScanDisposition.UnavailableFailClosed
                : TapalAttachmentScanDisposition.HostileReceiverRefused;
            summary = $"Action {actionKind} blocked fail-closed on {platform}: {platformVerdict.RefusalReason}.";
        }
        else if (actionKind == TapalAttachmentHandoffActionKind.ExternalOpen && !receiverAppTrusted)
        {
            scanDisposition = TapalAttachmentScanDisposition.HostileReceiverRefused;
            summary = "External default-app launch blocked: receiving application is marked untrusted/hostile; Preview/SaveCopy remain distinct local choices.";
        }
        else if (requestsContentScanOrQuarantine && !scanProviderAvailable)
        {
            scanDisposition = TapalAttachmentScanDisposition.UnavailableFailClosed;
            summary = "Content malware scan requested but OS/client scanner is unavailable; failing closed instead of claiming scanned safety.";
        }
        else if (requestsContentScanOrQuarantine && !scanSucceeded)
        {
            scanDisposition = TapalAttachmentScanDisposition.ScanFailedHold;
            summary = "Content malware scan failed or reported unsafe payload; holding external handoff.";
        }
        else
        {
            scanDisposition = requestsContentScanOrQuarantine
                ? TapalAttachmentScanDisposition.PassedPolicyGate
                : TapalAttachmentScanDisposition.NotRequested;
            summary = platformVerdict.PreservesEnteredUnknownOnAmbiguousLaunch
                ? $"Action {actionKind} admitted; ambiguous desktop launch return preserved as EnteredUnknown without fabrication."
                : $"Action {actionKind} admitted under distinct Preview/SaveCopy/ExternalOpen quarantine policy.";
        }

        return new TapalRetainedFileDispatchAudit(
            ActionKind: actionKind,
            Platform: platform,
            ScanDisposition: scanDisposition,
            PlatformVerdict: platformVerdict,
            PreservesPreviewSaveOpenDistinction: true,
            DisclosureSummary: summary);
    }

    public RetainedFileHandoffOutcome PrepareReviewedFile(
        string fileName,
        long sizeBytes,
        string contentType,
        RetainedFileHandoffConsent consent,
        bool requestExternalLaunch,
        DateTimeOffset nowUtc,
        Func<string, IDisposable?> openAndStageCallback)
    {
        ArgumentNullException.ThrowIfNull(consent);
        ArgumentNullException.ThrowIfNull(openAndStageCallback);

        return _coordinator.Prepare(
            new RetainedFileHandoffRequest(
                FileName: fileName,
                SizeBytes: sizeBytes,
                ContentType: contentType,
                Consent: consent,
                RequestExternalLaunch: requestExternalLaunch),
            nowUtc,
            openAndStageCallback);
    }

    public RetainedFileHandoffOutcome TryLaunch(string leaseId, Action<IDisposable> launchCallback) =>
        _coordinator.TryLaunch(leaseId, launchCallback);

    public RetainedFileHandoffOutcome TryDisposeLease(string leaseId, out Exception? firstFailure) =>
        _coordinator.TryDisposeLease(leaseId, out firstFailure);
}
