// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    internal void ReserveHistoricalSourceOwnership(long bytes, int references)
    {
        if (bytes < 0 || references < 0) throw Invalid();
        lock (gate)
        {
            if (closing || captureFrozen || envelope is not null || firstBodyFailure is not null ||
                firstRetirementFailure is not null || scopedSchedule is not { } actual) throw Invalid();
            actual.ReserveCopiedDocumentOwnership(bytes, references);
            // Persistent source-owned payload/control credit through Registry close.
        }
    }

    /// <summary>Copy/control credit only. The genuine Data source owns and checks
    /// its Store/read/root/configured name before choosing an existing-key read.</summary>
    internal PlatformHistoricalKeyInputBudget ReserveHistoricalKeyInputBudget(
        ISecretStore actualStore, string actualConfiguredName)
    {
        ArgumentNullException.ThrowIfNull(actualStore);
        ArgumentNullException.ThrowIfNull(actualConfiguredName);
        ReserveHistoricalSourceOwnership(4096, 64); // Before the fixed credit owner.
        return new(this, actualStore, actualConfiguredName);
    }
}
