// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Avalonia.Presentation;
using Innvt.Framework.Core.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Phase9ReleaseLifecycleAndFigmaDrillTests
{
    private const string PracticeHmacKeyLabel = "tapal-phase9-practice-hmac-v1";
    private static readonly byte[] PracticeHmacBytes =
        Encoding.UTF8.GetBytes("tapal-phase9-practice-hmac-material-not-prod");

    [Fact]
    public void ReleaseLifecycleStatusService_exposes_version_channel_uninstall_readiness_and_token_parity()
    {
        var root = Path.Combine("/private/tmp", $"tapal-p9-svc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var service = new TapalReleaseLifecycleStatusService(
                new TapalUpdateManifestEvaluationService(),
                new TapalUninstallPlanService(platform),
                new TapalDesignTokenBrandBridgeService());

            var snapshot = service.CaptureStatusSnapshot(
                appVersion: "0.1.1",
                simulatedAppBundlePath: Path.Combine(root, "Applications", "Tapal.app"));

            Assert.Equal("TAP-P9-UPDATE-STATUS", snapshot.FeatureId);
            Assert.Equal("0.1.1", snapshot.AppVersion);
            Assert.Equal("alpha", snapshot.UpdateChannel);
            Assert.Equal(AppUpdateChannel.Internal, snapshot.ManifestChannel);
            Assert.Equal("unverified", snapshot.LastVerifiedManifestSha256);
            Assert.True(snapshot.IsCleanUninstallReady);
            Assert.True(snapshot.InventoriedFootprintCount >= 4);
            Assert.Contains("Ready -", snapshot.CleanUninstallReadinessSummary, StringComparison.Ordinal);
            Assert.True(snapshot.FigmaTokenParityPassed);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task MainWindowViewModel_ApplyVerifiedReleaseManifest_updates_sha256_and_fails_closed_on_tampered_artifact()
    {
        var root = Path.Combine("/private/tmp", $"tapal-p9-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var vm = await ExecuteOnActorAsync(actor, () => services.GetRequiredService<MainWindowViewModel>());
            Assert.Equal("TAP-P9-UPDATE-STATUS", vm.ReleaseLifecycleFeatureId);
            Assert.Contains("Ready -", vm.ReleaseLifecycleUninstallReadiness, StringComparison.Ordinal);

            var payloadBytes = Encoding.UTF8.GetBytes("tapal-0.1.1-practice-payload");
            var manifestBytes = BuildSignedPracticeManifestUtf8(
                "0.1.1",
                "Tapal-0.1.1-osx-arm64.app.zip",
                payloadBytes,
                "0.1.0");
            var expectedManifestSha = Convert.ToHexString(SHA256.HashData(manifestBytes)).ToLowerInvariant();

            var approved = await ExecuteOnActorAsync(actor, () => vm.ApplyVerifiedReleaseManifest(
                new AppSemanticVersion(0, 1, 0),
                manifestBytes,
                payloadBytes,
                hasLocalArtifactBytes: true,
                manifestSignatureVerifier: VerifyPracticeManifestHmac));

            Assert.True(approved.IsApprovedForStaging);
            Assert.Equal("0.1.1", vm.ReleaseLifecycleAppVersion);
            Assert.Contains(expectedManifestSha, vm.ReleaseLifecycleLastVerifiedManifestSha256, StringComparison.Ordinal);

            var tamperedPayload = Encoding.UTF8.GetBytes("tapal-0.1.1-CORRUPTED");
            var refused = await ExecuteOnActorAsync(actor, () => vm.ApplyVerifiedReleaseManifest(
                new AppSemanticVersion(0, 1, 0),
                manifestBytes,
                tamperedPayload,
                hasLocalArtifactBytes: true,
                manifestSignatureVerifier: VerifyPracticeManifestHmac));

            Assert.False(refused.IsApprovedForStaging);
            Assert.Equal(expectedManifestSha, vm.CurrentReleaseLifecycleStatus.LastVerifiedManifestSha256);
            Assert.StartsWith("Refused:", vm.CurrentReleaseLifecycleStatus.ManifestVerificationState, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AppCompositionRoot_registers_TapalReleaseLifecycleStatusService_without_affecting_preference_catalog()
    {
        var root = Path.Combine("/private/tmp", $"tapal-p9-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var actor = new StatusPresentationHeadlessActor();
        try
        {
            await using var services = await ExecuteOnActorAsync(actor, () => AppCompositionRoot.Build(
                root,
                prefersReducedMotion: false,
                prefersDarkTheme: false,
                liveUiPresentationActor: false,
                headlessPresentationActor: actor.Binding,
                mcpPresentationHost: actor));

            var resolved = services.GetRequiredService<TapalReleaseLifecycleStatusService>();
            var resolvedAgain = services.GetRequiredService<TapalReleaseLifecycleStatusService>();
            Assert.Same(resolved, resolvedAgain);
            Assert.Equal(15, PreferenceContractCatalog.Resettable.Count);
            Assert.Equal(27, PreferenceContractCatalog.DurableSettingsAndEntities.Count);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void FigmaVariableBridge_validates_Phase9B_tokens_and_rejects_drifted_sha_or_unknown_role()
    {
        var root = Path.Combine("/private/tmp", $"tapal-p9-figma-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var platform = new LocalDevelopmentPlatformServices(root);
            var bridge = new TapalDesignTokenBrandBridgeService();
            var service = new TapalReleaseLifecycleStatusService(
                new TapalUpdateManifestEvaluationService(),
                new TapalUninstallPlanService(platform),
                bridge);

            var validSha = new string('9', 64);
            Assert.True(service.VerifyFigmaVariableBridgeForPhase9B(validSha, DesignFeatureReviewTag.Pending).IsValid);
            Assert.True(service.VerifyFigmaVariableBridgeForPhase9B(validSha, DesignFeatureReviewTag.Completed).IsValid);

            var selfApproved = service.VerifyFigmaVariableBridgeForPhase9B(validSha, DesignFeatureReviewTag.Approved);
            Assert.False(selfApproved.IsValid);
            Assert.Equal("self_granted_human_approval_refused", selfApproved.RefusalReason);

            var drifted = bridge.ValidateTapalFigmaVariableBridge(
                [new DesignFigmaVariableBridgeEntry("surface.canvas", "Tapal · UI", "source/InnvtCanvasBrush", "Light", new string('a', 64), DesignFeatureReviewTag.Completed)],
                new HashSet<string>(StringComparer.Ordinal) { "surface.canvas" },
                validSha);
            Assert.False(drifted.IsValid);

            var unknownRole = bridge.ValidateTapalFigmaVariableBridge(
                [new DesignFigmaVariableBridgeEntry("unregistered.role", "Tapal · UI", "source/InnvtCanvasBrush", "Light", validSha, DesignFeatureReviewTag.Completed)],
                new HashSet<string>(StringComparer.Ordinal) { "surface.canvas" },
                validSha);
            Assert.False(unknownRole.IsValid);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void LifecycleTransitionCoordinator_approves_0_1_0_to_0_1_1_upgrade_and_guards_rollback_against_corrupted_hash()
    {
        var updateService = new TapalUpdateManifestEvaluationService();
        var v010 = new AppSemanticVersion(0, 1, 0);
        var v011 = new AppSemanticVersion(0, 1, 1);
        var v010Sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("tapal-0.1.0-bundle"))).ToLowerInvariant();
        var badSha = new string('f', 64);

        var proof = new AppPreTransitionSnapshotProof(
            "snapshots/pre-0.1.1-backup",
            IsEncrypted: true,
            IsWholeInstanceSnapshot: true,
            CoversDatabase: true,
            CoversKeyReferences: true,
            CapturedBeforeMutation: true,
            Sha256Hex: v010Sha);

        var gateRequest = updateService.BuildTapalPreTransitionGateRequest(
            AppLifecycleTransitionKind.InPlaceUpdate,
            v010,
            v011,
            AppWorkDrainStatus.Drained,
            unresolvedFormRecoveryCount: 0,
            hasUnknownHeldOutcomes: false,
            snapshotProof: proof);
        var gateVerdict = updateService.EvaluatePreTransitionGate(gateRequest);
        Assert.True(gateVerdict.IsApproved);

        var corruptedRollback = updateService.EvaluateReleaseRollback(new AppReleaseRollbackRequest(
            TapalUpdateManifestEvaluationService.DefaultAppId,
            CurrentVersion: v011,
            PredecessorVersion: v010,
            ExpectedPredecessorSha256Hex: v010Sha,
            ActualPredecessorSha256Hex: badSha,
            ExplicitOperatorRollbackToken: "phase9-rollback-op",
            SafetySnapshotProof: proof));
        Assert.False(corruptedRollback.IsApproved);
        Assert.Equal("predecessor_digest_mismatch", corruptedRollback.RefusalReason);

        var verifiedRollback = updateService.EvaluateReleaseRollback(new AppReleaseRollbackRequest(
            TapalUpdateManifestEvaluationService.DefaultAppId,
            CurrentVersion: v011,
            PredecessorVersion: v010,
            ExpectedPredecessorSha256Hex: v010Sha,
            ActualPredecessorSha256Hex: v010Sha,
            ExplicitOperatorRollbackToken: "phase9-rollback-op",
            SafetySnapshotProof: proof));
        Assert.True(verifiedRollback.IsApproved);
        Assert.True(verifiedRollback.MustPreserveLaterCredentialRotations);
    }

    [Fact]
    public void LivePackagedManifestAndArchive_when_configured_verifies_real_phase9_artifacts_and_rollback()
    {
        var manifestPath = Environment.GetEnvironmentVariable("TAPAL_P9_MANIFEST_PATH");
        var v11ZipPath = Environment.GetEnvironmentVariable("TAPAL_P9_V11_ZIP_PATH");
        var v10ZipPath = Environment.GetEnvironmentVariable("TAPAL_P9_V10_ZIP_PATH");

        var updateService = new TapalUpdateManifestEvaluationService();
        var policy = updateService.BuildChannelPolicy(
            allowBeta: true,
            allowInternal: true,
            requireManifestSignature: true,
            requireArtifactSignature: false,
            requireArtifactDigestVerification: true);

        byte[] manifestBytes;
        byte[] v11StreamBytes;
        byte[] v10Bytes;
        if (!string.IsNullOrWhiteSpace(manifestPath)
            && !string.IsNullOrWhiteSpace(v11ZipPath)
            && !string.IsNullOrWhiteSpace(v10ZipPath)
            && File.Exists(manifestPath)
            && File.Exists(v11ZipPath)
            && File.Exists(v10ZipPath))
        {
            manifestBytes = File.ReadAllBytes(manifestPath);
            v11StreamBytes = File.ReadAllBytes(v11ZipPath);
            v10Bytes = File.ReadAllBytes(v10ZipPath);
        }
        else
        {
            v10Bytes = Encoding.UTF8.GetBytes("synthetic-v0.1.0-archive");
            v11StreamBytes = Encoding.UTF8.GetBytes("synthetic-v0.1.1-archive");
            manifestBytes = BuildSignedPracticeManifestUtf8(
                "0.1.1",
                "Tapal-0.1.1-osx-arm64.app.zip",
                v11StreamBytes,
                "0.1.0");
        }

        using var v11Stream = new MemoryStream(v11StreamBytes, writable: false);
        var streamResult = updateService.EvaluateStream(
            new AppSemanticVersion(0, 1, 0),
            manifestBytes,
            v11Stream,
            policy,
            VerifyPracticeManifestHmac);

        Assert.True(streamResult.IsApprovedForStaging);
        Assert.NotNull(streamResult.StagedPlan);
        Assert.True(streamResult.StagedPlan!.VerifiedSha256);
        Assert.True(streamResult.StagedPlan.VerifiedSignature);
        Assert.Equal("0.1.1", streamResult.StagedPlan.ToVersion.ToString());

        var corruptedBytes = (byte[])v11StreamBytes.Clone();
        corruptedBytes[0] ^= 0xFF;
        using var corruptedStream = new MemoryStream(corruptedBytes, writable: false);
        var corruptedResult = updateService.EvaluateStream(
            new AppSemanticVersion(0, 1, 0),
            manifestBytes,
            corruptedStream,
            policy,
            VerifyPracticeManifestHmac);
        Assert.False(corruptedResult.IsApprovedForStaging);

        var v10Sha = Convert.ToHexString(SHA256.HashData(v10Bytes)).ToLowerInvariant();
        var v11Sha = Convert.ToHexString(SHA256.HashData(v11StreamBytes)).ToLowerInvariant();
        var snapshotProof = new AppPreTransitionSnapshotProof(
            "snapshots/phase9-0.1.0-to-0.1.1",
            IsEncrypted: true,
            IsWholeInstanceSnapshot: true,
            CoversDatabase: true,
            CoversKeyReferences: true,
            CapturedBeforeMutation: true,
            Sha256Hex: v11Sha);

        var transition = updateService.BuildTapalPreTransitionGateRequest(
            AppLifecycleTransitionKind.InPlaceUpdate,
            new AppSemanticVersion(0, 1, 0),
            new AppSemanticVersion(0, 1, 1),
            AppWorkDrainStatus.Drained,
            0,
            false,
            snapshotProof);
        Assert.True(updateService.EvaluatePreTransitionGate(transition).IsApproved);

        var rejectedRollback = updateService.EvaluateReleaseRollback(new AppReleaseRollbackRequest(
            TapalUpdateManifestEvaluationService.DefaultAppId,
            new AppSemanticVersion(0, 1, 1),
            new AppSemanticVersion(0, 1, 0),
            v10Sha,
            new string('0', 63) + "1",
            "phase9-practice-rollback",
            snapshotProof));
        Assert.False(rejectedRollback.IsApproved);

        var approvedRollback = updateService.EvaluateReleaseRollback(new AppReleaseRollbackRequest(
            TapalUpdateManifestEvaluationService.DefaultAppId,
            new AppSemanticVersion(0, 1, 1),
            new AppSemanticVersion(0, 1, 0),
            v10Sha,
            v10Sha,
            "phase9-practice-rollback",
            snapshotProof));
        Assert.True(approvedRollback.IsApproved);
    }

    private static bool VerifyPracticeManifestHmac(
        ReadOnlySpan<byte> canonicalPayloadUtf8,
        string signatureBase64,
        string? keyId)
    {
        if (!string.Equals(keyId, PracticeHmacKeyLabel, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] suppliedSignature;
        try
        {
            suppliedSignature = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        var expectedSignature = HMACSHA256.HashData(PracticeHmacBytes, canonicalPayloadUtf8);
        return CryptographicOperations.FixedTimeEquals(expectedSignature, suppliedSignature);
    }

    private static byte[] BuildSignedPracticeManifestUtf8(
        string version,
        string fileName,
        byte[] payloadBytes,
        string minVersion)
    {
        var sha256Hex = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var unsignedManifest = new AppReleaseManifest(
            SchemaVersion: 1,
            AppId: TapalUpdateManifestEvaluationService.DefaultAppId,
            Version: new AppSemanticVersion(0, 1, 1),
            Channel: AppUpdateChannel.Internal,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Artifacts:
            [
                new AppReleaseArtifactEntry(
                    RuntimeIdentifier: TapalUpdateManifestEvaluationService.DefaultTargetRuntimeIdentifier,
                    FileName: fileName,
                    SizeBytes: payloadBytes.LongLength,
                    Sha256Hex: sha256Hex,
                    RelativePath: fileName),
            ],
            MinimumSupportedVersion: new AppSemanticVersion(0, 1, 0),
            ReleaseNotes: "Phase 9B closed-loop practice release.",
            SigningKeyId: PracticeHmacKeyLabel,
            SourceFeedLabel: "alpha");

        var canonicalPayload = AppUpdateManifestEvaluator.BuildCanonicalSigningPayload(unsignedManifest);
        var hmacSig = Convert.ToBase64String(HMACSHA256.HashData(PracticeHmacBytes, canonicalPayload));

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("appId", TapalUpdateManifestEvaluationService.DefaultAppId);
            writer.WriteString("version", version);
            writer.WriteString("channel", "internal");
            writer.WriteString("publishedAtUtc", unsignedManifest.PublishedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("minimumSupportedVersion", minVersion);
            writer.WriteString("releaseNotes", unsignedManifest.ReleaseNotes);
            writer.WriteString("manifestSignatureBase64", hmacSig);
            writer.WriteString("signingKeyId", PracticeHmacKeyLabel);
            writer.WriteString("sourceFeedLabel", "alpha");
            writer.WriteStartArray("artifacts");
            writer.WriteStartObject();
            writer.WriteString("runtimeIdentifier", TapalUpdateManifestEvaluationService.DefaultTargetRuntimeIdentifier);
            writer.WriteString("fileName", fileName);
            writer.WriteNumber("sizeBytes", payloadBytes.LongLength);
            writer.WriteString("sha256", sha256Hex);
            writer.WriteString("relativePath", fileName);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static async Task<T> ExecuteOnActorAsync<T>(StatusPresentationHeadlessActor host, Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sub = host.TrySubmitNormal(() =>
        {
            try { tcs.SetResult(action()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        Assert.Equal(StatusActorAdmission.Accepted, sub.Admission);
        await sub.Receipt!.Settlement;
        return await tcs.Task;
    }
}
