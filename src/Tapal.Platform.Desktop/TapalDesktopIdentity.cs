// SPDX-License-Identifier: Apache-2.0
// Copyright (c) 2026 Tapal contributors.

using global::Avalonia.Controls.ApplicationLifetimes;
using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Abstractions.Security;
using Innvt.Framework.Avalonia.Desktop;
using Innvt.Framework.Core.Lifecycle;

namespace Tapal.Platform.Desktop;

internal static class TapalDesktopIdentity
{
    public static readonly InnvtAppIdentity AppIdentity = new(
        brandId: "tapal",
        displayName: "Tapal",
        applicationId: "com.innvt.tapal",
        keychainService: "Tapal");

    public static readonly InnvtDesktopBootstrapOptions BootstrapOptions = new(
        UseInterFont: true,
        ShowInDockOnMacOs: true,
        EnableTraceLogging: true);
}

internal static class TapalDesktopLifecycleBridge
{
    public static DesktopShutdownDrainCoordinator CreateDrainCoordinator(TimeSpan? drainBudget = null) =>
        new(drainBudget ?? DesktopShutdownDrainCoordinator.DefaultDrainBudget);

    public static InnvtDesktopLifecycleCoordinator AttachCoordinator(
        IClassicDesktopStyleApplicationLifetime lifetime,
        DesktopShutdownDrainCoordinator? drainCoordinator = null,
        IInnvtSecureStorageController? secureStorage = null) =>
        InnvtDesktopLifecycleCoordinator.Attach(lifetime, drainCoordinator, secureStorage);
}
