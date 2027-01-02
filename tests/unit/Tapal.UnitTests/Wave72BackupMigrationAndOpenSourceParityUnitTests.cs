// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System.Text.Json;
using Innvt.Framework.Abstractions.Onboarding;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;
using Tapal.Release;

namespace Tapal.UnitTests;

public sealed class Wave72BackupMigrationAndOpenSourceParityUnitTests
{
    [Fact]
    public async Task EncryptedSqlCipherSnapshot_KeyFingerprint_And_Verify_RejectTamperAndForeignKey()
    {
        var root1 = Directory.CreateTempSubdirectory("tapal-w72-unit-s1-").FullName;
        var root2 = Directory.CreateTempSubdirectory("tapal-w72-unit-s2-").FullName;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            var platform1 = new LocalDevelopmentPlatformServices(root1);
            var store1 = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(platform1.Paths.DataDirectory, "tapal.db"),
                    BlobRoot: Path.Combine(platform1.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: true,
                    EnableFullTextSearch: true),
                platform1.SecretStore);

            await store1.InitializeAsync(cts.Token);
            await store1.UpsertAccountAsync(
                new MailAccount("acc-w72-1", "Owner", "owner@example.invalid", MailProviderKind.ImapSmtp, true),
                cts.Token);

            var fp1 = await store1.GetEncryptionKeyFingerprintSha256Async(cts.Token);
            Assert.Equal(64, fp1.Length);
            Assert.Equal(fp1, fp1.ToLowerInvariant(), StringComparer.Ordinal);

            var exportDir = Path.Combine(root1, "backups", "export");
            Directory.CreateDirectory(exportDir);
            var snapshotPath = Path.Combine(exportDir, "tapal.db");
            await store1.ExportConsistentEncryptedDatabaseSnapshotAsync(snapshotPath, cts.Token);

            Assert.True(File.Exists(snapshotPath));
            Assert.True(await store1.VerifyEncryptedDatabaseSnapshotAsync(snapshotPath, cts.Token));
            Assert.False(await store1.VerifyEncryptedDatabaseSnapshotAsync(Path.Combine(exportDir, "missing.db"), cts.Token));

            // Foreign store with distinct encryption key must fail decryption/verification.
            var platform2 = new LocalDevelopmentPlatformServices(root2);
            var store2 = new SqliteLocalMailStore(
                new TapalStoreOptions(
                    DatabasePath: Path.Combine(platform2.Paths.DataDirectory, "tapal.db"),
                    BlobRoot: Path.Combine(platform2.Paths.DataDirectory, "blobs"),
                    EncryptAtRest: true,
                    EnableFullTextSearch: true),
                platform2.SecretStore);

            await store2.InitializeAsync(cts.Token);
            var fp2 = await store2.GetEncryptionKeyFingerprintSha256Async(cts.Token);
            Assert.NotEqual(fp1, fp2);
            Assert.False(await store2.VerifyEncryptedDatabaseSnapshotAsync(snapshotPath, cts.Token));

            // Tampering exported SQLCipher bytes must fail integrity/decryption verification.
            var tamperedPath = Path.Combine(exportDir, "tampered.db");
            var bytes = await File.ReadAllBytesAsync(snapshotPath, cts.Token);
            bytes[^1] ^= 0xFF;
            bytes[0] ^= 0xFF;
            await File.WriteAllBytesAsync(tamperedPath, bytes, cts.Token);
            Assert.False(await store1.VerifyEncryptedDatabaseSnapshotAsync(tamperedPath, cts.Token));

            // Symlinked snapshot must be rejected safely.
            var symlinkPath = Path.Combine(exportDir, "symlink.db");
            File.CreateSymbolicLink(symlinkPath, snapshotPath);
            Assert.False(await store1.VerifyEncryptedDatabaseSnapshotAsync(symlinkPath, cts.Token));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            TryDeleteDirectory(root1);
            TryDeleteDirectory(root2);
        }
    }

    [Fact]
    public void VersionBump057_PublicSourceManifest_And_OpenSourceContractParity_Hold()
    {
        Assert.Equal("0.5.8", ProductionDefaults.ProductVersion);
        Assert.Equal("0.5.8", TapalReleasePlan.ProductVersion);
        Assert.Equal("backup-manifest.v1.json", InnvtBackupArchiveManifest.FileName);
        Assert.Equal(1, InnvtBackupArchiveManifest.CurrentSchemaVersion);
        Assert.Equal(1.25d, InnvtBackupMigrationRequest.DefaultFreeSpaceSafetyMultiplier);
        Assert.Equal(16L * 1024L * 1024L, InnvtBackupMigrationRequest.DefaultFreeSpaceSafetyBufferBytes);

        var repoRoot = RepositoryRoot();
        var publicSourcePath = Path.Combine(repoRoot, "scripts", "public-source.json");
        using var publicDoc = JsonDocument.Parse(File.ReadAllText(publicSourcePath));
        Assert.Equal("tapal", publicDoc.RootElement.GetProperty("consumerId").GetString());
        Assert.Equal(
            "59d52adb616d3544bdea894c5c1a2620cb8e591f0023890d19fe2a4d0b71ca13",
            publicDoc.RootElement.GetProperty("frameworkControlSha256").GetString());

        // When sibling Framework checkout exists (internal LocalSource dev loop), verify exact OSS contract & Wave 38 file parity.
        var frameworkRoot = Path.GetFullPath(Path.Combine(repoRoot, "..", "..", "..", "Framework"));
        var frameworkPublicSourceFile = Path.Combine(frameworkRoot, "eng", "PublicSource.json");
        if (File.Exists(frameworkPublicSourceFile))
        {
            using var fwDoc = JsonDocument.Parse(File.ReadAllText(frameworkPublicSourceFile));
            var paths = fwDoc.RootElement.GetProperty("files")
                .EnumerateArray()
                .Select(static e => e.GetProperty("path").GetString() ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains("src/Innvt.Framework.Contracts/Onboarding/InnvtContractBackupMigration.cs", paths);
            Assert.Contains("src/Innvt.Framework.Abstractions/Onboarding/InnvtBackupDestinationMigrationContracts.cs", paths);
            Assert.Contains("src/Innvt.Framework.Core/Onboarding/InnvtBackupDestinationMigrationCoordinator.cs", paths);
            Assert.Contains("src/Innvt.Framework.Avalonia/Controls/Onboarding/InnvtBackupDestinationSettingsView.cs", paths);
        }

        var frameworkContractFile = Path.Combine(
            frameworkRoot, "src", "Innvt.Framework.Contracts", "Onboarding", "InnvtContractBackupMigration.cs");
        if (File.Exists(frameworkContractFile))
        {
            var contractSource = File.ReadAllText(frameworkContractFile);
            Assert.Contains($"\"{InnvtBackupArchiveManifest.FileName}\"", contractSource, StringComparison.Ordinal);
            Assert.Contains("DefaultFreeSpaceSafetyMultiplier = 1.25d", contractSource, StringComparison.Ordinal);
            Assert.Contains("DefaultFreeSpaceSafetyBufferBytes = 16L * 1024L * 1024L", contractSource, StringComparison.Ordinal);
            Assert.Contains("CompletedWithCleanupWarning", contractSource, StringComparison.Ordinal);
            Assert.Contains("SourceCloudFilesNotDownloaded", contractSource, StringComparison.Ordinal);
            Assert.Contains("InvalidNestedOrLiveVaultPath", contractSource, StringComparison.Ordinal);
        }
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Tapal.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Tapal.slnx above AppContext.BaseDirectory.");
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
