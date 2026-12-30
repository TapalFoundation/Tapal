// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.

using Innvt.Framework.Abstractions.Lifecycle;
using Innvt.Framework.Core.Lifecycle;
using Tapal.Platform;

namespace Tapal.App.Services;

/// <summary>
/// Tapal consumer service for Innvt Framework's deterministic <see cref="IAppUninstallPlanner"/> (Wave 12D).
/// Maps <see cref="IPlatformServices.Paths"/> into a bounded <see cref="AppDataFootprintInventory"/> and
/// builds fail-closed uninstall and pre-uninstall encrypted backup plans with zero filesystem mutations.
/// </summary>
public sealed class TapalUninstallPlanService
{
    public const string DefaultAppId = "tapal";
    public const string DefaultBundleIdentifier = "org.tapalfoundation.tapal";

    private readonly IPlatformServices _platformServices;
    private readonly IAppUninstallPlanner _planner;

    public TapalUninstallPlanService(
        IPlatformServices platformServices,
        IAppUninstallPlanner? planner = null)
    {
        ArgumentNullException.ThrowIfNull(platformServices);
        _platformServices = platformServices;
        _planner = planner ?? new AppUninstallPlanner();
    }

    public static string CreateDestructiveConfirmationToken(string appId = DefaultAppId) =>
        AppUninstallPlanner.CreateDestructiveConfirmationToken(appId);

    public AppDataFootprintInventory CaptureCurrentInventory(
        bool includeAppBundle = false,
        string? appBundlePath = null,
        IReadOnlyList<AppFootprintEntry>? extraServiceEntries = null)
    {
        var paths = _platformServices.Paths;
        var entries = new List<AppFootprintEntry>(8);
        var seen = new HashSet<(AppFootprintEntryKind Kind, string Target)>();

        void AddUnique(AppFootprintEntry entry)
        {
            var target = entry.Target?.Trim() ?? string.Empty;
            if (seen.Add((entry.Kind, target)))
            {
                entries.Add(entry with { Target = target });
            }
        }

        AddUnique(new AppFootprintEntry(
            AppFootprintEntryKind.ApplicationSupportData,
            paths.DataDirectory,
            IsRequiredForCleanUninstall: true,
            RequiresExplicitUserConfirmation: true,
            Description: "Tapal local mail, encrypted stores, and user workspace data."));
        AddUnique(new AppFootprintEntry(
            AppFootprintEntryKind.ApplicationSupportData,
            paths.ConfigDirectory,
            IsRequiredForCleanUninstall: true,
            RequiresExplicitUserConfirmation: true,
            Description: "Tapal encrypted settings, account policies, and private configuration."));
        AddUnique(new AppFootprintEntry(
            AppFootprintEntryKind.CacheDirectory,
            paths.CacheDirectory,
            IsRequiredForCleanUninstall: true,
            RequiresExplicitUserConfirmation: false,
            Description: "Tapal regenerable cache directory."));
        AddUnique(new AppFootprintEntry(
            AppFootprintEntryKind.LogsDirectory,
            paths.LogsDirectory,
            IsRequiredForCleanUninstall: true,
            RequiresExplicitUserConfirmation: false,
            Description: "Tapal diagnostic logs."));

        if (includeAppBundle && !string.IsNullOrWhiteSpace(appBundlePath))
        {
            AddUnique(new AppFootprintEntry(
                AppFootprintEntryKind.AppBundle,
                appBundlePath,
                IsRequiredForCleanUninstall: false,
                RequiresExplicitUserConfirmation: true,
                Description: "Tapal application bundle."));
        }

        if (extraServiceEntries is not null)
        {
            foreach (var entry in extraServiceEntries)
            {
                if (entry is not null)
                {
                    AddUnique(entry);
                }
            }
        }

        return new AppDataFootprintInventory(
            AppId: DefaultAppId,
            BundleIdentifier: DefaultBundleIdentifier,
            Entries: entries);
    }

    public AppUninstallPlan BuildPlan(
        AppUninstallRetentionMode retentionMode,
        string? preUninstallBackupPath = null,
        bool requireEncryptedBackup = true,
        string? explicitDestructiveConfirmationToken = null,
        bool includeAppBundle = false,
        string? appBundlePath = null,
        IReadOnlyList<AppFootprintEntry>? extraServiceEntries = null)
    {
        var inventory = CaptureCurrentInventory(includeAppBundle, appBundlePath, extraServiceEntries);
        return _planner.BuildPlan(new AppUninstallRequest(
            Inventory: inventory,
            RetentionMode: retentionMode,
            PreUninstallBackupPath: preUninstallBackupPath,
            ExplicitDestructiveConfirmationToken: explicitDestructiveConfirmationToken,
            RequireEncryptedBackup: requireEncryptedBackup));
    }
}
