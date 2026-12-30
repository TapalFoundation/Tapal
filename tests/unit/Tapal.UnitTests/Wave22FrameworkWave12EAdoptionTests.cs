// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Security.Cryptography;
using System.Text;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Presentation;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Core.Layout;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Localization;
using Innvt.Framework.Core.Presentation;
using Innvt.Framework.Platform.Desktop.Storage;

namespace Tapal.UnitTests;

public sealed class Wave22FrameworkWave12EAdoptionTests
{
    [Fact]
    public void ScriptDirectionHelper_resolves_ltr_rtl_explicit_scripts_and_malformed_tags()
    {
        var enBare = ScriptDirectionHelper.Resolve("en-US");
        Assert.True(enBare.IsWellFormedTag);
        Assert.Null(enBare.ExplicitScript);
        Assert.Equal(LocaleTextDirection.Unspecified, enBare.Direction);
        Assert.False(enBare.IsKnownDirection);

        var enLatn = ScriptDirectionHelper.Resolve("en-Latn-US");
        Assert.True(enLatn.IsWellFormedTag);
        Assert.Equal("Latn", enLatn.ExplicitScript);
        Assert.Equal(LocaleTextDirection.LeftToRight, enLatn.Direction);
        Assert.True(enLatn.IsKnownDirection);

        foreach (var rtlTag in new[] { "ar-Arab", "he-Hebr", "ur-Arab-PK", "fa-Arab-IR", "yi-Hebr" })
        {
            var res = ScriptDirectionHelper.Resolve(rtlTag);
            Assert.True(res.IsWellFormedTag, $"Expected well-formed tag for {rtlTag}");
            Assert.Equal(LocaleTextDirection.RightToLeft, res.Direction);
            Assert.True(res.IsKnownDirection, $"Expected known direction for {rtlTag}");
        }

        var srLatn = ScriptDirectionHelper.Resolve("sr-Latn");
        Assert.True(srLatn.IsWellFormedTag);
        Assert.Equal("Latn", srLatn.ExplicitScript);
        Assert.Equal(LocaleTextDirection.LeftToRight, srLatn.Direction);
        Assert.True(ScriptDirectionHelper.TryGetExplicitScriptDirection("ar-Arab", out var arabDir));
        Assert.Equal(LocaleTextDirection.RightToLeft, arabDir);

        var ta = ScriptDirectionHelper.Resolve("ta-Taml-IN");
        Assert.True(ta.IsWellFormedTag);
        Assert.Equal("Taml", ta.ExplicitScript);
        Assert.Equal(LocaleTextDirection.LeftToRight, ta.Direction);

        var malformed = ScriptDirectionHelper.Resolve("invalid tag!");
        Assert.False(malformed.IsWellFormedTag);
        Assert.False(malformed.IsKnownDirection);
    }

    [Fact]
    public void AppUpdateManifestEvaluator_enforces_signed_channels_digest_and_downgrade_rejection()
    {
        var evaluator = new AppUpdateManifestEvaluator();
        var payloadBytes = "tapal-update-package-binary-payload-v2"u8.ToArray();
        var sha256Hex = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var validSig = Convert.ToBase64String("signed-by-tapal-key"u8.ToArray());

        string BuildManifestJson(string version, string channel = "stable", string? minSupported = "1.0.0", string? sig = null, string? hash = null, string appId = "tapal")
        {
            var sigField = sig is null ? "" : $"\"manifestSignatureBase64\":\"{sig}\",\"signingKeyId\":\"tapal-release-2026\",";
            var minField = minSupported is null ? "" : $"\"minimumSupportedVersion\":\"{minSupported}\",";
            return $$"""
            {
              "schemaVersion": 1,
              "appId": "{{appId}}",
              "version": "{{version}}",
              "channel": "{{channel}}",
              "publishedAtUtc": "2026-12-18T06:00:00Z",
              {{minField}}
              {{sigField}}
              "artifacts": [
                {
                  "runtimeIdentifier": "osx-arm64",
                  "fileName": "Tapal-{{version}}-osx-arm64.tar.gz",
                  "sizeBytes": {{payloadBytes.Length}},
                  "sha256": "{{hash ?? sha256Hex}}"
                }
              ]
            }
            """;
        }

        bool VerifySignature(ReadOnlySpan<byte> canonicalPayload, string signatureBase64, string? keyId) =>
            !canonicalPayload.IsEmpty && signatureBase64 == validSig && keyId == "tapal-release-2026";

        var policy = new AppUpdateChannelPolicy(
            ExpectedAppId: "tapal",
            TargetRuntimeIdentifier: "osx-arm64",
            AllowedChannels: [AppUpdateChannel.Stable],
            AllowPreRelease: false,
            RequireManifestSignature: true,
            RequireArtifactSignature: false,
            RequireArtifactDigestVerification: true,
            AllowDowngrade: false,
            TrustedKeyIds: ["tapal-release-2026"]);

        var current = new AppSemanticVersion(1, 2, 0);
        var validBytes = Encoding.UTF8.GetBytes(BuildManifestJson("1.3.0", sig: validSig));
        Assert.True(evaluator.TryParseManifest(validBytes, out var parsed, out var parseErr));
        Assert.Null(parseErr);
        Assert.NotNull(parsed);

        var ok = evaluator.Evaluate(current, policy, validBytes, payloadBytes, hasLocalArtifactBytes: true, VerifySignature);
        Assert.True(ok.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.UpdateAvailable, ok.Disposition);
        Assert.True(ok.StagedPlan!.VerifiedSha256);
        Assert.True(ok.StagedPlan.VerifiedSignature);

        using var ms = new MemoryStream(payloadBytes);
        var streamOk = evaluator.EvaluateStream(current, policy, validBytes, ms, VerifySignature);
        Assert.True(streamOk.IsApprovedForStaging);

        // Tampered digest fails closed.
        var tamperedBytes = "tampered-payload-with-different-sha256!"u8.ToArray();
        var badDigest = evaluator.Evaluate(current, policy, validBytes, tamperedBytes, hasLocalArtifactBytes: true, VerifySignature);
        Assert.False(badDigest.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.DigestMismatch, badDigest.Disposition);

        // Missing or wrong signature fails closed.
        var badSig = evaluator.Evaluate(current, policy, validBytes, payloadBytes, hasLocalArtifactBytes: true, (_, _, _) => false);
        Assert.False(badSig.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.SignatureRequiredOrInvalid, badSig.Disposition);

        // Downgrade blocked.
        var downgradeManifest = Encoding.UTF8.GetBytes(BuildManifestJson("1.1.0", sig: validSig));
        var downgrade = evaluator.Evaluate(current, policy, downgradeManifest, payloadBytes, hasLocalArtifactBytes: true, VerifySignature);
        Assert.False(downgrade.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.DowngradeBlocked, downgrade.Disposition);

        // Beta channel blocked under Stable-only policy.
        var betaManifest = Encoding.UTF8.GetBytes(BuildManifestJson("1.3.0-beta.1", channel: "beta", sig: validSig));
        var beta = evaluator.Evaluate(current, policy, betaManifest, payloadBytes, hasLocalArtifactBytes: true, VerifySignature);
        Assert.False(beta.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.ChannelDisallowed, beta.Disposition);

        // AppId mismatch blocked.
        var foreignManifest = Encoding.UTF8.GetBytes(BuildManifestJson("1.3.0", sig: validSig, appId: "other-app"));
        var foreign = evaluator.Evaluate(current, policy, foreignManifest, payloadBytes, hasLocalArtifactBytes: true, VerifySignature);
        Assert.False(foreign.IsApprovedForStaging);
        Assert.Equal(AppUpdateEvaluationDisposition.AppIdMismatch, foreign.Disposition);
    }

    [Fact]
    public void C1480_multi_device_quartet_enforces_posture_continuity_glance_and_multimodal_contracts()
    {
        // 1. AdaptivePostureNavigationPlanner preserves interaction tokens & avoids vertical/horizontal hinges.
        var planner = new AdaptivePostureNavigationPlanner();
        var preserved = new AdaptivePreservedInteractionState(
            SelectionId: "msg-42",
            DraftRevisionToken: "draft-rev-7",
            CaretOffset: 18,
            ScrollOffset: 240.5,
            LogicalFocusKey: "MessageReaderBody",
            ActiveOperationToken: "op-move-9");
        var verticalHinge = new WindowReservedRegion(WindowReservedRegionKind.HingeOrFold, WindowRegionOcclusionKind.Separating, 484, 0, 32, 1200);
        var foldableBook = new WindowRegionSnapshot(CapabilityKnowledgeKind.Received, 1000, 1200, 1, [verticalHinge]);
        var plan = planner.Resolve(foldableBook, 1.0, preserved);
        Assert.Equal(AdaptivePostureMode.Book, plan.ResolvedPosture);
        Assert.Equal(AdaptiveNavigationLayoutKind.DualPaneFoldAware, plan.LayoutKind);
        Assert.True(plan.AvoidsHingeOcclusion);
        Assert.Equal(preserved, plan.PreservedState);
        Assert.True(plan.PreservesActiveTaskCustody);

        // 2. CrossDeviceContinuityHandoffCoordinator enforces monotonic epoch, replay nonces, lock/offline/auth checks, and unknown outcome.
        var now = new DateTimeOffset(2026, 12, 18, 6, 30, 0, TimeSpan.Zero);
        var coordinator = new CrossDeviceContinuityHandoffCoordinator();
        var offer = new ContinuityHandoffOffer(
            OfferId: "handoff-1",
            AppId: "tapal",
            RouteKey: "reader/msg-42",
            MonotonicEpoch: 10,
            ReplayNonce: "nonce-001",
            CreatedAtUtc: now,
            ExpiresAtUtc: now.AddMinutes(5),
            SelectionId: "msg-42",
            DraftSummaryToken: "draft-rev-7",
            TransfersNativeHandle: false,
            AuthorizesPrivilegedAction: false);

        var prepared = coordinator.PrepareOffer(offer, now);
        Assert.Equal(ContinuityHandoffState.OfferPrepared, prepared.State);
        Assert.False(prepared.WasOriginalOperationRetired);

        var recipient = new ContinuityRecipientIdentity("device-tablet", "acct-1", IsAuthenticated: true, IsSameOwnerAccount: true);
        var locked = coordinator.TryAccept("handoff-1", recipient, now.AddSeconds(10), isDeviceLocked: true);
        Assert.Equal(ContinuityHandoffState.RefusedLocked, locked.State);

        var replayOffer = offer with { OfferId = "handoff-2", MonotonicEpoch = 11 };
        var replay = coordinator.PrepareOffer(replayOffer, now.AddSeconds(15));
        Assert.NotEqual(ContinuityHandoffState.OfferPrepared, replay.State);

        var offer2 = offer with { OfferId = "handoff-3", MonotonicEpoch = 12, ReplayNonce = "nonce-002" };
        var prep2 = coordinator.PrepareOffer(offer2, now.AddSeconds(20));
        Assert.Equal(ContinuityHandoffState.OfferPrepared, prep2.State);
        var accepted = coordinator.TryAccept("handoff-3", recipient, now.AddSeconds(25));
        Assert.Equal(ContinuityHandoffState.AcceptedByRecipient, accepted.State);
        Assert.False(accepted.WasOriginalOperationRetired);

        var offer3 = offer with { OfferId = "handoff-4", MonotonicEpoch = 13, ReplayNonce = "nonce-003" };
        Assert.Equal(ContinuityHandoffState.OfferPrepared, coordinator.PrepareOffer(offer3, now.AddSeconds(30)).State);
        var unknown = coordinator.MarkUnknownOutcome("handoff-4", new TimeoutException("Link interrupted"));
        Assert.Equal(ContinuityHandoffState.UnknownOutcome, unknown.State);
        Assert.IsType<TimeoutException>(unknown.FirstFailure);

        // 3. GlanceProjectionEvaluator redacts locked items and blocks financial items by default.
        var glanceEvaluator = new GlanceProjectionEvaluator();
        var glance = glanceEvaluator.Evaluate(new GlanceProjectionRequest(
            HostMode: GlanceHostMode.CompanionPhoneAbsent,
            IsDeviceLocked: true,
            IsOwnerAuthenticated: false,
            ExplicitRevealGranted: false,
            NowUtc: now,
            FreshnessWindow: TimeSpan.FromMinutes(10),
            MaxStaleWindow: TimeSpan.FromHours(1),
            Candidates:
            [
                new GlanceCandidateItem("g-pub", "Next event at 10:00", "Room A", now.AddMinutes(-1)),
                new GlanceCandidateItem("g-fin", "Invoice #4421 balance due", "$499.00", now.AddMinutes(-2), ContainsPrivateFinancialData: true, RequiresPrivilegedAction: true, RequiresCompanionDevice: true, DeepHandoffRouteKey: "reader/g-fin")
            ]));
        Assert.True(glance.RequiresCompanionReconnect);
        Assert.True(glance.BlockedSensitiveCount >= 1);
        Assert.Equal(1, glance.CompanionRequiredCount);
        Assert.All(glance.Items, item => Assert.False(item.IsActionExecutableOnSurface));

        // 4. MultimodalInputMaterialResolver distinguishes visionOS system-adaptive glass (no manual dark toggle) and reduced-transparency fallback.
        var multimodal = new MultimodalInputMaterialResolver();
        var visionCaps = new MultimodalPlatformCapabilities(
            PlatformMaterialSystemKind.VisionOsSystemAdaptiveGlass,
            new Dictionary<MultimodalInputKind, CapabilityKnowledgeKind>
            {
                [MultimodalInputKind.Gaze] = CapabilityKnowledgeKind.Received,
                [MultimodalInputKind.HandPinch] = CapabilityKnowledgeKind.Received,
                [MultimodalInputKind.Keyboard] = CapabilityKnowledgeKind.Received,
                [MultimodalInputKind.Voice] = CapabilityKnowledgeKind.Unsupported
            },
            SupportsBackdropBlur: true);
        var visionPrefs = new MultimodalAccessibilityPreferences(
            PrefersReducedMotion: true,
            PrefersReducedTransparency: true,
            HighContrastEnabled: false,
            AppliedFontScale: 1.25,
            ScreenReaderActive: true);
        var visionRes = multimodal.Resolve(visionCaps, visionPrefs);
        Assert.True(visionRes.UsesSystemAdaptiveGlass);
        Assert.False(visionRes.HasManualDarkModeToggle);
        Assert.True(visionRes.EffectiveOpaqueFallback);
        Assert.True(visionRes.EffectiveReducedMotion);
        Assert.Contains(MultimodalInputKind.Gaze, visionRes.ConfirmedModalities);
        Assert.Contains(MultimodalInputKind.Voice, visionRes.UnknownOrUnsupportedModalities);
    }

    [Fact]
    public async Task ExistingOnlyPrivateDiagnosticRootFactory_prepares_existing_root_without_creating_directories()
    {
        var factory = new ExistingOnlyPrivateDiagnosticRootFactory();
        var req1 = DiagnosticReadRequest.Create("diagnostics-one.log", 4096);
        var req2 = DiagnosticReadRequest.Create("diagnostics-two.log", 4096);
        var req3 = DiagnosticReadRequest.Create("diagnostics-three.log", 4096);
        var op = new RecordingOriginalDiagnosticReadOperation();

        // Missing directory never gets created; ObserveRootOnce reports non-existing root.
        var missingDir = Path.Combine("/private/tmp", $"tapal-w22-missing-diag-{Guid.NewGuid():N}");
        var missingRoot = factory.PrepareRoot(missingDir, req1, req2, op);
        Assert.False(Directory.Exists(missingDir));
        var missingObs = missingRoot.ObserveRootOnce(CancellationToken.None);
        Assert.NotEqual(DiagnosticReadRootKind.ExistingRetainedRoot, missingObs.Kind);
        Assert.False(Directory.Exists(missingDir));
        Assert.Equal(1, op.CallCount);
        await missingRoot.ReturnRootOnceAsync();

        // Existing directory succeeds and rejects an unauthorized third request.
        var existingDir = Path.Combine("/private/tmp", $"tapal-w22-existing-diag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(existingDir);
        try
        {
            var leafFile = Path.Combine(existingDir, "diagnostics-one.log");
            await File.WriteAllBytesAsync(leafFile, "hello-diag"u8.ToArray());

            var op2 = new RecordingOriginalDiagnosticReadOperation();
            var root = factory.PrepareRoot(existingDir, req1, req2, op2);
            Assert.Throws<InvalidOperationException>(() => root.Prepare(req3));

            var obs = root.ObserveRootOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadRootKind.ExistingRetainedRoot, obs.Kind);
            Assert.Null(obs.FirstFailure);
            Assert.Equal(1, op2.CallCount);

            var attempt1 = root.Prepare(req1);
            var read1 = attempt1.ObserveOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadKind.ExistingBytes, read1.Kind);
            var buf = new byte[read1.ReceivedByteCount];
            var copied = attempt1.CopyReceivedBytes(buf);
            Assert.Equal("hello-diag", Encoding.UTF8.GetString(buf, 0, copied));

            var attempt2 = root.Prepare(req2);
            var read2 = attempt2.ObserveOnce(CancellationToken.None);
            Assert.Equal(DiagnosticReadKind.ProvenLeafAbsent, read2.Kind);

            var ret = await root.ReturnRootOnceAsync();
            Assert.Equal(DiagnosticReadReturnKind.PhysicallyReturned, ret.Kind);
            Assert.Null(ret.FirstFailure);
        }
        finally
        {
            try { Directory.Delete(existingDir, recursive: true); } catch { }
        }
    }

    private sealed class RecordingOriginalDiagnosticReadOperation : IOriginalDiagnosticReadOperation
    {
        public int CallCount { get; private set; }

        public void RunOriginal(DiagnosticReadOriginalInvocation originalInvocation)
        {
            CallCount++;
            originalInvocation.RunOnce();
        }
    }
}
