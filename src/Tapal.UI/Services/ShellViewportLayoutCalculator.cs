// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

namespace Tapal.App.Services;

public enum ShellViewportClass
{
    Minimum = 0,
    Laptop = 1,
    Desktop = 2,
    Ultrawide = 3
}

public sealed record ShellViewportResolution(
    ShellViewportClass ViewportClass,
    double ViewportWidth,
    double AccountRailWidth,
    double ConversationListWidth,
    double ContextRailWidth,
    double ReservedContentWidth,
    bool ClampedFromSavedPreferences,
    bool AutoCompactedContextRail);

public static class ShellViewportLayoutCalculator
{
    public const double MinimumViewportWidth = 1180.0;
    public const double LaptopViewportWidth = 1366.0;
    public const double DesktopViewportWidth = 1440.0;
    public const double UltrawideViewportWidth = 1800.0;
    public const double MinimumContentWorkspaceWidth = 420.0;

    public static ShellViewportClass Classify(double viewportWidth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth < LaptopViewportWidth)
        {
            return ShellViewportClass.Minimum;
        }

        if (viewportWidth >= UltrawideViewportWidth)
        {
            return ShellViewportClass.Ultrawide;
        }

        if (viewportWidth >= DesktopViewportWidth)
        {
            return ShellViewportClass.Desktop;
        }

        return ShellViewportClass.Laptop;
    }

    public static ShellViewportResolution Resolve(double viewportWidth, ShellLayoutPreferences savedPreferences)
    {
        ArgumentNullException.ThrowIfNull(savedPreferences);

        var normalized = ShellLayoutPreferenceService.Normalize(savedPreferences);
        var effectiveWidth = double.IsFinite(viewportWidth) && viewportWidth > 0
            ? viewportWidth
            : MinimumViewportWidth;
        var viewportClass = Classify(effectiveWidth);

        var account = normalized.IsAccountRailVisible ? normalized.AccountRailWidth : 0.0;
        var conversation = normalized.IsConversationListVisible ? normalized.ConversationListWidth : 0.0;
        var context = normalized.IsContextRailVisible ? normalized.ContextRailWidth : 0.0;

        var initialAccount = account;
        var initialConversation = conversation;
        var initialContext = context;
        var autoCompactedContext = false;

        if (normalized.IsContentWorkspaceVisible)
        {
            var deficit = MinimumContentWorkspaceWidth - (effectiveWidth - (account + conversation + context));
            if (deficit > 0 && normalized.IsContextRailVisible &&
                context > ShellLayoutPreferenceService.ContextRailMinimumWidth)
            {
                var availableReduction = context - ShellLayoutPreferenceService.ContextRailMinimumWidth;
                var reduction = Math.Min(deficit, availableReduction);
                context -= reduction;
                deficit -= reduction;
                autoCompactedContext = reduction > 0;
            }

            if (deficit > 0 && normalized.IsConversationListVisible &&
                conversation > ShellLayoutPreferenceService.ConversationListMinimumWidth)
            {
                var availableReduction = conversation - ShellLayoutPreferenceService.ConversationListMinimumWidth;
                var reduction = Math.Min(deficit, availableReduction);
                conversation -= reduction;
                deficit -= reduction;
            }

            if (deficit > 0 && normalized.IsAccountRailVisible &&
                account > ShellLayoutPreferenceService.AccountRailMinimumWidth)
            {
                var availableReduction = account - ShellLayoutPreferenceService.AccountRailMinimumWidth;
                var reduction = Math.Min(deficit, availableReduction);
                account -= reduction;
            }
        }

        var reservedContent = normalized.IsContentWorkspaceVisible
            ? Math.Max(0.0, effectiveWidth - (account + conversation + context))
            : 0.0;
        var clamped = Math.Abs(account - initialAccount) > 0.01
            || Math.Abs(conversation - initialConversation) > 0.01
            || Math.Abs(context - initialContext) > 0.01;

        return new ShellViewportResolution(
            viewportClass,
            effectiveWidth,
            account,
            conversation,
            context,
            reservedContent,
            clamped,
            autoCompactedContext);
    }
}
