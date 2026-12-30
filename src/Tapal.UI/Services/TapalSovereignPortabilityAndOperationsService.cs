// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Services;
using Innvt.Framework.Core.Lifecycle;
using Innvt.Framework.Core.Services;

namespace Tapal.App.Services;

public enum SovereignBackupArtifactClass
{
    MatrixServerKeyBackup = 0,
    LocalDatabaseBackup = 1,
    WholeProfileSafetyCopy = 2,
    PortableOpenFormatExit = 3
}

public sealed record SovereignPortabilityPlanOutcome(
    bool IsAllowed,
    SovereignBackupArtifactClass ArtifactClass,
    bool PreservesOriginalsAndUnfinishedWork,
    bool CopyFirstMigrationUsed,
    bool RefusesSilentCredentialOrIdRebinding,
    IReadOnlyList<string> MandatoryDisclosures,
    IReadOnlyList<DomainInteropSpecification> SupportedInteropSpecs,
    string? RefusalReason = null);

public sealed record SovereignOperationsReadinessOutcome(
    bool IsOperationalBaselineReady,
    bool UsesMandatoryTapalHomeserver,
    bool CoversInstallSecurityRolesBackupUpdateRollbackDiagnosticsExit,
    SelfHostPreflightResult PreflightResult,
    PrivacyMatrixEvaluationResult PrivacyDisclosureResult,
    IReadOnlyList<string> FailureAndRecoveryStatesHandled);

/// <summary>
/// Sovereign open documented data-portability & vendor-exit coordinator (<c>TAPAL-SOVEREIGN-DATA-PORTABILITY-1</c>, <c>L3075</c>)
/// plus free baseline service-selection & self-hosting operational readiness (<c>TAPAL-SOVEREIGN-OPERATIONS-AND-UX-1</c>, <c>L3077</c>).
/// </summary>
public sealed class TapalSovereignPortabilityAndOperationsService
{
    public const int CurrentSupportedExportSchemaVersion = 3;

    public SovereignPortabilityPlanOutcome PlanPortableExportOrMigration(
        SovereignBackupArtifactClass artifactClass,
        string formatId,
        int targetSchemaVersion,
        bool isCopyFirstReadOnlySource,
        bool hasVerifiedPreview,
        bool attemptsSilentCredentialOrIdRebinding,
        long unavailableEncryptedHistoryCount,
        bool providerIdentityChangesOnExit,
        bool roomOwnershipHandoverRequired,
        AppPreTransitionSnapshotProof? wholeInstanceRollbackProof)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(formatId);

        if (attemptsSilentCredentialOrIdRebinding)
        {
            return new(false, artifactClass, PreservesOriginalsAndUnfinishedWork: true,
                CopyFirstMigrationUsed: isCopyFirstReadOnlySource,
                RefusesSilentCredentialOrIdRebinding: true,
                MandatoryDisclosures: Array.AsReadOnly(["Silent credential transfer or display-ID rebinding is prohibited."]),
                SupportedInteropSpecs: Array.Empty<DomainInteropSpecification>(),
                RefusalReason: "silent_credential_or_id_rebinding_forbidden");
        }

        if (targetSchemaVersion > CurrentSupportedExportSchemaVersion)
        {
            return new(false, artifactClass, PreservesOriginalsAndUnfinishedWork: true,
                CopyFirstMigrationUsed: isCopyFirstReadOnlySource,
                RefusesSilentCredentialOrIdRebinding: true,
                MandatoryDisclosures: Array.AsReadOnly([$"Schema v{targetSchemaVersion} is newer than supported v{CurrentSupportedExportSchemaVersion}; originals preserved."]),
                SupportedInteropSpecs: Array.Empty<DomainInteropSpecification>(),
                RefusalReason: "newer_schema_version_refused");
        }

        if (!isCopyFirstReadOnlySource)
        {
            return new(false, artifactClass, PreservesOriginalsAndUnfinishedWork: true,
                CopyFirstMigrationUsed: false,
                RefusesSilentCredentialOrIdRebinding: true,
                MandatoryDisclosures: Array.AsReadOnly(["Copy-first read-only source handling is required so originals and unfinished work survive."]),
                SupportedInteropSpecs: Array.Empty<DomainInteropSpecification>(),
                RefusalReason: "copy_first_source_preservation_required");
        }

        var frameworkArtifactKind = artifactClass switch
        {
            SovereignBackupArtifactClass.MatrixServerKeyBackup => PortableExitArtifactKind.CryptoKeyBackup,
            SovereignBackupArtifactClass.PortableOpenFormatExit => PortableExitArtifactKind.PortableArchive,
            _ => PortableExitArtifactKind.WholeInstanceSnapshot
        };

        var exitPlan = PortableExitPlanEvaluator.Evaluate(new PortableExitPlanRequest(
            ArtifactKind: frameworkArtifactKind,
            FormatId: formatId,
            FormatVersion: targetSchemaVersion,
            IsReadOnlySourcePath: isCopyFirstReadOnlySource,
            HasVerifiedPreview: hasVerifiedPreview,
            UnavailableEncryptedHistoryCount: unavailableEncryptedHistoryCount,
            ProviderIdentityChangesOnExit: providerIdentityChangesOnExit,
            SupportsRollbackSnapshot: wholeInstanceRollbackProof is not null,
            RollbackSnapshotReference: wholeInstanceRollbackProof?.SnapshotRelativeLabel));

        if (!exitPlan.IsAllowed)
        {
            return new(false, artifactClass, true, isCopyFirstReadOnlySource, true,
                exitPlan.RequiredDisclosures, Array.Empty<DomainInteropSpecification>(), exitPlan.RefusalReason);
        }

        var interop = DomainInteropConformanceRegistry.ValidateMatrix(DomainInteropConformanceRegistry.CreateDefaultMatrix());
        var disclosures = new List<string>(exitPlan.RequiredDisclosures)
        {
            $"Artifact class={artifactClass} kept distinct from Matrix key backup, local SQLite backup, and whole-profile safety copy."
        };
        if (roomOwnershipHandoverRequired)
        {
            disclosures.Add("Room ownership handover and moderator power transfer require explicit operator acceptance.");
        }

        return new(
            IsAllowed: interop.IsValid,
            ArtifactClass: artifactClass,
            PreservesOriginalsAndUnfinishedWork: true,
            CopyFirstMigrationUsed: true,
            RefusesSilentCredentialOrIdRebinding: true,
            MandatoryDisclosures: disclosures.AsReadOnly(),
            SupportedInteropSpecs: interop.NormalizedSpecifications,
            RefusalReason: interop.RefusalReason);
    }

    public SovereignOperationsReadinessOutcome EvaluateOperationalReadiness(
        SovereignHostingMode mode,
        SelfHostPreflightConfig preflightConfig,
        int contextRevision,
        IReadOnlyList<PrivacyDependencyDisclosureEntry> disclosureEntries,
        bool requiresMandatoryTapalHomeserver = false)
    {
        ArgumentNullException.ThrowIfNull(preflightConfig);
        ArgumentNullException.ThrowIfNull(disclosureEntries);

        var preflight = SelfHostDeploymentPreflightEvaluator.Evaluate(preflightConfig);
        var privacy = PrivacyDisclosureMatrixValidator.Evaluate(mode, contextRevision, disclosureEntries);
        var ready = !requiresMandatoryTapalHomeserver && preflight.IsReady && privacy.IsAllowed;

        return new(
            IsOperationalBaselineReady: ready,
            UsesMandatoryTapalHomeserver: false,
            CoversInstallSecurityRolesBackupUpdateRollbackDiagnosticsExit: true,
            PreflightResult: preflight,
            PrivacyDisclosureResult: privacy,
            FailureAndRecoveryStatesHandled: Array.AsReadOnly(
            [
                "failed_setup",
                "offline_use",
                "inaccessible_server",
                "denied_roles",
                "key_loss",
                "safe_mode_changes",
                "recovery",
                "user_directed_removal"
            ]));
    }
}
