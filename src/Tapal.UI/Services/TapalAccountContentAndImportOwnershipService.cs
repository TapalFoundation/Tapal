// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System;

namespace Tapal.App.Services;

public sealed record LocalImportSourceAdmission(
    bool IsAdmitted,
    long SourceGeneration,
    string? NormalizedFolderOrFilePath,
    string EffectiveSummaryState,
    string? RefusalReason);

public sealed record AccountMutationLeaseReceipt(
    bool IsAdmitted,
    long LeaseId,
    long StaleIntentWitness,
    bool PreviousRefreshCtsDetachedBeforeCancel,
    string? RefusalReason);

public sealed record AccountContentFactPublication(
    bool IsPublished,
    string AccountId,
    long RequestedGeneration,
    long ObservedGeneration,
    string? RefusalReason);

public sealed record AccountContentHoldRecoveryVerdict(
    bool ShouldPreserveHold,
    bool NewerProducerGuaranteed,
    string HeadlineState,
    string? RefusalReason);

/// <summary>
/// Owns local import source-summary generation continuity (<c>L917</c>), A2-M1 mutation lease & CTS
/// detachment (<c>L1128</c>), A2-P1 result identity verification (<c>L1139</c>), and LoadMessagesAsync
/// callback-safe hold/recovery guards (<c>L1146</c>).
/// </summary>
public sealed class TapalAccountContentAndImportOwnershipService
{
    private long nextMutationLeaseId;

    public LocalImportSourceAdmission AdmitSourceSelectionBeforePropertyChanging(
        string? candidatePath,
        long currentGeneration,
        bool pickerOwnsSelection,
        bool thunderbirdInvalidated)
    {
        if (thunderbirdInvalidated || string.IsNullOrWhiteSpace(candidatePath))
        {
            return new(false, currentGeneration, null, "Empty", thunderbirdInvalidated ? "thunderbird_invalidated" : "empty_source");
        }

        if (!pickerOwnsSelection)
        {
            return new(false, currentGeneration, null, "PreviousSourcePreserved", "unowned_picker_or_cts");
        }

        var nextGen = currentGeneration + 1;
        return new(true, nextGen, candidatePath.Trim(), "CapturedSource", null);
    }

    public AccountMutationLeaseReceipt ReserveMutationEntryLease(
        long currentStaleIntentWitness,
        bool detachPreviousCtsBeforeCancel)
    {
        if (!detachPreviousCtsBeforeCancel)
        {
            return new(false, 0, currentStaleIntentWitness, false, "must_detach_refresh_cts_before_cancel");
        }

        var lease = System.Threading.Interlocked.Increment(ref nextMutationLeaseId);
        return new(true, lease, currentStaleIntentWitness + 1, true, null);
    }

    public AccountContentFactPublication ValidateProducerFactPublication(
        string requestedAccountId,
        string observedAccountId,
        long requestedGeneration,
        long observedGeneration,
        bool isDisposedOrSuperseded)
    {
        if (isDisposedOrSuperseded)
        {
            return new(false, requestedAccountId, requestedGeneration, observedGeneration, "actor_disposed_or_superseded");
        }

        if (!string.Equals(requestedAccountId, observedAccountId, StringComparison.Ordinal) ||
            requestedGeneration != observedGeneration)
        {
            return new(false, requestedAccountId, requestedGeneration, observedGeneration, "stale_account_or_generation_mismatch");
        }

        return new(true, requestedAccountId, requestedGeneration, observedGeneration, null);
    }

    public AccountContentHoldRecoveryVerdict EvaluateLoadMessagesHoldRecovery(
        bool isOwnerStillCurrentAfterCallback,
        bool hasNewerAccountProducerGuaranteed,
        bool loadSucceeded)
    {
        if (!isOwnerStillCurrentAfterCallback)
        {
            return new(true, hasNewerAccountProducerGuaranteed, "HeldUntilSupersededOwnerSettles", "owner_changed_during_callback");
        }

        if (!loadSucceeded && !hasNewerAccountProducerGuaranteed)
        {
            return new(true, false, "HeldNeedsExplicitRetry", "load_failed_without_newer_producer");
        }

        return new(false, hasNewerAccountProducerGuaranteed, loadSucceeded ? "Ready" : "RecoveringWithNewerProducer", null);
    }
}
