// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public sealed record FilesAttachmentRowAdmission(
    bool IsEffectAuthorized,
    bool MatchesPointInTimeTuple,
    bool MatchesRowIncarnation,
    string? RefusalReason);

public sealed record FilesIndexInvalidationVerdict(
    bool IsCrossPageCohortValid,
    bool OverflowDetected,
    bool RequiredFullFtsRepairIncluded,
    long CohortRevision,
    string? RefusalReason);

public sealed record FilesTicketRearmVerdict(
    bool IsAdmitted,
    bool PreservedActiveWorkingState,
    bool RevokedOldEpochOnHideOrTemplateRebuild,
    long SurfaceEpoch,
    string? RefusalReason);

public sealed record ReturnedPayloadTransferVerdict(
    bool IsConsumerTransferOwned,
    bool CanClearWriterOwnedBuffer,
    bool PostUiPreLowerBarrierReady,
    int UnjoinedNestedChildCount,
    string? RefusalReason);

/// <summary>
/// Owns Files same-tuple attachment-row incarnation verification (<c>L1212</c>), atomic Files
/// index/cohort invalidation across direct FTS repairs (<c>L1226</c>), actor-owned Files ticket
/// recovery/rearm (<c>L1231</c>), and DOC returned-payload consumer lifetime and output close barriers
/// (<c>L3483</c>).
/// </summary>
public sealed class TapalFilesIncarnationAndPayloadCustodyService
{
    public FilesAttachmentRowAdmission VerifyAttachmentRowIncarnationForEffect(
        bool tupleMatches,
        string? capturedRowIncarnationToken,
        string? currentRowIncarnationToken,
        long capturedAccountGeneration,
        long currentAccountGeneration)
    {
        if (!tupleMatches)
        {
            return new(false, false, false, "source_tuple_mismatch");
        }

        if (string.IsNullOrWhiteSpace(capturedRowIncarnationToken) ||
            string.IsNullOrWhiteSpace(currentRowIncarnationToken))
        {
            return new(false, true, false, "missing_attachment_row_incarnation_token");
        }

        if (!string.Equals(capturedRowIncarnationToken, currentRowIncarnationToken, StringComparison.Ordinal) ||
            capturedAccountGeneration != currentAccountGeneration)
        {
            return new(false, true, false, "attachment_row_replaced_after_capture");
        }

        return new(true, true, true, null);
    }

    public FilesIndexInvalidationVerdict ValidateFilesCohortAcrossPageAdvance(
        long capturedCohortRevision,
        long currentCohortRevision,
        bool includesDirectFtsTableRepairs,
        bool includesCascadeAndReplaceWriters,
        long totalMatchingRows)
    {
        if (totalMatchingRows > int.MaxValue || capturedCohortRevision < 0 || currentCohortRevision == long.MaxValue)
        {
            return new(false, true, includesDirectFtsTableRepairs, currentCohortRevision, "cohort_or_row_total_overflow");
        }

        if (!includesDirectFtsTableRepairs || !includesCascadeAndReplaceWriters)
        {
            return new(false, false, false, currentCohortRevision, "incomplete_writer_or_fts_invalidation_coverage");
        }

        if (capturedCohortRevision != currentCohortRevision)
        {
            return new(false, false, true, currentCohortRevision, "cohort_revision_changed_across_pages");
        }

        return new(true, false, true, currentCohortRevision, null);
    }

    public FilesTicketRearmVerdict EvaluateFilesTicketRearmAfterRouteOrVisibilityChange(
        long capturedEpoch,
        long currentEpoch,
        bool isViewAttached,
        bool isTemplateApplied,
        bool wasHiddenOrOverlayReplaced,
        bool explicitRefreshRearmedCurrentEpoch)
    {
        if (!isViewAttached || !isTemplateApplied)
        {
            return new(false, false, true, currentEpoch, "files_surface_detached_or_template_unapplied");
        }

        if (capturedEpoch != currentEpoch)
        {
            return new(false, false, true, currentEpoch, "stale_files_surface_epoch");
        }

        if (wasHiddenOrOverlayReplaced && !explicitRefreshRearmedCurrentEpoch)
        {
            return new(false, false, true, currentEpoch, "rearm_requires_explicit_refresh_after_reshow");
        }

        return new(true, !wasHiddenOrOverlayReplaced, wasHiddenOrOverlayReplaced, currentEpoch, null);
    }

    public ReturnedPayloadTransferVerdict EvaluateReturnedPayloadTransferAndShutdownBarrier(
        bool writerRetiringOnly,
        bool explicitConsumerOwnershipEstablished,
        bool composerAndMcpSettled,
        int unjoinedNestedChildrenIncludingSettledContextB)
    {
        var canClearWriterBuffer = explicitConsumerOwnershipEstablished ? false : !writerRetiringOnly;
        if (!composerAndMcpSettled || unjoinedNestedChildrenIncludingSettledContextB > 0)
        {
            return new(
                explicitConsumerOwnershipEstablished,
                canClearWriterBuffer,
                PostUiPreLowerBarrierReady: false,
                UnjoinedNestedChildCount: Math.Max(0, unjoinedNestedChildrenIncludingSettledContextB),
                RefusalReason: "awaiting_main_mcp_and_nested_child_settlement_before_lower_release");
        }

        return new(
            explicitConsumerOwnershipEstablished,
            canClearWriterBuffer,
            PostUiPreLowerBarrierReady: true,
            UnjoinedNestedChildCount: 0,
            RefusalReason: null);
    }
}
