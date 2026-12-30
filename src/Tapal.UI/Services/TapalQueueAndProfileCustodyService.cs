// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Tapal.App.Services;

public sealed record ContactMergeScopeRetentionResult(
    int PreservedAmbiguousCount,
    int RejectedRecreatedPrunedCount,
    bool PreservedLegacyV0V2Documents);

public sealed record QueueWriterTransitionVerdict(
    bool IsAdmitted,
    bool UsesExplicitCreationIdentity,
    bool AdmittedOnlyAsNonActionableSummary,
    string? RefusalReason);

public sealed record SqliteSidecarSafeRemovalDiagnostic(
    bool InspectedWithoutMutationOrWalCreation,
    bool HasRetainedAccountRemovalIntent,
    string Classification,
    string? SafeDetails);

public sealed record RightRailModulePreferencePolicyResult(
    bool IsAdmitted,
    RightRailModulePreferenceDocument? EffectiveDocument,
    bool DistinguishedMalformedFromUnsafeStorage,
    string? RefusalReason);

public sealed record ProfileCaptureStreamingBudgetResult(
    bool IsAdmitted,
    long TotalPlaintextBytes,
    long TotalCaptureBytes,
    int DocumentCount,
    string? RefusalReason);

/// <summary>
/// Owns contact-merge legacy scope preservation (<c>L2139</c>), queue direct-writer/creation-identity/SampleMail
/// guards (<c>L2521</c>, <c>L2542</c>, <c>L2551</c>, <c>L2556</c>), sidecar-safe SQL removal diagnostics (<c>L2591</c>, <c>L2594</c>),
/// right-rail module damaged-state hold (<c>L2919</c>), EML/PDF export custody (<c>L3227</c>, <c>L3233</c>),
/// and 160 MiB / 256 MiB / 128-doc capture streaming budgets (<c>L3625</c>).
/// </summary>
public sealed class TapalQueueAndProfileCustodyService
{
    public const long MaxProfileComposerPlaintextBytes = 160L * 1024 * 1024;
    public const long MaxProfileCaptureBytes = 256L * 1024 * 1024;
    public const int MaxProfileCaptureDocuments = 128;

    public ContactMergeScopeRetentionResult EvaluateLegacyContactMergeDecisions(
        IReadOnlyList<(string DecisionId, string AccountScope, bool IsAmbiguous, bool WasAlreadyPruned)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var ambiguous = entries.Count(e => e.IsAmbiguous && !e.WasAlreadyPruned);
        var pruned = entries.Count(e => e.WasAlreadyPruned);
        return new(ambiguous, pruned, ambiguous > 0);
    }

    public QueueWriterTransitionVerdict EvaluateQueueWriteTransition(
        bool attemptsExplicitRowidInsertOrReplace,
        bool isDirectDeleteOutsideAuthorizedArchiveOrCleanup,
        bool hasIssuerMintedAccountCreationIdentity,
        bool isForeignOrMissingLocalAccountId)
    {
        if (attemptsExplicitRowidInsertOrReplace || isDirectDeleteOutsideAuthorizedArchiveOrCleanup)
        {
            return new(false, hasIssuerMintedAccountCreationIdentity, false, "unsafe_queue_replace_or_direct_delete_blocked");
        }

        if (!hasIssuerMintedAccountCreationIdentity)
        {
            return new(false, false, false, "missing_issuer_minted_creation_identity");
        }

        if (isForeignOrMissingLocalAccountId)
        {
            return new(true, true, AdmittedOnlyAsNonActionableSummary: true, "foreign_or_missing_account_non_actionable_only");
        }

        return new(true, true, false, null);
    }

    public bool AdmitSampleMailAssociationWrite(bool fromReviewedDirectFence, bool hasPendingMaintenanceLock) =>
        fromReviewedDirectFence && !hasPendingMaintenanceLock;

    public SqliteSidecarSafeRemovalDiagnostic InspectSqlRemovalIntentSafely(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
        {
            return new(true, false, "NoDatabaseFile", "Inspected passively without creating DB, WAL, or SHM sidecars.");
        }

        var full = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(full) ?? ".";
        var name = Path.GetFileName(full);
        var markerPath = Path.Combine(dir, name + ".pending-removal-intent.json");
        var hasIntent = File.Exists(markerPath);

        return new(
            InspectedWithoutMutationOrWalCreation: true,
            HasRetainedAccountRemovalIntent: hasIntent,
            Classification: hasIntent ? "ExactPendingAccountRemovalIntent" : "NoPendingRemovalIntent",
            SafeDetails: hasIntent ? "Passive marker detected without opening SQLite WAL." : "No pending removal intent marker present.");
    }

    public bool ClassifyLegacyContactPhotoMarker(
        bool hasOperationAndAccountGenerationWitness,
        out bool preserveOriginalCacheBytes)
    {
        preserveOriginalCacheBytes = true;
        return hasOperationAndAccountGenerationWitness;
    }

    public RightRailModulePreferencePolicyResult EvaluateRightRailPreferenceState(
        RightRailModulePreferenceDocument? candidate,
        bool ioUnavailableOrUnsafe,
        bool payloadMalformed)
    {
        if (ioUnavailableOrUnsafe)
        {
            return new(false, null, true, "unsafe_or_unavailable_storage_held");
        }

        if (payloadMalformed || candidate is null)
        {
            return new(false, null, true, "malformed_preference_document_held");
        }

        var normalized = RightRailModulePreferenceService.Normalize(candidate);
        return new(true, normalized, true, null);
    }

    public bool CanExportOriginalMessageBytesNoOverwrite(
        string accountId,
        string destinationFilePath,
        bool destinationAlreadyExists) =>
        !string.IsNullOrWhiteSpace(accountId) &&
        !string.IsNullOrWhiteSpace(destinationFilePath) &&
        !destinationAlreadyExists;

    public ProfileCaptureStreamingBudgetResult EvaluateComposerCaptureStreamingBudget(
        long plaintextBytes,
        long captureBytes,
        int documentCount)
    {
        if (plaintextBytes < 0 || plaintextBytes > MaxProfileComposerPlaintextBytes ||
            captureBytes < 0 || captureBytes > MaxProfileCaptureBytes ||
            documentCount < 0 || documentCount > MaxProfileCaptureDocuments)
        {
            return new(false, plaintextBytes, captureBytes, documentCount, "profile_capture_budget_exceeded");
        }

        return new(true, plaintextBytes, captureBytes, documentCount, null);
    }
}
