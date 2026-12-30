// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Storage;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Storage;

namespace Tapal.UnitTests;

public sealed class Wave21FrameworkWave12DAdoptionTests
{
    [Fact]
    public void AppUninstallPlanner_validates_retention_modes_backup_and_confirmation_without_filesystem_mutations()
    {
        var planner = new AppUninstallPlanner();
        var root = Path.Combine("/private/tmp", $"tapal-w21-uninstall-{Guid.NewGuid():N}");
        var dataDir = Path.Combine(root, "data");
        var cacheDir = Path.Combine(root, "cache");
        var backupFile = Path.Combine("/private/tmp", $"tapal-w21-backup-{Guid.NewGuid():N}.tapalbackup");

        var inventory = new AppDataFootprintInventory(
            AppId: "tapal",
            BundleIdentifier: "org.tapalfoundation.tapal",
            Entries:
            [
                new AppFootprintEntry(
                    AppFootprintEntryKind.ApplicationSupportData,
                    dataDir,
                    IsRequiredForCleanUninstall: true,
                    RequiresExplicitUserConfirmation: true,
                    Description: "Tapal user workspace data."),
                new AppFootprintEntry(
                    AppFootprintEntryKind.CacheDirectory,
                    cacheDir,
                    IsRequiredForCleanUninstall: true,
                    RequiresExplicitUserConfirmation: false,
                    Description: "Tapal cache.")
            ]);

        var keepPlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.KeepUserDataAndCredentials));
        Assert.Equal(AppUninstallPlanStatus.Ready, keepPlan.Status);
        Assert.True(keepPlan.IsExecutable);
        Assert.Contains(keepPlan.PreservedEntries, e => e.Target == dataDir);

        var purgePlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.PurgeCachesAndAppOnly));
        Assert.Equal(AppUninstallPlanStatus.Ready, purgePlan.Status);
        Assert.True(purgePlan.IsExecutable);
        Assert.Contains(purgePlan.PreservedEntries, e => e.Target == dataDir);

        var missingBackupPlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.FullCleanResetWithPreUninstallBackup));
        Assert.Equal(AppUninstallPlanStatus.MissingPreUninstallBackupDestination, missingBackupPlan.Status);
        Assert.False(missingBackupPlan.IsExecutable);

        var missingTokenPlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.FullCleanResetConfirmedWithoutBackup,
            RequireEncryptedBackup: false));
        Assert.Equal(AppUninstallPlanStatus.MissingDestructiveConfirmation, missingTokenPlan.Status);
        Assert.False(missingTokenPlan.IsExecutable);

        var unsafeOverlapPlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.FullCleanResetWithPreUninstallBackup,
            PreUninstallBackupPath: Path.Combine(dataDir, "inside-data.tapalbackup"),
            ExplicitDestructiveConfirmationToken: AppUninstallPlanner.CreateDestructiveConfirmationToken("tapal")));
        Assert.Equal(AppUninstallPlanStatus.UnsafePathRefused, unsafeOverlapPlan.Status);
        Assert.False(unsafeOverlapPlan.IsExecutable);

        var confirmedBackupPlan = planner.BuildPlan(new AppUninstallRequest(
            inventory,
            AppUninstallRetentionMode.FullCleanResetWithPreUninstallBackup,
            PreUninstallBackupPath: backupFile,
            ExplicitDestructiveConfirmationToken: AppUninstallPlanner.CreateDestructiveConfirmationToken("tapal")));
        Assert.Equal(AppUninstallPlanStatus.Ready, confirmedBackupPlan.Status);
        Assert.True(confirmedBackupPlan.IsExecutable);
        Assert.Empty(confirmedBackupPlan.PreservedEntries);

        var invalidInventoryPlan = planner.BuildPlan(new AppUninstallRequest(
            new AppDataFootprintInventory("tapal", "org.tapalfoundation.tapal", []),
            AppUninstallRetentionMode.PurgeCachesAndAppOnly));
        Assert.Equal(AppUninstallPlanStatus.InvalidInventory, invalidInventoryPlan.Status);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void RetainedFileHandoffCoordinator_enforces_consent_bounds_capacity_and_entered_unknown()
    {
        var capabilities = new RetainedFilePlatformCapabilities(
            SupportsReadOnlyOpen: true,
            SupportsStagingCopy: true,
            SupportsExternalLaunch: true,
            SupportsUriGrant: false,
            SupportsQuarantineMetadata: false);
        var coordinator = new RetainedFileHandoffCoordinator(capabilities, maxActiveLeases: 2);
        var nowUtc = new DateTimeOffset(2026, 12, 18, 6, 0, 0, TimeSpan.Zero);
        var validConsent = new RetainedFileHandoffConsent(
            "consent-nonce-1",
            nowUtc.AddMinutes(-1),
            TimeSpan.FromMinutes(10),
            MaxAllowedBytes: 1024,
            RequiresSameUserOwnership: true);

        var openCount = 0;
        var expired = coordinator.Prepare(
            new RetainedFileHandoffRequest("report.pdf", 128, "application/pdf", validConsent, false),
            nowUtc.AddMinutes(30),
            _ => { openCount++; return new TrackingHandle(); });
        Assert.Equal(RetainedFileHandoffDisposition.ConsentMissingOrExpired, expired.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.BeforeEntry, expired.Phase);
        Assert.Equal(0, openCount);

        var traversal = coordinator.Prepare(
            new RetainedFileHandoffRequest("../secret.txt", 128, "text/plain", validConsent, false),
            nowUtc,
            _ => { openCount++; return new TrackingHandle(); });
        Assert.Equal(RetainedFileHandoffDisposition.RefusedBeforeEntry, traversal.Disposition);
        Assert.Equal(0, openCount);

        var oversized = coordinator.Prepare(
            new RetainedFileHandoffRequest("huge.bin", 4096, "application/octet-stream", validConsent, false),
            nowUtc,
            _ => { openCount++; return new TrackingHandle(); });
        Assert.Equal(RetainedFileHandoffDisposition.RefusedBeforeEntry, oversized.Disposition);
        Assert.Equal(0, openCount);

        var handle1 = new TrackingHandle();
        var prepared1 = coordinator.Prepare(
            new RetainedFileHandoffRequest("notes.txt", 256, "text/plain", validConsent, true),
            nowUtc,
            _ => handle1);
        Assert.Equal(RetainedFileHandoffDisposition.Prepared, prepared1.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.Prepared, prepared1.Phase);
        Assert.NotNull(prepared1.LeaseId);
        Assert.Equal(1, coordinator.ActiveLeaseCount);

        var launched = coordinator.TryLaunch(prepared1.LeaseId!, h => Assert.Same(handle1, h));
        Assert.Equal(RetainedFileHandoffDisposition.Launched, launched.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.Launched, launched.Phase);

        var handle2 = new TrackingHandle();
        var prepared2 = coordinator.Prepare(
            new RetainedFileHandoffRequest("second.txt", 64, "text/plain", validConsent, false),
            nowUtc,
            _ => handle2);
        Assert.Equal(RetainedFileHandoffDisposition.Prepared, prepared2.Disposition);
        Assert.Equal(2, coordinator.ActiveLeaseCount);

        var overCapacity = coordinator.Prepare(
            new RetainedFileHandoffRequest("third.txt", 64, "text/plain", validConsent, false),
            nowUtc,
            _ => new TrackingHandle());
        Assert.Equal(RetainedFileHandoffDisposition.CapacityExceeded, overCapacity.Disposition);
        Assert.Equal(2, coordinator.ActiveLeaseCount);

        var disposed1 = coordinator.TryDisposeLease(prepared1.LeaseId!, out var disposeErr1);
        Assert.Null(disposeErr1);
        Assert.True(handle1.IsDisposed);
        Assert.Equal(RetainedFileHandoffPhase.Disposed, disposed1.Phase);
        Assert.Equal(1, coordinator.ActiveLeaseCount);

        var openFailure = new InvalidOperationException("Open failed mid-stage");
        var openUnknown = coordinator.Prepare(
            new RetainedFileHandoffRequest("broken.txt", 64, "text/plain", validConsent, false),
            nowUtc,
            _ => throw openFailure);
        Assert.Equal(RetainedFileHandoffDisposition.EnteredUnknownFailure, openUnknown.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.EnteredUnknown, openUnknown.Phase);
        Assert.Same(openFailure, openUnknown.FirstFailure);

        var launchFailure = new IOException("Launch failed");
        var launchUnknown = coordinator.TryLaunch(prepared2.LeaseId!, _ => throw launchFailure);
        Assert.Equal(RetainedFileHandoffDisposition.EnteredUnknownFailure, launchUnknown.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.EnteredUnknown, launchUnknown.Phase);
        Assert.Same(launchFailure, launchUnknown.FirstFailure);

        var disposeFailure = new ObjectDisposedException("handle2");
        handle2.DisposeException = disposeFailure;
        var disposeUnknown = coordinator.TryDisposeLease(prepared2.LeaseId!, out var retainedErr);
        Assert.Equal(RetainedFileHandoffDisposition.EnteredUnknownFailure, disposeUnknown.Disposition);
        Assert.Equal(RetainedFileHandoffPhase.EnteredUnknown, disposeUnknown.Phase);
        Assert.Same(launchFailure, retainedErr);
    }

    [Fact]
    public void StagedCellCustody_enforces_owner_only_retirement_external_loans_and_held_uncertainty()
    {
        var owner = new object();
        var foreignOwner = new object();
        var quotaReleased = 0;
        var custody = new StagedCellCustody<DummyCell>(owner, () => quotaReleased++, maxExternalLoans: 2);

        Assert.Equal(StagedCellPhase.ClaimedPreEntry, custody.Phase);
        Assert.True(custody.TryMarkQuotaReserved());
        Assert.Equal(StagedCellPhase.QuotaReserved, custody.Phase);

        var cell = new DummyCell();
        Assert.True(custody.TryAttachCell(cell, isComplete: true));
        Assert.Equal(StagedCellPhase.Active, custody.Phase);

        var loan1 = new TrackingLoan("lock", throwOnReturn: false);
        Assert.True(custody.TryRegisterExternalLoan(loan1));
        Assert.Equal(1, custody.RegisteredLoanCount);

        var wrong = custody.TryRetire(foreignOwner, c => c.Closed = true, out var wrongHeld);
        Assert.Equal(StagedCellSettlementKind.RefusedWrongOwner, wrong.SettlementKind);
        Assert.False(cell.Closed);
        Assert.False(loan1.IsReturned);
        Assert.Null(wrongHeld);

        var retired = custody.TryRetire(owner, c => c.Closed = true, out var retiredHeld);
        Assert.Equal(StagedCellSettlementKind.ConfirmedRetired, retired.SettlementKind);
        Assert.Equal(StagedCellPhase.Retired, custody.Phase);
        Assert.True(cell.Closed);
        Assert.True(loan1.IsReturned);
        Assert.Equal(1, quotaReleased);
        Assert.Null(retiredHeld);

        var duplicate = custody.TryRetire(owner, c => { }, out _);
        Assert.Equal(StagedCellSettlementKind.AlreadyRetiredNoOp, duplicate.SettlementKind);
        Assert.Equal(1, quotaReleased);

        var failingOwner = new object();
        var failingCustody = new StagedCellCustody<DummyCell>(failingOwner);
        Assert.True(failingCustody.TryMarkQuotaReserved());
        var cell2 = new DummyCell();
        Assert.True(failingCustody.TryAttachCell(cell2, isComplete: true));
        var stuckLoan = new TrackingLoan("native-handle", throwOnReturn: true);
        Assert.True(failingCustody.TryRegisterExternalLoan(stuckLoan));

        var closeFailure = new InvalidOperationException("Close failed");
        var heldOutcome = failingCustody.TryRetire(failingOwner, _ => throw closeFailure, out var continuation);
        Assert.Equal(StagedCellSettlementKind.HeldPendingOwnerResolution, heldOutcome.SettlementKind);
        Assert.Equal(StagedCellPhase.HeldUncertain, failingCustody.Phase);
        Assert.NotNull(continuation);
        Assert.Same(stuckLoan.ReturnFailure, continuation!.FirstFailure);
        Assert.Equal(1, continuation.UnreturnedLoanCount);
        Assert.False(cell2.Closed);
        Assert.Empty(heldOutcome.AdditionalFailures);
        Assert.Equal(StagedCellPhase.Active, continuation.HeldFromPhase);

        var closeFailCustody = new StagedCellCustody<DummyCell>(failingOwner);
        Assert.True(closeFailCustody.TryMarkQuotaReserved());
        Assert.True(closeFailCustody.TryAttachCell(new DummyCell(), isComplete: true));
        var closeHeldOutcome = closeFailCustody.TryRetire(failingOwner, _ => throw closeFailure, out var closeContinuation);
        Assert.Equal(StagedCellSettlementKind.HeldPendingOwnerResolution, closeHeldOutcome.SettlementKind);
        Assert.NotNull(closeContinuation);
        Assert.Same(closeFailure, closeContinuation!.FirstFailure);
        Assert.Equal(0, closeContinuation.UnreturnedLoanCount);
        Assert.Equal(StagedCellPhase.Active, closeContinuation.HeldFromPhase);
    }

    private sealed class TrackingHandle : IDisposable
    {
        public bool IsDisposed { get; private set; }
        public Exception? DisposeException { get; set; }
        public void Dispose()
        {
            IsDisposed = true;
            if (DisposeException is not null) throw DisposeException;
        }
    }

    private sealed class DummyCell
    {
        public bool Closed { get; set; }
    }

    private sealed class TrackingLoan(string kind, bool throwOnReturn) : IExternalLoanReturnToken
    {
        public string LoanKind => kind;
        public bool IsReturned { get; private set; }
        public Exception? ReturnFailure { get; private set; }

        public bool TryReturn(out Exception? failure)
        {
            if (throwOnReturn)
            {
                ReturnFailure = new InvalidOperationException($"Failed to return loan {kind}");
                failure = ReturnFailure;
                return false;
            }
            IsReturned = true;
            failure = null;
            return true;
        }
    }
}
