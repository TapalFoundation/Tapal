// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.App.Services;

public enum HelperStorageBackendPlatform
{
    FileDevelopment = 1,
    WindowsCredentialManager = 2,
    MacOsKeychain = 3,
    IosKeychain = 4,
    LinuxSecretService = 5
}

public enum PresentationGateMode
{
    Dormant = 1,
    ActiveLeaseEnforced = 2
}

public sealed record OperationPresentationScopeState(
    string OperationId,
    string SourceFamily,
    long PresentationEpoch,
    bool CallbackRechecked,
    bool IsEmlTypedRun,
    string StatusText);

public sealed record Stage3AccessibilityTeardownVerdict(
    bool ActorValidatedBeforeVmRead,
    bool ReminderAndDraftTokensNeutralizedOnRefusal,
    bool HandlersDetachedBeforeDisposedFlag,
    bool LegacyWarningOwnershipEnforced,
    string StatusCode);

public sealed record HelperSecretBackendMaterializationVerdict(
    bool Admitted,
    HelperStorageBackendPlatform Platform,
    int MaterializedBytes,
    int MaxAllowedBytes,
    bool NativeTransactionSupported,
    bool TruthfulFallbackDeclared,
    bool ManualAccessibilityDiscoveryReady,
    string StatusCode);

public sealed record McpInviteAndHelperRollbackSanitationResult(
    bool Admitted,
    bool OwnerBoundMimeSourceVerified,
    bool SensitiveTokensClearedFromPreviewAndRollback,
    string StatusCode);

public sealed record NotificationSoundCustomizationPolicyResult(
    bool Admitted,
    string SelectedSoundId,
    bool SupportsFreeLocalSelection,
    bool MacOsCustomImportIsolated,
    bool AndroidRestoreOverrideSafe,
    string StatusCode);

public sealed record JournalEntityLinkRecord(
    string JournalEntryId,
    string TargetKind,
    string TargetOriginalId,
    string AccountId,
    bool PreservesLocalOnlyPrivacy);

public sealed record OrderedRightRailAccessibilityDescriptor(
    int Ordinal,
    string ModuleKey,
    string AccessibleLabel,
    bool IsVisible,
    bool DefaultCollapsed,
    bool UseCompactLabels);

public sealed record ComposerSameIdConflictResolution(
    string DraftId,
    bool PreservedRecoveryABytes,
    bool PreservedRawDraftBBytes,
    bool ClosedEditorNativePublicationReady,
    string ResolutionStrategy);

/// <summary>
/// Pure-software UI &amp; platform service covering operation-scoped presentation ownership, Stage 3
/// native accessibility teardown, Stage B gate migration, helper storage backend materialization caps,
/// MCP invite/rollback sanitation, notification sound customization, Global Journal typed links,
/// right-rail ordered accessibility descriptors, and same-ID A/B composer recovery (Module H).
/// </summary>
public sealed class TapalPresentationAndHelperCustodyService
{
    public const int DefaultHelperSecretMaxBytes = 16 * 1024;
    private readonly object _journalGate = new();
    private readonly List<JournalEntityLinkRecord> _journalLinks = new();

    public OperationPresentationScopeState BindOperationPresentationScope(
        string operationId,
        string sourceFamily,
        long initialEpoch,
        long observedEpochAfterCallback,
        bool isEmlTypedImport,
        string? typedStatus)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFamily);

        var current = initialEpoch > 0 && initialEpoch == observedEpochAfterCallback;
        return new OperationPresentationScopeState(
            OperationId: operationId.Trim(),
            SourceFamily: sourceFamily.Trim(),
            PresentationEpoch: observedEpochAfterCallback,
            CallbackRechecked: current,
            IsEmlTypedRun: isEmlTypedImport,
            StatusText: current && !string.IsNullOrWhiteSpace(typedStatus)
                ? typedStatus.Trim()
                : "Held stale presentation callback");
    }

    public Stage3AccessibilityTeardownVerdict EvaluateStage3AccessibilityAndTeardown(
        bool actorValidatedBeforeRead,
        bool refusalNeutralizedTokens,
        bool subscribedHandlersDetachedBeforeDisposalFlag,
        bool historicalCtsDetachedBeforeCallbacks,
        PresentationGateMode stageBMode,
        bool legacyR11WarningOwnerIntact)
    {
        var ok = actorValidatedBeforeRead &&
                 refusalNeutralizedTokens &&
                 subscribedHandlersDetachedBeforeDisposalFlag &&
                 historicalCtsDetachedBeforeCallbacks &&
                 legacyR11WarningOwnerIntact;

        var code = ok
            ? (stageBMode == PresentationGateMode.ActiveLeaseEnforced
                ? "stage3_stageB_active_lease_verified"
                : "stage3_stageB_dormant_safe_verified")
            : "accessibility_or_teardown_custody_violation";

        return new Stage3AccessibilityTeardownVerdict(
            ActorValidatedBeforeVmRead: actorValidatedBeforeRead,
            ReminderAndDraftTokensNeutralizedOnRefusal: refusalNeutralizedTokens,
            HandlersDetachedBeforeDisposedFlag: subscribedHandlersDetachedBeforeDisposalFlag,
            LegacyWarningOwnershipEnforced: legacyR11WarningOwnerIntact,
            StatusCode: code);
    }

    public HelperSecretBackendMaterializationVerdict EvaluateHelperBackendMaterialization(
        HelperStorageBackendPlatform platform,
        int candidatePayloadBytes,
        bool supportsTransaction,
        bool manualEntryDiscoveryReady)
    {
        var cap = platform switch
        {
            HelperStorageBackendPlatform.WindowsCredentialManager => 2560,
            HelperStorageBackendPlatform.MacOsKeychain => DefaultHelperSecretMaxBytes,
            HelperStorageBackendPlatform.IosKeychain => DefaultHelperSecretMaxBytes,
            HelperStorageBackendPlatform.LinuxSecretService => 8192,
            _ => DefaultHelperSecretMaxBytes
        };

        if (candidatePayloadBytes < 0 || candidatePayloadBytes > cap)
        {
            return new(false, platform, candidatePayloadBytes, cap, supportsTransaction, true, manualEntryDiscoveryReady,
                "helper_secret_materialization_exceeds_backend_cap");
        }

        return new(
            Admitted: true,
            Platform: platform,
            MaterializedBytes: candidatePayloadBytes,
            MaxAllowedBytes: cap,
            NativeTransactionSupported: supportsTransaction,
            TruthfulFallbackDeclared: true,
            ManualAccessibilityDiscoveryReady: manualEntryDiscoveryReady,
            StatusCode: supportsTransaction
                ? "helper_backend_transactional_admitted"
                : "helper_backend_truthful_non_transactional_fallback");
    }

    public McpInviteAndHelperRollbackSanitationResult EvaluateMcpInviteAndHelperRollbackSanitation(
        bool hasOwnerBoundCompleteMimeSource,
        bool selectedAttendeeMatchesAccount,
        byte[]? transientPreviewBuffer,
        bool clearSecretsNow = true)
    {
        if (!hasOwnerBoundCompleteMimeSource || !selectedAttendeeMatchesAccount)
            return new(false, false, false, "mcp_invite_missing_owner_mime_or_attendee_binding");

        var cleared = true;
        if (transientPreviewBuffer is not null)
        {
            if (clearSecretsNow)
                CryptographicOperations.ZeroMemory(transientPreviewBuffer);
            else
                cleared = false;
        }

        return new(cleared, true, cleared, cleared ? "mcp_invite_and_helper_rollback_sanitized" : "transient_secret_bytes_retained");
    }

    public NotificationSoundCustomizationPolicyResult EvaluateNotificationSoundCustomization(
        string soundId,
        bool isCustomImportedOnMacOs,
        bool macOsImportSandboxedCopyVerified,
        bool isAndroidRestoreOverride,
        bool androidOverrideRecoveredSafely = true)
    {
        if (string.IsNullOrWhiteSpace(soundId))
            return new(false, string.Empty, true, false, false, "missing_sound_identifier");

        if (isCustomImportedOnMacOs && !macOsImportSandboxedCopyVerified)
            return new(false, soundId.Trim(), true, false, false, "macos_custom_sound_lacks_exclusive_custody");

        if (isAndroidRestoreOverride && !androidOverrideRecoveredSafely)
            return new(false, soundId.Trim(), true, !isCustomImportedOnMacOs || macOsImportSandboxedCopyVerified, false, "android_restore_override_unrecovered");

        return new(
            Admitted: true,
            SelectedSoundId: soundId.Trim(),
            SupportsFreeLocalSelection: true,
            MacOsCustomImportIsolated: !isCustomImportedOnMacOs || macOsImportSandboxedCopyVerified,
            AndroidRestoreOverrideSafe: androidOverrideRecoveredSafely,
            StatusCode: "notification_sound_policy_admitted");
    }

    public JournalEntityLinkRecord LinkJournalEntryToTypedSource(
        string journalEntryId,
        string targetKind,
        string targetOriginalId,
        string accountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalEntryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetOriginalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var normalizedKind = targetKind.Trim();
        if (normalizedKind is not ("Mail" or "Date" or "Task" or "Note" or "Chat"))
            throw new ArgumentException("Unsupported journal link target kind.", nameof(targetKind));

        var entry = new JournalEntityLinkRecord(
            JournalEntryId: journalEntryId.Trim(),
            TargetKind: normalizedKind,
            TargetOriginalId: targetOriginalId.Trim(),
            AccountId: accountId.Trim(),
            PreservesLocalOnlyPrivacy: true);

        lock (_journalGate)
        {
            _journalLinks.Add(entry);
        }

        return entry;
    }

    public IReadOnlyList<OrderedRightRailAccessibilityDescriptor> OrderRightRailModulesAndResettablePrefs(
        IEnumerable<OrderedRightRailAccessibilityDescriptor> candidates,
        bool resetToDefaults = false)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var list = candidates.Where(static c => c is not null).ToList();
        if (resetToDefaults)
        {
            return list
                .Select((item, idx) => item with
                {
                    Ordinal = idx,
                    IsVisible = true,
                    DefaultCollapsed = false,
                    UseCompactLabels = false
                })
                .ToArray();
        }

        return list
            .OrderBy(static c => c.Ordinal)
            .Select(static (item, idx) => item with { Ordinal = idx })
            .ToArray();
    }

    public ComposerSameIdConflictResolution ResolveSameIdRecoveryNonDestructively(
        string draftId,
        ReadOnlySpan<byte> recoveryABytes,
        ReadOnlySpan<byte> rawDraftBBytes,
        bool closedEditorNativePublicationCapable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(draftId);
        if (recoveryABytes.IsEmpty && rawDraftBBytes.IsEmpty)
            throw new ArgumentException("At least one composer recovery buffer must be non-empty.");

        var digestA = Convert.ToHexString(SHA256.HashData(recoveryABytes)).ToLowerInvariant();
        var digestB = Convert.ToHexString(SHA256.HashData(rawDraftBBytes)).ToLowerInvariant();
        var sameContent = string.Equals(digestA, digestB, StringComparison.Ordinal);

        return new ComposerSameIdConflictResolution(
            DraftId: draftId.Trim(),
            PreservedRecoveryABytes: !recoveryABytes.IsEmpty,
            PreservedRawDraftBBytes: !rawDraftBBytes.IsEmpty,
            ClosedEditorNativePublicationReady: closedEditorNativePublicationCapable,
            ResolutionStrategy: sameContent
                ? "coincident_A_and_B_merged_cleanly"
                : "preserve_both_A_and_B_for_non_destructive_user_choice");
    }
}
