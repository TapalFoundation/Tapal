// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using System.Text.RegularExpressions;

namespace Tapal.App.Services;

public sealed record CanonicalFolderPinKey(
    string AccountId,
    string AccountIncarnationId,
    string CanonicalFolderOrViewId,
    bool IsSmartView);

public sealed record FolderVisualOverlaySpec(
    CanonicalFolderPinKey Key,
    string? SafeAccentHex,
    bool IsFavoritePinned,
    int SortOrder,
    long SnapshotGeneration,
    bool IsLocalOverlayOnly,
    bool RequiresProviderReviewToSync);

public sealed record FolderOrganizationMutationResult(
    bool IsAdmitted,
    FolderVisualOverlaySpec? Applied,
    string? RefusalReason);

/// <summary>
/// Account-incarnation-bound folder/label visual overlay and pinned smart-view owner (<c>L2652</c>).
/// Keeps local overlays cleanly separate from provider folders/labels; reset never deletes provider data.
/// </summary>
public sealed class TapalFolderLabelOrganizationService
{
    private static readonly Regex Hex6Regex = new("^#[0-9A-Fa-f]{6}$", RegexOptions.Compiled);

    public FolderOrganizationMutationResult ValidateAndApplyOverlay(
        FolderVisualOverlaySpec candidate,
        string activeAccountId,
        string activeAccountIncarnationId,
        long currentSnapshotGeneration)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (string.IsNullOrWhiteSpace(candidate.Key.AccountId) ||
            string.IsNullOrWhiteSpace(candidate.Key.AccountIncarnationId) ||
            string.IsNullOrWhiteSpace(candidate.Key.CanonicalFolderOrViewId))
        {
            return new(false, null, "missing_canonical_folder_key");
        }

        if (!string.Equals(candidate.Key.AccountId, activeAccountId, StringComparison.Ordinal) ||
            !string.Equals(candidate.Key.AccountIncarnationId, activeAccountIncarnationId, StringComparison.Ordinal))
        {
            return new(false, null, "account_or_incarnation_mismatch");
        }

        if (candidate.SnapshotGeneration != currentSnapshotGeneration)
        {
            return new(false, null, "stale_folder_snapshot_generation");
        }

        if (candidate.SafeAccentHex is not null && !Hex6Regex.IsMatch(candidate.SafeAccentHex))
        {
            return new(false, null, "invalid_accent_hex");
        }

        var normalized = candidate with
        {
            IsLocalOverlayOnly = true,
            RequiresProviderReviewToSync = true
        };
        return new(true, normalized, null);
    }

    public IReadOnlyList<FolderVisualOverlaySpec> ResetLocalOverlaysWithoutProviderDeletion(
        IReadOnlyList<FolderVisualOverlaySpec> existing,
        string accountId,
        string accountIncarnationId,
        out int providerFoldersDeleted)
    {
        ArgumentNullException.ThrowIfNull(existing);
        providerFoldersDeleted = 0;

        return existing
            .Where(item => !(string.Equals(item.Key.AccountId, accountId, StringComparison.Ordinal) &&
                             string.Equals(item.Key.AccountIncarnationId, accountIncarnationId, StringComparison.Ordinal)))
            .ToArray();
    }
}
