// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Tapal.App.Services;

public sealed record LabelSaveTargetResolution(
    bool IsAdmitted,
    string AccountId,
    string AccountIncarnationId,
    string? StableLabelId,
    bool UsedFirstRowFallback,
    string? RefusalReason);

public sealed record MoveStageCRowReceipt(
    string MessageId,
    string ExpectedRowIncarnation,
    string AccountWriterId,
    bool CommittedEffect,
    bool ProvenNoEffect,
    bool UncertainEffect,
    bool PostCommitUiFaulted,
    string? FailureCode);

public sealed record StampAwareMoveUndoOutcome(
    bool ShouldRearmUndoStack,
    bool HasUncertainWorkNeedingReview,
    string StatusHeadline,
    string? RefusalReason);

public sealed record BlockedSenderCleanupRefreshOutcome(
    int AcknowledgedMoveCount,
    int ImapHoldCount,
    bool RefreshConfirmed,
    bool IsViewUnconfirmed,
    bool ShouldReplayMoves,
    string Headline);

/// <summary>
/// Owns account+ID label Save target binding (<c>L1248</c>, <c>L1236</c>), Stage C/E move row receipts &
/// stamp-aware Undo companions (<c>L1269</c>, <c>L1276</c>, <c>L1274</c>), and blocked-sender refresh truth (<c>L1279</c>).
/// </summary>
public sealed class TapalLabelSaveAndMoveOwnershipService
{
    public LabelSaveTargetResolution ResolveLabelTargetAcrossItemsRebuild(
        string selectedAccountId,
        string selectedAccountIncarnationId,
        string targetStableLabelId,
        IReadOnlyList<(string AccountId, string AccountIncarnationId, string StableLabelId)> rebuiltRows)
    {
        ArgumentNullException.ThrowIfNull(rebuiltRows);
        if (string.IsNullOrWhiteSpace(selectedAccountId) ||
            string.IsNullOrWhiteSpace(selectedAccountIncarnationId) ||
            string.IsNullOrWhiteSpace(targetStableLabelId))
        {
            return new(false, selectedAccountId, selectedAccountIncarnationId, null, false, "missing_label_target_identity");
        }

        // Strict composite match (AccountId, AccountIncarnationId, StableLabelId) — NEVER fall back to first row!
        var matched = rebuiltRows.FirstOrDefault(r =>
            string.Equals(r.AccountId, selectedAccountId, StringComparison.Ordinal) &&
            string.Equals(r.AccountIncarnationId, selectedAccountIncarnationId, StringComparison.Ordinal) &&
            string.Equals(r.StableLabelId, targetStableLabelId, StringComparison.Ordinal));

        if (string.IsNullOrEmpty(matched.StableLabelId))
        {
            return new(false, selectedAccountId, selectedAccountIncarnationId, null, false, "target_label_absent_or_foreign_account");
        }

        return new(true, selectedAccountId, selectedAccountIncarnationId, matched.StableLabelId, false, null);
    }

    public MoveStageCRowReceipt RecordStageCRowOutcome(
        string messageId,
        string expectedRowIncarnation,
        string accountWriterId,
        bool effectCommitted,
        bool provenNoEffect,
        bool postCommitUiFaulted)
    {
        var uncertain = !effectCommitted && !provenNoEffect;
        return new(
            MessageId: messageId,
            ExpectedRowIncarnation: expectedRowIncarnation,
            AccountWriterId: accountWriterId,
            CommittedEffect: effectCommitted,
            ProvenNoEffect: provenNoEffect,
            UncertainEffect: uncertain,
            PostCommitUiFaulted: postCommitUiFaulted,
            FailureCode: postCommitUiFaulted ? "post_commit_ui_fault_isolated" : null);
    }

    public StampAwareMoveUndoOutcome EvaluateStampAwareUndo(
        MoveStageCRowReceipt receipt,
        string currentAccountWriterId,
        string currentRowIncarnation)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!string.Equals(receipt.AccountWriterId, currentAccountWriterId, StringComparison.Ordinal) ||
            !string.Equals(receipt.ExpectedRowIncarnation, currentRowIncarnation, StringComparison.Ordinal))
        {
            return new(false, true, "Move Undo held: row or writer stamp changed", "stamp_mismatch");
        }

        if (receipt.ProvenNoEffect)
        {
            return new(true, false, "Move Undo rearmed after proven no-effect", null);
        }

        if (receipt.CommittedEffect)
        {
            return new(false, false, receipt.PostCommitUiFaulted
                ? "Move committed; refresh needs review"
                : "Move committed", null);
        }

        return new(false, true, "Move outcome uncertain; retained for review", "uncertain_effect");
    }

    public BlockedSenderCleanupRefreshOutcome ClassifyBlockedSenderRefreshOutcome(
        int acknowledgedMoveCount,
        int imapHoldCount,
        bool refreshResult,
        bool refreshFaulted)
    {
        var confirmed = refreshResult && !refreshFaulted;
        var headline = confirmed
            ? $"Blocked-sender cleanup settled ({acknowledgedMoveCount} moved, {imapHoldCount} IMAP holds)."
            : $"Moved {acknowledgedMoveCount} ({imapHoldCount} holds); mailbox refresh unconfirmed.";

        return new(
            AcknowledgedMoveCount: acknowledgedMoveCount,
            ImapHoldCount: imapHoldCount,
            RefreshConfirmed: confirmed,
            IsViewUnconfirmed: !confirmed,
            ShouldReplayMoves: false,
            Headline: headline);
    }
}
