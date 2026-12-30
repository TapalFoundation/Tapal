// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text;
using Microsoft.Data.Sqlite;
using Tapal.Core.Calendar;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    private async Task ImportSupportedCalendarRootAsync(SqliteConnection connection, SqliteTransaction transaction,
        RestoreAttemptWrite exact, ProfileTransferRestoreInputSession.OwnedConsumptionItem borrowed,
        ProfileTransferSqlArchiveRow row, Encoding encoding, CalendarSourceReadBudget budget,
        Action requireCurrent, CancellationToken token)
    {
        var entry = borrowed.RequireCurrentImportRow(exact.Plan, row);
        if (!entry.CalendarRoots || entry.Quarantine || row.SourceCatalog != exact.Plan.SourceCatalog ||
            row.TableName != "calendar_events") throw InvalidPeerRestore();
        ClaimReceiver(CalendarRestoreProjection.RequiredReceiverBytes(row));
        // Every receiver/model/serialization/readback destination was admitted
        // during the first authentic source pass and remains retained. Returning
        // from this async callback never restores credit for another row.
        if (!CalendarRestoreProjection.TryCapture(row, token, ClaimReceiver, out var captured) || captured is null) throw InvalidPeerRestore();
        requireCurrent(); borrowed.RequireCurrentImportRow(exact.Plan, row);
        CalendarMutationPlan plan;
        try
        {
            plan = await PrepareCalendarMutationAsync(connection, transaction, captured, budget, encoding, token,
                LocalCalendarMutationCapture.SemanticLimits with { SourceZoneMemoryAdmission = ClaimReceiver });
        }
        catch (CalendarMutationRefusal refusal) { throw new InvalidDataException("The admitted local Calendar root could not be created in its fresh target.", refusal); }
        if (plan.ExistingVersion is not null || plan.Current is not null || plan.Deletes.Count != 0 ||
            plan.IsNoChange || plan.Write is null || plan.ResultFamily?.Children.Count != 0) throw InvalidPeerRestore();
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        await WriteCalendarMutationProjectionAsync(connection, transaction, plan.Write, null, token);
        var successor = await ReadCalendarMutationSuccessorAsync(connection, transaction, plan, encoding, token);
        borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
        if (successor.Guard.Root.EventId != captured.Proposed!.Id || successor.Guard.Root.Revision != 0 ||
            successor.Guard.DirectChildren.Count != 0 || successor.RootEvent.SourceAccountId is not null) throw InvalidPeerRestore();
        // Original Calendar carriers omit their source mutation lifetime. Only
        // observed fresh-target epoch/incarnation/revision can become active.
        await RecordSupportedRestoreTypedMapAsync(connection, transaction, exact, borrowed, row,
            6, captured.Proposed.Id, null, null, null, false, null,
            successor.Guard.Root.EventId, successor.Guard.Root.Incarnation, token);

        void ClaimReceiver(long bytes)
        {
            borrowed.RequireCurrentImportRow(exact.Plan, row); requireCurrent();
            if (bytes < 0 || bytes > entry.CalendarReceiverAdmitted - entry.CalendarReceiverClaimed) throw InvalidPeerRestore();
            entry.CalendarReceiverClaimed = checked(entry.CalendarReceiverClaimed + bytes);
            // No await or failure restores already claimed destination capacity.
        }
    }
}
