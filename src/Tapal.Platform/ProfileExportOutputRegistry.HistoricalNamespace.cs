// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    internal ProfileRecoverySqlNamespace ReserveActualHistoricalNamespace(ProfileRecoveryEngineModule actualModule,
        ProfileRecoverySqlNamespace.IActualHistoricalSource actualSource)
    {
        ArgumentNullException.ThrowIfNull(actualModule); ArgumentNullException.ThrowIfNull(actualSource);
        ProfileRecoverySqlNamespace actual;
        lock (gate)
        {
            if (closing || captureFrozen || envelope is not null || firstBodyFailure is not null ||
                firstRetirementFailure is not null || scopedSchedule is not { } schedule ||
                historicalSqlNamespace is { PhysicalCloseConfirmed: false }) throw Invalid();
            // Fixed managed namespace controls, three completion sources/runner,
            // two rooted callback delegates, GCHandle, 128 name bytes/two <=63
            // character strings/UTF8 controls and exact export/source structs.
            // Native sizeof and every derived region have separate real charges.
            schedule.ReserveCopiedDocumentOwnership(32768, 512);
            actual = ProfileRecoverySqlNamespace.ReserveActualSourceMemory(this, actualModule);
            historicalSqlNamespace = actual; // Genuine root before source binding/pins/native factories.
        }
        actual.PrepareActualSource(actualSource); return actual;
    }
    private async ValueTask CloseActualHistoricalNamespaceAsync()
    {
        ProfileRecoverySqlNamespace? actual; lock (gate) actual = historicalSqlNamespace;
        if (actual is not null) await actual.DisposeAsync().ConfigureAwait(false);
    }
}
