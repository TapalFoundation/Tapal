// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum AppSurfaceArea
{
    Mail = 0,
    Calendar = 1,
    Contacts = 2,
    Assistant = 3,
    Helpers = 4,
    Activity = 5,
    Settings = 6
}

public enum AppSurfaceCondition
{
    Empty = 0,
    Loading = 1,
    Error = 2,
    Offline = 3,
    Syncing = 4,
    RateLimited = 5,
    NoAccount = 6,
    NoResults = 7
}

public sealed record AppStateMatrixCell(
    AppSurfaceArea Surface,
    AppSurfaceCondition Condition,
    string Headline,
    string RecoveryActionId,
    string RecoveryActionLabel,
    string AccessibilityAnnouncement,
    bool PreservesLocalWork,
    bool UsesRedactedCopyOnly);

/// <summary>
/// App-wide accessible state matrix across all 7 product surfaces x 8 operational conditions (<c>L1459</c>).
/// </summary>
public sealed class TapalAppWideStateMatrixService
{
    public IReadOnlyList<AppStateMatrixCell> BuildCompleteMatrix()
    {
        var cells = new List<AppStateMatrixCell>(7 * 8);
        foreach (var surface in Enum.GetValues<AppSurfaceArea>())
        {
            foreach (var condition in Enum.GetValues<AppSurfaceCondition>())
            {
                cells.Add(Describe(surface, condition));
            }
        }

        return cells;
    }

    public AppStateMatrixCell Describe(AppSurfaceArea surface, AppSurfaceCondition condition)
    {
        var surfaceName = surface.ToString();
        var (headline, actionId, actionLabel) = condition switch
        {
            AppSurfaceCondition.Empty => ($"{surfaceName} has no items yet.", $"open-{surfaceName.ToLowerInvariant()}-start", "Get started"),
            AppSurfaceCondition.Loading => ($"Loading {surfaceName} safely...", $"cancel-{surfaceName.ToLowerInvariant()}-load", "Cancel load"),
            AppSurfaceCondition.Error => ($"{surfaceName} hit a recoverable error.", $"review-{surfaceName.ToLowerInvariant()}-diagnostics", "Review status"),
            AppSurfaceCondition.Offline => ($"{surfaceName} is offline; saved local items remain available.", $"retry-{surfaceName.ToLowerInvariant()}-sync", "Retry when online"),
            AppSurfaceCondition.Syncing => ($"Syncing {surfaceName} updates...", $"inspect-{surfaceName.ToLowerInvariant()}-activity", "View activity"),
            AppSurfaceCondition.RateLimited => ($"{surfaceName} requests are temporarily paused by the provider.", $"wait-{surfaceName.ToLowerInvariant()}-retry", "Retry later"),
            AppSurfaceCondition.NoAccount => ($"Connect or import an account to populate {surfaceName}.", "open-account-setup", "Add account"),
            AppSurfaceCondition.NoResults => ($"No matching items found in {surfaceName}.", $"clear-{surfaceName.ToLowerInvariant()}-filters", "Clear filters"),
            _ => throw new ArgumentOutOfRangeException(nameof(condition))
        };

        return new AppStateMatrixCell(
            surface,
            condition,
            headline,
            actionId,
            actionLabel,
            $"{surfaceName} status: {headline} Suggested action: {actionLabel}.",
            PreservesLocalWork: true,
            UsesRedactedCopyOnly: true);
    }
}
