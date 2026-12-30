// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
namespace Tapal.Platform;

public sealed partial class ProfileExportOutputRegistry
{
    // Written only by the genuine later same-source historical namespace issuer,
    // before any namespace/member factory. There is deliberately no public setter.
    private ProfileRecoverySqlNamespace? historicalSqlNamespace;
    internal void RequireHistoricalSqlNamespace(ProfileRecoverySqlNamespace actual)
    {
        lock (gate)
            if (!ReferenceEquals(historicalSqlNamespace, actual)) throw Invalid();
    }
    internal void ReserveHistoricalMemberOwnership(ProfileRecoverySqlNamespace actual, long bytes, int references)
    {
        if (bytes < 0 || references < 0) throw Invalid();
        lock (gate)
        {
            if (!ReferenceEquals(historicalSqlNamespace, actual) || closing || captureFrozen ||
                envelope is not null || firstBodyFailure is not null || firstRetirementFailure is not null ||
                scopedSchedule is not { } schedule) throw Invalid();
            schedule.ReserveCopiedDocumentOwnership(bytes, references);
            // Persistent logical credit remains through actual Registry retirement.
        }
    }
}
