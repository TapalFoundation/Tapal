// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;
using System.Collections.Generic;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record SmartAddressReadAdmission(
    bool IsAdmitted,
    bool ObserveLateFaultBeforeCancel,
    int ActiveInflightReads,
    string? RefusalReason);

public sealed record StopRosterInvariantsVerdict(
    bool CanOfferJournalStop,
    string? CommonAccountIncarnationId,
    int ValidatedTicketCount,
    string? RefusalReason);

public sealed record StopProducerPublicationSequence(
    bool EffectCompletedAndJoined,
    bool EffectAdmissionClosed,
    bool HistoricalReceiptPresented,
    bool PresentationClosed,
    bool OverallCompletionSignaled,
    bool AvoidedActorSelfDrain,
    string? RefusalReason);

public sealed record StopRetentionAdmissionVerdict(
    bool IsAdmitted,
    bool AmbiguousCommitHeldUnconfirmed,
    int RetiredCompleteRosters,
    long RemainingPerIncarnationCount,
    long RemainingGlobalCount,
    string? RefusalReason);

public sealed record StopUnclaimedSlotClosureReceipt(
    bool CanAllowNormalExpiry,
    string OperationId,
    int UnclaimedSlotCount,
    bool HasDurableProducerNoEffectReceipt,
    bool DisposalJoined,
    string? RefusalReason);

/// <summary>
/// Owns A2 / Smart V4 bounded 8-read lifetime admission (<c>L1044</c>), D2e2 1–512-ticket canonical
/// common-incarnation Stop roster verification (<c>L1114</c>), D3c effect/presentation split (<c>L1119</c>),
/// D4b 90-day UTC retention and issuer-chronology admission (<c>L1127</c>), and D4e unclaimed-slot
/// no-effect closure receipts (<c>L1137</c>).
/// </summary>
public sealed partial class TapalLifetimeAndStopRosterCustodyService
{
    public const int MaxSmartAddressInflightReads = 8;
    public const int MaxStopRosterTickets = 512;
    public const int RetentionWindowDays = 90;

    public SmartAddressReadAdmission AdmitBoundedSmartAddressRead(
        int currentInflightReads,
        bool isDisposing,
        bool hasOwnedCloseToken)
    {
        if (isDisposing || !hasOwnedCloseToken)
        {
            return new(false, true, currentInflightReads, "disposing_or_missing_owned_close_token");
        }

        if (currentInflightReads < 0 || currentInflightReads >= MaxSmartAddressInflightReads)
        {
            return new(false, true, currentInflightReads, "smart_address_inflight_cap_eight_reached");
        }

        return new(true, true, currentInflightReads + 1, null);
    }

    public StopRosterInvariantsVerdict ValidateStopRosterCommonIncarnation(
        string selectedFlightAccountId,
        IReadOnlyList<(string TicketId, string AccountId, string? AccountIncarnationId)> roster)
    {
        ArgumentNullException.ThrowIfNull(roster);
        if (string.IsNullOrWhiteSpace(selectedFlightAccountId))
        {
            return new(false, null, 0, "missing_selected_account_flight");
        }

        if (roster.Count == 0 || roster.Count > MaxStopRosterTickets)
        {
            return new(false, null, roster.Count, "roster_count_outside_1_to_512");
        }

        var seenTickets = new HashSet<string>(StringComparer.Ordinal);
        string? commonIncarnation = null;
        foreach (var (ticketId, accountId, incarnationId) in roster)
        {
            if (string.IsNullOrWhiteSpace(ticketId) || !seenTickets.Add(ticketId))
            {
                return new(false, null, seenTickets.Count, "duplicate_or_blank_ticket_id");
            }

            if (!string.Equals(accountId, selectedFlightAccountId, StringComparison.Ordinal))
            {
                return new(false, null, seenTickets.Count, "ticket_account_mismatch");
            }

            if (string.IsNullOrWhiteSpace(incarnationId))
            {
                return new(false, null, seenTickets.Count, "historical_null_or_blank_account_incarnation");
            }

            if (commonIncarnation is null)
            {
                commonIncarnation = incarnationId;
            }
            else if (!string.Equals(commonIncarnation, incarnationId, StringComparison.Ordinal))
            {
                return new(false, null, seenTickets.Count, "mixed_account_incarnation_roster");
            }
        }

        return new(true, commonIncarnation, seenTickets.Count, null);
    }

    public StopProducerPublicationSequence AdvanceStopProducerAndPublicationSequence(
        bool effectCompletedAndJoined,
        bool effectAdmissionClosed,
        bool historicalReceiptPresented,
        bool presentationClosed,
        bool actorThreadBlockedBySelfWait)
    {
        if (actorThreadBlockedBySelfWait)
        {
            return new(effectCompletedAndJoined, effectAdmissionClosed, historicalReceiptPresented, presentationClosed, false, false, "actor_self_drain_forbidden");
        }

        if (historicalReceiptPresented && (!effectCompletedAndJoined || !effectAdmissionClosed))
        {
            return new(effectCompletedAndJoined, effectAdmissionClosed, historicalReceiptPresented, false, false, true, "presented_before_effect_join_and_close");
        }

        var readyForCompletion = effectCompletedAndJoined && effectAdmissionClosed && historicalReceiptPresented && presentationClosed;
        return new(
            effectCompletedAndJoined,
            effectAdmissionClosed,
            historicalReceiptPresented,
            presentationClosed,
            readyForCompletion,
            true,
            readyForCompletion ? null : "awaiting_ordered_stop_stage_completion");
    }

    public StopRetentionAdmissionVerdict EvaluateRetentionAndPreclaimAdmission(
        DateTimeOffset utcNow,
        IReadOnlyList<(DateTimeOffset CreatedUtc, DateTimeOffset ReadyUtc, DateTimeOffset IssuerCreatedUtc, bool IsCompleteAcknowledgedNonReviewRequired)> candidateRetirements,
        long currentIncarnationCount,
        long currentGlobalCount,
        long maxIncarnationCap,
        long maxGlobalCap,
        bool priorRetirementCommitAmbiguous)
    {
        ArgumentNullException.ThrowIfNull(candidateRetirements);
        if (priorRetirementCommitAmbiguous)
        {
            return new(false, true, 0, currentIncarnationCount, currentGlobalCount, "ambiguous_retirement_commit_requires_read_reconciliation");
        }

        var cutoff = utcNow.AddDays(-RetentionWindowDays);
        var retiredCount = 0;
        foreach (var candidate in candidateRetirements)
        {
            if (!candidate.IsCompleteAcknowledgedNonReviewRequired)
            {
                continue;
            }

            if (candidate.IssuerCreatedUtc > candidate.CreatedUtc || candidate.IssuerCreatedUtc > utcNow)
            {
                return new(false, false, retiredCount, currentIncarnationCount, currentGlobalCount, "invalid_or_future_issuer_chronology");
            }

            if (candidate.CreatedUtc <= cutoff && candidate.ReadyUtc <= cutoff)
            {
                retiredCount++;
            }
        }

        var remainingPerIncarnation = Math.Max(0, currentIncarnationCount - retiredCount);
        var remainingGlobal = Math.Max(0, currentGlobalCount - retiredCount);
        if (remainingPerIncarnation >= maxIncarnationCap || remainingGlobal >= maxGlobalCap)
        {
            return new(false, false, retiredCount, remainingPerIncarnation, remainingGlobal, "capacity_held_after_retention_recompute");
        }

        return new(true, false, retiredCount, remainingPerIncarnation, remainingGlobal, null);
    }

    public StopUnclaimedSlotClosureReceipt EvaluateUnclaimedSlotExpiryEligibility(
        string operationId,
        int unclaimedNotAttemptedSlots,
        bool hasDurableProducerJoinedNoEffectReceipt,
        bool disposalJoined,
        bool inferredFromUiDisappearanceOnly)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return new(false, string.Empty, unclaimedNotAttemptedSlots, false, disposalJoined, "missing_operation_id");
        }

        if (unclaimedNotAttemptedSlots <= 0)
        {
            return new(disposalJoined, operationId, 0, true, disposalJoined, disposalJoined ? null : "disposal_join_pending");
        }

        if (inferredFromUiDisappearanceOnly || !hasDurableProducerJoinedNoEffectReceipt || !disposalJoined)
        {
            return new(
                CanAllowNormalExpiry: false,
                OperationId: operationId,
                UnclaimedSlotCount: unclaimedNotAttemptedSlots,
                HasDurableProducerNoEffectReceipt: hasDurableProducerJoinedNoEffectReceipt,
                DisposalJoined: disposalJoined,
                RefusalReason: "unclaimed_slots_held_without_durable_no_effect_receipt");
        }

        return new(true, operationId, unclaimedNotAttemptedSlots, true, true, null);
    }
}

public enum HistoricalStopOperationState
{
    NeverIssued = 0,
    Complete = 1,
    RetiredTombstone = 2,
    Held = 3,
    KeyUnavailable = 4,
    Malformed = 5,
    RemovedAccountTombstone = 6,
    HeldBackupRollback = 7
}

public sealed record HistoricalStopReceiptProjection(
    HistoricalStopOperationState State,
    Guid OperationId,
    string AccountId,
    string AccountIncarnationId,
    int TotalTickets,
    int AcknowledgedCount,
    int UnconfirmedCount,
    int NotAttemptedCount,
    int HeldReviewRequiredCount,
    DateTimeOffset? RetiredAtUtc,
    bool ExposesRawTokens,
    bool GrantsRetryCapability,
    string? RefusalReason,
    string Summary)
{
    public bool HasReviewRequiredTickets =>
        HeldReviewRequiredCount > 0 || UnconfirmedCount > 0 || State == HistoricalStopOperationState.HeldBackupRollback;
}

partial class TapalLifetimeAndStopRosterCustodyService
{
    public HistoricalStopReceiptProjection ProjectHistoricalStopReceipt(
        Tapal.Data.Store.ProviderContentStopReceiptReadResult readResult,
        Guid expectedOperationId,
        string expectedAccountId,
        string expectedAccountIncarnationId,
        long capturedSelectionVersion,
        long currentSelectionVersion,
        bool isDisposed)
    {
        ArgumentNullException.ThrowIfNull(readResult);
        if (isDisposed || capturedSelectionVersion != currentSelectionVersion ||
            string.IsNullOrWhiteSpace(expectedAccountId) || string.IsNullOrWhiteSpace(expectedAccountIncarnationId))
        {
            return new(
                HistoricalStopOperationState.Held,
                expectedOperationId,
                expectedAccountId,
                expectedAccountIncarnationId,
                TotalTickets: 0,
                AcknowledgedCount: 0,
                UnconfirmedCount: 0,
                NotAttemptedCount: 0,
                HeldReviewRequiredCount: 0,
                RetiredAtUtc: null,
                ExposesRawTokens: false,
                GrantsRetryCapability: false,
                RefusalReason: "selection_changed_or_disposed",
                Summary: "Historical Stop receipt held because the active account selection or view lifetime changed.");
        }

        switch (readResult.Kind)
        {
            case Tapal.Data.Store.ProviderContentStopReceiptReadKind.Missing:
                return new(
                    HistoricalStopOperationState.NeverIssued,
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    0, 0, 0, 0, 0, null, false, false,
                    "no_operation_record_in_current_snapshot",
                    "No retained Stop operation matches this ID in the current local snapshot.");

            case Tapal.Data.Store.ProviderContentStopReceiptReadKind.Retired:
                if (readResult.RetiredOperation is not { } retired ||
                    retired.OperationId != expectedOperationId ||
                    !string.Equals(retired.AccountId, expectedAccountId, StringComparison.Ordinal) ||
                    !string.Equals(retired.AccountIncarnationId, expectedAccountIncarnationId, StringComparison.Ordinal))
                {
                    return new(
                        HistoricalStopOperationState.Held,
                        expectedOperationId,
                        expectedAccountId,
                        expectedAccountIncarnationId,
                        0, 0, 0, 0, 0, null, false, false,
                        "retired_tombstone_scope_mismatch",
                        "Retired Stop tombstone held due to account or incarnation mismatch.");
                }

                return new(
                    HistoricalStopOperationState.RetiredTombstone,
                    retired.OperationId,
                    retired.AccountId,
                    retired.AccountIncarnationId,
                    TotalTickets: retired.TicketCount,
                    AcknowledgedCount: 0,
                    UnconfirmedCount: 0,
                    NotAttemptedCount: 0,
                    HeldReviewRequiredCount: 0,
                    RetiredAtUtc: retired.RetiredAtUtc,
                    ExposesRawTokens: false,
                    GrantsRetryCapability: false,
                    RefusalReason: null,
                    Summary: $"Retired Stop tombstone recorded ({retired.TicketCount} ticket slot(s), raw tokens purged at {retired.RetiredAtUtc:O}).");

            case Tapal.Data.Store.ProviderContentStopReceiptReadKind.Complete:
                if (readResult.Operation is not { } op ||
                    op.OperationId != expectedOperationId ||
                    !string.Equals(op.AccountId, expectedAccountId, StringComparison.Ordinal) ||
                    !string.Equals(op.AccountIncarnationId, expectedAccountIncarnationId, StringComparison.Ordinal))
                {
                    return new(
                        HistoricalStopOperationState.Held,
                        expectedOperationId,
                        expectedAccountId,
                        expectedAccountIncarnationId,
                        0, 0, 0, 0, 0, null, false, false,
                        "operation_receipt_scope_mismatch",
                        "Historical Stop receipt held due to account or incarnation mismatch.");
                }

                var acknowledged = 0;
                var unconfirmed = 0;
                var notAttempted = 0;
                var heldReview = 0;
                foreach (var ticket in op.Tickets)
                {
                    if (ticket.State == Tapal.Data.Store.ProviderContentStopClaimState.Acknowledged)
                    {
                        if (ticket.RequiresReview) heldReview++;
                        else acknowledged++;
                    }
                    else if (ticket.State == Tapal.Data.Store.ProviderContentStopClaimState.Unconfirmed)
                    {
                        unconfirmed++;
                        heldReview++;
                    }
                    else
                    {
                        notAttempted++;
                    }
                }

                return new(
                    HistoricalStopOperationState.Complete,
                    op.OperationId,
                    op.AccountId,
                    op.AccountIncarnationId,
                    TotalTickets: op.Tickets.Count,
                    AcknowledgedCount: acknowledged,
                    UnconfirmedCount: unconfirmed,
                    NotAttemptedCount: notAttempted,
                    HeldReviewRequiredCount: heldReview,
                    RetiredAtUtc: null,
                    ExposesRawTokens: false,
                    GrantsRetryCapability: false,
                    RefusalReason: null,
                    Summary: $"Historical Stop {op.OperationId:N}: {acknowledged} acknowledged, {unconfirmed} unconfirmed, {notAttempted} not attempted, {heldReview} review-required.");

            case Tapal.Data.Store.ProviderContentStopReceiptReadKind.KeyUnavailable:
                return new(
                    HistoricalStopOperationState.KeyUnavailable,
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    0, 0, 0, 0, 0, null, false, false,
                    "encryption_key_unavailable",
                    "Historical Stop receipt unavailable because the store key is locked.");

            case Tapal.Data.Store.ProviderContentStopReceiptReadKind.Malformed:
                return new(
                    HistoricalStopOperationState.Malformed,
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    0, 0, 0, 0, 0, null, false, false,
                    "malformed_stop_receipt",
                    "Historical Stop receipt held due to malformed journal evidence.");

            default:
                return new(
                    HistoricalStopOperationState.Held,
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    0, 0, 0, 0, 0, null, false, false,
                    "stop_receipt_held",
                    "Historical Stop receipt held pending account verification.");
        }
    }

    public CleanupNotificationIdentityVerdict EvaluateCleanupNotificationAdmission(
        CleanupNotificationAdmissionInput input) =>
        CleanupNotificationIdentityPolicy.Evaluate(input);

    public PreparedSendContinuationVerdict EvaluatePreparedSendRecoveryProvenance(
        PreparedSendCredentialProvenance original,
        string? expectedDigest,
        PreparedSendCredentialProvenance? currentSelected) =>
        PreparedSendCredentialProvenancePolicy.EvaluateRecoveryContinuation(original, expectedDigest, currentSelected);

    public ScheduledSendContinuationDecision EvaluateScheduledSendCredentialProvenance(
        ScheduledSendCredentialProvenance original,
        ScheduledSendCredentialProvenance current) =>
        ScheduledSendCredentialProvenanceGuard.EvaluateContinuation(original, current);

    public AccountRemovalTerminalReceiptVerdict EvaluateAccountRemovalTerminalReceiptPublication(
        AccountRemovalTerminalCandidate candidate,
        AccountRemovalComponentReceipts components) =>
        AccountRemovalTerminalReceiptPolicy.EvaluatePublicationAdmission(candidate, components);

    public AccountRemovalTerminalReceiptVerdict VerifyAccountRemovalTerminalReceipt(
        AccountRemovalTerminalCandidate expectedPending,
        AccountRemovalTerminalCandidate persistedReceipt,
        AccountRemovalComponentReceipts components,
        string? persistedDigest) =>
        AccountRemovalTerminalReceiptPolicy.VerifySealedReceipt(
            expectedPending, persistedReceipt, components, persistedDigest);

    internal CredentialRegistryV1Observation EvaluateCredentialRegistryV1Observation(
        ReadOnlyMemory<byte>? payload,
        AccountConfigurationExactSchema2Observation configObservation,
        string? expectedDomainDigest = null) =>
        AccountCredentialRegistryV1ObserverPolicy.ObserveCanonicalPayload(
            payload, configObservation, expectedDomainDigest);

    public HistoricalStopReceiptProjection ProjectDurableStopReceipt(
        Tapal.Data.Store.ProviderContentStopDurableReceiptObservation observation,
        Guid expectedOperationId,
        string expectedAccountId,
        string expectedAccountIncarnationId,
        long capturedSelectionVersion,
        long currentSelectionVersion,
        bool isDisposed)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (isDisposed || capturedSelectionVersion != currentSelectionVersion ||
            string.IsNullOrWhiteSpace(expectedAccountId) || string.IsNullOrWhiteSpace(expectedAccountIncarnationId))
        {
            return new(
                HistoricalStopOperationState.Held,
                expectedOperationId,
                expectedAccountId,
                expectedAccountIncarnationId,
                0, 0, 0, 0, 0, null, false, false,
                "selection_changed_or_disposed",
                "Historical Stop receipt held because the active account selection or view lifetime changed.");
        }

        switch (observation.Kind)
        {
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.HeldBackupRollback:
                return new(
                    HistoricalStopOperationState.HeldBackupRollback,
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    0, 0, 0, 0, 1, null, false, false,
                    observation.RollbackVerdict?.HoldReason ?? observation.DiagnosticCode ?? "stop_history_backup_rollback_suspected",
                    "Historical Stop receipt held because the external trusted generation/digest detected a backup rollback or unreconciled restore.");

            case Tapal.Data.Store.ProviderContentStopDurableReadKind.RemovedAccountTombstone:
                if (observation.RemovalTombstone is not { } removed ||
                    removed.OperationId != expectedOperationId ||
                    !string.Equals(removed.AccountId, expectedAccountId, StringComparison.Ordinal) ||
                    !string.Equals(removed.AccountIncarnationId, expectedAccountIncarnationId, StringComparison.Ordinal))
                {
                    return new(
                        HistoricalStopOperationState.Held,
                        expectedOperationId,
                        expectedAccountId,
                        expectedAccountIncarnationId,
                        0, 0, 0, 0, 0, null, false, false,
                        "removal_tombstone_scope_mismatch",
                        "Removed-account Stop tombstone held due to account or incarnation mismatch.");
                }

                return new(
                    HistoricalStopOperationState.RemovedAccountTombstone,
                    removed.OperationId,
                    removed.AccountId,
                    removed.AccountIncarnationId,
                    TotalTickets: removed.TicketCount,
                    AcknowledgedCount: 0,
                    UnconfirmedCount: 0,
                    NotAttemptedCount: 0,
                    HeldReviewRequiredCount: 0,
                    RetiredAtUtc: removed.RetiredAtUtc,
                    ExposesRawTokens: false,
                    GrantsRetryCapability: false,
                    RefusalReason: null,
                    Summary: $"Removed-account Stop tombstone preserved ({removed.TicketCount} ticket slot(s), tokens released via D4c {removed.RemovalOperationId:N} [{removed.SourceKind}] at {removed.RetiredAtUtc:O}).");

            case Tapal.Data.Store.ProviderContentStopDurableReadKind.Complete:
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.Retired:
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.Missing:
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.KeyUnavailable:
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.Malformed:
            case Tapal.Data.Store.ProviderContentStopDurableReadKind.Held:
                if (observation.LiveOrRetiredResult is { } inner)
                {
                    return ProjectHistoricalStopReceipt(
                        inner,
                        expectedOperationId,
                        expectedAccountId,
                        expectedAccountIncarnationId,
                        capturedSelectionVersion,
                        currentSelectionVersion,
                        isDisposed);
                }

                var mappedKind = observation.Kind switch
                {
                    Tapal.Data.Store.ProviderContentStopDurableReadKind.KeyUnavailable => Tapal.Data.Store.ProviderContentStopReceiptReadKind.KeyUnavailable,
                    Tapal.Data.Store.ProviderContentStopDurableReadKind.Malformed => Tapal.Data.Store.ProviderContentStopReceiptReadKind.Malformed,
                    Tapal.Data.Store.ProviderContentStopDurableReadKind.Missing => Tapal.Data.Store.ProviderContentStopReceiptReadKind.Missing,
                    _ => Tapal.Data.Store.ProviderContentStopReceiptReadKind.Held
                };
                return ProjectHistoricalStopReceipt(
                    new Tapal.Data.Store.ProviderContentStopReceiptReadResult(mappedKind),
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    capturedSelectionVersion,
                    currentSelectionVersion,
                    isDisposed);

            default:
                return ProjectHistoricalStopReceipt(
                    new Tapal.Data.Store.ProviderContentStopReceiptReadResult(Tapal.Data.Store.ProviderContentStopReceiptReadKind.Held),
                    expectedOperationId,
                    expectedAccountId,
                    expectedAccountIncarnationId,
                    capturedSelectionVersion,
                    currentSelectionVersion,
                    isDisposed);
        }
    }

    public CredentialSelectionTransitionVerdict EvaluateCredentialSelectionTransition(
        CredentialSelectionTransitionKind transition,
        string accountId,
        string? existingIncarnationId,
        string? candidateIncarnationId,
        string existingProfileId,
        string candidateProfileId,
        string existingAuthKind,
        string candidateAuthKind,
        string existingPrincipalKey,
        string candidatePrincipalKey) =>
        AccountCredentialRegistryV1ObserverPolicy.EvaluateSelectionTransition(
            transition,
            accountId,
            existingIncarnationId,
            candidateIncarnationId,
            existingProfileId,
            candidateProfileId,
            existingAuthKind,
            candidateAuthKind,
            existingPrincipalKey,
            candidatePrincipalKey);

    internal CredentialSelectionTransitionVerdict ReconcileCredentialSelectionTransition(
        CredentialSelectionTransitionEvidence evidence) =>
        AccountCredentialRegistryV1ObserverPolicy.ReconcileCredentialSelectionTransition(evidence);
}
