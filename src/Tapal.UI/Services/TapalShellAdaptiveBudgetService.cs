// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum TapalShellWidthTier
{
    PhoneCompact = 0,
    TabletSplit = 1,
    LaptopStandard = 2,
    DesktopWide = 3,
    Ultrawide = 4
}

public sealed record TapalShellAdaptiveLayoutBudget(
    TapalShellWidthTier WidthTier,
    double WindowWidthDip,
    int MaxDefaultPrimaryDestinations,
    bool IsZeroWidthCollapsedRail,
    bool UsesLabelledContextRail,
    double EffectiveContextRailWidthDip,
    string? RestoreCommandBarLabel,
    bool UsesPhoneAppMenu,
    bool UsesTabletOverlay,
    int VisiblePrimaryDestinationCount,
    int OverflowDestinationCount);

/// <summary>
/// Implements H4-151..200 canonical 5-tier shell adaptation, restrained default primary destination
/// budget, zero-width collapse with labelled command-bar restore, labelled Context Rail sizing,
/// and phone App Menu / tablet overlay routing.
/// </summary>
public sealed class TapalShellAdaptiveBudgetService
{
    public const int DefaultMaxPrimaryDestinations = 5;
    public const double ZeroWidthCollapsedDip = 0.0;
    public const double LabelledContextRailWidthDip = 200.0;

    public TapalShellWidthTier ClassifyWidthTier(double windowWidthDip)
    {
        if (windowWidthDip < 600.0) return TapalShellWidthTier.PhoneCompact;
        if (windowWidthDip < 900.0) return TapalShellWidthTier.TabletSplit;
        if (windowWidthDip < 1200.0) return TapalShellWidthTier.LaptopStandard;
        if (windowWidthDip < 1600.0) return TapalShellWidthTier.DesktopWide;
        return TapalShellWidthTier.Ultrawide;
    }

    public TapalShellAdaptiveLayoutBudget ComputeLayoutBudget(
        double windowWidthDip,
        int totalEligibleDestinations,
        bool isRailCollapsed,
        bool useLabelledRail,
        double savedCompactWidthDip = TapalAccountRailPersonalizationService.DefaultCollapsedWidthDip)
    {
        var tier = ClassifyWidthTier(windowWidthDip);
        var restrainedMax = tier == TapalShellWidthTier.PhoneCompact ? 4 : DefaultMaxPrimaryDestinations;
        var visiblePrimary = Math.Min(Math.Max(0, totalEligibleDestinations), restrainedMax);
        var overflow = Math.Max(0, totalEligibleDestinations - visiblePrimary);

        var collapsedToZero = isRailCollapsed || tier == TapalShellWidthTier.PhoneCompact;
        var effectiveWidth = collapsedToZero
            ? ZeroWidthCollapsedDip
            : useLabelledRail
                ? LabelledContextRailWidthDip
                : Math.Clamp(
                    savedCompactWidthDip,
                    TapalAccountRailPersonalizationService.MinCollapsedWidthDip,
                    TapalAccountRailPersonalizationService.MaxCollapsedWidthDip);

        return new TapalShellAdaptiveLayoutBudget(
            WidthTier: tier,
            WindowWidthDip: windowWidthDip,
            MaxDefaultPrimaryDestinations: restrainedMax,
            IsZeroWidthCollapsedRail: collapsedToZero,
            UsesLabelledContextRail: !collapsedToZero && useLabelledRail,
            EffectiveContextRailWidthDip: effectiveWidth,
            RestoreCommandBarLabel: collapsedToZero ? "Show Navigation Rail" : null,
            UsesPhoneAppMenu: tier == TapalShellWidthTier.PhoneCompact,
            UsesTabletOverlay: tier == TapalShellWidthTier.TabletSplit,
            VisiblePrimaryDestinationCount: visiblePrimary,
            OverflowDestinationCount: overflow);
    }
}
