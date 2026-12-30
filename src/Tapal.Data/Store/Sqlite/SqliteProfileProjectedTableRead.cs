using Tapal.Core.Contracts;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    // First-party opt-in seam. A table name selects only this genuine owner's
    // existing slot; it cannot supply a path, descriptor, DTO or new SQL read.
    internal ProfileExportOutputRegistry.ProjectedSqlTableRead ReserveProfileProjectedSqlTableRead(
        ProfilePortableMailCapture actualCapture, string exactTableName)
    {
        if (actualCapture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this))
            throw SourceSnapshotHeld();
        actual.RequireCopiedTableIssuer();
        return actual.ReserveProjectedTableRead(exactTableName);
    }

    // Join the original genuine close runner as well as its cached completion.
    // This issuer cannot reopen SQL; it selects only a retained copied TableSlot.
    internal async Task<ProfileExportOutputRegistry.ProjectedSqlTableRead> ReserveProfileProjectedSqlTableReadAsync(
        ProfilePortableMailCapture capture, string table, CancellationToken token)
    {
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this)) throw SourceSnapshotHeld();
        await actual.JoinCopiedTableIssuerAsync(token).ConfigureAwait(false);
        return actual.ReserveProjectedTableRead(table);
    }
    private sealed partial class PortableMailCaptureOwner
    {
        internal ProfileExportOutputRegistry.ProjectedSqlTableRead ReserveProjectedTableRead(string exactTableName)
        {
            RequireNotCurrentPortableMailProducer(this);
            Store.RequireNotCurrentSourceSnapshotProducer(source);
            RequireCopiedTableIssuer();
            lock (gate)
            {
                RequireCopiedTableIssuer();
                TableSlot? selected = null;
                foreach (var slot in tables)
                    if (slot.Plan.TableName == exactTableName) { selected = slot; break; }
                var actual = selected ?? throw SourceSnapshotHeld();
                RequireProjectedSource(actual);
                if (actual.ProjectedRead is not null || actual.Writer!.Header.RecordKind !=
                    ProfileTransferSqlTableArchiveRecordKind.SqlRow) throw SourceSnapshotHeld();
                // Persistent owner/actor/reference credit precedes even these
                // genuine source callbacks and the Registry reader constructor.
                ProfileLogicalSqlTableObservation? observed = null;
                foreach (var item in result!.ProfileSql!.Tables)
                    if (item.Table.Name == actual.Plan.TableName)
                    { if (observed is not null) throw SourceSnapshotHeld(); observed = item; }
                if (observed is null) throw SourceSnapshotHeld();
                registry.ReserveProjectedSqlReadOwner(actual.Producer!);
                var readOwner = registry.ReserveProjectedSqlTableRead(actual.Producer!, this,
                    () => RequireProjectedSource(actual), actual.Writer.Header, observed, actual.KnownObservation!,
                    actual.KnownSeal!, RecordCopiedTableBody, RecordCopiedTableRetirement);
                readOwner.RequireExactSourceOwner(this);
                actual.ProjectedRead = readOwner; // Actual immutable slot and Registry retain the copied child.
                // This occurs after the genuine source cached close. Registry,
                // not that already-retired SQL source, owns this later borrower.
                return readOwner;
            }
        }
        internal async Task JoinCopiedTableIssuerAsync(CancellationToken token)
        {
            RequireNotCurrentPortableMailProducer(this); Store.RequireNotCurrentSourceSnapshotProducer(source);
            Task cached, runner;
            lock (gate)
            { cached = close ?? throw SourceSnapshotHeld(); runner = actualCloseProducer ?? throw SourceSnapshotHeld(); }
            await cached.WaitAsync(token).ConfigureAwait(false);
            await runner.WaitAsync(token).ConfigureAwait(false);
            RequireCopiedTableIssuer();
        }
        private Exception? copiedTableBody, copiedTableRetirement;
        internal void RequireCopiedTableIssuer()
        {
            lock (gate)
                if (close is not { IsCompletedSuccessfully: true } ||
                    actualCloseProducer is not { IsCompletedSuccessfully: true } ||
                    actualDriver is not { IsCompletedSuccessfully: true } ||
                    actualReadDriver is not { IsCompletedSuccessfully: true } ||
                    source is not { PhysicalRetirementConfirmed: true } actual ||
                    !ReferenceEquals(actual.PortableCapture, this) || result is null ||
                    !ReferenceEquals(result, actual.Result) || firstBodyFailure is not null ||
                    firstRetirementFailure is not null || copiedTableBody is not null || copiedTableRetirement is not null)
                    throw SourceSnapshotHeld();
        }
        private void RecordCopiedTableBody(Exception error)
        { lock (gate) { if (!ReferenceEquals(error, copiedTableRetirement)) copiedTableBody ??= error; } }
        private void RecordCopiedTableRetirement(Exception error)
        { lock (gate) copiedTableRetirement ??= error; }
        private void RequireProjectedSource(TableSlot exactSlot)
        {
            RequireCopiedTableIssuer();
            lock (gate)
            {
                var found = false;
                foreach (var slot in tables) if (ReferenceEquals(slot, exactSlot)) { found = true; break; }
                // These are the real cached native/source producer joins. A
                // Complete observation, seal or a caller Boolean is insufficient.
                if (!found || actualDriver is not { IsCompletedSuccessfully: true } ||
                    actualReadDriver is not { IsCompletedSuccessfully: true } ||
                    source is not { PhysicalRetirementConfirmed: true } actualSource ||
                    !ReferenceEquals(actualSource.PortableCapture, this) ||
                    result is null || !ReferenceEquals(result, actualSource.Result) ||
                    firstBodyFailure is not null || firstRetirementFailure is not null ||
                    !exactSlot.Created || exactSlot.Producer is null || exactSlot.Writer is null ||
                    exactSlot.KnownSeal is null || exactSlot.KnownObservation is null)
                    throw SourceSnapshotHeld();
            }
        }
    }
}
