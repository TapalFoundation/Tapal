// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Media;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Core.Media;
using Innvt.Framework.Core.Presentation;
using Innvt.Framework.Core.Recovery;
using Innvt.Framework.Core.Services;
using Innvt.Framework.Core.Storage;
using Xunit;
using FrameworkRasterHeaderAdmission = Innvt.Framework.Core.Media.SupportedRasterHeaderAdmission;

namespace Tapal.UnitTests;

public sealed class Wave24FrameworkWave12GAdoptionTests
{
    [Fact]
    public void RetainedFilePlatformAdapterPolicy_enforces_desktop_android_ios_and_scan_bounds()
    {
        var desktopAmbiguous = RetainedFilePlatformAdapterPolicy.Evaluate(new RetainedFilePlatformDispatchPlan(
            Platform: RetainedFilePlatformKind.Desktop,
            Capabilities: new RetainedFilePlatformCapabilities(true, true, true, false, false),
            IsUiThreadOrControllerBound: true,
            RequiresSameUserOwnership: true,
            RequestsContentScanOrQuarantine: false,
            RequestsAndroidUriGrant: false,
            LaunchesNullableOrAmbiguousDesktopProcess: true));

        Assert.True(desktopAmbiguous.IsAllowed);
        Assert.True(desktopAmbiguous.PreservesEnteredUnknownOnAmbiguousLaunch);

        var scanDenied = RetainedFilePlatformAdapterPolicy.Evaluate(new RetainedFilePlatformDispatchPlan(
            Platform: RetainedFilePlatformKind.Desktop,
            Capabilities: new RetainedFilePlatformCapabilities(true, true, true, false, false),
            IsUiThreadOrControllerBound: true,
            RequiresSameUserOwnership: true,
            RequestsContentScanOrQuarantine: true,
            RequestsAndroidUriGrant: false,
            LaunchesNullableOrAmbiguousDesktopProcess: false));

        Assert.False(scanDenied.IsAllowed);
        Assert.Equal("unsupported_scan_or_quarantine_refused_fail_closed", scanDenied.RefusalReason);

        var androidDenied = RetainedFilePlatformAdapterPolicy.Evaluate(new RetainedFilePlatformDispatchPlan(
            Platform: RetainedFilePlatformKind.Android,
            Capabilities: new RetainedFilePlatformCapabilities(true, true, true, SupportsUriGrant: false, false),
            IsUiThreadOrControllerBound: true,
            RequiresSameUserOwnership: true,
            RequestsContentScanOrQuarantine: false,
            RequestsAndroidUriGrant: true,
            LaunchesNullableOrAmbiguousDesktopProcess: false));

        Assert.False(androidDenied.IsAllowed);
        Assert.Equal("android_uri_grant_capability_absent", androidDenied.RefusalReason);

        var iosDenied = RetainedFilePlatformAdapterPolicy.Evaluate(new RetainedFilePlatformDispatchPlan(
            Platform: RetainedFilePlatformKind.Ios,
            Capabilities: new RetainedFilePlatformCapabilities(true, true, true, false, false),
            IsUiThreadOrControllerBound: false,
            RequiresSameUserOwnership: true,
            RequestsContentScanOrQuarantine: false,
            RequestsAndroidUriGrant: false,
            LaunchesNullableOrAmbiguousDesktopProcess: false));

        Assert.False(iosDenied.IsAllowed);
        Assert.Equal("ios_requires_main_thread_and_controller_full_return", iosDenied.RefusalReason);
    }

    [Fact]
    public void SupportedRasterHeaderAdmission_and_BoundedRasterCodecCustody_bound_decode_and_preserve_first_failure()
    {
        var inspector = new FrameworkRasterHeaderAdmission();
        // Minimal valid 16x16 PNG header (IHDR width=16, height=16)
        byte[] pngHeader =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0x00, 0x00, 0x0F, 0xA0, // 4000 px wide
            0x00, 0x00, 0x07, 0xD0, // 2000 px tall
            0x08, 0x06, 0x00, 0x00, 0x00
        ];

        var admitted = inspector.EvaluateHeaderPlan(pngHeader, 128_000, BoundedRasterPolicy.TapalPreviewDefault, requestedMaxEdge: 2048);
        Assert.Equal(RasterDecodePlanStatus.Admitted, admitted.Status);
        Assert.True(admitted.CanDecode);
        Assert.NotNull(admitted.Header);
        Assert.Equal(RasterImageFormat.Png, admitted.Header!.Format);
        Assert.Equal(2048, admitted.Header.TargetDecodeWidth);
        Assert.Equal(1024, admitted.Header.TargetDecodeHeight);

        var oversized = inspector.EvaluateHeaderPlan(pngHeader, BoundedRasterPolicy.TapalPreviewDefault.MaxEncodedBytes + 1, BoundedRasterPolicy.TapalPreviewDefault);
        Assert.Equal(RasterDecodePlanStatus.EncodedBytesExceeded, oversized.Status);

        var custody = new BoundedRasterCodecCustody(2);
        var slot1Obj = new ThrowingDisposeCodec();
        var slot2Obj = new NoOpDisposeCodec();
        var slot3Obj = new NoOpDisposeCodec();

        Assert.True(custody.TryAcquireCodecSlot(slot1Obj, out var token1));
        Assert.True(custody.TryAcquireCodecSlot(slot2Obj, out var token2));
        Assert.False(custody.TryAcquireCodecSlot(slot3Obj, out _));
        Assert.Equal(2, custody.OccupiedSlots);

        var release1 = custody.TryReleaseCodecSlot(token1!, out var failure1);
        Assert.Equal(BoundedRasterSlotState.HeldUnknown, release1);
        Assert.IsType<InvalidOperationException>(failure1);
        Assert.Same(failure1, custody.FirstFailure);
        // HeldUnknown slot stays occupied so capacity cannot be reused after faulted disposal.
        Assert.Equal(2, custody.OccupiedSlots);

        Assert.Equal(BoundedRasterSlotState.Retired, custody.TryReleaseCodecSlot(token2!, out var failure2));
        Assert.Null(failure2);
        Assert.Equal(1, custody.OccupiedSlots);
    }

    [Fact]
    public void HighContrastPolicyEvaluator_preserves_polarity_and_canonical_geometry_without_fork()
    {
        var resolved = HighContrastPolicyEvaluator.Resolve(new HighContrastModeContract(
            BasePolarity: HighContrastBasePolarity.Dark,
            HighContrastEnabled: true,
            SystemReducedTransparency: false,
            SystemReducedMotion: false,
            RequestSolidSurface: false,
            RequestReducedMotion: false,
            IsWindowActive: true,
            IsLoading: false));

        Assert.Equal(HighContrastBasePolarity.Dark, resolved.PreservedPolarity);
        Assert.True(resolved.UseHighContrastClass);
        Assert.True(resolved.UseSolidSurface);
        Assert.Equal(2.0, resolved.StandardBorderThickness);
        Assert.Equal(4.0, resolved.SelectedLeftBorderThickness);
        Assert.Equal(2.0, resolved.SelectedOtherBorderThickness);
        Assert.Equal(HighContrastGeometryRule.SolidSurfaceAlpha, resolved.RequiredSurfaceAlpha);
        Assert.True(resolved.UsesSharedThemeWithoutMasterFork);
    }

    [Fact]
    public void FormRecoveryNoMainDisposition_authenticates_never_entered_proof_and_blocks_debt_or_borrow_retirement()
    {
        var host = new object();
        var sessionA = new FormRecoverySession<string>(host, "raw-draft-a");
        var sessionB = new FormRecoverySession<string>(host, "raw-draft-b");
        var action = sessionA.CaptureSubmission(new object());
        var actionB = sessionB.CaptureSubmission(new object());
        var prebound = new object();
        var proof = sessionA.PrebindNoMainDispositionReceiver(action, prebound, FormRecoveryNoMainRole.CloseWinning);

        var transplanted = sessionB.ObserveNoMainParticipant(actionB, proof);
        Assert.False(transplanted.IsRecorded);
        Assert.Equal("transplanted_or_unauthenticated_proof_refused", transplanted.DiagnosticCode);

        var firstErr = new InvalidOperationException("cleanup observer fault");
        var observed = sessionA.ObserveNoMainParticipant(
            action,
            proof,
            enteredObserverReceiver: new object(),
            orderedAcknowledgement: "ack-cleanup-1",
            failure: firstErr,
            hasPendingCleanupDebt: true,
            hasActiveDerivedBorrowOrReader: true);

        Assert.True(observed.IsRecorded);
        Assert.False(observed.WasOriginalMainTaskCreated);
        Assert.Same(firstErr, observed.FirstFailure);

        var heldByBorrow = sessionA.TryRetireNoMainDisposition(action, proof, hasActiveDerivedBorrowOrReader: true);
        Assert.False(heldByBorrow.IsRetired);
        Assert.Equal("active_derived_borrow_or_reader_held", heldByBorrow.DiagnosticCode);

        sessionA.ObserveNoMainParticipant(action, proof, hasPendingCleanupDebt: false);
        var retired = sessionA.TryRetireNoMainDisposition(action, proof, hasActiveDerivedBorrowOrReader: false);
        Assert.True(retired.IsRetired);
        Assert.False(retired.WasOriginalMainTaskCreated);
        Assert.Same(firstErr, retired.FirstFailure);
    }

    [Fact]
    public void SovereignFoundationEvaluators_enforce_baseline_modes_authority_exit_privacy_preflight_and_interop()
    {
        var baseline = SovereignOpenSourceBaselineEvaluator.Evaluate(
        [
            new("core-client", SovereignLicenseFamily.Apache2, SovereignServiceDependencyKind.CoreRequiredSelfHost, "LICENSE", "Tapal", false, false),
            new("optional-cloud", SovereignLicenseFamily.ProprietaryOrSourceVisible, SovereignServiceDependencyKind.OptionalCommercial, "COMMERCIAL", "Tapal", false, false)
        ]);
        Assert.True(baseline.IsValid);

        var blockedSwitch = SovereignHostingModeCoordinator.TryTransition(new SovereignModeTransitionRequest(
            SovereignHostingMode.LocalOnly,
            SovereignHostingMode.PersonalServer,
            HasExplicitUserConfirmation: false,
            HasValidatedEndpointOrLocalReturn: true));
        Assert.False(blockedSwitch.IsAllowed);
        Assert.Equal(SovereignHostingMode.LocalOnly, blockedSwitch.ResultingMode);

        var origin = new SovereignOriginalStartAuthority("acct-1", "prof-1", DateTimeOffset.UtcNow.AddMinutes(-5), 2);
        var staleEgress = SovereignIdentityAuthorityEvaluator.EvaluateFreshEgress(new SovereignEgressAdmissionRequest(
            origin,
            "acct-2",
            "prof-1",
            new SovereignSessionBoundary(SovereignAuthorityDimension.AccountLogin, SovereignPermissionStatus.Granted, "e1", "e1"),
            IsDeviceOnline: true,
            DateTimeOffset.UtcNow));
        Assert.False(staleEgress.IsAllowed);
        Assert.Equal(origin, staleEgress.PreservedOriginalAuthority);

        var exitPlan = PortableExitPlanEvaluator.Evaluate(new PortableExitPlanRequest(
            PortableExitArtifactKind.PortableArchive,
            "tapal-portable",
            1,
            IsReadOnlySourcePath: true,
            HasVerifiedPreview: true,
            UnavailableEncryptedHistoryCount: 4,
            ProviderIdentityChangesOnExit: true,
            SupportsRollbackSnapshot: true,
            RollbackSnapshotReference: "snap-001"));
        Assert.True(exitPlan.IsAllowed);
        Assert.False(exitPlan.SupportsSeamlessMigration);

        var privacyBlocked = PrivacyDisclosureMatrixValidator.Evaluate(
            SovereignHostingMode.LocalOnly,
            1,
            [
                new("ai-ext", PrivacyDependencyCategory.OptionalModelOrTool, PrivacyExecutionLocation.RemoteThirdParty,
                    "External Vendor", "https://api.example.com", "None", "Zero", 1, ConsentGranted: true)
            ]);
        Assert.False(privacyBlocked.IsAllowed);
        Assert.Contains("ai-ext", privacyBlocked.BlockedDependencyIds);

        var preflightOk = SelfHostDeploymentPreflightEvaluator.Evaluate(new SelfHostPreflightConfig(
            SelfHostDeploymentTier.PersonalSingleNode,
            CpuCores: 4,
            MemoryMiB: 4096,
            DiskFreeGiB: 40,
            TlsCertificateReference: "file:///etc/ssl/tapal-cert-ref",
            ContainsInlinePrivateKey: false,
            LogRedactionEnabled: true,
            HasPreUpgradeBackup: true,
            HasRollbackPlan: true,
            LastDisasterRecoveryDrillUtc: DateTimeOffset.UtcNow,
            FreeOssServiceStack: ["postfix", "dovecot", "radicale"]));
        Assert.True(preflightOk.IsReady);

        var interop = DomainInteropConformanceRegistry.ValidateMatrix(DomainInteropConformanceRegistry.CreateDefaultMatrix());
        Assert.True(interop.IsValid);
        var mailSpec = Assert.Single(interop.NormalizedSpecifications, s => s.DomainId == "mail.imap-mime");
        Assert.False(mailSpec.RequiresMatrixProtocol);
    }

    private sealed class ThrowingDisposeCodec : IDisposable
    {
        public void Dispose() => throw new InvalidOperationException("codec release fault");
    }

    private sealed class NoOpDisposeCodec : IDisposable
    {
        public void Dispose() { }
    }
}
