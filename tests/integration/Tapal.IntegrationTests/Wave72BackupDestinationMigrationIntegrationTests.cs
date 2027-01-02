// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2027 Tapal Foundation contributors.

using System.Text.Json;
using Innvt.Framework.Abstractions.Onboarding;
using Innvt.Framework.Avalonia.Controls;
using Innvt.Framework.Core.Onboarding;
using Tapal.App.Services;
using Tapal.Core.Domain;
using Tapal.Data.Store;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.IntegrationTests;

public sealed class Wave72BackupDestinationMigrationIntegrationTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        Path.GetTempPath(),
        "tapal-w72-mig-int-" + Guid.NewGuid().ToString("N")[..10]);

    public Wave72BackupDestinationMigrationIntegrationTests()
    {
        Directory.CreateDirectory(tempRoot);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        TryDeleteDirectory(tempRoot);
    }

    [Fact]
    public void ResolveLocalBackupFallbackRoot_IsSiblingOutsideDataDirectory_NeverNestedInLiveVault()
    {
        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "fallback-root"));
        var localEndpoint = harness.MigrationService.ResolveCurrentActiveEndpoint();
        var dataCanonical = FileSystemBackupDestinationProbe.Instance.NormalizeCanonicalPath(harness.Platform.Paths.DataDirectory);
        var backupCanonical = FileSystemBackupDestinationProbe.Instance.NormalizeCanonicalPath(localEndpoint.DirectoryPath);

        Assert.Equal(InnvtBackupProvider.LocalOnly, localEndpoint.Provider);
        Assert.NotEqual(dataCanonical, backupCanonical);
        Assert.False(backupCanonical.StartsWith(dataCanonical + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.False(dataCanonical.StartsWith(backupCanonical + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task EndToEnd_AllDestinationTransitions_MoveAndKeep_PreserveRealSqlCipherRows_And_DetectIntegrity()
    {
        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "transitions"));
        await harness.SeedAccountAndMessageAsync("acc-t1", "msg-t1", "Hello SQLCipher Transition");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        // 1. Live BackupNowAsync exports real SQLCipher DB + settings + manifests and populates summary metadata.
        var backupNow = await harness.MigrationService.BackupNowAsync(cts.Token);
        Assert.True(backupNow.Succeeded, backupNow.Message);
        Assert.NotNull(backupNow.DirectoryPath);
        Assert.True(File.Exists(Path.Combine(backupNow.DirectoryPath!, TapalBackupSnapshotTransferAdapter.MailDatabaseSnapshotFileName)));
        Assert.True(File.Exists(Path.Combine(backupNow.DirectoryPath!, InnvtBackupArchiveManifest.FileName)));
        Assert.True(harness.MigrationService.TryReadActiveBackupSnapshotInfo(out var lastUtc, out var totalBytes));
        Assert.NotNull(lastUtc);
        Assert.True(totalBytes > 0);

        var localDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.LocalOnly);
        var gdriveDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.GoogleDrive);
        var oneDriveDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.OneDrive);
        var iCloudDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.AppleICloudDrive);

        // 2. LocalOnly -> GoogleDrive (Move): cleans old Local copy, preserves live vault, reports async cloud note.
        var toGdrive = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.GoogleDrive,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(toGdrive.IsSuccess, $"{toGdrive.Status}: {toGdrive.Message}");
        Assert.Equal(InnvtBackupMigrationStatus.Succeeded, toGdrive.Status);
        Assert.Contains("Google Drive syncs in the background", toGdrive.AsyncCloudSyncNote, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(gdriveDir, "tapal.db")));
        Assert.True(await harness.MailStore.VerifyEncryptedDatabaseSnapshotAsync(Path.Combine(gdriveDir, "tapal.db"), cts.Token));
        Assert.False(File.Exists(Path.Combine(localDir, "tapal.db")));
        var leftoverInLocal = Directory.Exists(localDir)
            ? Directory.EnumerateFileSystemEntries(localDir).Select(Path.GetFileName).OrderBy(static n => n, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();
        Assert.True(leftoverInLocal.Length == 0, $"Unexpected leftover in localDir after Move: [{string.Join(", ", leftoverInLocal)}]");

        // Live vault MUST remain intact.
        var liveMsg = await harness.MailStore.ReadMessageAsync("msg-t1", cts.Token);
        Assert.NotNull(liveMsg);

        // 3. GoogleDrive -> OneDrive (KeepOldCopy): retains Google Drive backup & verifies OneDrive copy.
        var toOneDrive = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.OneDrive,
                null,
                InnvtBackupCadence.Weekly,
                InnvtBackupOldDestinationDisposition.KeepOldCopy),
            cancellationToken: cts.Token);
        Assert.True(toOneDrive.IsSuccess, $"{toOneDrive.Status}: {toOneDrive.Message}");
        Assert.Contains("Microsoft OneDrive syncs in the background", toOneDrive.AsyncCloudSyncNote, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(gdriveDir, "tapal.db")));
        Assert.True(File.Exists(Path.Combine(oneDriveDir, "tapal.db")));

        // 4. OneDrive -> Apple iCloud Drive (Move) -> LocalOnly (Move).
        var toICloud = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.AppleICloudDrive,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(toICloud.IsSuccess, $"{toICloud.Status}: {toICloud.Message}");
        Assert.Contains("Apple iCloud Drive syncs in the background", toICloud.AsyncCloudSyncNote, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(oneDriveDir, "tapal.db")));
        Assert.True(File.Exists(Path.Combine(iCloudDir, "tapal.db")));

        var backToLocal = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.LocalOnly,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(backToLocal.IsSuccess, $"{backToLocal.Status}: {backToLocal.Message}");
        Assert.Null(backToLocal.AsyncCloudSyncNote);
        Assert.False(File.Exists(Path.Combine(iCloudDir, "tapal.db")));
        Assert.True(File.Exists(Path.Combine(localDir, "tapal.db")));

        // 5. LocalOnly -> CustomFolder A -> CustomFolder B.
        var customRootA = Path.Combine(harness.RootDir, "CustomA");
        var customRootB = Path.Combine(harness.RootDir, "CustomB");
        var toCustomA = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                customRootA,
                InnvtBackupCadence.Weekly,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(toCustomA.IsSuccess, $"{toCustomA.Status}: {toCustomA.Message}");
        Assert.True(File.Exists(Path.Combine(harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, customRootA), "tapal.db")));

        var toCustomB = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                customRootB,
                InnvtBackupCadence.Manual,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(toCustomB.IsSuccess, $"{toCustomB.Status}: {toCustomB.Message}");
        Assert.False(File.Exists(Path.Combine(harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, customRootA), "tapal.db")));
        Assert.True(File.Exists(Path.Combine(harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, customRootB), "tapal.db")));
    }

    [Fact]
    public async Task SameDestination_TrailingSlashAndSymlink_ReturnsAlreadyActive_WithoutMutating()
    {
        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "same-dest"));
        await harness.SeedAccountAndMessageAsync("acc-same", "msg-same", "Same");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var customRoot = Path.Combine(harness.RootDir, "CustomTarget");
        var first = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                customRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(first.IsSuccess);

        var sameTrailing = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                customRoot + Path.DirectorySeparatorChar,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.AlreadyActive, sameTrailing.Status);

        var symlinkRoot = Path.Combine(harness.RootDir, "CustomTargetLink");
        Directory.CreateSymbolicLink(symlinkRoot, customRoot);
        var sameSymlink = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                symlinkRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.AlreadyActive, sameSymlink.Status);
    }

    [Fact]
    public async Task TargetConflict_Prompt_Cancel_Overwrite_And_RestoreRealSqlCipherDatabase()
    {
        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "conflict-restore"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        // Seed v1 DB ("msg-v1") and back it up into conflictCustomRoot.
        await harness.SeedAccountAndMessageAsync("acc-v1", "msg-v1", "Original Backup V1");
        var conflictRoot = Path.Combine(harness.RootDir, "ConflictDrive");
        var seededTarget = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                conflictRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(seededTarget.IsSuccess);

        // Switch back to LocalOnly and mutate live DB to v2 ("msg-v2").
        var backLocal = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.LocalOnly,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.KeepOldCopy),
            cancellationToken: cts.Token);
        Assert.True(backLocal.IsSuccess);

        await harness.SeedMessageOnlyAsync("acc-v1", "msg-v2", "Newer Live V2");
        Assert.NotNull(await harness.MailStore.ReadMessageAsync("msg-v2", cts.Token));

        // 1. Prompt detects valid matching conflict.
        var promptRes = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                conflictRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.Prompt,
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.TargetBackupConflict, promptRes.Status);
        Assert.NotNull(promptRes.Conflict);
        Assert.True(promptRes.Conflict!.HasManifest);
        Assert.True(promptRes.Conflict.IsVerifiedIntact);
        Assert.True(promptRes.Conflict.KeyFingerprintMatches);

        // 2. Cancel leaves live v2 untouched.
        var cancelRes = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                conflictRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.Cancel,
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.Cancelled, cancelRes.Status);
        Assert.NotNull(await harness.MailStore.ReadMessageAsync("msg-v2", cts.Token));

        // 3. RestoreFromExistingTarget restores v1 SQLCipher rows into live DB while preserving pre-restore archive.
        var restoreRes = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                conflictRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.RestoreFromExistingTarget,
            cancellationToken: cts.Token);
        Assert.True(restoreRes.IsSuccess);
        Assert.Equal(InnvtBackupProvider.CustomFolder, harness.GateService.CurrentState.BackupProvider);
        Assert.NotNull(await harness.MailStore.ReadMessageAsync("msg-v1", cts.Token));
        Assert.Null(await harness.MailStore.ReadMessageAsync("msg-v2", cts.Token));
        var preRestoreDirs = Directory.GetDirectories(
            Path.Combine(harness.Platform.Paths.DataDirectory, "recovery"),
            "pre-restore-*");
        Assert.NotEmpty(preRestoreDirs);

        // 4. Seed new live msg-v3 on LocalOnly (overwriting prior kept local backup cleanly), then OverwriteTargetWithCurrent replaces conflict target.
        var toLocalAgain = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.LocalOnly,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.KeepOldCopy),
            InnvtBackupTargetConflictResolution.OverwriteTargetWithCurrent,
            cancellationToken: cts.Token);
        Assert.True(toLocalAgain.IsSuccess, $"{toLocalAgain.Status}: {toLocalAgain.Message}");
        await harness.SeedMessageOnlyAsync("acc-v1", "msg-v3", "Live V3 Overwrite");

        var overwriteRes = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                conflictRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.OverwriteTargetWithCurrent,
            cancellationToken: cts.Token);
        Assert.True(overwriteRes.IsSuccess);
        var conflictTargetDb = Path.Combine(
            harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, conflictRoot),
            "tapal.db");
        Assert.True(await harness.MailStore.VerifyEncryptedDatabaseSnapshotAsync(conflictTargetDb, cts.Token));
    }

    [Fact]
    public async Task ForeignKeyTargetBackup_RejectsRestoreSafely_WithKeyFingerprintMismatch()
    {
        var harnessA = new RealTapalBackupHarness(Path.Combine(tempRoot, "foreign-a"));
        var harnessB = new RealTapalBackupHarness(Path.Combine(tempRoot, "foreign-b"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        await harnessA.SeedAccountAndMessageAsync("acc-a", "msg-a", "Workspace A Secret");
        await harnessB.SeedAccountAndMessageAsync("acc-b", "msg-b", "Workspace B Secret");

        var sharedTarget = Path.Combine(tempRoot, "foreign-shared-target");
        var exportFromA = await harnessA.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                sharedTarget,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.KeepOldCopy),
            cancellationToken: cts.Token);
        Assert.True(exportFromA.IsSuccess);

        var promptFromB = await harnessB.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                sharedTarget,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.Prompt,
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.TargetBackupConflict, promptFromB.Status);
        Assert.NotNull(promptFromB.Conflict);
        Assert.True(promptFromB.Conflict!.HasManifest);
        Assert.False(promptFromB.Conflict.KeyFingerprintMatches);
        Assert.False(promptFromB.Conflict.IsVerifiedIntact);

        var blockedRestore = await harnessB.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                sharedTarget,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            InnvtBackupTargetConflictResolution.RestoreFromExistingTarget,
            cancellationToken: cts.Token);
        Assert.False(blockedRestore.IsSuccess);
        Assert.Equal(InnvtBackupMigrationStatus.KeyFingerprintMismatch, blockedRestore.Status);
        Assert.NotNull(await harnessB.MailStore.ReadMessageAsync("msg-b", cts.Token));
        Assert.Null(await harnessB.MailStore.ReadMessageAsync("msg-a", cts.Token));
    }

    [Fact]
    public async Task UnhydratedCloudStub_InsufficientSpace_ReadOnlyProbe_And_NestedLiveVault_AbortBeforeMutating()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        // 1. Nested or live vault path rejection.
        var hNested = new RealTapalBackupHarness(Path.Combine(tempRoot, "nested"));
        await hNested.SeedAccountAndMessageAsync("acc-n", "msg-n", "Nested");
        var nestedRes = await hNested.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                hNested.Platform.Paths.DataDirectory,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.InvalidNestedOrLiveVaultPath, nestedRes.Status);

        // 2. Unhydrated .icloud source placeholder rejection.
        var hStub = new RealTapalBackupHarness(Path.Combine(tempRoot, "stub"));
        await hStub.SeedAccountAndMessageAsync("acc-s", "msg-s", "Stub");
        var iCloudDir = hStub.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.AppleICloudDrive);
        Directory.CreateDirectory(iCloudDir);
        await File.WriteAllTextAsync(Path.Combine(iCloudDir, ".tapal.db.icloud"), "placeholder", cts.Token);
        hStub.GateService.UpdateBackupPreference(InnvtBackupProvider.AppleICloudDrive, null, InnvtBackupCadence.Daily);

        var stubRes = await hStub.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.LocalOnly,
                null,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.SourceCloudFilesNotDownloaded, stubRes.Status);
        Assert.NotEmpty(stubRes.UnhydratedCloudFiles);

        // 3. Insufficient free space rejection BEFORE exporting.
        var lowSpaceProbe = new SimulatedProbe { OverrideFreeBytes = 1024L };
        var hSpace = new RealTapalBackupHarness(Path.Combine(tempRoot, "space"), lowSpaceProbe);
        await hSpace.SeedAccountAndMessageAsync("acc-sp", "msg-sp", "Low Space");
        var spaceTarget = Path.Combine(hSpace.RootDir, "SmallDrive");
        var spaceRes = await hSpace.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                spaceTarget,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.InsufficientSpace, spaceRes.Status);
        Assert.Equal(1024L, spaceRes.AvailableBytes);
        Assert.True(spaceRes.RequiredBytes > 1024L);

        // 4. Read-only / permission denied write-probe failure aborts cleanly.
        var readOnlyProbe = new SimulatedProbe
        {
            OverrideProbeResult = new InnvtBackupDestinationProbeResult(
                IsReachable: true,
                IsWritable: false,
                CanonicalDirectoryPath: Path.Combine(tempRoot, "ro", "Target", "Tapal", "Backups"),
                AvailableFreeBytes: 1024L * 1024L * 1024L,
                FailureStatus: InnvtBackupMigrationStatus.ReadOnlyVolume,
                DiagnosticMessage: "Read-only volume")
        };
        var hRo = new RealTapalBackupHarness(Path.Combine(tempRoot, "ro"), readOnlyProbe);
        await hRo.SeedAccountAndMessageAsync("acc-ro", "msg-ro", "ReadOnly");
        var roRes = await hRo.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                Path.Combine(hRo.RootDir, "Target"),
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.Equal(InnvtBackupMigrationStatus.ReadOnlyVolume, roRes.Status);
        Assert.Equal(InnvtBackupProvider.LocalOnly, hRo.GateService.CurrentState.BackupProvider);
    }

    [Fact]
    public async Task DisconnectedOldSourceCleanupFailure_ReturnsCompletedWithCleanupWarning_AndCommitsNewTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "cleanup-warn"));
        await harness.SeedAccountAndMessageAsync("acc-cw", "msg-cw", "Cleanup Warning");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        var customSourceRoot = Path.Combine(harness.RootDir, "OldExternal");
        var switch1 = await harness.MigrationService.SwitchDestinationAsync(
            new InnvtBackupDestinationChangeRequestedArgs(
                InnvtBackupProvider.CustomFolder,
                customSourceRoot,
                InnvtBackupCadence.Daily,
                InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
            cancellationToken: cts.Token);
        Assert.True(switch1.IsSuccess);

        var oldDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, customSourceRoot);
        var backupFile = Path.Combine(oldDir, "tapal.db");
        Assert.True(File.Exists(backupFile));

        // Lock directory read-only (0555) so deleting old artifacts raises UnauthorizedAccessException
        // -> Coordinator MUST commit new target cleanly and return CompletedWithCleanupWarning!
        File.SetUnixFileMode(oldDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var newTargetRoot = Path.Combine(harness.RootDir, "NewDrive");
            var switch2 = await harness.MigrationService.SwitchDestinationAsync(
                new InnvtBackupDestinationChangeRequestedArgs(
                    InnvtBackupProvider.CustomFolder,
                    newTargetRoot,
                    InnvtBackupCadence.Daily,
                    InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit),
                cancellationToken: cts.Token);

            Assert.True(switch2.IsSuccess);
            Assert.Equal(InnvtBackupMigrationStatus.CompletedWithCleanupWarning, switch2.Status);
            Assert.False(string.IsNullOrWhiteSpace(switch2.CleanupWarning));
            Assert.Equal(
                harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, newTargetRoot),
                harness.MigrationService.ResolveCurrentActiveEndpoint().DirectoryPath);
        }
        finally
        {
            File.SetUnixFileMode(oldDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task InterruptedMigrationCrashRecovery_RestoresAside_CleansStaging_ZeroLeftoverGarbage()
    {
        var harness = new RealTapalBackupHarness(Path.Combine(tempRoot, "crash-recovery"));
        await harness.SeedAccountAndMessageAsync("acc-cr", "msg-cr", "Crash Safe");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        var customTargetRoot = Path.Combine(harness.RootDir, "CrashTarget");
        var targetDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.CustomFolder, customTargetRoot);
        var localDir = harness.GateService.ResolveBackupDirectoryFor(InnvtBackupProvider.LocalOnly);
        Directory.CreateDirectory(targetDir);
        Directory.CreateDirectory(localDir);

        var stagingDir = Path.Combine(targetDir, $"{TapalBackupMigrationService.StagingDirectoryPrefix}crashed123");
        var asideDir = Path.Combine(targetDir, $"{TapalBackupMigrationService.AsideDirectoryPrefix}crashed123");
        Directory.CreateDirectory(stagingDir);
        Directory.CreateDirectory(asideDir);
        await File.WriteAllTextAsync(Path.Combine(stagingDir, "partial.tmp"), "incomplete", cts.Token);
        await File.WriteAllTextAsync(Path.Combine(asideDir, "preserved.marker"), "ok", cts.Token);

        var journalStore = new FileBackupMigrationJournalStore(harness.Platform.Paths.ConfigDirectory);
        await journalStore.SaveAsync(new InnvtBackupMigrationJournalEntry
        {
            MigrationId = "crashed123",
            Stage = InnvtBackupMigrationStage.Staged,
            Source = new InnvtBackupEndpoint(InnvtBackupProvider.LocalOnly, localDir, InnvtBackupCadence.Daily),
            Target = new InnvtBackupEndpoint(InnvtBackupProvider.CustomFolder, targetDir, InnvtBackupCadence.Weekly, customTargetRoot),
            StagingDirectoryPath = stagingDir,
            BackupAsideDirectoryPath = asideDir,
            Disposition = InnvtBackupOldDestinationDisposition.RemoveAfterVerifiedCommit,
            UpdatedUtc = DateTimeOffset.UtcNow
        }, cts.Token);

        var report = await harness.MigrationService.RecoverInterruptedMigrationAsync(cts.Token);
        Assert.True(report.FoundInterruptedMigration);
        Assert.Equal(InnvtBackupMigrationStage.Staged, report.InterruptedStage);
        Assert.True(report.CleanedStagingDirectoriesCount >= 2);
        Assert.Equal(InnvtBackupProvider.LocalOnly, harness.GateService.CurrentState.BackupProvider);
        Assert.False(File.Exists(harness.MigrationService.JournalFilePath));
        Assert.True(File.Exists(Path.Combine(targetDir, "preserved.marker")));
        Assert.Empty(Directory.GetDirectories(targetDir, ".innvt-migration-*"));
    }

    private sealed class RealTapalBackupHarness
    {
        public string RootDir { get; }
        public LocalDevelopmentPlatformServices Platform { get; }
        public SqliteLocalMailStore MailStore { get; }
        public AccountConfigurationStore AccountStore { get; }
        public AccountSettingsBackupService SettingsBackupService { get; }
        public TapalOnboardingGateService GateService { get; }
        public TapalBackupMigrationService MigrationService { get; }

        public RealTapalBackupHarness(string rootDir, IBackupDestinationProbe? probe = null)
        {
            RootDir = rootDir;
            Directory.CreateDirectory(rootDir);
            Platform = new LocalDevelopmentPlatformServices(rootDir);
            Directory.CreateDirectory(Platform.Paths.DataDirectory);
            Directory.CreateDirectory(Platform.Paths.ConfigDirectory);

            var options = new TapalStoreOptions(
                DatabasePath: Path.Combine(Platform.Paths.DataDirectory, "tapal.db"),
                BlobRoot: Path.Combine(Platform.Paths.DataDirectory, "blobs"),
                EncryptAtRest: true,
                EnableFullTextSearch: true);
            MailStore = new SqliteLocalMailStore(options, Platform.SecretStore);
            AccountStore = new AccountConfigurationStore(Platform, MailStore);
            SettingsBackupService = new AccountSettingsBackupService(Platform, AccountStore);

            var cloudHome = Path.Combine(rootDir, "MockCloudUser");
            var resolver = new InnvtBackupLocationResolver(new TestCloudEnvProbe(cloudHome));
            GateService = new TapalOnboardingGateService(Platform, backupLocationResolver: resolver);
            MigrationService = new TapalBackupMigrationService(
                Platform,
                MailStore,
                GateService,
                SettingsBackupService,
                destinationProbe: probe);
        }

        public async Task SeedAccountAndMessageAsync(string accountId, string messageId, string subject)
        {
            await MailStore.InitializeAsync(CancellationToken.None);
            await MailStore.UpsertAccountAsync(
                new MailAccount(accountId, "Test Owner", $"{accountId}@example.invalid", MailProviderKind.ImapSmtp, true),
                CancellationToken.None);
            await MailStore.UpsertFoldersAsync(
                [new MailFolder($"{accountId}-inbox", accountId, "Inbox", WellKnownFolder.Inbox, "INBOX", 1, 1)],
                CancellationToken.None);
            await SeedMessageOnlyAsync(accountId, messageId, subject);
        }

        public Task SeedMessageOnlyAsync(string accountId, string messageId, string subject)
        {
            var summary = new MailMessageSummary(
                Id: messageId,
                AccountId: accountId,
                FolderId: $"{accountId}-inbox",
                From: "sender@example.invalid",
                To: [$"{accountId}@example.invalid"],
                Cc: [],
                Subject: subject,
                BodyPreview: subject,
                Date: DateTimeOffset.UtcNow,
                IsRead: false,
                IsFlagged: false,
                HasAttachments: false,
                ThreadId: null);
            return MailStore.UpsertMessageAsync(
                new MailMessage(summary, $"Body for {subject}", null, [], [], false),
                string.Empty,
                CancellationToken.None);
        }
    }

    private sealed class TestCloudEnvProbe : IInnvtBackupEnvironmentProbe
    {
        private readonly string fakeHome;

        public TestCloudEnvProbe(string fakeHome)
        {
            this.fakeHome = fakeHome;
            Directory.CreateDirectory(Path.Combine(fakeHome, "Library", "Mobile Documents", "com~apple~CloudDocs"));
            Directory.CreateDirectory(Path.Combine(fakeHome, "Library", "CloudStorage", "GoogleDrive-owner@example.invalid", "My Drive"));
            Directory.CreateDirectory(Path.Combine(fakeHome, "Library", "CloudStorage", "OneDrive-Personal"));
        }

        public bool IsMacOS => true;
        public bool IsWindows => false;
        public string? UserProfilePath => fakeHome;
        public string? GetEnvironmentVariable(string variableName) => null;
        public bool DirectoryExists(string path) => Directory.Exists(path);
        public IEnumerable<string> EnumerateDirectories(string directoryPath, string searchPattern) =>
            Directory.Exists(directoryPath)
                ? Directory.EnumerateDirectories(directoryPath, searchPattern, SearchOption.TopDirectoryOnly).ToArray()
                : Array.Empty<string>();
    }

    private sealed class SimulatedProbe : IBackupDestinationProbe
    {
        public InnvtBackupDestinationProbeResult? OverrideProbeResult { get; init; }
        public long? OverrideFreeBytes { get; init; }

        public string NormalizeCanonicalPath(string path) =>
            FileSystemBackupDestinationProbe.Instance.NormalizeCanonicalPath(path);

        public async Task<InnvtBackupDestinationProbeResult> ProbeWriteAccessAsync(string targetDirectory, CancellationToken cancellationToken)
        {
            if (OverrideProbeResult is not null)
            {
                return OverrideProbeResult;
            }

            var real = await FileSystemBackupDestinationProbe.Instance.ProbeWriteAccessAsync(targetDirectory, cancellationToken);
            return OverrideFreeBytes is { } free ? real with { AvailableFreeBytes = free } : real;
        }

        public Task<IReadOnlyList<string>> DetectUnhydratedCloudStubsAsync(string directory, CancellationToken cancellationToken) =>
            FileSystemBackupDestinationProbe.Instance.DetectUnhydratedCloudStubsAsync(directory, cancellationToken);

        public long? TryGetAvailableFreeSpaceBytes(string targetDirectory) =>
            OverrideFreeBytes ?? FileSystemBackupDestinationProbe.Instance.TryGetAvailableFreeSpaceBytes(targetDirectory);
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
