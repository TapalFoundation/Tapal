// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using Tapal.Core.Contracts;
using Tapal.Data.Store;
using Tapal.Platform;

namespace Tapal.App.Composition;

public static partial class AppCompositionRoot
{
    // Explicit caller operation. Reuse the existing actual host close owner;
    // its Task/Appearance store factories are never invoked by this observer.
    public static RuleSupportedRestoreMailAssetOutcomeObserver CreateMailAssetRestoreOutcomeObserver(
        IPlatformServices actualOwnedHost,string productionDataDirectory,SupportedRestoreMailAssetRestartRequest expected)
    {
        ArgumentNullException.ThrowIfNull(actualOwnedHost);
        RuleSupportedRestoreMailAssetOutcomeObserver.ValidateRequest(expected);
        var actual=new RuleSupportedRestoreTaskTargetComposition(actualOwnedHost);
        return RuleSupportedRestoreMailAssetOutcomeObserver.CreateExplicit(productionDataDirectory,
            actualOwnedHost.SecretStore,actual,expected);
    }
}
