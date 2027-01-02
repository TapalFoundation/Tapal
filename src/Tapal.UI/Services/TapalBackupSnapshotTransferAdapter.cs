// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Core.Onboarding;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Services;

/// <summary>
/// Tapal implementation of <see cref="IBackupSnapshotTransferAdapter"/> that exports consistent
/// WAL-checkpointed SQLCipher encrypted snapshots, verifies key-bound SQLCipher decryption
/// and integrity, and restores verified snapshots without ever mutating the live vault on failure.
/// </summary>
public sealed class TapalBackupSnapshotTransferAdapter : IBackupSnapshotTransferAdapter
{
    public const string MailDatabaseSnapshotFileName = "tapal.db";
    public const string TasksDatabaseSnapshotFileName = "local-tasks.db";
    public const string AccountSettingsSnapshotFileName = "tapal-account-settings-backup.json";
    public const string LegacyLocationManifestFileName = InnvtBackupLocationResolver.ManifestFileName;

    private const long MetadataOverheadBytes = 16_384L;

    private readonly IPlatformServices platformServices;
    private readonly SqliteLocalMailStore mailStore;
    private readonly AccountSettingsBackupService accountSettingsBackupService;

    public TapalBackupSnapshotTransferAdapter(
        IPlatformServices platformServices,
        SqliteLocalMailStore mailStore,
        AccountSettingsBackupService accountSettingsBackupService)
    {
        this.platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        this.mailStore = mailStore ?? throw new ArgumentNullException(nameof(mailStore));
        this.accountSettingsBackupService = accountSettingsBackupService
            ?? throw new ArgumentNullException(nameof(accountSettingsBackupService));
    }

    public Task<long> EstimateBackupSizeBytesAsync(string liveVaultDirectory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        long totalBytes = 0;
        var tasksDbPath = Path.Combine(platformServices.Paths.DataDirectory, TasksDatabaseSnapshotFileName);
        var candidatePaths = new[]
        {
            mailStore.DatabasePath,
            mailStore.DatabasePath + "-wal",
            tasksDbPath,
            tasksDbPath + "-wal",
            accountSettingsBackupService.DefaultBackupPath
        };

        foreach (var path in candidatePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.LinkTarget is null)
                {
                    totalBytes += Math.Max(0L, info.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
            }
        }

        return Task.FromResult(Math.Max(4_096L, totalBytes + MetadataOverheadBytes));
    }

    public async Task ExportConsistentBackupSnapshotAsync(
        string liveVaultDirectory,
        string stagingDirectory,
        InnvtBackupMigrationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        Directory.CreateDirectory(stagingDirectory);
        RestrictDirectoryPermissions(stagingDirectory);

        var mailSnapshotPath = Path.Combine(stagingDirectory, MailDatabaseSnapshotFileName);
        await mailStore.ExportConsistentEncryptedDatabaseSnapshotAsync(mailSnapshotPath, cancellationToken)
            .ConfigureAwait(false);

        var liveTasksDbPath = Path.Combine(platformServices.Paths.DataDirectory, TasksDatabaseSnapshotFileName);
        if (IsRegularNonEmptyFile(liveTasksDbPath))
        {
            var stagedTasksDbPath = Path.Combine(stagingDirectory, TasksDatabaseSnapshotFileName);
            await CopyFileAtomically0600Async(liveTasksDbPath, stagedTasksDbPath, cancellationToken)
                .ConfigureAwait(false);
        }

        var settingsSnapshotPath = Path.Combine(stagingDirectory, AccountSettingsSnapshotFileName);
        await accountSettingsBackupService.ExportAsync(settingsSnapshotPath, cancellationToken)
            .ConfigureAwait(false);

        var legacyManifest = InnvtBackupLocationResolver.CreateEncryptedBackupManifest(
            TapalOnboardingGateService.AppIdentity,
            request.AppVersion,
            request.Target.Provider,
            request.Target.Cadence);
        var legacyManifestJson = InnvtBackupLocationResolver.SerializeManifestJson(legacyManifest) + Environment.NewLine;
        var legacyManifestPath = Path.Combine(stagingDirectory, LegacyLocationManifestFileName);
        await OwnerOnlyFileWriter.WriteAllTextAtomicAsync(legacyManifestPath, legacyManifestJson, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> VerifyEncryptedBackupFileAsync(
        string backupFilePath,
        string expectedKeyFingerprintSha256,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(backupFilePath))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(backupFilePath);
        if (!IsRegularNonEmptyFile(fullPath))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedKeyFingerprintSha256))
        {
            try
            {
                var actualFingerprint = await mailStore.GetEncryptionKeyFingerprintSha256Async(cancellationToken)
                    .ConfigureAwait(false);
                if (!string.Equals(actualFingerprint, expectedKeyFingerprintSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        var fileName = Path.GetFileName(fullPath);
        if (string.Equals(fileName, MailDatabaseSnapshotFileName, StringComparison.OrdinalIgnoreCase))
        {
            return await mailStore.VerifyEncryptedDatabaseSnapshotAsync(fullPath, cancellationToken)
                .ConfigureAwait(false);
        }

        if (fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var raw = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                return doc.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (Exception ex) when (ex is JsonException or DecoderFallbackException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var probe = new byte[Math.Min(64, (int)Math.Min(stream.Length, 64L))];
            var read = await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
            return read > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task RestoreVerifiedBackupAsync(
        string sourceDirectory,
        string liveVaultDirectory,
        InnvtBackupArchiveManifest manifest,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        ArgumentNullException.ThrowIfNull(manifest);
        cancellationToken.ThrowIfCancellationRequested();

        var actualFingerprint = await mailStore.GetEncryptionKeyFingerprintSha256Async(cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(actualFingerprint, manifest.KeyFingerprintSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The backup encryption key fingerprint does not match this workspace.");
        }

        var fullSourceDir = Path.GetFullPath(sourceDirectory);
        var backupMailDbPath = Path.Combine(fullSourceDir, MailDatabaseSnapshotFileName);
        if (!await mailStore.VerifyEncryptedDatabaseSnapshotAsync(backupMailDbPath, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException("Encrypted mailbox backup failed SQLCipher decryption or integrity verification.");
        }

        await mailStore.RestorePreMigrationSnapshotAsync(backupMailDbPath, expectedSha384: null, cancellationToken)
            .ConfigureAwait(false);

        var backupTasksDbPath = Path.Combine(fullSourceDir, TasksDatabaseSnapshotFileName);
        if (IsRegularNonEmptyFile(backupTasksDbPath))
        {
            var dataDir = Path.GetFullPath(platformServices.Paths.DataDirectory);
            var liveTasksDbPath = Path.Combine(dataDir, TasksDatabaseSnapshotFileName);
            if (File.Exists(liveTasksDbPath))
            {
                var recoveryDir = Path.Combine(
                    dataDir,
                    "recovery",
                    $"pre-restore-tasks-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
                Directory.CreateDirectory(recoveryDir);
                RestrictDirectoryPermissions(recoveryDir);
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
                {
                    var existing = liveTasksDbPath + suffix;
                    if (File.Exists(existing))
                    {
                        File.Move(existing, Path.Combine(recoveryDir, TasksDatabaseSnapshotFileName + suffix), overwrite: true);
                    }
                }
            }

            await CopyFileAtomically0600Async(backupTasksDbPath, liveTasksDbPath, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static bool IsRegularNonEmptyFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists &&
                info.Length > 0 &&
                info.LinkTarget is null &&
                !info.Attributes.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static async Task CopyFileAtomically0600Async(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var destDir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(destDir);
        RestrictDirectoryPermissions(destDir);

        var tempPath = Path.Combine(destDir, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var writeOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            };
            if (!OperatingSystem.IsWindows())
            {
                writeOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var src = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var dst = new FileStream(tempPath, writeOptions))
            {
                await src.CopyToAsync(dst, 81920, cancellationToken).ConfigureAwait(false);
                await dst.FlushAsync(cancellationToken).ConfigureAwait(false);
                dst.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, destinationPath, overwrite: true);
            RestrictFilePermissions(destinationPath);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }

            throw;
        }
    }

    private static void RestrictDirectoryPermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && Directory.Exists(path))
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void RestrictFilePermissions(string path)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
