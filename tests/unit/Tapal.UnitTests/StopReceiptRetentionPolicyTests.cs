// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Domain;

namespace Tapal.UnitTests;

public sealed class StopReceiptRetentionPolicyTests
{
    [Fact]
    public void Enforces_90_day_window_and_forbids_silent_historical_backfill()
    {
        Assert.Equal(90, StopReceiptRetentionPolicy.LocalRetentionDays);
        Assert.Equal(TimeSpan.FromDays(90), StopReceiptRetentionPolicy.LocalRetentionWindow);
        Assert.False(StopReceiptRetentionPolicy.AllowSilentHistoricalMetadataBackfill);
    }

    [Fact]
    public void Settled_receipt_before_90_days_is_retained_and_after_90_days_is_eligible_for_retirement()
    {
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(
            StopReceiptRetentionAction.RetainActive,
            StopReceiptRetentionPolicy.Evaluate(created, created.AddDays(89), requiresReview: false, restoredFromBackup: false));

        Assert.Equal(
            StopReceiptRetentionAction.EligibleForOrdinaryRetirement,
            StopReceiptRetentionPolicy.Evaluate(created, created.AddDays(90), requiresReview: false, restoredFromBackup: false));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Review_required_or_restored_receipts_hold_conservatively_even_after_90_days(
        bool requiresReview,
        bool restoredFromBackup)
    {
        var created = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var action = StopReceiptRetentionPolicy.Evaluate(
            created,
            created.AddDays(180),
            requiresReview,
            restoredFromBackup);

        Assert.Equal(StopReceiptRetentionAction.HoldForManualReconciliation, action);
    }

    [Fact]
    public void Future_created_timestamp_clock_skew_safely_retains_active()
    {
        var created = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        var action = StopReceiptRetentionPolicy.Evaluate(
            created,
            created.AddMinutes(-5),
            requiresReview: false,
            restoredFromBackup: false);

        Assert.Equal(StopReceiptRetentionAction.RetainActive, action);
    }
}
