// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal Foundation contributors.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Core.Onboarding;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.App.Services;

public sealed record TapalBackupNowResult(
    bool Succeeded,
    string Message,
    DateTimeOffset? CompletedUtc,
    long? TotalBytes,
    string? DirectoryPath,
    InnvtBackupMigrationResult MigrationResult);

/// <summary>
/// Tapal application service coordinating Framework Wave 38 live backup destination switching,
/// atomic verified "Back up now" snapshots, and crash-safe startup migration recovery.
/// </summary>
public sealed class TapalBackupMigrationService : IDisposable
{
    public const string StagingDirectoryPrefix = ".innvt-migration-staging-";
    public const string AsideDirectoryPrefix = ".innvt-migration-prev-";
    public const string WriteProbePrefix = ".innvt-write-probe-";

    private static readonly JsonSerializerOptions ArchiveJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly IPlatformServices platformServices;
    private readonly SqliteLocalMailStore mailStore;
    private readonly TapalOnboardingGateService gateService;
    private readonly TapalBackupSnapshotTransferAdapter transferAdapter;
    private readonly IBackupDestinationProbe destinationProbe;
    private readonly FileBackupMigrationJournalStore journalStore;
    private readonly InnvtBackupDestinationMigrationCoordinator coordinator;
    private readonly SemaphoreSlim backupNowGate = new(1, 1);

    public TapalBackupMigrationService(
        IPlatformServices platformServices,
        SqliteLocalMailStore mailStore,
        TapalOnboardingGateService gateService,
        AccountSettingsBackupService accountSettingsBackupService,
        TapalBackupSnapshotTransferAdapter? transferAdapter = null,
        IBackupDestinationProbe? destinationProbe = null,
        IBackupScheduledSyncPauseHandle? pauseHandle = null)
    {
        this.platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        this.mailStore = mailStore ?? throw new ArgumentNullException(nameof(mailStore));
        this.gateService = gateService ?? throw new ArgumentNullException(nameof(gateService));
        this.transferAdapter = transferAdapter
            ?? new TapalBackupSnapshotTransferAdapter(platformServices, mailStore, accountSettingsBackupService);
        this.destinationProbe = destinationProbe ?? FileSystemBackupDestinationProbe.Instance;
        journalStore = new FileBackupMigrationJournalStore(platformServices.Paths.ConfigDirectory);
        coordinator = new InnvtBackupDestinationMigrationCoordinator(
            this.transferAdapter,
            journalStore,
            this.destinationProbe,
            pauseHandle);
    }

    public InnvtBackupDestinationMigrationCoordinator Coordinator => coordinator;

    public IBackupSnapshotTransferAdapter TransferAdapter => transferAdapter;

    public string LiveVaultDirectory => Path.GetFullPath(platformServices.Paths.DataDirectory);

    public string JournalFilePath => journalStore.JournalFilePath;

    public InnvtBackupEndpoint ResolveCurrentActiveEndpoint()
    {
        var state = gateService.CurrentState;
        var provider = state.BackupProvider == InnvtBackupProvider.InnvtOneFuture
            ? InnvtBackupProvider.LocalOnly
            : state.BackupProvider;

        string dir;
        try
        {
            dir = gateService.ResolveBackupDirectoryFor(provider, state.BackupCustomPath);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            provider = InnvtBackupProvider.LocalOnly;
            dir = gateService.ResolveBackupDirectoryFor(InnvtBackupProvider.LocalOnly, null);
        }

        return new InnvtBackupEndpoint(
            provider,
            dir,
            state.BackupCadence,
            provider == InnvtBackupProvider.CustomFolder ? state.BackupCustomPath : null);
    }

    public async Task<InnvtBackupMigrationRequest> BuildMigrationRequestAsync(
        InnvtBackupDestinationChangeRequestedArgs args,
        InnvtBackupTargetConflictResolution conflictResolution = InnvtBackupTargetConflictResolution.Prompt,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        cancellationToken.ThrowIfCancellationRequested();

        var source = ResolveCurrentActiveEndpoint();
        var customPath = args.TargetProvider == InnvtBackupProvider.CustomFolder
            ? args.CustomFolderPath?.Trim()
            : null;
        var targetDirectory = gateService.ResolveBackupDirectoryFor(args.TargetProvider, customPath);
        var keyFingerprint = await mailStore.GetEncryptionKeyFingerprintSha256Async(cancellationToken).ConfigureAwait(false);

        return new InnvtBackupMigrationRequest
        {
            AppId = "com.tapal.app",
            AppVersion = TapalOnboardingGateService.CurrentAppVersion,
            DatabaseSchemaVersion = mailStore.CurrentDatabaseSchemaVersion,
            KeyFingerprintSha256 = keyFingerprint,
            LiveVaultDirectory = LiveVaultDirectory,
            Source = source,
            Target = new InnvtBackupEndpoint(
                args.TargetProvider,
                targetDirectory,
                args.Cadence,
                customPath),
            OldDisposition = args.OldDisposition,
            ConflictResolution = conflictResolution,
            CommitPreferenceAsync = (endpoint, _) =>
            {
                gateService.UpdateBackupPreference(endpoint.Provider, endpoint.CustomPath, endpoint.Cadence);
                return Task.CompletedTask;
            }
        };
    }

    public async Task<InnvtBackupMigrationResult> SwitchDestinationAsync(
        InnvtBackupDestinationChangeRequestedArgs args,
        InnvtBackupTargetConflictResolution conflictResolution = InnvtBackupTargetConflictResolution.Prompt,
        IProgress<InnvtBackupMigrationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.TargetProvider == InnvtBackupProvider.InnvtOneFuture)
        {
            return new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.DestinationUnavailable,
                Message = "Innvt One Cloud Sync is Coming Soon and cannot be selected yet.",
                ActiveEndpoint = ResolveCurrentActiveEndpoint()
            };
        }

        if (args.TargetProvider == InnvtBackupProvider.CustomFolder &&
            string.IsNullOrWhiteSpace(args.CustomFolderPath))
        {
            return new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.DestinationUnavailable,
                Message = "Please select or enter a destination folder first.",
                ActiveEndpoint = ResolveCurrentActiveEndpoint()
            };
        }

        InnvtBackupMigrationRequest request;
        try
        {
            request = await BuildMigrationRequestAsync(args, conflictResolution, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.DestinationUnavailable,
                Message = ex.Message,
                ActiveEndpoint = ResolveCurrentActiveEndpoint()
            };
        }

        return await coordinator.MigrateAsync(request, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TapalBackupNowResult> BackupNowAsync(CancellationToken cancellationToken = default)
    {
        var activeEndpoint = ResolveCurrentActiveEndpoint();
        var canonicalTarget = destinationProbe.NormalizeCanonicalPath(activeEndpoint.DirectoryPath);
        var liveCanonical = destinationProbe.NormalizeCanonicalPath(LiveVaultDirectory);

        if (IsSameOrDescendantPath(canonicalTarget, liveCanonical) ||
            IsSameOrDescendantPath(liveCanonical, canonicalTarget))
        {
            var invalidResult = new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.InvalidNestedOrLiveVaultPath,
                Message = "Choose a backup folder outside your live workspace folder before backing up.",
                ActiveEndpoint = activeEndpoint
            };
            return new TapalBackupNowResult(false, invalidResult.Message, null, null, null, invalidResult);
        }

        await backupNowGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? stagingDir = null;
        string? asideDir = null;
        try
        {
            var probeResult = await destinationProbe.ProbeWriteAccessAsync(canonicalTarget, cancellationToken)
                .ConfigureAwait(false);
            if (!probeResult.IsReachable || !probeResult.IsWritable)
            {
                var status = probeResult.FailureStatus == InnvtBackupMigrationStatus.Succeeded
                    ? InnvtBackupMigrationStatus.DestinationUnavailable
                    : probeResult.FailureStatus;
                var failed = new InnvtBackupMigrationResult
                {
                    Status = status,
                    Message = probeResult.DiagnosticMessage ?? "Selected backup destination is not writable.",
                    ActiveEndpoint = activeEndpoint
                };
                return new TapalBackupNowResult(false, failed.Message, null, null, null, failed);
            }

            var estimatedBytes = Math.Max(
                0L,
                await transferAdapter.EstimateBackupSizeBytesAsync(liveCanonical, cancellationToken).ConfigureAwait(false));
            var requiredBytes = (long)Math.Ceiling(estimatedBytes * InnvtBackupMigrationRequest.DefaultFreeSpaceSafetyMultiplier)
                + InnvtBackupMigrationRequest.DefaultFreeSpaceSafetyBufferBytes;
            var availableBytes = probeResult.AvailableFreeBytes ?? destinationProbe.TryGetAvailableFreeSpaceBytes(canonicalTarget);
            if (availableBytes is { } free && free < requiredBytes)
            {
                var insufficient = new InnvtBackupMigrationResult
                {
                    Status = InnvtBackupMigrationStatus.InsufficientSpace,
                    Message = $"Not enough free space in the active backup destination ({free} bytes available, {requiredBytes} bytes required).",
                    ActiveEndpoint = activeEndpoint,
                    RequiredBytes = requiredBytes,
                    AvailableBytes = free
                };
                return new TapalBackupNowResult(false, insufficient.Message, null, null, null, insufficient);
            }

            var keyFingerprint = await mailStore.GetEncryptionKeyFingerprintSha256Async(cancellationToken)
                .ConfigureAwait(false);
            var operationId = Guid.NewGuid().ToString("N")[..12];
            stagingDir = Path.Combine(
                canonicalTarget,
                $"{StagingDirectoryPrefix}now-{operationId}");
            asideDir = Path.Combine(
                canonicalTarget,
                $"{AsideDirectoryPrefix}now-{operationId}");

            var syntheticRequest = new InnvtBackupMigrationRequest
            {
                AppId = "com.tapal.app",
                AppVersion = TapalOnboardingGateService.CurrentAppVersion,
                DatabaseSchemaVersion = mailStore.CurrentDatabaseSchemaVersion,
                KeyFingerprintSha256 = keyFingerprint,
                LiveVaultDirectory = liveCanonical,
                Source = activeEndpoint with { DirectoryPath = canonicalTarget },
                Target = activeEndpoint with { DirectoryPath = canonicalTarget }
            };

            await transferAdapter.ExportConsistentBackupSnapshotAsync(
                liveCanonical,
                stagingDir,
                syntheticRequest,
                cancellationToken).ConfigureAwait(false);

            var digests = await BuildDigestsAndVerifyAsync(stagingDir, keyFingerprint, cancellationToken)
                .ConfigureAwait(false);
            if (digests.Count == 0)
            {
                TryDeleteDirectory(stagingDir);
                var verifyFailed = new InnvtBackupMigrationResult
                {
                    Status = InnvtBackupMigrationStatus.VerificationFailed,
                    Message = "Encrypted backup snapshot failed integrity verification.",
                    ActiveEndpoint = activeEndpoint,
                    RolledBackCleanly = true
                };
                return new TapalBackupNowResult(false, verifyFailed.Message, null, null, null, verifyFailed);
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var manifest = new InnvtBackupArchiveManifest
            {
                SchemaVersion = InnvtBackupArchiveManifest.CurrentSchemaVersion,
                AppId = "com.tapal.app",
                AppVersion = TapalOnboardingGateService.CurrentAppVersion,
                DatabaseSchemaVersion = mailStore.CurrentDatabaseSchemaVersion,
                KeyFingerprintSha256 = keyFingerprint,
                CreatedUtc = nowUtc,
                Provider = activeEndpoint.Provider,
                Cadence = activeEndpoint.Cadence,
                EncryptedAtRest = true,
                Files = Array.AsReadOnly(digests.ToArray())
            };

            var stagedManifestPath = Path.Combine(stagingDir, InnvtBackupArchiveManifest.FileName);
            await WriteFlushedJsonAsync(stagedManifestPath, manifest, cancellationToken).ConfigureAwait(false);

            var existingEntries = EnumerateNonTransientEntries(canonicalTarget);
            if (existingEntries.Count > 0)
            {
                Directory.CreateDirectory(asideDir);
                foreach (var entry in existingEntries)
                {
                    var dest = Path.Combine(asideDir, Path.GetRelativePath(canonicalTarget, entry));
                    if (Directory.Exists(entry))
                    {
                        Directory.Move(entry, dest);
                    }
                    else if (File.Exists(entry))
                    {
                        File.Move(entry, dest, overwrite: true);
                    }
                }
            }

            PromoteDirectoryContents(stagingDir, canonicalTarget);
            TryDeleteDirectory(stagingDir);
            stagingDir = null;

            foreach (var digest in digests)
            {
                var committedPath = Path.Combine(canonicalTarget, digest.RelativePath);
                if (!await transferAdapter.VerifyEncryptedBackupFileAsync(committedPath, keyFingerprint, cancellationToken)
                        .ConfigureAwait(false))
                {
                    RestoreAside(canonicalTarget, asideDir);
                    asideDir = null;
                    var verifyFailed = new InnvtBackupMigrationResult
                    {
                        Status = InnvtBackupMigrationStatus.VerificationFailed,
                        Message = "Committed backup failed post-write verification; previous backup restored.",
                        ActiveEndpoint = activeEndpoint,
                        RolledBackCleanly = true
                    };
                    return new TapalBackupNowResult(false, verifyFailed.Message, null, null, null, verifyFailed);
                }
            }

            if (Directory.Exists(asideDir))
            {
                TryDeleteDirectory(asideDir);
                asideDir = null;
            }

            var totalBytes = digests.Sum(static d => d.SizeBytes);
            var syncNote = InnvtBackupDestinationMigrationCoordinator.BuildAsyncCloudSyncNote(activeEndpoint.Provider);
            var successResult = new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.Succeeded,
                Message = "Encrypted backup snapshot exported and verified.",
                ActiveEndpoint = activeEndpoint with { DirectoryPath = canonicalTarget },
                CommittedManifest = manifest,
                AsyncCloudSyncNote = syncNote
            };
            return new TapalBackupNowResult(true, successResult.Message, nowUtc, totalBytes, canonicalTarget, successResult);
        }
        catch (OperationCanceledException)
        {
            RestoreAside(canonicalTarget, asideDir);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(asideDir);
            var cancelled = new InnvtBackupMigrationResult
            {
                Status = InnvtBackupMigrationStatus.Cancelled,
                Message = "Encrypted backup cancelled cleanly.",
                ActiveEndpoint = activeEndpoint,
                RolledBackCleanly = true
            };
            return new TapalBackupNowResult(false, cancelled.Message, null, null, null, cancelled);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            RestoreAside(canonicalTarget, asideDir);
            TryDeleteDirectory(stagingDir);
            TryDeleteDirectory(asideDir);
            var failed = new InnvtBackupMigrationResult
            {
                Status = ex is UnauthorizedAccessException
                    ? InnvtBackupMigrationStatus.PermissionDenied
                    : InnvtBackupMigrationStatus.Failed,
                Message = $"Encrypted backup failed: {ex.Message}",
                ActiveEndpoint = activeEndpoint,
                RolledBackCleanly = true
            };
            return new TapalBackupNowResult(false, failed.Message, null, null, null, failed);
        }
        finally
        {
            backupNowGate.Release();
        }
    }

    public bool TryReadActiveBackupSnapshotInfo(out DateTimeOffset? lastBackupUtc, out long? totalBytes)
    {
        lastBackupUtc = null;
        totalBytes = null;

        if (!gateService.TryResolveActiveBackupDirectory(out var backupDir, out _) ||
            string.IsNullOrWhiteSpace(backupDir) ||
            !Directory.Exists(backupDir))
        {
            return false;
        }

        var archiveManifestPath = Path.Combine(backupDir, InnvtBackupArchiveManifest.FileName);
        if (File.Exists(archiveManifestPath))
        {
            try
            {
                var bytes = File.ReadAllBytes(archiveManifestPath);
                var manifest = JsonSerializer.Deserialize<InnvtBackupArchiveManifest>(bytes, ArchiveJsonOptions);
                if (manifest is not null && manifest.SchemaVersion == InnvtBackupArchiveManifest.CurrentSchemaVersion)
                {
                    lastBackupUtc = manifest.CreatedUtc;
                    totalBytes = manifest.Files.Sum(static f => f.SizeBytes);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (gateService.TryDetectLatestRecoveryBackup(out var legacyInfo) &&
            legacyInfo is not null &&
            !legacyInfo.IsPreMigrationSnapshot)
        {
            lastBackupUtc = legacyInfo.CreatedUtc;
            return true;
        }

        return false;
    }

    public async Task<InnvtBackupRecoveryReport> RecoverInterruptedMigrationAsync(CancellationToken cancellationToken = default)
    {
        var scanDirs = new HashSet<string>(StringComparer.Ordinal);
        if (gateService.TryResolveActiveBackupDirectory(out var activeDir, out _) &&
            !string.IsNullOrWhiteSpace(activeDir))
        {
            scanDirs.Add(activeDir);
        }

        foreach (var location in gateService.DetectBackupLocations())
        {
            if (!string.IsNullOrWhiteSpace(location.SuggestedDirectoryPath))
            {
                scanDirs.Add(location.SuggestedDirectoryPath);
            }
        }

        var report = await coordinator.RecoverInterruptedMigrationAsync(scanDirs, cancellationToken)
            .ConfigureAwait(false);
        if (report.FoundInterruptedMigration && report.PreservedEndpoint is { } preserved)
        {
            gateService.UpdateBackupPreference(
                preserved.Provider,
                preserved.CustomPath,
                preserved.Cadence);
        }

        return report;
    }

    public void Dispose()
    {
        coordinator.Dispose();
        backupNowGate.Dispose();
    }

    private async Task<List<InnvtBackupFileDigest>> BuildDigestsAndVerifyAsync(
        string stagingDirectory,
        string keyFingerprint,
        CancellationToken cancellationToken)
    {
        var digests = new List<InnvtBackupFileDigest>();
        foreach (var file in Directory.EnumerateFiles(stagingDirectory, "*", SearchOption.AllDirectories)
                     .OrderBy(static p => p, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetFileName(file), InnvtBackupArchiveManifest.FileName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!await transferAdapter.VerifyEncryptedBackupFileAsync(file, keyFingerprint, cancellationToken)
                    .ConfigureAwait(false))
            {
                return [];
            }

            var (size, sha256) = await ComputeSha256AndSizeAsync(file, cancellationToken).ConfigureAwait(false);
            digests.Add(new InnvtBackupFileDigest(Path.GetRelativePath(stagingDirectory, file), size, sha256));
        }

        return digests;
    }

    private static async Task<(long SizeBytes, string Sha256Hex)> ComputeSha256AndSizeAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81920,
            FileOptions.SequentialScan);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await fs.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer.AsSpan(0, read));
            total += read;
        }

        return (total, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }

    private static async Task WriteFlushedJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ArchiveJsonOptions);
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.WriteThrough
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var fs = new FileStream(path, options);
        await fs.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
        fs.Flush(flushToDisk: true);
    }

    private static List<string> EnumerateNonTransientEntries(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var list = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var name = Path.GetFileName(entry);
            if (name.StartsWith(StagingDirectoryPrefix, StringComparison.Ordinal)
                || name.StartsWith(AsideDirectoryPrefix, StringComparison.Ordinal)
                || name.StartsWith(WriteProbePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            list.Add(entry);
        }

        return list;
    }

    private static void PromoteDirectoryContents(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
        {
            var name = Path.GetFileName(entry);
            var dest = Path.Combine(targetDir, name);
            if (Directory.Exists(entry))
            {
                if (Directory.Exists(dest))
                {
                    Directory.Delete(dest, recursive: true);
                }

                Directory.Move(entry, dest);
            }
            else if (File.Exists(entry))
            {
                File.Move(entry, dest, overwrite: true);
            }
        }
    }

    private static void RestoreAside(string targetDir, string? asideDir)
    {
        if (string.IsNullOrWhiteSpace(asideDir) || !Directory.Exists(asideDir))
        {
            return;
        }

        try
        {
            PromoteDirectoryContents(asideDir, targetDir);
            TryDeleteDirectory(asideDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSameOrDescendantPath(string candidate, string potentialAncestor)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(candidate, potentialAncestor, comparison))
        {
            return true;
        }

        var prefix = potentialAncestor.EndsWith(Path.DirectorySeparatorChar)
            ? potentialAncestor
            : potentialAncestor + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, comparison);
    }
}
