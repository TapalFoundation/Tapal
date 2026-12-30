// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Core.Domain;

public enum StopReceiptRetentionAction
{
    RetainActive,
    EligibleForOrdinaryRetirement,
    HoldForManualReconciliation
}

/// <summary>
/// Enforces Human-approved Q5 retention and post-restore reconciliation policy:
/// 90-day local Stop receipt retention, conservative hold-and-reconcile after
/// restore or review-required outcomes, and zero silent historical metadata backfill.
/// </summary>
public static class StopReceiptRetentionPolicy
{
    public const int LocalRetentionDays = 90;

    public static TimeSpan LocalRetentionWindow => TimeSpan.FromDays(LocalRetentionDays);

    public static bool AllowSilentHistoricalMetadataBackfill => false;

    public static StopReceiptRetentionAction Evaluate(
        DateTimeOffset createdAtUtc,
        DateTimeOffset nowUtc,
        bool requiresReview,
        bool restoredFromBackup)
    {
        if (requiresReview || restoredFromBackup)
            return StopReceiptRetentionAction.HoldForManualReconciliation;

        if (nowUtc < createdAtUtc)
            return StopReceiptRetentionAction.RetainActive;

        return (nowUtc - createdAtUtc) < LocalRetentionWindow
            ? StopReceiptRetentionAction.RetainActive
            : StopReceiptRetentionAction.EligibleForOrdinaryRetirement;
    }
}
