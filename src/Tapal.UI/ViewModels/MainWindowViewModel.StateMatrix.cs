// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Tapal.App.Services;

namespace Tapal.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private TapalAppWideStateMatrixService? appWideStateMatrixService;

    internal TapalAppWideStateMatrixService StateMatrixService =>
        appWideStateMatrixService ??= new TapalAppWideStateMatrixService();

    public IReadOnlyList<AppStateMatrixCell> CompleteAppStateMatrix =>
        StateMatrixService.BuildCompleteMatrix();

    public AppStateMatrixCell DescribeSurfaceState(AppSurfaceArea surface, AppSurfaceCondition condition) =>
        StateMatrixService.Describe(surface, condition);
}
