using System.Runtime.ExceptionServices;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;
using Tapal.Platform;

namespace Tapal.Data.Store.Sqlite;

public sealed partial class SqliteLocalMailStore
{
    internal sealed record ProfileCaptureSqlSourceObservation(ProfileLogicalSqlSection Section,
        RuleOriginalSourceSqlReadState RulesState, RuleOriginalSourceSqlFault? RulesFault,
        int? RulesFormat, string? RulesCatalogSha256, long? RulesJournalHead,
        long? RulesObservedRows, bool OriginalCommitKnown,
        ProfileTransferDocumentExcludedPresence FirstFailurePresence, long RetirementFailureCount);
    internal enum ProfileCaptureSqlRelationKind { Asset, Historical, Parent, Edge, Projection, PeerMembership, DocumentHistorical }
    // Only explicitly typed inert observations cross this awaited seam.
    // TPCA5 peer witnesses copy bounded original lifetime/parent identities;
    // paths, roster bodies, credentials and current source authority do not.
    internal sealed record ProfileCaptureSqlRelationObservation(ProfileCaptureSqlRelationKind Kind,
        int TableOrdinal, long RowOrdinal, int FieldOrdinal, int ElementOrdinal,
        ushort KnownTableId = 0, ushort ParentKnownTableId = 0,
        long PositiveAlias = 0, byte OriginalRelationKind = 0,
        ProfileTransferCaptureAssetPresence Presence = ProfileTransferCaptureAssetPresence.Null,
        ProfileTransferCaptureKeyEncoding Encoding = ProfileTransferCaptureKeyEncoding.None,
        ProfileTransferCaptureParentFamily ParentFamily = ProfileTransferCaptureParentFamily.Account,
        int ParentTableOrdinal = 0, long ParentRowOrdinal = 0, int ParentFieldOrdinal = 0,
        ProfileTransferCaptureScalarPresence LengthPresence = ProfileTransferCaptureScalarPresence.Unobserved,
        long ObservedLength = 0, ProfileTransferCaptureScalarPresence HashPresence = ProfileTransferCaptureScalarPresence.Unobserved,
        string? ObservedHash = null, ProfileTransferCaptureInertStateFamily StateFamily = ProfileTransferCaptureInertStateFamily.Unobserved,
        int OriginalState = 0, ProfileTransferCaptureDisposition Disposition = ProfileTransferCaptureDisposition.Included,
        ProfileTransferDocumentExcludedPresence OriginalPresence = ProfileTransferDocumentExcludedPresence.Unobserved)
    {
        // Same original relation callback/task/close owner; this optional scalar
        // comes only from the fully validated original page before omission.
        internal ProfileCapturePeerMembership? PeerMembership { get; init; }
        // Original TPDD path inside the exact SQL row/column. The existing
        // ElementOrdinal is the same visitor ordinal; this is private source
        // data, never a file path, a raw key or a current queue permission.
        internal string? NestedJsonPath { get; init; }
        // Actual same-row source selectors; missing observations never become
        // new current-action syntax through a display/schema maximum.
        internal int? SourceCatalog { get; init; }
        internal int? RowActionFormat { get; init; }
    }
    internal sealed record ProfileCapturePeerMembership(ProfileTransferCapturePeerKind Kind,
        long PageOrdinal, long? SourceRowId, string OriginalId, string Incarnation,
        string? ParentId, bool Removed, int SourceCatalog);

    internal void BindProfileCaptureObservationConsumers(ProfilePortableMailCapture capture,
        ProfileExportOutputRegistry registry,
        Func<ProfileCaptureSqlSourceObservation, CancellationToken, Task> sourceConsumer,
        Func<ushort, ProfileExportOutputRegistry.StageProducer, CancellationToken, Task> payloadConsumer,
        Func<ProfileLogicalSqlTableObservation, ushort, bool, ProfileExportOutputRegistry.StageProducer?, CancellationToken, Task> tableConsumer,
        Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task> relationConsumer)
    {
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this) ||
            !ReferenceEquals(actual.registry, registry)) throw SourceSnapshotHeld();
        RequirePortableMailOwner(actual);
        actual.read.RequireCurrentOwnership(ProfileMutationParticipant ?? throw SourceSnapshotHeld(), this);
        actual.BindCaptureObservationConsumers(sourceConsumer, payloadConsumer, tableConsumer, relationConsumer);
    }
    internal Task ObserveProfileRulesArchiveAsync(ProfilePortableMailCapture capture,
        Func<ProfileExportOutputRegistry.StageProducer, ProfileTransferRulesArchiveData, CancellationToken, Task> consumer,
        CancellationToken token)
    {
        if (capture is not PortableMailCaptureOwner actual || !ReferenceEquals(actual.Store, this)) throw SourceSnapshotHeld();
        RequirePortableMailOwner(actual);
        return actual.ObserveRulesArchiveAsync(consumer, token);
    }
    private sealed partial class PortableMailCaptureOwner
    {
        private Func<ProfileCaptureSqlSourceObservation, CancellationToken, Task>? capturedSourceConsumer;
        private Func<ushort, ProfileExportOutputRegistry.StageProducer, CancellationToken, Task>? capturedPayloadConsumer;
        internal Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task>? capturedRelationConsumer;
        private Func<ProfileLogicalSqlTableObservation, ushort, bool, ProfileExportOutputRegistry.StageProducer?, CancellationToken, Task>? capturedTableConsumer;
        private Task? actualCaptureObservation, actualRulesObservation;
        internal void BindCaptureObservationConsumers(
            Func<ProfileCaptureSqlSourceObservation, CancellationToken, Task> sourceConsumer,
            Func<ushort, ProfileExportOutputRegistry.StageProducer, CancellationToken, Task> payloadConsumer,
            Func<ProfileLogicalSqlTableObservation, ushort, bool, ProfileExportOutputRegistry.StageProducer?, CancellationToken, Task> tableConsumer,
            Func<ProfileCaptureSqlRelationObservation, CancellationToken, Task> relationConsumer)
        {
            ArgumentNullException.ThrowIfNull(sourceConsumer); ArgumentNullException.ThrowIfNull(payloadConsumer); ArgumentNullException.ThrowIfNull(tableConsumer);
            ArgumentNullException.ThrowIfNull(relationConsumer);
            lock (gate)
            {
                if (started || closing || capturedSourceConsumer is not null || associationLedger is null) throw SourceSnapshotHeld();
                ReserveRulesEpisodeCorrespondence(); // Whole distinct owned capacity before child/source factories.
                capturedSourceConsumer = sourceConsumer; capturedPayloadConsumer = payloadConsumer; capturedTableConsumer = tableConsumer;
                capturedRelationConsumer = relationConsumer;
            }
        }
        private async Task ObserveCapturePayloadDeclarationsAsync(CancellationToken token)
        {
            if (capturedPayloadConsumer is null) return;
            foreach (var table in tables)
            {
                var known = ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(table.Plan.TableName);
                if (table.Producer is null) throw SourceSnapshotHeld();
                actualCaptureObservation = capturedPayloadConsumer(checked((ushort)known), table.Producer, token);
                try { await actualCaptureObservation.ConfigureAwait(false); }
                catch (Exception error) { RecordCaptureObservationFailure(error); throw; }
            }
        }
        private async Task ObserveCaptureSourceAsync(SourceSnapshotResult actual, CancellationToken token)
        {
            if (capturedSourceConsumer is null) return;
            if (!ReferenceEquals(actual, result) || !ReferenceEquals(actual, source?.Result)) throw SourceSnapshotHeld();
            actualCaptureObservation = actual.RunRetainedExportUseAsync(async _ =>
            {
                var rules = actual.Sql;
                var sourceData = new ProfileCaptureSqlSourceObservation(actual.ProfileSql, rules.ReadState, rules.Fault,
                    rules.MaximumObservedRosterFormat, rules.ObservedCatalogSha256, rules.ObservedJournalHeadRevision,
                    rules.CompleteObservedRowCount, actual.ProfileReadCommitKnown,
                    actual.FirstFailure is null ? ProfileTransferDocumentExcludedPresence.Absent : ProfileTransferDocumentExcludedPresence.Present,
                    read.RetainedRetirementFailureCount);
                await capturedSourceConsumer(sourceData, token).ConfigureAwait(false);
                foreach (var observed in actual.ProfileSql.Tables)
                {
                    var known = ProfileTransferSqlCarrierPolicy.CaptureKnownTableId(observed.Table.Name);
                    if (actual.ProfileSql.ObservedCatalogCount is not { } catalog) throw SourceSnapshotHeld();
                    ProfileTransferSqlCarrierPolicy.RequireShape(observed.Table, catalog);
                    var item = tables.SingleOrDefault(value => value.Plan.TableName == observed.Table.Name)?.Producer;
                    await capturedTableConsumer!(observed, checked((ushort)known), IsPortableRulesTable(observed.Table.Name), item, token).ConfigureAwait(false);
                }
                return true;
            }, token);
            try { await actualCaptureObservation.ConfigureAwait(false); }
            catch (Exception error) { RecordCaptureObservationFailure(error); throw; }
        }
        internal async Task ObserveRulesArchiveAsync(
            Func<ProfileExportOutputRegistry.StageProducer, ProfileTransferRulesArchiveData, CancellationToken, Task> consumer,
            CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(consumer);
            RequireNotCurrentPortableMailProducer(this); Store.RequirePortableMailOwner(this);
            read.RequireCurrentOwnership(Store.ProfileMutationParticipant ?? throw SourceSnapshotHeld(), Store);
            RulesArchiveSlot slot;
            lock (gate)
            {
                slot = rulesArchive ?? throw SourceSnapshotHeld();
                if (closing || actualRulesObservation is not null || slot.ActualCapture is not { IsCompletedSuccessfully: true } ||
                    slot.KnownSeal is null || slot.KnownData is null || slot.Producer is null) throw SourceSnapshotHeld();
            }
            actualRulesObservation = RunRetainedRulesSourceUseAsync(async _ =>
            { await consumer(slot.Producer!, slot.KnownData!, token).ConfigureAwait(false); return true; }, token);
            try { await actualRulesObservation.ConfigureAwait(false); }
            catch (Exception error) { RecordCaptureObservationFailure(error); throw; }
        }
        internal void RecordCaptureObservationFailure(Exception error)
        { if (registry.IsRecordedCaptureRetirement(error)) RecordRetirement(error); else RecordBody(error); }
    }
}
