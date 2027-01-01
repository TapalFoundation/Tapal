// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Tapal.Ai;
using Tapal.Core.Domain;
using Tapal.Mcp;
using Tapal.Release;

namespace Tapal.UnitTests;

public sealed class Wave52CustodyThemeReleaseAndFrameworkUnitTests
{
    private static readonly string Sha1 = new('1', 64);
    private static readonly string Sha2 = new('2', 64);
    private static readonly string Sha3 = new('3', 64);
    private static readonly string CommitSha = "abcdef1234567";

    [Fact]
    public void ReleaseCertificationVerifier_enforces_hashes_reviewer_evidence_no_p0_p1_and_desktop_ios_android_coverage_L2446()
    {
        var evaluatedAt = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        var signedAt = evaluatedAt.AddHours(-1);

        var validPackages = new[]
        {
            new PlatformPackageAttestation(CertificationPlatformKind.DesktopMacOs, "Tapal-0.3.0-osx-arm64.dmg", Sha1, CommitSha, IsSigned: true, IsNotarizedOrStoreSigned: true),
            new PlatformPackageAttestation(CertificationPlatformKind.MobileIos, "Tapal-0.3.0-ios-arm64.ipa", Sha2, CommitSha, IsSigned: true, IsNotarizedOrStoreSigned: true),
            new PlatformPackageAttestation(CertificationPlatformKind.MobileAndroid, "Tapal-0.3.0-android-arm64.aab", Sha3, CommitSha, IsSigned: true, IsNotarizedOrStoreSigned: true),
        };

        var validEvidence = new[]
        {
            new ScenarioEvidenceArtifact("mail-onboarding-desktop", CertificationPlatformKind.DesktopMacOs, "evidence/macos/onboarding.png", Sha1, signedAt),
            new ScenarioEvidenceArtifact("mail-onboarding-ios", CertificationPlatformKind.MobileIos, "evidence/ios/onboarding.png", Sha2, signedAt),
            new ScenarioEvidenceArtifact("mail-onboarding-android", CertificationPlatformKind.MobileAndroid, "evidence/android/onboarding.png", Sha3, signedAt),
        };

        var independentReviewer = new ReviewerSignOffRecord("qa-lead-independent", "mac-mini-release-host-02", signedAt, IsIndependentFromBuilder: true);
        var validBundle = new ReleaseCertificationBundle("0.3.0", ReleaseChannel.Beta, validPackages, validEvidence, independentReviewer, OpenP0Count: 0, OpenP1Count: 0, evaluatedAt);

        var pass = ReleaseCertificationVerifier.Verify(validBundle);
        Assert.True(pass.Passed);
        Assert.Empty(pass.FailureCodes);
        Assert.All(pass.Gates, gate => Assert.True(gate.Passed));

        // Fail-closed checks: null, open P1, self-attested reviewer, template marker, missing Android, invalid SHA-256.
        Assert.False(ReleaseCertificationVerifier.Verify(null).Passed);

        var withP1 = ReleaseCertificationVerifier.Verify(validBundle with { OpenP1Count = 1 });
        Assert.False(withP1.Passed);
        Assert.Contains("open_p0_or_p1_defects_present", withP1.FailureCodes);

        var selfAttested = ReleaseCertificationVerifier.Verify(validBundle with
        {
            Reviewer = independentReviewer with { IsIndependentFromBuilder = false }
        });
        Assert.False(selfAttested.Passed);
        Assert.Contains("reviewer_or_host_attestation_invalid_or_self_attested", selfAttested.FailureCodes);

        var templateReviewer = ReleaseCertificationVerifier.Verify(validBundle with
        {
            Reviewer = independentReviewer with { ReviewerId = "TBD" }
        });
        Assert.False(templateReviewer.Passed);

        var missingAndroid = ReleaseCertificationVerifier.Verify(validBundle with
        {
            Packages = validPackages[..2],
            EvidenceArtifacts = validEvidence[..2]
        });
        Assert.False(missingAndroid.Passed);
        Assert.Contains("missing_desktop_ios_or_android_certification_coverage", missingAndroid.FailureCodes);

        var badHash = ReleaseCertificationVerifier.Verify(validBundle with
        {
            EvidenceArtifacts = [validEvidence[0] with { ScreenshotSha256 = "not-a-sha256" }, validEvidence[1], validEvidence[2]]
        });
        Assert.False(badHash.Passed);

        // Integration with TapalReleasePlan.Evaluate overload.
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["TAPAL_MACOS_CODESIGN_IDENTITY"] = "Developer ID",
            ["TAPAL_APPLE_ID"] = "rel@example.test",
            ["TAPAL_APPLE_TEAM_ID"] = "TEAM123456",
            ["TAPAL_APPLE_APP_PASSWORD"] = "app-pw",
            ["TAPAL_WINDOWS_CERT_PATH"] = "win.pfx",
            ["TAPAL_WINDOWS_CERT_PASSWORD"] = "win-pw",
        };
        var reportWithoutBundle = TapalReleasePlan.Evaluate(ReleaseChannel.Beta, env, certification: null);
        Assert.False(reportWithoutBundle.IsReady);

        var reportWithBundle = TapalReleasePlan.Evaluate(ReleaseChannel.Beta, env, validBundle);
        Assert.All(
            reportWithBundle.Gates.Where(g => g.Name.StartsWith("Certification ", StringComparison.Ordinal)),
            g => Assert.True(g.Passed));
        Assert.Contains(reportWithBundle.Gates, g => !g.Passed && g.Name == "Auto-update promotion");
    }

    [Fact]
    public void PublicExportJournalTrustPolicy_requires_distinct_signer_and_external_monotonic_witness_L1973()
    {
        var valid = new PublicExportJournalTrustRequest(
            SignerKind: PublicExportSignerKind.DistinctPrincipalVerifiedSigner,
            ExporterPrincipalId: "builder-uid-501",
            SignerPrincipalId: "release-verifier-principal-02",
            SigningKeyId: "tapal-export-key-2026-12",
            IsSigningKeyRevokedOrUnavailable: false,
            HasOriginalVolumeReadbackVerification: true,
            ExternalWitnessAnchorId: "witness-anchor-immutable-01",
            PreviousWitnessedSequence: 41,
            CurrentHeadSequence: 42,
            CanonicalReservationSha256: Sha1,
            OrderedEventHeadSha256: Sha2,
            FinalManifestSha256: Sha3,
            DetachedSignature: "sig-v1-valid-payload");

        var admitted = PublicExportJournalTrustPolicy.Evaluate(valid);
        Assert.True(admitted.IsAuthenticatedAllowed);
        Assert.Equal(PublicExportJournalTrustDisposition.AdmittedDistinctSignerAndWitness, admitted.Disposition);

        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldSameUidSignerForbidden,
            PublicExportJournalTrustPolicy.Evaluate(valid with { SignerKind = PublicExportSignerKind.SameUidLocalKey }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldSameUidSignerForbidden,
            PublicExportJournalTrustPolicy.Evaluate(valid with { SignerPrincipalId = "builder-uid-501" }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldHashChainOnlyInsufficient,
            PublicExportJournalTrustPolicy.Evaluate(valid with { SignerKind = PublicExportSignerKind.HashChainOnly }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldSignerOutageOrRevokedKey,
            PublicExportJournalTrustPolicy.Evaluate(valid with { IsSigningKeyRevokedOrUnavailable = true }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldMissingExternalWitnessHead,
            PublicExportJournalTrustPolicy.Evaluate(valid with { HasOriginalVolumeReadbackVerification = false }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldNonMonotonicOrRollbackHead,
            PublicExportJournalTrustPolicy.Evaluate(valid with { CurrentHeadSequence = 41 }).Disposition);
        Assert.Equal(
            PublicExportJournalTrustDisposition.HeldDigestOrSignatureInvalid,
            PublicExportJournalTrustPolicy.Evaluate(valid with { FinalManifestSha256 = "short" }).Disposition);
    }

    [Fact]
    public void AntigravityCliLifecyclePolicy_holds_direct_placement_and_requires_two_file_pair_and_agy_verify_L2294()
    {
        const string validPluginJson = """{"name":"tapal-mcp","description":"Connects Antigravity CLI agents to the local Tapal mail client."}""";
        const string validMcpJson = """{"mcpServers":{"tapal":{"command":"/Applications/Tapal.app/Contents/MacOS/Tapal","args":["--mcp-stdio"],"env":{"TAPAL_MCP_TOKEN":"tok"}}}}""";

        var incomplete = AntigravityCliLifecyclePolicy.Evaluate(
            "/Users/example/.gemini/antigravity-cli/plugins/tapal-mcp",
            validPluginJson,
            "{}",
            AntigravityCliInstallRoute.OfficialAgyPluginInstallCli);
        Assert.Equal(AntigravityCliLifecycleStatus.RejectedIncompleteTwoFilePair, incomplete.Status);
        Assert.False(incomplete.TwoFilePairStructurallyValid);
        Assert.False(incomplete.ClaimsActiveOrManagedInstallation);

        var directPlacement = AntigravityCliLifecyclePolicy.Evaluate(
            "/Users/example/.gemini/antigravity-cli/plugins/tapal-mcp",
            validPluginJson,
            validMcpJson,
            AntigravityCliInstallRoute.DirectStagedDirectoryPlacement);
        Assert.Equal(AntigravityCliLifecycleStatus.HeldUnverifiedDirectPlacement, directPlacement.Status);
        Assert.True(directPlacement.TwoFilePairStructurallyValid);
        Assert.False(directPlacement.ClaimsActiveOrManagedInstallation);
        Assert.Contains("agy plugin install", directPlacement.RecommendedCommand, StringComparison.Ordinal);

        var agyCliRoute = AntigravityCliLifecyclePolicy.Evaluate(
            "/Users/example/.gemini/antigravity-cli/plugins/tapal-mcp",
            validPluginJson,
            validMcpJson,
            AntigravityCliInstallRoute.OfficialAgyPluginInstallCli,
            hostExecutionVerified: false);
        Assert.Equal(AntigravityCliLifecycleStatus.HeldAwaitingHostExecutionAcceptance, agyCliRoute.Status);
        Assert.True(agyCliRoute.TwoFilePairStructurallyValid);
        Assert.False(agyCliRoute.ClaimsActiveOrManagedInstallation);
    }

    [Fact]
    public async Task FrameworkWave24_TapalWorkspaceOwnerConsentGate_enforces_fail_closed_local_and_cloud_gating()
    {
        var gate = new TapalWorkspaceOwnerConsentGate(AiWorkspaceConsentStatus.Denied, "ws-tapal-main", initialGeneration: 1);
        Assert.False(gate.TryAuthorize("runtime_open", requiresCloudEgress: false).IsAuthorized);

        var cloudChat = new CountingCloudChatClient();
        var localEmbed = new CountingLocalEmbeddingClient();
        var permissivePolicy = new StaticAnalysisPolicy(new AiAnalysisOptions(IsEnabled: true, UseLocalEmbeddings: true, AllowCloudConnectors: true));

        var validCreds = new TapalCloudAiCredentialProvider(
            permissivePolicy,
            (key, _) => Task.FromResult<string?>(
                key == TapalCloudAiCredentialProvider.BuildSecretKey("cloud:default") ? "test-cloud-api-key" : null));

        var client = TapalUnifiedAiClient.CreateGoverned(
            analysisPolicy: permissivePolicy,
            options: new UnifiedAiServiceOptions
            {
                DefaultRoutingPolicy = AiRoutingPolicy.OfflineOnlyDefault,
                AllowCloudEgress = true,
                RequireSystem1PiiGuard = true,
            },
            cloudCredentialProvider: validCreds,
            rawCloudChatClient: cloudChat,
            localEmbeddingClient: localEmbed,
            consentGate: gate);

        Assert.Same(gate, client.ConsentGate);

        // 1. Denied consent fails closed before local embeddings or cloud chat run.
        var deniedChat = await client.CompleteChatAsync(
            new AiChatRequest([new AiChatMessage(AiChatRole.User, "Draft response")], AiRoutingPolicy.HybridWithPiiGuardDefault(allowCloudEgress: true)),
            CancellationToken.None);
        Assert.False(deniedChat.Succeeded);
        Assert.Equal("workspace_owner_consent_denied", deniedChat.ErrorCode);
        Assert.Equal(0, cloudChat.CallCount);

        var deniedEmb = await client.CreateEmbeddingsAsync(
            new AiEmbeddingRequest(["Quarterly invoice"], AiRoutingPolicy.OfflineOnlyDefault),
            CancellationToken.None);
        Assert.False(deniedEmb.Succeeded);
        Assert.Equal("workspace_owner_consent_denied", deniedEmb.ErrorCode);
        Assert.Equal(0, localEmbed.CallCount);

        // 2. Local-only consent permits local embeddings while continuing to refuse cloud egress.
        gate.AuthorizeLocalOnly("ws-tapal-main");
        Assert.Equal(2UL, gate.CurrentGeneration);
        var localEmb = await client.CreateEmbeddingsAsync(
            new AiEmbeddingRequest(["Quarterly invoice"], AiRoutingPolicy.OfflineOnlyDefault),
            CancellationToken.None);
        Assert.True(localEmb.Succeeded, localEmb.ErrorMessage);
        Assert.Equal(1, localEmbed.CallCount);

        var blockedCloud = await client.CompleteChatAsync(
            new AiChatRequest([new AiChatMessage(AiChatRole.User, "Escalate to cloud")], AiRoutingPolicy.HybridWithPiiGuardDefault(allowCloudEgress: true)),
            CancellationToken.None);
        Assert.False(blockedCloud.Succeeded);
        Assert.Equal("workspace_owner_consent_denied", blockedCloud.ErrorCode);
        Assert.Equal(0, cloudChat.CallCount);

        // 3. Explicit cloud authorization permits governed cloud chat with System-1 redaction.
        gate.AuthorizeWithCloudEgress("ws-tapal-main");
        Assert.Equal(3UL, gate.CurrentGeneration);
        var cloudOk = await client.CompleteChatAsync(
            new AiChatRequest([new AiChatMessage(AiChatRole.User, "Reply to user@example.test")], AiRoutingPolicy.CloudFallbackDefault(allowCloudEgress: true)),
            CancellationToken.None);
        Assert.True(cloudOk.Succeeded, cloudOk.ErrorMessage);
        Assert.Equal(1, cloudChat.CallCount);

        // 4. Revocation increments generation and blocks OpenStagedAsync before native runtime open.
        gate.Revoke();
        Assert.Equal(4UL, gate.CurrentGeneration);

        var scratchDir = Path.Combine(AppContext.BaseDirectory, ".w52-scratch", $"w52-consent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchDir);
        try
        {
            var binding = new CanonicalLocalInstanceRoleBinding(
                LocalInstanceRole.Development,
                LocalInstanceHostKind.Desktop,
                "tapal-w52-unit",
                scratchDir,
                ".instance.lock");

            await using var staged = await TapalUnifiedAiClient.OpenStagedAsync(
                permissivePolicy,
                binding,
                options: new UnifiedAiServiceOptions
                {
                    AllowStagedNativeRuntimeOpen = true,
                    DefaultRoutingPolicy = AiRoutingPolicy.OfflineOnlyDefault,
                },
                ct: CancellationToken.None,
                consentGate: gate);
            Assert.False(staged.Registration.RuntimeOpenAttempted);
            Assert.Equal("workspace_owner_consent_revoked", staged.Registration.RuntimeOpenError);
            Assert.Same(gate, staged.ConsentGate);
        }
        finally
        {
            TryDeleteDirectory(scratchDir);
        }
    }

    [Fact]
    public void FrameworkWave24_R645_and_R767_sdk_public_source_and_pkcs_confinement_lockstep()
    {
        var root = RepositoryRoot();
        using var globalDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        Assert.Equal("10.0.405", globalDoc.RootElement.GetProperty("sdk").GetProperty("version").GetString());

        using var publicSourceDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "scripts", "public-source.json")));
        Assert.Equal(
            "d7d7c075873939f8dcb6bb31c3f641dc49f3ac8b0cf9da6373ea6e75def3812c",
            publicSourceDoc.RootElement.GetProperty("frameworkControlSha256").GetString());

        var mimeProj = File.ReadAllText(Path.Combine(root, "src", "Tapal.Mime", "Tapal.Mime.csproj"));
        Assert.Contains("System.Security.Cryptography.Pkcs", mimeProj, StringComparison.Ordinal);

        foreach (var nonMimeProj in new[] { "Tapal.Ai", "Tapal.Data", "Tapal.Domain", "Tapal.Mcp", "Tapal.Release", "Tapal.UI" })
        {
            var csproj = File.ReadAllText(Path.Combine(root, "src", nonMimeProj, $"{nonMimeProj}.csproj"));
            Assert.DoesNotContain("System.Security.Cryptography.Pkcs", csproj, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TapalTheme_reconciled_has_zero_duplicate_selectors_and_high_contrast_precedence_over_dark_L2008()
    {
        var root = RepositoryRoot();
        var themeDoc = XDocument.Load(Path.Combine(root, "src", "Tapal.UI", "Styles", "TapalTheme.axaml"));
        var styles = themeDoc.Root!.Elements().Where(e => e.Name.LocalName == "Style").ToList();

        var seenSelectors = new HashSet<string>(StringComparer.Ordinal);
        var duplicateSelectors = new List<string>();
        var highContrastOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        var darkAfterHighContrast = new List<string>();

        for (var i = 0; i < styles.Count; i++)
        {
            var selector = (string?)styles[i].Attribute("Selector") ?? string.Empty;
            if (!seenSelectors.Add(selector))
                duplicateSelectors.Add(selector);

            if (selector.StartsWith("Grid.AppRoot.HighContrast", StringComparison.Ordinal))
            {
                var suffix = selector["Grid.AppRoot.HighContrast".Length..].Trim();
                highContrastOrder[suffix] = i;
            }
            else if (selector.StartsWith("Grid.AppRoot.DarkTheme", StringComparison.Ordinal))
            {
                var suffix = selector["Grid.AppRoot.DarkTheme".Length..].Trim();
                if (highContrastOrder.ContainsKey(suffix))
                    darkAfterHighContrast.Add(selector);
            }
        }

        Assert.Empty(duplicateSelectors);
        Assert.Empty(darkAfterHighContrast);
        Assert.Contains(seenSelectors, s => s.Contains("controls|LabeledTextField", StringComparison.Ordinal) && s.Contains("HighContrast", StringComparison.Ordinal));
        Assert.Contains(seenSelectors, s => s.Contains("controls|LabeledTextField", StringComparison.Ordinal) && s.Contains("DarkTheme", StringComparison.Ordinal));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Could not locate Tapal.slnx.");
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent, recursive: false);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class StaticAnalysisPolicy(AiAnalysisOptions options) : IAiAnalysisPolicy
    {
        public Task<AiAnalysisOptions> ApplyAsync(AiAnalysisOptions requested, CancellationToken cancellationToken) =>
            Task.FromResult(new AiAnalysisOptions(
                IsEnabled: options.IsEnabled && requested.IsEnabled,
                UseLocalEmbeddings: options.UseLocalEmbeddings && requested.UseLocalEmbeddings,
                AllowCloudConnectors: options.AllowCloudConnectors && requested.AllowCloudConnectors,
                Limit: Math.Min(options.Limit, requested.Limit)));
    }

    private sealed class CountingCloudChatClient : IUnifiedAiChatClient
    {
        public int CallCount { get; private set; }

        public async IAsyncEnumerable<AiChatStreamChunk> StreamChatAsync(
            AiChatRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            CallCount++;
            await Task.Yield();
            yield return new AiChatStreamChunk(1, AiChatStreamDeltaKind.TextDelta, TextDelta: "Cloud ok", ExecutedBackend: AiBackendKind.CloudProvider);
            yield return new AiChatStreamChunk(2, AiChatStreamDeltaKind.Completed, ExecutedBackend: AiBackendKind.CloudProvider);
        }

        public async Task<AiChatCompletionResult> CompleteChatAsync(AiChatRequest request, CancellationToken ct = default)
        {
            var sb = new StringBuilder();
            await foreach (var chunk in StreamChatAsync(request, ct))
            {
                if (chunk.Kind == AiChatStreamDeltaKind.TextDelta && chunk.TextDelta is not null)
                    sb.Append(chunk.TextDelta);
            }

            return new AiChatCompletionResult(true, sb.ToString(), ImmutableArray<AiToolCall>.Empty, null, null, AiBackendKind.CloudProvider, null);
        }
    }

    private sealed class CountingLocalEmbeddingClient : IUnifiedAiEmbeddingClient
    {
        public int CallCount { get; private set; }

        public Task<AiEmbeddingResponse> CreateEmbeddingsAsync(AiEmbeddingRequest request, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(new AiEmbeddingResponse(
                Succeeded: true,
                Vectors: [new AiEmbeddingVector(0, [1.0f, 0.0f])],
                Dimensions: 2,
                ExecutedBackend: AiBackendKind.LocalAvaCore,
                ModelProvenance: new ProviderModelProvenance("ava-core-local", "v1", null)));
        }
    }
}
