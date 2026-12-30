// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Tapal.App.Services;

public enum FocusBucketPriority
{
    Flagged = 0,
    VipSender = 1,
    PriorityInbox = 2,
    Standard = 3,
}

public sealed record FocusCandidateItem(
    string AccountId,
    string MessageId,
    bool IsFlagged,
    bool IsVipSender,
    bool IsPriority,
    DateTimeOffset ReceivedAtUtc);

public sealed record InboxLocalCorrectionProposal(
    string AccountId,
    string AccountIncarnationId,
    string MessageId,
    string MessageLocalIncarnation,
    string ScopeKind,
    long ExpectedCasGeneration,
    long FirstObservedSequence,
    bool HasSeparateRulePreviewApproval);

public sealed record InboxLocalCorrectionCommitReceipt(
    bool IsCommitted,
    long NextCasGeneration,
    string ScopeApplied,
    bool DurableUndoAvailable,
    bool CreatedAutomaticSenderRule,
    string? RefusalReason);

/// <summary>
/// Owns deterministic VIP-aware Focus presentation ordering (<c>L3243</c>, <c>L3242</c>)
/// and Inbox-specific authenticated local correction CAS + Undo + FutureMail preview gating (<c>L3290</c>).
/// </summary>
public sealed class TapalFocusAndCorrectionOwnershipService
{
    public IReadOnlyList<FocusCandidateItem> OrderFocusCandidates(
        IReadOnlyList<FocusCandidateItem> items,
        string capturedAccountId,
        long capturedViewportGeneration,
        long currentViewportGeneration)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (string.IsNullOrWhiteSpace(capturedAccountId) || capturedViewportGeneration != currentViewportGeneration)
        {
            return Array.Empty<FocusCandidateItem>();
        }

        return items
            .Where(i => string.Equals(i.AccountId, capturedAccountId, StringComparison.Ordinal))
            .OrderBy(i => ClassifyFocusBucket(i))
            .ThenByDescending(i => i.ReceivedAtUtc)
            .ThenBy(i => i.MessageId, StringComparer.Ordinal)
            .ToArray();
    }

    public static FocusBucketPriority ClassifyFocusBucket(FocusCandidateItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.IsFlagged)
        {
            return FocusBucketPriority.Flagged;
        }

        if (item.IsVipSender)
        {
            return FocusBucketPriority.VipSender;
        }

        if (item.IsPriority)
        {
            return FocusBucketPriority.PriorityInbox;
        }

        return FocusBucketPriority.Standard;
    }

    public InboxLocalCorrectionCommitReceipt EvaluateAndCommitLocalCorrection(
        InboxLocalCorrectionProposal proposal,
        long currentCasGeneration)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (proposal.ExpectedCasGeneration != currentCasGeneration)
        {
            return new(false, currentCasGeneration, proposal.ScopeKind, false, false, "cas_generation_conflict");
        }

        if (string.IsNullOrWhiteSpace(proposal.AccountId) ||
            string.IsNullOrWhiteSpace(proposal.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(proposal.MessageId) ||
            string.IsNullOrWhiteSpace(proposal.MessageLocalIncarnation) ||
            proposal.FirstObservedSequence <= 0)
        {
            return new(false, currentCasGeneration, proposal.ScopeKind, false, false, "missing_account_or_observation_witness");
        }

        if (string.Equals(proposal.ScopeKind, "FutureMail", StringComparison.Ordinal) &&
            !proposal.HasSeparateRulePreviewApproval)
        {
            return new(false, currentCasGeneration, proposal.ScopeKind, false, false, "future_mail_requires_explicit_rule_preview_approval");
        }

        return new(
            IsCommitted: true,
            NextCasGeneration: currentCasGeneration + 1,
            ScopeApplied: proposal.ScopeKind,
            DurableUndoAvailable: true,
            CreatedAutomaticSenderRule: string.Equals(proposal.ScopeKind, "FutureMail", StringComparison.Ordinal),
            RefusalReason: null);
    }
}
