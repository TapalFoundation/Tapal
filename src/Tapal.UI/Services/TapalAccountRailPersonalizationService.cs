// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum AccountRailBadgeDensity
{
    Compact = 0,
    Standard = 1,
    Hidden = 2
}

public sealed record AccountRailPersonalizationEntry(
    string AccountId,
    string ImmutableProviderEmail,
    string? DisplayNameOverride,
    string InitialColorToken,
    string? GroupName,
    bool IsFavoritePinned)
{
    public string EffectiveLabel =>
        string.IsNullOrWhiteSpace(DisplayNameOverride) ? ImmutableProviderEmail : DisplayNameOverride.Trim();
}

public sealed record AccountRailLayoutPreferences(
    int CollapsedWidthDip,
    AccountRailBadgeDensity BadgeDensity);

/// <summary>
/// Device-local account rail personalization service providing safe display-name &amp; semantic
/// color overrides, grouping/favorites, collapsed rail width, unread-badge density, live preview,
/// and reset while keeping provider identity and active/bulk selection scope immutable.
/// </summary>
public sealed class TapalAccountRailPersonalizationService
{
    public const int DefaultCollapsedWidthDip = 68;
    public const int MinCollapsedWidthDip = 56;
    public const int MaxCollapsedWidthDip = 104;
    public const string DefaultColorToken = "AccentBlue";

    public static readonly IReadOnlySet<string> AllowedColorTokens = new HashSet<string>(StringComparer.Ordinal)
    {
        "AccentBlue",
        "AccentTeal",
        "AccentAmber",
        "AccentPlum",
        "AccentForest",
        "NeutralSlate"
    };

    private readonly Dictionary<string, AccountRailPersonalizationEntry> committedEntries =
        new(StringComparer.Ordinal);
    private AccountRailLayoutPreferences committedLayout =
        new(DefaultCollapsedWidthDip, AccountRailBadgeDensity.Standard);
    private AccountRailLayoutPreferences? activePreviewLayout;

    public AccountRailLayoutPreferences CurrentLayout => committedLayout;
    public AccountRailLayoutPreferences EffectivePreviewLayout => activePreviewLayout ?? committedLayout;

    public AccountRailPersonalizationEntry GetOrDefault(string accountId, string immutableProviderEmail)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(immutableProviderEmail);

        if (committedEntries.TryGetValue(accountId.Trim(), out var existing))
        {
            return existing with { ImmutableProviderEmail = immutableProviderEmail };
        }

        return new AccountRailPersonalizationEntry(
            accountId.Trim(),
            immutableProviderEmail,
            DisplayNameOverride: null,
            DefaultColorToken,
            GroupName: null,
            IsFavoritePinned: false);
    }

    public AccountRailPersonalizationEntry ApplyAccountOverride(
        string accountId,
        string immutableProviderEmail,
        string? displayNameOverride,
        string colorToken,
        string? groupName,
        bool isFavoritePinned)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(immutableProviderEmail);

        var normalizedToken = AllowedColorTokens.Contains(colorToken)
            ? colorToken
            : throw new ArgumentException($"Unsupported initial color token '{colorToken}'.", nameof(colorToken));

        var trimmedName = string.IsNullOrWhiteSpace(displayNameOverride) ? null : displayNameOverride.Trim();
        var trimmedGroup = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim();

        // Provider identity remains immutable even when device-local display name changes!
        var entry = new AccountRailPersonalizationEntry(
            accountId.Trim(),
            immutableProviderEmail,
            trimmedName,
            normalizedToken,
            trimmedGroup,
            isFavoritePinned);

        committedEntries[entry.AccountId] = entry;
        return entry;
    }

    public AccountRailLayoutPreferences PreviewLayout(
        int collapsedWidthDip,
        AccountRailBadgeDensity badgeDensity)
    {
        if (collapsedWidthDip is < MinCollapsedWidthDip or > MaxCollapsedWidthDip)
        {
            throw new ArgumentOutOfRangeException(nameof(collapsedWidthDip));
        }

        activePreviewLayout = new AccountRailLayoutPreferences(collapsedWidthDip, badgeDensity);
        return activePreviewLayout;
    }

    public AccountRailLayoutPreferences ApplyPreviewedLayout()
    {
        if (activePreviewLayout is { } preview)
        {
            committedLayout = preview;
            activePreviewLayout = null;
        }

        return committedLayout;
    }

    public void CancelPreview() => activePreviewLayout = null;

    public AccountRailLayoutPreferences ResetAll(string? accountIdToReset = null)
    {
        activePreviewLayout = null;
        committedLayout = new(DefaultCollapsedWidthDip, AccountRailBadgeDensity.Standard);
        if (string.IsNullOrWhiteSpace(accountIdToReset))
        {
            committedEntries.Clear();
        }
        else
        {
            committedEntries.Remove(accountIdToReset.Trim());
        }

        return committedLayout;
    }
}
