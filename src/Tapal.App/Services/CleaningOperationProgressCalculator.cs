using System.Globalization;
using Tapal.Core.Domain;

namespace Tapal.App.Services;

public sealed record CleaningOperationProgress(
    int TotalItems,
    int LocalOnly,
    int ProviderResolved,
    int ProviderReady,
    int UserPaused,
    int ProviderPaused,
    int ProviderNeedsReview,
    int ProviderConflicts,
    int ProviderUntracked,
    int Skipped,
    int Failed,
    int Cancelled,
    DateTimeOffset? NextRetryAtUtc)
{
    public static CleaningOperationProgress Empty { get; } =
        new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null);

    public bool IsVisible => TotalItems > 0;

    public int ReviewCount => ProviderNeedsReview + ProviderUntracked + Failed;

    public int AttentionCount => ReviewCount + ProviderConflicts;

    public int ResolvedCount => LocalOnly + ProviderResolved + Skipped + Failed + Cancelled;

    public double ProgressValue =>
        TotalItems <= 0 ? 0 : Math.Clamp((double)ResolvedCount / TotalItems, 0, 1);

    public string RecoveryLabel
    {
        get
        {
            if (!IsVisible)
            {
                return "Next: no provider replay is tracked for this cleanup batch.";
            }

            if (Cancelled == TotalItems || (Cancelled > 0 && ProviderReady == 0 && UserPaused == 0 && ProviderPaused == 0 && AttentionCount == 0))
            {
                return Cancelled == 1
                    ? "Next: provider replay was cancelled for 1 item; run a new cleanup decision if changes are still needed."
                    : $"Next: provider replay was cancelled for {Cancelled.ToString(CultureInfo.InvariantCulture)} item(s); run a new cleanup decision if changes are still needed.";
            }

            if (ProviderConflicts > 0)
            {
                var remaining = ProviderReady > 0
                    ? $" {ProviderReady.ToString(CultureInfo.InvariantCulture)} unaffected item(s) can still replay on the next sync."
                    : string.Empty;
                return $"Next: review and dismiss {ProviderConflicts.ToString(CultureInfo.InvariantCulture)} provider conflict(s) in Settings > Diagnostics.{remaining}";
            }

            if (ReviewCount > 0)
            {
                return ProviderReady > 0
                    ? $"Next: review {ReviewCount.ToString(CultureInfo.InvariantCulture)} item(s) in Diagnostics; {ProviderReady.ToString(CultureInfo.InvariantCulture)} item(s) can still replay on the next sync."
                    : $"Next: review {ReviewCount.ToString(CultureInfo.InvariantCulture)} failed or untracked item(s) in Settings > Diagnostics before retrying.";
            }

            if (UserPaused > 0)
            {
                return UserPaused == 1
                    ? "Next: 1 provider replay item is paused by you. Resume it when you are ready, or cancel it before provider processing starts."
                    : $"Next: {UserPaused.ToString(CultureInfo.InvariantCulture)} provider replay item(s) are paused by you. Resume them when you are ready, or cancel them before provider processing starts.";
            }

            if (ProviderReady > 0)
            {
                return $"Next: {ProviderReady.ToString(CultureInfo.InvariantCulture)} provider replay item(s) are ready for the next sync.";
            }

            if (ProviderPaused > 0)
            {
                return NextRetryAtUtc is null
                    ? $"Next: {ProviderPaused.ToString(CultureInfo.InvariantCulture)} provider item(s) are paused by retry policy and will resume after the scheduled window."
                    : $"Next: {ProviderPaused.ToString(CultureInfo.InvariantCulture)} provider item(s) are paused; earliest retry is {NextRetryAtUtc.Value.LocalDateTime:MMM d, HH:mm}.";
            }

            if (ResolvedCount >= TotalItems)
            {
                return "Next: all tracked cleanup replay work is resolved; audit and batch history remain available.";
            }

            return "Next: waiting for provider replay status to refresh.";
        }
    }

    public string ShortDetail => !IsVisible
        ? string.Empty
        : $"Replay: {ResolvedCount.ToString(CultureInfo.InvariantCulture)}/{TotalItems.ToString(CultureInfo.InvariantCulture)} resolved; " +
          $"{ProviderReady.ToString(CultureInfo.InvariantCulture)} ready, " +
          $"{UserPaused.ToString(CultureInfo.InvariantCulture)} user-paused, " +
          $"{ProviderPaused.ToString(CultureInfo.InvariantCulture)} paused, " +
          $"{ProviderConflicts.ToString(CultureInfo.InvariantCulture)} conflict, " +
          $"{ReviewCount.ToString(CultureInfo.InvariantCulture)} review.";

    public string Detail => !IsVisible
        ? "No Cleaning Assistant provider replay tracked yet."
        : $"Replay progress: {ResolvedCount.ToString(CultureInfo.InvariantCulture)}/{TotalItems.ToString(CultureInfo.InvariantCulture)} item(s) resolved; " +
          $"{ProviderResolved.ToString(CultureInfo.InvariantCulture)} provider replayed, " +
          $"{LocalOnly.ToString(CultureInfo.InvariantCulture)} local-only, " +
          $"{ProviderReady.ToString(CultureInfo.InvariantCulture)} ready, " +
          $"{UserPaused.ToString(CultureInfo.InvariantCulture)} paused by user, " +
          $"{ProviderPaused.ToString(CultureInfo.InvariantCulture)} paused for retry, " +
          $"{ProviderConflicts.ToString(CultureInfo.InvariantCulture)} provider conflict(s), " +
          $"{ReviewCount.ToString(CultureInfo.InvariantCulture)} needs review, " +
          $"{Skipped.ToString(CultureInfo.InvariantCulture)} skipped, " +
          $"{Cancelled.ToString(CultureInfo.InvariantCulture)} cancelled. " +
          RecoveryLabel;
}

public static class CleaningOperationProgressCalculator
{
    public static CleaningOperationProgress Build(
        CleaningOperationBatchRecord? batch,
        IReadOnlyList<QueuedMailOperation> pendingOperations,
        DateTimeOffset nowUtc)
    {
        if (batch is null)
        {
            return CleaningOperationProgress.Empty;
        }

        var pendingById = pendingOperations.ToDictionary(operation => operation.Id, StringComparer.Ordinal);
        var localOnly = 0;
        var providerResolved = 0;
        var providerReady = 0;
        var userPaused = 0;
        var providerPaused = 0;
        var providerNeedsReview = 0;
        var providerConflicts = 0;
        var providerUntracked = 0;
        var skipped = 0;
        var failed = 0;
        var cancelled = 0;
        DateTimeOffset? nextRetryAtUtc = null;
        foreach (var item in batch.Items)
        {
            switch (item.State)
            {
                case CleaningOperationItemState.CompletedLocalOnly:
                    localOnly++;
                    break;
                case CleaningOperationItemState.Skipped:
                    skipped++;
                    break;
                case CleaningOperationItemState.Failed:
                    failed++;
                    break;
                case CleaningOperationItemState.Cancelled:
                    cancelled++;
                    break;
                case CleaningOperationItemState.QueuedForProviderReplay:
                    if (string.IsNullOrWhiteSpace(item.QueueOperationId))
                    {
                        providerUntracked++;
                    }
                    else if (!pendingById.TryGetValue(item.QueueOperationId, out var operation))
                    {
                        providerResolved++;
                    }
                    else if (operation.HasConflict)
                    {
                        providerConflicts++;
                    }
                    else if (operation.RequiresReview)
                    {
                        providerNeedsReview++;
                    }
                    else if (operation.IsPaused)
                    {
                        userPaused++;
                    }
                    else if (operation.AvailableAt is DateTimeOffset pausedUntilUtc && pausedUntilUtc > nowUtc)
                    {
                        providerPaused++;
                        nextRetryAtUtc = nextRetryAtUtc is null || pausedUntilUtc < nextRetryAtUtc.Value
                            ? pausedUntilUtc
                            : nextRetryAtUtc;
                    }
                    else if (!string.IsNullOrWhiteSpace(operation.LastError))
                    {
                        providerNeedsReview++;
                    }
                    else
                    {
                        providerReady++;
                    }

                    break;
            }
        }

        return new CleaningOperationProgress(
            batch.Items.Count,
            localOnly,
            providerResolved,
            providerReady,
            userPaused,
            providerPaused,
            providerNeedsReview,
            providerConflicts,
            providerUntracked,
            skipped,
            failed,
            cancelled,
            nextRetryAtUtc);
    }
}
