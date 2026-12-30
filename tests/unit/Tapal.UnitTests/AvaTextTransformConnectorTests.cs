// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.AI.Abstractions;
using Innvt.Framework.AI.Ava;
using Tapal.Ai;
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class AvaTextTransformConnectorTests
{
    [Fact]
    public async Task Disabled_by_default_connector_fails_closed_without_touching_native_api()
    {
        var connector = new AvaTextTransformConnector();

        Assert.Equal(AiConnectorKind.LocalLlm, connector.Descriptor.Kind);
        Assert.False(connector.Descriptor.IsEnabled);
        Assert.False(connector.Descriptor.SendsMailContentOffDevice);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connector.GenerateAsync(CreateRequest("proofread", "Check this draft."), CancellationToken.None));

        Assert.Contains("disabled", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("translate")]
    [InlineData("Proofread")]
    [InlineData(" REWRITE ")]
    public async Task Supported_q2_purposes_succeed_and_release_native_buffers(string purpose)
    {
        var api = new FakeAvaNativeApi
        {
            NextEventPayload = """{"status":"ok","text":"Revised message body.","keyPoints":["Polished phrasing"]}"""
        };
        var connector = new AvaTextTransformConnector(api, "/tmp/ava-state", isEnabled: true);

        var result = await connector.GenerateAsync(
            CreateRequest(purpose, "Original draft text."),
            CancellationToken.None);

        Assert.Equal("Revised message body.", result.Summary);
        Assert.Equal(["Polished phrasing"], result.KeyPoints);
        Assert.Equal(1, api.OpenCalls);
        Assert.Equal(1, api.SubmitCalls);
        Assert.Equal(1, api.BufferReleaseCalls);
        Assert.Equal(1, api.ShutdownCalls);
        Assert.Equal(1, api.CloseCalls);
        Assert.Contains("\"operation\":\"", api.LastSubmittedJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("summarize")]
    [InlineData("triage")]
    [InlineData("")]
    public async Task Unsupported_purpose_is_rejected_before_native_open(string purpose)
    {
        var api = new FakeAvaNativeApi();
        var connector = new AvaTextTransformConnector(api, "/tmp/ava-state", isEnabled: true);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            connector.GenerateAsync(CreateRequest(purpose, "Hello world"), CancellationToken.None));

        Assert.Equal(0, api.OpenCalls);
    }

    [Fact]
    public async Task Attachment_bearing_message_is_rejected_for_q2_v1()
    {
        var api = new FakeAvaNativeApi();
        var connector = new AvaTextTransformConnector(api, "/tmp/ava-state", isEnabled: true);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            connector.GenerateAsync(CreateRequest("rewrite", "See attached.", hasAttachments: true), CancellationToken.None));

        Assert.Equal(0, api.OpenCalls);
    }

    [Fact]
    public async Task Oversized_input_is_rejected_before_native_open()
    {
        var api = new FakeAvaNativeApi();
        var connector = new AvaTextTransformConnector(api, "/tmp/ava-state", isEnabled: true);
        var oversized = new string('a', AvaTextTransformConnector.MaximumInputUtf8Bytes + 1);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            connector.GenerateAsync(CreateRequest("proofread", oversized), CancellationToken.None));

        Assert.Equal(0, api.OpenCalls);
    }

    [Theory]
    [InlineData(AvaStatus.VersionMismatch)]
    [InlineData(AvaStatus.Internal)]
    public async Task Non_ok_open_or_poll_status_fails_closed_without_echoing_input(AvaStatus failureStatus)
    {
        var secretPhrase = "Confidential-Board-Memo-Token";
        var api = new FakeAvaNativeApi
        {
            OpenStatus = failureStatus,
            AbiVersionValue = failureStatus == AvaStatus.VersionMismatch ? 99u : AvaAbiConstants.ExpectedAbiVersion
        };
        var connector = new AvaTextTransformConnector(api, "/tmp/ava-state", isEnabled: true);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connector.GenerateAsync(CreateRequest("proofread", secretPhrase), CancellationToken.None));

        Assert.DoesNotContain(secretPhrase, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exhausted_empty_polls_fail_closed_and_still_shutdown_and_close()
    {
        var api = new FakeAvaNativeApi { ForceEmptyEvents = true };
        var connector = new AvaTextTransformConnector(
            api, "/tmp/ava-state", isEnabled: true, pollTimeoutMs: 5, maxPollAttempts: 3);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            connector.GenerateAsync(CreateRequest("translate", "Bonjour"), CancellationToken.None));

        Assert.Equal(3, api.NextEventCalls);
        Assert.Equal(1, api.ShutdownCalls);
        Assert.Equal(1, api.CloseCalls);
    }

    [Fact]
    public void Staged_ava_native_artifact_passes_live_mock_runtime_smoke_while_connector_stays_disabled_by_default()
    {
        var defaultConnector = new AvaTextTransformConnector();
        Assert.False(defaultConnector.Descriptor.IsEnabled);

        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            return;

        var manifestPath = Path.Combine(AppContext.BaseDirectory, "runtimes", "ava-native-handoff-manifest.json");
        Assert.True(File.Exists(manifestPath), $"Missing staged Ava manifest at '{manifestPath}'.");

        var stagedBinary = AvaNativeLibraryApi.TryResolveStagedPath();
        Assert.NotNull(stagedBinary);
        Assert.True(File.Exists(stagedBinary), $"Missing staged Ava binary at '{stagedBinary}'.");

        Assert.True(AvaNativeManifest.TryRead(manifestPath, out var manifest, out var readError), readError);
        Assert.NotNull(manifest);
        Assert.Null(readError);
        Assert.Equal(AvaNativeManifest.MultiRidSchema, manifest.Schema);
        Assert.Equal("osx-arm64", manifest.Rid);
        Assert.Equal("aarch64-apple-darwin", manifest.TargetTriple);
        Assert.Equal(24_029_104L, manifest.LibraryBytes);
        Assert.Equal("007891771774a8afee3128181b3e44d0f31ad2960939b5541913065b6bc1f6ac", manifest.LibrarySha256);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", manifest.LcUuid);
        Assert.True(manifest.MediaArtifactsV1);
        Assert.True(manifest.MemKernelV1);
        Assert.True(manifest.FirecrawlV1);
        Assert.True(manifest.Stage2Integrated);
        Assert.Equal(["global", "indic"], manifest.LanguageTracks);
        Assert.Equal(6, manifest.Stage2ModelsCount);
        Assert.Equal(56, manifest.TotalCatalogModels);
        Assert.Equal(19, manifest.ExportedSymbols.Count);
        foreach (var sym in AvaMemKernelAbiConstants.RequiredSymbolNames)
            Assert.Contains(sym, manifest.ExportedSymbols);
        foreach (var sym in AvaFirecrawlAbiConstants.RequiredSymbolNames)
            Assert.Contains(sym, manifest.ExportedSymbols);
        Assert.Equal("bounded-engine-lifetime", manifest.QualificationStage);
        Assert.True(manifest.RuntimeOpenQualified);
        Assert.True(manifest.BoundedEngineLifetimeQualified);
        Assert.True(manifest.LoaderSmokeVerified);
        Assert.True(manifest.TryVerifyBinary(stagedBinary!, out var verifyError), verifyError);
        Assert.Null(verifyError);

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "osx-arm64",
                out var perRidOsx,
                out var perRidOsxPath,
                out var perRidOsxError),
            perRidOsxError);
        Assert.NotNull(perRidOsx);
        Assert.EndsWith(
            Path.Combine("runtimes", "osx-arm64", "ava-native-handoff-manifest.json"),
            perRidOsxPath,
            StringComparison.Ordinal);
        Assert.Equal(AvaNativeManifest.ExpectedSchema, perRidOsx.Schema);
        Assert.Equal(24_029_104L, perRidOsx.LibraryBytes);
        Assert.Equal("007891771774a8afee3128181b3e44d0f31ad2960939b5541913065b6bc1f6ac", perRidOsx.LibrarySha256);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", perRidOsx.LcUuid);
        Assert.True(perRidOsx.FirecrawlV1);
        Assert.True(perRidOsx.MediaArtifactsV1);
        Assert.True(perRidOsx.MemKernelV1);
        Assert.True(perRidOsx.Stage2Integrated);
        Assert.Equal(["global", "indic"], perRidOsx.LanguageTracks);
        Assert.Equal(6, perRidOsx.Stage2ModelsCount);
        Assert.Equal(56, perRidOsx.TotalCatalogModels);
        Assert.Equal(19, perRidOsx.ExportedSymbols.Count);
        foreach (var sym in AvaMemKernelAbiConstants.RequiredSymbolNames)
            Assert.Contains(sym, perRidOsx.ExportedSymbols);
        Assert.True(perRidOsx.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var perRidVerifyError), perRidVerifyError);

        Assert.True(AvaNativeLibraryApi.TryLoadDefault(out var api, out var loadError), loadError);
        Assert.Null(loadError);
        Assert.NotNull(api);

        var tempRoot = Directory.CreateTempSubdirectory("tapal-ava-smoke-");
        try
        {
            var stateDir = Path.Combine(tempRoot.FullName, "state");
            var workspaceDir = Path.Combine(tempRoot.FullName, "workspace");
            Directory.CreateDirectory(stateDir);
            Directory.CreateDirectory(workspaceDir);

            var report = AvaRuntimeSmokeRunner.RunMockSmoke(
                api,
                new AvaRuntimeSmokeOptions(stateDir, workspaceDir, PollTimeoutMs: 250, MaxPollsPerCommand: 128));

            Assert.True(report.Succeeded, $"{report.FailureStep}: {report.FailureReason}");
            Assert.Null(report.FailureReason);
            Assert.Equal(AvaStatus.Ok, report.OpenStatus);
            Assert.Equal(AvaStatus.Ok, report.ShutdownStatus);
            Assert.Equal(AvaStatus.Ok, report.CloseStatus);
            Assert.False(string.IsNullOrWhiteSpace(report.WorkspaceId));
            Assert.False(string.IsNullOrWhiteSpace(report.SessionId));
            Assert.False(string.IsNullOrWhiteSpace(report.RunId));
            Assert.True(report.StreamedEventCount >= 1);
            Assert.True(report.SawTerminalRunEvent);
            Assert.False(report.IsOwnershipUnresolved);
            Assert.Empty(report.UnresolvedBufferIds);
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public void Staged_multi_rid_ava_native_artifacts_discover_and_verify_osx_arm64_and_linux_arm64()
    {
        var defaultConnector = new AvaTextTransformConnector();
        Assert.False(defaultConnector.Descriptor.IsEnabled);

        var stagedRids = AvaNativeLibraryApi.EnumerateStagedRids(AppContext.BaseDirectory);
        Assert.Equal(["android-arm64", "android-x64", "ios-arm64", "iossimulator-arm64", "osx-arm64"], stagedRids);

        var rootManifestPath = Path.Combine(AppContext.BaseDirectory, "runtimes", "ava-native-handoff-manifest.json");
        Assert.True(File.Exists(rootManifestPath), $"Missing staged root manifest at '{rootManifestPath}'.");

        Assert.True(AvaNativeManifest.TryReadForRid(rootManifestPath, "osx-arm64", out var rootOsx, out var rootOsxErr), rootOsxErr);
        Assert.NotNull(rootOsx);
        Assert.Equal(AvaNativeManifest.MultiRidSchema, rootOsx.Schema);
        Assert.Equal("libava_mobile_ffi.dylib", rootOsx.LibraryFilename);
        Assert.Equal(24_029_104L, rootOsx.LibraryBytes);
        Assert.Equal("007891771774a8afee3128181b3e44d0f31ad2960939b5541913065b6bc1f6ac", rootOsx.LibrarySha256);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", rootOsx.LcUuid);
        Assert.True(rootOsx.MediaArtifactsV1);
        Assert.True(rootOsx.MemKernelV1);
        Assert.True(rootOsx.FirecrawlV1);
        Assert.True(rootOsx.Stage2Integrated);
        Assert.Equal(["global", "indic"], rootOsx.LanguageTracks);
        Assert.Equal(6, rootOsx.Stage2ModelsCount);
        Assert.Equal(56, rootOsx.TotalCatalogModels);
        Assert.True(rootOsx.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var rootOsxVerifyErr), rootOsxVerifyErr);

        // linux-arm64 binaries were removed after the ava rename and await Docker linux/arm64 rebuild.
        Assert.False(AvaNativeManifest.TryReadStaged(AppContext.BaseDirectory, "linux-arm64", out _, out _, out _));
        Assert.False(AvaNativeManifest.TryReadForRid(rootManifestPath, "linux-arm64", out _, out _));
        using var rootDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(rootManifestPath));
        var pendingLinux = rootDoc.RootElement.GetProperty("targets").GetProperty("linux-arm64");
        Assert.Equal("libava_mobile_ffi.so", pendingLinux.GetProperty("library_filename").GetString());
        Assert.Equal("pending-linux-arm64-rebuild", pendingLinux.GetProperty("qualification_stage").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, pendingLinux.GetProperty("library_bytes").ValueKind);
        Assert.False(pendingLinux.GetProperty("runtime_open_qualified").GetBoolean());
        Assert.False(pendingLinux.GetProperty("loader_smoke_verified").GetBoolean());
    }

    [Fact]
    public void Staged_tri_arch_ava_native_artifacts_discover_and_verify_android_arm64()
    {
        Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);
        var stagedRids = AvaNativeLibraryApi.EnumerateStagedRids(AppContext.BaseDirectory);
        Assert.Equal(["android-arm64", "android-x64", "ios-arm64", "iossimulator-arm64", "osx-arm64"], stagedRids);

        var sharedNoticePath = Path.Combine(AppContext.BaseDirectory, "runtimes", "NOTICE");
        Assert.True(File.Exists(sharedNoticePath), $"Missing staged notice at {sharedNoticePath}");
        Assert.False(string.IsNullOrWhiteSpace(File.ReadAllText(sharedNoticePath)));

        var noticePath = AvaNativeLibraryApi.TryResolveStagedNoticePath(AppContext.BaseDirectory, "android-arm64");
        Assert.NotNull(noticePath);
        Assert.True(File.Exists(noticePath));

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "android-arm64",
                out var stagedAndroid,
                out var stagedManifestPath,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(stagedAndroid);
        Assert.False(string.IsNullOrWhiteSpace(stagedManifestPath));
        Assert.True(File.Exists(stagedManifestPath));
        Assert.Equal("android-arm64", stagedAndroid.Rid);
        Assert.Equal("aarch64-linux-android", stagedAndroid.TargetTriple);
        Assert.Equal("libava_mobile_ffi.so", stagedAndroid.LibraryFilename);
        Assert.Equal(17_668_128L, stagedAndroid.LibraryBytes);
        Assert.Equal("0cd4947f71e807ea9983947e5115f0095cc9b0cce675eac738da393e2839a565", stagedAndroid.LibrarySha256);
        Assert.True(stagedAndroid.MediaArtifactsV1);
        Assert.True(stagedAndroid.TryVerifyStagedBinary(AppContext.BaseDirectory, out var stagedBinaryPath, out var verifyErr), verifyErr);
        Assert.Equal(
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "runtimes", "android-arm64", "native", "libava_mobile_ffi.so")),
            Path.GetFullPath(stagedBinaryPath!));

        var rootManifestPath = Path.Combine(AppContext.BaseDirectory, "runtimes", "ava-native-handoff-manifest.json");
        Assert.True(File.Exists(rootManifestPath));
        Assert.True(AvaNativeManifest.TryReadForRid(rootManifestPath, "android-arm64", out var rootAndroid, out var rootAndroidErr), rootAndroidErr);
        Assert.NotNull(rootAndroid);
        Assert.Equal(AvaNativeManifest.MultiRidSchema, rootAndroid.Schema);
        Assert.Equal("aarch64-linux-android", rootAndroid.TargetTriple);
        Assert.Equal("libava_mobile_ffi.so", rootAndroid.LibraryFilename);
        Assert.Equal(17_668_128L, rootAndroid.LibraryBytes);
        Assert.Equal("0cd4947f71e807ea9983947e5115f0095cc9b0cce675eac738da393e2839a565", rootAndroid.LibrarySha256);
        Assert.True(rootAndroid.MediaArtifactsV1);
        Assert.True(rootAndroid.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var rootAndroidVerifyErr), rootAndroidVerifyErr);

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "android-x64",
                out var stagedAndroidX64,
                out _,
                out var stagedAndroidX64Err),
            stagedAndroidX64Err);
        Assert.NotNull(stagedAndroidX64);
        Assert.Equal("x86_64-linux-android", stagedAndroidX64.TargetTriple);
        Assert.Equal("libava_mobile_ffi.so", stagedAndroidX64.LibraryFilename);
        Assert.Equal(20_108_056L, stagedAndroidX64.LibraryBytes);
        Assert.Equal("bdaa410034b686b78e683294d54d7562ffc276e856a8d56e63ebb41b609d5c55", stagedAndroidX64.LibrarySha256);
        Assert.True(stagedAndroidX64.MediaArtifactsV1);
        Assert.True(stagedAndroidX64.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var x64VerifyErr), x64VerifyErr);
    }

    [Fact]
    public void Staged_quad_arch_ava_native_artifacts_discover_and_verify_ios_and_xcframework()
    {
        var defaultConnector = new AvaTextTransformConnector();
        Assert.False(defaultConnector.Descriptor.IsEnabled);

        var stagedRids = AvaNativeLibraryApi.EnumerateStagedRids(AppContext.BaseDirectory);
        Assert.Equal(["android-arm64", "android-x64", "ios-arm64", "iossimulator-arm64", "osx-arm64"], stagedRids);

        var sharedNoticePath = Path.Combine(AppContext.BaseDirectory, "runtimes", "NOTICE");
        Assert.True(File.Exists(sharedNoticePath), $"Missing staged notice at {sharedNoticePath}");
        var noticeBytes = File.ReadAllBytes(sharedNoticePath);
        Assert.Equal(16_553, noticeBytes.Length);
        Assert.Equal(
            "ecc18ea3b4b51610b1a9c102bbffcb92c22f32b3a2688b291ee9063a3861141a",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(noticeBytes)).ToLowerInvariant());

        foreach (var rid in new[] { "ios-arm64", "iossimulator-arm64" })
        {
            var resolvedNotice = AvaNativeLibraryApi.TryResolveStagedNoticePath(AppContext.BaseDirectory, rid);
            Assert.NotNull(resolvedNotice);
            Assert.True(File.Exists(resolvedNotice));
        }

        var rootManifestPath = Path.Combine(AppContext.BaseDirectory, "runtimes", "ava-native-handoff-manifest.json");
        Assert.True(File.Exists(rootManifestPath), $"Missing staged root manifest at '{rootManifestPath}'.");
        var rootManifestBytes = File.ReadAllBytes(rootManifestPath);
        Assert.Equal(10_595, rootManifestBytes.Length);
        Assert.Equal(
            "934584bf05097d29a50d9871a3724ba3eb816e1c91941936d00bab36b0fd95bc",
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rootManifestBytes)).ToLowerInvariant());

        using (var doc = System.Text.Json.JsonDocument.Parse(rootManifestBytes))
        {
            Assert.True(doc.RootElement.GetProperty("media_artifacts_v1").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("memkernel_abi_exported").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("firecrawl_abi_exported").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("stage2_integrated").GetBoolean());
            Assert.Equal(
                ["global", "indic"],
                doc.RootElement.GetProperty("language_tracks").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Equal(6, doc.RootElement.GetProperty("stage2_models_count").GetInt32());
            Assert.Equal(56, doc.RootElement.GetProperty("total_catalog_models").GetInt32());
            var limits = doc.RootElement.GetProperty("media_artifact_limits");
            Assert.Equal(8_388_608, limits.GetProperty("max_frame_bytes").GetInt32());
            Assert.Equal(16, limits.GetProperty("max_inputs_per_dispatch").GetInt32());
            Assert.Equal(16, limits.GetProperty("max_outputs_per_dispatch").GetInt32());
            var xcf = doc.RootElement.GetProperty("xcframework");
            Assert.Equal("AvaMobileFfi.xcframework", xcf.GetProperty("path").GetString());
            Assert.Equal("501fd11c7f2a63b53c944e054b09e89e18fe130ca5f9b6961ed6c533b3b10a46", xcf.GetProperty("info_plist_sha256").GetString());
            var slices = xcf.GetProperty("slices").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Equal(["ios-arm64", "ios-arm64-simulator"], slices);
        }

        var expectedIosTargets = new[]
        {
            (
                Rid: "ios-arm64",
                Triple: "aarch64-apple-ios",
                Bytes: 28_383_200L,
                Sha256: "ba2843fc0d902e9c8b630d03d885a65aa5b2cfc171a3e136a45f37876a152179"
            ),
            (
                Rid: "iossimulator-arm64",
                Triple: "aarch64-apple-ios-sim",
                Bytes: 27_389_704L,
                Sha256: "0d5e618af4bac7bf1249da55ecbeb9ce57b258aac5ee062763b67f6fd7f8e3bd"
            )
        };

        foreach (var expected in expectedIosTargets)
        {
            Assert.True(
                AvaNativeManifest.TryReadStaged(
                    AppContext.BaseDirectory,
                    expected.Rid,
                    out var stagedManifest,
                    out var stagedManifestPath,
                    out var stagedErr),
                stagedErr);
            Assert.NotNull(stagedManifest);
            Assert.False(string.IsNullOrWhiteSpace(stagedManifestPath));
            Assert.True(File.Exists(stagedManifestPath));
            Assert.Equal(expected.Rid, stagedManifest.Rid);
            Assert.Equal(expected.Triple, stagedManifest.TargetTriple);
            Assert.Equal("16.0", stagedManifest.MinimumOs);
            Assert.Equal("libava_mobile_ffi.a", stagedManifest.LibraryFilename);
            Assert.Equal(expected.Bytes, stagedManifest.LibraryBytes);
            Assert.Equal(expected.Sha256, stagedManifest.LibrarySha256);
            Assert.True(stagedManifest.MediaArtifactsV1);
            Assert.True(stagedManifest.TryVerifyStagedBinary(AppContext.BaseDirectory, out var stagedBinaryPath, out var verifyErr), verifyErr);
            Assert.Equal(
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "runtimes", expected.Rid, "native", "libava_mobile_ffi.a")),
                Path.GetFullPath(stagedBinaryPath!));

            Assert.True(AvaNativeManifest.TryReadForRid(rootManifestPath, expected.Rid, out var rootManifest, out var rootErr), rootErr);
            Assert.NotNull(rootManifest);
            Assert.Equal(AvaNativeManifest.MultiRidSchema, rootManifest.Schema);
            Assert.Equal(expected.Triple, rootManifest.TargetTriple);
            Assert.Equal("16.0", rootManifest.MinimumOs);
            Assert.Equal("libava_mobile_ffi.a", rootManifest.LibraryFilename);
            Assert.Equal(expected.Bytes, rootManifest.LibraryBytes);
            Assert.Equal(expected.Sha256, rootManifest.LibrarySha256);
            Assert.True(rootManifest.MediaArtifactsV1);
            Assert.True(rootManifest.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var rootVerifyErr), rootVerifyErr);
        }
    }

    [Fact]
    public void AvaCapabilitiesDiscovery_Parses_03_Protocol_And_Enforces_Strict_And_Q2_FailClosed_Invariants()
    {
        var api = new ProtocolV1FakeAvaNativeApi
        {
            CapabilitiesResultJson = BuildCapabilities03Json(includeUnknownProvider: true)
        };

        var discovery = AvaCapabilitiesDiscovery.QueryCapabilities(api, "/tmp/ava-caps-03", strict: false);

        Assert.True(discovery.Succeeded, discovery.ErrorMessage);
        Assert.Null(discovery.ErrorMessage);
        Assert.Equal(AvaStatus.Ok, discovery.OpenStatus);
        Assert.Equal(AvaStatus.Ok, discovery.ShutdownStatus);
        Assert.Equal(AvaStatus.Ok, discovery.CloseStatus);
        Assert.False(discovery.IsOwnershipUnresolved);
        Assert.Empty(discovery.UnresolvedBufferIds);
        Assert.Equal(1, api.ShutdownCalls);
        Assert.Equal(1, api.CloseCalls);
        Assert.Equal(0, api.ActiveBufferCount);

        var snapshot = Assert.IsType<AvaCapabilitiesSnapshot>(discovery.Snapshot);
        Assert.True(snapshot.SupportsV03);
        Assert.Equal([AvaProtocolVersionPair.V0_2, AvaProtocolVersionPair.V0_3], snapshot.SupportedVersions);
        Assert.Equal(AvaProtocolVersionPair.V0_2, snapshot.DefaultVersion);
        Assert.Equal(AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId, snapshot.NegotiatedNativeSchema);
        Assert.Equal(3, snapshot.ProviderDescriptors.Count);
        Assert.Null(snapshot.ProviderDescriptors["unknown"]);

        var mockDesc = Assert.IsType<AvaProviderDescriptorSnapshotV1>(snapshot.ProviderDescriptors["mock"]);
        Assert.Equal(AvaProviderDescriptorKind.Legacy, mockDesc.Kind);
        var appleDesc = Assert.IsType<AvaProviderDescriptorSnapshotV1>(snapshot.ProviderDescriptors["apple"]);
        Assert.Equal(AvaProviderDescriptorKind.Native, appleDesc.Kind);

        Assert.True(AvaCapabilitiesDiscovery.TryValidateProvider(snapshot, "mock", out var mockProvider, out var mockErr), mockErr);
        Assert.Equal(AvaCapabilitiesBindingKind.Model, mockProvider.BindingKind);
        Assert.True(AvaCapabilitiesDiscovery.TryValidateProvider(snapshot, "apple", out var appleProvider, out var appleErr), appleErr);
        Assert.Equal(AvaCapabilitiesBindingKind.SelectedNativeRuntime, appleProvider.BindingKind);
        Assert.Equal("apple_foundation_models", appleProvider.AdapterId);
        Assert.Equal(16_384UL, appleProvider.DeclaredLimits?.ContextRequestBytes?.Value);
        Assert.False(AvaCapabilitiesDiscovery.TryValidateProvider(snapshot, "unknown", out _, out _));

        Assert.False(AvaCapabilitiesDiscovery.TryValidateSnapshot(snapshot, out var strictErr, strict: true));
        Assert.Contains("unknown", strictErr, StringComparison.OrdinalIgnoreCase);

        var serialized = AvaCapabilitiesDiscovery.SerializeToJson(snapshot);
        using (var serializedDoc = JsonDocument.Parse(serialized))
        {
            Assert.True(serializedDoc.RootElement.GetProperty("supportsV03").GetBoolean());
            Assert.Equal(
                AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId,
                serializedDoc.RootElement.GetProperty("negotiatedNativeSchema").GetString());
        }

        // Strict query rejects unverified/unknown descriptor and still cleans up runtime.
        var strictApi = new ProtocolV1FakeAvaNativeApi
        {
            CapabilitiesResultJson = BuildCapabilities03Json(includeUnknownProvider: true)
        };
        var strictResult = AvaCapabilitiesDiscovery.QueryCapabilities(strictApi, "/tmp/ava-caps-strict", strict: true);
        Assert.False(strictResult.Succeeded);
        Assert.Null(strictResult.Snapshot);
        Assert.Equal(1, strictApi.ShutdownCalls);
        Assert.Equal(1, strictApi.CloseCalls);

        // Strict query succeeds when all advertised providers carry verified descriptors.
        var verifiedOnlyApi = new ProtocolV1FakeAvaNativeApi
        {
            CapabilitiesResultJson = BuildCapabilities03Json(includeUnknownProvider: false)
        };
        var verifiedOnlyResult = AvaCapabilitiesDiscovery.QueryCapabilities(verifiedOnlyApi, "/tmp/ava-caps-verified", strict: true);
        Assert.True(verifiedOnlyResult.Succeeded, verifiedOnlyResult.ErrorMessage);
        Assert.NotNull(verifiedOnlyResult.Snapshot);

        // Q2 default connector stays disabled regardless of capabilities discovery.
        Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);
        AssertAppCompositionRemainsQ2FailClosed();
    }

    [Fact]
    public void AvaCapabilitiesDiscovery_FailsClosed_On_Legacy02_SchemaMismatch_Or_TeardownFailure()
    {
        const string legacy02Json = """
        {
          "providers": {
            "mock": {
              "tools": false,
              "vision": false,
              "structured_output": false,
              "streaming": true
            }
          },
          "tools": ["file_read"],
          "task_delegate_scope": "actual_task_bound_normal_run_with_family_policy_review",
          "desktop_automation": false,
          "process_execution": false,
          "autonomy": "supervised"
        }
        """;

        var legacyApi = new ProtocolV1FakeAvaNativeApi { CapabilitiesResultJson = legacy02Json };
        var legacyResult = AvaCapabilitiesDiscovery.QueryCapabilities(legacyApi, "/tmp/ava-caps-02");
        Assert.False(legacyResult.Succeeded);
        Assert.Null(legacyResult.Snapshot);
        Assert.Contains("0.3", legacyResult.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, legacyApi.ShutdownCalls);
        Assert.Equal(1, legacyApi.CloseCalls);

        var badCloseApi = new ProtocolV1FakeAvaNativeApi
        {
            CapabilitiesResultJson = BuildCapabilities03Json(includeUnknownProvider: false),
            CloseStatus = AvaStatus.Busy
        };
        var badCloseResult = AvaCapabilitiesDiscovery.QueryCapabilities(badCloseApi, "/tmp/ava-caps-busy", strict: true);
        Assert.False(badCloseResult.Succeeded);
        Assert.Null(badCloseResult.Snapshot);
        Assert.Equal(AvaStatus.Busy, badCloseResult.CloseStatus);
        Assert.True(badCloseResult.IsOwnershipUnresolved);

        var parsed03 = new ProtocolV1FakeAvaNativeApi
        {
            CapabilitiesResultJson = BuildCapabilities03Json(includeUnknownProvider: false)
        };
        var okResult = AvaCapabilitiesDiscovery.QueryCapabilities(parsed03, "/tmp/ava-caps-schema", strict: true);
        Assert.True(okResult.Succeeded);
        var mismatchedSchema = okResult.Snapshot! with { NegotiatedNativeSchema = "urn:eva:proposal:provider-capabilities:0.2" };
        Assert.False(AvaCapabilitiesDiscovery.TryValidateSnapshot(mismatchedSchema, out var schemaErr, strict: false));
        Assert.Contains("schema mismatch", schemaErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Live_osx_arm64_AvaCapabilitiesDiscovery_Verifies_03_Protocol_While_Q2_Connector_Stays_Disabled()
    {
        Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);

        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            return;

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "osx-arm64",
                out var stagedOsx,
                out _,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(stagedOsx);
        Assert.Equal(24_029_104L, stagedOsx.LibraryBytes);
        Assert.Equal("007891771774a8afee3128181b3e44d0f31ad2960939b5541913065b6bc1f6ac", stagedOsx.LibrarySha256);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", stagedOsx.LcUuid);
        Assert.True(stagedOsx.MediaArtifactsV1);
        Assert.True(stagedOsx.FirecrawlV1);
        Assert.True(stagedOsx.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var binErr), binErr);

        Assert.True(AvaNativeLibraryApi.TryLoadDefault(out var api, out var loadError), loadError);
        Assert.NotNull(api);

        var tempRoot = Directory.CreateTempSubdirectory("tapal-ava-caps03-live-");
        try
        {
            var result = AvaCapabilitiesDiscovery.QueryCapabilities(api, tempRoot.FullName);

            Assert.True(result.Succeeded, result.ErrorMessage);
            Assert.Null(result.ErrorMessage);
            Assert.Equal(AvaStatus.Ok, result.OpenStatus);
            Assert.Equal(AvaStatus.Ok, result.ShutdownStatus);
            Assert.Equal(AvaStatus.Ok, result.CloseStatus);
            Assert.False(result.IsOwnershipUnresolved);
            Assert.Empty(result.UnresolvedBufferIds);

            var snapshot = Assert.IsType<AvaCapabilitiesSnapshot>(result.Snapshot);
            Assert.True(snapshot.SupportsV03);
            Assert.Contains(AvaProtocolVersionPair.V0_2, snapshot.SupportedVersions);
            Assert.Contains(AvaProtocolVersionPair.V0_3, snapshot.SupportedVersions);
            Assert.Equal(AvaProtocolVersionPair.V0_2, snapshot.DefaultVersion);
            Assert.Equal(AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId, snapshot.NegotiatedNativeSchema);
            Assert.Contains("file_read", snapshot.Tools);
            Assert.Contains("task_delegate", snapshot.Tools);
            Assert.False(snapshot.DesktopAutomation);
            Assert.False(snapshot.ProcessExecution);
            Assert.Equal("supervised", snapshot.Autonomy);

            Assert.True(snapshot.ProviderDescriptors.TryGetValue("mock", out var mockDescriptor));
            var typedMockDescriptor = Assert.IsType<AvaProviderDescriptorSnapshotV1>(mockDescriptor);
            Assert.Equal(AvaProviderDescriptorKind.Legacy, typedMockDescriptor.Kind);
            Assert.False(string.IsNullOrWhiteSpace(typedMockDescriptor.Fingerprint));

            Assert.True(snapshot.Profiles.TryGetValue("mock", out var mockProfile));
            Assert.Equal(AvaCapabilitiesBindingKind.Model, mockProfile.BindingKind);
            Assert.Equal(AvaProviderDescriptorKind.Legacy, mockProfile.DescriptorKind);

            Assert.True(
                AvaCapabilitiesDiscovery.TryValidateProvider(snapshot, "mock", out var validatedMock, out var mockErr),
                mockErr);
            Assert.True(validatedMock.Capabilities.Streaming);

            var json = AvaCapabilitiesDiscovery.SerializeToJson(snapshot);
            Assert.Contains(AvaCapabilitiesProtocolConstants.NegotiatedNativeSchemaId, json, StringComparison.Ordinal);

            Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);
            AssertAppCompositionRemainsQ2FailClosed();
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task Live_osx_arm64_MediaArtifactsV1_Capability_And_FailClosed_Confinement_Verified_While_Q2_Stays_Disabled()
    {
        Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);

        if (!OperatingSystem.IsMacOS() || RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
            return;

        // C# ADR-001 path confinement must reject traversal and rooted escapes before touching disk or FFI.
        foreach (var badEscape in new[] { "in/op0194b1a0live0001/../escape.png", "/etc/passwd" })
        {
            var escapeEx = Assert.Throws<AiMediaArtifactValidationException>(() =>
                AiMediaArtifactMediaPolicy.ValidateAndSplitRelativePath(AiMediaArtifactDirection.Input, badEscape));
            Assert.Equal(AiMediaArtifactRefusalCode.PathEscape, escapeEx.RefusalCode);
        }

        Assert.True(
            AvaNativeManifest.TryReadStaged(
                AppContext.BaseDirectory,
                "osx-arm64",
                out var stagedOsx,
                out _,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(stagedOsx);
        Assert.Equal(24_029_104L, stagedOsx.LibraryBytes);
        Assert.Equal("007891771774a8afee3128181b3e44d0f31ad2960939b5541913065b6bc1f6ac", stagedOsx.LibrarySha256);
        Assert.Equal("A7E17894-3253-318C-8105-111B907C3EA3", stagedOsx.LcUuid);
        Assert.True(stagedOsx.MediaArtifactsV1);
        Assert.True(stagedOsx.FirecrawlV1);
        Assert.True(stagedOsx.TryVerifyStagedBinary(AppContext.BaseDirectory, out _, out var binErr), binErr);

        var tempRoot = Directory.CreateTempSubdirectory("tapal-ava-media-w38-");
        try
        {
            var profileRoot = Path.Combine(tempRoot.FullName, "profile");
            Directory.CreateDirectory(profileRoot);

            var binding = new CanonicalLocalInstanceRoleBinding(
                LocalInstanceRole.Test,
                LocalInstanceHostKind.Desktop,
                "tapal-w38-media",
                profileRoot,
                ".instance.lock");

            await using var reg = await UnifiedAiHostFactory.OpenStagedAsync(
                binding,
                new UnifiedAiServiceOptions
                {
                    AllowStagedNativeRuntimeOpen = true,
                    StagedBaseDirectory = AppContext.BaseDirectory,
                    ReportedHardwareTier = AiHardwareTier.WorkstationHighMemory,
                    ReportedAvailableMemoryMegabytes = 16384,
                },
                ct: CancellationToken.None);

            Assert.True(reg.RuntimeOpenAttempted);
            Assert.True(reg.Client is IUnifiedAiMultimodalClient);

            var avail = await reg.AvailabilitySource.GetAvailabilityAsync(CancellationToken.None);
            Assert.True(avail.IsLocalAvaCoreReady, avail.DiagnosticNote);

            var services = new Dictionary<Type, object>();
            UnifiedAiHostFactory.RegisterServices(reg, (t, inst) => services[t] = inst);
            var store = Assert.IsAssignableFrom<IAiMediaArtifactScratchStore>(services[typeof(IAiMediaArtifactScratchStore)]);
            var multi = Assert.IsAssignableFrom<IUnifiedAiMultimodalClient>(services[typeof(IUnifiedAiMultimodalClient)]);

            var png = CreateMinimalPng(8, 8);
            const string nonce = "op0194b1a0tapal001";
            await using var lease = await store.StageInputsAsync(
                binding,
                nonce,
                [("crop_live", AiMediaArtifactRole.DocumentImage, "image/png", new MemoryStream(png))],
                ct: CancellationToken.None);

            // Cloud egress with media artifacts must fail closed before reaching native FFI.
            var cloudDenied = await multi.DispatchSpecialistAsync(
                new AiMultimodalSpecialistRequest(
                    "cat_12_doc_ocr_region",
                    "Extract text",
                    AiRoutingPolicy.HybridWithPiiGuardDefault(allowCloudEgress: true),
                    lease.StagedInputs,
                    OperationNonce: nonce),
                CancellationToken.None);
            Assert.False(cloudDenied.Succeeded);
            Assert.Equal(AiMediaArtifactRefusalCode.CloudEgressForbidden, cloudDenied.RefusalCode);

            // Valid local artifact passes media_artifacts_v1 capability probe and native FD confinement checks.
            var specRes = await multi.DispatchSpecialistAsync(
                new AiMultimodalSpecialistRequest(
                    "cat_12_doc_ocr_region",
                    "Extract equation",
                    AiRoutingPolicy.OfflineOnlyDefault,
                    lease.StagedInputs,
                    OperationNonce: nonce),
                CancellationToken.None);
            Assert.NotEqual(AiMediaArtifactRefusalCode.CapabilityUnsupported, specRes.RefusalCode);
            Assert.NotEqual(AiMediaArtifactRefusalCode.PathEscape, specRes.RefusalCode);
            Assert.NotEqual(AiMediaArtifactRefusalCode.DigestMismatch, specRes.RefusalCode);
            Assert.NotEqual(AiMediaArtifactRefusalCode.MagicMismatch, specRes.RefusalCode);

            // Tampered SHA-256 against the live staged PNG must be rejected fail-closed by native Rust.
            var tampered = lease.StagedInputs[0] with { Sha256Hex = new string('f', 64) };
            var digestDenied = await multi.DispatchSpecialistAsync(
                new AiMultimodalSpecialistRequest(
                    "cat_12_doc_ocr_region",
                    "Extract equation",
                    AiRoutingPolicy.OfflineOnlyDefault,
                    [tampered],
                    OperationNonce: nonce),
                CancellationToken.None);
            Assert.False(digestDenied.Succeeded);
            Assert.Equal(AiMediaArtifactRefusalCode.DigestMismatch, digestDenied.RefusalCode);

            Assert.True(await multi.UnloadLocalBrainAsync(CancellationToken.None));
            Assert.False(new AvaTextTransformConnector().Descriptor.IsEnabled);
            AssertAppCompositionRemainsQ2FailClosed();
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
                Directory.Delete(tempRoot.FullName, recursive: true);
        }
    }

    private static byte[] CreateMinimalPng(int width, int height)
    {
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;

        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WritePngChunk(ms, "IHDR"u8, ihdr);
        WritePngChunk(ms, "IDAT"u8, [0x78, 0x9C, 0x63, 0x60, 0x00, 0x00, 0x00, 0x02, 0x00, 0x01]);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream dest, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> payload)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        dest.Write(len);
        dest.Write(chunkType);
        dest.Write(payload);
        dest.Write([0, 0, 0, 0]);
    }

    private static void AssertAppCompositionRemainsQ2FailClosed()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        var compositionPath = Path.Combine(directory!.FullName, "src", "Tapal.Bootstrap", "AppCompositionRoot.cs");
        var source = File.ReadAllText(compositionPath);
        Assert.Contains("services.AddSingleton<IAiTextConnector, LocalHeuristicTextConnector>();", source, StringComparison.Ordinal);
        Assert.DoesNotContain("AvaTextTransformConnector", source, StringComparison.Ordinal);
    }

    private static string BuildCapabilities03Json(bool includeUnknownProvider)
    {
        var mockSha = new string('1', 64);
        var mockFixtureSha = new string('7', 64);
        var appleSha = new string('3', 64);

        var unknownProviderJson = includeUnknownProvider
            ? """
              ,
              "unknown": {
                "tools": false,
                "vision": false,
                "structured_output": false,
                "streaming": true
              }
              """
            : string.Empty;

        var unknownDescriptorJson = includeUnknownProvider
            ? """
              ,
              "unknown": null
              """
            : string.Empty;

        var unknownProfileJson = includeUnknownProvider
            ? """
              ,
              "unknown": {
                "binding_kind": null,
                "descriptor_kind": null,
                "fingerprint": null,
                "capabilities": {
                  "tools": false,
                  "vision": false,
                  "structured_output": false,
                  "streaming": true
                },
                "declared_limits": {
                  "context_request_bytes": null,
                  "output_tokens": null
                }
              }
              """
            : string.Empty;

        return $$"""
        {
          "providers": {
            "mock": {
              "tools": false,
              "vision": false,
              "structured_output": false,
              "streaming": true
            },
            "apple": {
              "tools": false,
              "vision": false,
              "structured_output": true,
              "streaming": true
            }{{unknownProviderJson}}
          },
          "tools": ["file_read", "task_delegate"],
          "task_delegate_scope": "actual_task_bound_normal_run_with_family_policy_review",
          "desktop_automation": false,
          "process_execution": false,
          "autonomy": "supervised",
          "provider_descriptors": {
            "mock": {
              "kind": "legacy",
              "fingerprint": "{{mockSha}}",
              "snapshot": {
                "descriptor_version": 1,
                "adapter_revision": "ava-scripted-mock-v1",
                "identity": {
                  "backend": "mock",
                  "fixture_sha256": "{{mockFixtureSha}}"
                },
                "capabilities": {
                  "tools": false,
                  "vision": false,
                  "structured_output": false,
                  "streaming": true
                }
              }
            },
            "apple": {
              "kind": "native",
              "fingerprint": "{{appleSha}}",
              "snapshot": {
                "native_descriptor_version": 1,
                "adapter_selection": "apple_foundation_models",
                "adapter_implementation_revision": null,
                "configuration": {
                  "config_version": 1,
                  "profile": "apple_on_device_system_default",
                  "declared_limits": {
                    "context_request_bytes": {
                      "value": 16384,
                      "provenance": "owner-byte-ceiling"
                    },
                    "output_tokens": {
                      "value": 512,
                      "provenance": "owner-output-ceiling"
                    }
                  }
                },
                "capabilities": {
                  "tools": false,
                  "vision": false,
                  "structured_output": true,
                  "streaming": true
                }
              }
            }{{unknownDescriptorJson}}
          },
          "eva_capabilities_protocol": {
            "supported_versions": [[0, 2], [0, 3]],
            "default_version": [0, 2],
            "negotiated_native_schema": "urn:eva:proposal:provider-capabilities:0.3",
            "profiles": {
              "mock": {
                "binding_kind": "model",
                "descriptor_kind": "legacy",
                "fingerprint": "{{mockSha}}",
                "fixture_sha256": "{{mockFixtureSha}}",
                "model_id": null,
                "capabilities": {
                  "tools": false,
                  "vision": false,
                  "structured_output": false,
                  "streaming": true
                },
                "declared_limits": {
                  "context_request_bytes": null,
                  "output_tokens": null
                }
              },
              "apple": {
                "binding_kind": "selected_native_runtime",
                "descriptor_kind": "native",
                "fingerprint": "{{appleSha}}",
                "runtime_profile_ref": "apple_on_device_system_default",
                "adapter_id": "apple_foundation_models",
                "adapter_revision": null,
                "model_id": null,
                "model_revision": null,
                "capabilities": {
                  "tools": false,
                  "vision": false,
                  "structured_output": true,
                  "streaming": true
                },
                "declared_limits": {
                  "context_request_bytes": {
                    "value": 16384,
                    "provenance": "owner-byte-ceiling"
                  },
                  "output_tokens": {
                    "value": 512,
                    "provenance": "owner-output-ceiling"
                  }
                },
                "declared_limit_units": {
                  "context_request_bytes": "neutral_request_json_utf8",
                  "output_tokens": "tokens"
                }
              }{{unknownProfileJson}}
            }
          }
        }
        """;
    }

    private sealed class ProtocolV1FakeAvaNativeApi : IAvaNativeApi
    {
        private readonly Dictionary<ulong, nint> _allocated = new();
        private readonly Queue<string> _queuedEnvelopes = new();
        private ulong _nextBufferId = 100;
        private ulong _nextOperationId = 1;

        public AvaModuleGeneration Generation { get; } = new(1);
        public bool IsPinnedForProcessLifetime { get; private set; }
        public required string CapabilitiesResultJson { get; init; }
        public AvaStatus CloseStatus { get; init; } = AvaStatus.Ok;
        public int ShutdownCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public int ActiveBufferCount => _allocated.Count;

        public uint AbiVersion() => AvaAbiConstants.ExpectedAbiVersion;

        public AvaStatus RuntimeOpen(ReadOnlySpan<byte> utf8Path, out ulong handle)
        {
            IsPinnedForProcessLifetime = true;
            handle = 17ul;
            return AvaStatus.Ok;
        }

        public AvaStatus Submit(ulong handle, ReadOnlySpan<byte> utf8Json, out ulong operation)
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var requestId = doc.RootElement.GetProperty("id").GetString()!;
            operation = _nextOperationId++;

            var responseEnvelope = $$"""
            {
              "version": 1,
              "kind": "response",
              "operation_id": {{operation}},
              "response": {
                "version": 1,
                "id": {{JsonSerializer.Serialize(requestId)}},
                "result": {{CapabilitiesResultJson}}
              }
            }
            """;

            var finishedEnvelope = $$"""
            {
              "version": 1,
              "kind": "operation_finished",
              "operation_id": {{operation}},
              "request_id": {{JsonSerializer.Serialize(requestId)}},
              "cancel_requested": false
            }
            """;

            _queuedEnvelopes.Enqueue(responseEnvelope);
            _queuedEnvelopes.Enqueue(finishedEnvelope);
            return AvaStatus.Ok;
        }

        public AvaStatus NextEvent(ulong handle, uint timeoutMs, out AvaNativeBuffer buffer)
        {
            if (_queuedEnvelopes.Count == 0)
            {
                buffer = default;
                return AvaStatus.Empty;
            }

            var bytes = Encoding.UTF8.GetBytes(_queuedEnvelopes.Dequeue());
            var ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            var id = _nextBufferId++;
            _allocated[id] = ptr;
            buffer = new AvaNativeBuffer(id, ptr, (ulong)bytes.Length);
            return AvaStatus.Ok;
        }

        public AvaStatus Cancel(ulong handle, ulong operation) => AvaStatus.Ok;

        public AvaStatus BufferRelease(ulong bufferId)
        {
            if (!_allocated.Remove(bufferId, out var ptr))
                return AvaStatus.NotFound;

            Marshal.FreeHGlobal(ptr);
            return AvaStatus.Ok;
        }

        public AvaStatus RuntimeShutdown(ulong handle)
        {
            ShutdownCalls++;
            return AvaStatus.Ok;
        }

        public AvaStatus RuntimeClose(ulong handle)
        {
            CloseCalls++;
            return CloseStatus;
        }
    }

    private static AiTextGenerationRequest CreateRequest(string purpose, string text, bool hasAttachments = false) =>
        new(
            purpose,
            [
                new MailMessageSummary(
                    "msg-1",
                    "acct-1",
                    "inbox",
                    "sender@example.com",
                    ["recipient@example.com"],
                    [],
                    "Subject line",
                    text,
                    DateTimeOffset.UtcNow,
                    IsRead: true,
                    IsFlagged: false,
                    HasAttachments: hasAttachments,
                    ThreadId: "thread-1")
            ],
            ExtraInstruction: null);

    private sealed class FakeAvaNativeApi : IAvaNativeApi
    {
        private readonly Dictionary<ulong, nint> _allocated = new();
        private ulong _nextBufferId = 10;

        public AvaModuleGeneration Generation { get; } = new(1);
        public bool IsPinnedForProcessLifetime { get; private set; }
        public uint AbiVersionValue { get; set; } = AvaAbiConstants.ExpectedAbiVersion;
        public AvaStatus OpenStatus { get; set; } = AvaStatus.Ok;
        public string NextEventPayload { get; set; } = """{"status":"ok","text":"ok"}""";
        public bool ForceEmptyEvents { get; set; }
        public string? LastSubmittedJson { get; private set; }

        public int OpenCalls { get; private set; }
        public int SubmitCalls { get; private set; }
        public int NextEventCalls { get; private set; }
        public int BufferReleaseCalls { get; private set; }
        public int ShutdownCalls { get; private set; }
        public int CloseCalls { get; private set; }

        public uint AbiVersion() => AbiVersionValue;

        public AvaStatus RuntimeOpen(ReadOnlySpan<byte> utf8Path, out ulong handle)
        {
            IsPinnedForProcessLifetime = true;
            OpenCalls++;
            handle = OpenStatus == AvaStatus.Ok ? 42ul : 0ul;
            return OpenStatus;
        }

        public AvaStatus Submit(ulong handle, ReadOnlySpan<byte> utf8Json, out ulong operation)
        {
            SubmitCalls++;
            LastSubmittedJson = Encoding.UTF8.GetString(utf8Json);
            operation = 7ul;
            return AvaStatus.Ok;
        }

        public AvaStatus NextEvent(ulong handle, uint timeoutMs, out AvaNativeBuffer buffer)
        {
            NextEventCalls++;
            if (ForceEmptyEvents)
            {
                buffer = default;
                return AvaStatus.Empty;
            }

            var bytes = Encoding.UTF8.GetBytes(NextEventPayload);
            var ptr = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            var id = _nextBufferId++;
            _allocated[id] = ptr;
            buffer = new AvaNativeBuffer(id, ptr, (ulong)bytes.Length);
            return AvaStatus.Ok;
        }

        public AvaStatus Cancel(ulong handle, ulong operation) => AvaStatus.Ok;

        public AvaStatus BufferRelease(ulong bufferId)
        {
            BufferReleaseCalls++;
            if (_allocated.Remove(bufferId, out var ptr))
                Marshal.FreeHGlobal(ptr);
            return AvaStatus.Ok;
        }

        public AvaStatus RuntimeShutdown(ulong handle)
        {
            ShutdownCalls++;
            return AvaStatus.Ok;
        }

        public AvaStatus RuntimeClose(ulong handle)
        {
            CloseCalls++;
            return AvaStatus.Ok;
        }
    }
}
