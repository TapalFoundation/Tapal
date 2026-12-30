// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;

namespace Tapal.App.Services;

public sealed record PickerCollectionBudgetResult(
    bool IsAdmitted,
    int AdmittedCount,
    int TruncatedCount,
    bool UsedBoundedReferenceAccounting,
    string? WarningMessage);

public sealed record ComposerRecoveryRestoreVerdict(
    bool IsApplied,
    string? RecoverySnapshotId,
    long ComposerEpoch,
    long RecoveryEpoch,
    string StatusHeadline,
    string? RefusalReason);

public sealed record ComposerAttachmentProducerBudgetVerdict(
    bool IsAdmitted,
    int NextItemCount,
    long NextAggregateBytes,
    long NextCombinedTextBytes,
    bool ExceededPerFile25MiBCap,
    string? RefusalReason);

public sealed record ImportGrantedStreamProvenanceReceipt(
    bool IsAdmitted,
    string FormatKind,
    long StreamLengthBytes,
    long SourceRunGeneration,
    bool SeparateFromTypedPathRoute,
    string? RefusalReason);

/// <summary>
/// Owns oversized picker collection bounded memory guards (<c>L2038</c>), Composer attachment aggregate
/// & combined-text budgets (<c>L2030</c>, <c>L2055</c>), RestoreComposerRecoveryAsync epoch safety (<c>L2046</c>),
/// and granted-stream import provenance + run-scoped reload/review separation (<c>L2089</c>, <c>L2095</c>, <c>L2104</c>).
/// </summary>
public sealed class TapalComposerAndImportCustodyService
{
    public const int MaxPickerItemsPerBatch = 256;
    public const int MaxComposerAttachments = 256;
    public const long MaxPerFileBytes = 25L * 1024 * 1024;
    public const long MaxAggregateAttachmentBytes = 32L * 1024 * 1024;
    public const long MaxCombinedTextCaptureBytes = 4L * 1024 * 1024;

    public PickerCollectionBudgetResult EvaluateMaterializedPickerBatch(int totalOfferedCount)
    {
        if (totalOfferedCount <= 0)
        {
            return new(false, 0, 0, true, "no_items_selected");
        }

        if (totalOfferedCount > MaxPickerItemsPerBatch)
        {
            return new(
                true,
                MaxPickerItemsPerBatch,
                totalOfferedCount - MaxPickerItemsPerBatch,
                true,
                $"Admitted first {MaxPickerItemsPerBatch} items within bounded release tracking.");
        }

        return new(true, totalOfferedCount, 0, true, null);
    }

    public ComposerAttachmentProducerBudgetVerdict AdmitComposerAttachmentCandidate(
        int currentItemCount,
        long currentAggregateBytes,
        long currentCombinedTextBytes,
        long candidateFileBytes,
        long candidateTextBytes)
    {
        if (candidateFileBytes < 0 || candidateFileBytes > MaxPerFileBytes)
        {
            return new(false, currentItemCount, currentAggregateBytes, currentCombinedTextBytes, true, "per_file_25mib_exceeded");
        }

        if (currentItemCount + 1 > MaxComposerAttachments)
        {
            return new(false, currentItemCount, currentAggregateBytes, currentCombinedTextBytes, false, "attachment_count_256_exceeded");
        }

        var nextAggregate = currentAggregateBytes + candidateFileBytes;
        if (nextAggregate > MaxAggregateAttachmentBytes)
        {
            return new(false, currentItemCount, currentAggregateBytes, currentCombinedTextBytes, false, "aggregate_32mib_exceeded");
        }

        var nextText = currentCombinedTextBytes + Math.Max(0, candidateTextBytes);
        if (nextText > MaxCombinedTextCaptureBytes)
        {
            return new(false, currentItemCount, currentAggregateBytes, currentCombinedTextBytes, false, "combined_text_4mib_exceeded");
        }

        return new(true, currentItemCount + 1, nextAggregate, nextText, false, null);
    }

    public ComposerRecoveryRestoreVerdict EvaluateRecoveryRestoreEpoch(
        string? snapshotId,
        long expectedComposerEpoch,
        long currentComposerEpoch,
        long expectedRecoveryEpoch,
        long currentRecoveryEpoch,
        bool editorResetDuringCallback)
    {
        if (string.IsNullOrWhiteSpace(snapshotId) ||
            editorResetDuringCallback ||
            expectedComposerEpoch != currentComposerEpoch ||
            expectedRecoveryEpoch != currentRecoveryEpoch)
        {
            return new(false, snapshotId, currentComposerEpoch, currentRecoveryEpoch,
                "Draft recovery paused; current draft unchanged.", "composer_or_recovery_epoch_superseded");
        }

        return new(true, snapshotId, currentComposerEpoch, currentRecoveryEpoch,
            "Draft recovery restored for active composer epoch.", null);
    }

    public ImportGrantedStreamProvenanceReceipt AdmitGrantedImportStream(
        string formatKind,
        long streamLengthBytes,
        long capturedSourceRunGeneration,
        long activeSourceRunGeneration,
        bool hasNativeGrantHandle)
    {
        if (!hasNativeGrantHandle || capturedSourceRunGeneration != activeSourceRunGeneration)
        {
            return new(false, formatKind, streamLengthBytes, activeSourceRunGeneration, true, "missing_grant_or_stale_run_generation");
        }

        var maxBytes = formatKind?.Trim().ToUpperInvariant() switch
        {
            "EML" => 64L * 1024 * 1024,
            "MBOX" => 256L * 1024 * 1024,
            "VCARD" or "CONTACTS" => 16L * 1024 * 1024,
            _ => -1L,
        };

        if (maxBytes < 0 || streamLengthBytes <= 0 || streamLengthBytes > maxBytes)
        {
            return new(false, formatKind ?? string.Empty, streamLengthBytes, capturedSourceRunGeneration, true, "unsupported_format_or_stream_budget");
        }

        return new(true, formatKind!.Trim().ToUpperInvariant(), streamLengthBytes, capturedSourceRunGeneration, true, null);
    }

    public bool CanImportReloadOverwriteHeadline(
        long reloadTriggeringImportRunGeneration,
        long currentTypedImportSourceGeneration) =>
        reloadTriggeringImportRunGeneration == currentTypedImportSourceGeneration;
}
