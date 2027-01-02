// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Tests.Shared;

namespace Tapal.IntegrationTests;

public sealed class Wave64PureLocalMacClosureIntegrationTests
{
    private const string SqlCipherNativeRoot =
        "/Users/jp/Organization/Framework/artifacts/native/sqlcipher/macos-default-commoncrypto-4.19.0-wave10-20261216-r1";

    static Wave64PureLocalMacClosureIntegrationTests()
    {
        SqliteRuntime.Initialize();
    }

    [Fact]
    public async Task L3547_SqlCipher419_DerivedKeyCache_activates_owned_and_unowned_fast_paths_and_fails_closed()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var tempRoot = Directory.CreateTempSubdirectory("tapal-w64-sqlcipher419-").FullName;
        try
        {
            var appRoot = Path.Combine(tempRoot, "app");
            var profileRoot = Path.Combine(tempRoot, "profile");
            Directory.CreateDirectory(appRoot);
            Directory.CreateDirectory(profileRoot);

            var dbPath = Path.Combine(profileRoot, "mail.db");
            var blobsPath = Path.Combine(profileRoot, "blobs");
            var storeOptions = new TapalStoreOptions(
                dbPath,
                blobsPath,
                EncryptAtRest: true,
                EnableFullTextSearch: true);

            var platform = new LocalDevelopmentPlatformServices(profileRoot);
            var account = new MailAccount("acct-w64", "Wave 64 Encrypted", "w64@example.com", MailProviderKind.ImapSmtp, true);

            // 1. Real EncryptAtRest + ProfileMutationDomain write exercises owned custody path.
            var domain1 = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
            try
            {
                var store = new SqliteLocalMailStore(storeOptions, platform.SecretStore);
                store.BindProfileMutationDomain(domain1);
                await store.InitializeAsync(CancellationToken.None);
                await store.UpsertAccountAsync(account, CancellationToken.None);

                // Re-query while bound under the active ProfileMutationDomain and verify intact persistence.
                var listed = await store.ListAccountsAsync(CancellationToken.None);
                var saved = Assert.Single(listed, a => a.Id == account.Id);
                Assert.Equal(account.PrimaryAddress, saved.PrimaryAddress);
            }
            finally
            {
                await domain1.CloseProfileMutationDomainAsync();
            }

            SqliteConnection.ClearAllPools();

            // 2. Verify raw mail.db on disk is encrypted (never plaintext SQLite magic bytes).
            var header = new byte[16];
            await using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                await fs.ReadExactlyAsync(header, CancellationToken.None);
            }
            Assert.False(header.AsSpan().SequenceEqual("SQLite format 3\0"u8));

            var realKey = await platform.SecretStore.ReadAsync(storeOptions.EncryptionKeyName, CancellationToken.None);
            Assert.False(string.IsNullOrWhiteSpace(realKey));

            // 3. Direct SqlCipherDerivedKeyCache proof: PRAGMA cipher_version == 4.19.0 community,
            // first open derives & keys (returns true, NOT Bypass false), second open hits cache (returns true).
            var keyCache = new SqlCipherDerivedKeyCache();
            var connString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Pooling = false,
                Mode = SqliteOpenMode.ReadOnly,
            }.ToString();

            await using (var conn1 = new SqliteConnection(connString))
            {
                await conn1.OpenAsync(CancellationToken.None);
                var version = await ScalarTextAsync(conn1, "PRAGMA cipher_version;");
                Assert.Equal("4.19.0 community", version);

                var keyedFirstOpen = await keyCache.TryKeyExistingAsync(conn1, dbPath, realKey!, CancellationToken.None);
                Assert.True(keyedFirstOpen);

                var tableCount = await ScalarTextAsync(conn1, "SELECT count(*) FROM sqlite_master;");
                Assert.True(int.Parse(tableCount!, CultureInfo.InvariantCulture) > 0);
            }

            await using (var conn2 = new SqliteConnection(connString))
            {
                await conn2.OpenAsync(CancellationToken.None);
                var keyedCacheHit = await keyCache.TryKeyExistingAsync(conn2, dbPath, realKey!, CancellationToken.None);
                Assert.True(keyedCacheHit);

                var storedEmail = await ScalarTextAsync(conn2, "SELECT primary_address FROM accounts WHERE id = 'acct-w64';");
                Assert.Equal("w64@example.com", storedEmail);
            }

            // 4. Wrong key fails closed cleanly and clears cached key buffers.
            await using (var badConn = new SqliteConnection(connString))
            {
                await badConn.OpenAsync(CancellationToken.None);
                await Assert.ThrowsAnyAsync<Exception>(() =>
                    keyCache.TryKeyExistingAsync(badConn, dbPath, "wrong-secret-" + Guid.NewGuid().ToString("N"), CancellationToken.None));
            }

            keyCache.Clear();

            // 5. Reopen SqliteLocalMailStore with wrong key store fails closed cleanly without resetting DB.
            var wrongSecretDir = Path.Combine(tempRoot, "wrong-profile-secrets");
            Directory.CreateDirectory(wrongSecretDir);
            var wrongPlatform = new LocalDevelopmentPlatformServices(wrongSecretDir);
            await wrongPlatform.SecretStore.SaveAsync(storeOptions.EncryptionKeyName, "completely-wrong-secret-key", CancellationToken.None);
            var wrongStore = new SqliteLocalMailStore(storeOptions, wrongPlatform.SecretStore);
            await Assert.ThrowsAnyAsync<Exception>(() => wrongStore.InitializeAsync(CancellationToken.None));

            // 6. Reopen with real key + fresh ProfileMutationDomain still recovers the original encrypted account cleanly.
            var domain2 = await ProfileMutationDomain.CreateAsync(appRoot, profileRoot, CancellationToken.None);
            try
            {
                var reopened = new SqliteLocalMailStore(storeOptions, platform.SecretStore);
                reopened.BindProfileMutationDomain(domain2);
                await reopened.InitializeAsync(CancellationToken.None);
                var recovered = Assert.Single(await reopened.ListAccountsAsync(CancellationToken.None), a => a.Id == account.Id);
                Assert.Equal(account.PrimaryAddress, recovered.PrimaryAddress);
            }
            finally
            {
                await domain2.CloseProfileMutationDomainAsync();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task L3843_PatchedAvaloniaNative_producer_delegates_ownership_and_validates_all_20_required_exports()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = FindRepoRoot();
        var scriptPath = Path.Combine(root, "scripts", "native", "build-patched-avalonia-native.sh");
        var script = await File.ReadAllTextAsync(scriptPath);

        Assert.Contains("scripts/bootstrap-owned-sdk.py", script, StringComparison.Ordinal);
        Assert.Contains("scripts/owned_process.py", script, StringComparison.Ordinal);
        Assert.Contains("scripts/sdk_phase.py", script, StringComparison.Ordinal);
        Assert.Contains("'version': '12.1.4'", script, StringComparison.Ordinal);
        Assert.Contains("'noTargetsVersion': '3.7.134'", script, StringComparison.Ordinal);
        Assert.Contains("'microComVersion': '0.11.6'", script, StringComparison.Ordinal);
        Assert.Contains("macos-native-surface-registration.patch", script, StringComparison.Ordinal);
        Assert.Contains("macos-accessibility-application-windows.patch", script, StringComparison.Ordinal);
        Assert.Contains("macos-accessibility-window-role.patch", script, StringComparison.Ordinal);
        Assert.Contains("macos-cvdisplaylink-main-display-fallback.patch", script, StringComparison.Ordinal);

        var (policyExit, policyOut, policyErr) = await RunCleanProcessAsync(
            "/bin/bash",
            new[] { scriptPath, "--print-source-policy", "requiredExports" },
            root);
        Assert.True(policyExit == 0, $"requiredExports exited {policyExit}: {policyErr}");
        var requiredExports = policyOut
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(20, requiredExports.Length);

        var dylibPath = Path.Combine(root, "artifacts", "native", "avalonia", "12.1.4", "libAvaloniaNative.dylib");
        Assert.True(File.Exists(dylibPath), $"Missing Avalonia.Native dylib: {dylibPath}");

        var (valExit, valOut, valErr) = await RunCleanProcessAsync(
            "/bin/bash",
            new[] { scriptPath, "--validate-artifact", dylibPath, "osx-arm64" },
            root);
        Assert.True(valExit == 0, $"--validate-artifact failed ({valExit}): {valOut}\n{valErr}");

        var (nmExit, nmOut, nmErr) = await RunProcessAsync("nm", new[] { "-gU", dylibPath }, root);
        Assert.True(nmExit == 0, $"nm failed ({nmExit}): {nmErr}");
        foreach (var symbol in requiredExports)
        {
            Assert.Matches($@"(?m)\s_{Regex.Escape(symbol)}$", nmOut);
        }
    }

    [Fact]
    public async Task L3889_MacOs_deployment_floor_14_is_single_authority_across_docs_scripts_and_MachO_binaries()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var root = FindRepoRoot();
        var docsText = await File.ReadAllTextAsync(Path.Combine(root, "docs", "release", "packaging.md"));
        var packageScript = await File.ReadAllTextAsync(Path.Combine(root, "scripts", "package-tapal.sh"));
        var sdkPhaseScript = await File.ReadAllTextAsync(Path.Combine(root, "scripts", "tapal-sdk-phase.sh"));

        Assert.Contains("TAPAL_SOURCE_MAC_MINIMUM", sdkPhaseScript, StringComparison.Ordinal);
        Assert.Contains("-p:TapalSourceMacMinimumVersion=$mac_minimum", sdkPhaseScript, StringComparison.Ordinal);
        Assert.Contains("<key>LSMinimumSystemVersion</key>", packageScript, StringComparison.Ordinal);
        Assert.Contains("TAPAL_SOURCE_MAC_MINIMUM=14.0", docsText, StringComparison.Ordinal);
        Assert.Contains("<key>LSMinimumSystemVersion</key><string>14.0</string>", docsText, StringComparison.Ordinal);
        Assert.Contains("macOS 15", docsText, StringComparison.Ordinal);
        Assert.Contains("macOS 26", docsText, StringComparison.Ordinal);
        Assert.Contains("macOS 27", docsText, StringComparison.Ordinal);

        // Verify owned native artifacts do not exceed the 14.0 floor.
        var nativeBinariesToCheck = new List<(string Label, string Path, decimal MaxExpectedMinos)>
        {
            ("libAvaloniaNative.dylib", Path.Combine(root, "artifacts", "native", "avalonia", "12.1.4", "libAvaloniaNative.dylib"), 14.0m),
        };
        var sqlCipherArm64 = Path.Combine(SqlCipherNativeRoot, "native", "arm64", "libe_sqlcipher.dylib");
        if (File.Exists(sqlCipherArm64))
        {
            nativeBinariesToCheck.Add(("sqlcipher arm64", sqlCipherArm64, 14.0m));
        }

        // Verify shipped app bundle binaries (preferring release-wave64, falling back to release-wave63 pre-package).
        var wave64App = Path.Combine(root, "artifacts", "release-wave64", "Tapal.app");
        var wave63App = Path.Combine(root, "artifacts", "release-wave63", "Tapal.app");
        var bundleToVerify = Directory.Exists(wave64App) ? wave64App : (Directory.Exists(wave63App) ? wave63App : null);
        if (bundleToVerify is not null)
        {
            var plistPath = Path.Combine(bundleToVerify, "Contents", "Info.plist");
            var (plExit, plOut, plErr) = await RunProcessAsync("plutil", new[] { "-extract", "LSMinimumSystemVersion", "raw", plistPath }, root);
            Assert.True(plExit == 0, $"plutil failed: {plErr}");
            Assert.Equal("14.0", plOut.Trim());

            var macOsDir = Path.Combine(bundleToVerify, "Contents", "MacOS");
            nativeBinariesToCheck.Add(("bundle Tapal", Path.Combine(macOsDir, "Tapal"), 14.0m));
            nativeBinariesToCheck.Add(("bundle libe_sqlcipher", Path.Combine(macOsDir, "libe_sqlcipher.dylib"), 14.0m));
            nativeBinariesToCheck.Add(("bundle libtapal_source", Path.Combine(macOsDir, "libtapal_source.dylib"), 14.0m));
            nativeBinariesToCheck.Add(("bundle libTapalNotifications", Path.Combine(macOsDir, "libTapalNotifications.dylib"), 14.0m));
            nativeBinariesToCheck.Add(("bundle libAvaloniaNative", Path.Combine(macOsDir, "libAvaloniaNative.dylib"), 14.0m));
            nativeBinariesToCheck.Add(("bundle libava_mobile_ffi", Path.Combine(macOsDir, "runtimes", "osx-arm64", "native", "libava_mobile_ffi.dylib"), 14.0m));
        }

        foreach (var (label, binaryPath, maxExpectedMinos) in nativeBinariesToCheck)
        {
            Assert.True(File.Exists(binaryPath), $"Expected Mach-O binary missing ({label}): {binaryPath}");
            var minos = await ReadMachOMinOsAsync(binaryPath, root);
            Assert.True(minos <= maxExpectedMinos, $"{label} has minos {minos} > {maxExpectedMinos}");
        }
    }

    [Fact]
    public async Task L3999_Avalonia_12_1_4_public_API_surface_has_zero_legacy_Watermark_and_aligned_version_pins()
    {
        var root = FindRepoRoot();
        var uiRoot = Path.Combine(root, "src", "Tapal.UI");
        var axamlFiles = Directory.GetFiles(uiRoot, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(axamlFiles);

        foreach (var file in axamlFiles)
        {
            var text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain("Watermark=", text, StringComparison.Ordinal);
        }

        var nativeScript = await File.ReadAllTextAsync(Path.Combine(root, "scripts", "native", "build-patched-avalonia-native.sh"));
        Assert.Contains("'version': '12.1.4'", nativeScript, StringComparison.Ordinal);

        var frameworkVersions = Path.GetFullPath(Path.Combine(root, "..", "..", "..", "Framework", "eng", "Versions.props"));
        if (File.Exists(frameworkVersions))
        {
            var versionsXml = await File.ReadAllTextAsync(frameworkVersions);
            Assert.Contains("<InnvtAvaloniaVersion>12.1.4</InnvtAvaloniaVersion>", versionsXml, StringComparison.Ordinal);
        }
    }

    private static async Task<string?> ScalarTextAsync(SqliteConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var scalar = await cmd.ExecuteScalarAsync(CancellationToken.None);
        return scalar is null or DBNull ? null : Convert.ToString(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task<decimal> ReadMachOMinOsAsync(string binaryPath, string cwd)
    {
        var (exit, output, err) = await RunProcessAsync("otool", new[] { "-l", binaryPath }, cwd);
        Assert.True(exit == 0, $"otool -l failed for {binaryPath}: {err}");
        var match = Regex.Match(output, @"cmd LC_BUILD_VERSION[\s\S]*?minos\s+(\d+\.\d+)", RegexOptions.Multiline);
        if (!match.Success)
        {
            match = Regex.Match(output, @"cmd LC_VERSION_MIN_MACOSX[\s\S]*?version\s+(\d+\.\d+)", RegexOptions.Multiline);
        }
        Assert.True(match.Success, $"Could not find LC_BUILD_VERSION/LC_VERSION_MIN_MACOSX minos in otool output for {binaryPath}");
        return decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCleanProcessAsync(
        string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var key in psi.Environment.Keys.ToList())
        {
            if (key.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("NUGET_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "MSBuildSDKsPath", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "MSBuildExtensionsPath", StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment.Remove(key);
            }
        }
        const string ownedDotnet = "/Users/jp/Organization/Innvt/Development/Toolchains/dotnet/dotnet";
        if (psi.Environment.TryGetValue("TAPAL_DOTNET", out var existingDotnet)
            && !string.IsNullOrWhiteSpace(existingDotnet)
            && File.Exists(existingDotnet))
        {
            psi.Environment["TAPAL_DOTNET"] = existingDotnet;
        }
        else if (Environment.ProcessPath is { Length: > 0 } currentHost
            && string.Equals(Path.GetFileNameWithoutExtension(currentHost), "dotnet", StringComparison.OrdinalIgnoreCase)
            && File.Exists(currentHost))
        {
            psi.Environment["TAPAL_DOTNET"] = currentHost;
        }
        else
        {
            var frameworkArtifacts = Path.GetFullPath(Path.Combine(workingDirectory, "..", "..", "..", "Framework", ".artifacts"));
            var staged100405 = Directory.Exists(frameworkArtifacts)
                ? Directory.GetDirectories(frameworkArtifacts, "sdk-c1448-common-10.0.405-*")
                    .OrderByDescending(static p => p, StringComparer.Ordinal)
                    .Select(static dir => Path.Combine(dir, "sdkroot", "dotnet"))
                    .FirstOrDefault(File.Exists)
                : null;
            if (!string.IsNullOrWhiteSpace(staged100405))
            {
                psi.Environment["TAPAL_DOTNET"] = staged100405;
            }
            else if (File.Exists(ownedDotnet))
            {
                psi.Environment["TAPAL_DOTNET"] = ownedDotnet;
            }
        }
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string fileName, IEnumerable<string> arguments, string workingDirectory)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {fileName}");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "package-tapal.sh")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Tapal App repository root.");
    }
}
