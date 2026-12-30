// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Lifecycle;
using Microsoft.Extensions.DependencyInjection;
using Tapal.App.Composition;
using Tapal.App.Services;
using Tapal.App.ViewModels;
using Tapal.Platform;

namespace Tapal.UiTests;

public sealed class Wave26PreReleasePolishTests
{
    private const string PracticeHmacKeyLabel = "tapal-phase9-practice-hmac-v1";
    private static readonly byte[] PracticeHmacBytes =
        Encoding.UTF8.GetBytes("tapal-phase9-practice-hmac-material-not-prod");

    [Fact]
    public async Task PreReleaseReadinessSnapshot_and_MainWindowViewModel_caption_verify_0_1_2_upgrade_and_downgrade_refusal()
    {
        var root = Path.Combine("/private/tmp", $"tapal-w26-polish-{Guid.NewGuid():N}");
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
            var initialSnapshot = vm.PreReleaseReadinessSnapshot;
            Assert.Equal("alpha", initialSnapshot.SourceFeedLabel);
            Assert.Equal(AppUpdateChannel.Internal, initialSnapshot.ManifestChannel);
            Assert.Contains("Rollback guard active", initialSnapshot.RedactedSummaryLine, StringComparison.Ordinal);
            Assert.Contains("Approved=0, Published=0", initialSnapshot.RedactedSummaryLine, StringComparison.Ordinal);
            Assert.DoesNotContain("/private/tmp", vm.PreReleaseReadinessCaption, StringComparison.Ordinal);

            var payloadV012 = Encoding.UTF8.GetBytes("tapal-0.1.2-practice-payload");
            var manifestV012 = BuildSignedPracticeManifestUtf8(
                new AppSemanticVersion(0, 1, 2),
                "Tapal-0.1.2-osx-arm64.pkg",
                payloadV012,
                new AppSemanticVersion(0, 1, 1));

            var upgradeResult = await ExecuteOnActorAsync(actor, () => vm.ApplyVerifiedReleaseManifest(
                new AppSemanticVersion(0, 1, 1),
                manifestV012,
                payloadV012,
                hasLocalArtifactBytes: true,
                manifestSignatureVerifier: VerifyPracticeManifestHmac));

            Assert.True(upgradeResult.IsApprovedForStaging);
            Assert.Equal("0.1.2", vm.PreReleaseReadinessSnapshot.AppVersion);
            Assert.Contains("v0.1.2", vm.PreReleaseReadinessCaption, StringComparison.Ordinal);

            // Fail-closed rollback guard refuses 0.1.1 downgrade when current version is already 0.1.2.
            var payloadV011 = Encoding.UTF8.GetBytes("tapal-0.1.1-practice-payload");
            var manifestV011 = BuildSignedPracticeManifestUtf8(
                new AppSemanticVersion(0, 1, 1),
                "Tapal-0.1.1-osx-arm64.pkg",
                payloadV011,
                new AppSemanticVersion(0, 1, 0));

            var downgradeRefusal = await ExecuteOnActorAsync(actor, () => vm.ApplyVerifiedReleaseManifest(
                new AppSemanticVersion(0, 1, 2),
                manifestV011,
                payloadV011,
                hasLocalArtifactBytes: true,
                manifestSignatureVerifier: VerifyPracticeManifestHmac));

            Assert.False(downgradeRefusal.IsApprovedForStaging);
            Assert.Equal("0.1.2", vm.ReleaseLifecycleAppVersion);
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
        AppSemanticVersion version,
        string fileName,
        byte[] payloadBytes,
        AppSemanticVersion minVersion)
    {
        var sha256Hex = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var unsignedManifest = new AppReleaseManifest(
            SchemaVersion: 1,
            AppId: TapalUpdateManifestEvaluationService.DefaultAppId,
            Version: version,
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
            MinimumSupportedVersion: minVersion,
            ReleaseNotes: $"Wave 26 practice release {version}.",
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
            writer.WriteString("version", version.ToString());
            writer.WriteString("channel", "internal");
            writer.WriteString("publishedAtUtc", unsignedManifest.PublishedAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            writer.WriteString("minimumSupportedVersion", minVersion.ToString());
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
