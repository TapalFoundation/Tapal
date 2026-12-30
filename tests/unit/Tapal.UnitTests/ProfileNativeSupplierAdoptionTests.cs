// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Platform.Desktop.Storage.Darwin;
using Tapal.Platform;

namespace Tapal.UnitTests;

public sealed class ProfileNativeSupplierAdoptionTests
{
    private const string ExpectedManifestSha256 = "e182297bc8e9d652f90b46821fddbcd436820665b38d355609ce98eadbeb6833";
    private const string ExpectedDarwinSha256 = "8ad177d77bcb1423b12a2b9af5d5dfd16919e918f0fc7d110b77188001f6bec1";
    private const long ExpectedDarwinBytes = 59_120L;
    private const string ExpectedAndroidArm64Sha256 = "2abe26fa87f3d5fbd46a7ad0bc379789681c3fcab2bcb5bf2b45102bf4c41274";
    private const long ExpectedAndroidArm64Bytes = 13_304L;
    private const string ExpectedAndroidX64Sha256 = "ab86e18d4ce3a05875df8e4f8e8e56b3c71b9711423e14342e2b279263f71b9d";
    private const long ExpectedAndroidX64Bytes = 12_768L;
    private const string ExpectedIosArm64Sha256 = "212ba9b5e391d39ad82adc2a3b474ccff4271e550e20ea93859798efaa0d3f78";
    private const long ExpectedIosArm64Bytes = 8_224L;
    private const string ExpectedIosSimulatorArm64Sha256 = "4f8e4a1c2800d520aefe7676472d24d450ecd7e76833cdc471ca5ff9e7f2c38b";
    private const long ExpectedIosSimulatorArm64Bytes = 8_224L;

    private static readonly string[] ExpectedAndroid12Exports =
    [
        "innvt_android_profile_getuid_v1",
        "innvt_android_profile_geteuid_v1",
        "innvt_android_profile_open_root_directory_v1",
        "innvt_android_profile_open_child_directory_v1",
        "innvt_android_profile_fstat_v1",
        "innvt_android_profile_child_nofollow_stat_v1",
        "innvt_android_profile_open_existing_readonly_v1",
        "innvt_android_profile_open_existing_sentinel_v1",
        "innvt_android_profile_create_sentinel_exclusive_v1",
        "innvt_android_profile_try_exclusive_lock_v1",
        "innvt_android_profile_close_once_v1",
        "innvt_android_profile_fsync_parent_v1",
    ];

    private static readonly string[] ExpectedIos12Exports =
    [
        "innvt_ios_profile_getuid_v1",
        "innvt_ios_profile_geteuid_v1",
        "innvt_ios_profile_open_root_directory_v1",
        "innvt_ios_profile_open_child_directory_v1",
        "innvt_ios_profile_fstat_v1",
        "innvt_ios_profile_child_nofollow_stat_v1",
        "innvt_ios_profile_open_existing_readonly_v1",
        "innvt_ios_profile_open_existing_sentinel_v1",
        "innvt_ios_profile_create_sentinel_exclusive_v1",
        "innvt_ios_profile_try_exclusive_lock_v1",
        "innvt_ios_profile_close_once_v1",
        "innvt_ios_profile_fsync_parent_v1",
    ];

    private static bool IsOsxArm64Host =>
        OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    [Fact]
    public void ProfileNativeTargets_And_AvaMobileTargets_Enforce_DefaultFalse_OptIn_Policies()
    {
        var appRoot = FindTapalAppRoot();
        var frameworkRoot = FindFrameworkRoot(appRoot);

        var profileTargetsDoc = XDocument.Load(Path.Combine(frameworkRoot, "eng", "Profile.Native.targets"));
        var darwinStageDefault = Assert.Single(profileTargetsDoc.Descendants("InnvtStageProfileDarwinNative"));
        Assert.Equal("false", darwinStageDefault.Value);
        Assert.Contains("== ''", (string?)darwinStageDefault.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var androidPackageDefault = Assert.Single(profileTargetsDoc.Descendants("InnvtPackageProfileAndroidNative"));
        Assert.Equal("false", androidPackageDefault.Value);
        Assert.Contains("== ''", (string?)androidPackageDefault.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var iosPackageDefault = Assert.Single(profileTargetsDoc.Descendants("InnvtPackageProfileIosNative"));
        Assert.Equal("false", iosPackageDefault.Value);
        Assert.Contains("== ''", (string?)iosPackageDefault.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var avaMobileTargetsDoc = XDocument.Load(Path.Combine(frameworkRoot, "eng", "Ava.Native.Mobile.targets"));
        var avaAndroidDefault = Assert.Single(avaMobileTargetsDoc.Descendants("InnvtPackageAvaAndroidNative"));
        Assert.Equal("false", avaAndroidDefault.Value);
        Assert.Contains("== ''", (string?)avaAndroidDefault.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var avaIosDefault = Assert.Single(avaMobileTargetsDoc.Descendants("InnvtPackageAvaIosNative"));
        Assert.Equal("false", avaIosDefault.Value);
        Assert.Contains("== ''", (string?)avaIosDefault.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var expectedAvaAbi1Symbols = new[]
        {
            "ava_abi_version",
            "ava_buffer_release",
            "ava_cancel",
            "ava_next_event",
            "ava_runtime_close",
            "ava_runtime_open",
            "ava_runtime_shutdown",
            "ava_submit"
        };
        var iosOptInItemGroup = Assert.Single(
            avaMobileTargetsDoc.Descendants("ItemGroup"),
            group => ((string?)group.Attribute("Condition") ?? string.Empty).Contains("$(InnvtPackageAvaIosNative)", StringComparison.Ordinal));
        Assert.Contains("== 'true'", (string?)iosOptInItemGroup.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        var registeredNativeSymbols = iosOptInItemGroup.Elements("ReferenceNativeSymbol").ToArray();
        Assert.Equal(expectedAvaAbi1Symbols.Length, registeredNativeSymbols.Length);
        Assert.Equal(
            expectedAvaAbi1Symbols,
            registeredNativeSymbols
                .Select(el => (string?)el.Attribute("Include") ?? string.Empty)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray());
        Assert.All(
            registeredNativeSymbols,
            el => Assert.Equal("Function", el.Element("SymbolType")?.Value));

        var dirTargetsDoc = XDocument.Load(Path.Combine(appRoot, "Directory.Build.targets"));
        var profileImport = Assert.Single(
            dirTargetsDoc.Descendants("Import"),
            el => string.Equals((string?)el.Attribute("Project"), "$(InnvtFrameworkRoot)/eng/Profile.Native.targets", StringComparison.Ordinal));
        var profileCondition = (string?)profileImport.Attribute("Condition") ?? string.Empty;
        Assert.Contains("'$(IsCrossTargetingBuild)' != 'true'", profileCondition, StringComparison.Ordinal);
        Assert.Contains("'$(IsTestProject)' == 'true'", profileCondition, StringComparison.Ordinal);
        Assert.Empty(dirTargetsDoc.Descendants("InnvtStageProfileDarwinNative"));
        Assert.Empty(dirTargetsDoc.Descendants("InnvtPackageProfileAndroidNative"));
        Assert.Empty(dirTargetsDoc.Descendants("InnvtPackageProfileIosNative"));

        var androidCsproj = XDocument.Load(Path.Combine(appRoot, "src", "Tapal.Platform.Android", "Tapal.Platform.Android.csproj"));
        var androidAvaMobileImport = Assert.Single(
            androidCsproj.Descendants("Import"),
            el => string.Equals((string?)el.Attribute("Project"), "$(InnvtFrameworkRoot)/eng/Ava.Native.Mobile.targets", StringComparison.Ordinal));
        Assert.Contains("_InnvtAvaMobileTargetsImported", (string?)androidAvaMobileImport.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(androidCsproj.Descendants("InnvtPackageAvaAndroidNative"));
        var androidProfileOptIn = Assert.Single(androidCsproj.Descendants("InnvtPackageProfileAndroidNative"));
        Assert.Equal("true", androidProfileOptIn.Value);

        var iosCsproj = XDocument.Load(Path.Combine(appRoot, "src", "Tapal.Platform.iOS", "Tapal.Platform.iOS.csproj"));
        var iosAvaMobileImport = Assert.Single(
            iosCsproj.Descendants("Import"),
            el => string.Equals((string?)el.Attribute("Project"), "$(InnvtFrameworkRoot)/eng/Ava.Native.Mobile.targets", StringComparison.Ordinal));
        Assert.Contains("_InnvtAvaMobileTargetsImported", (string?)iosAvaMobileImport.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(iosCsproj.Descendants("InnvtPackageAvaIosNative"));
        var iosProfileOptIn = Assert.Single(iosCsproj.Descendants("InnvtPackageProfileIosNative"));
        Assert.Equal("true", iosProfileOptIn.Value);

        var unitTestsCsproj = XDocument.Load(Path.Combine(appRoot, "tests", "unit", "Tapal.UnitTests", "Tapal.UnitTests.csproj"));
        var darwinTestOptIn = Assert.Single(unitTestsCsproj.Descendants("InnvtStageProfileDarwinNative"));
        Assert.Equal("true", darwinTestOptIn.Value);
        Assert.Contains("IsOSPlatform('OSX')", (string?)darwinTestOptIn.Parent?.Attribute("Condition") ?? string.Empty, StringComparison.Ordinal);

        var androidBridgePath = Path.Combine(appRoot, "src", "Tapal.Platform.Android", "AndroidProfileSupplierBridge.cs");
        Assert.True(File.Exists(androidBridgePath), $"Missing Android profile supplier bridge at '{androidBridgePath}'.");
        var androidBridgeSource = File.ReadAllText(androidBridgePath);
        Assert.Contains("AndroidProfileNativeSupplier.ExpectedLibraryFileName", androidBridgeSource, StringComparison.Ordinal);
        Assert.Contains("AndroidProfileNativeSupplier.ExpectedExportCount", androidBridgeSource, StringComparison.Ordinal);
        Assert.Contains("AndroidProfileNativeSupplier.ExpectedAbiVersion", androidBridgeSource, StringComparison.Ordinal);
        Assert.Contains("AndroidProfileNativeSupplier.ExpectedWireResultBytes", androidBridgeSource, StringComparison.Ordinal);
        Assert.Contains("AndroidProfileNativeSupplier.TryResolvePackagedLibraryPath", androidBridgeSource, StringComparison.Ordinal);
        Assert.Contains("AndroidProfileNativeSupplier.CreateImageHandle", androidBridgeSource, StringComparison.Ordinal);

        var iosBridgePath = Path.Combine(appRoot, "src", "Tapal.Platform.iOS", "IosProfileSupplierBridge.cs");
        Assert.True(File.Exists(iosBridgePath), $"Missing iOS profile supplier bridge at '{iosBridgePath}'.");
        var iosBridgeSource = File.ReadAllText(iosBridgePath);
        Assert.Contains("IosProfileNativeSupplier.ExpectedLibraryFileName", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.NativeLibraryName", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.TargetDeviceRid", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.TargetSimulatorRid", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.ExpectedMinimumOs", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.ExpectedExportCount", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.ExpectedAbiVersion", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.ExpectedWireResultBytes", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.MaxLeafBytes", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.ExpectedExports", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.TryValidateStagedLibraryPath", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.GetUid", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.GetEffectiveUid", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.OpenRootDirectory", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.OpenChildDirectory", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.StatDescriptor", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.StatChildWithoutFollowing", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.OpenExistingReadOnly", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.OpenExistingSentinel", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.CreateSentinelExclusive", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.TryExclusiveLock", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.CloseOnce", iosBridgeSource, StringComparison.Ordinal);
        Assert.Contains("IosProfileNativeSupplier.FsyncParent", iosBridgeSource, StringComparison.Ordinal);
    }

    [Fact]
    public void DarwinProfileSupplierBridge_Rejects_Invalid_Relative_Missing_And_Tampered_Paths()
    {
        Assert.Equal("libinnvt_profile_darwin.dylib", DarwinProfileSupplierBridge.ExpectedLibraryFileName);
        Assert.Equal("profile-native-manifest.json", DarwinProfileSupplierBridge.ManifestFileName);
        Assert.Equal("osx-arm64", DarwinProfileSupplierBridge.TargetRid);
        Assert.Equal(34, DarwinProfileSupplierBridge.ExpectedExportCount);

        Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
            "artifacts/native/profile",
            out DarwinProfileImageVerification? relativeVerification,
            out var relativeError));
        Assert.Null(relativeVerification);
        Assert.NotNull(relativeError);

        Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
            string.Empty,
            out _,
            out _,
            out var emptyError));
        Assert.NotNull(emptyError);

        Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
            "/tmp/invalid\0path",
            out _,
            out _,
            out var nulError));
        Assert.NotNull(nulError);

        Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
            Path.Combine(Path.GetTempPath(), $"tapal-missing-profile-{Guid.NewGuid():N}"),
            out _,
            out _,
            out var missingError));
        Assert.NotNull(missingError);

        var unboundProvider = DarwinProfileSupplierBridge.CreateUnboundLeaseProvider();
        var missingLockPath = Path.Combine(Path.GetTempPath(), $"tapal-unbound-{Guid.NewGuid():N}.lock");
        var unboundEx = Assert.Throws<ProcessProfileLeaseUnavailableException>(() => unboundProvider.Acquire(missingLockPath));
        Assert.Equal(ProcessProfileLeaseUnavailableReason.LockingUnverified, unboundEx.Reason);

        var segments = DarwinProfileSupplierBridge.CreateRootWalkSegments("/private/tmp", DarwinOwnerSelection.RootOrEffectiveUser);
        Assert.Equal(2, segments.Length);
        Assert.Equal("private", segments[0].SingleLeaf);
        Assert.Equal("tmp", segments[1].SingleLeaf);
        Assert.Throws<ArgumentException>(() => DarwinProfileSupplierBridge.CreateRootWalkSegments("relative/dir"));
        Assert.Throws<ArgumentException>(() => DarwinProfileSupplierBridge.CreateRootWalkSegments("/a/../b"));

        var appRoot = FindTapalAppRoot();
        var frameworkRoot = FindFrameworkRoot(appRoot);
        var darwinDir = Path.Combine(frameworkRoot, "artifacts", "native", "profile", "osx-arm64");
        var sourceManifest = Path.Combine(darwinDir, "profile-native-manifest.json");
        var sourceDylib = Path.Combine(darwinDir, "libinnvt_profile_darwin.dylib");
        if (!File.Exists(sourceManifest) || !File.Exists(sourceDylib))
            return;

        var tempRoot = Directory.CreateTempSubdirectory("tapal-profile-tamper-");
        try
        {
            var tamperedRoot = Path.Combine(tempRoot.FullName, "tampered");
            var tamperedRidDir = Path.Combine(tamperedRoot, "osx-arm64");
            Directory.CreateDirectory(tamperedRidDir);
            File.Copy(sourceManifest, Path.Combine(tamperedRidDir, "profile-native-manifest.json"));
            var bytes = File.ReadAllBytes(sourceDylib);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(Path.Combine(tamperedRidDir, "libinnvt_profile_darwin.dylib"), bytes);

            Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
                tamperedRoot,
                out DarwinProfileImageVerification? tamperedVerification,
                out var tamperedError));
            Assert.Null(tamperedVerification);
            Assert.Contains("SHA-256 mismatch", tamperedError, StringComparison.OrdinalIgnoreCase);

            if (!OperatingSystem.IsWindows())
            {
                var symlinkRoot = Path.Combine(tempRoot.FullName, "symlink-leaf");
                var symlinkRidDir = Path.Combine(symlinkRoot, "osx-arm64");
                Directory.CreateDirectory(symlinkRidDir);
                File.Copy(sourceManifest, Path.Combine(symlinkRidDir, "profile-native-manifest.json"));
                File.CreateSymbolicLink(
                    Path.Combine(symlinkRidDir, "libinnvt_profile_darwin.dylib"),
                    sourceDylib);

                Assert.False(DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
                    symlinkRoot,
                    out _,
                    out _,
                    out var symlinkError));
                Assert.Contains("symlink", symlinkError, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot.FullName))
            {
                try { Directory.Delete(tempRoot.FullName, recursive: true); }
                catch { }
            }
        }
    }

    [Fact]
    public void DarwinProfileSupplierBridge_Live_OsxArm64_Staged_Verification_And_ProcessProfileLease_MutualExclusion()
    {
        if (!IsOsxArm64Host)
            return;

        Assert.True(
            DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
                stagedOrArtifactsRoot: null,
                out DarwinProfileImageVerification? staged,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(staged);
        Assert.Null(stagedErr);
        Assert.EndsWith(
            Path.Combine("runtimes", "osx-arm64", "native", "libinnvt_profile_darwin.dylib"),
            staged.VerifiedImagePath,
            StringComparison.Ordinal);
        Assert.Equal(ExpectedDarwinBytes, new FileInfo(staged.VerifiedImagePath).Length);
        Assert.Equal(ExpectedDarwinBytes, staged.Manifest.LibraryBytes);
        Assert.Equal(ExpectedDarwinSha256, staged.Manifest.LibrarySha256);
        Assert.Equal("15.0", staged.Manifest.MinimumOs);
        Assert.Equal("@rpath/libinnvt_profile_darwin.dylib", staged.Manifest.InstallName);
        Assert.Equal(34, staged.Manifest.ExportedSymbols.Count);

        var appRoot = FindTapalAppRoot();
        var frameworkRoot = FindFrameworkRoot(appRoot);
        var artifactsRoot = Path.Combine(frameworkRoot, "artifacts", "native", "profile");
        Assert.True(
            DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
                artifactsRoot,
                out string? artifactsImagePath,
                out var artifactsManifest,
                out var artifactsErr),
            artifactsErr);
        Assert.Equal(ExpectedDarwinBytes, artifactsManifest.LibraryBytes);
        Assert.Equal(ExpectedDarwinSha256, artifactsManifest.LibrarySha256);
        Assert.Equal(Path.Combine(artifactsRoot, "osx-arm64", "libinnvt_profile_darwin.dylib"), artifactsImagePath);

        var realTempDir = CreatePrivateTempDirectory("tapal-profile-lease-e2e");
        try
        {
            var segmentCount = DarwinProfileSupplierBridge.CreateRootWalkSegments(realTempDir).Length;
            var sentinelPath = Path.Combine(realTempDir, "profile.lock");
            Assert.False(File.Exists(sentinelPath));

            var interval1 = new BridgeOriginalInterval();
            var frame1 = DarwinProfileSupplierBridge.CreateVerifiedProfileFrame(
                staged.VerifiedImagePath,
                interval1,
                new object(),
                realTempDir,
                "profile.lock",
                DarwinOwnerSelection.RootOnly,
                DarwinEntryIntent.ExplicitExclusiveCreate,
                ReadOnlySpan<DarwinEntrySelection>.Empty,
                fundedHostCheckReceiptCapacity: 13,
                externalUseCapacity: 4);
            interval1.BindFrame(frame1);

            frame1.ConstructOriginalGraphOnce();
            frame1.PrepareStorageOnce();
            frame1.InspectAcquireOnce();
            Assert.Equal(DarwinProfileObservation.FitsSelectedRosterObservations, frame1.ReadReceivedResultOnce());

            var provider1 = DarwinProfileSupplierBridge.CreateLeaseProvider(frame1);
            using (var lease = provider1.Acquire(sentinelPath))
            {
                Assert.True(File.Exists(sentinelPath));
                Assert.Equal(42, ProbeChildFlockNonBlocking(sentinelPath));
            }
            Assert.Equal(0, ProbeChildFlockNonBlocking(sentinelPath));
            RetireDarwinFrameCleanly(frame1, segmentCount, ignoreStorageFailure: true);

            var holderPsi = new ProcessStartInfo
            {
                FileName = ResolvePython3(),
                ArgumentList =
                {
                    "-B", "-u", "-c",
                    "import fcntl, sys, time\nfd = open(sys.argv[1], 'r+b')\nfcntl.flock(fd.fileno(), fcntl.LOCK_EX)\nprint('LOCKED', flush=True)\ntime.sleep(30)\n",
                    sentinelPath
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            holderPsi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            using var holderProc = Process.Start(holderPsi) ?? throw new InvalidOperationException("Failed to launch lock holder.");

            try
            {
                Assert.Equal("LOCKED", holderProc.StandardOutput.ReadLine());

                var interval2 = new BridgeOriginalInterval();
                var frame2 = DarwinProfileSupplierBridge.CreateVerifiedProfileFrame(
                    staged.VerifiedImagePath,
                    interval2,
                    new object(),
                    realTempDir,
                    "profile.lock",
                    DarwinOwnerSelection.RootOnly,
                    DarwinEntryIntent.ExistingOnly,
                    ReadOnlySpan<DarwinEntrySelection>.Empty,
                    fundedHostCheckReceiptCapacity: 13,
                    externalUseCapacity: 4);
                interval2.BindFrame(frame2);

                frame2.ConstructOriginalGraphOnce();
                frame2.PrepareStorageOnce();
                frame2.InspectAcquireOnce();

                var ex = Assert.Throws<ProcessProfileLeaseUnavailableException>(
                    () => DarwinProfileSupplierBridge.CreateLeaseProvider(frame2).Acquire(sentinelPath));
                Assert.Equal(ProcessProfileLeaseUnavailableReason.AlreadyOwned, ex.Reason);
                RetireDarwinFrameCleanly(frame2, segmentCount, ignoreStorageFailure: true, allowHeldRefusalCleanup: true);
            }
            finally
            {
                try { holderProc.Kill(entireProcessTree: true); } catch { }
                try { holderProc.WaitForExit(); } catch { }
            }

            var interval3 = new BridgeOriginalInterval();
            var frame3 = DarwinProfileSupplierBridge.CreateVerifiedProfileFrame(
                staged.VerifiedImagePath,
                interval3,
                new object(),
                realTempDir,
                "profile.lock",
                DarwinOwnerSelection.RootOnly,
                DarwinEntryIntent.ExistingOnly,
                ReadOnlySpan<DarwinEntrySelection>.Empty,
                fundedHostCheckReceiptCapacity: 13,
                externalUseCapacity: 4);
            interval3.BindFrame(frame3);

            frame3.ConstructOriginalGraphOnce();
            frame3.PrepareStorageOnce();
            frame3.InspectAcquireOnce();
            Assert.Equal(DarwinProfileObservation.FitsSelectedRosterObservations, frame3.ReadReceivedResultOnce());

            using (var reacquired = DarwinProfileSupplierBridge.CreateLeaseProvider(frame3).Acquire(sentinelPath))
            {
                Assert.Equal(42, ProbeChildFlockNonBlocking(sentinelPath));
            }
            Assert.Equal(0, ProbeChildFlockNonBlocking(sentinelPath));
            RetireDarwinFrameCleanly(frame3, segmentCount);
        }
        finally
        {
            if (Directory.Exists(realTempDir))
            {
                try { Directory.Delete(realTempDir, recursive: true); }
                catch { }
            }
        }
    }

    [Fact]
    public void AndroidProfileNative_Manifest_And_Elf_Binaries_Verify_Exact_Metadata_And_Sha256()
    {
        var appRoot = FindTapalAppRoot();
        var frameworkRoot = FindFrameworkRoot(appRoot);
        var profileRoot = Path.Combine(frameworkRoot, "artifacts", "native", "profile");
        var rootManifestPath = Path.Combine(profileRoot, "profile-native-manifest.json");
        Assert.True(File.Exists(rootManifestPath), $"Missing profile native manifest at '{rootManifestPath}'.");

        using var rootDoc = JsonDocument.Parse(File.ReadAllBytes(rootManifestPath));
        var root = rootDoc.RootElement;
        Assert.Equal("innvt.profile-native-manifest.v1", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("abi_version").GetInt32());

        var targets = root.GetProperty("targets");
        var expectedTargets = new[]
        {
            (Rid: "android-arm64", Abi: "arm64-v8a", Triple: "aarch64-linux-android24", Machine: (ushort)0x00B7, Bytes: ExpectedAndroidArm64Bytes, Sha256: ExpectedAndroidArm64Sha256),
            (Rid: "android-x64", Abi: "x86_64", Triple: "x86_64-linux-android24", Machine: (ushort)0x003E, Bytes: ExpectedAndroidX64Bytes, Sha256: ExpectedAndroidX64Sha256),
        };

        foreach (var expected in expectedTargets)
        {
            Assert.True(targets.TryGetProperty(expected.Rid, out var rootTarget), $"Missing target '{expected.Rid}'.");
            var perRidPath = Path.Combine(profileRoot, expected.Rid, "profile-native-manifest.json");
            Assert.True(File.Exists(perRidPath), $"Missing per-RID manifest at '{perRidPath}'.");

            using var perRidDoc = JsonDocument.Parse(File.ReadAllBytes(perRidPath));
            var perRid = perRidDoc.RootElement;

            foreach (var obj in new[] { rootTarget, perRid })
            {
                Assert.Equal(expected.Rid, obj.GetProperty("rid").GetString());
                Assert.Equal(expected.Abi, obj.GetProperty("abi").GetString());
                Assert.Equal(expected.Triple, obj.GetProperty("target_triple").GetString());
                Assert.Equal("libinnvt_android_profile_io.so", obj.GetProperty("library_filename").GetString());
                Assert.Equal("libinnvt_android_profile_io.so", obj.GetProperty("soname").GetString());
                Assert.Equal("24", obj.GetProperty("minimum_os").GetString());
                Assert.Equal(16_384, obj.GetProperty("page_size_alignment").GetInt32());
                Assert.Equal(expected.Bytes, obj.GetProperty("library_bytes").GetInt64());
                Assert.Equal(expected.Sha256, obj.GetProperty("library_sha256").GetString());

                var symbols = obj.GetProperty("exported_symbols").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(12, symbols.Length);
                Assert.Equal(ExpectedAndroid12Exports, symbols);
            }

            var binaryPath = Path.Combine(profileRoot, expected.Rid, "libinnvt_android_profile_io.so");
            Assert.True(File.Exists(binaryPath), $"Missing Android profile binary at '{binaryPath}'.");
            var binaryBytes = File.ReadAllBytes(binaryPath);
            Assert.Equal(expected.Bytes, binaryBytes.Length);
            Assert.Equal(expected.Sha256, Convert.ToHexStringLower(SHA256.HashData(binaryBytes)));

            Assert.True(binaryBytes.Length >= 64);
            Assert.Equal((byte)0x7F, binaryBytes[0]);
            Assert.Equal((byte)'E', binaryBytes[1]);
            Assert.Equal((byte)'L', binaryBytes[2]);
            Assert.Equal((byte)'F', binaryBytes[3]);
            Assert.Equal((byte)2, binaryBytes[4]);
            Assert.Equal((byte)1, binaryBytes[5]);
            Assert.Equal(expected.Machine, BinaryPrimitives.ReadUInt16LittleEndian(binaryBytes.AsSpan(18, 2)));
        }
    }

    [Fact]
    public void IosProfileNative_Manifest_And_Static_Archives_Verify_Exact_Metadata_And_Sha256()
    {
        var appRoot = FindTapalAppRoot();
        var frameworkRoot = FindFrameworkRoot(appRoot);
        var profileRoot = Path.Combine(frameworkRoot, "artifacts", "native", "profile");
        var rootManifestPath = Path.Combine(profileRoot, "profile-native-manifest.json");
        Assert.True(File.Exists(rootManifestPath), $"Missing profile native manifest at '{rootManifestPath}'.");

        var rootManifestBytes = File.ReadAllBytes(rootManifestPath);
        Assert.Equal(ExpectedManifestSha256, Convert.ToHexStringLower(SHA256.HashData(rootManifestBytes)));

        using var rootDoc = JsonDocument.Parse(rootManifestBytes);
        var root = rootDoc.RootElement;
        Assert.Equal("innvt.profile-native-manifest.v1", root.GetProperty("schema").GetString());
        Assert.Equal(1, root.GetProperty("abi_version").GetInt32());

        var targets = root.GetProperty("targets");
        var expectedTargets = new[]
        {
            (Rid: "ios-arm64", Triple: "arm64-apple-ios15.0", Bytes: ExpectedIosArm64Bytes, Sha256: ExpectedIosArm64Sha256),
            (Rid: "iossimulator-arm64", Triple: "arm64-apple-ios15.0-simulator", Bytes: ExpectedIosSimulatorArm64Bytes, Sha256: ExpectedIosSimulatorArm64Sha256),
        };

        foreach (var expected in expectedTargets)
        {
            Assert.True(targets.TryGetProperty(expected.Rid, out var rootTarget), $"Missing target '{expected.Rid}'.");
            var perRidPath = Path.Combine(profileRoot, expected.Rid, "profile-native-manifest.json");
            Assert.True(File.Exists(perRidPath), $"Missing per-RID manifest at '{perRidPath}'.");

            using var perRidDoc = JsonDocument.Parse(File.ReadAllBytes(perRidPath));
            var perRid = perRidDoc.RootElement;
            Assert.Equal("innvt.profile-native-manifest.v1", perRid.GetProperty("schema").GetString());
            Assert.Equal(1, perRid.GetProperty("abi_version").GetInt32());

            foreach (var obj in new[] { rootTarget, perRid })
            {
                Assert.Equal(expected.Rid, obj.GetProperty("rid").GetString());
                Assert.Equal("arm64", obj.GetProperty("abi").GetString());
                Assert.Equal(expected.Triple, obj.GetProperty("target_triple").GetString());
                Assert.Equal("libinnvt_profile_ios.a", obj.GetProperty("library_filename").GetString());
                Assert.Equal($"{expected.Rid}/libinnvt_profile_ios.a", obj.GetProperty("artifact_path").GetString());
                Assert.Equal("static", obj.GetProperty("linkage").GetString());
                Assert.Equal("15.0", obj.GetProperty("minimum_os").GetString());
                Assert.Equal(JsonValueKind.Null, obj.GetProperty("install_name").ValueKind);
                Assert.Equal(JsonValueKind.Null, obj.GetProperty("soname").ValueKind);
                Assert.Equal(expected.Bytes, obj.GetProperty("library_bytes").GetInt64());
                Assert.Equal(expected.Sha256, obj.GetProperty("library_sha256").GetString());

                var symbols = obj.GetProperty("exported_symbols").EnumerateArray().Select(e => e.GetString()!).ToArray();
                Assert.Equal(12, symbols.Length);
                Assert.Equal(ExpectedIos12Exports, symbols);
            }

            var archivePath = Path.Combine(profileRoot, expected.Rid, "libinnvt_profile_ios.a");
            Assert.True(File.Exists(archivePath), $"Missing iOS static profile archive at '{archivePath}'.");
            var archiveBytes = File.ReadAllBytes(archivePath);
            Assert.Equal(expected.Bytes, archiveBytes.Length);
            Assert.Equal(expected.Sha256, Convert.ToHexStringLower(SHA256.HashData(archiveBytes)));
            Assert.True(archiveBytes.Length >= 8);
            Assert.True(
                "!<arch>\n"u8.SequenceEqual(archiveBytes.AsSpan(0, 8)),
                $"Static archive '{archivePath}' does not start with Unix ar magic header.");
        }
    }

    [Fact]
    public async Task DarwinProfileSupplierBridge_Concurrent_AsyncLocal_Frames_Remain_Isolated_Across_Sibling_Tasks()
    {
        if (!IsOsxArm64Host)
            return;

        Assert.True(
            DarwinProfileSupplierBridge.TryVerifyStagedOrArtifactsImage(
                stagedOrArtifactsRoot: null,
                out DarwinProfileImageVerification? staged,
                out var stagedErr),
            stagedErr);
        Assert.NotNull(staged);
        var verifiedImagePath = staged.VerifiedImagePath;

        var captureOriginalHead = typeof(DarwinFrameUse).GetMethod(
            "CaptureOriginalHead",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(DarwinFrameUse).FullName, "CaptureOriginalHead");
        Assert.Null(captureOriginalHead.Invoke(null, null));

        var dirA = CreatePrivateTempDirectory("tapal-asynclocal-a");
        var dirB = CreatePrivateTempDirectory("tapal-asynclocal-b");
        try
        {
            var enteredBarrierA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredBarrierB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquiredBarrierA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var acquiredBarrierB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            async Task<DarwinFrameUse> RunSiblingWorkflowAsync(
                string profileDir,
                TaskCompletionSource selfEntered,
                TaskCompletionSource peerEntered,
                TaskCompletionSource selfAcquired,
                TaskCompletionSource peerAcquired)
            {
                Assert.Null(captureOriginalHead.Invoke(null, null));

                var segmentCount = DarwinProfileSupplierBridge.CreateRootWalkSegments(profileDir).Length;
                var sentinelPath = Path.Combine(profileDir, "profile.lock");
                using (new FileStream(sentinelPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    if (OperatingSystem.IsMacOS())
                        File.SetUnixFileMode(sentinelPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                var interval = new BridgeOriginalInterval();
                var frame = DarwinProfileSupplierBridge.CreateVerifiedProfileFrame(
                    verifiedImagePath,
                    interval,
                    new object(),
                    profileDir,
                    "profile.lock",
                    DarwinOwnerSelection.RootOnly,
                    DarwinEntryIntent.ExistingOnly,
                    ReadOnlySpan<DarwinEntrySelection>.Empty,
                    fundedHostCheckReceiptCapacity: 13,
                    externalUseCapacity: 4);
                interval.BindFrame(frame);

                var outerUse = frame.ReserveOriginalUse(new object());
                frame.ConstructOriginalGraphOnce();
                Assert.Null(captureOriginalHead.Invoke(null, null));

                outerUse.EnterOriginalUse();
                var completed = false;
                try
                {
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));
                    selfEntered.TrySetResult();
                    await peerEntered.Task;
                    await Task.Yield();
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                    frame.PrepareStorageOnce();
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                    await Task.Delay(10);
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                    frame.InspectAcquireOnce();
                    Assert.Equal(DarwinProfileObservation.FitsSelectedRosterObservations, frame.ReadReceivedResultOnce());
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                    var provider = DarwinProfileSupplierBridge.CreateLeaseProvider(frame);
                    using (var lease = provider.Acquire(sentinelPath))
                    {
                        Assert.True(File.Exists(sentinelPath));
                        Assert.Equal(42, ProbeChildFlockNonBlocking(sentinelPath));
                        Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                        selfAcquired.TrySetResult();
                        await peerAcquired.Task;
                        await Task.Yield();
                        Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));
                    }

                    Assert.Equal(0, ProbeChildFlockNonBlocking(sentinelPath));
                    Assert.Same(outerUse, captureOriginalHead.Invoke(null, null));

                    outerUse.CompleteOriginalUse();
                    completed = true;
                }
                catch
                {
                    selfEntered.TrySetResult();
                    selfAcquired.TrySetResult();
                    if (!completed && IsDarwinUseActiveAndUnheld(outerUse))
                    {
                        try { outerUse.CompleteOriginalUse(); }
                        catch { }
                    }
                    throw;
                }

                Assert.Null(captureOriginalHead.Invoke(null, null));
                RetireDarwinFrameCleanly(frame, segmentCount);
                return outerUse;
            }

            var taskA = Task.Run(() => RunSiblingWorkflowAsync(
                dirA,
                enteredBarrierA,
                enteredBarrierB,
                acquiredBarrierA,
                acquiredBarrierB));
            var taskB = Task.Run(() => RunSiblingWorkflowAsync(
                dirB,
                enteredBarrierB,
                enteredBarrierA,
                acquiredBarrierB,
                acquiredBarrierA));

            var results = await Task.WhenAll(taskA, taskB);
            Assert.NotSame(results[0], results[1]);
            Assert.Null(captureOriginalHead.Invoke(null, null));
        }
        finally
        {
            foreach (var dir in new[] { dirA, dirB })
            {
                if (Directory.Exists(dir))
                {
                    try { Directory.Delete(dir, recursive: true); }
                    catch { }
                }
            }
        }
    }

    private static bool IsDarwinUseActiveAndUnheld(DarwinFrameUse use)
    {
        var active = (bool)(typeof(DarwinFrameUse).GetField("Active", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(use) ?? false);
        var held = (bool)(typeof(DarwinFrameUse).GetField("Held", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(use) ?? true);
        return active && !held;
    }

    private sealed class BridgeOriginalInterval : IDarwinOriginalProfileInterval
    {
        private DarwinProfileFrame? _frame;
        public object OriginalOwnerFrame { get; } = new();
        public Exception? FirstFailure => null;
        public Exception? ProjectionFailure => null;

        public void BindFrame(DarwinProfileFrame frame) => _frame = frame;

        public void CheckBeforeNativeUse(DarwinProfileFrame originalFrame, int selectedSegment) =>
            Assert.Same(_frame, originalFrame);

        public void CheckBeforeResultUse(DarwinProfileFrame originalFrame) =>
            Assert.Same(_frame, originalFrame);
    }

    private static void RetireDarwinFrameCleanly(
        DarwinProfileFrame frame,
        int segmentCount,
        bool ignoreStorageFailure = false,
        bool allowHeldRefusalCleanup = false)
    {
        try { frame.CutOriginalUseAdmission(); }
        catch (Exception) when (allowHeldRefusalCleanup) { }
        for (var i = segmentCount - 1; i >= 0; i--)
        {
            var dir = frame.Directory(i);
            try { dir.EndOriginalInspectionBorrow(); }
            catch (Exception) when (allowHeldRefusalCleanup) { }
            try { dir.CloseOnce(); }
            catch (Exception) when (allowHeldRefusalCleanup) { }
        }
        try { frame.Anchor.EndOriginalInspectionBorrow(); }
        catch (Exception) when (allowHeldRefusalCleanup) { }
        try { frame.Anchor.CloseOnce(); }
        catch (Exception) when (allowHeldRefusalCleanup) { }
        try { frame.JoinOriginalUses(); }
        catch (Exception) when (allowHeldRefusalCleanup) { }
        try { frame.RetireOriginalStorageOnce(); }
        catch when (ignoreStorageFailure) { }
        try { frame.RetireReceivedImageReferenceOnce(); }
        catch (Exception) when (allowHeldRefusalCleanup) { }
    }

    private static string CreatePrivateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsMacOS())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return ResolveDirectoryRealPath(path);
    }

    private static string ResolveDirectoryRealPath(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath).TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrEmpty(full) || !full.StartsWith('/'))
            return Path.GetFullPath(directoryPath);

        var current = "/";
        foreach (var segment in full[1..].Split('/'))
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            var candidate = Path.Combine(current, segment);
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            if (target is not null)
            {
                current = Path.IsPathFullyQualified(target.FullName)
                    ? Path.GetFullPath(target.FullName)
                    : Path.GetFullPath(Path.Combine(current, target.FullName));
            }
            else
            {
                current = candidate;
            }
        }

        return current;
    }

    private static string ResolvePython3() =>
        File.Exists("/usr/bin/python3") ? "/usr/bin/python3" : "python3";

    private static int ProbeChildFlockNonBlocking(string filePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ResolvePython3(),
            ArgumentList =
            {
                "-B", "-c",
                "import fcntl, sys\nfd = open(sys.argv[1], 'rb')\ntry:\n    fcntl.flock(fd.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)\n    fcntl.flock(fd.fileno(), fcntl.LOCK_UN)\nexcept BlockingIOError:\n    sys.exit(42)\nfinally:\n    fd.close()\n",
                filePath
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to invoke python3.");
        proc.WaitForExit();
        return proc.ExitCode;
    }

    private static string FindTapalAppRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tapal.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new DirectoryNotFoundException("Tapal repository root was not found.");
    }

    private static string FindFrameworkRoot(string appRoot)
    {
        var candidates = new List<string>();
        var envRoot = Environment.GetEnvironmentVariable("INNVT_FRAMEWORK_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
            candidates.Add(Path.GetFullPath(envRoot, appRoot));

        candidates.Add(Path.GetFullPath(Path.Combine(appRoot, "..", "Dependencies", "InnvtFramework")));
        candidates.Add(Path.GetFullPath(Path.Combine(appRoot, "..", "..", "..", "Framework")));

        foreach (var candidate in candidates)
        {
            if (File.Exists(Path.Combine(candidate, "eng", "Profile.Native.targets")) &&
                File.Exists(Path.Combine(candidate, "eng", "Ava.Native.Mobile.targets")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException("Innvt Framework root could not be located.");
    }
}
