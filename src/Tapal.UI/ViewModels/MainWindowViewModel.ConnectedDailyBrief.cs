// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalConnectedDailyBriefHierarchyService? connectedDailyBriefHierarchyService;

    internal TapalConnectedDailyBriefHierarchyService ConnectedDailyBriefHierarchy =>
        connectedDailyBriefHierarchyService ??= new TapalConnectedDailyBriefHierarchyService();

    internal DailyBriefHierarchyPlan BuildConnectedDailyBriefHierarchy(
        IReadOnlyList<DailyBriefSignalInput>? signals,
        bool hasStaleOrDegradedAccountHealth) =>
        ConnectedDailyBriefHierarchy.ComposeHierarchy(signals, hasStaleOrDegradedAccountHealth);
}
