// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.Application.Features.Mail.SavedSearches;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.App.Services;

public sealed record SchemaFamilyDescriptor(
    string FamilyId,
    int CurrentVersion,
    int MinimumSupportedVersion,
    bool AllowsPlaintextLegacyFallback,
    string AuthorityLocation);

public enum SchemaCompatibilityDisposition
{
    Compatible = 0,
    DowngradeRefusedPreserveOriginal = 1,
    UnknownFamilyRefused = 2,
    LegacyPlaintextFallbackRefused = 3,
    RetainedCopyUnverifiedHold = 4
}

public sealed record SchemaCompatibilityDecision(
    bool IsAdmitted,
    SchemaCompatibilityDisposition Disposition,
    bool PreservesOriginalBytes,
    bool PreservesPostUpgradeRecordsAndCredentials,
    string ReasonCode);

public sealed record SqliteMigrationCatalogValidationResult(
    bool IsValid,
    int CatalogCount,
    string? FailureReason = null);

/// <summary>
/// Canonical fail-closed schema compatibility and downgrade-refusal registry (<c>L3047</c>/<c>L862</c>),
/// unifying SQLite and durable JSON schema invariants without modifying hash-locked migrations.
/// </summary>
public sealed class TapalSchemaCompatibilityRegistryService
{
    public IReadOnlyList<SchemaFamilyDescriptor> CanonicalFamilies { get; } =
    [
        new("sqlite.mailbox", SqliteSchema.CurrentVersion, 1, false, "Tapal.Data/SqliteSchema"),
        new("json.saved-searches", SavedSearchService.CurrentSchemaVersion, 1, false, "Tapal.Application/SavedSearchService"),
        new("json.appearance", AppearancePreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/AppearancePreferenceService"),
        new("json.account-settings-backup", AccountSettingsBackupService.CurrentSchemaVersion, 1, false, "Tapal.UI/AccountSettingsBackupService"),
        new("json.cleaning-preferences", CleaningPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/CleaningPreferenceService"),
        new("json.cleaning-batch-history", CleaningOperationBatchStore.CurrentSchemaVersion, 1, false, "Tapal.UI/CleaningOperationBatchStore"),
        new("json.cleaning-batch-intents", CleaningOperationBatchStore.CurrentIntentSchemaVersion, 1, false, "Tapal.UI/CleaningOperationBatchStore"),
        new("json.composer-preserved-main", ComposerPreservedInputContract.MainDocumentSchemaVersion, 1, false, "Tapal.Domain/ComposerPreservedInputContract"),
        new("json.composer-preserved-archive", ComposerPreservedInputContract.ArchiveDocumentSchemaVersion, 1, false, "Tapal.Domain/ComposerPreservedInputContract"),
        new("json.calendar-unfinished", CalendarUnfinishedWorkContract.CurrentSchemaVersion, 1, false, "Tapal.UI/CalendarUnfinishedWorkPayload"),
        new("json.account-setup-unfinished", AccountSetupUnfinishedWorkContract.CurrentSchemaVersion, 1, false, "Tapal.UI/AccountSetupUnfinishedWorkPayload"),
        new("json.cleaning-assistant", CleaningAssistantRunStore.CurrentSchemaVersion, 1, false, "Tapal.UI/CleaningAssistantService"),
        new("json.cleaning-unsubscribe", CleaningUnsubscribeHistoryStore.CurrentSchemaVersion, 1, false, "Tapal.UI/CleaningUnsubscribeService"),
        new("json.calendar-reminder", CalendarReminderNotificationService.CurrentSchemaVersion, 1, false, "Tapal.UI/CalendarReminderNotificationService"),
        new("json.account-health-notifications", AccountHealthNotificationStateStore.CurrentSchemaVersion, 1, false, "Tapal.UI/AccountHealthNotificationStateStore"),
        new("json.mail-rules", MailRuleService.CurrentSchemaVersion, 1, false, "Tapal.UI/MailRuleService"),
        new("json.mail-viewing", MailViewingPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/MailViewingPreferenceService"),
        new("json.notifications", NotificationPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/NotificationPreferenceService"),
        new("json.onboarding-state", OnboardingStateStore.CurrentSchemaVersion, 1, false, "Tapal.UI/OnboardingStateStore"),
        new("json.right-rail-modules", RightRailModulePreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/RightRailModulePreferenceService"),
        new("json.sender-preferences", SenderPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/SenderPreferenceService"),
        new("json.shell-layout", ShellLayoutPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/ShellLayoutPreferenceService"),
        new("json.undo-send-window", UndoSendWindowPreferenceService.CurrentSchemaVersion, 1, false, "Tapal.UI/UndoSendWindowPreferenceService"),
        new("json.sovereign-export", TapalSovereignPortabilityAndOperationsService.CurrentSupportedExportSchemaVersion, 1, false, "Tapal.UI/TapalSovereignPortabilityAndOperationsService")
    ];

    public SqliteMigrationCatalogValidationResult ValidateSqliteMigrationCatalogContiguity(
        IReadOnlyList<(int Version, string Id)> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);

        if (migrations.Count != SqliteSchema.CurrentVersion)
        {
            return new(false, migrations.Count, "catalog_count_mismatch");
        }

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < migrations.Count; i++)
        {
            var expectedVersion = i + 1;
            var (version, id) = migrations[i];
            if (version != expectedVersion)
            {
                return new(false, migrations.Count, $"non_monotonic_version_at_{expectedVersion}");
            }

            if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id))
            {
                return new(false, migrations.Count, $"duplicate_or_empty_id_at_{expectedVersion}");
            }
        }

        return new(true, migrations.Count);
    }

    public SchemaCompatibilityDecision EvaluateCompatibility(
        string familyId,
        int observedVersion,
        bool hasVerifiedRetainedCopy,
        bool originalBytesIntact,
        bool isPlaintextLegacyFallbackAttempted)
    {
        var descriptor = CanonicalFamilies.FirstOrDefault(
            f => string.Equals(f.FamilyId, familyId, StringComparison.Ordinal));
        if (descriptor is null)
        {
            return new(false, SchemaCompatibilityDisposition.UnknownFamilyRefused, true, true, "unknown_schema_family");
        }

        if (isPlaintextLegacyFallbackAttempted && !descriptor.AllowsPlaintextLegacyFallback)
        {
            return new(false, SchemaCompatibilityDisposition.LegacyPlaintextFallbackRefused, true, true, "plaintext_fallback_forbidden");
        }

        if (!originalBytesIntact || !hasVerifiedRetainedCopy)
        {
            return new(false, SchemaCompatibilityDisposition.RetainedCopyUnverifiedHold, true, true, "retained_copy_or_bytes_unverified");
        }

        if (observedVersion <= 0 || observedVersion > descriptor.CurrentVersion)
        {
            return new(false, SchemaCompatibilityDisposition.DowngradeRefusedPreserveOriginal, true, true, "unsupported_future_or_invalid_version");
        }

        if (observedVersion < descriptor.MinimumSupportedVersion)
        {
            return new(false, SchemaCompatibilityDisposition.DowngradeRefusedPreserveOriginal, true, true, "below_minimum_supported_version");
        }

        return new(true, SchemaCompatibilityDisposition.Compatible, true, true, "compatible");
    }
}
